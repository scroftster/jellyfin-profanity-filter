using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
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
/// Detects profanity using the user's word list, or the optional AI companion.
/// </summary>
public sealed class ProfanityDetector
{
    /// <summary>
    /// Checks text for profanity.
    /// </summary>
    /// <param name="text">The text to check.</param>
    /// <param name="configuration">Server configuration.</param>
    /// <param name="customWords">The user's words, one per line or comma separated.</param>
    /// <param name="httpClient">HTTP client used for the optional AI companion.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The detection result.</returns>
    public async Task<DetectionResult> DetectAsync(
        string text,
        PluginConfiguration configuration,
        string customWords,
        HttpClient httpClient,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new DetectionResult(false, 0F, Array.Empty<string>(), "local");
        }

        if (configuration.AiEnabled && !string.IsNullOrWhiteSpace(configuration.AiServiceUrl))
        {
            var remote = await TryRemoteAsync(text, configuration, httpClient, cancellationToken)
                .ConfigureAwait(false);
            if (remote is not null)
            {
                return remote;
            }

            if (!configuration.FallbackToLocal)
            {
                return new DetectionResult(false, 0F, Array.Empty<string>(), "ai-service-unavailable");
            }
        }

        return DetectLocal(text, customWords, configuration.ConfidenceThreshold);
    }

    /// <summary>
    /// Builds the regex patterns for a user's word list.
    /// </summary>
    /// <param name="customWords">The user's words.</param>
    /// <returns>The patterns.</returns>
    public static IReadOnlyList<string> BuildPatterns(string? customWords)
    {
        if (string.IsNullOrWhiteSpace(customWords))
        {
            return Array.Empty<string>();
        }

        var parts = customWords.Split(
            new[] { '\n', '\r', ',' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        return parts
            .Where(part => part.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Builds a case-insensitive regex that matches any of the supplied words,
    /// including obfuscations such as f#ck and a$$hole.
    /// </summary>
    /// <param name="words">The words to match.</param>
    /// <returns>The compiled regex, or null when no words are configured.</returns>
    public static Regex? BuildMatcher(IEnumerable<string> words)
    {
        var alternatives = words
            .Select(word => EscapeVariations(word.ToLowerInvariant()))
            .Where(pattern => pattern.Length > 0)
            .ToArray();

        if (alternatives.Length == 0)
        {
            return null;
        }

        return new Regex(
            @"(?<!\w)(?:" + string.Join('|', alternatives) + @")(?!\w)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }

    private static string EscapeVariations(string word)
    {
        var builder = new StringBuilder();
        foreach (var character in word)
        {
            switch (character)
            {
                case '*':
                case '#':
                case '$':
                case '_':
                    builder.Append("[*#_$]");
                    break;
                case ' ':
                    builder.Append(@"\s+");
                    break;
                default:
                    builder.Append(Regex.Escape(character.ToString()));
                    break;
            }
        }

        return builder.ToString();
    }

    private static DetectionResult DetectLocal(string text, string customWords, float threshold)
    {
        var matcher = BuildMatcher(BuildPatterns(customWords));
        if (matcher is null)
        {
            return new DetectionResult(false, 0F, Array.Empty<string>(), "local");
        }

        var detected = matcher.Matches(text)
            .Select(match => match.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (detected.Length == 0)
        {
            return new DetectionResult(false, 0F, Array.Empty<string>(), "local");
        }

        var confidence = Math.Min(1F, 0.9F + (detected.Length - 1) * 0.05F);
        return new DetectionResult(confidence >= threshold, confidence, detected, "local");
    }

    private static async Task<DetectionResult?> TryRemoteAsync(
        string text,
        PluginConfiguration configuration,
        HttpClient httpClient,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, configuration.AiTimeoutSeconds)));

            var baseUrl = configuration.AiServiceUrl.TrimEnd('/');
            using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/api/filter");
            request.Content = JsonContent.Create(new
            {
                text,
                confidenceThreshold = configuration.ConfidenceThreshold,
                model = configuration.AiModel
            });

            if (!string.IsNullOrWhiteSpace(configuration.AiApiKey))
            {
                request.Headers.TryAddWithoutValidation("X-Api-Key", configuration.AiApiKey);
            }

            using var response = await httpClient.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var document = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false),
                    cancellationToken: timeout.Token)
                .ConfigureAwait(false);

            var root = document.RootElement;
            if (!root.TryGetProperty("isProfane", out var profaneElement))
            {
                return null;
            }

            var isProfane = profaneElement.GetBoolean();
            var confidence = root.TryGetProperty("confidence", out var c) && c.TryGetSingle(out var value)
                ? value
                : 0F;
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
