using System.Globalization;

namespace TrackWashingMachine.Data;

/// <summary>
/// The one definition of what a cycle costs: €0.50 per started hour, with the first
/// 5 minutes of every cycle free and cycles under 5 minutes not billed at all.
///
/// Every query that prices cycles builds its SQL from here, so the billing page, the
/// tenant's statement, the dispute messages and the dashboard can never drift apart.
/// </summary>
public static class BillingRules
{
    public const int    GraceMinutes = 5;
    public const double BlockMinutes = 60.0;
    public const double BlockRate    = 0.50;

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

    /// <summary>SQL: what the cycle costs in euros. Only meaningful where <see cref="BillableSql"/> holds.</summary>
    public static string ChargeSql(string a) =>
        $"(CEIL(MAX(0.0, ({MinutesSql(a)} - {GraceMinutes}) / {Lit(BlockMinutes)})) * {Lit(BlockRate)})";

    /// <summary>C# twin of <see cref="ChargeSql"/>, for messages and previews.</summary>
    public static double ChargeFor(double minutes)
    {
        minutes = Math.Round(minutes, MinutePrecision);
        if (minutes < GraceMinutes) return 0;
        return Math.Ceiling(Math.Max(0, (minutes - GraceMinutes) / BlockMinutes)) * BlockRate;
    }
}
