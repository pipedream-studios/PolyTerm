# Architecture

A map of how PolyTerm is put together. For the original design rationale and roadmap, see
[`polyterm-spec.md`](polyterm-spec.md); for known gaps see the GitHub issues. For how to add
a new protocol module, see [`protocols.md`](protocols.md); for how profiles, settings, and
credentials are stored, see [`storage.md`](storage.md).

## Layering

```
PolyTerm.Cli        PolyTerm.Mcp           PolyTerm.App (Avalonia UI) + PolyTerm.App.Surfaces
     |   \               | (named pipe)       /        \        (Terminal / Framebuffer / Web)
     |    \ (named pipe) +-------------------+          \
     |     +---------------------------------+           |
     v                                       v           |
  PolyTerm.Engine <--------------------------+           |
        |                                                |
  PolyTerm.Engine.Abstractions <-------------------------+  (also referenced by PolyTerm.Mcp)
        |
   ---------------------------------------------------------------------------
   |          |        |        |          |                     |          |
  Ssh   LocalShell RdpFreerdp  Vnc    Telnet/Raw/Rlogin        Serial    Web (http/https)
   |          |                          |                        |
   ---------------------------------------------------------------
                        |
                  Terminal surface:
             PolyTerm.Terminal.Emulation
             (Ssh/LocalShell/Telnet/Raw/Rlogin/Serial only —
              Rdp/Vnc render their own pixels, Web has an embedded browser)
```

- **`PolyTerm.Engine.Abstractions`** — every contract and shared model (`IProtocolSession`,
  `ITerminalChannel`, `IFramebufferChannel`, `IWebChannel`, `INativeHostChannel`, `IProfileStore`,
  `ICredentialProvider`, `ConnectionProfile`, `SessionContext`, `SessionState`,
  `ProtocolCapabilities`, ...). No implementation, no Avalonia reference. This is the vocabulary
  every other layer speaks. `PolyTerm.Mcp` and `PolyTerm.App.Surfaces` reference this layer
  directly (not `PolyTerm.Engine`).
