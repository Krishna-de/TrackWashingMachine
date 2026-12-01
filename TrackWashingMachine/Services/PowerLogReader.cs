using System.Globalization;
using System.Text;

namespace TrackWashingMachine.Services;

/// <summary>Summary of one cycle's sampled power trace.</summary>
public sealed class PowerTrace
{
    public required string FileName { get; init; }
    public required byte[] Csv      { get; init; }
    public int    SampleCount { get; init; }
    public double PeakW       { get; init; }
    public double AvgW        { get; init; }
    public double MinW        { get; init; }
    /// <summary>kWh integrated from the samples, independent of the plug's own meter.</summary>
    public double IntegratedKWh { get; init; }
    public double SpanMinutes { get; init; }
}

/// <summary>
/// Loads the power-sample CSV that MachineMonitorService wrote when the cycle ended.
///
/// Files are named "{Machine}_{StartTime:yyyyMMdd_HHmmss}.csv" from the same timestamp
/// stored as ConsumptionRecords.StartTime, so a record maps to its trace deterministically.
/// Nothing is retained or copied here — the file is read straight off disk on demand, and
/// the monitor's own 31-day cleanup remains the only lifecycle.
/// </summary>
public sealed class PowerLogReader
{
    // Single source of truth — the writer owns this path.
    private static string LogDir => MachineMonitorService.PowerLogDir;
    private readonly ILogger<PowerLogReader> _log;

    public PowerLogReader(ILogger<PowerLogReader> log) => _log = log;

    /// <summary>Returns the trace for a cycle, or null if the CSV is missing or unreadable.</summary>
    public PowerTrace? Load(string machineType, DateTime startUtc)
    {
        try
        {
            var path = Resolve(machineType, startUtc);
            if (path is null) return null;

            var lines = File.ReadAllLines(path);
            var watts = new List<double>(lines.Length);
            double spanSec = 0;

            // TimestampUTC,ElapsedSeconds,PowerW
            foreach (var line in lines.Skip(1))
            {
                var parts = line.Split(',');
                if (parts.Length < 3) continue;
                if (double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var el))
                    spanSec = Math.Max(spanSec, el);
                if (double.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture, out var w))
                    watts.Add(w);
            }
            if (watts.Count == 0) return null;

            // Samples are evenly spaced, so mean power over the elapsed span gives energy.
            var avg = watts.Average();
            var kwh = spanSec > 0 ? avg * (spanSec / 3600.0) / 1000.0 : 0;

            return new PowerTrace
            {
                FileName      = Path.GetFileName(path),
                Csv           = Encoding.UTF8.GetBytes(string.Join('\n', lines)),
                SampleCount   = watts.Count,
                PeakW         = Math.Round(watts.Max(), 1),
                AvgW          = Math.Round(avg, 1),
                MinW          = Math.Round(watts.Min(), 1),
                IntegratedKWh = Math.Round(kwh, 4),
                SpanMinutes   = Math.Round(spanSec / 60.0, 1)
            };
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not read power log for {Machine} @ {Start:o}", machineType, startUtc);
            return null;
        }
    }

    private string? Resolve(string machineType, DateTime startUtc)
    {
        if (!Directory.Exists(LogDir)) return null;

        var exact = Path.Combine(LogDir,
            $"{machineType}_{startUtc.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}.csv");
        if (File.Exists(exact)) return exact;

        // The DB timestamp can differ from the filename by a second if the record was
        // written on a later tick than the one that set _startTime. Accept the closest
        // file for this machine within a couple of minutes before falling back to null.
        var best     = (string?)null;
        var bestDiff = TimeSpan.MaxValue;
        foreach (var f in Directory.GetFiles(LogDir, $"{machineType}_*.csv"))
        {
            var stamp = Path.GetFileNameWithoutExtension(f)[(machineType.Length + 1)..];
            if (!DateTime.TryParseExact(stamp, "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture,
                                        DateTimeStyles.None, out var ts)) continue;
            var diff = (ts - startUtc).Duration();
            if (diff < bestDiff) { bestDiff = diff; best = f; }
        }
        return bestDiff <= TimeSpan.FromMinutes(2) ? best : null;
    }
}
