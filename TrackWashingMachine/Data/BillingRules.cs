using System.Globalization;

namespace TrackWashingMachine.Data;

/// <summary>A price per started hour, in force from <see cref="ValidFrom"/> until the next one.</summary>
public sealed class BillingRate
{
    public int     Id        { get; set; }
    /// <summary>
    /// UTC, compared as text with a cycle's StartTime: "yyyy-MM-dd" starts at midnight that
    /// day; "yyyy-MM-ddTHH:mm:ss" is a rate set "from now", which starts at that second.
    /// </summary>
    public string  ValidFrom { get; set; } = "";
    public double  PerHour   { get; set; }          // €
    public string? Notes     { get; set; }

    public DateOnly From() => DateOnly.ParseExact(ValidFrom[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The moment the rate starts, as UTC.</summary>
    public DateTime StartsUtc() => ValidFrom.Length > 10
        ? DateTime.SpecifyKind(DateTime.ParseExact(ValidFrom, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture), DateTimeKind.Utc)
        : From().ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
}

/// <summary>
/// The one definition of what a cycle costs: the hourly rate in force on the day the cycle
/// started, per started hour, with the first 5 minutes of every cycle free and cycles under
/// 5 minutes not billed at all. The rate lives in BillingRates (set by the admin on the
/// Prices page); a new rate starts now or later, never earlier, so a bill never changes
/// after the fact.
///
/// Every query that prices cycles builds its SQL from here, so the billing page, the
/// tenant's statement, the dispute messages and the dashboard can never drift apart.
/// </summary>
public static class BillingRules
{
    public const int    GraceMinutes = 5;
    public const double BlockMinutes = 60.0;

    /// <summary>The rate before any was set, and the seed of BillingRates.</summary>
    public const double DefaultRate  = 0.50;

    // julianday() is a double around 2.46 million, so an exact 65-minute cycle comes back as
    // 65.00000015 minutes and the round-up would bill a second hour. Rounding the duration
    // to 1/10000 of a minute (6 ms) first removes that noise without changing any real cycle.
    private const int MinutePrecision = 4;

    private static string Lit(double v) => v.ToString(CultureInfo.InvariantCulture);

    /// <summary>SQL: billable minutes of the cycle row aliased <paramref name="a"/>.</summary>
    public static string MinutesSql(string a) =>
        $"ROUND((julianday({a}.EndTime) - julianday({a}.StartTime)) * 1440.0, {MinutePrecision})";

    /// <summary>SQL: true for a finished cycle long enough to bill.</summary>
    public static string BillableSql(string a) =>
        $"({a}.EndTime IS NOT NULL AND {MinutesSql(a)} >= {GraceMinutes})";

    /// <summary>SQL: the number of started hours the cycle is billed for.</summary>
    public static string BlocksSql(string a) =>
        $"CEIL(MAX(0.0, ({MinutesSql(a)} - {GraceMinutes}) / {Lit(BlockMinutes)}))";

    /// <summary>
    /// SQL: the hourly rate when the cycle started. ValidFrom and StartTime are both UTC ISO
    /// text, so they compare as strings: "2027-01-01" sorts before every time that day, and
    /// "2027-01-01T08:15:00" before "2027-01-01T08:15:00.123Z".
    /// </summary>
    public static string RateSql(string a) =>
        $"""
        COALESCE((SELECT rate_.PerHour FROM BillingRates rate_
                  WHERE rate_.ValidFrom <= {a}.StartTime
                  ORDER BY rate_.ValidFrom DESC LIMIT 1), {Lit(DefaultRate)})
        """;

    /// <summary>SQL: what the cycle costs in euros. Only meaningful where <see cref="BillableSql"/> holds.</summary>
    public static string ChargeSql(string a) => $"({BlocksSql(a)} * {RateSql(a)})";

    /// <summary>C# twin of <see cref="BlocksSql"/>.</summary>
    public static int Blocks(double minutes)
    {
        minutes = Math.Round(minutes, MinutePrecision);
        if (minutes < GraceMinutes) return 0;
        return (int)Math.Ceiling(Math.Max(0, (minutes - GraceMinutes) / BlockMinutes));
    }

    /// <summary>C# twin of <see cref="ChargeSql"/> at a given rate.</summary>
    public static double ChargeFor(double minutes, double perHour) => Blocks(minutes) * perHour;

    /// <summary>What a cycle that started at <paramref name="startUtc"/> costs, for messages and previews.</summary>
    public static double ChargeFor(double minutes, DateTime? startUtc) =>
        ChargeFor(minutes, RateOn(startUtc ?? DateTime.UtcNow));

    // ── the rates, mirrored in memory for the C# side ─────────────────────────
    // SQL reads BillingRates directly; this copy serves Telegram messages and event logs.
    // BillingRateRepository refreshes it at startup and after every change.

    private static volatile BillingRate[] _rates = [new() { ValidFrom = "2000-01-01", PerHour = DefaultRate }];

    public static IReadOnlyList<BillingRate> Rates => _rates;

    public static void SetRates(IEnumerable<BillingRate> rates)
    {
        var sorted = rates.OrderBy(r => r.ValidFrom, StringComparer.Ordinal).ToArray();
        if (sorted.Length > 0) _rates = sorted;
    }

    public static double RateOn(DateTime startUtc) => RateAt(_rates, Key(startUtc));

    /// <summary>The rate at the start of <paramref name="day"/>; <paramref name="sorted"/> is by ValidFrom.</summary>
    public static double RateOn(IReadOnlyList<BillingRate> sorted, DateOnly day) =>
        RateAt(sorted, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    /// <summary>UTC ISO text of a moment, comparable with ValidFrom and StartTime.</summary>
    public static string Key(DateTime t) =>
        (t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : t).ToString("yyyy-MM-ddTHH:mm:ss.fffffff", CultureInfo.InvariantCulture);

    private static double RateAt(IReadOnlyList<BillingRate> sorted, string key)
    {
        var rate = DefaultRate;
        foreach (var r in sorted)
        {
            if (string.CompareOrdinal(r.ValidFrom, key) > 0) break;
            rate = r.PerHour;
        }
        return rate;
    }

    /// <summary>The first rate that has not started yet, if one is set.</summary>
    public static BillingRate? NextRate(DateTime utcNow)
    {
        var now = Key(utcNow);
        return _rates.FirstOrDefault(r => string.CompareOrdinal(r.ValidFrom, now) > 0);
    }

    /// <summary>"€0.50", or "€0.55" — always two decimals.</summary>
    public static string Eur(double v) => "€" + v.ToString("0.00", CultureInfo.InvariantCulture);
}
