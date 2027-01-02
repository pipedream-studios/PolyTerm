# The status bar

The strip along the bottom of the main window (`Views/MainWindow.axaml`, bound to `MainViewModel`).
Only the vault and keyring items and the update notice can be clicked.

| Where | What | When |
| --- | --- | --- |
| Left | A green dot and "No active connections" / "1 active connection" / "N active connections" | Always. The dot only shows while something is connected |
| Left, after that | An indeterminate progress bar and text such as "Connecting to …" | While a connection is being made (every connect path reports through `BeginConnecting`) |
| Right edge | The [vault item](#the-vault-item): the credential vault's state | While KeePass, KeePassXC or Bitwarden is the vault provider, or a change of provider is waiting for a restart |
| Left of the vault item | The [keyring item](#the-keyring-item): what's wrong with the Linux keyring | On Linux, while the keyring has a problem |
| Left of those | The [update notice](#the-update-notice): "PolyTerm 1.8.0 is available" | When a check finds a newer version while PolyTerm is open, until it's clicked |
| Left of those | The active tab's title, greyed | While a tab is open |
| Left of the title | A short-lived notice in the accent colour, such as "Copied 12 characters to clipboard" | A few seconds after the event (`ShowStatusNotice`) |

The status bar always stays at the window's bottom edge. The bars that come and go sit above it, next
to the content, and aren't part of it
([#518](https://github.com/pipedream-studios/PolyTerm/issues/518)). From the status bar upwards:
the connection error banner (`ConnectionErrorBanner`), the import result banner, then the broadcast
bar. While a banner shows, a status bar item's tooltip covers the banner's right end for as long as
the pointer stays on the item.

## The vault item

Added in [#487](https://github.com/pipedream-studios/PolyTerm/issues/487), part of
[#486](https://github.com/pipedream-studios/PolyTerm/issues/486). It shows the state of the external
vault chosen in **View → Vault Provider…**, and acts on it.

- **Click** runs the action that fits the state (the "Click" column below).
- **Right-click** opens a menu with every action that applies now.
- **Tooltip:** the server or port, the account or database, and when the state was last checked. It
  opens just above the status bar, right-aligned with the item, so the item stays visible
  ([#511](https://github.com/pipedream-studios/PolyTerm/issues/511)). The keyring item's tooltip
  does the same.
- **Screen readers** get "Credential vault, *state*. Click: *action*".
- **Colours** come from the theme's `PolyTerm.Status.Success.Text`, `Warning.Text` and `Danger.Text`
  tokens, for the icon and the text. The icons are `vault.unlocked`, `vault.locked` and
  `vault.problem` from the [icon set](icon-sets.md).

It's hidden when no external vault is chosen. The OS keychain, which is always on, has its own
[keyring item](#the-keyring-item), shown only when it has a problem.

### Bitwarden

Bitwarden's state is held in memory, so the item follows it as soon as it changes: a login, an
unlock, the automatic unlock at start-up, Lock, an expired session, or a vault request finding the
server unreachable or answering again ([#653](https://github.com/pipedream-studios/PolyTerm/issues/653)).
When the server rejects an expired access token with 401, PolyTerm refreshes it automatically using
the session's refresh token; if the server refuses the refresh (or no refresh token is held), the
vault locks itself and the item switches to **Bitwarden: Locked**
([#500](https://github.com/pipedream-studios/PolyTerm/issues/500)). If the server can't be reached
or answers with an error instead, the session stays unlocked and the item switches to
**Bitwarden: Unreachable** until a sync or **Refresh Status** succeeds again.
**Refresh Status** (in the item's menu or in **Vault Provider**) verifies an unlocked session against
the server's `/api/accounts/revision-date` endpoint so an expired session or server outage is
detected immediately.

| State | Text | Colour | Click | Menu |
| --- | --- | --- | --- | --- |
| Unlocked | Bitwarden: Unlocked | Success | Vault Provider… | Lock, Refresh Status, Vault Provider… |
| Unlocked, server unreachable | Bitwarden: Unreachable | Danger | Vault Provider… | Lock, Refresh Status, Vault Provider… |
| Locked (logged in earlier this run) | Bitwarden: Locked | Warning | Unlock… | Unlock…, Refresh Status, Vault Provider… |
| Logged out | Bitwarden: Logged out | Warning | Log In… | Log In…, Refresh Status, Vault Provider… |

**Lock** forgets the keys for the rest of this run but keeps the account, so unlocking needs only
the master password. A device remembered with "Remember this device" stays remembered, so the next
start-up still unlocks on its own.

The login dialog starts with "Remember this device" ticked when the account already has a remembered
device, so unlocking again keeps it, with a fresh token in place of one the server may have revoked.
Unticking it and logging in forgets the device.

### KeePass

KeePass is offered on Windows only. It's only known by asking KeePassRPC: a connection, a re-authentication with the saved
pairing (no prompt in KeePass), and a call for the database's name. That happens:

- once at start-up,
- after any action from the item, or after closing Vault Provider,
- when the [credential picker](#in-the-credential-picker) opens on KeePass, or switches to it,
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

### KeePassXC

KeePassXC is asked over its browser integration. It's checked at the same times as KeePass, and also
when KeePassXC says it has locked, unlocked or quit
([#656](https://github.com/pipedream-studios/PolyTerm/issues/656)). That it has started is only found
by the other checks.

| State | Text | Colour | Click | Menu |
| --- | --- | --- | --- | --- |
| Not checked yet | KeePassXC: Checking… | Neutral | Vault Provider… | Refresh Status, Vault Provider… |
| Not paired | KeePassXC: Not paired | Warning | Pair with KeePassXC… | Pair with KeePassXC…, Refresh Status, Vault Provider… |
| Nothing answered | KeePassXC: Not running | Danger | Vault Provider… | Forget Pairing, Refresh Status, Vault Provider… |
| The saved pairing was rejected | KeePassXC: Pairing rejected | Danger | Pair with KeePassXC… | Pair with KeePassXC…, Forget Pairing, Refresh Status, Vault Provider… |
| The database is locked | KeePassXC: Locked | Warning | Unlock KeePassXC… | Unlock KeePassXC…, Forget Pairing, Refresh Status, Vault Provider… |
| The database is unlocked and paired | KeePassXC: Connected | Success | Vault Provider… | Forget Pairing, Refresh Status, Vault Provider… |

**Unlock KeePassXC…** has KeePassXC show its own unlock window, and waits for it. PolyTerm never sees
what unlocks the database.

### Notices

When the vault changes without the user doing it, the status bar's short-lived notice says so
([#488](https://github.com/pipedream-studios/PolyTerm/issues/488)). Each change gives one notice,
not one per check. Changes the user makes (from the item, a dialog, or Refresh Status) give none:
the item already shows them.

**Bitwarden's automatic unlock at start-up.** It starts before the window opens, so its notice can
wait for the window. Nothing is said when there's no remembered device to try, or when the user
unlocked first.

| What happened | Notice |
| --- | --- |
| Unlocked | Bitwarden unlocked automatically |
| The server couldn't be reached, or had an error | Bitwarden couldn't unlock automatically: the vault server isn't available |
| The server refused the remembered login (expired or revoked) | Bitwarden couldn't unlock automatically: the saved login has expired. Log in again. |
| The remembered entry in the OS keychain is corrupt | Bitwarden couldn't unlock automatically: the saved login is unreadable. Log in again. |

**KeePass.** Checks after a failed connection or when the window gains focus compare with the
check before; the first check at start-up and checks after the user's own actions only set what
later checks compare with. Changes to or from "Not paired" give no notice, since only the user
pairs or forgets.

| Change | Notice |
| --- | --- |
| Anything to Not running | KeePass stopped responding |
| Not running to Connected | KeePass is responding again |
| Not running to Locked | KeePass is responding again, but its database is locked |
| Connected to Locked | KeePass database locked |
| Locked to Connected | KeePass database unlocked |
| Anything to Pairing rejected | KeePass rejected PolyTerm's pairing. Pair again to use KeePass. |
| Pairing rejected to Connected | KeePass connected |

**KeePassXC** gives the same notices, with its own name, and also when it says it has locked,
unlocked or quit.

### Waiting for a restart

The provider chosen in Vault Provider takes effect at the next start-up. Until then the item says
so, in the neutral colour, and a click opens Vault Provider:

| Change | Text |
| --- | --- |
| To a vault, such as Bitwarden | Bitwarden: restart to use |
| From a vault to none | Bitwarden: restart to turn off |

A KeePass choice saved on macOS or Linux, where KeePass isn't offered, counts as none
([#503](https://github.com/pipedream-studios/PolyTerm/issues/503)).

### When a connection needs the vault

When a connection started from the connection tree can't get its credential because the vault
isn't usable, PolyTerm offers to fix it, then tries the connection again
([#490](https://github.com/pipedream-studios/PolyTerm/issues/490)). Decided 2026-12-05: the offer
is the item's own dialog, with no question first.

| Problem | What opens |
| --- | --- |
| Bitwarden locked | The Bitwarden dialog, to unlock |
| Bitwarden logged out | The Bitwarden dialog, to log in |
| Bitwarden server unreachable or returning an error | "The Bitwarden server at *URL* isn't answering. Check your network connection and that the server is running, then choose Retry." (Retry / Cancel) |
| KeePass not paired, or the pairing rejected | Pair with KeePass |
| KeePass not running | "KeePass isn't answering on port *N*. Start KeePass, with the KeePassRPC plugin installed, and unlock its database. Then choose Retry." (Retry / Cancel) |
| KeePass running, no database open | "KeePass has no open database. Open or unlock it in KeePass, then choose Retry." (Retry / Cancel) |
| KeePassXC not paired, or the pairing rejected | Pair with KeePassXC |
| KeePassXC locked | KeePassXC's unlock window, with PolyTerm waiting for it |
| KeePassXC not running | "KeePassXC isn't answering. Start it, turn on browser integration and unlock your database. Then choose Retry." (Retry / Cancel) |

- **Cancel** fails the connection with the vault's error in the error banner, as before.
- **Each problem is offered once per connection.** If it's still there after the dialog, the
  connection fails instead of asking again. A different problem is offered: after starting KeePass,
  its database can still be locked.
- **Jump hosts:** every credential in the chain is read before connecting, so one unlock covers
  them all.
- **Several connections failing together** ask one at a time. Before asking, the vault is read
  again, so a vault the first dialog fixed isn't asked about twice.
- **Automatic reconnects** (SSH) never ask. They keep retrying, and succeed once the vault is
  unlocked from the item.
- **MCP and the CLI** never ask. Their error is the vault's message, such as "Bitwarden vault is
  not unlocked."

### In the credential picker

The connection dialog's **Browse…** picker shows the same state, under the provider list, while the
selected provider is the vault this run uses
([#491](https://github.com/pipedream-studios/PolyTerm/issues/491)). It has the item's icon, text,
colour and tooltip, and a button for the action that fits:

| State | Button |
| --- | --- |
| Bitwarden locked | Unlock… |
| Bitwarden logged out | Log In… |
| Bitwarden server unreachable | Check Again |
| KeePass not paired, or the pairing rejected | Pair with KeePass… |
| KeePass not running, or no database open | Check Again |
| KeePassXC not paired, or the pairing rejected | Pair with KeePassXC… |
| KeePassXC locked | Unlock KeePassXC… |
| KeePassXC not running | Check Again |
| Unlocked or connected | None |

- **Dialogs open over the picker.** Whenever the state changes, the picker lists the entries again,
  without being reopened: a vault that became usable fills the list, and the line under the list
  follows the state. That also happens when the state changes on its own while the picker is open,
  such as Bitwarden's automatic unlock finishing.
- **Check Again** re-checks the vault, for problems fixed outside PolyTerm: starting KeePass or
  KeePassXC, unlocking its database, or bringing the Bitwarden server back online.
- **A change waiting for a restart** doesn't show here. The picker lists this run's providers, so it
  shows the state of the vault this run uses.
- **The OS keychain** gets no state in the picker.

## The keyring item

Added in [#489](https://github.com/pipedream-studios/PolyTerm/issues/489), part of
[#486](https://github.com/pipedream-studios/PolyTerm/issues/486). PolyTerm always saves passwords in
the OS keychain as well as in any external vault. On Linux that's the keyring (the Secret Service,
through `secret-tool`), which can be missing or locked. This item shows when it is, and is hidden
otherwise. It sits left of the vault item, so both can show at once (decided 2026-12-04).

It looks and works like the vault item: click, right-click menu, tooltip and colours. Screen readers
get "Linux keyring, *state*. Click: *action*".

| Problem | Text | Colour | Click | Menu |
| --- | --- | --- | --- | --- |
| `secret-tool` isn't on the PATH | Keyring: secret-tool missing | Danger | What to Do… | What to Do…, Refresh Status |
| Nothing provides the Secret Service, or there's no session bus | Keyring: Not available | Danger | What to Do… | What to Do…, Refresh Status |
| No default keyring (the first save asks to create one) | Keyring: Not set up | Warning | What to Do… | What to Do…, Refresh Status |
| The default keyring is locked | Keyring: Locked | Warning | Unlock Keyring… | Unlock Keyring…, Refresh Status |

- **What to Do…** explains the problem and how to fix it, with **Check Again**.
- **Unlock Keyring…** asks the keyring to show its own unlock prompt (GNOME's "Unlock Login
  Keyring"), and says "Keyring unlocked" when it is. Cancelling the prompt leaves the item as it was.
- **Not checked:** a keyring service that isn't running yet but can be started by D-Bus counts as
  fine. The first `secret-tool` call starts it, and the next check sees its state; it isn't
  started just to look at it.

**How it's checked.** A few calls on the session bus, which never raise a prompt: whether
`org.freedesktop.secrets` is running or can be started, `ReadAlias("default")` for the default
keyring, and that keyring's `Locked` and `Label`. It runs at start-up, every time the window gains
focus (closing a dialog that failed to save a password gives it focus back), after a connection fails,
and after an action from the item. Checked on Ubuntu 24.04 (GNOME Keyring) on
2026-12-04, in every state above.

**macOS and Windows** show nothing (checked 2026-12-04): macOS asks to unlock a locked login keychain
itself, and Windows' Credential Manager has no lock.

**Don't call `Prompt.Dismiss`.** On GNOME Keyring 46 it made the keyring daemon abort. If PolyTerm
stops waiting for an unlock prompt, it closes its D-Bus connection instead, and the prompt stays for
the user to answer.

## The update notice

Added in [#843](https://github.com/pipedream-studios/PolyTerm/issues/843). An automatic check that finds a newer
version while PolyTerm is open says so here, in the accent colour, instead of opening the update window over a session.
So does the check at start-up if a session is already open.

- **It never takes the keyboard.** Clicking it opens the update window, and the session gets the keyboard back when
  that closes.
- **Each version is mentioned once per run.** The notice goes when it's clicked, or when **Help → Check for Updates…**
  has shown the same version. A newer version replaces it.
- **When checks are made:** 24 hours after the last one that worked, or an hour after one that failed. PolyTerm
  compares clock times every 10 minutes, because a timer may not count time asleep.

## Code

| Part | Where |
| --- | --- |
| What each vault state shows and offers, and each notice's text | `Vault/Bitwarden/BitwardenActiveVault.cs`, `Vault/KeePass/KeePassActiveVault.cs`, `Vault/KeePassXc/KeePassXcActiveVault.cs`; shared pending-restart, tooltip and picker helpers in `Vault/VaultStatus.cs` (`VaultStatusDescriber`) |
| Following changes, when KeePass is checked, and which changes give a notice | `Vault/VaultStatusMonitor.cs` |
| How the automatic unlock went | `PolyTerm.Engine/Credentials/BitwardenApiClient.cs` (`TryAutoUnlockAsync`, `BitwardenAutoUnlockResult`) |
| The KeePass and KeePassXC checks | `PolyTerm.Engine/Credentials/KeePassStatusChecker.cs` and `KeePassXcStatusChecker.cs`, shared with Vault Provider's status line |
| What each keyring problem shows, and the What to Do… text | `Vault/KeyringStatus.cs` (`KeyringStatusDescriber`) |
| The keyring check and unlock, over D-Bus (Tmds.DBus.Protocol) | `Vault/LinuxKeyring.cs` |
| When the keyring is checked | `Vault/KeyringStatusMonitor.cs` |
| Both items | `Views/VaultStatusItem.axaml`, bound to an `IVaultStatusSource` |
| Running an action | `Views/WindowVault.cs` (`RunVaultActionAsync`, `RunKeyringActionAsync`) |
| Which vault problem stopped a connection | `VaultUnavailableException` (`PolyTerm.Engine.Abstractions`), thrown by the Bitwarden, KeePass and KeePassXC providers |
| When to check for updates | `Updates/UpdateChecker.cs` (`KeepCheckingAsync`) |
| The update notice | `Views/WindowUpdates.cs` (`ShowUpdateNotice`, `OpenUpdateNoticeAsync`) |
| Offering the fix at connect time, and trying again | `ConnectionTreeViewModel.ConnectNodeAsync` (`FixVault`), `WindowVault.FixVaultAsync` |
| The vault's state in the credential picker | `Views/CredentialPickerDialog.axaml(.cs)` (`CredentialPickerVault`), `VaultStatusMonitor.ProviderStatus`, `VaultStatusDescriber.PickerAction` |
