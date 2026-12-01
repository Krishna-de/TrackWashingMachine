using System.Text;
using Microsoft.Extensions.Options;

namespace TrackWashingMachine.Services;

/// <summary>
/// Long-polls Telegram for commands and replies with live system state.
///
/// Only the configured AdminChatId is served. Messages from any other chat are logged
/// (so you can discover your chat id during setup) and otherwise ignored, so the bot
/// cannot be driven by anyone who happens to find it.
/// </summary>
public sealed class TelegramBotService : BackgroundService
{
    private readonly TelegramClient _client;
    private readonly TelegramOptions _opts;
    private readonly PiHealthService _health;
    private readonly CycleReportService _reports;
    private readonly IServiceProvider _sp;
    private readonly ILogger<TelegramBotService> _log;

    private long _offset;

    public TelegramBotService(
        TelegramClient client,
        IOptions<TelegramOptions> opts,
        PiHealthService health,
        CycleReportService reports,
        IServiceProvider sp,
        ILogger<TelegramBotService> log)
    {
        _client  = client;
        _opts    = opts.Value;
        _health  = health;
        _reports = reports;
        _sp      = sp;
        _log     = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!_opts.IsConfigured)
        {
            _log.LogInformation("Telegram disabled or unconfigured — command bot idle");
            return;
        }

