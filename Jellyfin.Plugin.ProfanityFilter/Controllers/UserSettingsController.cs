using System;
using Jellyfin.Plugin.ProfanityFilter.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.ProfanityFilter.Controllers;

/// <summary>
/// User-scoped profanity filter settings API.
/// </summary>
[Route("Plugins/ProfanityFilter/UserSettings")]
[ApiController]
public sealed class UserSettingsController : ControllerBase
{
    private readonly UserSettingsStore _store;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserSettingsController"/> class.
    /// </summary>
    /// <param name="store">The per-user settings store.</param>
    public UserSettingsController(UserSettingsStore store)
    {
        _store = store;
    }

    /// <summary>
    /// Gets the current user's settings.
    /// </summary>
    [HttpGet]
    [Authorize]
    public ActionResult<object> Get()
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        return Ok(ToDto(_store.Get(userId)));
    }

    /// <summary>
    /// Saves the current user's settings.
    /// </summary>
    /// <param name="settings">The settings to save.</param>
    [HttpPost]
    [Authorize]
    public ActionResult<object> Save([FromBody] UserSettings? settings)
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        var saved = settings ?? new UserSettings();
        _store.Save(userId, saved);
        return Ok(ToDto(saved));
    }

    /// <summary>
    /// Resets the current user's settings to defaults.
    /// </summary>
    [HttpPost("reset")]
    [Authorize]
    public ActionResult<object> Reset()
    {
        if (!TryGetUserId(out var userId))
        {
            return Unauthorized();
        }

        return Ok(ToDto(_store.Reset(userId)));
    }

    /// <summary>
    /// Gets the available choices and default word list.
    /// </summary>
    [HttpGet("defaults")]
    [Authorize]
    public ActionResult<object> Defaults()
    {
        return Ok(new
        {
            filterStates = Enum.GetNames<ProfanityFilterState>(),
            subtitleStates = Enum.GetNames<SubtitleFilterState>(),
            defaultWords = UserSettings.DefaultWords,
            serverDefaultWords = WordListResolver.ServerDefaults()
        });
    }

    private static object ToDto(UserSettings settings)
    {
        return new
        {
            filterState = (int)settings.FilterState,
            filterStateName = settings.FilterState.ToString(),
            subtitleFilterState = (int)settings.SubtitleFilterState,
            subtitleFilterStateName = settings.SubtitleFilterState.ToString(),
            customWords = settings.CustomWords,
            usingServerDefaults = WordListResolver.IsUsingServerDefaults(settings),
            serverDefaultWords = WordListResolver.ServerDefaults(),
            effectiveWords = WordListResolver.For(settings)
        };
    }

    private bool TryGetUserId(out Guid userId)
    {
        var claim = User.FindFirst("Jellyfin-UserId")?.Value
            ?? User.FindFirst("UserId")?.Value
            ?? User.FindFirst("sub")?.Value;

        return Guid.TryParse(claim, out userId) && userId != Guid.Empty;
    }
}
