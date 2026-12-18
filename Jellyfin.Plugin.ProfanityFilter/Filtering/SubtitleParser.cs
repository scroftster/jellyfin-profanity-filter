using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.ProfanityFilter.Filtering;

/// <summary>
/// Parses SRT and WebVTT subtitle files into timed cues.
/// </summary>
public static partial class SubtitleParser
{
    [GeneratedRegex(@"(\d{1,2}:\d{2}:\d{2}[,.]\d{1,3})\s*-->\s*(\d{1,2}:\d{2}:\d{2}[,.]\d{1,3})")]
    private static partial Regex TimingRegex();

    /// <summary>
    /// Parses an SRT or VTT file from disk.
    /// </summary>
    /// <param name="path">The subtitle file path.</param>
    /// <returns>The parsed cues.</returns>
    public static IReadOnlyList<SubtitleCue> ParseFile(string path)
    {
        if (!File.Exists(path))
        {
            return Array.Empty<SubtitleCue>();
        }

        return Parse(File.ReadAllText(path));
    }

    /// <summary>
    /// Parses SRT or VTT content.
    /// </summary>
    /// <param name="content">The subtitle content.</param>
    /// <returns>The parsed cues.</returns>
    public static IReadOnlyList<SubtitleCue> Parse(string content)
    {
        var cues = new List<SubtitleCue>();
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        for (var i = 0; i < lines.Length; i++)
        {
            var match = TimingRegex().Match(lines[i]);
            if (!match.Success)
            {
                continue;
            }

            if (!TryParseTime(match.Groups[1].Value, out var start)
                || !TryParseTime(match.Groups[2].Value, out var end))
            {
                continue;
            }

            var textLines = new List<string>();
            for (var j = i + 1; j < lines.Length && !string.IsNullOrWhiteSpace(lines[j]); j++)
            {
                var line = StripTags(lines[j]).Trim();
                if (line.Length > 0 && !char.IsDigit(line[0]) && !line.Contains("-->", StringComparison.Ordinal))
                {
                    textLines.Add(line);
                }
            }

            if (textLines.Count > 0)
            {
                cues.Add(new SubtitleCue(start, end, string.Join(' ', textLines)));
            }
        }

        return cues;
    }

    private static string StripTags(string value)
    {
        return Regex.Replace(value, "<[^>]+>", string.Empty);
    }

    private static bool TryParseTime(string value, out TimeSpan result)
    {
        var normalized = value.Replace(',', '.');
        return TimeSpan.TryParseExact(
            normalized,
            new[] { @"hh\:mm\:ss\.fff", @"hh\:mm\:ss\.ff", @"hh\:mm\:ss\.f" },
            CultureInfo.InvariantCulture,
            out result);
    }
}
