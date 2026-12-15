using System.Globalization;
using System.Text.Json.Serialization;

namespace TrackWashingMachine.Data;

/// <summary>
/// One electricity price, as printed on the supplier's bill, tax included. It applies from
/// <see cref="ValidFrom"/> until the next tariff's ValidFrom.
/// </summary>
public sealed class Tariff
{
    public int     Id            { get; set; }
    public string  ValidFrom     { get; set; } = "";   // yyyy-MM-dd, UTC day
    public double  PricePerKwh   { get; set; }          // €
    public double  FixedPerMonth { get; set; }          // € (Grundpreis)
    public string? Notes         { get; set; }

    [JsonIgnore]
    public DateOnly From => DateOnly.ParseExact(ValidFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>What the electricity cost over [From, To): energy plus the fixed charge.</summary>
public sealed record ElectricityCost(
    string From,          // yyyy-MM-dd, first day counted
    string To,            // yyyy-MM-dd, exclusive
    int    Days,
    double Kwh,
    double EnergyCost,
    double FixedCost,
    bool   Partial)       // the period runs past today, so it is "so far"
{
    public double Total => Math.Round(EnergyCost + FixedCost, 2);

    public static ElectricityCost Empty(DateOnly from, DateOnly to, bool partial) =>
        new(Iso(from), Iso(to), 0, 0, 0, 0, partial);

    internal static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>
/// The cost arithmetic, kept free of the database so it can be tested on its own.
/// Energy is charged at the tariff in force on the day a cycle started; the fixed charge
/// accrues per day as FixedPerMonth / days in that month, so a whole month costs exactly
/// FixedPerMonth and a tariff change mid-month splits it by days. Days before the first
/// tariff cost nothing: that is where cost tracking starts.
/// </summary>
public static class ElectricityCosts
{
    /// <summary>The tariff in force on <paramref name="day"/>; <paramref name="sorted"/> is by ValidFrom.</summary>
    public static Tariff? On(IReadOnlyList<Tariff> sorted, DateOnly day)
    {
        Tariff? hit = null;
        foreach (var t in sorted)
        {
            if (t.From > day) break;
            hit = t;
        }
        return hit;
    }

    public static double Fixed(IReadOnlyList<Tariff> sorted, DateOnly from, DateOnly toExclusive)
    {
        double sum = 0;
        for (var d = from; d < toExclusive; d = d.AddDays(1))
            if (On(sorted, d) is { } t)
                sum += t.FixedPerMonth / DateTime.DaysInMonth(d.Year, d.Month);
        return sum;
    }

    public static ElectricityCost For(
        IReadOnlyList<Tariff> sorted, DateOnly from, DateOnly toExclusive, DateOnly today,
        IEnumerable<(DateOnly Day, double Kwh)> cycles)
    {
        var partial = toExclusive > today.AddDays(1);
        if (sorted.Count == 0) return ElectricityCost.Empty(from, toExclusive, partial);

        // Nothing before the first tariff, nothing after today.
        var start = from < sorted[0].From ? sorted[0].From : from;
        var end   = toExclusive > today.AddDays(1) ? today.AddDays(1) : toExclusive;
        if (end <= start) return ElectricityCost.Empty(start, end > start ? end : start, partial);

        double kwh = 0, energy = 0;
        foreach (var (day, k) in cycles)
        {
            if (day < start || day >= end || k <= 0) continue;
            if (On(sorted, day) is not { } t) continue;
            kwh    += k;
            energy += k * t.PricePerKwh;
        }

        return new ElectricityCost(
            ElectricityCost.Iso(start), ElectricityCost.Iso(end), end.DayNumber - start.DayNumber,
            Math.Round(kwh, 3), Math.Round(energy, 2), Math.Round(Fixed(sorted, start, end), 2), partial);
    }
}

public class TariffRepository
{
    private readonly SqliteDb _db;
    public TariffRepository(SqliteDb db) => _db = db;

    /// <summary>Clock seam for tests.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    private DateOnly Today => DateOnly.FromDateTime(UtcNow());

    public async Task<List<Tariff>> GetAllAsync()
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, ValidFrom, PricePerKwh, FixedPerMonth, Notes FROM ElectricityTariffs ORDER BY ValidFrom";
        using var r = await cmd.ExecuteReaderAsync();
        var list = new List<Tariff>();
        while (await r.ReadAsync())
            list.Add(new Tariff
            {
                Id = r.GetInt32(0), ValidFrom = r.GetString(1), PricePerKwh = r.GetDouble(2),
                FixedPerMonth = r.GetDouble(3), Notes = r.IsDBNull(4) ? null : r.GetString(4)
            });
        return list;
    }

    /// <summary>Adds a tariff, or replaces the one that starts on the same day.</summary>
    public async Task<int> SaveAsync(DateOnly validFrom, double pricePerKwh, double fixedPerMonth, string? notes)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ElectricityTariffs (ValidFrom, PricePerKwh, FixedPerMonth, Notes, CreatedAt)
            VALUES ($from, $p, $f, $n, $at)
            ON CONFLICT(ValidFrom) DO UPDATE SET PricePerKwh = $p, FixedPerMonth = $f, Notes = $n
            RETURNING Id
        """;
        cmd.Parameters.AddWithValue("$from", ElectricityCost.Iso(validFrom));
        cmd.Parameters.AddWithValue("$p", pricePerKwh);
        cmd.Parameters.AddWithValue("$f", fixedPerMonth);
        cmd.Parameters.AddWithValue("$n", (object?)notes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$at", UtcNow().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    /// <summary>Deletes a tariff. The last one is kept, so there is always a price.</summary>
    public async Task<bool> DeleteAsync(int id)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            DELETE FROM ElectricityTariffs
            WHERE Id = $id AND (SELECT COUNT(*) FROM ElectricityTariffs) > 1
        """;
        cmd.Parameters.AddWithValue("$id", id);
        return await cmd.ExecuteNonQueryAsync() > 0;
    }

    /// <summary>Cost of one calendar month (UTC, like billing); the current month so far.</summary>
    public Task<ElectricityCost> GetMonthCostAsync(int year, int month)
    {
        var from = new DateOnly(year, month, 1);
        return GetCostAsync(from, from.AddMonths(1));
    }

    /// <summary>Cost from the first tariff up to and including today.</summary>
    public async Task<ElectricityCost> GetAllTimeCostAsync()
    {
        var tariffs = await GetAllAsync();
        var from = tariffs.Count > 0 ? tariffs[0].From : Today;
        return await GetCostAsync(from, Today.AddDays(1), tariffs);
    }

    public async Task<ElectricityCost> GetCostAsync(DateOnly from, DateOnly toExclusive, List<Tariff>? tariffs = null)
    {
        tariffs ??= await GetAllAsync();

        // Tenants' cycles only: the admin's own laundry is left out of the laundry's
        // accounts, so the cost set against tenants' charges is the fixed charge plus the
        // electricity tenants used. Days are UTC, the same as billing months.
        var cycles = new List<(DateOnly, double)>();
        using (var conn = _db.GetConnection())
        {
            await conn.OpenAsync();
            var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT substr(c.StartTime, 1, 10), c.EnergyUsedKWh
                FROM ConsumptionRecords c
                JOIN Users u ON u.Id = c.UserId
                WHERE u.IsAdmin = 0 AND c.EndTime IS NOT NULL AND c.EnergyUsedKWh > 0
                  AND c.StartTime >= $from AND c.StartTime < $to
            """;
            cmd.Parameters.AddWithValue("$from", ElectricityCost.Iso(from));
            cmd.Parameters.AddWithValue("$to",   ElectricityCost.Iso(toExclusive));
            using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
                if (DateOnly.TryParseExact(r.GetString(0), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var day))
                    cycles.Add((day, r.GetDouble(1)));
        }

        return ElectricityCosts.For(tariffs, from, toExclusive, Today, cycles);
    }
}
