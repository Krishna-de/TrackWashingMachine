namespace TrackWashingMachine.Models;

/// <summary>A tenant's complaint about one cycle, resolved by the admin over Telegram.</summary>
public class CycleReport
{
    public int    Id        { get; set; }
    public int    RecordId  { get; set; }
    public int    UserId    { get; set; }
    public string Comment   { get; set; } = "";
    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// Lifecycle: "open" (filed, untouched) → "resolving" (admin has picked it up)
    /// → one of "resolved" (cycle adjusted), "deleted" (cycle removed entirely)
    /// or "rejected" (dismissed, no change).
    /// A cycle cannot be re-reported while its report is open or resolving.
    /// </summary>
    public string Status { get; set; } = "open";

    /// <summary>What the admin did, e.g. "Cycle deleted" or "Cut 15 min".</summary>
    public string? Resolution { get; set; }
    public DateTime? ResolvedAt { get; set; }

    // Joined for display. Username is whoever filed the report; OwnerUsername is whoever
    // ran the cycle and therefore whose bill changes. Usually the same, but an admin can
    // report any cycle, so the two must not be conflated.
    public string Username    { get; set; } = "";
    public string Apartment   { get; set; } = "";
    public string OwnerUsername  { get; set; } = "";
    public string OwnerApartment { get; set; } = "";
    public string MachineType { get; set; } = "";
    /// <summary>Null once the cycle has been deleted — never a default DateTime sentinel,
    /// which would surface in the UI as "01 Jan 0001".</summary>
    public DateTime? StartTime { get; set; }
    public DateTime? EndTime  { get; set; }
    public double? EnergyUsedKWh { get; set; }

    /// <summary>Still in flight — the admin can still act on it.</summary>
    public bool IsOpen => Status is "open" or "resolving";
    /// <summary>Finished, one way or the other.</summary>
    public bool IsClosed => !IsOpen;
    public TimeSpan? Duration =>
        EndTime.HasValue && StartTime.HasValue ? EndTime.Value - StartTime.Value : null;
}
