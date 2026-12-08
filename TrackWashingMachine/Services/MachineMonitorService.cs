using System.Globalization;
using System.Text;
using TrackWashingMachine.Data;

namespace TrackWashingMachine.Services;

/// <summary>
/// Generic background monitor for a single Tapo-controlled machine (Washer or Dryer).
/// Polls power every 5 seconds, auto-detects cycle start/end, saves records per user.
/// </summary>
public class MachineMonitorService : BackgroundService
{
    public string MachineName { get; }

    private readonly ITapoService _tapo;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<MachineMonitorService> _logger;
    private readonly MachineEventLog _eventLog;

    // ── Cycle state ────────────────────────────────────────────────────────
    private bool     _cycleRunning;
    private int      _lowPowerSeconds;
    private int      _currentUserId;
    private string   _currentUsername = "";
    private DateTime _claimedAt;
    private DateTime _startTime;
    private double?  _startEnergy;      // null = reading failed; skip energy calc at end
    private int      _activeRecordId;
    private int      _readFailures;   // consecutive failed plug reads
    /// <summary>When the current run of failed reads began; null while the plug answers.</summary>
    private DateTime? _unreachableSince;
    /// <summary>
    /// How long a plug may stay unreachable before a running cycle is closed. Short drops
    /// just pause the monitor; only a plug gone this long (lost power, lost Wi-Fi) ends the
    /// cycle, billed to its last real power draw so the outage itself is never charged.
    /// </summary>
    private static readonly TimeSpan UnreachableEndAfter = TimeSpan.FromMinutes(10);

    /// <summary>Clock, replaceable in tests.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;
    /// <summary>Last poll where power was at or above the end threshold —
    /// the true end of work, used for billing instead of the cool-down expiry.</summary>
    private DateTime _lastActiveAt;

    // ── Plug-off debounce (Fix 1) ──────────────────────────────────────────
    // Require N consecutive false readings before treating a mid-cycle drop as real.
    private int          _plugOffCount;
    private const int    PlugOffDebounce = 3;            // 3 × 5 s = 15 s

    // ── Auto-resume (Fix 2 & 3) ───────────────────────────────────────────
    // If power returns within the window after a cycle ended, re-attach last user.
    private int      _lastCycleUserId;
    private string   _lastCycleUsername = "";
    private DateTime _lastCycleEndedAt;
    private const int WindowMinutes = 30;   // resume window AND claim grace period

    // ── Claim timeout ─────────────────────────────────────────────────────
    /// <summary>
    /// A claim (Start pressed) that the machine has not followed with real power draw within
    /// this long is cancelled: no record, no charge, plug off, and the tenant presses Start
    /// again when the laundry is actually in. Logs show machines start 0-5 min after a claim;
    /// on Dec 4 one claim sat 87 min and that wait was billed.
    /// </summary>
    internal static readonly TimeSpan ClaimTimeout = TimeSpan.FromMinutes(15);

    /// <summary>Phase-aware finish estimate for the running cycle.</summary>
    private CycleEstimator? _estimator;

    // ── Power logging ─────────────────────────────────────────────────────
    private readonly record struct PowerSample(DateTime Timestamp, double PowerW, double ElapsedSeconds);
    private List<PowerSample>? _powerLog;
    /// <summary>
    /// Where per-cycle power-sample CSVs are written. Public and shared so readers
    /// (dispute reports, the bulk download) cannot drift onto a different folder — they
    /// previously pointed at "Logs" and silently found nothing.
    /// </summary>
    public static readonly string PowerLogDir = Path.Combine(AppContext.BaseDirectory, "PowerLogs");

    private static readonly string LogDir = PowerLogDir;

    // ── Thresholds ────────────────────────────────────────────────────────
    // Mutable: the admin UI retunes these at runtime via ApplyTuning.
    private double _startThresholdW;
    private double _endThresholdW;
    private int    _endDelaySeconds;
    private double _idleWatts;
    private int    _idleShutoffSeconds;
    private int    _startDebounceSamples;
    private int    _startAboveCount;   // consecutive polls above the start threshold
    private double _deepOffWatts;
    private int    _deepOffSeconds;
    private int    _deepOffCounter;    // seconds spent below _deepOffWatts
    private bool   _legacyBilling;     // true = bill to cool-down expiry (pre-2026-09-26)
    private int    _coolDownGuardSeconds;
    private int    _antiCreaseBurstSeconds;

