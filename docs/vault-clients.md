# Vault clients

A vault app is an external store PolyTerm reads credentials from, such as KeePass or Bitwarden. PolyTerm only reads
from it. The OS keychain is always on and isn't one (see [`storage.md`](storage.md#providers)).

Each vault is described by one **definition**, listed in one **registry**. The settings file, start-up, Vault
Provider, the status bar item, unlock at connect, the log-in menu item and the credential picker all work from those,
so adding a vault needs no edits to them. Vault apps are built in and ship with PolyTerm: there are no plug-ins
loaded at run time.

## Adding a vault app

### The files to add

| File | What it holds |
|---|---|
| `src/PolyTerm.Engine/Credentials/<Name>Provider.cs` | The app's client and its `ICredentialProvider`. No UI |
| `src/PolyTerm.Engine/EngineServiceCollectionExtensions.cs` (add to it) | `AddPolyTerm<Name>(options)`, which registers them |
| `src/PolyTerm.App/Vault/<Name>/<Name>Vault.cs` | The definition: a `VaultDefinition` |
| `src/PolyTerm.App/Vault/<Name>/<Name>ActiveVault.cs` | The live part: an `ActiveVault` |
| `src/PolyTerm.App/Views/` | Its own dialogs, such as pairing or log-in, if it needs any |
| `tests/Shared/Vaults/Fake<Name>Server.cs` | A fake of the app |
| `tests/PolyTerm.App.Tests/Vaults/<Name>ContractTests.cs` | The shared tests, run against the fake |
| `docs/<name>.md` | What the user sets up, if more than the set-up note |

### The line that registers it

In `src/PolyTerm.App/Vault/VaultRegistry.cs`:

```csharp
public static IReadOnlyList<VaultDefinition> All { get; } =
[
    KeePassVault.Instance,
    KeePassXcVault.Instance,
    BitwardenVault.Instance,
    ExampleVault.Instance, // the new one
];
```

## The provider

- **`ProviderId` is the definition's `Id`.** It's saved in settings and in every connection that uses the vault, so it
  never changes.
- **`BrowseAsync` returns names and usernames, never secrets.** Secrets are only read by `ResolveAsync`, whose caller
  disposes the `CredentialMaterial`. Don't log them.
- **`ResolveAsync` throws `VaultUnavailableException` for what the user can fix**, with the `VaultProblem`:
  `NotRunning`, `NotPaired`, `PairingRejected`, `Locked` or `LoggedOut`. That is what makes a connection offer to fix
  it and try again. A missing item is an `InvalidOperationException`. The message is shown to the user.
- **Optional, for what not every app can do:**

| Add | When |
|---|---|
| `ICredentialLookup` | The store can't always be listed. While `CanListAsync` says no, the picker asks for the items for the connection's address, such as `ssh://host:22`, and edit dialogs call `DescribeUnlisted` to display a saved reference. A folder has no address, so the picker shows `ListingHint` there |
| `CredentialSummary.UnavailableReason` | An item can be listed but not used. The picker greys it out and shows the reason |
| `ICredentialDescriber` | The store can never be listed: the edit dialogs name a saved item from its reference |
| `ICredentialMatcher` | A saved reference holds more than the item's ID, so it can differ from the listed item's: KeePassXC saves the URL too, and it depends on how the item was picked |
| `ICredentialBrowseNotice` | A list can leave items out, and the user should be told |

## The definition

| Member | What it says |
|---|---|
| `Id`, `DisplayName` | Who it is |
| `Platforms` | Where it's offered. Elsewhere it isn't listed, a saved choice of it counts as no vault, and a connection using it says where it's offered |
| `ReplacementId` | The vault Vault Provider selects where a saved choice of this one isn't offered |
| `SetupNote`, `DocsPage` | What has to be set up outside PolyTerm |
| `Settings` | Everything it keeps, as `VaultSetting<T>`. One with a `Label` and a `Parser` gets a box in Vault Provider; one without is PolyTerm's own, such as a device ID |
| `AddServices` | What it needs even when it isn't the chosen vault, such as a pairing store: Vault Provider can pair before the restart |
| `AddProvider` | Registers the provider from the settings. Only called for the chosen vault |
| `Activate` | Makes the live part, at start-up |
| `WindowActions` | The buttons under its settings in Vault Provider. `context.IsChosen` says whether it's the saved choice |
| `CheckWindowAsync` | The status line in Vault Provider, from what's typed there, which may not be saved |

## The live part

`ActiveVault` is the vault this run uses. Only `Definition` and `Describe` are required.

| Member | Override it when |
|---|---|
| `Describe` | Always. The status bar item's text, colour, icon, tooltip and actions, from what's already known, without asking the app |
| `CheckAsync` | The app has to be asked for its state. There's no background timer: it's called at start-up, after a vault action, after a failed connection, when opening the credential picker, on `RequestCheck`, and when the window gains focus (throttled to once per 30 s) |
| `RaiseChanged` (call it) | The app announces changes, such as lock and unlock, itself, and `Describe` already has the new state |
| `RequestCheck` (call it) | The app announces that something changed, but it has to be asked what: the status bar calls `CheckAsync` again and shows its notice |
| `VerifyAsync` | Refresh Status should check with the server that what's known still holds |
| `StartUpAsync` | It does something as PolyTerm starts, such as unlocking |
| `RunAsync` | It has actions of its own, such as Pair, Unlock or Lock |
| `LogInAction` | It has a log-in: this puts "*Name* Login…" in the menu |
| `FixAsync` | PolyTerm can help when a connection can't get its credential |

A status whose `PrimaryAction` is one of the vault's own actions is what the status bar item and the credential
picker offer to fix it. Otherwise use `VaultAction.OpenVaultProvider`.

## The fake and the shared tests

**The fake has to behave like the real app.** Write it from the app's own source or protocol description, not from
PolyTerm's client, then check it against the real app. A fake KeePassRPC that was more forgiving than the real one
hid a bug that stopped pairing altogether (issue #497).

The fake is a real server on a local port where the app is one. Put it in `tests/Shared/Vaults/`, which both
`PolyTerm.App.Tests` and `PolyTerm.Engine.Tests` compile, so there's one copy.

Then subclass `VaultContractTests`:

| Member | What it does in the test |
|---|---|
| `Vault` | The definition |
| `Entry` | A saved reference to the fake's one item, with the username `Username` and password `Password` |
| `Configure` | Points the vault's settings at the fake |
| `SetUpAsync` | Pairs or logs in, as the user does. It's called again after `Revoke` |
| `Lock`, `UnlockAsync` | The vault locks and unlocks |
| `Revoke` | The app stops trusting PolyTerm |
| `Stop` | The app stops running |
| `DisposeFake` | Stops the fake |

The subclass gets these tests, and `VaultContractCoverageTests` fails until every registered vault has one:

- Before set-up, nothing resolves and the status says so.
- Once paired or logged in, the item is found and resolves.
- After the app stops trusting PolyTerm, setting up again works.
- While locked, resolving says so, and works again once unlocked.
- While the app isn't running, nothing resolves.
- Cancelling the offer to set up, or to unlock, doesn't retry the connection and changes nothing.
- A problem already fixed elsewhere is retried without asking.

Test what's particular to the app, such as its protocol and its dialogs, in tests of its own.
