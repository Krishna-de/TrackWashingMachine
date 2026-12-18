using Microsoft.Extensions.Options;
using TrackWashingMachine.Data;
using TrackWashingMachine.Models;

namespace TrackWashingMachine.Services;

/// <summary>
/// Pushes tenant cycle disputes to Telegram and applies the admin's resolution.
///
/// The power trace is read straight off disk for that one session and attached to the
/// message; nothing about it is cached or retained here.
/// </summary>
public sealed class CycleReportService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly TelegramClient _tg;
    private readonly PowerLogReader _power;
    private readonly TelegramOptions _opts;
    private readonly ILogger<CycleReportService> _log;

    public CycleReportService(
        IServiceScopeFactory scopes,
        TelegramClient tg,
        PowerLogReader power,
        IOptions<TelegramOptions> opts,
        ILogger<CycleReportService> log)
    {
        _scopes = scopes;
        _tg     = tg;
        _power  = power;
        _opts   = opts.Value;
        _log    = log;
    }

    /// <summary>Billing rule: the hourly rate on the cycle's start day per started hour, first 5 minutes free.</summary>
    private static double Charge(double minutes, DateTime? startUtc) => BillingRules.ChargeFor(minutes, startUtc);

    private static string Esc(string? s) => TelegramClient.Esc(s);

    // ── Outgoing ────────────────────────────────────────────────────────────

    /// <summary>Sends a newly filed report to the admin chat with action buttons + CSV.</summary>
    public async Task SendAsync(int reportId, CancellationToken ct = default)
    {
        if (!_tg.IsConfigured) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<CycleReportRepository>();
            var rep  = await repo.GetByIdAsync(reportId);
            if (rep is null) return;

            var gone  = CycleReportRepository.CycleGone(rep);
            var trace = gone ? null : _power.Load(rep.MachineType, rep.StartTime!.Value);
            var mc    = gone ? null : await repo.GetAccountContextAsync(rep.RecordId);

            await _tg.SendToAdminAsync(Render(rep, trace, mc), Buttons(rep), ct);

            if (trace is not null)
            {
                await _tg.SendDocumentAsync(
                    _opts.AdminChatId, trace.Csv, trace.FileName,
                    $"📊 Power samples for report #{rep.Id} ({trace.SampleCount} readings)", ct);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to send cycle report {Id} to Telegram", reportId);
        }
    }

    private string Render(CycleReport rep, PowerTrace? trace,
                          CycleReportRepository.AccountContext? mc = null)
    {
        var lines = new List<string> { $"🚩 <b>Cycle report #{rep.Id}</b>" };

        // Lead with whoever is billed for the cycle; name the reporter only when different.
        var owner = rep.OwnerUsername.Length > 0 ? rep.OwnerUsername : rep.Username;
        var ownerApt = rep.OwnerUsername.Length > 0 ? rep.OwnerApartment : rep.Apartment;
        lines.Add($"👤 {Esc(owner)}" + (ownerApt.Length > 0 ? $" · {Esc(ownerApt)}" : "") + " <i>(charged)</i>");
        if (rep.OwnerUsername.Length > 0 && !string.Equals(rep.OwnerUsername, rep.Username, StringComparison.Ordinal))
            lines.Add($"✍️ reported by {Esc(rep.Username)}");

        if (CycleReportRepository.CycleGone(rep))
        {
            lines.Add($"\n⚠️ <i>Cycle #{rep.RecordId} no longer exists.</i>");
        }
        else
        {
            var icon = rep.MachineType == "Dryer" ? "🌡" : "🌀";
            var span = rep.EndTime.HasValue
                ? $"{rep.StartTime!.Value.ToLocalTime():dd MMM HH:mm} → {rep.EndTime.Value.ToLocalTime():HH:mm}"
                : $"{rep.StartTime!.Value.ToLocalTime():dd MMM HH:mm} → still running";
            lines.Add($"{icon} {Esc(rep.MachineType)} · {span}");
            lines.Add($"🆔 cycle #{rep.RecordId}");

            if (rep.Duration is { } d)
            {
                var mins = Math.Round(d.TotalMinutes, 1);
                lines.Add($"⏱ {(int)d.TotalHours}h {d.Minutes}m ({mins} min) → <b>€{Charge(mins, rep.StartTime):0.00}</b>");
            }
            // The plug meter is the strongest evidence in a dispute: a cycle that drew
            // essentially nothing means the machine never really ran.
            var kwh = rep.EnergyUsedKWh ?? 0;
            lines.Add(kwh >= 0.01
                ? $"⚡ {kwh:0.000} kWh (plug meter)"
                : $"⚡ {kwh:0.0000} kWh (plug meter) — ⚠️ almost no power drawn");

            lines.Add(trace is not null
                ? $"\n📊 {trace.SampleCount} samples · peak {trace.PeakW:0} W · avg {trace.AvgW:0} W" +
                  $"\n     {trace.IntegratedKWh:0.000} kWh integrated over {trace.SpanMinutes:0} min"
                : "\n📊 <i>No power samples on disk for this cycle.</i>");

            if (mc is not null)
            {
                lines.Add(mc.Balance > 0.001
                    ? $"\n🧾 Account: owes €{mc.Balance:0.00} (charged €{mc.Charged:0.00} · paid €{mc.Paid:0.00})"
                    : mc.Balance < -0.001
                        ? $"\n🧾 Account: €{-mc.Balance:0.00} in credit"
                        : "\n🧾 Account: settled");
                if (mc.AlreadySettled)
                    lines.Add("⚠️ <i>Tenant has nothing outstanding — reducing this cycle creates a credit, not a refund.</i>");
            }
        }

        lines.Add($"\n💬 <i>{Esc(rep.Comment)}</i>");

        if (!rep.IsOpen)
            lines.Add($"\n✔️ <b>{Esc(rep.Status)}</b> — {Esc(rep.Resolution)}");

        return string.Join('\n', lines);
    }

    private static object? Buttons(CycleReport rep)
    {
        if (!rep.IsOpen) return null;
        var id = rep.Id;
        if (CycleReportRepository.CycleGone(rep))
            return TelegramClient.Keyboard([("✅ Dismiss", $"rpt:{id}:ok")]);

        return TelegramClient.Keyboard(
            [("➖15 min", $"rpt:{id}:m15"), ("➖30 min", $"rpt:{id}:m30")],
            [("🗑 Delete cycle", $"rpt:{id}:del")],
            [("✅ Dismiss", $"rpt:{id}:ok")]);
    }

    // ── Resolution ──────────────────────────────────────────────────────────

    public sealed record ActionResult(string Toast, string MessageHtml, object? Keyboard);

    /// <summary>
    /// Applies a button press. "del" only asks for confirmation; "delc" performs the
    /// deletion, so an irreversible action always takes two deliberate taps.
    /// </summary>
    public async Task<ActionResult> ApplyAsync(int reportId, string action, CancellationToken ct = default)
    {
        using var scope = _scopes.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<CycleReportRepository>();

        var rep = await repo.GetByIdAsync(reportId);
        if (rep is null)
            return new ActionResult("Report not found", "⚠️ Report not found.", null);

        if (rep.IsClosed)
            return new ActionResult("Already resolved", Render(rep, null), null);

        // Touching the report at all counts as acknowledging it, so the tenant sees
        // "under review" without the admin needing a separate Acknowledge tap.
        if (rep.Status == "open" && action != "cancel")
        {
            await repo.AcknowledgeAsync(reportId);
            rep.Status = "resolving";
        }

        switch (action)
        {
            case "del":
            {
                var mc = await repo.GetAccountContextAsync(rep.RecordId);
                return new ActionResult(
                    "Confirm deletion",
                    Render(rep, null, mc) + $"\n\n⚠️ <b>Delete cycle #{rep.RecordId} permanently?</b>\nThis cannot be undone.",
                    TelegramClient.Keyboard(
                        [("🗑 Yes, delete", $"rpt:{reportId}:delc"), ("↩️ Cancel", $"rpt:{reportId}:cancel")]));
            }

            case "cancel":
                return new ActionResult("Cancelled", Render(rep, null), Buttons(rep));

            case "delc":
            {
                try
                {
                    await repo.DeleteRecordAndResolveAsync(
                        rep.RecordId, reportId, $"Cycle #{rep.RecordId} deleted");
                }
                catch (Exception ex)
                {
                    // Report stays open so the action can be retried, and the message must
                    // not claim a deletion that did not happen.
                    _log.LogError(ex, "Deleting cycle {RecordId} for report {ReportId} failed",
                                  rep.RecordId, reportId);
                    return new ActionResult("Delete failed",
                        Render(rep, null) + "\n\n⚠️ <b>Delete failed</b> — cycle unchanged. Check the logs.",
                        Buttons(rep));
                }
                _log.LogWarning("Cycle {RecordId} deleted via Telegram (report {ReportId})", rep.RecordId, reportId);
                var after = await repo.GetByIdAsync(reportId);
                return new ActionResult("Cycle deleted", Render(after ?? rep, null), null);
            }

            case "m15":
            case "m30":
            {
                var mins = action == "m15" ? 15 : 30;
                return await TrimAsync(repo, rep, mins, ct);
            }

            case "ok":
                await repo.ResolveAsync(reportId, "rejected", "Dismissed — no change");
                return new ActionResult("Dismissed", Render(await repo.GetByIdAsync(reportId) ?? rep, null), null);

            default:
                return new ActionResult("Unknown action", Render(rep, null), Buttons(rep));
        }
    }

    /// <summary>Shortens the cycle by <paramref name="minutes"/> and closes the report.</summary>
    public async Task<ActionResult> TrimAsync(
        CycleReportRepository repo, CycleReport rep, int minutes, CancellationToken ct)
    {
        var before = rep.Duration?.TotalMinutes ?? 0;
        var after  = await repo.TrimMinutesAsync(rep.RecordId, minutes);
        if (after is null)
            return new ActionResult("Cycle not adjustable",
                Render(rep, null) + "\n\n⚠️ Cycle is missing or still running.", Buttons(rep));

        var note = $"Cut {minutes} min ({before:0} → {after:0} min, €{Charge(before, rep.StartTime):0.00} → €{Charge(after.Value, rep.StartTime):0.00})";
        await repo.ResolveAsync(rep.Id, "resolved", note);

        var updated = await repo.GetByIdAsync(rep.Id);
        return new ActionResult($"Cut {minutes} min", Render(updated ?? rep, null), null);
    }

    /// <summary>Entry point for the "/cut &lt;id&gt; &lt;minutes&gt;" command.</summary>
    public async Task<ActionResult> CutAsync(int reportId, int minutes, CancellationToken ct = default)
    {
        using var scope = _scopes.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<CycleReportRepository>();
        var rep  = await repo.GetByIdAsync(reportId);
        if (rep is null)  return new ActionResult("Not found", "⚠️ Report not found.", null);
        if (rep.IsClosed) return new ActionResult("Already resolved", Render(rep, null), null);
        return await TrimAsync(repo, rep, minutes, ct);
    }

    /// <summary>Renders the "/reports" list of everything still open.</summary>
    public async Task<string> ListOpenAsync()
    {
        using var scope = _scopes.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<CycleReportRepository>();
        var open = await repo.GetOpenAsync();
        if (open.Count == 0) return "✅ No open cycle reports.";

        var lines = new List<string> { $"<b>Open reports ({open.Count})</b>" };
        foreach (var r in open)
        {
            var mins = r.Duration?.TotalMinutes ?? 0;
            var when = r.StartTime is { } st
                ? st.ToLocalTime().ToString("dd MMM HH:mm")
                : "cycle deleted";
            lines.Add($"\n🚩 <b>#{r.Id}</b> · {Esc(r.Username)} · {Esc(r.MachineType)}" +
                      $"\n   {when} · {mins:0} min · €{Charge(mins, r.StartTime):0.00}" +
                      $"\n   💬 <i>{Esc(Truncate(r.Comment, 80))}</i>");
        }
        lines.Add("\nUse /cut &lt;id&gt; &lt;minutes&gt; for a custom adjustment.");
        return string.Join('\n', lines);
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
