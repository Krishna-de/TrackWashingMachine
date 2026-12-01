namespace TrackWashingMachine.Models;

public class MonthlyEnergyTotal
{
    public string Month       { get; set; } = "";   // "yyyy-MM"
    public string MachineType { get; set; } = "";
    public int    Cycles      { get; set; }
    public double DbKwh       { get; set; }         // sum from ConsumptionRecords
}

public class MachineStats
{
    public string MachineType { get; set; } = "";
    public int    TotalCycles { get; set; }
    public double AvgSeconds  { get; set; }   // all-time avg cycle duration
    public int    MonthCycles { get; set; }
    public double MonthHours  { get; set; }
}

public class ConsumptionRecord
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Username { get; set; } = "";
    public string MachineType { get; set; } = "Washer";   // "Washer" | "Dryer"
    public DateTime StartTime { get; set; }
    public DateTime? EndTime { get; set; }
    public double? EnergyUsedKWh { get; set; }
    public bool EnergyMerged { get; set; }

    public TimeSpan? Duration => EndTime.HasValue ? EndTime.Value - StartTime : null;
}
