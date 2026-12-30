using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ProfanityFilter.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ProfanityFilter.Filtering;

/// <summary>
/// Locates, parses and caches subtitle cue windows for an item, and decides which
/// cues are profane for a given user's word list and AI configuration.
/// Shared by the remote-command worker and the stream-level audio filter.
/// </summary>
public sealed class CueProvider
{
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly ILogger<CueProvider> _logger;
    private readonly ProfanityDetector _detector = new();
    private readonly Dictionary<Guid, CueCache> _cues = new();
    private readonly Dictionary<Guid, DateTime> _lastPathChecks = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="CueProvider"/> class.
    /// </summary>
    public CueProvider(
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSourceManager,
        ILogger<CueProvider> logger)
    {
        _libraryManager = libraryManager;
        _mediaSourceManager = mediaSourceManager;
        _logger = logger;
    }

    /// <summary>
    /// Returns profane cues that overlap the requested time window.
    /// </summary>
    public async Task<IReadOnlyList<SubtitleCue>> GetProfaneCuesAsync(
        Guid itemId,
        long fromTicks,
        long toTicks,
        PluginConfiguration configuration,
        string customWords,
        HttpClient httpClient,
        CancellationToken cancellationToken)
    {
        var cache = GetCueCache(itemId);
        var matches = new List<SubtitleCue>();

        foreach (var cue in cache.Cues)
        {
            if (cue.EndTicks <= fromTicks || cue.StartTicks >= toTicks)
            {
                continue;
            }

            var detection = await cache.GetDetectionAsync(
                    cue.Text,
                    configuration,
                    customWords,
                    _detector,
                    httpClient,
                    cancellationToken)
                .ConfigureAwait(false);

            if (detection.IsProfane)
            {
                matches.Add(cue);
            }
        }

        return matches;
    }

    /// <summary>
    /// Returns all cached cues for an item.
    /// </summary>
    public IReadOnlyList<SubtitleCue> GetCues(Guid itemId) => GetCueCache(itemId).Cues;

    private CueCache GetCueCache(Guid itemId)
    {
        lock (_cues)
        {
            if (_cues.TryGetValue(itemId, out var cache))
            {
                var now = DateTime.UtcNow;
                // Re-check periodically when no text subtitles were found (they may be
                // downloaded later) or when the underlying subtitle file has changed.
                var needsCheck = cache.Cues.Count == 0
                    || (cache.Path is not null
                        && (!File.Exists(cache.Path)
                            || File.GetLastWriteTimeUtc(cache.Path) != cache.FileLastWriteUtc));

                if (!needsCheck
                    || _lastPathChecks.TryGetValue(itemId, out var lastCheck)
                        && now - lastCheck < TimeSpan.FromSeconds(5))
                {
                    return cache;
                }

                _lastPathChecks[itemId] = now;
            }

            var path = FindSubtitlePath(itemId);
            var cues = path is null ? Array.Empty<SubtitleCue>() : SubtitleParser.ParseFile(path);
            var stamp = path is not null && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;

            // Ignore a negative re-check that found nothing if we already have cues.
            if (cache is not null && cues.Count == 0 && cache.Cues.Count > 0
                && cache.Path is not null && File.Exists(cache.Path))
            {
                return cache;
            }

            cache = new CueCache(path, stamp, cues);
            _cues[itemId] = cache;
            return cache;
        }
    }

    private string? FindSubtitlePath(Guid itemId)
    {
        try
        {
            var item = _libraryManager.GetItemById(itemId);
            var mediaItem = item?.Path;
            var streams = _mediaSourceManager.GetMediaStreams(itemId);

            var stream = streams.FirstOrDefault(s =>
                s.Type == MediaStreamType.Subtitle
                && s.IsTextSubtitleStream
                && !string.IsNullOrEmpty(s.Path)
                && (s.Path.EndsWith(".srt", StringComparison.OrdinalIgnoreCase)
                    || s.Path.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase))
                && File.Exists(s.Path));

            if (stream is not null)
            {
                return stream.Path;
            }

            if (!string.IsNullOrEmpty(mediaItem))
            {
                var directory = Path.GetDirectoryName(mediaItem);
                if (!string.IsNullOrEmpty(directory))
                {
                    var sibling = Directory.EnumerateFiles(directory)
                        .FirstOrDefault(f =>
                            f.StartsWith(Path.GetFileNameWithoutExtension(mediaItem), StringComparison.OrdinalIgnoreCase)
                            && (f.EndsWith(".srt", StringComparison.OrdinalIgnoreCase)
                                || f.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase)));
                    if (sibling is not null)
                    {
                        return sibling;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Unable to locate subtitles for item {ItemId}", itemId);
        }

        return null;
    }

    private sealed class CueCache
    {
        private readonly Dictionary<string, DetectionResult> _detections = new(StringComparer.Ordinal);

        public CueCache(string? path, DateTime fileLastWriteUtc, IReadOnlyList<SubtitleCue> cues)
        {
            Path = path;
            FileLastWriteUtc = fileLastWriteUtc;
            Cues = cues;
        }

        public string? Path { get; }

        public DateTime FileLastWriteUtc { get; }

        public IReadOnlyList<SubtitleCue> Cues { get; }

        public async Task<DetectionResult> GetDetectionAsync(
            string text,
            PluginConfiguration configuration,
            string customWords,
            ProfanityDetector detector,
            HttpClient httpClient,
            CancellationToken cancellationToken)
        {
            var key = string.Join(
                '\u001f',
                text,
                configuration.ConfidenceThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture),
                configuration.AiEnabled,
                configuration.AiServiceUrl,
                configuration.AiApiKey,
                configuration.AiModel,
                customWords);

            lock (_detections)
            {
                if (_detections.TryGetValue(key, out var cached))
                {
                    return cached;
                }
            }

            var result = await detector.DetectAsync(text, configuration, customWords, httpClient, cancellationToken)
                .ConfigureAwait(false);

            lock (_detections)
            {
                _detections[key] = result;
            }

            return result;
        }
    }
}
