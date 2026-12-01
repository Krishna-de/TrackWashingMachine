using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace TrackWashingMachine.Services;

/// <summary>
/// Turns machine events into Telegram messages for the admin chat.
///
/// Subscribes to <see cref="MachineEventLog.EventWritten"/>, which fires on the monitor's
/// poll thread. Formatting happens inline but the HTTP send is queued and drained by this
/// service's own loop, so a slow or hanging Telegram API call can never stall a cycle.
/// </summary>
public sealed class TelegramNotifier : BackgroundService
{
    private readonly MachineEventLog _events;
    private readonly TelegramClient _client;
    private readonly TelegramOptions _opts;
    private readonly ILogger<TelegramNotifier> _log;

    // Bounded: if Telegram is down we drop the oldest rather than growing without limit.
    private readonly Channel<string> _queue = Channel.CreateBounded<string>(
        new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.DropOldest });

    public TelegramNotifier(
        MachineEventLog events,
        TelegramClient client,
        IOptions<TelegramOptions> opts,
        ILogger<TelegramNotifier> log)
    {
        _events = events;
        _client = client;
        _opts   = opts.Value;
        _log    = log;
    }

    public void Enqueue(string html) => _queue.Writer.TryWrite(html);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!_opts.IsConfigured)
        {
            _log.LogInformation("Telegram disabled or unconfigured — notifier idle");
            return;
        }

        _events.EventWritten += OnMachineEvent;
        _log.LogInformation("Telegram notifier active");

        if (_opts.NotifyStartup)
        {
            var ver = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "?";
            Enqueue($"🔄 <b>Laundry Tracker started</b>\nVersion {TelegramClient.Esc(ver)}");
        }

        try
        {
            await foreach (var msg in _queue.Reader.ReadAllAsync(ct))
                await _client.SendToAdminAsync(msg, ct);
        }
        catch (OperationCanceledException) { /* shutting down */ }
        finally
        {
            _events.EventWritten -= OnMachineEvent;
        }
    }

    private void OnMachineEvent(string eventType, string machine, JsonElement p)
    {
        var html = Format(eventType, machine, p);
        if (html is not null) Enqueue(html);
    }

    private string? Format(string eventType, string machine, JsonElement p)
    {
        var m = TelegramClient.Esc(machine);
        var user = TelegramClient.Esc(Str(p, "username") ?? "unknown");

        switch (eventType)
        {
            case "cycle_claimed" when _opts.NotifyCycleClaimed:
                return $"🧺 <b>{m} claimed</b>\n👤 {user}";

            case "cycle_started" when _opts.NotifyCycleStarted:
                var startW = Num(p, "power_w");
                return $"🌀 <b>{m} started</b>\n👤 {user}"
                     + (startW is not null ? $"\n⚡ {startW:0} W" : "");

            case "cycle_ended" when _opts.NotifyCycleEnded:
            {
                var sb = new StringBuilder($"✅ <b>{m} finished</b>\n👤 {user}");
                if (Num(p, "duration_min") is { } mins) sb.Append($"\n⏱ {Duration(mins)}");
                if (Num(p, "energy_kwh")   is { } kwh)  sb.Append($"\n⚡ {kwh:0.000} kWh");
                if (Num(p, "amount_due")   is { } due)
                    sb.Append(Bool(p, "billable") == false
                        ? "\n💶 free (under 5 min)"
                        : $"\n💶 €{due:0.00}");
                return sb.ToString();
            }

            case "cycle_aborted_plug_off" when _opts.NotifyAnomalies:
                return $"⚠️ <b>{m} plug cut mid-cycle</b>\n👤 {user}\nCycle abandoned — check the plug.";

            case "cycle_force_ended" when _opts.NotifyAnomalies:
                return $"⚠️ <b>{m} force-ended</b>\n👤 {user}\nRan past the stale-cycle cap and was closed automatically.";

            case "idle_auto_off" when _opts.NotifyAnomalies:
                return $"💤 <b>{m} idle</b>\nNo load detected — plug switched off.";

            default:
                return null;   // plug_on/plug_off and anything disabled: too chatty
        }
    }

    // ── JsonElement readers: tolerate a missing or wrongly-typed field ──

    private static string? Str(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object
        && p.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    private static double? Num(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object
        && p.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.Number
        && v.TryGetDouble(out var d) ? d : null;

    private static bool? Bool(JsonElement p, string name) =>
        p.ValueKind == JsonValueKind.Object
        && p.TryGetProperty(name, out var v)
        && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean() : null;

    private static string Duration(double minutes)
    {
        var t = TimeSpan.FromMinutes(minutes);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m" : $"{t.Minutes}m";
    }
}
