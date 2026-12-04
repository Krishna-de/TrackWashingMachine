namespace TrackWashingMachine.Services;

public interface ITapoService
{
    Task TurnOnAsync();
    Task TurnOffAsync();
    Task<double> GetCurrentPowerAsync();                          // Watts — live
    Task<double?> TryGetCurrentPowerAsync();                      // null = plug unreachable
    Task<double> GetTotalEnergyAsync();                          // kWh — today's cumulative counter
    Task<double> GetMonthEnergyAsync();                          // kWh — current calendar month total from device
    //Task<double> GetEnergyDataAsync(DateTime start, DateTime end); // kWh — exact window via device API
    Task<bool?> TryIsOnAsync();                                   // relay state; null = plug unreachable
}