- **`PolyTerm.Engine`** — the concrete, headless engine: `SessionManager`, `ProfileStore` (SQLite),
  `HostKeyStore` (SQLite), `TofuHostKeyPolicy`, `ProtocolRegistry`, and the built-in credential
  providers (`OsKeychainProvider`, `KeePassProvider`, `KeePassXcProvider`, `BitwardenProvider`). Registered via
  `EngineServiceCollectionExtensions.AddPolyTermEngine(...)`; an external vault has its own extension, called
  from its `VaultDefinition` in `PolyTerm.App/Vault` (`VaultRegistry`, see [`storage.md`](storage.md#providers)).
  The definition also makes the chosen vault's live part (`ActiveVault`), watched by `VaultStatusMonitor` (with
  `KeyringStatusMonitor`/`LinuxKeyring` alongside it on Linux). Vault Provider builds each vault's panel from the
  definition too. Optional provider capability interfaces (`ICredentialLookup`, `ICredentialDescriber`,
  `ICredentialMatcher`, `ICredentialBrowseNotice`, `ICredentialWriter`) let the picker and dialogs adapt to each
  vault. [`vault-clients.md`](vault-clients.md) says how to add a vault.
- **Protocol modules** — ten `IProtocolDescriptor` implementations across seven projects today
  (`PolyTerm.Protocols.Ssh`, `.LocalShell`, `.RdpFreerdp`, `.Vnc`, `.Telnet` — telnet/raw/rlogin, three
  descriptors in one project — `.Serial`, `.Web` — http/https, two descriptors in one project).
  Each registers itself via its own `AddPolyTermXyz()` extension. Adding protocol N+1 means adding
  one new project (or descriptor, if it fits an existing project's theme); nothing in the engine,
  session manager, or storage layer changes. See [`protocols.md`](protocols.md) for the full guide,
  worked against real examples of every surface kind, not just `Terminal`.
- **`PolyTerm.Terminal.Emulation`** — a from-scratch VT/ANSI parser (Paul Williams state machine)
  and cell-grid terminal emulator, consumed by any protocol whose surface is `SurfaceKind.Terminal`
  (six of the ten descriptors — RDP and VNC render pixels instead, and HTTP/HTTPS use an embedded web view by default).
  After a resize it wraps the main screen and the scrollback again at the new width. Rows scrolled off come back
  when there is room, except where Windows' console layer is in between (a local shell on Windows, or SSH to a
  Windows computer): that draws its whole screen again, over whatever came back.
- **`PolyTerm.Protocols.LocalShell`** — on Windows a shell runs in the console layer (ConPTY) from Windows Terminal,
  `conpty.dll` and `OpenConsole.exe` beside `PolyTerm.exe`, because the one in Windows drops some answers programs ask
  a terminal for (#884). If it can't start, ends at once or ends by itself later, local shells use Windows' own until
  PolyTerm restarts. `ConPtyTerminal.Start` chooses, and the log says which one a shell got. An SSH session to a Windows
  computer always has that computer's own.
- **`PolyTerm.App` + `PolyTerm.App.Surfaces`** — the Avalonia desktop UI. `App.Surfaces` hosts one
  rendering control per `SurfaceKind`: `TerminalSurface` (`ITerminalChannel`, VT-aware) and
  `FramebufferSurface` (`IFramebufferChannel`, blits RDP's and VNC's decoded RGBA32 bytes into a
  `WriteableBitmap` — cross-platform, no native control embedding). `SurfaceKind.NativeHost`/
  `INativeHostChannel` still exist for a protocol that wants to reparent a real native window handle
  in (RDP used this via the Windows MSTSC ActiveX control before moving to FreeRDP/`Framebuffer`),
  but nothing currently implements them. `WebSurface` (`IWebChannel`) holds an embedded browser, which is
  destroyed, and its page with it, once it leaves the window. `WebTabPages` therefore keeps each open web tab's
  page in the window, hidden while another tab is active; never put one in the tab's own content, which is built
  again each time the tab is shown. It also gives the page the keyboard when its tab is opened or selected, except
  while someone moves along the tabs with the arrow keys. A dialog that is open keeps the keyboard until it closes.
  The browser takes keys through a native window of its own, so focusing another control isn't always enough to stop
  them going to the page, and on macOS a page that focuses itself takes them: see `X11WebKeyboard`,
  `Win32WebKeyboard` and `MacWebKeyboard`. While a page on macOS shows an autocorrect suggestion, macOS drops the press
  of a click elsewhere in the window, and Avalonia only gets the release. `DroppedClickWatcher` notices, and `MacMouse`
  sends the click again. On Linux, WebKitGTK crashes PolyTerm's exit once a web tab has been opened unless its pages
  are closed before Avalonia's dispatcher stops and its exit handler is skipped: see `LinuxWebExit`.
  `SessionSurfaceTemplateSelector` picks the right one off `SessionTabViewModel.Surface`, so the App
  never special-cases a protocol id to decide how to render it. `PolyTerm.App` hosts the windows,
  view models, the app's own DI composition root (`AppCompositionRoot`), and the MCP named-pipe
  bridge (`McpBridge/` — see below). `MainWindow` delegates most feature logic to focused helpers
  under `Views/`: `WindowQuitting`, `WindowUpdates`, `WindowVault`, `WindowConnections`,
  `WindowToolbars`, `WindowImports`, `WindowMacros`, `WindowFocus`, and `WindowFit`. Other App
  subsystems include:
  - **Actions, menus, toolbars & palette** (`Actions/`, `CommandPalette/`): `ActionRegistry`,
    `MenuBarLayout`/`MenuBarBuilder`/`NativeMenuMirror`, `ToolbarLayoutStore`/`ToolbarEditor`,
    `CommandPaletteFilter` ([`toolbars.md`](toolbars.md)).
  - **Themes, terminal schemes & icons** (`Themes/`, `Icons/`): `ThemeManager`/`ThemeLoader`/
    `ThemeRepository`, `TerminalSchemes`/`TerminalSchemeLoader`, `IconLibrary`/`IconSetLoader`
    (paths, glyphs, PNG, and the custom SVG pipeline below; [`themes.md`](themes.md),
    [`icon-sets.md`](icon-sets.md)).
  - **Auto-update & release verification** (`Updates/`): `UpdateChecker`, `Updater`,
    `SignedChecksums` (Ed25519 keys from `packaging/release-keys/`), per-OS `IUpdateInstaller`
    implementations, `PackageInstall`, `EveryoneCopy` ([`packaging.md`](packaging.md),
    [`releasing.md`](releasing.md)).
  - **Recording, macros, imports, serial & diagnostics:** `Recording/` (asciicast v2 and raw),
    `Macros/` (`MacroStore`, `MacroExpander`), `Import/` (mRemoteNG with AES-GCM password
    decryption, MobaXterm), `Serial/` (USB COM port watchers for Windows/Linux/macOS), detached
    sessions (`DetachedSessionsDialog`), and `AppLogging`/`FileLog`/`CrashLog`/`ExitWatchdog`/
    `LinuxFreeRdpVersionCheck`.
- **`native/` & `tools/`** — native code and repo utilities: `native/PolyTerm-rdp-shim` (FreeRDP 3 C
  shim), `native/PolyTerm-pty-shim` (macOS `TIOCSWINSZ` resize shim), bundled `libjpeg-turbo` (VNC
  Tight JPEG), vendored Windows `vcxsrv` (`BundledX11Server` for SSH X11 forwarding), and the
  `tools/IconImport` and `tools/ThemeCheck` utilities.
- **`PolyTerm.Cli` / `PolyTerm.Mcp`** — alternative front-ends over the same engine. The CLI exists
  partly as an architectural enforcement mechanism: if a feature can't be exercised without the
  GUI, the engine isn't actually headless; `polyterm attach` (`AttachPipeClient`) also connects to
  the running desktop app over the same named pipe as MCP. The MCP server (`polyterm-mcp`) is a thin
  stdio JSON-RPC transport — it references only `PolyTerm.Engine.Abstractions`, holds no engine
  state itself, and talks to the running desktop app over the named pipe (`PolyTerm.App/McpBridge/`,
  where the real tool logic actually lives) rather than embedding the engine, so an AI agent can
  drive whatever session the user already has open, or open a new one by name via `connection_open`
  (see [MCP bridge & approval gate](#mcp-bridge--approval-gate) below).

## Core principles

1. **The engine is headless.** Nothing in `Engine`, `Engine.Abstractions`, or a protocol module
   references Avalonia. Anything that needs a window handle or render surface lives in the App
   layer behind `ITerminalChannel`/`IFramebufferChannel`/`IWebChannel`.
2. **Capabilities, not assumptions.** The UI never asks "is this SSH?" — it asks "does this session
   support file transfer?" via `IProtocolSession.FileTransfer is not null`, or "does this protocol
   support port forwarding?" via `ProtocolCapabilities.PortForwarding`. See
   [Capability model](#capability-model) below.
3. **In-process now, boundary-ready later.** Every engine interface is async and event-driven so a
   future daemon/IPC boundary between the engine and the App could be inserted without redesigning
   the contracts (this is why sessions are handed around as interfaces, never concrete types).
4. **Secrets never touch the UI layer in plaintext.** The App asks for a profile by id; the engine
   resolves credentials internally and hands the protocol module only what it needs, when it needs
   it (see [`storage.md`](storage.md#credentials)).

## Session lifecycle

```
ConnectionProfile (SQLite)
        |
  IProfileStore.ResolveAsync(id)         — applies folder inheritance
        |
  ISessionManager.OpenAsync(profileId)   — or OpenDirectAsync(profile) for transient profiles
        |
        |-- resolve profile's own credential (ICredentialProvider)
        |-- resolve jump-host chain + each hop's credential (SSH only, via Settings["jumpHostProfileId"])
        |-- build SessionContext (Profile, Credential, JumpChain, HostKeyPolicy, RefreshCredentialsAsync)
        |
  IProtocolRegistry.Find(profile.ProtocolId).CreateSession(ctx)
        |
  IProtocolSession.ConnectAsync()
        |
        v
  SessionState.Connecting -> Connected
                                |
                    (unexpected disconnect)
                                |
              protocol declares Reconnect? --- no --> Faulted
                                |
                               yes
                                |
                                v
                        SessionState.Reconnecting
                     (backoff retry loop, re-resolving
                      fresh credentials each attempt)
                                |
                        success -> Connected
```

`SessionManager` resolves credentials exactly once per connect attempt, hands them to the protocol
module synchronously, and disposes them (zeroing the underlying buffers) in a `finally` regardless
of outcome — a protocol module must not cache `SessionContext.Credential` beyond the initial
`ConnectAsync` call. SSH, which supports `ProtocolCapabilities.Reconnect`, instead calls
`SessionContext.RefreshCredentialsAsync` again for every reconnect attempt, since the original
material is already zeroed by the time a reconnect is needed.

VNC also reconnects, but `MarcusW.VncClient` does it, every 5 seconds without limit, and `VncSession` shows
it as `Reconnecting` (issue #900). When the server asks for a password, `VncSession` gets the current one from
`RefreshCredentialsAsync`, or uses the last one if that fails or the login was typed. If the server refuses it,
reconnecting stops and the session ends as `Faulted` with that as the reason (issue #916). The MCP
`framebuffer_*` tools refuse to work on a session in that state, as its picture is an old one and input
is dropped. `VncKeepAlive` makes the system notice a server that vanished without closing the connection,
after about a minute.

`SessionManager.OnSessionStateChanged` only reacts to `SessionState.Closed`/`Faulted` — a session in
`Reconnecting` stays registered and its tab survives in the App with no special-casing required
there, which is why introducing the `Reconnecting` state required no changes to how the session
table or the UI's tab-close logic work. `SessionClosed` carries `EndedByRequest` (true when
`CloseAsync` asked for the end, false when the session ended on its own) so the App can keep an
ended terminal tab open, read-only, when View → Keep Ended Sessions Open is enabled (issue #351).

`MainViewModel` keeps the open tabs, but adds, groups and replaces them through `TabGroups`, which keeps
each [tab group](tab-groups.md)'s tabs together (issue #723). The engine knows nothing of groups: `BroadcastTarget` turns the group picked in the broadcast bar into
session IDs for `BroadcastInputAsync` as it sends (issue #725). [Multiview](multiview.md) shows several terminals at once
(issue #607): `MultiviewHost` swaps the tab control's content for the tiles, as a terminal must never be on show twice.

Quitting ends every session. `MainWindow.OnClosing` is where every way to quit meets, so `WindowQuitting` asks there
first when sessions are open (issue #701), unless View → Ask Before Quitting is off, an update has already asked, or the
computer is shutting down. Because the answer can be no, nothing may be stopped on `ShutdownRequested`, which is raised
before it: `App` stops its services on `Exit`.

## Capability model

`IProtocolDescriptor.Capabilities` is a `[Flags] ProtocolCapabilities` bitmask. `IProtocolSession`
exposes one nullable accessor per capability (`Terminal`, `FileTransfer`, `Framebuffer`, `Tunnels`,
`NativeHost`, `Web`) that returns null when the underlying protocol doesn't support it — the App checks the
accessor, never the protocol id. Today's ten protocol descriptors (across seven projects):

| Protocol | Id | Surface | Capabilities |
|---|---|---|---|
| SSH | `ssh` | Terminal | Terminal, FileTransfer (SFTP), PortForwarding, X11Forwarding, Exec\*, InputBroadcast, Recording, Reconnect |
| Local shell | `local-shell` | Terminal | Terminal, InputBroadcast, Recording |
| RDP | `rdp` | Framebuffer | GraphicalDesktop |
| VNC | `vnc` | Framebuffer | GraphicalDesktop, Reconnect |
| Telnet | `telnet` | Terminal | Terminal, InputBroadcast, Recording |
| Raw TCP | `raw` | Terminal | Terminal, InputBroadcast, Recording |
| Rlogin | `rlogin` | Terminal | Terminal, InputBroadcast, Recording |
| Serial | `serial` | Terminal | Terminal, Recording (no InputBroadcast — a serial line usually addresses one physical device) |
| HTTP / HTTPS | `http`, `https` | WebView | WebContent (embedded browser tab by default; falls back to external system browser when `openExternally` is set) |

\*`X11Forwarding` is implemented (`PolyTerm.Protocols.Ssh/X11/`, including vendored Windows VcXsrv);
`Exec` is declared but has no dedicated exec channel (the CLI `exec` command writes to `Terminal` instead).

### Surface kinds

`IProtocolDescriptor.Surface` (`SurfaceKind`) tells the App which rendering control to build for a
session, independent of `Capabilities` (`GraphicalDesktop` covers both RDP and VNC, which now share
the same `Framebuffer` surface):

- **`Terminal`** — VT-aware, bound to `IProtocolSession.Terminal`. The majority of protocols (six of
  ten) — anything that's fundamentally a byte stream.
- **`Framebuffer`** — the protocol streams decoded pixel bytes (`IFramebufferChannel.RegionUpdated`;
  both current implementations use `FramebufferFormat.Rgba32`) and the App blits them into a `WriteableBitmap`. Cross-platform by
  construction. Both current consumers reimplement their client library's own rendering rather than
  embedding it: `VncFramebufferChannel` bridges `MarcusW.VncClient`'s own `IRenderTarget` callback
  into this (see [`testing.md`](testing.md) for a real pixel-format bug this abstraction
  surfaced and fixed), and `RdpFreerdpFramebufferChannel` decodes frames delivered by the
  `native/PolyTerm-rdp-shim` C shim around FreeRDP. VNC also replaces the library's two background
  threads (`VncProtocolImplementation`, issue #374): in 1.0.0-alpha4, closing a connection with the
  originals either crashes the process or never completes. Check this still holds before changing the
  library version.
- **`WebView`** — an embedded browser tab (`WebSurface`, bound to `IProtocolSession.Web` /
  `IWebChannel`, backed by WebView2 on Windows, WKWebView on macOS, and WebKitGTK on Linux). Used by
  HTTP and HTTPS by default (`WebTabPages` keeps each open page alive in the visual tree).
- **`NativeHost`** — the protocol module owns a real, opaque native window and the App just embeds
  it (Win32 `SetParent`-style reparenting) — "the OS or a native library renders it," not "PolyTerm
  renders it." RDP used this via the Windows MSTSC ActiveX control before moving to FreeRDP/
  `Framebuffer` for cross-platform support; the abstraction remains but currently has no consumer.
- **`External`** — no App-owned surface at all. Used by HTTP/HTTPS when `Settings["openExternally"]`
  is true: `ConnectAsync` calls `Process.Start` against the system browser and leaves every
  capability accessor null; `MainViewModel.OnSessionOpened` recognizes that shape, skips adding a
  tab, and disposes the session immediately rather than special-casing `http`/`https`.

## SVG icons

A theme's icon set can name SVG files ([`icon-sets.md`](icon-sets.md#svg-files) has the format, what is
supported and the limits). They are drawn by PolyTerm's own reader and painter, in
`PolyTerm.App/Icons/Svg/`, not by an SVG library. A library would have had to be trusted with files from
anywhere, and none of them drew luminance masks, filters and blend modes the way the icon packs use
them (the spike's results are on [#571](https://github.com/pipedream-studios/PolyTerm/issues/571)).

```
icons/x.svg bytes   IconImageReader        read at set load, kept as bytes (128 KiB cap)
        |
  IconLibrary.Use(set)  -> IconSet.ReadSvgs()   first use of the set: SvgReader -> SvgDocument (small tree)
        |                                       a refusal rejects the set; the theme gets classic
  IconPresenter  -> SvgIconControl              one per icon on screen; currentColor = the presenter's brush
        |
  DrawingContext.Custom(SvgDrawOperation)       Avalonia's render thread
        |
  SvgPainter  on the SKCanvas under Avalonia    ISkiaSharpApiLeaseFeature
```

- **`SvgReader` (`SvgXml`, `SvgStyleSheet`, `SvgValues`, `SvgPath`, `SvgColors`, `SvgReader.Effects`)** reads the file once into a small
  tree (`SvgTypes.cs`). The XML reader skips DTDs, has no resolver and a character cap. Every limit in
  `SvgLimits.cs` is checked while reading, and anything unsupported throws `SvgRefusedException` with the
  file and the element or property, so a file is refused whole, never drawn in part. The reader also
  records whether the file sets its own `color`, uses `currentColor` and has fixed colours
  (`SvgDocument.SetsOwnColor`, `FollowsThemeColor`, `HasFixedColour`): `ThemeManager` uses them to warn
  about an `iconColors` entry that does nothing, and `IconPresenter` to decide whether a disabled icon fades.
- **`SvgPainter`** draws the tree on the Skia canvas, in the icon's size and fitted inside it. It keeps a
  layer budget (400 times the icon's area in pixels, at most 64 million) and returns `OverBudget`, with
  the canvas as it was, when a file would cost more: `IconPresenter` then marks the icon broken and shows
  its fallback glyph. It draws on the render thread, with no bitmap cache, so it is sharp at any scale.
- **A theme switch** changes the `currentColor` the presenter hands the control, which then only needs a
  redraw. The tree isn't read again.
- **The direct `SkiaSharp` reference.** Avalonia's own drawing API has no luminance masks or filter
  graph, so the painter draws on `SKCanvas`, which needs `SkiaSharp` (and `Avalonia.Skia`) in the app
  project. **`SkiaSharp` is pinned to the version `Avalonia.Skia` depends on** (`Directory.Packages.props`),
  because Avalonia's drawing and ours share one native library. Dependabot ignores it. When Avalonia is
  updated, look at what `Avalonia.Skia` now depends on and move the two together.
- **Tests** are in `tests/PolyTerm.App.Tests/`: the reader and painter's cases, the hostile files
  (generated in code, with a time limit), the whole refusal message for each reason, and golden icons from
  MIT and ISC licensed packs with a reference drawing each, in `SvgGoldens/` (its README gives the source
  and licence of each pack). The headless test app has no Skia renderer, so the painter is tested by
  drawing on an `SKSurface` of the test's own, and icons in a real window are checked by hand.

## Threading model

Engine events (`StateChanged`, `ErrorOccurred`, `ITerminalChannel.OutputReceived`, etc.) fire on
engine threads — the engine never calls `Dispatcher`. Every App-layer subscriber marshals to the UI
thread itself (`Avalonia.Threading.Dispatcher.UIThread.Post(...)`), e.g.
`SessionTabViewModel.OnStateChanged`. `SshSession`'s reconnect loop runs on a background
`Task.Run` and calls `SetState`/raises events from there — this is why every subscriber must
dispatch rather than assume it's already on the UI thread.

## MCP bridge & approval gate

```
MCP client (e.g. Claude Code)
        | stdio, JSON-RPC: MCP 2026-07-28, or an earlier revision for older clients
  polyterm-mcp.exe (PolyTerm.Mcp — thin transport, no engine state of its own)
        | named pipe, one per user (name from McpPipe in Engine.Abstractions)
  McpPipeServer > McpBridgeService > Tools/ (PolyTerm.App/McpBridge — real tool logic lives here, not in PolyTerm.Mcp)
        |-- read-only tools (session_list, connection_list, terminal_read, sftp_list/read,
        |   framebuffer_screenshot, webview_get_url) and connection_close ----> ISessionManager / IProtocolSession, ungated
        |-- state-changing tools (connection_open, terminal_execute, terminal_send_keys,
        |   sftp_write/delete/rename, framebuffer_click/type/key/resize,
        |   webview_navigate/invoke_script) -------------> IApprovalGate.CheckAsync first
        |-- connection_create --------------------------> IApprovalGate.AskForConnectionAsync (the dialog is the approval)
        v
  ApprovalGateService: per-connection Settings["mcpPolicy"], else AppSettings.McpApprovalPolicy,
  else Prompt (blocks on a real ConfirmDialog on the UI thread, one dialog at a time)
```

The app's side, in `PolyTerm.App/McpBridge`:

| Class | What it does |
|---|---|
| `McpBridgeService` | Starts and stops the bridge, runs each call, keeps the tasks and the audit log. The list of which method runs what is in `RunCallCoreAsync` |
| `McpAuditLogger` | Writes `mcp-audit.log`: see "The audit log" below |
| `McpPipeServer` | Accepts up to four clients, reads their requests and writes the answers: order, cancelling, the rate limit, and retrying a pipe that can't be created |
| `Tools/` | What the calls do, a class for each group: `McpConnectionTools`, `McpTerminalTools`, `McpSftpTools`, `McpFramebufferTools`, `McpWebTools`, and `McpAttachTools` for `polyterm attach` |
| `McpSessionTracker` | The sessions open in the app, each a `SessionEntry` with its recent output |
| `Approval/McpApprovalCheck` | Asks the approval gate for the tools, under the policy that applies now. Its prompt closes if the client leaves, and nothing waits for it once the bridge is stopping |

**Stopping** ends the pipe server first, because its clients can start calls until then. Next come calls that became tasks,
and the session tracker last. PolyTerm waits up to 2 seconds for this as it exits: on macOS and Linux the pipe is a
socket file, left behind if the process ends before the pipe is closed (#226). This blocks the UI thread, so a call
waiting for an approval prompt or the `connection_create` dialog ends at once, without an approval, and not when the
dialog has closed, which needs that thread too (#924).

An action on an open session is checked against the policy as it stands now (#369), not the copy of the
profile the session was opened with. For a saved connection the bridge reads `mcpPolicy` from the store
before each check, so editing the connection applies without reconnecting, and if the store can't be
read the action doesn't run. A session that was never saved (Quick Connect, local shell, detected COM
port) keeps its own settings; `SessionEventArgs.IsSaved` is what tells it apart from a connection
deleted while open. A deleted one is denied if the session's own settings resolve to `Deny`, and
prompts otherwise. The bridge has only the settings from when the session opened to go on, so a `Deny`
set after that doesn't outlast the connection being deleted: its next action prompts.

`McpBridgeService` never called `ISessionManager.OpenAsync` at all until `connection_open` was
added — every tool before that only ever *observed* sessions the GUI had already opened, tracked in
`McpSessionTracker`'s `Dictionary<Guid, SessionEntry>`, populated by subscribing to `SessionOpened`/`SessionClosed`.
`connection_open` resolves a saved profile by name (case-insensitive exact match, else substring match;
if several match, a clear error lists them with host and folder, because names needn't be unique, #836) or by exact `profile_id`, then
calls `OpenAsync` like the GUI does — the resulting session shows up as a real tab automatically,
since `MainViewModel` subscribes to the same `SessionOpened` event. A connect that fails never raises
it, so the bridge also tells the window through `McpConnectionReporter` (#358): the status bar shows the
attempt, and a failure shows in the error banner, marked `MCP:`. A later successful connection doesn't
clear that banner.

### Starting PolyTerm (#195)

With MCP → Start PolyTerm for Agents on, a tool call that finds nothing on the pipe starts the app (`AppStarter` in
PolyTerm.Mcp). It is off by default, because opening a window is a visible side effect.

- **The setting** is `mcpStartApp` in `settings.json`. `polyterm-mcp` reads it from the file, for each call that has to
  connect, because the app isn't there to ask. `McpStartApp` in Engine.Abstractions holds the names for both.
- **Which PolyTerm:** the one in the folder above `mcp/`, as in every package. `PATH` isn't searched.
- **One at a time:** `mcp-start.lock` in the data folder is held from before the start until the pipe answers, so two
  agents don't open one each. A PolyTerm that is running but not answering is waited for, not started again.
- **Detached:** it has to outlive the agent and mustn't write to the MCP stream. Windows starts it through the shell,
  Linux with `setsid`, macOS with `open`, or in a process group of its own when it's not in an `.app`.
- **Environment:** the variables Claude Code sets for its child processes, a session token among them, are removed, or
  the user's local shells would get them.
- **The app opens the pipe once its window is open.** A session opened before that would have no tab.
- **Linux needs `DISPLAY`.** An MCP client that doesn't pass it on gets an error that says so.

### The audit log (#831)

`mcp-audit.log` in the data folder says what MCP clients did, as one JSON object a line.

- **Two entries for a call,** `start` with what was asked and `end` with how it went, tied together by `call`. If the app
  crashes in between, only the first is there.
- **The end entry** has `success` and `error`, the `approval` decision (null if none was made), and for
  `terminal_execute` its `exit_code`, `timed_out` and `interrupted`. For `connection_open` it names the session opened.
- **`McpAuditCall.Current`** is the call that code runs for, so that `McpApprovalCheck` can record a decision with it. The
  Ctrl+C that cancels a task is a call of its own, with its own approval.
- **Not logged:** `task_get` unless it fails, because a client asks every few seconds.
- **Logged when its turn has come,** not when it's read, because a call may have to wait for earlier ones, and those decide
  whether the terminal is at a password prompt.
- **The app log's "MCP approval" line** gives the call's ID and not what was asked, so that only one file has to leave
  out secrets.
- **Only secrets are left out** (`McpCallSecrets`), each replaced by why, such as `<hidden: marked by agent>`. The same
  checks apply to every parameter and to the error:

  | Check | Where it comes from |
  | --- | --- |
  | Marked by the agent | The tool's `secrets` parameter |
  | A password PolyTerm uses | `SessionManager` adds each saved or typed login to `KnownSecrets`, which keeps only hashes |
  | Typed at a password prompt | `terminal_send_keys` while the terminal's last line looks like one, up to the first Enter |
  | Looks like a secret | The patterns in `McpSecretForms`: `PGPASSWORD=`, `user:…@`, private keys, token formats |
  | Hidden earlier in this session | Any of the above but the second, from 6 characters. By form only if it has 8 and a digit, as it could be a word |

- **A call that marks wrongly isn't run:** if a marked value isn't in it exactly (its quotes are escaped, say), the secret
  would be logged. Nor is one that marks a whole command, script, address or path, which would hide what was done.
- **Known limits.** A secret that isn't marked and that no other check recognises is logged, as is one typed a key at a
  time with `framebuffer_key`. An agent can hide something by marking it, but the log says that the agent did.
- **File content** over 64 KB is logged as its size and SHA-256.
- **`polyterm attach`** is a person typing, a key at a time, so only the number of characters is logged.
- **Size and age.** At 10 MB, or when its first entry is a month old, the file is renamed to `mcp-audit-<date>.log`.
  Those are deleted a year after they were last written, and the oldest sooner to keep everything under 100 MB.
- **Two copies of the app** can share the file. Each opens it for one entry at a time and tries again if it's locked.

### Connections suggested by an agent (#196)

`connection_create` stores nothing itself. It opens the New Connection dialog with the agent's values filled in, and the
user saving it is the approval. It returns the connection as saved, which may differ from the suggestion.

- **An agent can't choose the login,** not even by naming a vault entry. With a password login the server receives the
  password, so an agent that chose both could send a saved password to any server. `NewConnectionDraft` takes only
  protocol, name, host, port, username, an existing folder and a private key path. Anything else is an error, and its
  value isn't written to the audit log.
- **Nothing is inherited from the folder** unless the user ticks it, because a folder can supply a login.
- **Policy.** There is no connection yet to have its own, so only the app-wide one counts. `Deny` refuses the call;
  `Allow` shows the dialog like `Prompt` does.
- **The dialog says that an agent filled it in,** and which fields. Enter doesn't save it, because it can open while the
  user is typing somewhere else. It takes its turn with the approval prompts, one at a time.
- **There is no `connection_update`** (decided 2026-12-30): changing the host of a connection that has a login would send
  that login somewhere new.
- **As a task** it works like `connection_open` (below). Cancelling closes the dialog, unless the user has just saved:
  then the client gets the connection.

### Protocol versions (#823)

`polyterm-mcp` is its own small MCP server rather than built on the C# SDK. It serves two kinds of client side
by side, and `McpRequestContext.Read` decides for each request, not for each connection:

| | Modern (2026-07-28) | Legacy (`initialize`) |
|---|---|---|
| Recognised by | The version and capabilities in the request's `_meta` | Anything else |
| Versions | `server/discover` lists them; any other gets `-32022` | Agrees to 2024-11-05, 2025-06-18 and 2025-11-25, and answers 2024-11-05 to anything else |
| Results | Add `resultType`, the server's name and version, and cache hints on lists | Unchanged |
| A tool that fails, a denial included | A result with `isError` and the reason as text | JSON-RPC error `-32000` with the reason |
| A message with no readable `id` | An error without an `id` | No answer |

An unknown method (`-32601`), bad parameters or an unknown tool (`-32602`) and a malformed request
(`-32600`) get the same codes in both. Only tools in `tools/list` can be called.

Claude Code 2.1.358 sends `server/discover` first and then uses 2026-07-28 (tested 2026-12-28). If the answer
takes too long, because `polyterm-mcp` was slow to start, it goes on with `initialize` and 2025-11-25 in the
same process, so both have to work. It shows the agent the reason for a denial either way.

**To add a capability or a protocol extension,** add an `McpFeature` to the list in `McpServer`'s
constructor. It holds the methods and what's advertised for them. Legacy clients don't get it unless it
says `ForLegacyClients`. Handlers get the `McpRequestContext`, whose `SupportsExtension` and
`RequireExtension` say what this request's client declared. Nothing may be remembered from one request to the
next.

### The PolyTerm skill (#824)

`polyterm-mcp` carries an [Agent Skill](https://agentskills.io/specification) that tells an agent how to use the tools
together: `src/PolyTerm.Mcp/Skills/polyterm/SKILL.md`. It's served through MCP's
[Skills extension](https://modelcontextprotocol.io/extensions/skills/overview) as `skill://polyterm/SKILL.md`, to modern
clients only. Other clients have just the tool descriptions, so those have to stay complete.

- **`SkillCatalog`** reads the files embedded from `Skills/`. A client refuses a file that doesn't match its listed digest
  or frontmatter, so line endings are made the same on every platform before the digest is taken, and frontmatter
  that YAML could read in more than one way throws. Only `.md` and `.txt` files can be served.
- **`SkillsFeature`** answers `skills/list`, `skills/get`, `resources/list` and `resources/read`. Their cache time is 0,
  so that nobody keeps the digests of a skill that an update has replaced.
- **When a tool or its behaviour changes, change the skill too.** A test fails if the skill names a tool or
  parameter that doesn't exist, but not if what it says about one is out of date. That includes the status lines
  that `McpServer.CommandStatus` adds, and how tasks behave, which it describes for clients with and without them.

Claude Code lists the skill as `<server name>:polyterm`, in interactive sessions but not with `claude -p` (tested with
2.1.358 on 2026-12-28). It asks the user before loading it, checks the digest, and refuses the skill if that
doesn't match. "Allow this version" lasts until the skill's text changes, so an update that changes it asks again.

### Web page tools (#750)

`webview_navigate` takes only `http://` and `https://` addresses, so it can't open a local file for a
script to read. The bridge also answers `webview_screenshot`, but always with an error, because
`WebSurface` can't take one yet, so `polyterm-mcp` doesn't list it.

The browser controls return a script's result differently: WebView2 as JSON (and null if the script
threw), WKWebView as a plain string or JSON for an object, WebKitGTK as a plain string with an object as
`[object Object]`. `WebScript` hides that by having the page itself turn the value or the error into
JSON. It doesn't use `eval`, which a page's Content-Security-Policy can block. Instead it puts the script
into a function, as an expression or as statements. To find out which, it first has the page parse the
function without calling it, so the script never runs twice.

### Concurrent calls (#414)

A slow call (a connect, a long `terminal_execute`, an unanswered approval prompt) mustn't hold up
unrelated ones, so nothing on the path handles one request at a time:

- `McpServer` reads the next stdio line while tool calls run. `PolyTermClient` writes requests one at a
  time, in the order the calls were made, and a read loop matches each response to its call by ID. Both
  ends write whole lines under a lock.
- `McpPipeServer` runs each request on its own task. `McpSessionQueue` makes calls on the same
  session run one at a time, in the order they were read, across all pipe clients. Calls on other
  sessions, or naming none, don't wait. A command that has become a task lets some calls run beside it
  (see "Long commands as tasks" below).
- Two reads skip that queue, so a long command can be watched: `terminal_read` and
  `framebuffer_screenshot`. `attach_*` calls skip it too (a person is typing), and each finishes before
  the next request on its connection is read.
- When a client disconnects, its calls still waiting for a session or an approval dialog are dropped (and
  an open approval dialog for one of its calls is closed). Ones already running finish, and the client's
  place is free again as soon as they have. Their answers are dropped, with a line in the log at Debug.
- Cancelling a single call via MCP `notifications/cancelled` (#423): `McpServer` cancels the in-flight
  request's token and suppresses its JSON-RPC response, `PolyTermClient` sends a bridge `cancel`
  notification (`{"method":"cancel","params":{"id":<n>}}`, exempt from rate limiting), and
  `McpPipeServer` cancels that request's per-call token — dropping it if queued, closing its approval
  dialog if open, aborting an in-progress `connection_open` (or closing its session, if it connects all the
  same), and stopping the wait on `terminal_execute` (without sending Ctrl+C) so the session queue is freed. Once started, an SFTP upload/delete/rename or
  an atomic press+release pair finishes rather than leaving partial remote state or a stuck key.
- The rate limit stays one per pipe connection, so concurrent calls don't raise a client's limit.

### Long commands as tasks (#825)

A `terminal_execute`, `connection_open` or `connection_create` (see below) that takes long can be answered with a task, for the MCP Tasks
extension (`io.modelcontextprotocol/tasks`). Only a request that declares the extension gets one, so legacy clients never do.
The app keeps the tasks (`McpTaskStore`, `McpTask`), so one survives its request, its pipe connection and
`polyterm-mcp` itself. They are in memory only and end with the app.

Over the pipe, all of it additions, so older and newer versions of either side still work together:

| Request | Result |
|---|---|
| `terminal_execute`, `connection_open` or `connection_create` with `"allow_task": true` **beside** `params` | As without it, or `{"task": {…}}` if the call hasn't finished after 5 seconds |
| `task_get` with `task_id` | `{"task": {…}}`, or `{"task": null}` if the ID isn't known (any more). With `"peek": true` the client isn't shown the answer, so it doesn't count as having the result |
| `task_cancel` with `task_id` | The same, without waiting for the task to stop |

A task has `task_id`, `status` (`working`, `completed` or `cancelled`), `status_message`, `created_at`,
`last_updated_at`, `ttl_ms` and `poll_interval_ms`. A completed one also has either `result` or `error`: what a
direct call would have answered. `allow_task` isn't in `params` because an agent chooses those, and only the MCP
client can say that it understands tasks.

`McpTasks` in `polyterm-mcp` only translates, and remembers nothing:

- **`tasks/get`** gives the outcome as the direct call would have, from the same code (`McpServer.ToolResult`). A tool
  error or a denial is a `completed` task whose result has `isError`; `failed` is only for JSON-RPC errors.
- **`tasks/cancel`** is acknowledged at once. **`tasks/update`** is too, and changes nothing: a task never asks the
  client for input, because approvals are only given in the app. A command waiting for input stays `working`.
- **An ID that isn't known (any more)** is `-32602`, also from an app too old to have tasks. If the app can't be
  asked, it's `-32603` instead, so a client doesn't take the task for gone.
- **Claude Code 2.1.358** gives the agent a background task and polls every 2 seconds, then notifies the agent of the
  result or the reason for a denial. Stopping it sends `tasks/cancel`. Plain `claude -p` declares the extension but
  not for the call itself, so it waits as before (tested 2026-12-28 against a stand-in for the app).

How the app runs one, for a command:

- **It's the same call.** It goes through `RunCallCoreAsync` like any other, so approval, rate limit, audit log and
  its turn on the session are no different. Until the task is handed out the call belongs to its request: cancelling
  that stops the wait, and a client that leaves takes a waiting call with it. After that neither affects it, except
  that a request cancelled just as its task is handed out still ends it: nobody would ask about that one.
- **`timeout_seconds`** means what it always has. If it's left out, a call with `allow_task` is followed for an hour
  instead of 30 seconds.
- **Order.** The task keeps its turn, so another `terminal_execute` waits. Once the command has been typed and the
  client has the task, calls that arrive for that session and don't start a command (`terminal_send_keys`, `sftp_*`,
  `connection_close`) run beside it, in order among themselves (`Ticket.LetOthersRunBeside`). The next command
  waits for those too, so keys meant for the task can't end up in it.
- **Cancelling** drops a call that hasn't typed its command yet. After that it sends Ctrl+C, which goes through the
  approval gate as `terminal_send_keys` does. The task still has its turn then, so it can't hit a later call's
  command. PolyTerm can't see whether the command heeded it.
- **If the session closes or its connection drops,** the task ends with the output so far and `interrupted` set to
  `session_closed` or `connection_lost`.
- **Ctrl+C sent as keys** (`terminal_send_keys`, `polyterm attach`) ends the task once the output stops, with
  `interrupted` set to `ctrl_c`: the shell drops the marker with the rest of the line. So does one from the window,
  which the bridge hears of through `TerminalInput.CtrlCSent`: typed, in multiview, broadcast or in a macro.
- **Limits:** 100 tasks, the last 256K characters of output each (from the 5,000 lines the bridge
  keeps per session, as for a direct call), and an hour after the command ends. A finished task
  makes room for a new one; if all 100 are unfinished, the call blocks as it does without `allow_task`.

A `connection_open` (#826) is the same call too, with these differences:

- **`status_message`** says whether it's waiting for approval, connecting, or waiting for the user to answer PolyTerm's
  question about a changed host key or certificate. That question is the only one a connect from MCP asks. The bridge
  hears of it through `ConnectPromptQueue.Watch`, an `AsyncLocal`, so it can't mistake another connect's prompt for its
  own; `CallerContextHostKeyPolicy` carries that to the threads protocols ask from. A vault that asks in its own
  window, such as KeePassXC, isn't seen: the task says "Connecting."
- **Cancelling** aborts the attempt and closes its prompt. No approval is needed.
- **Cancelled as it connects,** or before the client has asked for the result: the session is closed again and the task
  is `cancelled`, because the client doesn't know of the session and may never ask. Once a `task_get` has given it the
  result, cancelling changes nothing (`McpTask.TryCommitUntilCollected`).
- **Nothing ends it for taking long,** as for a direct call. Servers have 30 seconds to answer for SSH and RDP, but
  people have no limit. Its lifetime counts 10 more minutes from each check, plus the hour a result is kept.

The client matters too. Claude Code 2.1.332 only sends the calls in one message together when their
tools are marked `readOnlyHint` (tested 2026-11-29), so the tools that change nothing are marked:
`session_list`, `connection_list`, `terminal_read`, `sftp_list`, `sftp_read`,
`framebuffer_screenshot` and `webview_get_url`. A slow `connection_open` still holds back the rest of
**its own message** in that client. Calls from subagents, or from other clients, aren't held back.

`IApprovalGate` (`PolyTerm.App/McpBridge/Approval/`) sits in front of every state-changing tool —
not under `PolyTerm.Mcp/Approval/` as `polyterm-spec.md` §4.7 originally sketched, because that's a
thin transport with no tool logic to gate; the gate lives next to the logic it actually protects.
Credential-read is not merely gated, it's structurally absent — there is no MCP tool that can return
a secret, matching `polyterm-spec.md` §4.7 rule 1's "no code path at all, not just a gate."

`CheckAsync` returns an `ApprovalDecision` (allowed, the policy applied, whether a person was
prompted) rather than a `bool` (#228). Every gated tool adds it to its response as
`"approval": { "policy": "Prompt", "decided_by": "user" }` (or `"decided_by": "policy"` when `Allow`
let it through with no prompt), so an agent can tell the user what actually happened.
`polyterm-mcp` appends it as an `[approval: ...]` line to results it forwards as text only
(`terminal_execute`). A denial's error gives the reason: the user rejected the prompt, the policy is
`Deny`, or there was no main window to show the prompt in (fail closed).

The prompt shows everything that would be done (#939), as it's where the user decides:

- **All of the text:** the command, the keys, the script, what would be typed into a remote desktop, and a file's path,
  size and content. It's in a box that scrolls, so that long text can't push the buttons off the screen.
- **Only a file over 64 KB is cut off,** as in the audit log. The first line says how much is left out.
- **Secrets too,** including those the agent marked. Only the audit log leaves them out.
- **Nothing invisible** (`PromptText`): control characters and the Unicode ones that hide or reverse text are shown as
  codes, such as `\x0a` for an Enter that would be typed.

Both ends of the pipe must write UTF-8 without a byte order mark. `StreamWriter` would write the
mark as soon as it's created, and block for good because nothing is reading yet: see
[`testing.md`](testing.md).
