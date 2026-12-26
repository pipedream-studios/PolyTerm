#!/usr/bin/env python3
"""Checks the C libraries we take from vcpkg against published security advisories (issue #761).

Usage (needs only Python's standard library):
  vcpkg_advisories.py check [--manifest <vcpkg.json>] [--linux-script <build-turbojpeg.sh>] [--output <file>]
  vcpkg_advisories.py report --findings <file> --repo <owner/repo> [--dry-run]

"check" works out every library the manifest's builtin-baseline gives us, and looks each one up. It exits 1
if any lookup failed, so a source that is down, or has changed its format, never reads as "no advisories".
Linux builds its own libjpeg-turbo (issue #779): "check" also exits 1 if that is older than vcpkg's, and
looks up both while they differ.
"report" opens an issue for findings that no earlier issue has listed, or comments on the open one.

Each library uses the source that really covers it (compared 2026-12-26). OSV and the GitHub advisory
database have nothing for FreeRDP 3.26.0, while FreeRDP's own repository lists well over 100 advisories.
OSV also misses some for OpenSSL and libjpeg-turbo. Every source is first asked about an old version with
known advisories: if it finds none, the check fails.
"""

import argparse
import io
import json
import os
import re
import sys
import tarfile
import time
import urllib.error
import urllib.request

API = "https://api.github.com"
MARKER = "<!-- vcpkg-advisory:{} -->"
MARKER_PATTERN = re.compile(r"<!-- vcpkg-advisory:(\S+) -->")
BOT = "github-actions[bot]"
ISSUE_TITLE = "Security advisories for the pinned vcpkg libraries"
FINDINGS_PER_POST = 100  # Keeps an issue or comment well below GitHub's 65,536 characters.


class LookupFailed(Exception):
    pass


# --- HTTP ---


def request(url, body=None):
    headers = {"User-Agent": "vcpkg-advisory-check", "Accept": "*/*"}
    if url.startswith(API + "/"):
        headers["Accept"] = "application/vnd.github+json"
        if os.environ.get("GH_TOKEN"):
            headers["Authorization"] = "Bearer " + os.environ["GH_TOKEN"]
    data = None if body is None else json.dumps(body).encode()
    return urllib.request.Request(url, data=data, headers=headers)


def fetch(url, body=None):
    """Returns (bytes, headers). Only for reads: it tries again after a server or network error."""
    for attempt in range(4):
        try:
            with urllib.request.urlopen(request(url, body), timeout=60) as response:
                return response.read(), response.headers
        except (OSError, urllib.error.HTTPError) as error:
            status = getattr(error, "code", None)
            if attempt == 3 or (status is not None and status < 500 and status != 429):
                raise LookupFailed(f"{url}: {error}") from error
            time.sleep(5 * 2**attempt)


def fetch_json(url, body=None):
    try:
        return json.loads(fetch(url, body)[0])
    except ValueError as error:
        raise LookupFailed(f"{url}: not JSON: {error}") from error


def fetch_pages(url):
    """Every item of a GitHub list, following its "next" links."""
    items = []
    while url:
        content, headers = fetch(url)
        page = json.loads(content)
        if not isinstance(page, list):
            raise LookupFailed(f"{url}: expected a list")
        items += page
        following = re.search(r'<([^>]+)>; rel="next"', headers.get("Link") or "")
        url = following.group(1) if following else None
    return items


# --- Versions ---

VERSION = r"\d+(?:\.\d+)+(?:-?(?:alpha|beta|rc)\d*)?"


def key(version):
    """A sortable form of a version: 3.0.0-beta2 comes before 3.0.0, and 1.4 equals 1.4.0."""
    match = re.match(r"(\d+(?:\.\d+)*)(?:-?(alpha|beta|rc)(\d*))?", version)
    if not match:
        raise LookupFailed(f"can't read the version '{version}'")
    numbers = [int(part) for part in match.group(1).split(".")]
    numbers += [0] * (4 - len(numbers))
    return numbers, match.group(2) or "~", int(match.group(3) or 0)


