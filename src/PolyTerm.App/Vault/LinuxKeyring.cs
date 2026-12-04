using Tmds.DBus.Protocol;

namespace PolyTerm.App.Vault;

/// <summary>Checks the OS keychain for problems the status bar should show, and unlocks it (issue #489).</summary>
public interface IKeyringService
{
    /// <summary>Checks the keyring without unlocking anything, so it never raises a prompt. Never throws, except when cancelled.</summary>
    Task<KeyringState> CheckAsync(CancellationToken ct = default);

    /// <summary>
    /// Asks the keyring to show its own unlock prompt for the default keyring, and waits for the user. True when it's
    /// unlocked (or already was); false when the prompt was cancelled or there's no default keyring.
    /// </summary>
    Task<bool> UnlockAsync(CancellationToken ct = default);
}

/// <summary>
/// The Linux keyring, through the Secret Service on the session bus (issue #489). Passwords themselves still go
/// through <c>secret-tool</c> (<c>LinuxSecretService</c> in the engine); this only reads its state, and asks it to unlock.
///
/// Checked on polyterm-linux (Ubuntu 24.04, GNOME Keyring), 2026-12-04: each state below is told apart without a
/// prompt, and Unlock followed by Prompt shows GNOME's "Unlock Login Keyring" window. The prompt belongs to the
/// D-Bus connection that asked for it, so one connection is kept until the prompt completes.
/// </summary>
public sealed class LinuxKeyring : IKeyringService
{
    private const string BusName = "org.freedesktop.DBus";
    private const string BusPath = "/org/freedesktop/DBus";
    private const string Secrets = "org.freedesktop.secrets";
    private const string ServicePath = "/org/freedesktop/secrets";
    private const string ServiceInterface = "org.freedesktop.Secret.Service";
    private const string CollectionInterface = "org.freedesktop.Secret.Collection";
    private const string PromptInterface = "org.freedesktop.Secret.Prompt";
    private const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    private const string NoObject = "/";

    /// <summary>The longest any one D-Bus call may take before the keyring counts as not answering.</summary>
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The longest an unlock prompt is left open before it's dismissed.</summary>
    public static readonly TimeSpan PromptTimeout = TimeSpan.FromMinutes(10);

    private readonly Func<string?> _path;
    private readonly Func<string?> _sessionBus;

    /// <param name="path">Reads the PATH that <c>secret-tool</c> is looked for on; the process's own by default.</param>
    /// <param name="sessionBus">Reads the session bus address; D-Bus's own lookup by default.</param>
    public LinuxKeyring(Func<string?>? path = null, Func<string?>? sessionBus = null)
    {
        _path = path ?? (() => Environment.GetEnvironmentVariable("PATH"));
        _sessionBus = sessionBus ?? (() => DBusAddress.Session);
    }

    /// <inheritdoc />
    public async Task<KeyringState> CheckAsync(CancellationToken ct = default)
    {
        if (!IsOnPath("secret-tool", _path())) return new KeyringState(KeyringProblem.SecretToolMissing);

        try
        {
            using var connection = await ConnectAsync(ct).ConfigureAwait(false);

            if (!await NameHasOwnerAsync(connection, ct).ConfigureAwait(false))
            {
                // Not running yet. If the bus can start it, the first secret-tool call does, so it isn't started
                // here just to look at it.
                return await IsActivatableAsync(connection, ct).ConfigureAwait(false)
                    ? new KeyringState(KeyringProblem.None)
                    : new KeyringState(KeyringProblem.NoSecretService);
            }

            var keyring = await ReadDefaultAliasAsync(connection, ct).ConfigureAwait(false);
            if (keyring == NoObject) return new KeyringState(KeyringProblem.NoDefaultKeyring);

            var locked = (await GetPropertyAsync(connection, keyring, "Locked", ct).ConfigureAwait(false)).GetBool();
            if (!locked) return new KeyringState(KeyringProblem.None);

            var name = (await GetPropertyAsync(connection, keyring, "Label", ct).ConfigureAwait(false)).GetString();
            return new KeyringState(KeyringProblem.Locked, name);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // No session bus, a keyring that doesn't answer, or one that answers wrongly: PolyTerm can't use it.
            return new KeyringState(KeyringProblem.NoSecretService, Error: ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task<bool> UnlockAsync(CancellationToken ct = default)
    {
        using var connection = await ConnectAsync(ct).ConfigureAwait(false);

        var keyring = await ReadDefaultAliasAsync(connection, ct).ConfigureAwait(false);
        if (keyring == NoObject) return false;

        var prompt = await CallAsync(connection, UnlockMessage(connection, keyring), static (m, _) =>
        {
            var reader = m.GetBodyReader();
            reader.ReadArrayOfObjectPath(); // what's already unlocked
            return reader.ReadObjectPathAsString();
        }, ct).ConfigureAwait(false);
        if (prompt == NoObject) return true; // already unlocked: no prompt needed

        var completed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = await connection.WatchSignalAsync(Secrets, prompt, PromptInterface, "Completed",
            static (m, _) => m.GetBodyReader().ReadBool(),
            notification =>
            {
                if (notification.HasValue) completed.TrySetResult(notification.Value);
                else if (notification.IsCompletion && notification.Exception is { } ex) completed.TrySetException(ex);
            },
            ObserverFlags.None, emitOnCapturedContext: false).AsTask().WaitAsync(CallTimeout, ct).ConfigureAwait(false);

        await connection.CallMethodAsync(PromptMessage(connection, prompt)).WaitAsync(CallTimeout, ct).ConfigureAwait(false);

        // Cancelled (PolyTerm closing) or timed out: the connection closes and the prompt is left for the user to
        // answer or cancel. Never Prompt.Dismiss: on polyterm-linux (2026-12-04, GNOME Keyring on Ubuntu 24.04) it
        // made gnome-keyring-daemon abort, while leaving the prompt kept the daemon running.
        var dismissed = await completed.Task.WaitAsync(PromptTimeout, ct).ConfigureAwait(false);
        return !dismissed;
    }

    /// <summary>Whether <paramref name="program"/> is a file in one of <paramref name="path"/>'s folders, as a process start would find it.</summary>
    internal static bool IsOnPath(string program, string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        foreach (var folder in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(folder, program))) return true;
            }
            catch (ArgumentException)
            {
                // A PATH entry with characters a path can't have: skip it, as the OS would.
            }
        }
        return false;
    }

