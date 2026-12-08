using System.Text.Json;
using System.Threading.Channels;
using TrackWashingMachine.Data;

namespace TrackWashingMachine.Services;

/// <summary>
/// Saves every way a cycle can end to the CycleEndLog table, and prunes rows older than
/// 30 days. Events arrive on the monitor's poll thread, so they are queued here and written
/// by this service's own loop; a slow disk never stalls a cycle.
/// </summary>
public sealed class CycleEndLogger : BackgroundService
{
    /// <summary>Machine events that end a cycle or a claim.</summary>
    public static readonly IReadOnlySet<string> EndEvents = new HashSet<string>
    {
        "cycle_ended",              // finished: end delay, deep-off or anti-crease (see Detail)
        "cycle_force_ended",        // ran past the 4 h cap
        "cycle_aborted_plug_off",   // plug switched off mid-cycle
        "cycle_ended_unreachable",  // plug unreachable for 10 min
        "cycle_stopped",            // stopped by an admin
        "claim_expired",            // Start pressed, machine never started: no charge
        "idle_auto_off"             // plug switched off while idle (only logged with a user)
    };

    private static readonly TimeSpan PruneEvery = TimeSpan.FromHours(6);

    private readonly MachineEventLog _events;
    private readonly CycleEndLogRepository _repo;
    private readonly ILogger<CycleEndLogger> _log;

    private readonly Channel<(DateTime At, string Type, string Machine, JsonElement Payload)> _queue =
        Channel.CreateBounded<(DateTime, string, string, JsonElement)>(
            new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropOldest });

    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    public CycleEndLogger(MachineEventLog events, SqliteDb db, ILogger<CycleEndLogger> log)
    {
        _events = events;
        _repo   = new CycleEndLogRepository(db);
        _log    = log;
        // Subscribe at construction, not in ExecuteAsync: the monitors start first and can
        // end a restored cycle on their first poll.
        _events.EventWritten += OnMachineEvent;
    }

    internal void OnMachineEvent(string eventType, string machine, JsonElement payload)
    {
        if (!EndEvents.Contains(eventType)) return;
        // Idle shutoff with nobody claiming is housekeeping, not the end of anyone's cycle.
        if (eventType == "idle_auto_off"
            && !(payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("user_id", out _)))
            return;
        _queue.Writer.TryWrite((UtcNow(), eventType, machine, payload.Clone()));
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var nextPrune = DateTime.MinValue;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (UtcNow() >= nextPrune)
                {
                    await PruneAsync();
                    nextPrune = UtcNow() + PruneEvery;
                }

                // Wake for the next event or the next prune, whichever comes first.
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(PruneEvery);
                try
                {
                    if (await _queue.Reader.WaitToReadAsync(wait.Token))
                        await DrainAsync();
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) { /* shutting down */ }
        finally
        {
            _events.EventWritten -= OnMachineEvent;
            await DrainAsync();   // keep what was already queued
        }
    }

    internal async Task DrainAsync()
    {
        while (_queue.Reader.TryRead(out var e))
        {
            try   { await _repo.AddAsync(e.At, e.Type, e.Machine, e.Payload); }
            catch (Exception ex) { _log.LogWarning(ex, "Could not save {Type} for {Machine} to the end-of-cycle log", e.Type, e.Machine); }
        }
    }

    internal async Task PruneAsync()
    {
        try
        {
            var removed = await _repo.PruneAsync(UtcNow().AddDays(-CycleEndLogRepository.RetentionDays));
            if (removed > 0)
                _log.LogInformation("End-of-cycle log: pruned {N} entries older than {Days} days",
                                    removed, CycleEndLogRepository.RetentionDays);
        }
        catch (Exception ex) { _log.LogWarning(ex, "End-of-cycle log prune failed"); }
    }
}
