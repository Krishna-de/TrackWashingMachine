using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TrackWashingMachine.Data;

namespace TrackWashingMachine.Pages.Admin;

/// <summary>The end-of-cycle log: why and when each cycle ended, last 30 days.</summary>
[Authorize(Policy = "AdminOnly")]
public class CycleLogModel : PageModel
{
    private readonly CycleEndLogRepository _repo;
    public CycleLogModel(CycleEndLogRepository repo) => _repo = repo;

    public string? Machine { get; private set; }
    public List<CycleEndLogEntry> Entries { get; private set; } = [];

    public async Task OnGetAsync(string? machine)
    {
        Machine = machine is "Washer" or "Dryer" ? machine : null;
        // The table only ever holds 30 days, so this is all of it in practice.
        Entries = await _repo.GetRecentAsync(Machine, 1000);
    }

    /// <summary>Plain-language reason for an entry.</summary>
    public static (string Text, string Tone) Describe(CycleEndLogEntry e) => (e.Reason, e.Detail) switch
    {
        ("cycle_ended", "anti_crease")  => ("Finished (anti-crease detected, plug off)", "ok"),
        ("cycle_ended", "deep_off")     => ("Finished (machine switched itself off)", "ok"),
        ("cycle_ended", _)              => ("Finished (power stayed low)", "ok"),
        ("claim_expired", _)            => ("Start cancelled: machine didn't start within 15 min", "muted"),
        ("cycle_stopped", _)            => ("Stopped by an admin", "warn"),
        ("cycle_aborted_plug_off", _)   => ("Plug switched off mid-cycle", "warn"),
        ("cycle_ended_unreachable", _)  => ("Plug unreachable for 10 min", "warn"),
        ("cycle_force_ended", _)        => ("Force-ended after 4 hours", "bad"),
        ("idle_auto_off", _)            => ("Idle, plug switched off", "muted"),
        _                               => (e.Reason, "muted")
    };

    public static string Duration(double? minutes)
    {
        if (minutes is not { } m) return "—";
        var t = TimeSpan.FromMinutes(m);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : $"{Math.Round(m)} min";
    }
}
