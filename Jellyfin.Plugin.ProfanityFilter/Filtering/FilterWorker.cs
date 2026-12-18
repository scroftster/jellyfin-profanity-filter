using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ProfanityFilter.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ProfanityFilter.Filtering;

/// <summary>
/// Watches active playback sessions and filters profane subtitle cues.
/// </summary>
public sealed class FilterWorker : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly ISessionManager _sessionManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<FilterWorker> _logger;
    private readonly ProfanityDetector _detector = new();
    private readonly Dictionary<string, ActiveFilter> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, CueCache> _cues = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="FilterWorker"/> class.
    /// </summary>
    public FilterWorker(
        ISessionManager sessionManager,
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSourceManager,
        IHttpClientFactory httpClientFactory,
        ILogger<FilterWorker> logger)
    {
        _sessionManager = sessionManager;
        _libraryManager = libraryManager;
        _mediaSourceManager = mediaSourceManager;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Jellyfin profanity filter worker started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ScanSessionsAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Profanity filter scan failed");
            }

            try
            {
                await Task.Delay(PollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ScanSessionsAsync(CancellationToken cancellationToken)
    {
        var configuration = Plugin.Instance?.Configuration;
        if (configuration is null || !configuration.Enabled)
        {
            foreach (var state in _active.Values)
            {
                await ResumeIfNeededAsync(state.ItemKey, state, configuration, cancellationToken)
                    .ConfigureAwait(false);
            }

            _active.Clear();
            return;
        }

        using var httpClient = _httpClientFactory.CreateClient("Jellyfin.Plugin.ProfanityFilter");
        httpClient.Timeout = TimeSpan.FromSeconds(4);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var session in _sessionManager.Sessions)
        {
            if (session.NowPlayingItem is null
                || session.PlayState.PositionTicks is null
                || string.IsNullOrEmpty(session.Id)
                || !session.SupportsMediaControl)
            {
                continue;
            }

            seen.Add(session.Id);

            var itemId = session.NowPlayingItem.Id;
            if (itemId == Guid.Empty)
            {
                continue;
            }

            var itemKey = session.Id + ":" + itemId;
            var positionTicks = session.PlayState.PositionTicks.Value;
            var cache = GetCueCache(itemId);

            if (_active.TryGetValue(session.Id, out var active) && active.ItemKey != itemKey)
            {
                await ResumeIfNeededAsync(active.ItemKey, active, configuration, cancellationToken)
                    .ConfigureAwait(false);
                _active.Remove(session.Id);
            }

            if (!_active.TryGetValue(session.Id, out active))
            {
                active = new ActiveFilter(itemKey);
                _active[session.Id] = active;
            }

            var cue = cache.Cues.FirstOrDefault(c =>
                positionTicks >= c.StartTicks && positionTicks < c.EndTicks);
            if (cue is null)
            {
                if (active.Paused)
                {
                    await ResumeIfNeededAsync(itemKey, active, configuration, cancellationToken)
                        .ConfigureAwait(false);
                    active.Reset();
                }

                continue;
            }

            if (active.CueStartTicks != cue.StartTicks)
            {
                active.Reset();
                active.CueStartTicks = cue.StartTicks;
                active.CueEndTicks = cue.EndTicks;
                active.Detection = await cache.GetDetectionAsync(
                        cue.Text,
                        configuration,
                        _detector,
                        httpClient,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!active.Detection.IsProfane)
                {
                    active.Reset();
                    continue;
                }

                _logger.LogInformation(
                    "Profanity detected for {User}: {Words} ({Confidence:P0}, {Source})",
                    session.UserName,
                    string.Join(", ", active.Detection.DetectedWords),
                    active.Detection.Confidence,
                    active.Detection.Source);
            }

            if (active.Detection is null || !active.Detection.IsProfane)
            {
                continue;
            }

            if (!active.ActionSent && positionTicks >= cue.StartTicks)
            {
                active.ActionSent = true;
                active.ActionSentAt = DateTime.UtcNow;

                if (configuration.Action == FilterAction.Skip)
                {
                    await SendAsync(session.Id, PlaystateCommand.Seek, cue.EndTicks, configuration.SkipPaddingMs, cancellationToken)
                        .ConfigureAwait(false);
                    active.Completed = true;
                }
                else
                {
                    await SendAsync(session.Id, PlaystateCommand.Pause, null, 0, cancellationToken)
                        .ConfigureAwait(false);
                    active.Paused = true;
                }
            }

            if (!active.Paused)
            {
                continue;
            }

            var cueDuration = TimeSpan.FromTicks(cue.EndTicks - cue.StartTicks);
            var pauseElapsed = DateTime.UtcNow - active.ActionSentAt;
            var minimumPause = cueDuration < TimeSpan.FromMilliseconds(200)
                ? TimeSpan.FromMilliseconds(200)
                : cueDuration;

            if (pauseElapsed < minimumPause)
            {
                continue;
            }

            if (configuration.Action == FilterAction.Both)
            {
                await SendAsync(session.Id, PlaystateCommand.Seek, cue.EndTicks, configuration.SkipPaddingMs, cancellationToken)
                    .ConfigureAwait(false);
            }

            await SendAsync(session.Id, PlaystateCommand.Unpause, null, 0, cancellationToken)
                .ConfigureAwait(false);
            active.Paused = false;
            active.Completed = true;
        }

        foreach (var stale in _active.Keys.Where(k => !seen.Contains(k)).ToArray())
        {
            if (_active.Remove(stale, out var removed))
            {
                await ResumeIfNeededAsync(removed.ItemKey, removed, configuration, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private CueCache GetCueCache(Guid itemId)
    {
        if (_cues.TryGetValue(itemId, out var cache))
        {
            return cache;
        }

        var path = FindSubtitlePath(itemId);
        var cues = path is null
            ? Array.Empty<SubtitleCue>()
            : SubtitleParser.ParseFile(path);
        cache = new CueCache(path, cues);
        _cues[itemId] = cache;
        return cache;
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

    private async Task ResumeIfNeededAsync(
        string itemKey,
        ActiveFilter active,
        PluginConfiguration? configuration,
        CancellationToken cancellationToken)
    {
        if (!active.Paused)
        {
            return;
        }

        var lastColon = itemKey.LastIndexOf(':');
        var sessionId = lastColon >= 0 ? itemKey[..lastColon] : itemKey;

        if (configuration?.Action == FilterAction.Both && active.CueEndTicks > 0)
        {
            await SendAsync(sessionId, PlaystateCommand.Seek, active.CueEndTicks, configuration.SkipPaddingMs, cancellationToken)
                .ConfigureAwait(false);
        }

        await SendAsync(sessionId, PlaystateCommand.Unpause, null, 0, cancellationToken)
            .ConfigureAwait(false);
        active.Paused = false;
    }

    private async Task SendAsync(
        string sessionId,
        PlaystateCommand command,
        long? seekTicks,
        int paddingMs,
        CancellationToken cancellationToken)
    {
        var request = new PlaystateRequest { Command = command };
        if (seekTicks is not null)
        {
            var target = seekTicks.Value + TimeSpan.FromMilliseconds(Math.Max(0, paddingMs)).Ticks;
            request.SeekPositionTicks = Math.Max(0, target);
        }

        try
        {
            await _sessionManager.SendPlaystateCommand(null, sessionId, request, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send {Command} to session {SessionId}", command, sessionId);
        }
    }

    private sealed class ActiveFilter
    {
        public ActiveFilter(string itemKey)
        {
            ItemKey = itemKey;
        }

        public string ItemKey { get; }

        public long CueStartTicks { get; set; }

        public long CueEndTicks { get; set; }

        public DetectionResult? Detection { get; set; }

        public bool ActionSent { get; set; }

        public bool Paused { get; set; }

        public bool Completed { get; set; }

        public DateTime ActionSentAt { get; set; }

        public void Reset()
        {
            CueStartTicks = 0;
            CueEndTicks = 0;
            Detection = null;
            ActionSent = false;
            Paused = false;
            Completed = false;
            ActionSentAt = default;
        }
    }

    private sealed class CueCache
    {
        private readonly Dictionary<string, DetectionResult> _detections = new(StringComparer.Ordinal);

        public CueCache(string? path, IReadOnlyList<SubtitleCue> cues)
        {
            Path = path;
            Cues = cues;
        }

        public string? Path { get; }

        public IReadOnlyList<SubtitleCue> Cues { get; }

        public async Task<DetectionResult> GetDetectionAsync(
            string text,
            PluginConfiguration configuration,
            ProfanityDetector detector,
            HttpClient httpClient,
            CancellationToken cancellationToken)
        {
            var key = string.Join(
                '\u001f',
                text,
                configuration.ConfidenceThreshold.ToString(System.Globalization.CultureInfo.InvariantCulture),
                configuration.AiServiceUrl,
                configuration.CustomWords);

            if (_detections.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var result = await detector.DetectAsync(text, configuration, httpClient, cancellationToken)
                .ConfigureAwait(false);
            _detections[key] = result;
            return result;
        }
    }
}