    // ── Anti-crease ───────────────────────────────────────────────────────
    private int    _antiCreaseBurstsToEnd;
    private int    _aboveEndPolls;     // consecutive polls at or above the end threshold
    /// <summary>Short bursts seen since the last real work. Enough of them in a row is the
    /// dryer's anti-crease state: the program is done.</summary>
    private int    _antiCreaseBursts;
    private const    int    PollSeconds        = 5;
    private const    int    PollMs             = PollSeconds * 1_000;
    private const    int    MaxCycleHours      = 4;      // stuck-cycle guard
    private int             _idleSeconds;

    // ── Live state (read by UI via /api/machines/status) ──────────────────
    public double    CurrentPowerW   { get; private set; }
    public bool      PlugOn          { get; private set; }
    public bool      CycleRunning    => _cycleRunning;
    public string    CurrentUsername => _currentUsername;
    public int       CurrentUserId   => _currentUserId;
    public DateTime? CycleStartTime  => _cycleRunning ? _startTime : null;
    public DateTime? ClaimedAt       => _currentUserId > 0 ? _claimedAt : null;
    public bool      IsIdle          => !_cycleRunning && PlugOn && CurrentPowerW < _startThresholdW;
    public double    StartThresholdW => _startThresholdW;
    /// <summary>When the laundry is expected to be done; null if unknown or overdue.</summary>
    public DateTime? EstimatedEndUtc => _cycleRunning ? _estimator?.EstimatedEnd : null;
    /// <summary>washing, drying or cooling while a cycle runs.</summary>
    public string?   Phase           => _cycleRunning ? _estimator?.Phase : null;
    /// <summary>When a claim that the machine has not started on will be cancelled.</summary>
    public DateTime? ClaimExpiresAt  => !_cycleRunning && _currentUserId > 0 && _claimedAt != default
                                        ? _claimedAt + ClaimTimeout : null;

    /// <summary>Current tuning, for the admin settings screen.</summary>
    public MachineTuning GetTuning() => new()
    {
        StartThresholdW      = _startThresholdW,
        EndThresholdW        = _endThresholdW,
        EndDelaySeconds      = _endDelaySeconds,
        IdleWatts            = _idleWatts,
        IdleShutoffSeconds   = _idleShutoffSeconds,
        StartDebounceSamples = _startDebounceSamples,
        DeepOffWatts         = _deepOffWatts,
        DeepOffSeconds       = _deepOffSeconds,
        Algorithm            = _legacyBilling ? "legacy" : "v2",
        CoolDownGuardSeconds = _coolDownGuardSeconds,
        AntiCreaseBurstSeconds = _antiCreaseBurstSeconds,
        AntiCreaseBurstsToEnd  = _antiCreaseBurstsToEnd
    };

    /// <summary>
    /// Retunes the monitor in place. Applied on the next poll tick; a cycle already in
    /// flight keeps running and simply ends against the new thresholds.
    /// </summary>
    public void ApplyTuning(MachineTuning t)
    {
        _startThresholdW      = t.StartThresholdW;
        _endThresholdW        = t.EndThresholdW;
        _endDelaySeconds      = t.EndDelaySeconds;
        _idleWatts            = t.IdleWatts;
        _idleShutoffSeconds   = t.IdleShutoffSeconds;
        _startDebounceSamples = Math.Max(1, t.StartDebounceSamples);
        _deepOffWatts         = t.DeepOffWatts;
        _deepOffSeconds       = t.DeepOffSeconds;
        _legacyBilling        = t.IsLegacy;
        _coolDownGuardSeconds = t.CoolDownGuardSeconds;
        _antiCreaseBurstSeconds = t.AntiCreaseBurstSeconds;
        _antiCreaseBurstsToEnd  = Math.Max(1, t.AntiCreaseBurstsToEnd);
        _logger.LogInformation(
            "{Machine} retuned [{Alg}]: start>{Start}W x{N} polls, end<{End}W for {Delay}s, deep-off<{DW}W for {DS}s, idle<{Idle}W for {IdleSec}s",
            MachineName, _legacyBilling ? "legacy" : "v2", _startThresholdW, _startDebounceSamples,
            _endThresholdW, _endDelaySeconds, _deepOffWatts, _deepOffSeconds, _idleWatts, _idleShutoffSeconds);
    }

