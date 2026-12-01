using System.Collections.Concurrent;
using System.Text.Json;

namespace TrackWashingMachine.Services;

/// <summary>
/// Writes structured JSON-Lines event entries to Logs/machine-events-yyyy-MM-dd.jsonl.
/// Each line is a self-contained JSON object consumable by an AI/ML pipeline.
///
/// Event types:
///   plug_on / plug_off          — plug power state changed
///   cycle_claimed               — user pressed Start (plug not yet drawing power)
///   cycle_started               — power crossed start threshold
///   power_sample                — periodic reading while cycle is active
///   cycle_ended                 — normal end (low-power timeout)
///   cycle_force_ended           — stale guard (>4 h) triggered
///   cycle_aborted_plug_off      — plug turned off externally mid-cycle
///   idle_auto_off               — idle shutoff after 10 min below 3 W
/// </summary>
public sealed class MachineEventLog
{
    private static readonly string LogDir =
        Path.Combine(AppContext.BaseDirectory, "Logs");

    private static readonly JsonSerializerOptions _opts = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    // ConcurrentDictionary — Washer and Dryer monitors call this from separate threads
    private readonly ConcurrentDictionary<string, bool> _lastPlugState = new();

    /// <summary>
    /// Raised after each event is persisted, carrying the payload as a JsonElement so
    /// subscribers read fields without reflecting over the anonymous type. Fired on the
    /// monitor's thread: handlers must not block or throw (exceptions are swallowed here,
    /// but slow handlers stall the poll loop — hand off to a queue instead).
    /// </summary>
    public event Action<string, string, JsonElement>? EventWritten;

    public void Write(string eventType, string machine, object payload)
    {
        try
        {
            // Wrap payload + metadata into a flat envelope
            var envelope = new MachineEventEnvelope
            {
                Timestamp = DateTime.UtcNow.ToString("o"),
                EventType = eventType,
                Machine   = machine,
                Payload   = payload
            };

            var line = JsonSerializer.Serialize(envelope, _opts);
            var path = Path.Combine(LogDir, $"machine-events-{DateTime.UtcNow:yyyy-MM-dd}.jsonl");
            Directory.CreateDirectory(LogDir);
            File.AppendAllText(path, line + Environment.NewLine);
        }
        catch { /* logging must never crash the monitor */ }

        // Notify subscribers separately: a failed disk write must not suppress the
        // notification, and a broken subscriber must not lose the log line.
        try
        {
            if (EventWritten is { } handler)
                handler(eventType, machine, JsonSerializer.SerializeToElement(payload, _opts));
        }
        catch { /* a subscriber must never crash the monitor */ }
    }

    /// <summary>Call every poll tick. Emits plug_on/plug_off only on state change.</summary>
    public void TrackPlugState(string machine, bool plugOn, double powerW)
    {
        // TryGetValue + indexer on ConcurrentDictionary are individually thread-safe.
        // A tiny race between the two is harmless — worst case: one duplicate event.
        if (_lastPlugState.TryGetValue(machine, out var last) && last == plugOn)
            return;

        _lastPlugState[machine] = plugOn;
        Write(plugOn ? "plug_on" : "plug_off", machine, new { power_w = Math.Round(powerW, 2) });
    }
}

file sealed class MachineEventEnvelope
{
    public required string Timestamp { get; init; }
    public required string EventType { get; init; }
    public required string Machine   { get; init; }
    public required object Payload   { get; init; }
}
