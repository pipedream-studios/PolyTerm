"""Tests for vcpkg_advisories.py, without the network. Run: python3 -m unittest discover .github/scripts"""

import pathlib
import unittest
from unittest import mock

import vcpkg_advisories as advisories


def issue(number, state, body, login=advisories.BOT, title=advisories.ISSUE_TITLE):
    return {
        "number": number, "state": state, "body": body, "title": title, "user": {"login": login}, "comments": 0,
        "comments_url": f"comments/{number}", "html_url": f"issue/{number}",
    }


def item(identifier):
    return {"library": "freerdp", "version": "3.26.0", **advisories.finding(identifier, "https://example.org/", "high", "Title")}


class Ranges(unittest.TestCase):
    # Ranges as FreeRDP's advisories really write them.
    CASES = [
        ("<= 3.33.1", "3.34.0", "3.33.1", True),
        ("<= 3.33.1", "3.34.0", "3.34.2", False),
        (">= 3.11.0, <= 3.33.1", "3.34.0", "3.10.0", False),
        (">= 3.0.0", "3.34.0", "3.26.0", True),
        (">= 3.0.0", "3.34.0", "3.34.0", False),
        ("<= 2.11.6, <= 3.5.0", "2.11.7, 3.5.1", "3.5.1", False),
        ("<= 2.10.0, <= 3.0.0-beta2", "2.11.0, 3.0.0-beta3", "3.0.0", False),
        ("<= 3.32.1", "3.22.2", "3.26.0", True),  # The fixed version is a typing error.
        ("<- 3.33.1", "3.34.0", "3.26.0", True),
        ("2.11.8, 3.0.0, 3.32.0", "3.32.2", "3.26.0", True),
        ("2.x", "", "3.34.2", False),
        ("2.x", "", "2.9.0", True),
        ("3.27.1 and HEAD", "", "3.34.2", None),
        ("N/A", "N/A", "3.34.2", None),
        (None, None, "3.34.2", None),
        ("< 1.4", "", "1.4.0", False),
    ]

    def test_ranges(self):
        for affected, patched, version, expected in self.CASES:
            with self.subTest(affected=affected, version=version):
                self.assertIs(advisories.in_range(version, affected, patched), expected)


class Check(unittest.TestCase):
    MANIFEST = {"builtin-baseline": "0" * 40, "dependencies": ["one", "two"]}

    def check(self, sources):
        with mock.patch.object(advisories, "SOURCES", sources), \
                mock.patch.object(advisories, "pinned_versions", return_value={"one": "1.0", "two": "2.0"}):
            return advisories.check(self.MANIFEST, {})

    def test_failed_lookup_is_reported_and_keeps_other_findings(self):
        def fails(version):
            raise advisories.LookupFailed("no answer")

        findings, failures = self.check({"one": [(fails, "0.1")], "two": [(lambda version: [item("CVE-1")], "0.1")]})
        self.assertEqual([found["id"] for found in findings], ["CVE-1"])
        self.assertEqual(len(failures), 1)

    def test_source_that_finds_nothing_for_a_known_bad_version_fails(self):
        _, failures = self.check({"one": [(lambda version: [], "0.1")], "two": [(lambda version: [item("CVE-1")], "0.1")]})
        self.assertIn("known advisories", failures[0])

    def test_library_without_a_source_fails(self):
        _, failures = self.check({"one": [(lambda version: [item("CVE-1")], "0.1")]})
        self.assertIn("no advisory source", failures[0])


class LinuxVersion(unittest.TestCase):
    def check(self, linux, vcpkg):
        """Returns (the versions looked up, what went wrong). Every version below 3.2.1 has an advisory."""
        advisory = advisories.finding("CVE-1", "https://example.org/", "high", "Title")

        def look_up(version):
            return [advisory] if advisories.key(version) < advisories.key("3.2.1") else []

        with mock.patch.object(advisories, "SOURCES", {"libjpeg-turbo": [(look_up, "3.0.0")]}), \
                mock.patch.object(advisories, "pinned_versions", return_value=vcpkg):
            findings, failures = advisories.check({}, {"libjpeg-turbo": linux})
        return [found["version"] for found in findings], failures

    def test_same_version_is_looked_up_once(self):
        self.assertEqual(self.check("3.2.0", {"libjpeg-turbo": "3.2.0"}), (["3.2.0"], []))

    def test_older_than_vcpkg_fails_and_is_looked_up(self):
        found, failures = self.check("3.2.0", {"libjpeg-turbo": "3.10.0"})
        self.assertEqual(found, ["3.2.0 (Linux)"])
        self.assertEqual(len(failures), 1)
        self.assertIn("older than vcpkg's 3.10.0", failures[0])

    def test_newer_than_vcpkg_passes_and_both_are_looked_up(self):
        self.assertEqual(self.check("3.2.0", {"libjpeg-turbo": "3.1.0"}), (["3.1.0", "3.2.0 (Linux)"], []))

    def test_missing_from_vcpkg_fails(self):
        self.assertEqual(len(self.check("3.2.1", {})[1]), 1)

    def test_reads_the_real_build_script(self):
        script = pathlib.Path(__file__).parents[2] / "packaging/linux/build-turbojpeg.sh"
        self.assertIn("libjpeg-turbo", advisories.linux_versions(script.read_text(encoding="utf-8")))

    def test_unreadable_version_fails(self):
        for script in ("", 'LIBJPEG_TURBO_VERSION="$1"\n', 'LIBJPEG_TURBO_VERSION="3.2.1"\n' * 2):
            with self.subTest(script=script), self.assertRaises(advisories.LookupFailed):
                advisories.linux_versions(script)


class Report(unittest.TestCase):
    def report(self, issues, *identifiers):
        with mock.patch.object(advisories, "fetch_pages", return_value=issues), \
                mock.patch.object(advisories, "send", return_value=issue(9, "open", "")) as send:
            advisories.report([item(identifier) for identifier in identifiers], "owner/repo", False)
        return [call.args[:2] for call in send.call_args_list]

    def test_first_finding_opens_an_issue(self):
        (url, body), = self.report([], "CVE-1")
        self.assertTrue(url.endswith("/repos/owner/repo/issues"))
        self.assertIn(advisories.marker(item("CVE-1")), body["body"])

    def test_known_finding_is_not_repeated_even_when_its_issue_is_closed(self):
        for state in ("open", "closed"):
            self.assertEqual(self.report([issue(1, state, advisories.marker(item("CVE-1")))], "CVE-1"), [])

    def test_new_finding_goes_on_the_open_issue(self):
        (url, body), = self.report([issue(1, "open", advisories.marker(item("CVE-1")))], "CVE-1", "CVE-2")
        self.assertEqual(url, "comments/1")
        self.assertNotIn("CVE-1", body["body"])

    def test_other_peoples_markers_do_not_hide_a_finding(self):
        self.assertEqual(len(self.report([issue(1, "open", advisories.marker(item("CVE-1")), login="someone")], "CVE-1")), 1)

    def test_long_list_is_split(self):
        self.assertEqual(len(self.report([], *(f"CVE-{number}" for number in range(250)))), 3)

    def test_title_stays_inside_its_code_span(self):
        found = advisories.finding("CVE-1", "https://example.org/", "High ", "a `b`\n@someone #1")
        self.assertEqual((found["title"], found["severity"]), ("a 'b' @someone #1", "high"))


if __name__ == "__main__":
    unittest.main()
