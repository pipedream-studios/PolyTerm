# Storage: profiles, settings, and credentials

## Connection profiles

`ConnectionProfile` (`PolyTerm.Engine.Abstractions/Models/ConnectionProfile.cs`) is both a leaf
connection and a folder node in the same tree — `IsFolder` distinguishes them, `ParentId` links a
node to its containing folder (or null at the root); property inheritance from parent folders is
a first-class feature of this tree, not an importer shim.

Storage backend is a single **SQLite** database (`PolyTerm.db` under the platform config dir —
`%APPDATA%\PolyTerm`, `~/Library/Application Support/PolyTerm`, or `~/.config/PolyTerm`; `DataFolder` in
`PolyTerm.Engine.Abstractions` works it out for the app, the CLI, and `polyterm-mcp`, returning a full
path by default and honouring the `POLYTERM_DATA_DIR` environment variable when set), owned by
`ProfileStore` (`PolyTerm.Engine/Storage/ProfileStore.cs`). Every call opens and closes its own
connection (`Pooling=False` in the connection string) specifically so a single `ProfileStore`
instance is safe to share across concurrent callers without a connection-pool/locking story to
reason about — the tradeoff is a fresh connection per call, which is fine at this scale (a local
desktop app's profile tree, not a high-throughput service).

### Files in the data folder

| Path | Owned by | Holds |
| --- | --- | --- |
| `PolyTerm.db` | `ProfileStore`, `HostKeyStore`, `KeePassPairingStore`, `KeePassXcPairingStore` | SQLite database with four tables: `profiles`, `host_keys`, `keepass_pairing`, `keepassxc_pairing` |
| `settings.json` | `AppSettings` (`ToolbarLayoutStore`, `TabGroupStore`, `McpStartApp`) | UI theme/variant/fonts, terminal appearance, `toolbars`, `tabGroups`, `keepEndedTabsOpen`, `askBeforeQuitting`, MCP policy/rate limit/`mcpStartApp`, update check state, `vaultProvider` and `vaults.<id>` (unknown keys are preserved via `[JsonExtensionData]`) |
| `macros.json` | `MacroStore` | App-global saved macros (`List<MacroDefinition>`) |
| `mcp-audit.log`, `mcp-audit-<date>.log` | `McpAuditLogger` | JSON-lines record of MCP tool calls, with a start and an end entry for each. Secrets PolyTerm recognises are left out, but it can still contain a password, so check it before sharing. Kept for up to a year and 100 MB: see [`architecture.md`](architecture.md#the-audit-log-831) |
| `mcp-start.lock` | `AppStarter` (`PolyTerm.Mcp`) | Lock file serialising auto-launch when `mcpStartApp` is enabled |
| `themes/<id>/` | `InstalledThemes` | User-installed UI themes (`theme.json`, optional `icons.json`, `icons/*`, `LICENSE.txt`) |
| `terminal-schemes/<id>/` | `InstalledSchemes` | User-installed terminal colour schemes (`scheme.json`, optional `LICENSE.txt`) |
| `logs/` | `FileLog`, `CrashLog` | Rolling app logs (`polyterm-p<PID>-<date>.log`), crash logs, and unobserved task exceptions. On macOS, logs go to `~/Library/Logs/PolyTerm` unless `POLYTERM_DATA_DIR` is set |

### Folder inheritance

A profile can defer `Host`, `Port`, `Credential`, and/or `Username` (`Settings["username"]`) to its
ancestor folders via `ConnectionProfile.Inherit` (an `InheritanceMask` flags enum).
`IProfileStore.ResolveAsync` applies this at read time — `GetAllAsync`/`GetByIdAsync`/
`GetChildrenAsync` never apply inheritance, only `ResolveAsync` does (direct/transient profiles via
`OpenDirectAsync` skip it since there's no stored tree to inherit from).

Resolution is implemented in `ProfileInheritance` (`PolyTerm.Engine.Abstractions/Models/ProfileInheritance.cs`)
and shared between `ProfileStore.ApplyInheritanceAsync` and in-memory callers:

- **Nearest folder wins, per field:** ancestors are walked from the immediate parent up to the root
  (stopping cleanly on missing parents or parent cycles). Each inheritable field resolves
  independently to the first non-empty value encountered along that walk (null or whitespace-only
  `Host` and `username` values are treated as unset, matching `UsernameResolver`). A profile's own
  non-empty values are never overwritten. Because fields resolve independently, a nearer folder can
  supply `username` while an outer folder supplies `Credential` (for example, a shared SSH key
  credential on a root folder paired with per-environment usernames on subfolders).
- **`InheritanceMask.Settings` inherits `"username"` only** in the first version. Other `Settings`
  keys — such as `"mcpPolicy"` — stay local to the profile so approval-gate policy does not cascade
  unexpectedly from folders.
- **Username precedence:** `UsernameResolver` always prefers `Settings["username"]` over a
  credential's own username, so the effective order is: profile's own `username`, then inherited
  folder `username` (when `InheritanceMask.Settings` is set), then the resolved credential's
  username.

## The `Settings` dictionary pattern

`ConnectionProfile.Settings` is a `Dictionary<string, JsonElement>` — opaque, protocol-specific
data that the storage layer never interprets. This is how every protocol-specific setting is
stored, from a single scalar (SSH's `"username"`) to a structured list (`"tunnels"`) to a single
reference (`"jumpHostProfileId"`).

**The established convention** is a pair of extension methods per feature, living in
`PolyTerm.Engine.Abstractions/Models/`, so both the engine (read-only) and the App's editor UI
(read+write) share the exact same (de)serialization logic instead of duplicating
`TryGetValue`/`JsonSerializer` boilerplate at each call site:

```csharp
// TunnelDefinition.cs — a structured list
public static class TunnelSettingsExtensions
{
    public static List<TunnelDefinition> GetTunnels(this Dictionary<string, JsonElement> settings) => ...
    public static void SetTunnels(this Dictionary<string, JsonElement> settings, IReadOnlyList<TunnelDefinition> tunnels) => ...
}

// JumpHostSettings.cs — a single optional reference
public static class JumpHostSettingsExtensions
{
    public static Guid? GetJumpHostProfileId(this Dictionary<string, JsonElement> settings) => ...
    public static void SetJumpHostProfileId(this Dictionary<string, JsonElement> settings, Guid? profileId) => ...
}
```

`SetXyz` removing the key entirely when the value is empty/null (rather than writing e.g.
`"tunnels": []`) is the convention followed by both — keeps most profiles free of stray empty
keys. Follow this same two-method-extension-class shape for any new structured setting rather than
inlining `Dictionary<string, JsonElement>` access at call sites.

For simple scalars (`"username"`, `"privateKeyPath"`, `"terminalType"`, `"keepAliveSeconds"`, and
similar per-protocol flags), both the protocol modules and `NewConnectionViewModel` use the shared
`ProfileSettings` extension class (`PolyTerm.Engine.Abstractions/Models/ProfileSettings.cs`:
`GetString`, `GetInt`, `IsOn`, `SharesClipboard`).

A newer example of the same scalar-in-`Settings` pattern, this time genuinely protocol-agnostic
rather than SSH-specific: the MCP approval gate's per-connection policy override lives at
`Settings["mcpPolicy"]` (`"Allow"`/`"Deny"`/`"Prompt"`, checked by
`ApprovalGateService.ResolvePolicy`, re-read from the store for actions on an open session — see
`docs/architecture.md`'s MCP section). Every protocol's
`ConnectionProfile` can carry this key regardless of what protocol-specific settings it also has,
which is exactly the point of keeping `Settings` opaque to the storage layer — a cross-cutting,
non-protocol-specific setting fits the same dictionary with zero schema changes anywhere.

**Known gap:** `SettingsSchema`/`SettingsField` (declared per-protocol, meant to drive an
auto-generated settings UI) is not rendered anywhere in the App today — `NewConnectionViewModel`
hardcodes per-protocol fields for all shipped protocols instead. See [`protocols.md`](protocols.md#settingsschema--your-protocols-configurable-fields)
for what this means if you're adding a new protocol.

## Credentials

**Decision:** PolyTerm does not implement its own encrypted credential vault. Secrets live in a
password manager the user already runs (KeePass, KeePassXC, Bitwarden) or, as a zero-dependency fallback, the
OS's own secret store. An owned vault (AES-GCM blobs, KDF, agent-protocol implementation) would
have been the single largest concentration of security-critical bespoke code in the project, and
duplicating a secret store most users already run is worse hygiene, not better.

Two distinct types, deliberately kept apart:

- **`CredentialReference`** (`ProviderId` + `ItemRef`) — what's actually persisted on a
  `ConnectionProfile`. No secret material, safe to store in the SQLite database and safe to cross
  the MCP boundary (an agent can be told "connect to profile X" without any tool that could hand
  back a password).
- **`CredentialMaterial`** — the resolved secret (`Username`, `Secret`, `PrivateKey`,
  `PrivateKeyPath`), obtained via `ICredentialProvider.ResolveAsync(CredentialReference)`. Never
  serialized, never logged, never crosses the MCP boundary. `Dispose()` zeroes `Secret`/`PrivateKey`
  in place.

### Lifecycle — read this before touching `SshSession` or any future protocol module

`SessionManager.OpenCoreAsync` resolves `CredentialMaterial` for the main profile (and, for SSH,
every jump-host hop) exactly once per connect attempt, hands it to the protocol module via
`SessionContext.Credential`/`JumpChain` for synchronous consumption during `ConnectAsync`, and
disposes every one of them in a `finally` — unconditionally, whether the connect succeeded or
threw. **A protocol module must not retain a reference to `SessionContext.Credential` past the
initial connect** — by the time anything later runs, the buffers are zeroed (still non-null,
still the same `Length`, but the bytes are gone).

This is exactly why SSH's auto-reconnect needed `SessionContext.RefreshCredentialsAsync`: a
reconnect attempt happens long after the original credential was disposed, so it must go back
through `SessionManager`'s `ResolveCredentialAsync` (via the closure captured in `OpenCoreAsync`)
to get fresh, single-use material for that specific attempt — and the protocol module (not
`SessionManager`) is responsible for disposing whatever `RefreshCredentialsAsync` returns, since
`SessionManager` isn't in the call path for that invocation.

What the user types is treated the same way. A typed login or SSH key passphrase (`TypedKeyPassphrases`) is cleared from
the `SessionContext` after the initial connect, and the session gets no `RefreshCredentialsAsync`, so it can't
reconnect. A passphrase is never offered for saving (decided on issue #858):
[`ssh-keys.md`](ssh-keys.md#keys-with-a-passphrase) says what to use instead.

### Providers

| Provider | Mechanism |
|---|---|
| `OsKeychainProvider` (always registered) | The signed-in user's own OS store: Credential Manager on Windows via P/Invoke (`WindowsCredentialManager`), the login keychain on macOS via P/Invoke (`MacKeychain`), and the default Secret Service keyring on Linux via the `secret-tool` CLI (`LinuxSecretService`; needs `libsecret-tools` on Debian/Ubuntu; KWallet is untested). PolyTerm doesn't create a keyring of its own. Implements both `ICredentialProvider` and `ICredentialWriter` (the only provider that can *write* a new credential, stored under `PolyTerm/{profileId}` when saving a password in New/Edit Connection, Edit Folder, mRemoteNG import, or the sign-in dialog once connected if the user ticks Save; the sign-in dialog doesn't offer that for connections using KeePass, KeePassXC, or Bitwarden). `OsKeychainCleanup` deletes orphaned `PolyTerm/{guid}` entries when profiles/folders are edited or deleted in the UI. Bitwarden's optional "Remember this device" stores the vault's decryption key and a refresh token in the OS keychain under `PolyTerm/Bitwarden/{baseUrl}/{email}`; together they open the vault without the master password. `OsKeychainProvider` can't be browsed, so it's also an `ICredentialDescriber`: Edit Connection takes a saved password's label and username from the reference (`target\|username`), without reading the keychain |
| `KeePassProvider` (opt-in via `AddPolyTermKeePass`) | Talks to a running KeePass2+KeePassRPC instance over its real WebSocket protocol (`KeePassRpcClient`) — SRP-6 pairing (in-app via `KeePassPairingDialog`, persisted in `KeePassPairingStore`) then encrypted JSON-RPC; read-only (`ICredentialProvider`, not `ICredentialWriter`). KeePass must first be set up to accept PolyTerm's origin: [`keepass.md`](keepass.md) |
| `KeePassXcProvider` (opt-in via `AddPolyTermKeePassXc`) | Talks to a running KeePassXC through its browser integration (`KeePassXcClient`, a named pipe on Windows and a Unix socket elsewhere), paired in-app with each database (`KeePassXcPairingDialog`, `KeePassXcPairingStore`); read-only. A connection saves the entry's UUID and a URL, since entries are asked for by URL. Every entry is listed only when KeePassXC allows that; otherwise the picker looks up the connection's address |
| `BitwardenProvider` (opt-in via `AddPolyTermBitwarden`) | Talks directly to a Bitwarden/Vaultwarden server's identity + vault API via `BitwardenApiClient` (no `bw` CLI dependency); `IsAvailableAsync` checks the vault is unlocked; read-only (`ICredentialProvider`, not `ICredentialWriter`) |

All four are DI singletons, registered by extensions in `EngineServiceCollectionExtensions`:
`AddPolyTermEngine` always adds the OS keychain, and the app adds at most one external vault.

| Vault | Windows | macOS | Linux | Set-up |
|---|---|---|---|---|
| KeePass | Yes | No | No | [`keepass.md`](keepass.md) |
| KeePassXC | Yes | Yes | Yes | [`keepassxc.md`](keepassxc.md) |
| Bitwarden | Yes | Yes | Yes | |

A saved choice of a vault this platform doesn't offer counts as none. It stays in `settings.json` until Vault
Provider is saved.

Each external vault has a definition in `PolyTerm.App/Vault` (its ID, name, platforms, set-up note, settings and
how to make its provider), listed in `VaultRegistry` ([adding one](vault-clients.md)). `settings.json` holds the chosen vault's ID in
`vaultProvider` and each vault's settings under `vaults.<id>`. The values are also written to the top-level
properties that held them before (`keePassRpcPort`, `bitwarden…`), so that an older build still finds them.

`BitwardenProvider` lists both Login items (type 1) and SSH Key items (type 5, issue #283). A Login item
resolves to a username and password; an SSH Key item resolves to its OpenSSH private key as
`CredentialMaterial.PrivateKey` and no password, so SSH authenticates with public-key auth only, using the
username from the connection profile. Bitwarden stores these keys without a passphrase. Key items are tagged
`CredentialKind.SshKey` on their `CredentialSummary`, and the credential picker offers them for SSH
connections and folders (so SSH connections inside a folder can inherit them). SSH Key items need a server that supports them: Bitwarden cloud does, and Vaultwarden does from
1.32.5 (on 1.32.x it may need `ssh-key-vault-item` in `EXPERIMENTAL_CLIENT_FEATURE_FLAGS` before Bitwarden
clients let you create one).

`/api/sync` also returns items in the vault's trash, with `deletedDate` set (issue #485). `BitwardenProvider`
lists them with `CredentialSummary.InTrash` set, so Edit Connection can mark a connection bound to one
"(in trash)", but the credential picker never offers them, and resolving one fails with a message saying
the item is in the trash rather than sending its stale contents.

## Host keys

SSH host keys and RDP server certificates. A second SQLite-backed store class — `HostKeyStore` (`PolyTerm.Engine/Storage/HostKeyStore.cs`),
using the `host_keys` table inside the same `PolyTerm.db` file with the same `Pooling=False` per-call-connection approach as `ProfileStore`, keyed by `(host, port, algorithm)`.
Backs `TofuHostKeyPolicy` (`IHostKeyPolicy`): unknown hosts are trusted and recorded automatically
(trust-on-first-use), a key that matches any record for the host and port is silently re-trusted (and
its `last_seen` timestamp bumped), and a **changed** key is never trusted automatically. Changed
means the host has keys on record and presents none of them, whatever its algorithm.
Where a front end registers an `IHostKeyChangePrompt` (the GUI, MCP connects included), the user
chooses to disconnect, trust once or trust permanently, which replaces all of the host and port's
records of that kind (SSH keys or certificate). With none (the CLI), the policy returns
`HostKeyDecision.Prompt`, which sessions treat as `Reject`; `polyterm hostkeys forget <host>
--port <port>` clears the records.

Fingerprints are SHA-256 (`HostKeyFingerprint.Format` shows them as `ssh-keygen -lf` and
`openssl x509 -fingerprint -sha256` do). SSH keys are recorded by key type, so RSA is `ssh-rsa`
whichever signature algorithm was negotiated. Records from versions up to 1.0.4 may carry a
signature or certificate algorithm name, and an SSH one holds an **MD5** fingerprint: 24 base64
characters. It's replaced with the SHA-256, without a prompt, the first time its key is presented.

Before connecting, SSH asks the policy which algorithms are on record
(`GetTrustedAlgorithmsAsync`) and offers those key types first, as OpenSSH does, so a server with
several host keys keeps presenting a trusted one. Every connection has to check the key, since
SSH.NET accepts any key where `HostKeyReceived` isn't handled. The SFTP connection accepts only
the key the shell's connection accepted, without asking the policy again.

RDP certificates are stored under the algorithm `x509-certificate`, fingerprinted whole. The RDP
shim leaves every certificate check to the app (`FreeRDP_ExternalCertificateManagement`), and turns
off legacy standard RDP security, which has no certificate to check. A certificate that names the
host and chains to a root the OS trusts (`HostKeyInfo.IsSystemTrusted`) is trusted and recorded
even if it differs from the recorded one, so renewing a CA's certificate doesn't prompt.
Revocation isn't checked. The connect timeout is paused while the policy decides.