def in_range(version, affected, patched):
    """Whether a hand-written range from a GitHub advisory covers the version. None if it doesn't say.

    The range decides when all of it can be read, because some advisories name the wrong fixed version.
    Otherwise the newest fixed version does. An advisory for two release lines ("<= 3.4.0, <= 2.11.5")
    is taken up to the higher one.
    """
    version = key(version)
    lower, upper, readable = [], [], bool(affected and affected.strip())
    for clause in (affected or "").split(","):
        line = re.fullmatch(r"\s*(\d+)\.x\s*", clause)
        match = re.fullmatch(rf"\s*(<=|<|>=|>)\s*v?({VERSION}|\d+)\s*", clause)
        if line:
            lower.append((">=", key(line.group(1))))
            upper.append(("<", key(str(int(line.group(1)) + 1))))
        elif match:
            (upper if match.group(1).startswith("<") else lower).append((match.group(1), key(match.group(2))))
        else:
            readable = False

    if readable and lower:
        sign, value = min(lower, key=lambda bound: bound[1])
        if version < value or (sign == ">" and version == value):
            return False
    if readable and upper:
        sign, value = max(upper, key=lambda bound: bound[1])
        return version < value or (sign == "<=" and version == value)

    fixed = [key(found) for found in re.findall(VERSION, patched or "")]
    if fixed:
        return version < max(fixed)
    return True if readable else None


# --- Advisory sources: each returns the findings for one version ---


def finding(identifier, url, severity, title, unclear=False):
    if not re.fullmatch(r"[A-Za-z]+-[A-Za-z0-9-]+", identifier or ""):
        raise LookupFailed(f"unexpected advisory id {identifier!r}")
    return {
        "id": identifier,
        "url": url + identifier,
        "severity": re.sub(r"[^a-z]", "", (severity or "").lower()) or "unknown",
        "title": " ".join((title or "").replace("`", "'").split())[:140],
        "unclear": unclear,
    }


def repository_advisories(repo):
    """The advisories a project publishes on its own GitHub repository."""

    def look_up(version):
        found = []
        for advisory in cached(fetch_pages, f"{API}/repos/{repo}/security-advisories?state=published&per_page=100"):
            answers = [
                in_range(version, item.get("vulnerable_version_range"), item.get("patched_versions"))
                for item in advisory["vulnerabilities"] or [{}]
            ]
            if True in answers or None in answers:
                found.append(
                    finding(
                        advisory["ghsa_id"],
                        f"https://github.com/{repo}/security/advisories/",
                        advisory["severity"],
                        advisory["summary"],
                        unclear=True not in answers,
                    )
                )
        return found

    return look_up


def openssl_records():
    """OpenSSL's own CVE records, as one archive: there are over 300 files."""
    records = []
    archive, _ = fetch(f"{API}/repos/openssl/release-metadata/tarball/main")
    with tarfile.open(fileobj=io.BytesIO(archive)) as files:
        for file in files:
            if re.search(r"/secjson/CVE-[0-9-]+\.json$", file.name):
                records.append(json.load(files.extractfile(file)))
    return records


def openssl_advisories(version):
    found = []
    for record in cached(openssl_records):
        details = record["containers"]["cna"]
        ranges = [item for product in details["affected"] for item in product["versions"]]
        for item in ranges:
            # The FIPS 1.x module had versions of its own, such as fips-1.1.1.
            if item["status"] != "affected" or item["version"].startswith("fips"):
                continue
            if "lessThan" in item:
                below = key(version) < key(item["lessThan"])
            elif "lessThanOrEqual" in item:
                below = key(version) <= key(item["lessThanOrEqual"])
            else:
                below = key(version) == key(item["version"])
            if below and key(version) >= key(item["version"]):
                severity = details["metrics"][0].get("other", {}).get("content", {}).get("text") if details.get("metrics") else ""
                identifier = record["cveMetadata"]["cveId"]
                url = "https://openssl-library.org/news/vulnerabilities/#"
                found.append(finding(identifier, url, severity, details.get("title")))
                break
    return found


def osv_advisories(repo, tag):
    """OSV matches C libraries by commit, so this looks up the commit behind the version's tag."""

    def look_up(version):
        commit = fetch_json(f"{API}/repos/{repo}/commits/{tag.format(version)}")["sha"]
        found, page = [], None
        while True:
            answer = fetch_json("https://api.osv.dev/v1/query", {"commit": commit, **({"page_token": page} if page else {})})
            for item in answer.get("vulns", []):
                severity = (item.get("database_specific") or {}).get("severity")
                severity = severity if isinstance(severity, str) else ""
                found.append(finding(item["id"], "https://osv.dev/vulnerability/", severity, item.get("summary")))
            page = answer.get("next_page_token")
            if not page:
                return found

    return look_up


def changelog_advisories(url):
    """The CVEs libjpeg-turbo's change log names under versions newer than ours."""

    def look_up(version):
        found, section = {}, None
        lines = cached(fetch, url)[0].decode().splitlines()
        for line, underline in zip(lines, lines[1:] + [""]):
            if re.fullmatch(r"=+", underline):
                heading = re.match(r"\d+(?:\.\d+)+", line)
                # Pre-releases have headings such as "3.1.90 (3.2 beta1)", which sort correctly as they are.
                section = key(heading.group(0)) if heading else None
            elif section and section > key(version):
                for cve in re.findall(r"CVE-\d{4}-\d+", line):
                    found[cve] = finding(cve, "https://nvd.nist.gov/vuln/detail/", "", "Named in libjpeg-turbo's change log")
        return list(found.values())

    return look_up


