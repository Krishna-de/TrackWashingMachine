using System.Globalization;
using TrackWashingMachine.Models;

namespace TrackWashingMachine.Data;

public class CycleReportRepository
{
    private readonly SqliteDb _db;
    public CycleReportRepository(SqliteDb db) => _db = db;

    // LEFT JOIN on the cycle: resolving a report by deleting its cycle must not make the
    // report itself disappear, or the audit trail vanishes with the evidence.
    private const string SelectSql = """
        SELECT r.Id, r.RecordId, r.UserId, r.Comment, r.CreatedAt, r.Status,
               r.Resolution, r.ResolvedAt,
               u.Username, COALESCE(u.Apartment,''),
               COALESCE(c.MachineType,''), c.StartTime, c.EndTime, c.EnergyUsedKWh,
               COALESCE(o.Username,''), COALESCE(o.Apartment,'')
        FROM CycleReports r
        JOIN Users u                   ON u.Id = r.UserId
        LEFT JOIN ConsumptionRecords c ON c.Id = r.RecordId
        LEFT JOIN Users o              ON o.Id = c.UserId
    """;

    private static CycleReport Map(System.Data.Common.DbDataReader r) => new()
    {
        Id         = r.GetInt32(0),
        RecordId   = r.GetInt32(1),
        UserId     = r.GetInt32(2),
        Comment    = r.GetString(3),
        CreatedAt  = ParseDate(r, 4) ?? DateTime.UtcNow,
        Status     = r.GetString(5),
        Resolution = r.IsDBNull(6) ? null : r.GetString(6),
        ResolvedAt = ParseDate(r, 7),
        Username   = r.GetString(8),
        Apartment  = r.GetString(9),
        MachineType= r.GetString(10),
        StartTime  = ParseDate(r, 11),
        EndTime    = ParseDate(r, 12),
        EnergyUsedKWh = r.IsDBNull(13) ? null : r.GetDouble(13),
        OwnerUsername  = r.GetString(14),
        OwnerApartment = r.GetString(15)
    };

    /// <summary>True once the underlying cycle has been deleted.</summary>
    public static bool CycleGone(CycleReport rep) => rep.StartTime is null;

    // PaidAt-style guard: some legacy rows store "" rather than SQL NULL.
    private static DateTime? ParseDate(System.Data.Common.DbDataReader r, int col) =>
        r.IsDBNull(col) || r.GetString(col).Length == 0
            ? null
            : DateTime.Parse(r.GetString(col), null, DateTimeStyles.RoundtripKind);