        var me = await _client.GetMeAsync(ct);
        if (me is null)
            _log.LogWarning("Telegram getMe failed — bot will keep retrying; verify BotToken");
        else
            _log.LogInformation("Telegram command bot listening as @{Bot}", me);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var updates = await _client.GetUpdatesAsync(_offset, ct);
                foreach (var u in updates)
                {
                    _offset = Math.Max(_offset, u.UpdateId + 1);   // ack, even if we ignore it
                    if (u.CallbackQuery is not null) await HandleCallbackAsync(u.CallbackQuery, ct);
                    else                             await HandleAsync(u, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Telegram poll loop error — backing off");
                try { await Task.Delay(TimeSpan.FromSeconds(15), ct); } catch { break; }
            }
        }
    }

    private async Task HandleAsync(TelegramUpdate u, CancellationToken ct)
    {
        var text   = u.Message?.Text?.Trim();
        var chatId = u.Message?.Chat?.Id;
        if (string.IsNullOrWhiteSpace(text) || chatId is null) return;

        if (chatId.Value.ToString() != _opts.AdminChatId)
        {
            // Logged, not answered — this is how you find your chat id when setting up.
            _log.LogWarning("Telegram: ignoring command from unauthorized chat {ChatId} (@{User}). " +
                            "If this is you, set Telegram:AdminChatId to {ChatId}",
                            chatId, u.Message?.From?.Username ?? "?", chatId);
            return;
        }

        // "/health@MyBot arg" -> "/health"
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var cmd   = parts[0].Split('@')[0].ToLowerInvariant();

        string? reply = cmd switch
        {
            "/health"  => BuildHealth(),
            "/status"  => BuildStatus(),
            "/reports" => await _reports.ListOpenAsync(),
            "/start" or "/help" => BuildHelp(),
            _ => null
        };

        // /cut <reportId> <minutes> — arbitrary adjustment beyond the 15/30 buttons
        if (cmd == "/cut")
        {
            if (parts.Length < 3
                || !int.TryParse(parts[1].TrimStart('#'), out var rid)
                || !int.TryParse(parts[2], out var mins)
                || mins <= 0)
            {
                reply = "Usage: <code>/cut &lt;reportId&gt; &lt;minutes&gt;</code>\nExample: <code>/cut 12 20</code>";
            }
            else
            {
                var res = await _reports.CutAsync(rid, mins, ct);
                reply = res.MessageHtml;
            }
        }

        if (reply is not null)
            await _client.SendMessageAsync(chatId.Value.ToString(), reply, ct);
    }

    private async Task HandleCallbackAsync(TelegramCallbackQuery cb, CancellationToken ct)
    {
        var chatId = cb.Message?.Chat?.Id;
        if (chatId is null || chatId.Value.ToString() != _opts.AdminChatId)
        {
            await _client.AnswerCallbackAsync(cb.Id, "Not authorized", ct);
            _log.LogWarning("Telegram: ignoring callback from unauthorized chat {ChatId}", chatId);
            return;
        }

        // "rpt:<reportId>:<action>"
        var bits = (cb.Data ?? "").Split(':');
        if (bits.Length != 3 || bits[0] != "rpt" || !int.TryParse(bits[1], out var reportId))
        {
            await _client.AnswerCallbackAsync(cb.Id, null, ct);
            return;
        }

        try
        {
            var res = await _reports.ApplyAsync(reportId, bits[2], ct);
            await _client.AnswerCallbackAsync(cb.Id, res.Toast, ct);
            if (cb.Message is not null)
                await _client.EditMessageTextAsync(
                    chatId.Value.ToString(), cb.Message.MessageId, res.MessageHtml, res.Keyboard, ct);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Telegram callback {Data} failed", cb.Data);
            await _client.AnswerCallbackAsync(cb.Id, "Action failed — check logs", ct);
        }
    }

    private static string BuildHelp() =>
        "<b>Laundry Tracker bot</b>\n\n" +
        "/status — washer &amp; dryer right now\n" +
        "/health — Raspberry Pi health\n" +
        "/reports — open cycle disputes\n" +
        "/cut &lt;id&gt; &lt;minutes&gt; — trim a disputed cycle\n" +
        "/help — this message\n\n" +
        "Cycle start/finish notifications arrive automatically.\n" +
        "Tenant reports arrive with their power-sample CSV and buttons to delete, " +
        "trim or dismiss the cycle.";

    private string BuildStatus()
    {
        var sb = new StringBuilder("<b>Machine status</b>\n");
        foreach (var key in new[] { "washer", "dryer" })
        {
            var m = _sp.GetRequiredKeyedService<MachineMonitorService>(key);
            sb.Append($"\n<b>{TelegramClient.Esc(m.MachineName)}</b>\n");
            if (m.CycleRunning)
            {
                var since = m.ClaimedAt == default ? null : (TimeSpan?)(DateTime.UtcNow - m.ClaimedAt);
                sb.Append($"🌀 running — 👤 {TelegramClient.Esc(m.CurrentUsername ?? "?")}\n");
                if (since is not null) sb.Append($"⏱ {Dur(since.Value)}\n");
            }
            else
            {
                sb.Append(m.PlugOn ? "🟢 free (plug on)\n" : "⚪ free (plug off)\n");
            }
            sb.Append($"⚡ {m.CurrentPowerW:0} W\n");
        }
        return sb.ToString().TrimEnd();
    }

    private string BuildHealth()
    {
        var h  = _health.Collect();
        var sb = new StringBuilder("<b>Raspberry Pi health</b>\n");

        if (h.CpuTempC is { } t)
            sb.Append($"\n{(t >= 70 ? "🔥" : t >= 60 ? "🌡" : "❄️")} CPU {t:0.0} °C");

        if (h.Load1 is { } l && h.CpuCount is { } cores)
            sb.Append($"\n{(l > cores ? "⚠️" : "📈")} Load {l:0.00} / {cores} cores");

        if (h.MemUsedPct is { } mp)
            sb.Append($"\n{(mp >= 90 ? "⚠️" : "🧠")} RAM {mp:0.0}% used" +
                      $" ({h.MemTotalMb - h.MemAvailMb}/{h.MemTotalMb} MB)");

        if (h.DiskUsedPct is { } dp)
            sb.Append($"\n{(dp >= 85 ? "⚠️" : "💾")} Disk {dp:0.0}% used" +
                      $" ({h.DiskFreeMb / 1024.0:0.0} GB free)");

        if (h.DbSizeKb is { } db)
            sb.Append($"\n🗄 DB {db / 1024.0:0.0} MB");

        if (h.HostUptime is { } hu) sb.Append($"\n🖥 Host up {Dur(hu)}");
        sb.Append($"\n🚀 App up {Dur(h.AppUptime)}");

        if (h.Throttled)
            sb.Append("\n\n⚠️ <b>Throttling detected</b> — under-voltage or overheating. Check the PSU.");

        return sb.ToString();
    }

    private static string Dur(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h"
      : t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m"
      : $"{t.Minutes}m";
}