    public MachineMonitorService(
        string machineName, string configSection, ITapoService tapo,
        IServiceScopeFactory scopeFactory, IConfiguration config,
        ILogger<MachineMonitorService> logger, MachineEventLog eventLog)
    {
        MachineName      = machineName;
        _tapo            = tapo;
        _scopeFactory    = scopeFactory;
        _logger          = logger;
        _eventLog        = eventLog;
        // Seed from trace-derived defaults, then let appsettings override, then the DB
        // (loaded in StartAsync) which is what the admin UI writes.
        var d = MachineTuning.Default(machineName);
        _startThresholdW      = config.GetValue($"{configSection}:StartThresholdW",   d.StartThresholdW);
        _endThresholdW        = config.GetValue($"{configSection}:EndThresholdW",     d.EndThresholdW);
        _endDelaySeconds      = config.GetValue($"{configSection}:EndDelaySeconds",   d.EndDelaySeconds);
        _idleWatts            = config.GetValue($"{configSection}:IdleWatts",         d.IdleWatts);
        _idleShutoffSeconds   = config.GetValue($"{configSection}:IdleShutoffSeconds", d.IdleShutoffSeconds);
        _startDebounceSamples = Math.Max(1, config.GetValue($"{configSection}:StartDebounceSamples", d.StartDebounceSamples));
        _deepOffWatts         = config.GetValue($"{configSection}:DeepOffWatts",   d.DeepOffWatts);
        _deepOffSeconds       = config.GetValue($"{configSection}:DeepOffSeconds", d.DeepOffSeconds);
        _coolDownGuardSeconds = config.GetValue($"{configSection}:CoolDownGuardSeconds", d.CoolDownGuardSeconds);
        _antiCreaseBurstSeconds = config.GetValue($"{configSection}:AntiCreaseBurstSeconds", d.AntiCreaseBurstSeconds);
        _antiCreaseBurstsToEnd  = Math.Max(1, config.GetValue($"{configSection}:AntiCreaseBurstsToEnd", d.AntiCreaseBurstsToEnd));
        _logger.LogInformation("{Machine} thresholds: start>{Start}W  end<{End}W for {Delay}s",
            machineName, _startThresholdW, _endThresholdW, _endDelaySeconds);
    }

    /// <summary>Loads any admin-saved tuning over the config defaults.</summary>
    private async Task LoadTuningFromDbAsync(SettingsRepository settings)
    {
        try
        {
            var all = await settings.GetAllAsync();
            var t   = GetTuning();
            var p   = $"machine:{MachineName}:";
            double D(string k, double f) => all.TryGetValue(p + k, out var v)
                && double.TryParse(v, System.Globalization.NumberStyles.Any,
                                   System.Globalization.CultureInfo.InvariantCulture, out var x) ? x : f;
            int I(string k, int f) => (int)D(k, f);

            t.StartThresholdW      = D("StartThresholdW",      t.StartThresholdW);
            t.EndThresholdW        = D("EndThresholdW",        t.EndThresholdW);
            t.EndDelaySeconds      = I("EndDelaySeconds",      t.EndDelaySeconds);
            t.IdleWatts            = D("IdleWatts",            t.IdleWatts);
            t.IdleShutoffSeconds   = I("IdleShutoffSeconds",   t.IdleShutoffSeconds);
            t.StartDebounceSamples = I("StartDebounceSamples", t.StartDebounceSamples);
            t.DeepOffWatts         = D("DeepOffWatts",         t.DeepOffWatts);
            t.DeepOffSeconds       = I("DeepOffSeconds",       t.DeepOffSeconds);
            t.CoolDownGuardSeconds = I("CoolDownGuardSeconds", t.CoolDownGuardSeconds);
            t.AntiCreaseBurstSeconds = I("AntiCreaseBurstSeconds", t.AntiCreaseBurstSeconds);
            t.AntiCreaseBurstsToEnd  = I("AntiCreaseBurstsToEnd",  t.AntiCreaseBurstsToEnd);
            if (all.TryGetValue(p + "Algorithm", out var alg)) t.Algorithm = alg;
            ApplyTuning(t);
        }
        catch (Exception ex)
        {
            // Never block startup on a settings read — config defaults are already applied.
            _logger.LogWarning(ex, "{Machine} could not load tuning from DB; using config defaults", MachineName);
        }
    }

    // ── Startup: restore state before server accepts requests ──────────────
    public override async Task StartAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var stateRepo   = scope.ServiceProvider.GetRequiredService<MachineStateRepository>();
        var repo        = scope.ServiceProvider.GetRequiredService<ConsumptionRepository>();

        await LoadTuningFromDbAsync(scope.ServiceProvider.GetRequiredService<SettingsRepository>());

