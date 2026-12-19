using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.ProfanityFilter.Controllers;

/// <summary>
/// Serves the user-facing settings page. Jellyfin's built-in plugin pages are
/// admin-only, so users open this page directly at /web/ProfanityFilterSettings.
/// </summary>
[Route("web")]
[ApiController]
public sealed class UserSettingsPageController : ControllerBase
{
    /// <summary>
    /// Returns the user settings page.
    /// </summary>
    [HttpGet("ProfanityFilterSettings")]
    [Authorize]
    public ActionResult GetPage()
    {
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(
            "Jellyfin.Plugin.ProfanityFilter.Configuration.userSettingsPage.html");
        if (stream is null)
        {
            return NotFound();
        }

        return File(stream, "text/html");
    }
}