CACHE = {}


def cached(function, *arguments):
    if (function, arguments) not in CACHE:
        CACHE[function, arguments] = function(*arguments)
    return CACHE[function, arguments]


# For each vcpkg port: its sources, each with an old version that must have at least one advisory.
SOURCES = {
    "freerdp": [(repository_advisories("FreeRDP/FreeRDP"), "3.26.0")],
    "openssl": [(openssl_advisories, "3.5.9")],
    "libjpeg-turbo": [
        (changelog_advisories("https://raw.githubusercontent.com/libjpeg-turbo/libjpeg-turbo/main/ChangeLog.md"), "3.2.0"),
        (osv_advisories("libjpeg-turbo/libjpeg-turbo", "{}"), "2.0.4"),
    ],
    "zlib": [(osv_advisories("madler/zlib", "v{}"), "1.3.1")],
    "cjson": [(osv_advisories("DaveGamble/cJSON", "v{}"), "1.7.15")],
    "libspng": [(repository_advisories("randy408/libspng"), "0.6.1")],
}


# --- What the pinned baseline gives us ---


def pinned_versions(manifest):
    """Every library, direct or not, with its version. Leaves out build tools and platforms we don't use vcpkg on."""
    if "overrides" in manifest or "version>=" in json.dumps(manifest):
        raise LookupFailed("the manifest sets versions apart from its baseline, which this check doesn't read")
    baseline = manifest["builtin-baseline"]
    versions, seen, waiting = {}, set(), list(manifest["dependencies"])
    while waiting:
        dependency = waiting.pop()
        if isinstance(dependency, str):
            dependency = {"name": dependency}
        if dependency.get("host") or re.fullmatch(r"(android|bsd|linux|uwp|ios)", dependency.get("platform", "")):
            continue
        name = dependency["name"]
        port = cached(fetch_json, f"https://raw.githubusercontent.com/microsoft/vcpkg/{baseline}/ports/{name}/vcpkg.json")
        versions[name] = next(port[field] for field in ("version", "version-semver", "version-string", "version-date") if field in port)
        features = dependency.get("features", [])
        if dependency.get("default-features", True):
            features = features + port.get("default-features", [])
        for feature in [None, *(item if isinstance(item, str) else item["name"] for item in features)]:
            if (name, feature) in seen:
                continue
            seen.add((name, feature))
            source = port if feature is None else port["features"][feature]
            waiting += source.get("dependencies", [])
    return versions


def linux_versions(script):
    """What Linux builds itself instead of taking it from vcpkg, from the text of its build script."""
    found = re.findall(r'^LIBJPEG_TURBO_VERSION="(.*)"$', script, re.MULTILINE)
    if len(found) != 1 or not re.fullmatch(VERSION, found[0]):
        raise LookupFailed("can't read LIBJPEG_TURBO_VERSION in the Linux build script")
    return {"libjpeg-turbo": found[0]}


def check(manifest, linux):
    """Returns (findings, what went wrong). One library's failure doesn't hide another's findings.

    `linux` is what linux_versions returns. A version older than vcpkg's is a failure. A newer one isn't,
    because Linux can take a fix before vcpkg has it.
    """
    findings, failures = [], []
    versions = pinned_versions(manifest)
    pins = [(name, version, version) for name, version in versions.items()]
    for name, version in linux.items():
        if name not in versions:
            failures.append(f"{name}: Linux builds {version}, but the vcpkg baseline doesn't bring it in")
        elif key(version) < key(versions[name]):
            failures.append(f"{name}: Linux builds {version}, older than vcpkg's {versions[name]}. See 'Updating FreeRDP' in docs/testing.md")
        elif key(version) > key(versions[name]):
            print(f"{name}: Linux builds {version}, newer than vcpkg's {versions[name]}")
        if version != versions.get(name):
            pins.append((name, version, f"{version} (Linux)"))
    for name, version, label in sorted(pins):
        if name not in SOURCES:
            failures.append(f"{name} {label}: no advisory source is set for this library; add one to SOURCES")
            continue
        found = {}
        for look_up, known_affected in SOURCES[name]:
            try:
                if not look_up(known_affected):
                    raise LookupFailed(f"found nothing for {known_affected}, which has known advisories")
                found.update({item["id"]: item for item in look_up(version)})
            except Exception as error:  # Whatever went wrong, the lookup didn't happen.
                failures.append(f"{name} {label}: {type(error).__name__}: {error}")
        print(f"{name} {label}: {len(found)} found")
        findings += [{"library": name, "version": label, **item} for _, item in sorted(found.items())]
    return findings, failures


