namespace TrackWashingMachine.Services;

/// <summary>
/// Estimates when a running cycle's laundry will be done, from what the machine is doing now.
///
/// Durations are measured from 41 cycle power logs (Nov 7 - Dec 4 2026), counted from the
/// moment the machine started drawing power to its last real work:
/// <list type="bullet">
/// <item>Washer, heated program (heater above 1 kW within the first 2-4 min): 77-88 min,
///   median 82. Programs without the heater: 29-53 min. The Mar-Oct 2026 records agree
///   (median 90 min billed, which adds the claim wait), but about 1 load in 6 ran 100-190 min,
///   so a wash past its usual length is given one longer step before the estimate gives up.</item>
/// <item>Dryer: drying at 225-545 W for 54-193 min (median 140, 3 in 4 under 175),
///   then a cool-down tumble at 85-110 W for 8-11 min. Mar-Oct records: median 0.91 kWh a
///   load, which at the measured drying power is about 140 min.</item>
/// </list>
/// A single average cannot cover a dryer that runs anything from 1 to 3 hours, so the
/// estimate moves to the next longer typical length once one is passed, and once the dryer
/// is in its cool-down it counts down the last few minutes exactly.
/// </summary>
public sealed class CycleEstimator
{
    // Washer
    internal const double HeaterW               = 1000;
    internal static readonly TimeSpan HeaterWindow = TimeSpan.FromMinutes(6);
    internal static readonly double[] HeatedMinutes = [82, 90, 115];
    internal static readonly double[] ColdMinutes   = [50, 55];

    // Dryer
    internal const double DryingW               = 180;   // drying draws 225-545 W
    internal const double CoolDownMinW          = 40;    // cool-down tumble draws 85-110 W
    internal const int    CoolDownConfirmPolls  = 3;     // 15 s in a row, so a dip is not read as cool-down
    internal static readonly double[] DryingMinutes = [140, 175, 195];
    internal static readonly TimeSpan CoolDownLength = TimeSpan.FromMinutes(9);

    /// <summary>Do not promise less than this while a phase is still running.</summary>
    internal static readonly TimeSpan MinRemaining = TimeSpan.FromMinutes(5);

    private readonly bool     _dryer;
    private readonly DateTime _startedAt;
    private bool      _heaterSeen;
    private DateTime? _dryingEndedAt;    // last poll at drying power
    private DateTime? _coolDownSince;
    private int       _coolDownPolls;

    public CycleEstimator(string machineName, DateTime startedAt)
    {
        _dryer     = machineName == "Dryer";
        _startedAt = startedAt;
    }

    /// <summary>Short label of what the machine is doing: washing, drying or cooling.</summary>
    public string Phase { get; private set; } = "";

    /// <summary>Expected end of the laundry's work, or null once past every typical length.</summary>
    public DateTime? EstimatedEnd { get; private set; }

    public void Add(DateTime now, double powerW)
    {
        if (_dryer) AddDryer(now, powerW);
        else        AddWasher(now, powerW);
    }

    private void AddWasher(DateTime now, double powerW)
    {
        if (powerW >= HeaterW) _heaterSeen = true;
        var elapsed = now - _startedAt;
        // Until the heater has had its chance, assume the usual heated program.
        var heated  = _heaterSeen || elapsed < HeaterWindow;
        Phase        = "washing";
        EstimatedEnd = Next(now, heated ? HeatedMinutes : ColdMinutes);
    }

    private void AddDryer(DateTime now, double powerW)
    {
        if (powerW >= DryingW)
        {
            _dryingEndedAt = now;
            _coolDownSince = null;
            _coolDownPolls = 0;
        }
        else if (powerW >= CoolDownMinW && _dryingEndedAt is not null)
        {
            if (++_coolDownPolls == CoolDownConfirmPolls)
                _coolDownSince = _dryingEndedAt;   // cool-down began right after the last drying poll
        }
        else
        {
            _coolDownPolls = 0;
        }

        if (_coolDownSince is { } since)
        {
            Phase = "cooling";
            var end = since + CoolDownLength;
            EstimatedEnd = end > now ? end : now.AddMinutes(1);
            return;
        }

        Phase = "drying";
        var dryEnd = Next(now, DryingMinutes, CoolDownLength);
        EstimatedEnd = dryEnd;
    }

    /// <summary>
    /// First typical length that still leaves at least <see cref="MinRemaining"/>, plus any
    /// fixed tail; null when the cycle has outrun them all.
    /// </summary>
    private DateTime? Next(DateTime now, double[] minutes, TimeSpan tail = default)
    {
        foreach (var m in minutes)
        {
            var workEnd = _startedAt.AddMinutes(m);
            if (workEnd - now >= MinRemaining) return workEnd + tail;
        }
        return null;
    }
}
