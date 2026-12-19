using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ProfanityFilter.Configuration;

/// <summary>
/// Stores per-user settings under Jellyfin's plugin configuration directory.
/// </summary>
public sealed class UserSettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _baseDirectory;
    private readonly ILogger<UserSettingsStore> _logger;
    private readonly object _sync = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="UserSettingsStore"/> class.
    /// </summary>
    /// <param name="applicationPaths">Jellyfin application paths.</param>
    /// <param name="logger">Logger.</param>
    public UserSettingsStore(IApplicationPaths applicationPaths, ILogger<UserSettingsStore> logger)
    {
        _baseDirectory = Path.Combine(
            applicationPaths.PluginsPath,
            "configurations",
            "Jellyfin.Plugin.ProfanityFilter");
        Directory.CreateDirectory(_baseDirectory);
        _logger = logger;
    }

    /// <summary>
    /// Gets a user's settings, creating them from defaults on first use.
    /// </summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <returns>The user's settings.</returns>
    public UserSettings Get(Guid userId)
    {
        lock (_sync)
        {
            var path = GetPath(userId);
            if (File.Exists(path))
            {
                try
                {
                    var settings = JsonSerializer.Deserialize<UserSettings>(
                        File.ReadAllText(path),
                        SerializerOptions);
                    if (settings is not null)
                    {
                        return settings;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not read profanity filter settings for {UserId}; using defaults", userId);
                }
            }

            var defaults = new UserSettings();
            Save(userId, defaults);
            return defaults;
        }
    }

    /// <summary>
    /// Saves a user's settings.
    /// </summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <param name="settings">The settings to save.</param>
    public void Save(Guid userId, UserSettings settings)
    {
        lock (_sync)
        {
            var path = GetPath(userId);
            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            File.WriteAllText(path, JsonSerializer.Serialize(settings, SerializerOptions));
        }
    }

    /// <summary>
    /// Resets a user's settings to defaults.
    /// </summary>
    /// <param name="userId">The Jellyfin user id.</param>
    /// <returns>The new default settings.</returns>
    public UserSettings Reset(Guid userId)
    {
        var settings = new UserSettings();
        Save(userId, settings);
        return settings;
    }

    private string GetPath(Guid userId)
    {
        return Path.Combine(_baseDirectory, userId.ToString("N"), "settings.json");
    }
}
