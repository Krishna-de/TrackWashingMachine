using System.Globalization;

namespace TrackWashingMachine.Data;

/// <summary>
/// The hourly rates tenants pay. A new rate starts now or on a future day, never earlier,
/// and a rate can only be changed or deleted while no cycle has started under it, so a
/// cycle's price is fixed once it has run: no tenant's balance moves because the admin
/// edited a rate.
/// </summary>
public class BillingRateRepository
{
    private readonly SqliteDb _db;
    public BillingRateRepository(SqliteDb db) => _db = db;

    /// <summary>Clock seam for tests.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    private DateOnly Today => DateOnly.FromDateTime(UtcNow());

    public async Task<List<BillingRate>> GetAllAsync()
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, ValidFrom, PerHour, Notes FROM BillingRates ORDER BY ValidFrom";
        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<BillingRate>();
        while (await r.ReadAsync())
            list.Add(new BillingRate
            {
                Id = r.GetInt32(0), ValidFrom = r.GetString(1), PerHour = r.GetDouble(2),
                Notes = r.IsDBNull(3) ? null : r.GetString(3)
            });
        return list;
    }

    /// <summary>Ids of rates no cycle has started under yet, which may still be changed or deleted.</summary>
    public async Task<HashSet<int>> GetUnusedIdsAsync()
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT r.Id FROM BillingRates r
            WHERE NOT EXISTS (SELECT 1 FROM ConsumptionRecords c WHERE c.StartTime >= r.ValidFrom)
              AND r.Id <> (SELECT Id FROM BillingRates ORDER BY ValidFrom LIMIT 1)
        """;
        using var rd = await cmd.ExecuteReaderAsync();
        var ids = new HashSet<int>();
        while (await rd.ReadAsync()) ids.Add(rd.GetInt32(0));
        return ids;
    }

    /// <summary>Loads the rates into <see cref="BillingRules"/> for the C# side.</summary>
    public async Task RefreshCacheAsync() => BillingRules.SetRates(await GetAllAsync());

    /// <summary>
    /// Adds a rate. A future day starts at midnight UTC (replacing an upcoming rate set for
    /// that day); today means from this moment on, so cycles that already started today
    /// keep their price. Returns the rate's start, or an error for a day in the past.
    /// </summary>
    public async Task<(string? ValidFrom, string? Error)> SaveAsync(DateOnly day, double perHour, string? notes)
    {
        if (day < Today)
            return (null, "A new rate can start today at the earliest, so no cycle that already ran changes price");

        var validFrom = day == Today
            ? UtcNow().ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
            : day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        using (var conn = _db.GetConnection())
        {
            await conn.OpenAsync();
            var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO BillingRates (ValidFrom, PerHour, Notes, CreatedAt)
                VALUES ($from, $rate, $notes, $at)
                ON CONFLICT(ValidFrom) DO UPDATE SET PerHour = $rate, Notes = $notes
            """;
            cmd.Parameters.AddWithValue("$from",  validFrom);
            cmd.Parameters.AddWithValue("$rate",  perHour);
            cmd.Parameters.AddWithValue("$notes", (object?)notes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$at",    UtcNow().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync();
        }
        await RefreshCacheAsync();
        return (validFrom, null);
    }

    /// <summary>
    /// Deletes a rate no cycle has started under, e.g. one set by mistake. The first rate
    /// and any rate a cycle was priced at stay.
    /// </summary>
    public async Task<bool> DeleteAsync(int id)
    {
        if (!(await GetUnusedIdsAsync()).Contains(id)) return false;
        int n;
        using (var conn = _db.GetConnection())
        {
            await conn.OpenAsync();
            var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM BillingRates
                WHERE Id = $id
                  AND NOT EXISTS (SELECT 1 FROM ConsumptionRecords c WHERE c.StartTime >= BillingRates.ValidFrom)
            """;
            cmd.Parameters.AddWithValue("$id", id);
            n = await cmd.ExecuteNonQueryAsync();
        }
        if (n > 0) await RefreshCacheAsync();
        return n > 0;
    }

    /// <summary>
    /// Tenants' usage in one month (UTC), for previewing a new rate: how many started hours
    /// were billed and what they came to.
    /// </summary>
    public async Task<(int Blocks, double Charged)> GetMonthUsageAsync(int year, int month)
    {
        var from = new DateOnly(year, month, 1);
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT COALESCE(SUM({BillingRules.BlocksSql("c")}), 0),
                   COALESCE(SUM({BillingRules.ChargeSql("c")}), 0)
            FROM ConsumptionRecords c
            JOIN Users u ON u.Id = c.UserId
            WHERE u.IsAdmin = 0 AND {BillingRules.BillableSql("c")}
              AND c.StartTime >= $from AND c.StartTime < $to
        """;
        cmd.Parameters.AddWithValue("$from", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$to",   from.AddMonths(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return ((int)r.GetDouble(0), Math.Round(r.GetDouble(1), 2));
    }
}
