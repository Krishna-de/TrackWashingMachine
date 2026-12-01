using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace TrackWashingMachine.Pages.Admin;

[Authorize(Policy = "AdminOnly")]
public class BillingModel : PageModel
{
    public string Month { get; private set; } = DateTime.Now.ToString("yyyy-MM");

    public void OnGet(string? month)
    {
        if (!string.IsNullOrWhiteSpace(month))
            Month = month;
    }
}
