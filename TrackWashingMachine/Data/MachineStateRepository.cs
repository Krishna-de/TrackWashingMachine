namespace TrackWashingMachine.Data;

/// <summary>
/// Persists which user claimed a machine (pressed Start) so the claim
/// survives app restarts and is only cleared when the cycle finishes.
/// </summary>
public class MachineClaimState
{
    public int      UserId    { get; set; }
    public string   Username  { get; set; } = "";
    public DateTime ClaimedAt { get; set; }
}

public class MachineStateRepository
{
    private readonly SqliteDb _db;

    public MachineStateRepository(SqliteDb db) => _db = db;

    /// <summary>Upsert the claim for a machine.</summary>
    public async Task SaveAsync(string machineName, int userId, string username, DateTime claimedAt)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO MachineState (MachineName, UserId, Username, ClaimedAt)
            VALUES ($name, $uid, $user, $at)
            ON CONFLICT(MachineName) DO UPDATE SET
                UserId    = excluded.UserId,
                Username  = excluded.Username,
                ClaimedAt = excluded.ClaimedAt
        """;
        cmd.Parameters.AddWithValue("$name", machineName);
        cmd.Parameters.AddWithValue("$uid",  userId);
        cmd.Parameters.AddWithValue("$user", username);
        cmd.Parameters.AddWithValue("$at",   claimedAt.ToString("o"));
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Returns the active claim for a machine, or null if none.</summary>
    public async Task<MachineClaimState?> LoadAsync(string machineName)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT UserId, Username, ClaimedAt
            FROM MachineState
            WHERE MachineName = $name
        """;
        cmd.Parameters.AddWithValue("$name", machineName);

        using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;

        return new MachineClaimState
        {
            UserId    = r.GetInt32(0),
            Username  = r.GetString(1),
            ClaimedAt = DateTime.Parse(r.GetString(2))
        };
    }

    /// <summary>Removes the claim — called only when the cycle is fully done.</summary>
    public async Task ClearAsync(string machineName)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();

        var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM MachineState WHERE MachineName = $name";
        cmd.Parameters.AddWithValue("$name", machineName);
        await cmd.ExecuteNonQueryAsync();
    }
}
