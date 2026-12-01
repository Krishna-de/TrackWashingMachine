using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace TrackWashingMachine.Pages;

[Authorize]
public class ProfileModel : PageModel
{
    public string Apartment { get; private set; } = "";

    public void OnGet()
    {
        Apartment = User.FindFirstValue("Apartment") ?? "";
    }
}
