using System.Text.Json;

namespace TrackWashingMachine.Data;

public sealed class CycleEndLogEntry
{
    public long      Id          { get; set; }
    public DateTime  LoggedAt    { get; set; }
    public string    Machine     { get; set; } = "";
    public string    Reason      { get; set; } = "";
    public string?   Detail      { get; set; }
    public int?      UserId      { get; set; }
    public string?   Username    { get; set; }
    public DateTime? StartedAt   { get; set; }
    public DateTime? EndedAt     { get; set; }
    public double?   DurationMin { get; set; }
    public double?   EnergyKWh   { get; set; }
    public double?   AmountDue   { get; set; }
    public string    Payload     { get; set; } = "{}";
}

/// <summary>
/// The end-of-cycle log: one row per cycle end (or cancelled claim), saying why and when.
/// Rows older than <see cref="RetentionDays"/> are pruned.
/// </summary>
public sealed class CycleEndLogRepository
{
    public const int RetentionDays = 30;

    private readonly SqliteDb _db;
    public CycleEndLogRepository(SqliteDb db) => _db = db;

    /// <summary>Stores one machine event. Fields missing from the payload are left null.</summary>
    public async Task AddAsync(DateTime loggedAt, string reason, string machine, JsonElement p)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO CycleEndLog (LoggedAt, Machine, Reason, Detail, UserId, Username,
                                     StartedAt, EndedAt, DurationMin, EnergyKWh, AmountDue, Payload)
            VALUES ($at, $m, $r, $d, $uid, $user, $start, $end, $dur, $kwh, $due, $json)
        """;
        cmd.Parameters.AddWithValue("$at",    loggedAt.ToUniversalTime().ToString("o"));
        cmd.Parameters.AddWithValue("$m",     machine);
        cmd.Parameters.AddWithValue("$r",     reason);
        cmd.Parameters.AddWithValue("$d",     (object?)(Str(p, "ended_by") ?? Str(p, "reason")) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$uid",   (object?)Int(p, "user_id") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$user",  (object?)Str(p, "username") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$start", (object?)(Str(p, "started_at") ?? Str(p, "claimed_at")) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$end",   (object?)Str(p, "ended_at") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$dur",   (object?)(Num(p, "duration_min") ?? Num(p, "waited_min")) ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$kwh",   (object?)Num(p, "energy_kwh") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$due",   (object?)Num(p, "amount_due") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$json",  p.GetRawText());
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Deletes rows logged before <paramref name="cutoffUtc"/>; returns how many.</summary>
    public async Task<int> PruneAsync(DateTime cutoffUtc)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM CycleEndLog WHERE LoggedAt < $cut";
        cmd.Parameters.AddWithValue("$cut", cutoffUtc.ToUniversalTime().ToString("o"));
        return await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Newest first, optionally for one machine.</summary>
    public async Task<List<CycleEndLogEntry>> GetRecentAsync(string? machine = null, int limit = 200)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT Id, LoggedAt, Machine, Reason, Detail, UserId, Username,
                   StartedAt, EndedAt, DurationMin, EnergyKWh, AmountDue, Payload
            FROM CycleEndLog
            WHERE $m IS NULL OR Machine = $m
            ORDER BY LoggedAt DESC, Id DESC
            LIMIT $n
        """;
        cmd.Parameters.AddWithValue("$m", (object?)machine ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$n", Math.Clamp(limit, 1, 1000));

        var list = new List<CycleEndLogEntry>();
        using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            DateTime? Dt(int i) => r.IsDBNull(i) ? null
                : DateTime.Parse(r.GetString(i), null, System.Globalization.DateTimeStyles.RoundtripKind);
            list.Add(new CycleEndLogEntry
            {
                Id          = r.GetInt64(0),
                LoggedAt    = Dt(1)!.Value,
                Machine     = r.GetString(2),
                Reason      = r.GetString(3),
                Detail      = r.IsDBNull(4) ? null : r.GetString(4),
                UserId      = r.IsDBNull(5) ? null : r.GetInt32(5),
                Username    = r.IsDBNull(6) ? null : r.GetString(6),
                StartedAt   = Dt(7),
                EndedAt     = Dt(8),
                DurationMin = r.IsDBNull(9)  ? null : r.GetDouble(9),
                EnergyKWh   = r.IsDBNull(10) ? null : r.GetDouble(10),
                AmountDue   = r.IsDBNull(11) ? null : r.GetDouble(11),
                Payload     = r.GetString(12)
            });
        }
        return list;
    }

    private static string? Str(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? Num(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;

    private static int? Int(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
}
