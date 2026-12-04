using TapoDevices;

namespace TrackWashingMachine.Services;

/// <summary>
/// ITapoService implementation backed by the TapoDevices reference library (KLAP protocol).
/// All requests are serialised through a SemaphoreSlim so the KlapCipher seq counter
/// stays monotonically increasing even when multiple callers poll concurrently.
/// </summary>
public class TapoService : ITapoService
{
    private readonly string _ip;
    private readonly string _username;
    private readonly string _password;
    private readonly ILogger<TapoService> _logger;

    private TapoPlug?  _plug;
    private bool       _connected;
    private DateTime   _connectedAt;
    private const int  SessionMinutes = 20;

    private readonly SemaphoreSlim _lock = new(1, 1);

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_ip);

    public TapoService(IConfiguration config, ILogger<TapoService> logger,
        string configSection = "Tapo:Washer")
    {
        _logger   = logger;
        _ip       = config[$"{configSection}:Ip"]       ?? "";
        _username = config[$"{configSection}:Username"] ?? "";
        _password = config[$"{configSection}:Password"] ?? "";
    }

    // ── Session ────────────────────────────────────────────────────────────

    private async Task EnsureConnectedAsync()
    {
        if (_connected && DateTime.UtcNow < _connectedAt.AddMinutes(SessionMinutes))
            return;

        _plug = new TapoPlug(_ip, _username, _password);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await _plug.ConnectAsync().WaitAsync(cts.Token);
        _connected   = true;
        _connectedAt = DateTime.UtcNow;
        _logger.LogInformation("Tapo KLAP session established with {Ip}", _ip);
    }

    /// <summary>
    /// Runs <paramref name="action"/> inside the serial lock with automatic connect/reconnect.
    /// A failed request is retried once on a fresh session: the plug drops KLAP sessions on
    /// its own schedule, and one stale-session error should not cost a whole poll. If the
    /// retry fails too, the session is invalidated and the error propagates.
    /// </summary>
    private async Task<T> CallAsync<T>(Func<TapoPlug, Task<T>> action)
    {
        await _lock.WaitAsync();
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await EnsureConnectedAsync();
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    return await action(_plug!).WaitAsync(cts.Token);
                }
                catch (Exception ex) when (attempt == 1)
                {
                    _connected = false;
                    _logger.LogDebug(ex, "Tapo request to {Ip} failed — reconnecting and retrying once", _ip);
                }
                catch (Exception ex)
                {
                    _connected = false;
                    _logger.LogWarning(ex, "Tapo request to {Ip} failed after a retry — will try again next poll", _ip);
                    throw;
                }
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task CallAsync(Func<TapoPlug, Task> action) =>
        await CallAsync<bool>(async p => { await action(p); return true; });

    // ── ITapoService ───────────────────────────────────────────────────────

    public async Task TurnOnAsync()
    {
        if (!IsConfigured) return;
        try   { await CallAsync(p => p.TurnOnAsync()); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to turn on {Ip}", _ip); }
    }

    public async Task TurnOffAsync()
    {
        if (!IsConfigured) return;
        try   { await CallAsync(p => p.TurnOffAsync()); }
        catch (Exception ex) { _logger.LogError(ex, "Failed to turn off {Ip}", _ip); }
    }

    public async Task<double> GetCurrentPowerAsync()
        => await TryGetCurrentPowerAsync() ?? 0;

    /// <summary>
    /// Live watts, or null when the plug could not be read.
    /// Distinguishing these matters: returning 0 for a failed read is indistinguishable
    /// from a genuinely dead machine, and a run of failures used to look like the cycle
    /// had finished. Callers that drive timers must skip the tick instead.
    /// </summary>
    public async Task<double?> TryGetCurrentPowerAsync()
    {
        if (!IsConfigured) return SimulatePower();
        try
        {
            var energy = await CallAsync(p => p.GetEnergyUsageAsync());
            return energy.CurrentPowerWatts;
        }
        catch { return null; }
    }

    public async Task<double> GetTotalEnergyAsync()
    {
        if (!IsConfigured) return 0;
        try
        {
            var energy = await CallAsync(p => p.GetEnergyUsageAsync());
            return energy.TodayEnergykWh;
        }
        catch { return 0; }
    }

    public async Task<double> GetMonthEnergyAsync()
    {
        if (!IsConfigured) return 0;
        try
        {
            var energy = await CallAsync(p => p.GetEnergyUsageAsync());
            return energy.MonthEnergykWh;
        }
        catch { return 0; }
    }

    ///// <summary>
    ///// P110 firmware does not support get_energy_data (-1001).
    ///// Returns 0 so MachineMonitorService falls back to today_energy delta.
    ///// </summary>
    //public Task<double> GetEnergyDataAsync(DateTime start, DateTime end) =>
    //    Task.FromResult(0.0);

    /// <summary>
    /// Whether the plug's relay is on, or null when the plug could not be read.
    /// "Couldn't reach it" must never read as "off": the monitor ends a cycle after a few
    /// "off" polls, so a short Wi-Fi drop used to cut one drying session into several records.
    /// </summary>
    public async Task<bool?> TryIsOnAsync()
    {
        if (!IsConfigured) return false;
        try
        {
            var info = await CallAsync(p => p.GetInfoAsync());
            return info.DeviceOn;
        }
        catch { return null; }
    }

    // ── Demo simulation (when IP not configured) ───────────────────────────

    private static DateTime _simStart = DateTime.MinValue;
    private static double SimulatePower()
    {
        if (_simStart == DateTime.MinValue) return 0;
        var min = (DateTime.UtcNow - _simStart).TotalMinutes;
        return min switch { < 1 => 800, < 5 => 2000, < 8 => 500, < 10 => 1800, < 12 => 60, _ => 2 };
    }
}
