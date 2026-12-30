using System;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.ProfanityFilter.Configuration;

namespace Jellyfin.Plugin.ProfanityFilter.Filtering;

/// <summary>
/// Applies a user's subtitle filtering choice to text subtitle streams.
/// </summary>
public static class SubtitleFilter
{
    /// <summary>
    /// Returns true when the output format is a text format this plugin can rewrite.
    /// </summary>
    /// <param name="outputFormat">The subtitle output format.</param>
    /// <returns>True when the stream can be filtered.</returns>
    public static bool IsTextFormat(string? outputFormat)
    {
        if (string.IsNullOrWhiteSpace(outputFormat))
        {
            return false;
        }

        return outputFormat.Trim().ToLowerInvariant() is
            "srt" or "subrip" or "vtt" or "webvtt" or "ass" or "ssa";
    }

    /// <summary>
    /// Applies obfuscation or removal to subtitle text.
    /// </summary>
    /// <param name="content">The subtitle content.</param>
    /// <param name="settings">The current user's settings.</param>
    /// <param name="words">The effective word list (server defaults or personal override).</param>
    /// <returns>The filtered content.</returns>
    public static string Apply(string content, UserSettings settings, string words)
    {
        if (settings.SubtitleFilterState == SubtitleFilterState.Off)
        {
            return content;
        }

        var matcher = ProfanityDetector.BuildMatcher(ProfanityDetector.BuildPatterns(words));
        if (matcher is null)
        {
            return content;
        }

        if (settings.SubtitleFilterState == SubtitleFilterState.Obfuscate)
        {
            return matcher.Replace(content, match => MaskPreservingSpaces(match.Value));
        }

        var removed = matcher.Replace(content, string.Empty);
        removed = Regex.Replace(removed, @"[ \t]{2,}", " ");
        removed = Regex.Replace(removed, @"[ \t]+([,.!?;:])", "$1");
        return Regex.Replace(removed, @"([,.!?;:])(?=\S)", "$1 ");
    }

    private static string MaskPreservingSpaces(string value)
    {
        var chars = value.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (!char.IsWhiteSpace(chars[i]))
            {
                chars[i] = '*';
            }
        }

        return new string(chars);
    }
}