    /// <summary>Files a report. Returns the new report id.</summary>
    public async Task<int> CreateAsync(int recordId, int userId, string comment)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO CycleReports (RecordId, UserId, Comment, CreatedAt, Status)
            VALUES ($rid, $uid, $c, $at, 'open');
            SELECT last_insert_rowid();
        """;
        cmd.Parameters.AddWithValue("$rid", recordId);
        cmd.Parameters.AddWithValue("$uid", userId);
        cmd.Parameters.AddWithValue("$c",   comment);
        cmd.Parameters.AddWithValue("$at",  DateTime.UtcNow.ToString("o"));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    /// <summary>Billing state of the month a disputed cycle falls in.</summary>
    public sealed record MonthContext(string Month, double Due, double Paid)
    {
        public bool AlreadySettled => Paid >= Due - 0.001 && Due > 0;
    }

    /// <summary>
    /// What the cycle's month currently looks like on the owner's bill. Used to warn that
    /// removing a charge from an already-paid month turns into a credit rather than a refund.
    /// </summary>
    public async Task<MonthContext?> GetMonthContextAsync(int recordId)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT substr(c.StartTime,1,7) AS Month,
                   (SELECT ROUND(SUM(CEIL(MAX(0.0,((julianday(x.EndTime)-julianday(x.StartTime))*1440-5)/60.0))*0.50),2)
                      FROM ConsumptionRecords x
                     WHERE x.UserId = c.UserId AND x.EndTime IS NOT NULL
                       AND (julianday(x.EndTime)-julianday(x.StartTime))*1440 >= 5
                       AND substr(x.StartTime,1,7) = substr(c.StartTime,1,7)) AS Due,
                   COALESCE((SELECT p.AmountPaid FROM Payments p
                              WHERE p.UserId = c.UserId
                                AND p.Month = substr(c.StartTime,1,7)), 0) AS Paid
            FROM ConsumptionRecords c
            WHERE c.Id = $id
        """;
        cmd.Parameters.AddWithValue("$id", recordId);
        using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        return new MonthContext(
            r.GetString(0),
            r.IsDBNull(1) ? 0 : r.GetDouble(1),
            r.IsDBNull(2) ? 0 : r.GetDouble(2));
    }

    public async Task<CycleReport?> GetByIdAsync(int id)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = SelectSql + " WHERE r.Id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? Map(r) : null;
    }

    /// <summary>A tenant's own reports, newest first, so they can see the outcome.</summary>
    public async Task<List<CycleReport>> GetByUserAsync(int userId, int limit = 20)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = SelectSql + " WHERE r.UserId = $uid ORDER BY r.CreatedAt DESC LIMIT $lim";
        cmd.Parameters.AddWithValue("$uid", userId);
        cmd.Parameters.AddWithValue("$lim", limit);
        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<CycleReport>();
        while (await r.ReadAsync()) list.Add(Map(r));
        return list;
    }

    public async Task<List<CycleReport>> GetOpenAsync()
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = SelectSql + " WHERE r.Status IN ('open','resolving') ORDER BY r.CreatedAt ASC";
        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<CycleReport>();
        while (await r.ReadAsync()) list.Add(Map(r));
        return list;
    }

    /// <summary>
    /// True if this cycle already has a report in flight ('open' or 'resolving').
    /// Checked per cycle rather than per user so one tenant cannot file duplicates and an
    /// admin cannot stack a second report on a cycle already being worked.
    /// </summary>
    public async Task<bool> HasActiveForRecordAsync(int recordId)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT COUNT(*) FROM CycleReports WHERE RecordId = $rid AND Status IN ('open','resolving')";
        cmd.Parameters.AddWithValue("$rid", recordId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync()) > 0;
    }

    /// <summary>Cycle ids with a report still in flight, so the UI can disable re-reporting.</summary>
    public async Task<List<int>> GetActiveRecordIdsAsync()
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT RecordId FROM CycleReports WHERE Status IN ('open','resolving')";
        using var r = await cmd.ExecuteReaderAsync();
        var ids = new List<int>();
        while (await r.ReadAsync()) ids.Add(r.GetInt32(0));
        return ids;
    }

    /// <summary>Marks a report as being worked on, without changing any billing.</summary>
    public async Task AcknowledgeAsync(int id)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE CycleReports SET Status = 'resolving' WHERE Id = $id AND Status = 'open'";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task ResolveAsync(int id, string status, string resolution)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE CycleReports
            SET Status = $s, Resolution = $r, ResolvedAt = $at
            WHERE Id = $id
        """;
        cmd.Parameters.AddWithValue("$s",  status);
        cmd.Parameters.AddWithValue("$r",  resolution);
        cmd.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("o"));
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Trims minutes off a cycle's end time. Billing is derived from Start/End at query
    /// time, so shortening EndTime is all that is needed to reduce the charge.
    /// Never moves EndTime before StartTime. Returns the new duration in minutes.
    /// </summary>
    public async Task<double?> TrimMinutesAsync(int recordId, int minutes)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();

        var get = conn.CreateCommand();
        get.CommandText = "SELECT StartTime, EndTime FROM ConsumptionRecords WHERE Id = $id";
        get.Parameters.AddWithValue("$id", recordId);
        DateTime start, end;
        using (var r = await get.ExecuteReaderAsync())
        {
            if (!await r.ReadAsync() || r.IsDBNull(1)) return null;   // missing or still running
            start = DateTime.Parse(r.GetString(0), null, DateTimeStyles.RoundtripKind);
            end   = DateTime.Parse(r.GetString(1), null, DateTimeStyles.RoundtripKind);
        }

        var trimmed = end.AddMinutes(-minutes);
        if (trimmed < start) trimmed = start;

        var upd = conn.CreateCommand();
        upd.CommandText = "UPDATE ConsumptionRecords SET EndTime = $e WHERE Id = $id";
        upd.Parameters.AddWithValue("$e",  trimmed.ToString("o"));
        upd.Parameters.AddWithValue("$id", recordId);
        await upd.ExecuteNonQueryAsync();

        return Math.Round((trimmed - start).TotalMinutes, 1);
    }

    /// <summary>
    /// Deletes the cycle and closes the report in one transaction.
    /// Doing these as two independent statements previously left the report marked
    /// "Cycle deleted" when the DELETE failed, so the message reported an action that
    /// never happened. Either both land or neither does.
    /// </summary>
    public async Task DeleteRecordAndResolveAsync(int recordId, int reportId, string resolution)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        using var tx = conn.BeginTransaction();

        var del = conn.CreateCommand();
        del.Transaction = tx;
        del.CommandText = "DELETE FROM ConsumptionRecords WHERE Id = $id";
        del.Parameters.AddWithValue("$id", recordId);
        await del.ExecuteNonQueryAsync();

        // Status 'deleted' rather than 'resolved': the report row is kept as the audit
        // trail for a cycle that no longer exists, and must be distinguishable from a
        // cycle that was merely adjusted.
        var upd = conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = """
            UPDATE CycleReports
            SET Status = 'deleted', Resolution = $r, ResolvedAt = $at
            WHERE Id = $rid
        """;
        upd.Parameters.AddWithValue("$r",   resolution);
        upd.Parameters.AddWithValue("$at",  DateTime.UtcNow.ToString("o"));
        upd.Parameters.AddWithValue("$rid", reportId);
        await upd.ExecuteNonQueryAsync();

        tx.Commit();
    }
}