# --- Reporting ---


def describe(item):
    # The title is someone else's text. In a code span it can't mention people, link issues or add markup.
    title = f" `{item['title']}`" if item["title"] else ""
    unclear = " **Affected versions unclear, check by hand.**" if item["unclear"] else ""
    return f"- {item['library']} {item['version']}: [{item['id']}]({item['url']}) ({item['severity']}){title}{unclear}"


def marker(item):
    return MARKER.format(f"{item['library']}/{item['id']}")


def posts(findings):
    for start in range(0, len(findings), FINDINGS_PER_POST):
        part = findings[start : start + FINDINGS_PER_POST]
        yield "\n".join([*map(describe, part), "", *map(marker, part)])


INTRODUCTION = """\
The scheduled check found published advisories for the versions pinned in `native/PolyTerm-rdp-shim/vcpkg.json`, \
or in `packaging/linux/build-turbojpeg.sh` where it says Linux.

An advisory here matches by version only. PolyTerm may not use the affected code, so check each one. To update, \
see "Updating FreeRDP" in `docs/testing.md`.

Close this issue when each one is updated or doesn't apply: the check never lists the same advisory twice.

"""


def report(findings, repo, dry_run):
    # Only this workflow's own posts count, or anyone could hide a finding by posting its marker.
    ours = [
        issue
        for issue in fetch_pages(f"{API}/repos/{repo}/issues?state=all&creator={BOT.replace('[', '%5B').replace(']', '%5D')}&per_page=100")
        if issue["user"]["login"] == BOT and "pull_request" not in issue and MARKER_PATTERN.search(issue["body"] or "")
    ]
    known = set()
    for issue in ours:
        comments = fetch_pages(f"{issue['comments_url']}?per_page=100") if issue["comments"] else []
        for post in [issue, *(comment for comment in comments if comment["user"]["login"] == BOT)]:
            known.update(MARKER_PATTERN.findall(post["body"] or ""))
    new = [item for item in findings if f"{item['library']}/{item['id']}" not in known]
    if not new:
        print(f"Nothing new: all {len(findings)} are already in an issue.")
        return

    is_open = next((issue for issue in ours if issue["state"] == "open"), None)
    bodies = list(posts(new))
    if is_open:
        bodies[0] = "Newly published or newly affecting us:\n\n" + bodies[0]
    else:
        body = {"title": ISSUE_TITLE, "body": INTRODUCTION + bodies.pop(0), "labels": ["dependencies"]}
        is_open = send(f"{API}/repos/{repo}/issues", body, dry_run)
    for text in bodies:
        send(is_open["comments_url"], {"body": text}, dry_run)
    print(f"{len(new)} new, in {is_open['html_url']}")


def send(url, body, dry_run):
    if dry_run:
        print(f"Would post to {url}:\n{body.get('title', '')}\n{body['body']}")
        return {"comments_url": "the new issue", "html_url": "the new issue"}
    # Not retried: a post whose answer got lost would appear twice.
    with urllib.request.urlopen(request(url, body), timeout=60) as response:
        return json.load(response)


def main():
    parser = argparse.ArgumentParser()
    commands = parser.add_subparsers(dest="command", required=True)
    checking = commands.add_parser("check")
    checking.add_argument("--manifest", default="native/PolyTerm-rdp-shim/vcpkg.json")
    checking.add_argument("--linux-script", default="packaging/linux/build-turbojpeg.sh")
    checking.add_argument("--output")
    reporting = commands.add_parser("report")
    reporting.add_argument("--findings", required=True)
    reporting.add_argument("--repo", required=True)
    reporting.add_argument("--dry-run", action="store_true")
    options = parser.parse_args()

    if options.command == "report":
        with open(options.findings, encoding="utf-8") as file:
            report(json.load(file), options.repo, options.dry_run)
        return 0

    with open(options.manifest, encoding="utf-8") as file, open(options.linux_script, encoding="utf-8") as script:
        findings, failures = check(json.load(file), linux_versions(script.read()))
    if options.output:
        with open(options.output, "w", encoding="utf-8") as file:
            json.dump(findings, file)

    lines = [f"{len(findings)} advisories for the pinned vcpkg libraries", *map(describe, findings)]
    lines += [f"- **Failed:** `{' '.join(text.replace('`', chr(39)).split())}`" for text in failures]
    print("\n".join(lines))
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as file:
            file.write("\n".join(["### " + lines[0], "", *lines[1:], ""]))
    if failures:
        print(f"{len(failures)} failed. After a failed lookup, this result is incomplete.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
