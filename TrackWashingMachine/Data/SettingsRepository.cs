using System.Globalization;

namespace TrackWashingMachine.Data;

/// <summary>
/// Key/value store for operator-tunable settings.
///
/// These live in the database, not appsettings.json, because the deploy script restores
/// production appsettings on every release — a value edited in the admin UI would be
/// reverted by the next deploy.
/// </summary>
public class SettingsRepository
{
    private readonly SqliteDb _db;
    public SettingsRepository(SqliteDb db) => _db = db;

    public async Task<Dictionary<string, string>> GetAllAsync()
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Key, Value FROM AppSettings";
        using var r = await cmd.ExecuteReaderAsync();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        while (await r.ReadAsync()) map[r.GetString(0)] = r.GetString(1);
        return map;
    }

    public async Task<double?> GetDoubleAsync(string key)
    {
        var all = await GetAllAsync();
        return all.TryGetValue(key, out var v)
            && double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    public async Task SetManyAsync(IDictionary<string, string> values)
    {
        using var conn = _db.GetConnection();
        await conn.OpenAsync();
        using var tx = conn.BeginTransaction();
        foreach (var (k, v) in values)
        {
            var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO AppSettings (Key, Value, UpdatedAt) VALUES ($k, $v, $at)
                ON CONFLICT(Key) DO UPDATE SET Value = $v, UpdatedAt = $at
            """;
            cmd.Parameters.AddWithValue("$k",  k);
            cmd.Parameters.AddWithValue("$v",  v);
            cmd.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("o"));
            await cmd.ExecuteNonQueryAsync();
        }
        tx.Commit();
    }
}

/// <summary>The tunables for one machine, as shown and edited in the admin UI.</summary>
public sealed class MachineTuning
{
    public double StartThresholdW  { get; set; }
    public double EndThresholdW    { get; set; }
    public int    EndDelaySeconds  { get; set; }
    public double IdleWatts        { get; set; }
    public int    IdleShutoffSeconds { get; set; }

    /// <summary>Consecutive polls above StartThresholdW before a cycle is accepted.</summary>
    public int StartDebounceSamples { get; set; }

    /// <summary>
    /// Fast path for switching the plug off. A machine sitting near zero is finished;
    /// a machine pausing mid-cycle still holds a few watts. Dropping below DeepOffWatts
    /// for DeepOffSeconds closes the cycle without waiting out the full EndDelaySeconds.
    /// </summary>
    public double DeepOffWatts   { get; set; }
    public int    DeepOffSeconds { get; set; }

    /// <summary>
    /// Minimum seconds since the last real power draw before the plug may be switched off.
    /// A dryer cools the drum by tumbling, which draws motor power in bursts; cutting the
    /// supply between bursts would strand a hot drum mid cool-down. The guard holds the
    /// plug on regardless of which end path fires. Billing is unaffected, since a cycle is
    /// always billed to its last real power draw. 0 disables it.
    /// </summary>
    public int CoolDownGuardSeconds { get; set; }

    /// <summary>
    /// Anti-crease: after its program a dryer rests at a few watts and tumbles the drum for
    /// 5-10 s every 1-2.5 min, for up to about two hours. A run of polls above the end
    /// threshold that lasts this long or less is such a burst, not real work: it neither
    /// keeps the cycle open nor extends the bill. 0 disables anti-crease handling.
    /// </summary>
    public int AntiCreaseBurstSeconds { get; set; }

    /// <summary>
    /// This many bursts in a row after the last real work is the anti-crease state: the
    /// cycle ends (billed to that last work) and the plug is switched off, once the
    /// cool-down guard has passed.
    /// </summary>
    public int AntiCreaseBurstsToEnd { get; set; } = 2;

    /// <summary>
    /// "v2" (default) or "legacy". Selects how the billable end of a cycle is decided:
    /// v2 bills to the last poll that drew real power; legacy bills to the moment the
    /// end delay expired, which includes the cool-down. Kept switchable so the two can be
    /// compared on real cycles rather than only on replayed traces.
    /// </summary>
    public string Algorithm { get; set; } = "v2";

    public bool IsLegacy => string.Equals(Algorithm, "legacy", StringComparison.OrdinalIgnoreCase);

    /// <summary>The behaviour that shipped before 2026-09-26, for side-by-side comparison.</summary>
    public static MachineTuning Legacy(string machine) => new()
    {
        StartThresholdW = 10, EndThresholdW = 4, EndDelaySeconds = 600,
        IdleWatts = 3, IdleShutoffSeconds = 600,
        StartDebounceSamples = 1,   // no debounce
        DeepOffWatts = 0, DeepOffSeconds = 0,   // no fast path
        CoolDownGuardSeconds = 0,
        AntiCreaseBurstSeconds = 0, AntiCreaseBurstsToEnd = 2,
        Algorithm = "legacy"
    };

    /// <summary>
    /// Defaults derived from 40 real power traces (Aug–Sep 2026):
    /// washer standby peaks at 3.9 W, dryer rests at 4.2–4.5 W, and the longest genuine
    /// mid-cycle pause was 8.6 min (washer) / 2.4 min (dryer).
    /// </summary>
    public static MachineTuning Default(string machine) => machine == "Dryer"
        ? new MachineTuning
        {
            StartThresholdW = 15, EndThresholdW = 8, EndDelaySeconds = 420,
            IdleWatts = 8, IdleShutoffSeconds = 600, StartDebounceSamples = 3,
            DeepOffWatts = 2, DeepOffSeconds = 180,
            CoolDownGuardSeconds = 300,  // dryer: never cut power within 5 min of activity
            // Nov 2026 traces: anti-crease bursts last 1-2 polls (5-10 s); drying and the
            // cool-down tumble run for minutes without a break.
            AntiCreaseBurstSeconds = 10, AntiCreaseBurstsToEnd = 2
        }
        : new MachineTuning
        {
            StartThresholdW = 15, EndThresholdW = 6, EndDelaySeconds = 720,
            IdleWatts = 6, IdleShutoffSeconds = 600, StartDebounceSamples = 3,
            DeepOffWatts = 2, DeepOffSeconds = 300,
            CoolDownGuardSeconds = 0,    // washer does not cool-down tumble
            AntiCreaseBurstSeconds = 0,  // washer logs show no anti-crease phase
            AntiCreaseBurstsToEnd = 2
        };
}
