# Adding a protocol module

A protocol module is a small standalone project that implements two interfaces and registers
itself via DI. Nothing in `PolyTerm.Engine`, the session manager, or storage changes when you add
one — that's the point of the capability-based design (see [`architecture.md`](architecture.md)).
This doc walks through the contract using the existing modules as worked examples — ten
`IProtocolDescriptor`s across seven projects now: `PolyTerm.Protocols.Ssh` (full-featured, the richest
example), `.LocalShell` (minimal terminal-only), `.RdpFreerdp` and `.Vnc` (`SurfaceKind.Framebuffer`),
`.Web` (`http` and `https` — `SurfaceKind.WebView` by default, with an `openExternally` fallback to
the system browser; see [Surface kinds beyond Terminal](#surface-kinds-beyond-terminal) below),
`.Telnet` (three descriptors — telnet/raw/rlogin — sharing one project since they share almost all
their implementation), and `.Serial`.

## The two interfaces you implement

### `IProtocolDescriptor` — static facts about the protocol

```csharp
public interface IProtocolDescriptor
{
    string Id { get; }                       // e.g. "ssh" — stored in ConnectionProfile.ProtocolId
    string DisplayName { get; }              // e.g. "SSH"
    string Icon { get; }                     // fallback icon glyph/label
    string IconId => $"protocol.{Id}";       // stable ID in an icon set (optional override)
    int DefaultPort { get; }                 // 0 when not applicable
    ProtocolCapabilities Capabilities { get; }
    SurfaceKind Surface { get; }             // what the App must render
    SettingsSchema Settings { get; }         // your protocol's configurable fields
    bool IsAvailable(out string? reason) { reason = null; return true; } // pack-optional check
    IProtocolSession CreateSession(SessionContext ctx);
}
```

One instance of your descriptor is registered as a DI singleton and lives for the app's lifetime;
`CreateSession` is called once per connection attempt. Compare the two ends of the spectrum, SSH
(full-featured) and local shell (minimal):

```csharp
// SshProtocolDescriptor.cs — full-featured
public ProtocolCapabilities Capabilities =>
    ProtocolCapabilities.Terminal | ProtocolCapabilities.FileTransfer | ProtocolCapabilities.PortForwarding |
    ProtocolCapabilities.X11Forwarding | ProtocolCapabilities.Exec | ProtocolCapabilities.InputBroadcast |
    ProtocolCapabilities.Recording | ProtocolCapabilities.Reconnect;

// LocalShellDescriptor.cs — terminal only; no file transfer/forwarding/reconnect because it's a local process, not a remote link
public ProtocolCapabilities Capabilities =>
    ProtocolCapabilities.Terminal | ProtocolCapabilities.InputBroadcast | ProtocolCapabilities.Recording;
```

Only declare a flag once the corresponding accessor on your `IProtocolSession` actually returns a
working implementation — the App relies on the flag/accessor pair being truthful (a protocol that
declares `PortForwarding` but returns `null` from `Tunnels` will just silently disable that UI, but
it's still a mismatch worth avoiding).

### `SettingsSchema` — your protocol's configurable fields

```csharp
private static SettingsSchema BuildSchema() => new()
{
    Fields =
    [
        new() { Key = "username", DisplayName = "Username", Type = SettingsFieldType.Text, Required = true, Group = "Connection" },
        new() { Key = "privateKeyPath", DisplayName = "Private Key File", Type = SettingsFieldType.FilePath, Group = "Auth" },
        // ...
    ]
};
```

**Known gap:** this schema is currently **not rendered anywhere in the App** — `NewConnectionViewModel`
hardcodes per-protocol fields for all shipped protocols instead of driving off `SettingsSchema`. If you add a protocol
today, you'll need to hand-build a settings UI for it (following `NewConnectionViewModel`/
`NewConnectionWindow.axaml` as the template) rather than getting one for free from the schema.

Regardless of UI rendering, every setting your protocol reads/writes lives in
`ConnectionProfile.Settings` (a `Dictionary<string, JsonElement>`) — see
[`storage.md`](storage.md#the-settings-dictionary-pattern) for the read/write convention to follow.

### `IProtocolSession` — one connection instance

```csharp
public interface IProtocolSession : IAsyncDisposable
{
    Guid SessionId { get; }
    ConnectionProfile Profile { get; }
    SessionState State { get; }
    event EventHandler<SessionStateChangedEventArgs> StateChanged;
    event EventHandler<SessionErrorEventArgs> ErrorOccurred;

    Task ConnectAsync(CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);

    ITerminalChannel? Terminal { get; }
    IFileTransferChannel? FileTransfer { get; }
    IFramebufferChannel? Framebuffer { get; }
    ITunnelManager? Tunnels { get; }
    INativeHostChannel? NativeHost { get; }
    IWebChannel? Web { get; }

    string? FileTransferUnavailableReason => null; // optional explanation when FileTransfer is null
    string? LoginUsername => null;                 // optional effective username after connect
}
```

A new session instance is created per connection attempt via `CreateSession(SessionContext ctx)`.
Your constructor should be cheap and do no I/O — all the real work happens in `ConnectAsync`. Drive
`SessionState` transitions yourself via a private `SetState` helper that raises `StateChanged`
(see `SshSession.SetState`/`LocalShellSession`'s equivalent for the pattern — it's ~6 lines and
not worth abstracting further). The capability accessors (`Terminal`, `FileTransfer`, etc.) should
return null until `ConnectAsync` has actually established that part of the connection, and forever
null for any capability your descriptor doesn't declare.

**What `SessionContext` gives you** (built by `SessionManager`, see
[`architecture.md`](architecture.md#session-lifecycle)):

| Member | Use |
|---|---|
| `Profile` | The resolved `ConnectionProfile` (host/port/settings, with folder inheritance already applied) |
| `Credential` | Resolved secret material for the initial connect — **do not cache past `ConnectAsync`**; `SessionManager` disposes it (zeroes the buffers) right after, whether you succeeded or threw |
| `JumpChain` | SSH-specific today, but generic in shape: an ordered list of resolved bastion hops, each with its own `Profile`+`Credential` |
| `HostKeyPolicy` | Call `EvaluateAsync` before trusting a host key, if your protocol has host keys, on **every** connection you open. If it negotiates which key the server presents, ask for the types from `GetTrustedAlgorithmsAsync` first |
| `RefreshCredentialsAsync` | Only meaningful if you declare `ProtocolCapabilities.Reconnect` — call this to get fresh, single-use credential material for each reconnect attempt (see below) |
| `SavedCredentialAsync` | Optional callback to read a saved password/passphrase when a profile uses a key file alongside a saved credential |
| `KeyPassphrases` | Transient, user-typed SSH private key passphrases for this connect attempt (cleared after connect, never persisted) |
| `Environment` | Optional extra environment variables for local-process sessions |
| `ApplicationStopping` | Cancellation token signalled when PolyTerm is shutting down |

## Registration

```csharp
// PolyTerm.Protocols.Ssh/ServiceCollectionExtensions.cs
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddPolyTermSsh(this IServiceCollection services)
    {
        services.AddSingleton<IProtocolDescriptor, SshProtocolDescriptor>();
        return services;
    }
}
```

Wired up alongside the other modules in `PolyTerm.App/AppCompositionRoot.cs`:

```csharp
services.AddPolyTermEngine();
services.AddPolyTermSsh();
services.AddPolyTermLocalShell();
```

`ProtocolRegistry` (in `PolyTerm.Engine`) collects every registered `IProtocolDescriptor` at
startup into a dictionary keyed by `Id` — that's the entire integration point. Add your
`AddPolyTermXyz()` call next to the others and your protocol is selectable by `ProtocolId`.

## Terminal-surfaced protocols: `ITerminalChannel`

If `Surface => SurfaceKind.Terminal`, implement `ITerminalChannel` and expose it via `Terminal`. Six
of the ten shipped descriptors take this path (SSH, local shell, Telnet, Raw, Rlogin, Serial), and
share a pattern worth reusing — `TcpSocketTerminalChannel` (`PolyTerm.Protocols.Telnet`) is the base
class Telnet/Raw/Rlogin all share, while `SerialTerminalChannel`, `LocalShellTerminalChannel`, and
`SshTerminalChannel` (plus `SshX11ShellChannel` via `ISshShellChannel`) are the other independent
implementations, all following the same shape:

- **Lazy read loop.** The background read loop only starts on the *first* `OutputReceived`
  subscription (`add { _outputReceived += value; _readTask ??= Task.Run(ReadLoop); }`), so the
  surface can attach before any bytes are lost, but nothing spins up until something is actually
  listening.
- **`RegisterOutputSink`** is a second, passive subscription mechanism (used by session recording
  and the MCP output buffer) that does *not* trigger the lazy read loop — safe to call before the
  terminal surface has attached.
- **Notice when the other end goes.** A read loop that stops has to tell its session, or the tab stays
  open over a dead connection (issues #87, #91, #738). A normal end goes to `Closed`; a lost connection
  raises `ErrorOccurred` and then goes to `Faulted`, in that order, because the App stops listening for
  errors once the session has ended.
- Feed output from whatever thread your protocol library delivers it on; `ITerminalChannel.OutputReceived`
  is documented as firing on an engine thread, and the App is responsible for marshalling to the UI
  thread, not you.

## Surface kinds beyond Terminal

RDP (`PolyTerm.Protocols.RdpFreerdp`) and VNC (`PolyTerm.Protocols.Vnc`) both use `Framebuffer` —
worth reading before building a new graphical-desktop-style protocol, since it's the working example
for the same `ProtocolCapabilities.GraphicalDesktop` flag:

- **`Framebuffer`** (RDP, VNC) — your protocol module decodes pixels itself and raises
  `IFramebufferChannel.RegionUpdated` with raw `FramebufferFormat.Rgba32` bytes; the App
  (`FramebufferSurface`) just blits them into a `WriteableBitmap`. Higher effort than a native-control
  passthrough when the underlying client library ships its *own* ready-made rendering control, since
  you're deliberately not using it — `PolyTerm.Protocols.Vnc` reimplements
  `MarcusW.VncClient.Rendering.IRenderTarget` itself rather than pulling in
  `MarcusW.VncClient.Avalonia`'s `VncView`, and `PolyTerm.Protocols.RdpFreerdp` decodes FreeRDP's own
  framebuffer via the `native/PolyTerm-rdp-shim` C shim rather than embedding a native RDP control —
  both specifically so the protocol module stays Avalonia-free like every terminal-surfaced protocol,
  and so `IFramebufferChannel` is a real, reusable abstraction rather than a dead pass-through for one
  library's own control. The payoff is genuine cross-platform portability. **Get the pixel format's
  byte order right by testing it, not by reading two APIs' documentation and assuming similarly-named
  formats agree** — see [`testing.md`](testing.md) for a real, shipped bug this exact mistake caused.
- **`WebView`** (HTTP, HTTPS by default) — exposes `IWebChannel` via `IProtocolSession.Web` and
  declares `ProtocolCapabilities.WebContent`. The App embeds a native browser control inside
  `WebSurface` (`WebTabPages` keeps each open page alive in the visual tree so switching tabs
  doesn't destroy the page) and exposes `webview_*` MCP tools against it.
- **`NativeHost`** — hands the App a raw native window handle (`INativeHostChannel.Handle`) to
  reparent, for when a first-party native control already exists for your protocol and you'd rather
  not reimplement its rendering/input. Currently unused: RDP used this via the Windows MSTSC ActiveX
  control until it moved to FreeRDP/`Framebuffer` for cross-platform support. The abstraction
  (`SurfaceKind.NativeHost`, `INativeHostChannel`) is still there if a future protocol needs it, but
  has no live implementation to point to right now — expect to do real Win32 (or platform-equivalent)
  interop work if you pick it up again, not just plumbing.
- **`External`** — no App-owned surface at all (used by HTTP/HTTPS when `Settings["openExternally"]`
  is true). `ConnectAsync` just calls `Process.Start(new ProcessStartInfo(url) {
  UseShellExecute = true })` against the system default browser and transitions straight to
  `Connected` — every capability accessor stays null forever. The one thing to know: the App
  recognizes "every capability accessor is null" as the signal to skip adding a tab for this session
  and dispose it immediately (`MainViewModel.OnSessionOpened`), rather than checking
  `Surface == External` or the protocol id directly — so an `External`-surfaced protocol you add gets
  this for free as long as it genuinely has nothing for any capability accessor to return.

## Optional: auto-reconnect (`ProtocolCapabilities.Reconnect`)

SSH implements this itself. VNC leaves it to its library and only follows along: see
`VncSession.OnConnectionStateChanged`, which is enough if your library reconnects on its own and keeps
the same channel. For SSH it's the most involved part of `SshSession` — read
`SshSession.cs`'s `OnClientError`/`ReconnectLoopAsync`/`ConnectCoreAsync` together before attempting
this for a new protocol. The shape:

1. Factor your real connect logic into a `ConnectCoreAsync(credential, ..., ct)` that takes
   credential material as a **parameter**, not read from `_ctx.Credential` directly — this lets the
   same method serve both the initial connect and every reconnect attempt.
2. On an unexpected disconnect (however your protocol library signals that), guard against
   re-entrancy (only act if `State == Connected`), transition to `SessionState.Reconnecting`, and
   kick off a background retry loop with backoff.
3. Each retry calls `SessionContext.RefreshCredentialsAsync` (if non-null) to get fresh,
   single-use `CredentialMaterial`, calls your `ConnectCoreAsync` again, and disposes the fresh
   credential material itself in a `finally` (the original `SessionManager`-provided disposal
   already happened long before this point).
4. On success, transition back to `Connected`. `SessionManager` never removes a `Reconnecting`
   session from its table and never fires `SessionClosed` for it — no changes needed on the
   consumer side for this to "just work," but the App-side channel-reference caching problem below
   is real and needs handling.
5. If your session exposes a UI-bound channel reference (like `SessionTabViewModel.Terminal`), be
   aware that reconnect typically produces a **brand-new** channel instance (new socket/stream
   underneath) — the consumer needs an explicit change notification (see
   `SessionTabViewModel.OnStateChanged`'s handling of the `Reconnecting`→`Connected` transition,
   which re-raises `PropertyChanged` for `Terminal`/`CanOpenSftp` so the bound `TerminalSurface`
   picks up the new channel) rather than assuming the channel reference never changes for a tab's
   lifetime.

## Checklist for a new protocol module

- [ ] New project, references `PolyTerm.Engine.Abstractions` only (not `PolyTerm.Engine` or any App project)
- [ ] `IProtocolDescriptor` implementation with an accurate `Capabilities` flag set
- [ ] `IProtocolSession` implementation driving `SessionState` transitions and raising `StateChanged`/`ErrorOccurred`
- [ ] Settings read/write via the `Dictionary<string, JsonElement>` extension-method pattern (see [`storage.md`](storage.md))
- [ ] `AddPolyTermXyz()` DI registration extension, wired into `AppCompositionRoot`
- [ ] If terminal-surfaced: `ITerminalChannel` with the lazy-read-loop + `RegisterOutputSink` pattern
- [ ] If native-host/framebuffer-surfaced: read [Surface kinds beyond Terminal](#surface-kinds-beyond-terminal)
      first — these two take genuinely different tradeoffs, not just "the same pattern with different types"
- [ ] Manual verification via the CLI (`polyterm connect`/`exec`) before wiring up any App-side UI — if it can't be exercised headlessly, something's leaking into the App layer that shouldn't be (doesn't apply to `NativeHost`/`Framebuffer`/`WebView`/`External` protocols, which have no headless CLI story by nature — see [`testing.md`](testing.md) for how RDP/VNC/Web got verified instead)
