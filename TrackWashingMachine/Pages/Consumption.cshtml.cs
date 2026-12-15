using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TrackWashingMachine.Data;
using TrackWashingMachine.Models;

namespace TrackWashingMachine.Pages;

[Authorize]
public class ConsumptionModel : PageModel
{
    private readonly ConsumptionRepository _repo;
    private readonly TariffRepository _tariffs;

    public List<ConsumptionRecord> Records { get; private set; } = [];
    public double TotalKwh   { get; private set; }
    public double TotalHours { get; private set; }
    /// <summary>Energy cost of these cycles at the tariff on each cycle's day (no fixed charge).</summary>
    public double EnergyCost { get; private set; }
    public bool ShowAll { get; private set; }
    public bool IsAdmin { get; private set; }

    public ConsumptionModel(ConsumptionRepository repo, TariffRepository tariffs)
    {
        _repo = repo;
        _tariffs = tariffs;
    }

    public async Task OnGetAsync(bool all = false)
    {
        IsAdmin = User.IsInRole("Admin");
        ShowAll = IsAdmin && all;

        Records = ShowAll
            ? await _repo.GetAllAsync()
            : await _repo.GetByUserAsync(GetUserId());

        TotalKwh = Records
            .Where(r => r.EnergyUsedKWh.HasValue)
            .Sum(r => r.EnergyUsedKWh!.Value);

        TotalHours = Records
            .Where(r => r.Duration.HasValue)
            .Sum(r => r.Duration!.Value.TotalHours);

        if (IsAdmin)
        {
            var tariffs = await _tariffs.GetAllAsync();
            EnergyCost = Records
                .Where(r => r.EnergyUsedKWh > 0)
                .Sum(r => r.EnergyUsedKWh!.Value *
                    (ElectricityCosts.On(tariffs, DateOnly.FromDateTime(r.StartTime.ToUniversalTime()))?.PricePerKwh ?? 0));
        }
    }

    private int GetUserId() =>
        int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
}
