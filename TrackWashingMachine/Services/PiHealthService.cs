using System.Diagnostics;
using System.Globalization;

namespace TrackWashingMachine.Services;

/// <summary>One snapshot of host health. Any field may be null if unavailable on this OS.</summary>
public sealed class PiHealthSnapshot
{
    public double? CpuTempC     { get; init; }
    public double? Load1        { get; init; }
    public int?    CpuCount     { get; init; }
    public long?   MemTotalMb   { get; init; }
    public long?   MemAvailMb   { get; init; }
    public long?   DiskTotalMb  { get; init; }
    public long?   DiskFreeMb   { get; init; }
    public TimeSpan? HostUptime { get; init; }
    public TimeSpan  AppUptime  { get; init; }
    public long?   DbSizeKb     { get; init; }
    public bool    Throttled    { get; init; }

    public double? MemUsedPct => MemTotalMb is > 0 && MemAvailMb is not null
        ? Math.Round(100.0 * (MemTotalMb.Value - MemAvailMb.Value) / MemTotalMb.Value, 1)
        : null;

    public double? DiskUsedPct => DiskTotalMb is > 0 && DiskFreeMb is not null
        ? Math.Round(100.0 * (DiskTotalMb.Value - DiskFreeMb.Value) / DiskTotalMb.Value, 1)
        : null;
}

/// <summary>
/// Collects host health from /proc and /sys rather than shelling out to vcgencmd,
/// so it needs no extra binaries and degrades to nulls on non-Linux dev machines.
/// </summary>
public sealed class PiHealthService
{
    private static readonly DateTime StartedUtc = DateTime.UtcNow;
    private readonly IConfiguration _config;
    private readonly ILogger<PiHealthService> _log;

    public PiHealthService(IConfiguration config, ILogger<PiHealthService> log)
    {
        _config = config;
        _log    = log;
    }

    public PiHealthSnapshot Collect()
    {
        return new PiHealthSnapshot
        {
            CpuTempC    = ReadCpuTemp(),
            Load1       = ReadLoad1(),
            CpuCount    = Environment.ProcessorCount,
            MemTotalMb  = ReadMeminfoMb("MemTotal:"),
            MemAvailMb  = ReadMeminfoMb("MemAvailable:"),
            DiskTotalMb = DiskMb(d => d.TotalSize),
            DiskFreeMb  = DiskMb(d => d.AvailableFreeSpace),
            HostUptime  = ReadHostUptime(),
            AppUptime   = DateTime.UtcNow - StartedUtc,
            DbSizeKb    = ReadDbSizeKb(),
            Throttled   = ReadThrottled()
        };
    }

    private double? ReadCpuTemp()
    {
        // Millidegrees Celsius, e.g. "36000\n"
        try
        {
            var raw = TryRead("/sys/class/thermal/thermal_zone0/temp");
            if (raw is null) return null;
            return double.TryParse(raw.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out var milli)
                ? Math.Round(milli / 1000.0, 1)
                : null;
        }
        catch { return null; }
    }

    private double? ReadLoad1()
    {
        try
        {
            var raw = TryRead("/proc/loadavg");
            var first = raw?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return double.TryParse(first, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : null;
        }
        catch { return null; }
    }

    private long? ReadMeminfoMb(string key)
    {
        try
        {
            var raw = TryRead("/proc/meminfo");
            if (raw is null) return null;
            foreach (var line in raw.Split('\n'))
            {
                if (!line.StartsWith(key, StringComparison.Ordinal)) continue;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                // "MemTotal:  927072 kB"
                if (parts.Length >= 2 && long.TryParse(parts[1], out var kb)) return kb / 1024;
            }
            return null;
        }
        catch { return null; }
    }

    private TimeSpan? ReadHostUptime()
    {
        try
        {
            var raw = TryRead("/proc/uptime");
            var first = raw?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return double.TryParse(first, NumberStyles.Any, CultureInfo.InvariantCulture, out var secs)
                ? TimeSpan.FromSeconds(secs)
                : null;
        }
        catch { return null; }
    }

    /// <summary>Pi firmware throttle flags. Non-zero means under-voltage or thermal capping.</summary>
    private bool ReadThrottled()
    {
        try
        {
            var psi = new ProcessStartInfo("vcgencmd", "get_throttled")
            {
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                UseShellExecute        = false
            };
            using var p = Process.Start(psi);
            if (p is null) return false;
            var outp = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(2000)) { try { p.Kill(); } catch { } return false; }

            // "throttled=0x0" when healthy
            var idx = outp.IndexOf("0x", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return false;
            var hex = outp[(idx + 2)..].Trim();
            return long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var flags) && flags != 0;
        }
        catch { return false; }   // vcgencmd absent (non-Pi) — treat as not throttled
    }

    private long? DiskMb(Func<DriveInfo, long> pick)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(AppContext.BaseDirectory) ?? "/");
            return drive.IsReady ? pick(drive) / 1024 / 1024 : null;
        }
        catch { return null; }
    }

    private long? ReadDbSizeKb()
    {
        try
        {
            // "Data Source=washer.db" — resolve relative to the app directory
            var cs   = _config.GetConnectionString("Default") ?? "";
            var file = cs.Split('=', 2).ElementAtOrDefault(1)?.Trim();
            if (string.IsNullOrWhiteSpace(file)) return null;
            var path = Path.IsPathRooted(file) ? file : Path.Combine(AppContext.BaseDirectory, file);
            var fi   = new FileInfo(path);
            return fi.Exists ? fi.Length / 1024 : null;
        }
        catch { return null; }
    }

    private string? TryRead(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch { return null; }
    }
}