        var saved = await stateRepo.LoadAsync(MachineName);
        if (saved != null)
        {
            var open = await repo.GetOpenRecordAsync(MachineName);
            if (open != null)
            {
                var ageDuration = DateTime.UtcNow - open.StartTime;
                if (ageDuration.TotalHours > 5)
                {
                    // Cycle older than 5 h — service was down; cap EndTime at start + 5 h
                    var cappedEnd = open.StartTime.AddHours(5);
                    await repo.EndRecordAsync(open.Id, cappedEnd, 0);
                    await stateRepo.ClearAsync(MachineName);
                    _logger.LogWarning("{Machine} auto-closed stale cycle #{Id} for {User} (age {Age:F1}h > 5h cap)",
                        MachineName, open.Id, saved.Username, ageDuration.TotalHours);
                }
                else
                {
                    // Active cycle in DB — restore fully
                    _currentUserId   = saved.UserId;
                    _currentUsername = saved.Username;
                    _claimedAt       = saved.ClaimedAt;
                    _activeRecordId  = open.Id;
                    _cycleRunning    = true;
                    _startTime       = open.StartTime;
                    _powerLog        = new List<PowerSample>();
                    _estimator       = new CycleEstimator(MachineName, open.StartTime);
                    _logger.LogInformation("{Machine} restored active cycle #{Id} for {User} (started {At:u})",
                        MachineName, open.Id, saved.Username, open.StartTime);
                    await repo.DeleteOrphanedOpenRecordsAsync(MachineName, open.Id);
                }
            }
            else
            {
                // Claim exists but no open cycle — stale; keep as resume candidate if recent
                var lastEnd    = await repo.GetLastEndTimeAsync(MachineName);
                var minutesAgo = lastEnd.HasValue ? (DateTime.UtcNow - lastEnd.Value).TotalMinutes : double.MaxValue;

                _lastCycleUserId   = saved.UserId;
                _lastCycleUsername = saved.Username;
                _lastCycleEndedAt  = lastEnd ?? DateTime.MinValue;

                if (lastEnd.HasValue && minutesAgo <= WindowMinutes)
                    _logger.LogInformation("{Machine} stale claim for {User} ({Min:F1} min ago) — resume candidate",
                        MachineName, saved.Username, minutesAgo);
                else
                    await stateRepo.ClearAsync(MachineName);
            }
        }

