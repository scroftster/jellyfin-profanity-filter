using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ProfanityFilter.Configuration;

namespace Jellyfin.Plugin.ProfanityFilter.Filtering;

/// <summary>
/// The result of checking a piece of text for profanity.
/// </summary>
/// <param name="IsProfane">Whether the text should be filtered.</param>
/// <param name="Confidence">Detection confidence.</param>
/// <param name="DetectedWords">Words that matched.</param>
/// <param name="Source">Where the decision came from.</param>
public sealed record DetectionResult(
    bool IsProfane,
    float Confidence,
    IReadOnlyList<string> DetectedWords,
    string Source);

/// <summary>
/// Detects profanity using the built-in matcher, or an optional external AI service.
/// </summary>
public sealed class ProfanityDetector
{
    private static readonly string[] DefaultPatterns =
    {
        "fuck", "fucking", "f#ck", "f*ck", "f_ck",
        "shit", "sh*t", "s#it",
        "bitch", "bi*tch", "b*tch",
        "asshole", "a$$hole", "a#shole",
        "damn", "d@mn", "d##n", "goddamn", "goddamnit",
        "hell", "h3ll",
        "crap", "cr*p", "c*r@p",
        "bullshit"
    };

    /// <summary>
    /// Checks text for profanity.
    /// </summary>
    /// <param name="text">The text to check.</param>
    /// <param name="configuration">Plugin configuration.</param>
    /// <param name="httpClient">HTTP client used for the optional external service.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The detection result.</returns>
    public async Task<DetectionResult> DetectAsync(
        string text,
        PluginConfiguration configuration,
        HttpClient httpClient,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new DetectionResult(false, 0F, Array.Empty<string>(), "local");
        }

        if (!string.IsNullOrWhiteSpace(configuration.AiServiceUrl))
        {
            var remote = await TryRemoteAsync(text, configuration, httpClient, cancellationToken)
                .ConfigureAwait(false);
            if (remote is not null)
            {
                return remote;
            }
        }

        return DetectLocal(text, configuration);
    }

    private static DetectionResult DetectLocal(string text, PluginConfiguration configuration)
    {
        var words = BuildPatterns(configuration.CustomWords)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var detected = new List<string>();
        foreach (var word in words)
        {
            var escaped = Regex.Escape(word.ToLowerInvariant())
                .Replace(@"\*", "[*#_$]", StringComparison.Ordinal)
                .Replace(@"\#", "[*#_$]", StringComparison.Ordinal)
                .Replace(@"\_", "[*#_$]", StringComparison.Ordinal)
                .Replace(@"\$", "[*#_$]", StringComparison.Ordinal);
            var pattern = @"(?<!\w)" + escaped + @"(?!\w)";
            if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                detected.Add(word);
            }
        }

        var confidence = detected.Count == 0 ? 0F : Math.Min(1F, 0.9F + (detected.Count - 1) * 0.05F);
        return new DetectionResult(
            confidence >= configuration.ConfidenceThreshold,
            confidence,
            detected,
            "local");
    }

    private static IEnumerable<string> BuildPatterns(string? customWords)
    {
        foreach (var pattern in DefaultPatterns)
        {
            yield return pattern;
        }

        if (string.IsNullOrWhiteSpace(customWords))
        {
            yield break;
        }

        var parts = customWords.Split(new[] { '\n', '\r', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            yield return part;
        }
    }

    private static async Task<DetectionResult?> TryRemoteAsync(
        string text,
        PluginConfiguration configuration,
        HttpClient httpClient,
        CancellationToken cancellationToken)
    {
        try
        {
            var baseUrl = configuration.AiServiceUrl.TrimEnd('/');
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));

            using var response = await httpClient.PostAsJsonAsync(
                baseUrl + "/api/filter",
                new { text, confidenceThreshold = configuration.ConfidenceThreshold },
                timeout.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var document = await JsonDocument.ParseAsync(
                await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false),
                cancellationToken: timeout.Token).ConfigureAwait(false);

            var root = document.RootElement;
            var isProfane = root.GetProperty("isProfane").GetBoolean();
            var confidence = root.TryGetProperty("confidence", out var c) ? c.GetSingle() : 0F;
            var detected = root.TryGetProperty("detectedWords", out var words) && words.ValueKind == JsonValueKind.Array
                ? words.EnumerateArray().Select(w => w.GetString() ?? string.Empty).Where(w => w.Length > 0).ToArray()
                : Array.Empty<string>();

            return new DetectionResult(isProfane, confidence, detected, "ai-service");
        }
        catch (Exception)
        {
            return null;
        }
    }
}
