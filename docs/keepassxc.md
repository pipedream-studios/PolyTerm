# Using KeePassXC with PolyTerm

PolyTerm reads connection passwords from a running KeePassXC through its **browser integration**, the interface
the KeePassXC-Browser extension uses. No browser or extension is needed. PolyTerm only reads: it never writes to
the database.

KeePassXC is offered on Windows, macOS and Linux. On Windows you can use [KeePass](keepass.md) instead.

## What you need

- **KeePassXC.** PolyTerm was tested with KeePassXC 2.8.0 on Windows 11, macOS and Ubuntu 24.04.
- **Browser integration turned on** in KeePassXC: **Tools → Settings → Browser Integration → Enable browser
  integration**. On a Mac, Settings is in the **KeePassXC** menu. No browser needs ticking.
- **A URL on every entry PolyTerm should use** (see [Entry URLs](#entry-urls)).

PolyTerm finds a KeePassXC installed the usual way (named pipe on Windows, `$TMPDIR` on macOS,
`$XDG_RUNTIME_DIR` on Linux), or as a Snap or Flatpak on Linux. The Snap and Flatpak locations haven't
been tried against those packages. A custom socket or pipe path can be set via `vaults.keepassxc.address`
in `settings.json`.

## Pairing

1. Open your database in KeePassXC and leave it unlocked.
2. In PolyTerm, open **View → Vault Provider…**, choose **KeePassXC** and click **Pair with KeePassXC…**.
3. KeePassXC asks about a new connection. Give it a name, such as `PolyTerm`, and choose **Save and allow access**.
4. Click **Save**, then restart PolyTerm.

Pairing is per database and kept in PolyTerm's database (`PolyTerm.db`): with another database, pair
again. **Forget Pairing** in Vault Provider removes every pairing PolyTerm holds (it does not remove the
connection from KeePassXC's database settings).

## Entry URLs

KeePassXC hands out entries by URL, so each one needs the address of what it logs in to. With KeePassXC's
**Match URL scheme** setting on, which is the default:

| Entry URL | Matches |
|---|---|
| `ssh://host` | SSH to that host, on any port |
| `ssh://host:22` | SSH to that host on that port only |
| `rdp://host`, `vnc://host` | The same, for RDP and VNC |
| `host`, with no scheme | Any protocol PolyTerm looks up, on that host |

A URL also matches hosts whose names end with its host: `ssh://corp.example.org` matches `sub.corp.example.org`
and also `xcorp.example.org`. Entries in the recycle bin are left out.

## Picking an entry

In Edit Connection or Edit Folder, the credential picker shows:

- **Every entry**, if KeePassXC allows it: turn on **Tools → Settings → Browser Integration → Advanced → Allow
  limited access to all entries**. It lists titles and URLs, not usernames. An entry with no URL can't be picked.
- **Otherwise, the entries for the connection's address.** Edit Folder has no address to look up, so it needs the
  setting above.

The first time PolyTerm asks for an entry, KeePassXC asks you to allow it. Tick **Remember** to be asked once for
that entry and host.

## Locked and closed

The status bar's [vault item](status-bar.md#keepassxc) follows KeePassXC. A connection that needs a locked
database makes KeePassXC show its unlock window, and carries on once it's unlocked. If KeePassXC isn't running,
start it and choose **Retry**.

## When something fails

| PolyTerm says | What to do |
| --- | --- |
| Could not reach KeePassXC | Start KeePassXC and turn on browser integration, then **Try Again** |
| KeePassXC's database is locked | Unlock it in KeePassXC, then **Try Again** |
| Pairing was cancelled in KeePassXC | Click **Try Again** to be asked again |
| Pairing rejected | The connection was removed from the database's settings in KeePassXC: pair again |
| KeePassXC didn't return the entry | Access was refused in KeePassXC, or the entry was removed or its URL changed: pick it again |
