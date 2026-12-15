using System.Globalization;

namespace TrackWashingMachine.Data;

/// <summary>
/// The hourly rates tenants pay. A rate can only be added for a future day and only a
/// rate that has not started yet can be changed or deleted, so a cycle's price is fixed
/// once it has run: no tenant's balance moves because the admin edited a rate.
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

    /// <summary>Loads the rates into <see cref="BillingRules"/> for the C# side.</summary>
    public async Task RefreshCacheAsync() => BillingRules.SetRates(await GetAllAsync());

    /// <summary>
    /// Adds a rate from <paramref name="validFrom"/>, or replaces the upcoming one that starts
    /// that day. Returns an error message instead when the day is not in the future.
    /// </summary>
    public async Task<string?> SaveAsync(DateOnly validFrom, double perHour, string? notes)
    {
        if (validFrom <= Today)
            return "A new rate can start tomorrow at the earliest, so no cycle that already ran changes price";

        using (var conn = _db.GetConnection())
        {
            await conn.OpenAsync();
            var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO BillingRates (ValidFrom, PerHour, Notes, CreatedAt)
                VALUES ($from, $rate, $notes, $at)
                ON CONFLICT(ValidFrom) DO UPDATE SET PerHour = $rate, Notes = $notes
            """;
            cmd.Parameters.AddWithValue("$from",  validFrom.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$rate",  perHour);
            cmd.Parameters.AddWithValue("$notes", (object?)notes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$at",    UtcNow().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync();
        }
        await RefreshCacheAsync();
        return null;
    }

    /// <summary>Deletes an upcoming rate. Rates that have started are history and stay.</summary>
    public async Task<bool> DeleteAsync(int id)
    {
        int n;
        using (var conn = _db.GetConnection())
        {
            await conn.OpenAsync();
            var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM BillingRates WHERE Id = $id AND ValidFrom > $today";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$today", Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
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
