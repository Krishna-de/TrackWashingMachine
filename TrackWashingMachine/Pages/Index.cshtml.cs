using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace TrackWashingMachine.Pages;

[Authorize]
public class IndexModel : PageModel
{
    public bool IsAdmin => User.IsInRole("Admin");

    public void OnGet() { }
}