        _logger.LogInformation("{Machine} state loaded — starting monitor", MachineName);
        await base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try   { await TickAsync(); }
            catch (Exception ex) { _logger.LogError(ex, "{Machine} monitor error", MachineName); }
            await Task.Delay(PollMs, ct);
        }
    }

    // ── Main poll tick ─────────────────────────────────────────────────────
    internal async Task TickAsync()
    {
        var now = UtcNow();

        // A plug that does not answer is neither on nor off. Both reads return null when the
        // plug cannot be reached, and the tick is skipped so no timer advances on a guess.
        // Reading a failed request as "off" used to let three dropped polls (15 s of Wi-Fi
        // trouble) end the cycle, after which auto-resume opened a new one: one drying
        // session became several records, each rounded up separately.
        var on = await _tapo.TryIsOnAsync();
        double? reading = on switch
        {
            true  => await _tapo.TryGetCurrentPowerAsync(),
            false => 0,
            null  => null
        };
        if (on is null || reading is null)
        {
            _readFailures++;
            _unreachableSince ??= now;
            if (_readFailures == 1 || _readFailures % 12 == 0)
                _logger.LogWarning("{Machine} plug unreachable ({N} consecutive reads, {Min:F0} min) — holding state",
                                   MachineName, _readFailures, (now - _unreachableSince.Value).TotalMinutes);
            if (_cycleRunning && _activeRecordId > 0 && now - _unreachableSince.Value >= UnreachableEndAfter)
                await EndUnreachableCycleAsync(now);
            return;
        }
        _readFailures     = 0;
        _unreachableSince = null;
        PlugOn = on.Value;
        var power = reading.Value;
        CurrentPowerW = power;

        if (!PlugOn) _plugOffCount++;
        else         _plugOffCount = 0;

        _eventLog.TrackPlugState(MachineName, PlugOn, power);
        _logger.LogDebug("{Machine} power={W}W running={R} lowSec={L} plugOff={C}",
            MachineName, power, _cycleRunning, _lowPowerSeconds, _plugOffCount);

        using var scope = _scopeFactory.CreateScope();
        var repo      = scope.ServiceProvider.GetRequiredService<ConsumptionRepository>();
        var stateRepo = scope.ServiceProvider.GetRequiredService<MachineStateRepository>();

        // ── Stuck-cycle guard (>4 h) ──────────────────────────────────────
        if (_cycleRunning && _activeRecordId > 0 && (now - _startTime).TotalHours > MaxCycleHours)
        {
            await repo.EndRecordAsync(_activeRecordId, now, PowerLogKWh());
            await _tapo.TurnOffAsync();
            _eventLog.Write("cycle_force_ended", MachineName, new {
                user_id = _currentUserId, username = _currentUsername,
                started_at = _startTime.ToString("o"), ended_at = now.ToString("o"),
                duration_min = Math.Round((now - _startTime).TotalMinutes, 1),
                reason = $"exceeded_{MaxCycleHours}h_stale_guard"
            });
            FlushPowerLog();
            await FullResetAsync(stateRepo);
            return;
        }

        // ── Plug-off debounce: end cycle only after N consecutive false reads ──
        if (_plugOffCount >= PlugOffDebounce && _cycleRunning && _activeRecordId > 0)
        {
            // The plug really reported "off". Record the energy it drew rather than 0 — a
            // dispute reads 0 kWh as "the machine never ran".
            await repo.EndRecordAsync(_activeRecordId, now, PowerLogKWh());
            _eventLog.Write("cycle_aborted_plug_off", MachineName, new {
                user_id = _currentUserId, username = _currentUsername,
                started_at = _startTime.ToString("o"), ended_at = now.ToString("o"),
                duration_min = Math.Round((now - _startTime).TotalMinutes, 1),
                debounce_count = _plugOffCount
            });
            FlushPowerLog();
            CycleReset(_currentUserId, _currentUsername, now);   // keep DB claim for resume
            return;
        }

        // ── Auto-resume: re-attach last user when plug comes back on ──────
        if (!_cycleRunning && PlugOn && _currentUserId == 0
            && _lastCycleUserId > 0
            && (now - _lastCycleEndedAt).TotalMinutes <= WindowMinutes)
        {
            _currentUserId   = _lastCycleUserId;
            _currentUsername = _lastCycleUsername;
            _claimedAt       = now;
            await stateRepo.SaveAsync(MachineName, _currentUserId, _currentUsername, _claimedAt);
            _eventLog.Write("cycle_resumed", MachineName, new {
                user_id  = _currentUserId, username = _currentUsername,
                resumed_at = now.ToString("o"), power_w = Math.Round(power, 2),
                minutes_since_last = Math.Round((now - _lastCycleEndedAt).TotalMinutes, 1)
            });
            _logger.LogInformation("{Machine} plug back on — auto-resuming for {User}", MachineName, _currentUsername);
        }

        // ── Cycle START ───────────────────────────────────────────────────
        // Debounced: a single spike above the threshold used to open a cycle, which then
        // sat at standby until the end-delay expired and billed a phantom ~10 min run.
        // Require N consecutive polls above the threshold before committing.
        if (!_cycleRunning && _currentUserId > 0)
        {
            if (power >= _startThresholdW) _startAboveCount++;
            else                           _startAboveCount = 0;
        }
        else if (_cycleRunning)
        {
            _startAboveCount = 0;
        }

        if (!_cycleRunning && _startAboveCount >= _startDebounceSamples && _currentUserId > 0)
        {
            _startTime = _claimedAt;
            _lastActiveAt = now;
            _powerLog  = new List<PowerSample>();
            try
            {
                _activeRecordId = await repo.StartRecordAsync(_currentUserId, _startTime, MachineName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "{Machine} DB record failed for {User} — retrying next tick", MachineName, _currentUsername);
                _powerLog = null;
                return;
            }
            _cycleRunning = true;
            _estimator    = new CycleEstimator(MachineName, now);
            try   { _startEnergy = await _tapo.GetTotalEnergyAsync(); }
            catch (Exception ex)
            {
                _startEnergy = null;   // skip energy calc at end; billing is time-based
                _logger.LogWarning(ex, "{Machine} could not read start energy — kWh tracking disabled for this cycle", MachineName);
            }
            _eventLog.Write("cycle_started", MachineName, new {
                user_id = _currentUserId, username = _currentUsername,
                started_at = _startTime.ToString("o"), power_w = Math.Round(power, 2),
                threshold_w = _startThresholdW
            });
            _logger.LogInformation("{Machine} cycle STARTED for {User} (power={W}W)", MachineName, _currentUsername, power);
        }

        // ── Claim timeout: Start pressed but the machine never started ────
        if (!_cycleRunning && _currentUserId > 0 && _claimedAt != default
            && now - _claimedAt >= ClaimTimeout)
        {
            await _tapo.TurnOffAsync();
            _eventLog.Write("claim_expired", MachineName, new {
                user_id = _currentUserId, username = _currentUsername,
                claimed_at = _claimedAt.ToString("o"), ended_at = now.ToString("o"),
                waited_min = Math.Round((now - _claimedAt).TotalMinutes, 1),
                power_w = Math.Round(power, 2), threshold_w = _startThresholdW,
                amount_due = 0.0
            });
            _logger.LogInformation("{Machine}: {User}'s claim expired — no power draw within {Min} min, nothing charged",
                MachineName, _currentUsername, ClaimTimeout.TotalMinutes);
            // Not a resume candidate: the plug coming back on must not quietly re-claim.
            _lastCycleUserId   = 0;
            _lastCycleUsername = "";
            _idleSeconds       = 0;
            await FullResetAsync(stateRepo);
            return;
        }

        // ── Idle auto-shutoff ─────────────────────────────────────────────
        // Grace period: don't count idle within WindowMinutes of the user claiming,
        // so the washer can fill with water before the motor spins up.
        bool inGrace = _currentUserId > 0 && _claimedAt != default
                    && (now - _claimedAt).TotalMinutes < WindowMinutes;

        // The cool-down guard applies here too: after a cycle closes, a dryer may still
        // tumble in bursts, and the idle path must not cut the supply either.
        var idleGuardHeld = _coolDownGuardSeconds > 0
                         && _lastActiveAt != default
                         && (now - _lastActiveAt).TotalSeconds < _coolDownGuardSeconds;

        if (!_cycleRunning && PlugOn && power < _idleWatts && !inGrace && !idleGuardHeld)
        {
            _idleSeconds += PollSeconds;
            if (_idleSeconds >= _idleShutoffSeconds)
            {
                await _tapo.TurnOffAsync();
                _eventLog.Write("idle_auto_off", MachineName, new {
                    idle_seconds = _idleSeconds, power_w = Math.Round(power, 2),
                    user_id  = _currentUserId > 0 ? _currentUserId  : (int?)null,
                    username = _currentUserId > 0 ? _currentUsername : null
                });
                _idleSeconds = 0;
                await FullResetAsync(stateRepo);
            }
        }
        else
        {
            _idleSeconds = 0;
        }

        if (_cycleRunning && _powerLog is not null)
        {
            var elapsed = (now - _startTime).TotalSeconds;
            _powerLog.Add(new PowerSample(now, power, elapsed));
            _estimator?.Add(now, power);
            // power_sample is NOT written to the event log here — it fires every 5 s,
            // producing 720 unbuffered file appends per hour. The CSV already contains
            // the full power trace; the event log captures state transitions only.
        }

        if (_cycleRunning)
        {
            if (power < _endThresholdW)
            {
                // A run that ended within the burst length was an anti-crease tumble.
                if (_antiCreaseBurstSeconds > 0 && _aboveEndPolls > 0
                    && _aboveEndPolls * PollSeconds <= _antiCreaseBurstSeconds)
                    _antiCreaseBursts++;
                _aboveEndPolls    = 0;
                _lowPowerSeconds += PollSeconds;
            }
            else
            {
                _aboveEndPolls++;
                // An anti-crease burst lasts one or two polls; real work (drying, the
                // cool-down tumble, a wash) runs for minutes. Until a run outlasts a burst
                // it neither resets the end timer nor counts towards it, so bursts every
                // 1-2 min no longer hold a finished cycle open for hours.
                var isWork = _antiCreaseBurstSeconds <= 0
                          || _aboveEndPolls * PollSeconds > _antiCreaseBurstSeconds;
                if (isWork)
                {
                    _lowPowerSeconds  = 0;
                    _antiCreaseBursts = 0;
                    _lastActiveAt     = now;   // machine is still doing work
                }
            }

            // Deep-off fast path. A machine pausing mid-cycle still holds a few watts
            // (washer ~3.3 W, dryer ~4.4 W); one that has finished falls to near zero.
            // Waiting out the full end delay in that case just leaves the plug powered
            // for another 7-12 minutes after the laundry is done.
            if (power < _deepOffWatts) _deepOffCounter += PollSeconds;
            else                       _deepOffCounter  = 0;
        }
        else
        {
            _deepOffCounter = 0;
        }

        var endedNormally = _lowPowerSeconds >= _endDelaySeconds;
        var endedDeepOff  = _deepOffSeconds > 0 && _deepOffCounter >= _deepOffSeconds;
        // Anti-crease: resting below the end threshold with short tumbles after the
        // cool-down means the program has finished. End the cycle and cut the plug (still
        // no sooner than the cool-down guard allows) instead of letting it tumble for hours.
        var endedAntiCrease = _cycleRunning && _antiCreaseBurstSeconds > 0
                           && _antiCreaseBursts >= _antiCreaseBurstsToEnd;

        // Cool-down guard: a dryer tumbles the drum in bursts to cool it, so the gaps
        // between bursts must not be read as "finished" and have the supply cut. Hold the
        // plug on until enough time has passed since the last real draw. Billing is
        // unaffected because the cycle is billed to _lastActiveAt either way.
        var guardHeld = _coolDownGuardSeconds > 0
                     && (now - _lastActiveAt).TotalSeconds < _coolDownGuardSeconds;

        if (guardHeld && (endedNormally || endedDeepOff || endedAntiCrease))
        {
            if (_lowPowerSeconds % 60 == 0)
                _logger.LogDebug("{Machine} end deferred — cool-down guard ({Sec:F0}s of {Guard}s since activity)",
                    MachineName, (now - _lastActiveAt).TotalSeconds, _coolDownGuardSeconds);
        }

        if (_cycleRunning && !guardHeld && (endedNormally || endedDeepOff || endedAntiCrease))
        {
            double usedKWh = 0;
            if (_startEnergy.HasValue)
            {
                try   { usedKWh = Math.Max(0, await _tapo.GetTotalEnergyAsync() - _startEnergy.Value); }
                catch (Exception ex) { _logger.LogWarning(ex, "{Machine} could not read end energy — falling back to power log", MachineName); }
            }
            // Fallback: compute kWh from sampled power readings (PollSeconds per sample)
            if (usedKWh == 0) usedKWh = PowerLogKWh();
            // Bill to the last poll that drew real power, not to the cool-down expiry.
            // The end-delay exists to avoid splitting a cycle across a soak phase; charging
            // for it added ~10 min of dead time to every cycle and turned a brief spike
            // into a billable run.
            // Legacy bills to the cool-down expiry (this poll); v2 bills to last real activity.
            var billedEnd = _legacyBilling
                ? now
                : (_lastActiveAt > _startTime ? _lastActiveAt : _startTime);
            // Guard against a backwards wall-clock step (NTP correction mid-cycle), which
            // would otherwise store EndTime < StartTime and corrupt the record.
            if (billedEnd < _startTime) billedEnd = _startTime;

            await repo.EndRecordAsync(_activeRecordId, billedEnd, usedKWh);
            await _tapo.TurnOffAsync();

            var durationMin = Math.Round((billedEnd - _startTime).TotalMinutes, 1);
            _eventLog.Write("cycle_ended", MachineName, new {
                user_id = _currentUserId, username = _currentUsername,
                started_at = _startTime.ToString("o"), ended_at = billedEnd.ToString("o"),
                detected_at = now.ToString("o"),
                ended_by = endedAntiCrease ? "anti_crease" : endedDeepOff ? "deep_off" : "end_delay",
                anti_crease_bursts = _antiCreaseBursts,
                cooldown_sec = Math.Round((now - billedEnd).TotalSeconds, 0),
                duration_min = durationMin, energy_kwh = Math.Round(usedKWh, 4),
                amount_due = CalculateCharge(durationMin),
                billable = durationMin >= BillingRules.GraceMinutes
            });
            _logger.LogInformation("{Machine} cycle DONE for {User}. Energy={KWh:F4} kWh.", MachineName, _currentUsername, usedKWh);
            FlushPowerLog();
            await FullResetAsync(stateRepo);
        }
    }

    // ── Public control ─────────────────────────────────────────────────────
    public async Task StartCycleAsync(int userId, string username)
    {
        if (_cycleRunning) return;

        _currentUserId   = userId;
        _currentUsername = username;
        _claimedAt       = UtcNow();
        _lowPowerSeconds = 0;

        using var scope = _scopeFactory.CreateScope();
        var stateRepo = scope.ServiceProvider.GetRequiredService<MachineStateRepository>();
        await stateRepo.SaveAsync(MachineName, userId, username, _claimedAt);

        await _tapo.TurnOnAsync();
        _eventLog.Write("cycle_claimed", MachineName, new {
            user_id = userId, username, claimed_at = _claimedAt.ToString("o")
        });
        _logger.LogInformation("{Machine}: user {User} claimed at {At:u}", MachineName, username, _claimedAt);
    }

    public async Task StopCycleAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var now = UtcNow();
        if (_cycleRunning && _activeRecordId > 0)
            await scope.ServiceProvider.GetRequiredService<ConsumptionRepository>()
                       .EndRecordAsync(_activeRecordId, now, PowerLogKWh());
        if (_currentUserId > 0)
            _eventLog.Write("cycle_stopped", MachineName, new {
                user_id = _currentUserId, username = _currentUsername,
                started_at = (_cycleRunning ? _startTime : _claimedAt).ToString("o"),
                ended_at = now.ToString("o"),
                duration_min = _cycleRunning ? Math.Round((now - _startTime).TotalMinutes, 1) : 0,
                was_running = _cycleRunning,
                amount_due = _cycleRunning ? CalculateCharge((now - _startTime).TotalMinutes) : 0.0
            });

        await _tapo.TurnOffAsync();
        FlushPowerLog();
        await FullResetAsync(scope.ServiceProvider.GetRequiredService<MachineStateRepository>());
        _logger.LogInformation("{Machine} stopped manually", MachineName);
    }

    /// <summary>
    /// Closes a cycle whose plug has not answered for <see cref="UnreachableEndAfter"/>.
    /// Billed to the last poll that drew real power: nothing is known after that, and the
    /// tenant must not pay for the outage. The claim is kept, so if the plug comes back
    /// with the machine still running, auto-resume picks the same tenant up again.
    /// </summary>
    private async Task EndUnreachableCycleAsync(DateTime now)
    {
        using var scope = _scopeFactory.CreateScope();
        var repo      = scope.ServiceProvider.GetRequiredService<ConsumptionRepository>();
        var billedEnd = _lastActiveAt > _startTime ? _lastActiveAt : _startTime;
        await repo.EndRecordAsync(_activeRecordId, billedEnd, PowerLogKWh());
        _eventLog.Write("cycle_ended_unreachable", MachineName, new {
            user_id = _currentUserId, username = _currentUsername,
            started_at = _startTime.ToString("o"), ended_at = billedEnd.ToString("o"),
            unreachable_since = _unreachableSince?.ToString("o"),
            duration_min = Math.Round((billedEnd - _startTime).TotalMinutes, 1)
        });
        _logger.LogWarning("{Machine} plug unreachable for {Min:F0} min — closed cycle #{Id} for {User} at its last activity",
            MachineName, (now - (_unreachableSince ?? now)).TotalMinutes, _activeRecordId, _currentUsername);
        FlushPowerLog();
        CycleReset(_currentUserId, _currentUsername, now);
    }

    /// <summary>Energy integrated from this cycle's power samples (one per poll), in kWh.</summary>
    private double PowerLogKWh() =>
        _powerLog is { Count: > 0 }
            ? Math.Round(_powerLog.Sum(s => s.PowerW) * PollSeconds / 3_600_000.0, 4)
            : 0;

    // ── Power log CSV ──────────────────────────────────────────────────────
    private void FlushPowerLog()
    {
        if (_powerLog is null || _powerLog.Count == 0) return;
        try
        {
            Directory.CreateDirectory(LogDir);
            var path = Path.Combine(LogDir,
                $"{MachineName}_{_startTime.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}.csv");
            var sb = new StringBuilder("TimestampUTC,ElapsedSeconds,PowerW\n");
            foreach (var s in _powerLog)
                sb.AppendLine(FormattableString.Invariant($"{s.Timestamp:O},{s.ElapsedSeconds:F1},{s.PowerW:F2}"));
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            _logger.LogInformation("{Machine} power log → {File} ({N} samples)", MachineName, path, _powerLog.Count);
            CleanupOldPowerLogs();
        }
        catch (Exception ex) { _logger.LogError(ex, "{Machine} failed to write power log", MachineName); }
        finally { _powerLog = null; }
    }

    private static void CleanupOldPowerLogs()
    {
        try
        {
            if (!Directory.Exists(LogDir)) return;
            var cutoff = DateTime.UtcNow.AddDays(-31);
            foreach (var file in Directory.GetFiles(LogDir, "*.csv"))
                if (File.GetCreationTimeUtc(file) < cutoff)
                    File.Delete(file);
        }
        catch { /* best effort — don't crash cycle tracking on log cleanup failure */ }
    }

    // ── State reset helpers ────────────────────────────────────────────────

    /// <summary>
    /// Clears cycle fields AND the DB claim.
    /// Call when the plug is confirmed physically off (normal end, manual stop, idle, 4-h guard).
    /// </summary>
    private async Task FullResetAsync(MachineStateRepository stateRepo)
    {
        await stateRepo.ClearAsync(MachineName);
        ClearCycleFields();
    }

    /// <summary>
    /// Clears cycle fields but leaves the DB claim intact for the auto-resume window.
    /// Call after plug-off debounce fires (plug may come back on — KLAP glitch).
    /// </summary>
    private void CycleReset(int lastUserId, string lastUsername, DateTime endedAt)
    {
        _lastCycleUserId   = lastUserId;
        _lastCycleUsername = lastUsername;
        _lastCycleEndedAt  = endedAt;
        ClearCycleFields();
    }

    /// <summary>€0.50 per 60-min block, ceiling per cycle; cycles ≤ 5 min are free.</summary>
    private static double CalculateCharge(double durationMin)
        => BillingRules.ChargeFor(durationMin);

    private void ClearCycleFields()
    {
        _cycleRunning    = false;
        _lowPowerSeconds = 0;
        _aboveEndPolls   = 0;
        _antiCreaseBursts = 0;
        _plugOffCount    = 0;
        _activeRecordId  = 0;
        _startEnergy     = null;
        _estimator       = null;
        _currentUserId   = 0;
        _currentUsername = "";
        _claimedAt       = default;
    }
}