    private async Task<DBusConnection> ConnectAsync(CancellationToken ct)
    {
        var address = _sessionBus();
        if (string.IsNullOrEmpty(address)) throw new InvalidOperationException("There's no D-Bus session bus.");

        var connection = new DBusConnection(address);
        try
        {
            await connection.ConnectAsync().AsTask().WaitAsync(CallTimeout, ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static Task<T> CallAsync<T>(DBusConnection connection, MessageBuffer message, MessageValueReader<T> reader, CancellationToken ct) =>
        connection.CallMethodAsync(message, reader).WaitAsync(CallTimeout, ct);

    private static Task<bool> NameHasOwnerAsync(DBusConnection connection, CancellationToken ct)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(BusName, BusPath, BusName, "NameHasOwner", "s", MessageFlags.None);
        writer.WriteString(Secrets);
        return CallAsync(connection, writer.CreateMessage(), static (m, _) => m.GetBodyReader().ReadBool(), ct);
    }

    private static async Task<bool> IsActivatableAsync(DBusConnection connection, CancellationToken ct)
    {
        MessageBuffer message;
        using (var writer = connection.GetMessageWriter())
        {
            writer.WriteMethodCallHeader(BusName, BusPath, BusName, "ListActivatableNames", null, MessageFlags.None);
            message = writer.CreateMessage();
        }
        var names = await CallAsync(connection, message, static (m, _) => m.GetBodyReader().ReadArrayOfString(), ct).ConfigureAwait(false);
        return names.Contains(Secrets);
    }

    /// <summary>The default keyring's object path, or "/" when there's none.</summary>
    private static Task<string> ReadDefaultAliasAsync(DBusConnection connection, CancellationToken ct)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Secrets, ServicePath, ServiceInterface, "ReadAlias", "s", MessageFlags.None);
        writer.WriteString("default");
        return CallAsync(connection, writer.CreateMessage(), static (m, _) => m.GetBodyReader().ReadObjectPathAsString(), ct);
    }

    private static Task<VariantValue> GetPropertyAsync(DBusConnection connection, string keyring, string property, CancellationToken ct)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Secrets, keyring, PropertiesInterface, "Get", "ss", MessageFlags.None);
        writer.WriteString(CollectionInterface);
        writer.WriteString(property);
        return CallAsync(connection, writer.CreateMessage(), static (m, _) => m.GetBodyReader().ReadVariantValue(), ct);
    }

    private static MessageBuffer UnlockMessage(DBusConnection connection, string keyring)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Secrets, ServicePath, ServiceInterface, "Unlock", "ao", MessageFlags.None);
        writer.WriteArray(new[] { new ObjectPath(keyring) });
        return writer.CreateMessage();
    }

    /// <summary>Prompt.Prompt, with no parent window: the keyring places the prompt itself.</summary>
    private static MessageBuffer PromptMessage(DBusConnection connection, string prompt)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(Secrets, prompt, PromptInterface, "Prompt", "s", MessageFlags.None);
        writer.WriteString("");
        return writer.CreateMessage();
    }
}
