using System;

namespace Jellyfin.Plugin.ProfanityFilter.Configuration;

/// <summary>
/// Resolves the word list that applies to a user. A non-empty personal list
/// overrides the server-wide default list; an empty personal list inherits it.
/// </summary>
public static class WordListResolver
{
    /// <summary>
    /// Gets the effective word list for the given user settings.
    /// </summary>
    public static string For(UserSettings settings, PluginConfiguration? serverConfiguration = null)
    {
        if (!IsUsingServerDefaults(settings))
        {
            return settings.CustomWords;
        }

        return ServerDefaults(serverConfiguration);
    }

    /// <summary>
    /// Gets a value indicating whether the user inherits the server-wide word list.
    /// Users created by earlier versions had the built-in list copied into their
    /// personal settings; those are treated as inheriting the server list so admin
    /// changes take effect for them.
    /// </summary>
    public static bool IsUsingServerDefaults(UserSettings settings)
    {
        return string.IsNullOrWhiteSpace(settings.CustomWords)
            || string.Equals(
                settings.CustomWords.Trim(),
                UserSettings.DefaultWords.Trim(),
                StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gets the server-wide default word list.
    /// </summary>
    public static string ServerDefaults(PluginConfiguration? serverConfiguration = null)
    {
        var configuration = serverConfiguration ?? Plugin.Instance?.Configuration;
        return !string.IsNullOrWhiteSpace(configuration?.DefaultWords)
            ? configuration.DefaultWords
            : UserSettings.DefaultWords;
    }
}
