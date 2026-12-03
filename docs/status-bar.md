# The status bar

The strip along the bottom of the main window (`Views/MainWindow.axaml`, bound to `MainViewModel`).
Only the vault item can be clicked.

| Where | What | When |
| --- | --- | --- |
| Left | A green dot and "No active connections" / "1 active connection" / "N active connections" | Always. The dot only shows while something is connected |
| Left, after that | An indeterminate progress bar and text such as "Connecting to …" | While a connection is being made (every connect path reports through `BeginConnecting`) |
| Right edge | The [vault item](#the-vault-item): the credential vault's state | While KeePass or Bitwarden is the vault provider, or a change of provider is waiting for a restart |
| Left of the vault item | The active tab's title, greyed | While a tab is open |
| Left of the title | A short-lived notice in the accent colour, such as "Copied 12 characters to clipboard" | A few seconds after the event (`ShowStatusNotice`) |

The connection error banner (`ConnectionErrorBanner`) sits just above the status bar, but isn't part
of it.

## The vault item

Added in [#487](https://github.com/pipedream-studios/PolyTerm/issues/487), part of
[#486](https://github.com/pipedream-studios/PolyTerm/issues/486). It shows the state of the external
vault chosen in **View → Vault Provider…**, and acts on it.

- **Click** runs the action that fits the state (the "Click" column below).
- **Right-click** opens a menu with every action that applies now.
- **Tooltip:** the server or port, the account or database, and when the state was last checked.
- **Screen readers** get "Credential vault, *state*. Click: *action*".
- **Colours** come from the theme's `PolyTerm.Status.Success.Text`, `Warning.Text` and `Danger.Text`
  tokens, for the icon and the text. The icons are `vault.unlocked`, `vault.locked` and
  `vault.problem` from the [icon set](icon-sets.md).

It's hidden when no external vault is chosen. The OS keychain, which is always on, doesn't show
here.

### Bitwarden

Bitwarden's state is held in memory, so the item follows it as soon as it changes: a login, an
unlock, the automatic unlock at start-up, or Lock.

| State | Text | Colour | Click | Menu |
| --- | --- | --- | --- | --- |
| Unlocked | Bitwarden: Unlocked | Success | Vault Provider… | Lock, Refresh Status, Vault Provider… |
| Locked (logged in earlier this run) | Bitwarden: Locked | Warning | Unlock… | Unlock…, Refresh Status, Vault Provider… |
| Logged out | Bitwarden: Logged out | Warning | Log In… | Log In…, Refresh Status, Vault Provider… |

**Lock** forgets the keys for the rest of this run but keeps the account, so unlocking needs only
the master password. A device remembered with "Remember this device" stays remembered, so the next
start-up still unlocks on its own.

### KeePass

KeePass is only known by asking KeePassRPC: a connection, a re-authentication with the saved
pairing (no prompt in KeePass), and a call for the database's name. That happens:

- once at start-up,
- after any action from the item, or after closing Vault Provider,
- after a connection fails,
- when the window gains focus, at most once every 30 seconds.

There's no background timer (decided 2026-12-03), so the item can be out of date while the window
keeps focus. **Refresh Status** checks at once.

| State | Text | Colour | Click | Menu |
| --- | --- | --- | --- | --- |
| Not checked yet | KeePass: Checking… | Neutral | Vault Provider… | Refresh Status, Vault Provider… |
| Not paired | KeePass: Not paired | Warning | Pair with KeePass… | Pair with KeePass…, Refresh Status, Vault Provider… |
| Nothing answered on the port | KeePass: Not running | Danger | Vault Provider… | Forget Pairing, Refresh Status, Vault Provider… |
| The saved pairing was rejected | KeePass: Pairing rejected | Danger | Pair with KeePass… | Pair with KeePass…, Forget Pairing, Refresh Status, Vault Provider… |
| Running, no database open (or locked) | KeePass: Locked | Warning | Vault Provider… | Forget Pairing, Refresh Status, Vault Provider… |
| Running, with a database open | KeePass: Connected | Success | Vault Provider… | Forget Pairing, Refresh Status, Vault Provider… |

"Locked" comes from KeePassRPC's `GetDatabaseName`, which returns nothing unless the active
database is open; KeePass closes a database to lock it. That's from KeePassRPC's source, and hasn't
yet been checked against a running KeePass.

### Waiting for a restart

The provider chosen in Vault Provider takes effect at the next start-up. Until then the item says
so, in the neutral colour, and a click opens Vault Provider:

| Change | Text |
| --- | --- |
| To KeePass or Bitwarden | KeePass: restart to use / Bitwarden: restart to use |
| From KeePass or Bitwarden to none | KeePass: restart to turn off / Bitwarden: restart to turn off |

## Code

| Part | Where |
| --- | --- |
| What each state shows and offers | `Vault/VaultStatus.cs` (`VaultStatusDescriber`, pure, tested state by state) |
| Following changes, and when KeePass is checked | `Vault/VaultStatusMonitor.cs` |
| The KeePass check | `PolyTerm.Engine/Credentials/KeePassStatusChecker.cs`, shared with Vault Provider's status line |
| The item | `Views/VaultStatusItem.axaml` |
| Running an action | `MainWindow.RunVaultActionAsync` |
