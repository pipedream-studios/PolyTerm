using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PolyTerm.Engine.Credentials;

namespace PolyTerm.Engine.Storage;

/// <summary>
/// The pairings with KeePassXC, one for each database, since KeePassXC keeps the other half inside the database
/// (issue #654). Stored in PolyTerm's own database, as <see cref="KeePassPairingStore"/> does.
/// </summary>
public sealed class KeePassXcPairingStore
{
    private readonly string _connectionString;
    private readonly ILogger<KeePassXcPairingStore> _logger;

    /// <summary>Opens (creating if needed) the SQLite database at <paramref name="dbPath"/> and ensures the schema exists.</summary>
    public KeePassXcPairingStore(string dbPath, ILogger<KeePassXcPairingStore> logger)
    {
        _connectionString = $"Data Source={dbPath};Mode=ReadWriteCreate;Pooling=False;";
        _logger = logger;

        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS keepassxc_pairing (
                database_hash  TEXT PRIMARY KEY,
                association_id TEXT NOT NULL,
                id_key         TEXT NOT NULL,
                paired_at      TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    /// <summary>The pairing with the database KeePassXC calls <paramref name="databaseHash"/>, or null for none.</summary>
    public async Task<KeePassXcAssociation?> FindAsync(string databaseHash, CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT association_id, id_key FROM keepassxc_pairing WHERE database_hash = $hash";
        cmd.Parameters.AddWithValue("$hash", databaseHash);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false)
            ? new KeePassXcAssociation(reader.GetString(0), reader.GetString(1))
            : null;
    }

    /// <summary>Whether PolyTerm has paired with any database, for telling the user what to do while one is locked.</summary>
    public async Task<bool> AnyAsync(CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM keepassxc_pairing)";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture) != 0;
    }

    /// <summary>Keeps a pairing, replacing any earlier one for the same database.</summary>
    public async Task SaveAsync(string databaseHash, KeePassXcAssociation association, CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO keepassxc_pairing (database_hash, association_id, id_key, paired_at)
            VALUES ($hash, $id, $key, $at)
            ON CONFLICT(database_hash) DO UPDATE SET
                association_id = excluded.association_id,
                id_key         = excluded.id_key,
                paired_at      = excluded.paired_at
            """;
        cmd.Parameters.AddWithValue("$hash", databaseHash);
        cmd.Parameters.AddWithValue("$id", association.Id);
        cmd.Parameters.AddWithValue("$key", association.IdKey);
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        _logger.LogInformation("Saved the KeePassXC pairing \"{Id}\".", association.Id);
    }

    /// <summary>Forgets every pairing ("Forget Pairing"). KeePassXC keeps its half until the user removes it there.</summary>
    public async Task RemoveAllAsync(CancellationToken ct = default)
    {
        await using var conn = OpenConnection();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM keepassxc_pairing";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }
}
