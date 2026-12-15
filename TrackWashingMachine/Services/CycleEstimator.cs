namespace TrackWashingMachine.Services;

/// <summary>
/// Estimates when a running cycle's laundry will be done, from what the machine is doing now.
///
/// The estimate only ever moves <i>earlier</i>. An earlier guess is new information (the dryer
/// has reached its cool-down, so the exact finish is known); a later one is an admission that
/// the previous guess was wrong, and showing it makes the countdown run backwards. A tenant
/// watching "13 min left" turn into "30 min left" stops trusting the number altogether, so
/// once the cycle outruns its estimate the number is dropped and the tile shows the elapsed
/// time instead of a figure that is known to be wrong.
///
/// Because of that clamp each program gets one length, chosen high rather than typical, so the
/// countdown runs a little long and the laundry finishes early. Measured over 48 power logs
/// (Nov 13 - Dec 14 2026) from the first power draw to the last real work:
/// <list type="bullet">
/// <item>Washer, heated program: 13 cycles, 75-90 min (median 84, 90th centile 89). The heater
///   first draws above 1 kW between 3.6 and 8.2 min in, so a program is only treated as
///   unheated once <see cref="HeaterWindow"/> has passed with no heater at all.</item>
/// <item>Washer, no heater: 3 cycles, 30/50/140 min, peaking at only 308-616 W. Too few and
///   too scattered to predict well; 55 min covers the two short ones and the third falls
///   through to the elapsed-time display.</item>
/// <item>Dryer: 26 cycles. 4 short runs of 14-62 min, then 133-206 min (median 157, 90th
///   centile 193), each followed by a cool-down tumble at 85-110 W for 8-11 min. The
///   cool-down is what makes the dryer accurate: the moment it is confirmed, the finish is
///   known to within about a minute and the estimate snaps to it.</item>
/// </list>
/// </summary>
public sealed class CycleEstimator
{
    // Washer. The heater has to be given long enough to appear: it first drew above 1 kW
    // between 3.6 and 8.2 min in on the 13 heated cycles, and at 13.7 min on one long
    // outlier. Calling a program unheated before then and then finding the heater would
    // force the estimate back out, so the window clears the latest sighting.
    internal const double HeaterW                  = 1000;
    internal static readonly TimeSpan HeaterWindow = TimeSpan.FromMinutes(15);
    internal const double HeatedMinutes            = 90;    // measured 75-90
    internal const double ColdMinutes              = 55;    // only 3 measured: 30/50/140

    // Dryer
    internal const double DryingW                  = 180;   // drying draws 225-545 W
    internal const double CoolDownMinW             = 40;    // cool-down tumble draws 85-110 W
    internal const int    CoolDownConfirmPolls     = 3;     // 15 s in a row, so a dip is not read as cool-down
    internal const double DryingMinutes            = 195;   // measured 133-206
    internal static readonly TimeSpan CoolDownLength = TimeSpan.FromMinutes(9);
    /// <summary>
    /// Drying is not a steady draw: it dips into the cool-down band and back for minutes at a
    /// time, which looks exactly like a cool-down and cannot be told apart by duration (the
    /// dips run up to 5 min, real cool-downs start from 40 s). What does separate them is when
    /// they happen. Over 26 logs all 65 of these dips fell before 96 min, while every real
    /// cool-down was reached at 124 min or later, so nothing earlier than this is believed.
    /// A dryer program shorter than this gets no cool-down reading, only the estimate above.
    /// </summary>
    internal static readonly TimeSpan CoolDownNotBefore = TimeSpan.FromMinutes(110);

    private readonly bool     _dryer;
    private readonly DateTime _startedAt;
    private bool      _heaterSeen;
    private DateTime? _dryingEndedAt;    // last poll at drying power
    private DateTime? _coolDownSince;
    private int       _coolDownPolls;
    /// <summary>The earliest finish promised so far. Never moved later.</summary>
    private DateTime? _promisedEnd;

    public CycleEstimator(string machineName, DateTime startedAt)
    {
        _dryer     = machineName == "Dryer";
        _startedAt = startedAt;
    }

    /// <summary>Short label of what the machine is doing: washing, drying or cooling.</summary>
    public string Phase { get; private set; } = "";

    /// <summary>
    /// When the laundry is expected to be done; null once the cycle has run past the estimate,
    /// which tells the UI to show how long it has been running instead of a figure that is
    /// already known to be wrong.
    /// </summary>
    public DateTime? EstimatedEnd { get; private set; }

    public void Add(DateTime now, double powerW)
    {
        if (_dryer) AddDryer(now, powerW);
        else        AddWasher(now, powerW);
    }

    private void AddWasher(DateTime now, double powerW)
    {
        if (powerW >= HeaterW) _heaterSeen = true;
        // Assume the usual heated program until the heater has had its chance to appear;
        // dropping to the shorter unheated length is a move earlier, which is allowed.
        var heated = _heaterSeen || now - _startedAt < HeaterWindow;
        Phase = "washing";
        Promise(now, _startedAt.AddMinutes(heated ? HeatedMinutes : ColdMinutes));
    }

    private void AddDryer(DateTime now, double powerW)
    {
        if (powerW >= DryingW)
        {
            _dryingEndedAt = now;
            _coolDownSince = null;
            _coolDownPolls = 0;
        }
        else if (powerW >= CoolDownMinW && _dryingEndedAt is not null
                 && now - _startedAt >= CoolDownNotBefore)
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
            Promise(now, since + CoolDownLength);
            return;
        }

        Phase = "drying";
        Promise(now, _startedAt.AddMinutes(DryingMinutes) + CoolDownLength);
    }

    /// <summary>
    /// Records a candidate finish and publishes it while it is still ahead.
    ///
    /// While a figure is on screen it may only be pulled in. Once the cycle has run past it
    /// there is no figure left to contradict - the tile shows how long it has been running -
    /// so a fresh one is taken up: putting a finish time back on an overdue cycle is not a
    /// countdown running backwards. Without that release a lapsed estimate would block the
    /// cool-down reading, which is the one measurement that is accurate to the minute.
    /// </summary>
    private void Promise(DateTime now, DateTime candidate)
    {
        // Released only once the figure has actually left the tile on an earlier poll. Testing
        // the published figure rather than the clock matters: a lapsed estimate and its
        // replacement would otherwise land on the same poll, putting a larger number on screen
        // with nothing in between, which is the very thing the clamp exists to prevent.
        var withdrawn = _promisedEnd is not null && EstimatedEnd is null;
        if (_promisedEnd is null || candidate < _promisedEnd || withdrawn)
            _promisedEnd = candidate;
        EstimatedEnd = _promisedEnd > now ? _promisedEnd : null;
    }
}
