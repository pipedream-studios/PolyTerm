# PolyTerm

**One client for every remote connection.** PolyTerm is a cross-platform, tabbed, multi-protocol
remote connections manager for Windows, macOS, and Linux — SSH, RDP, VNC, Telnet, Serial, and
HTTP/S in one app, with a hierarchical connection tree, SFTP panel, tunnels, jump hosts,
multi-session broadcast, and a built-in MCP server so an AI agent can drive your infrastructure
alongside you.

The name: *poly* (many) + *term* (terminal/protocol endpoint) — one client, every protocol.

> **Downloads:** Grab the latest installer or portable archive from
> [Releases](https://github.com/pipedream-studios/PolyTerm/releases/latest) for Windows, Linux, and
> macOS (see [Platform support](#platform-support)), or build from source
> [below](#building-from-source).

## Why PolyTerm

- **No owned credential vault.** PolyTerm never implements its own encrypted secret store. Your
  passwords and keys live in KeePassXC, KeePass (Windows), Bitwarden, or your OS's own keychain — PolyTerm holds only a
  pointer to them. There's no bespoke crypto to audit and no second place your secrets live.
- **Protocols are modules, not special cases.** The UI never asks "is this SSH?" — it asks "does
  this session support a terminal / file transfer / graphical surface / port forwarding?" via
  capability flags. Adding a new protocol means adding one project; nothing in the app, session
  manager, or storage layer has to change.
- **The engine is headless.** `PolyTerm.Engine` has zero UI framework references and runs the same
  whether it's driven by the desktop app, the CLI, or the MCP server — three peer front ends over
  one core, not a GUI with a scripting bolt-on.
- **AI-ready by design, not by afterthought.** The MCP server is architecturally a first-class
  consumer of the engine. There is no credential-read tool and never will be — an agent can ask to
  open a connection, but there is no code path that can hand back what's inside it.

## Features

**Protocols**
- SSH — terminal, SFTP, local/remote/dynamic tunnels, jump host chaining, X11 forwarding, SSH
  agent support, keyboard-interactive auth, auto-reconnect with backoff
- RDP — FreeRDP 3 via a small native shim, on every platform (certificate trust UI, drive
  redirection, clipboard)
- VNC — managed RFB client with real pixel-format-verified rendering, auto-reconnect
- Telnet, raw TCP, and rlogin
- Serial/COM — plus automatic detection of USB-attached COM ports, surfaced as one-click
  quick-connect entries at the bottom of the connection tree
- Local shell (Windows Terminal's ConPTY on Windows, pty on Unix), opened from the menu or saved as a connection with its own
  program and arguments, such as a [remote PowerShell over WinRM](docs/powershell-remoting.md)
- HTTP/S — embedded browser tab by default (Avalonia WebView — WebView2 on Windows, WKWebView on
  macOS, WebKitGTK on Linux), with a per-profile opt-out to your system's default browser instead

**Terminal**
- From-scratch VT/ANSI emulator (DEC-compatible parser, 256-color and truecolor SGR, alternate
  screen, bracketed paste, mouse reporting, OSC title, wide-char/CJK cell support) — not a
  WebView/xterm.js wrapper, so no bundled-Chromium dependency
- Session recording to asciicast v2 or raw log, with pause/resume
- Multi-session broadcast — send the same input to every open terminal session at once, or to one
  [tab group](docs/tab-groups.md) (serial consoles are left out)
- [Multiview](docs/multiview.md) — every open terminal, or one tab group's, tiled on screen at once,
  with a switch to type in them all
- [Tab status](docs/tab-status.md) — an icon in the tab when a program such as Claude Code is working, waiting for
  you, finished or failed

**Connection management & interface**
- Hierarchical connection tree with folders and inheritance (a profile can defer host, port,
  username, or credential to its parent folder, resolved at connect time)
- Quick connect (`user@host:port` parsing, promotable to a saved profile)
- Command palette (`Ctrl+Shift+P`; `⌘+Shift+P` on macOS) — every app action, fuzzy-searchable
- Macros/snippets with variable expansion
- Import from mRemoteNG (`confCons.xml`, including encrypted passwords) and MobaXterm
  (`.mxtsessions`)
- Collapsible SFTP panel on any connected SSH session, including remote-file
  edit-in-local-editor round-tripping
- [Themes, terminal colour schemes, and icon sets](docs/themes.md) — installable from
  [PolyTerm-Themes](https://github.com/pipedream-studios/PolyTerm-Themes) or a zip file, plus
  [customisable main and SFTP toolbars](docs/toolbars.md) with drag-and-drop editing
- Companion CLI (`polyterm`) for connecting, running commands (`exec`), managing profiles and host
  keys, and attaching to live desktop sessions (`attach`)

**AI integration (MCP)**
- A local MCP server (`polyterm-mcp`) exposes connection management, terminal, SFTP, framebuffer
  (RDP/VNC screenshot/click/type/key, plus VNC resize), and embedded web page (get address/navigate/run
  script) tools, capability-scoped rather than protocol-scoped — any new protocol module gets
  terminal/file-transfer MCP support for free — with MCP Tasks for long-running calls
- A built-in skill that teaches an agent how to use those tools, for clients that support MCP's Skills extension.
  Claude Code asks before loading it
- Human-in-the-loop approval gate in front of every state-changing tool (apart from `connection_close`),
  with a configurable per-connection or global policy (prompt / allow / deny) and rate limiting
- No network-exposed endpoint — local named pipe / stdio only

Every package ships the server in an `mcp/` folder next to the app:

| Platform | Package | `polyterm-mcp` path |
|---|---|---|
| Windows | MSI, "Just me" | `%LocalAppData%\Programs\PolyTerm\mcp\polyterm-mcp.exe` |
| Windows | MSI, "Everyone" | `C:\Program Files\PolyTerm\mcp\polyterm-mcp.exe` |
| Windows | Portable zip | `<unzip dir>\mcp\polyterm-mcp.exe` |
| Linux | Tarball | `<extract dir>/mcp/polyterm-mcp` (or `~/.local/bin/polyterm-mcp` / `/usr/local/bin/polyterm-mcp` after `install.sh`) |
| macOS | `.dmg` | `/Applications/PolyTerm.app/Contents/MacOS/mcp/polyterm-mcp` |
| macOS | Tarball | `<extract dir>/mcp/polyterm-mcp` |

For Claude Code, register that path:

```bash
# Windows, in PowerShell ("Just me"; for "Everyone", use the path above)
claude mcp add polyterm -- "$env:LOCALAPPDATA\Programs\PolyTerm\mcp\polyterm-mcp.exe"
# Linux (after running install.sh; or <extract dir>/mcp/polyterm-mcp if run portably)
claude mcp add polyterm -- ~/.local/bin/polyterm-mcp
# macOS
claude mcp add polyterm -- /Applications/PolyTerm.app/Contents/MacOS/mcp/polyterm-mcp
```

For Claude Desktop, add the same path to `claude_desktop_config.json` (Settings → Developer → Edit
Config), then restart Claude Desktop. Write the path out in full, without `%LocalAppData%`:

```json
{
  "mcpServers": {
    "polyterm": { "command": "C:\\Users\\<you>\\AppData\\Local\\Programs\\PolyTerm\\mcp\\polyterm-mcp.exe" }
  }
}
```

`polyterm-mcp` is a thin bridge to the desktop app, so **PolyTerm must be running** when a tool is
called. Start order doesn't matter: it connects to the app on the first tool call, and reconnects if
PolyTerm restarts.

To have it start PolyTerm when needed, turn on **MCP → Start PolyTerm for Agents**. It is off by default.
PolyTerm then opens when an agent uses a tool, not when the agent starts, and stays open afterwards. If you quit
PolyTerm, the next tool call opens it again. Approvals work as usual.

Each user's PolyTerm has its own local pipe, which only that user can connect to, and `polyterm-mcp`
and `polyterm attach` find it without any setup:

| Platform | Pipe |
|---|---|
| Linux | The socket `/run/user/<uid>/polyterm.sock`. Without that folder, the pipe `polyterm-<uid>` (a socket in the temp folder) |
| Windows | `\\.\pipe\polyterm-<your SID>` |
| macOS | The pipe `polyterm`, a socket in your own `$TMPDIR` |

To use a different pipe, set `POLYTERM_PIPE` to its name (on Linux and macOS a full socket path also
works) for both PolyTerm and the client. `POLYTERM_MCP_PIPE_NAME` overrides it for the app only. The
app and its clients should come from the same release: older versions used the pipe `polyterm`
everywhere.

### Running scripts in a web page

`webview_invoke_script` runs JavaScript in an HTTP/S session's page, with that page's access, so in a
site you're logged in to it can do what you can. It's behind the approval gate, like
`terminal_execute`. Pass an expression (`document.title`), or statements that `return` a value.

The answer is the same on every platform: JSON, with the script's value in `result`.

| The script gives | `result` |
|---|---|
| A string, number, boolean, array or object | The same value as JSON, such as `"My page"` or `{"links": 3}` |
| `null`, `undefined`, a function, or statements with no `return` | `null` |
| A DOM element, or a promise (it isn't waited for) | Usually `{}`: return an element's text or attributes instead |
| An exception, a syntax error, or a value JSON can't hold (a `BigInt`, an object containing itself) | None: the call returns an error with the reason |

## Platform support

| Platform | Status |
|---|---|
| Windows (x64) | Full support. MSI and portable zip. |
| Linux (x64) | Desktop app, CLI, and MCP server, shipped as a portable tarball with `install.sh` (and an AUR `PKGBUILD` under `packaging/linux/aur/`). No `.deb`/`.rpm`/AppImage yet. |
| macOS (Intel, Apple Silicon) | Full support. Shipped as `.dmg` and tarball for both architectures, ad-hoc signed (not notarized). CI tests on Apple Silicon (`arm64`) and compile-checks Intel (`x64`). |

Everything except the Windows-only UI-automation tests targets plain `net10.0` and builds
cross-platform, including the Avalonia desktop app. CI builds and tests on Windows, Linux, and
macOS (Apple Silicon) on every pull request that changes more than documentation; the macOS leg also
publishes the app for Intel (`osx-x64`) as a compile check.

RDP uses a small native FreeRDP shim (`native/PolyTerm-rdp-shim`), built with CMake before
`dotnet build`; if it's missing, RDP shows as unavailable and everything else still works. On Linux
it links the system FreeRDP 3 (`apt install freerdp3-dev`), and `packaging/linux/build-turbojpeg.sh`
builds `libjpeg-turbo` for VNC Tight JPEG decoding. On Windows and macOS FreeRDP and `libjpeg-turbo`
come from vcpkg; on macOS, `packaging/macos/build-native-shims.sh` builds the RDP shim, the PTY shim
that local-shell resize needs, and `libjpeg-turbo`, all as universal binaries.

### Installing on Windows

The MSI asks who PolyTerm is for:

| | Just me | Everyone |
|---|---|---|
| **Folder** | `%LocalAppData%\Programs\PolyTerm` | `C:\Program Files\PolyTerm` |
| **Administrator** | Not needed, now or for updates | Needed, now and for every update |
| **Choose it for** | Your own computer | A shared or managed computer |

- **Some managed computers block programs in a user's own folders,** as AppLocker's default rules do. "Just me" doesn't
  work there.
- **Any program you run can change a "Just me" install,** as with the portable zip. Changing one for everyone takes an
  administrator.
- **To move from "Everyone" to "Just me",** install "Just me" and start it. It offers once to remove the copy for
  everyone, which takes an administrator, and **Help > Remove the Copy for Everyone** does it later. Anyone else who
  uses the computer loses PolyTerm too.
- **To move from "Just me" to "Everyone",** install "Everyone", then uninstall the old one in Windows Settings.
- **Either way,** your connections and settings stay. If AI tools use PolyTerm's MCP server, give them
  [its new path](#features).

To install it without any questions, for example with a deployment tool:

```powershell
# For everyone, as an administrator
msiexec /i PolyTerm-<version>-win-x64.msi /quiet
# For just the current user, as that user
msiexec /i PolyTerm-<version>-win-x64.msi /quiet MSIINSTALLPERUSER=1
```

### Installing on Linux

Extract the Linux release tarball into a private temporary directory and run the bundled `install.sh`:

```bash
TMP_DIR="$(mktemp -d)"
tar -xzf PolyTerm-<version>-linux-x64.tar.gz -C "$TMP_DIR"
"$TMP_DIR/install.sh"                 # per-user: ~/.local/opt/polyterm, ~/.local/bin, ~/.local/share
# or system-wide (/opt/polyterm, /usr/local/bin, /usr/local/share):
# sudo "$TMP_DIR/install.sh" --system
rm -rf "$TMP_DIR"
```

This symlinks `polyterm` (CLI), `polyterm-gui` (desktop app), and `polyterm-mcp` (MCP server) into
your `bin` directory and installs a `.desktop` entry and hicolor icons. To uninstall without touching
your settings in `~/.config/PolyTerm`:

```bash
~/.local/opt/polyterm/install.sh --uninstall
# or for a --system install:
sudo /opt/polyterm/install.sh --system --uninstall
```

When building from source, `./packaging/linux/build-portable-tarball.sh --install` (with optional
`--system`) builds and installs in one step, and `--uninstall` removes it. For Arch-based distros,
see [`packaging/linux/aur/README.md`](packaging/linux/aur/README.md).

**RDP on Linux** uses your distribution's FreeRDP 3 libraries (`libfreerdp-client3` and `libwinpr3`)
rather than bundling its own; without them, RDP shows as unavailable and every other protocol still
works. Some distributions ship an older FreeRDP without important security fixes — on Debian 13,
install it from `trixie-backports` (once `trixie-backports` is enabled):

```bash
sudo apt install -t trixie-backports libfreerdp3-3 libfreerdp-client3-3 libwinpr3-3
```

PolyTerm warns before an RDP connection if the system's FreeRDP is older than 3.33.1.

### Typing in an RDP session to Linux (xrdp)

If accented letters don't arrive, or punctuation comes out wrong, edit the connection and open **Advanced**:

1. Set **Keyboard Mode** to **Scancode (physical keys)**. The remote desktop's own keyboard layout then
   decides what each key types.
2. Set **Keyboard Layout** to the one that matches your keyboard. Without it, xrdp can put the desktop back on a
   US keyboard when you reconnect.

Set the Linux desktop's own keyboard to the same layout too. Until it is, the first connection after signing in
types that desktop's layout instead, and reconnecting corrects it.

Scancode works for Windows servers as well. Windows takes the layout when you sign in, so sign out of a session
that's already running for a change to take effect.

### Saving passwords on Linux

To save passwords in the OS keychain, PolyTerm needs:

- **`secret-tool`**, from the `libsecret-tools` package on Debian and Ubuntu
  (`sudo apt install libsecret-tools`). Some installs don't include it, such as Ubuntu 24.04 with
  `ubuntu-desktop-minimal`. **Remember this device** for Bitwarden needs it too.
- **A Secret Service keyring**, such as GNOME Keyring. PolyTerm saves to your default keyring.
  KWallet is untested.

On the first save, you may be asked to choose a password for a new keyring. This has been seen
signing in through xrdp on Ubuntu 24.04, where the sign-in wasn't set up to create or unlock a
keyring. The keyring belongs to your desktop, not to PolyTerm, and you may be asked to unlock it
again in later sessions. Don't leave its password blank: GNOME then stores the keyring unencrypted.

## Updates

The first time it starts, PolyTerm asks whether it may check for updates by itself. If you say yes, it asks
GitHub for the latest release when it starts and while it's open, at most once a day. **Skip This Version** stops it
mentioning that one again.

- **When it starts,** it shows the highlights if there's a newer version.
- **While it's open,** or if you've already opened a session, it says so in the status bar instead, for example
  "PolyTerm 1.8.0 is available". Click that to see the highlights and update. It mentions each version once, until you
  restart PolyTerm.
- **If a check comes due while the computer is asleep,** it's made within about 10 minutes of waking.
- **If a check fails,** for example because you're offline, PolyTerm tries again after about an hour.

**Update** in that window installs the new version:

- **On Windows, Update installs it:** PolyTerm downloads the new version, checks that it's signed by this project,
  closes, installs it and starts again. It asks first if sessions are open.
  - **MSI, "Just me":** Windows doesn't ask for anything.
  - **MSI, "Everyone":** Windows asks for permission, and needs an administrator's password if you aren't one. It says
    "Unknown publisher", because the MSI isn't code signed yet.
  - **Portable zip:** the whole folder is replaced, so PolyTerm has to be the only thing in it. If it isn't, or you
    can't change the folder, you get **Open Download Page** instead.
  - **AI tools using PolyTerm's MCP server** are disconnected, and may need restarting afterwards.
- **On macOS, Update does the same,** for `PolyTerm.app` and the portable tarball. If it fails, the old version is
  put back and opened.
  - **Saved passwords:** macOS asks again before PolyTerm can use passwords it saved in your keychain, because each
    version counts as a different app until PolyTerm has an Apple Developer ID. Choose **Always Allow**.
  - **`PolyTerm.app`:** if your account can't change the app, or it's running from the `.dmg`, you get **Open Download
    Page** instead. An update never asks for an administrator's password.
  - **Portable tarball:** the whole folder is replaced, as with the Windows zip.
  - **AI tools using PolyTerm's MCP server** should be restarted afterwards.
- **On Linux, Update does the same.** If it fails, the old version is put back and opened.
  - **Installed with `install.sh`:** the new version is installed to the same folders, with its links, menu entry and
    icons.
  - **Unpacked tarball:** the whole folder is replaced, as with the Windows zip.
  - **If your account can't change the folder,** as after `install.sh --system`, or there are other files in it, you
    get **Open Download Page** instead. An update never uses `sudo`.
  - **AI tools using PolyTerm's MCP server** should be restarted afterwards.

- **Help > Check for Updates** checks at any time, whatever you answered. It's in the command palette too.
- **Help > Check for Updates Automatically** changes your answer.
- **What's sent:** a check is a request to `api.github.com` that says only that it's from PolyTerm. It has no
  version, system details or identifier. GitHub sees your IP address, as any website does.
- **Managed machines:** `POLYTERM_NO_UPDATE_CHECK=1` turns off automatic checks and the question. A PolyTerm
  from a package manager never checks by itself (see [`docs/packaging.md`](docs/packaging.md)).

## MCP audit log

What AI agents do through PolyTerm's MCP tools is recorded in `mcp-audit.log` in PolyTerm's data folder: every call, when
it started and ended, who approved it, and the exit code of commands.

| Platform | Data folder |
|---|---|
| Windows | `%APPDATA%\PolyTerm` |
| macOS | `~/Library/Application Support/PolyTerm` |
| Linux | `~/.config/PolyTerm` |

- **Passwords are left out where PolyTerm recognises them,** and the rest is recorded as the agent sent it: commands, keys,
  typed text, web page scripts and files it writes (over 64 KB, only their size and SHA-256). In place of a secret is the
  reason it was hidden, such as `<hidden: marked by agent>`. PolyTerm hides what the agent marks as secret, the passwords
  it logs in with itself, answers to password prompts, and common forms such as `PGPASSWORD=...`.
- **It can still contain a password** that the agent didn't mark and PolyTerm didn't recognise. Check the log before
  sharing it.
- **Only you can read it** on macOS and Linux. On Windows the data folder's permissions apply.
- **It's kept for a year.** A new file is started each month and at 10 MB, and the earlier ones are renamed to
  `mcp-audit-<date>.log`. They are deleted after a year, or sooner to keep the total under 100 MB.

## Troubleshooting logs

PolyTerm saves its log to a file, however it was started. **Help > Open Log Folder** opens the folder,
which also holds crash reports:

| Platform | Folder |
|---|---|
| Windows | `%APPDATA%\PolyTerm\logs` |
| macOS | `~/Library/Logs/PolyTerm` |
| Linux | `~/.config/PolyTerm/logs` |

Each running copy of PolyTerm writes its own `polyterm-p<process ID>-<date>.log`, and starts a new
file each day and at 10 MB. Files are deleted 7 days after they were last written, and the oldest are
deleted sooner to keep the logs to about 50 MB in total. Clean-up runs when a new file is started.

A log can name the hosts you connect to and your user names, and `Debug` and `Trace` logs hold much
more, so check a log before sharing it.

Set the `POLYTERM_LOG_LEVEL` environment variable to `Trace`, `Debug`, `Information`, `Warning`,
`Error`, `Critical` or `None` to change what is logged, both in the file and in the terminal. Release
builds default to `Information`.

At `Debug` and `Trace`, PolyTerm holds back some of the VNC library's output, which includes several
lines for every screen update and one for every key press:

| `POLYTERM_LOG_LEVEL` | What the VNC library logs |
|---|---|
| `Debug` | `Information` and above |
| `Trace` | Everything, except that its message sender is held at `Information` and above |

To debug the messages sent to the server, set `POLYTERM_LOG_VNC_KEYSTROKES=1` as well as
`POLYTERM_LOG_LEVEL=Trace`. **That log contains everything you type into a VNC session, including
passwords**, so check it before sharing it.

FreeRDP, which RDP sessions use, logs into the same place, under `FreeRDP.` followed by its own name
for the part that's logging, such as `FreeRDP.com.freerdp.core`.

- It follows `POLYTERM_LOG_LEVEL`, as it was when the first RDP session was opened.
- Repeats are collapsed. In each 10 seconds, one line of FreeRDP's code gets 10 messages through (100
  at `Debug` and `Trace`), and the rest are counted and reported with the last of them. While it
  carries on, that report is all it gets.
- PolyTerm drops FreeRDP's `Debug` and `Trace` messages containing `AutoReconnectCookie`, because
  FreeRDP prints a secret for reconnecting to the session in them.
- FreeRDP's own variables still work. `WLOG_LEVEL` (`TRACE`, `DEBUG`, `INFO`, `WARN`, `ERROR`,
  `FATAL` or `OFF`) sets its level whatever PolyTerm's is, and `WLOG_FILTER` sets it for single parts,
  within what PolyTerm logs. With `WLOG_APPENDER` set, FreeRDP's log goes where that says instead,
  with nothing collapsed or dropped.

## Building from source

Requirements:

- [.NET SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 10.0.301 or later (pinned in
  `global.json`, which rolls forward to newer SDKs)
- CMake and a C compiler, for the native shims (optional: without the RDP shim, RDP shows as
  unavailable and everything else still works)
- Linux only, for the RDP shim: FreeRDP 3 dev packages. On Ubuntu/Debian:
  `sudo apt install pkg-config build-essential cmake freerdp3-dev libwinpr3-dev zlib1g-dev`
  (on Debian 13, install `freerdp3-dev` and `libwinpr3-dev` from `trixie-backports`).

```bash
git clone https://github.com/pipedream-studios/PolyTerm.git
cd PolyTerm
```

On Windows, build the full solution (to include RDP and VNC Tight JPEG decoding, build the native
libraries via `packaging/windows/checkout-vcpkg.ps1` and CMake first, as in
`.github/workflows/release.yml`):

```powershell
dotnet build PolyTerm.slnx -c Release
dotnet run --project src/PolyTerm.App -c Release      # launch the desktop app
```

On Linux and macOS, build the portable solution. It has everything except the Windows-only test
projects:

```bash
cmake -S native/PolyTerm-rdp-shim -B native/PolyTerm-rdp-shim/build && cmake --build native/PolyTerm-rdp-shim/build   # Linux RDP shim
# Linux VNC Tight JPEG (optional): packaging/linux/build-turbojpeg.sh
# macOS: packaging/macos/build-native-shims.sh instead
dotnet build PolyTerm.Portable.slnx -c Release
dotnet run --project src/PolyTerm.App -c Release      # launch the desktop app
dotnet run --project src/PolyTerm.Cli -c Release -- --help
```

Packaging is scripted under `packaging/` and wired into `.github/workflows/release.yml` on a
version tag push: a portable zip and MSI for Windows, a tarball for Linux (x64), and tarballs and
`.dmg` installers for macOS (`osx-x64` and `osx-arm64`). The macOS builds are ad-hoc signed, not
notarized, so the first launch needs System Settings → Privacy & Security → **Open Anyway** (or
`xattr -dr com.apple.quarantine /Applications/PolyTerm.app`).

## Documentation

| Doc | Covers |
|---|---|
| [`docs/polyterm-spec.md`](docs/polyterm-spec.md) | Vision, design principles, full roadmap, and per-milestone status |
| [`docs/architecture.md`](docs/architecture.md) | How the layers fit together, project-by-project |
| [`docs/protocols.md`](docs/protocols.md) | How to add a new protocol module |
| [`docs/storage.md`](docs/storage.md) | Profile/settings/credential storage model |
| [`docs/ssh-keys.md`](docs/ssh-keys.md) | Which SSH keys PolyTerm signs in with, and the SSH agent |
| [`docs/powershell-remoting.md`](docs/powershell-remoting.md) | Remote PowerShell on Windows hosts, over SSH or WinRM |
| [`docs/keepass.md`](docs/keepass.md) | Setting up KeePass and KeePassRPC so PolyTerm can pair with them (Windows) |
| [`docs/keepassxc.md`](docs/keepassxc.md) | Setting up KeePassXC so PolyTerm can pair with it, and giving entries URLs |
| [`docs/vault-clients.md`](docs/vault-clients.md) | How to add a new vault app |
| [`docs/themes.md`](docs/themes.md) | UI themes, terminal colour schemes, and the themes repository |
| [`docs/icon-sets.md`](docs/icon-sets.md) | The icon set format, its limits, and updating the Lucide set |
| [`docs/toolbars.md`](docs/toolbars.md) | The saved toolbar layout format and its rules |
| [`docs/tab-groups.md`](docs/tab-groups.md) | Grouping tabs under a name and a colour |
| [`docs/tab-status.md`](docs/tab-status.md) | The icon that shows what a tab's program is doing, and which programs send it |
| [`docs/multiview.md`](docs/multiview.md) | Showing several terminals at once, and typing in them all |
| [`docs/status-bar.md`](docs/status-bar.md) | What the status bar shows, and the credential vault item |
| [`docs/testing.md`](docs/testing.md) | Testing strategy and what's verified vs. still open |
| [`docs/packaging.md`](docs/packaging.md) | For packagers: the marker file that leaves updates to the package manager, and how PolyTerm knows how it was installed |
| [`docs/releasing.md`](docs/releasing.md) | The steps for cutting a release, including the (not yet used) AUR update |

## Contributing

See [`CONTRIBUTING.md`](CONTRIBUTING.md) for how to report a bug, suggest a change or open a pull request.
Questions, ideas and anything that needs deciding first go in
[Discussions](https://github.com/pipedream-studios/PolyTerm/discussions). Issues are for bugs and work that's
ready to start.

Report security problems privately, not in an issue: see [`SECURITY.md`](SECURITY.md).

## License

PolyTerm is free software: you can redistribute it and/or modify it under the terms of the GNU
General Public License as published by the Free Software Foundation, either version 2 of the
License ([full text](LICENSE)), or (at your option) any later version (GPLv3 text:
https://www.gnu.org/licenses/gpl-3.0.html). Every package has the full text too, in `LICENSE.txt`
beside the app.

PolyTerm comes with no warranty, and you use it at your own risk. See
[`DISCLAIMER.md`](DISCLAIMER.md).

The outline icon set is from [Lucide](https://lucide.dev) (ISC; the icons that came from Feather
are MIT). Both notices are in
[`Lucide-LICENSE.txt`](src/PolyTerm.App/Assets/IconSets/Lucide-LICENSE.txt), which ships with the
app in its `licenses` folder.

VNC Tight JPEG decoding uses [libjpeg-turbo](https://libjpeg-turbo.org/) (IJG and Modified 3-clause
BSD). This software is based in part on the work of the Independent JPEG Group. The licence notices
are in [`libjpeg-turbo-LICENSE.txt`](src/PolyTerm.App/Assets/libjpeg-turbo-LICENSE.txt), which ships
with the app in its `licenses` folder. It uses [libspng](https://libspng.org)
(BSD 2-clause and libpng 2.0; notice in [`libspng-LICENSE.txt`](src/PolyTerm.App/Assets/libspng-LICENSE.txt)) and
[zlib](https://zlib.net).

On Windows and macOS, PolyTerm ships [FreeRDP](https://www.freerdp.com) and
[OpenSSL](https://www.openssl.org) (both Apache 2.0), and [cJSON](https://github.com/DaveGamble/cJSON)
(MIT). Their notices, and those of the .NET runtime and every other library PolyTerm ships, are in the
`licenses` folder too. [`docs/packaging.md`](docs/packaging.md#licence-notices) lists them.
