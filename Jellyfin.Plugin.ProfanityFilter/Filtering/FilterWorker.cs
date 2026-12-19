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
/// Watches active playback sessions and applies each user's filter settings.
/// </summary>
public sealed class FilterWorker : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly ISessionManager _sessionManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly UserSettingsStore _userSettingsStore;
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
        UserSettingsStore userSettingsStore,
        ILogger<FilterWorker> logger)
    {
        _sessionManager = sessionManager;
        _libraryManager = libraryManager;
        _mediaSourceManager = mediaSourceManager;
        _httpClientFactory = httpClientFactory;
        _userSettingsStore = userSettingsStore;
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
            foreach (var active in _active.Values)
            {
                await CleanupAsync(active, cancellationToken).ConfigureAwait(false);
            }

            _active.Clear();
            return;
        }

        using var httpClient = _httpClientFactory.CreateClient("Jellyfin.Plugin.ProfanityFilter");
        httpClient.Timeout = TimeSpan.FromSeconds(Math.Max(1, configuration.AiTimeoutSeconds));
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
            var userSettings = _userSettingsStore.Get(session.UserId);
            var cache = GetCueCache(itemId);

            if (_active.TryGetValue(session.Id, out var active) && active.ItemKey != itemKey)
            {
                await CleanupAsync(active, cancellationToken).ConfigureAwait(false);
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
                await CleanupAsync(active, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (active.CueStartTicks != cue.StartTicks)
            {
                await CleanupAsync(active, cancellationToken).ConfigureAwait(false);
                active.Reset();
                active.CueStartTicks = cue.StartTicks;
                active.CueEndTicks = cue.EndTicks;
                active.State = userSettings.FilterState;

                if (active.State == ProfanityFilterState.Off)
                {
                    continue;
                }

                active.Detection = await cache.GetDetectionAsync(
                        cue.Text,
                        configuration,
                        userSettings.CustomWords,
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
                    "Profanity detected for {User}: {Words} ({Confidence:P0}, {Source}, {Action})",
                    session.UserName,
                    string.Join(", ", active.Detection.DetectedWords),
                    active.Detection.Confidence,
                    active.Detection.Source,
                    active.State);
            }

            if (active.Detection is null
                || !active.Detection.IsProfane
                || active.State == ProfanityFilterState.Off
                || active.Completed)
            {
                continue;
            }

            if (!active.ActionSent)
            {
                active.ActionSent = true;
                active.ActionSentAt = DateTime.UtcNow;

                switch (active.State)
                {
                    case ProfanityFilterState.Skip:
                        await SendSeekAsync(
                                session.Id,
                                cue.EndTicks,
                                configuration.SkipPaddingMs,
                                cancellationToken)
                            .ConfigureAwait(false);
                        active.Completed = true;
                        break;

                    case ProfanityFilterState.Bleep:
                        await SendGeneralAsync(session.Id, GeneralCommandType.Mute, cancellationToken)
                            .ConfigureAwait(false);
                        active.Muted = true;
                        break;

                    default:
                        await SendPlaystateAsync(session.Id, PlaystateCommand.Pause, null, cancellationToken)
                            .ConfigureAwait(false);
                        active.Paused = true;
                        break;
                }
            }

            if (!active.Paused && !active.Muted)
            {
                continue;
            }

            var cueDuration = TimeSpan.FromTicks(cue.EndTicks - cue.StartTicks);
            var minimumPause = cueDuration < TimeSpan.FromMilliseconds(200)
                ? TimeSpan.FromMilliseconds(200)
                : cueDuration;

            if (DateTime.UtcNow - active.ActionSentAt < minimumPause)
            {
                continue;
            }

            switch (active.State)
            {
                case ProfanityFilterState.Bleep:
                    await SendGeneralAsync(session.Id, GeneralCommandType.Unmute, cancellationToken)
                        .ConfigureAwait(false);
                    active.Muted = false;
                    break;

                case ProfanityFilterState.Mute:
                    await SendPlaystateAsync(session.Id, PlaystateCommand.Unpause, null, cancellationToken)
                        .ConfigureAwait(false);
                    active.Paused = false;
                    break;
            }

            active.Completed = true;
        }

        foreach (var stale in _active.Keys.Where(k => !seen.Contains(k)).ToArray())
        {
            if (_active.Remove(stale, out var removed))
            {
                await CleanupAsync(removed, cancellationToken).ConfigureAwait(false);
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
        var cues = path is null ? Array.Empty<SubtitleCue>() : SubtitleParser.ParseFile(path);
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

    private async Task CleanupAsync(ActiveFilter active, CancellationToken cancellationToken)
    {
        var sessionId = ExtractSessionId(active.ItemKey);

        if (active.Paused)
        {
            await SendPlaystateAsync(sessionId, PlaystateCommand.Unpause, null, cancellationToken)
                .ConfigureAwait(false);
            active.Paused = false;
        }

        if (active.Muted)
        {
            await SendGeneralAsync(sessionId, GeneralCommandType.Unmute, cancellationToken)
                .ConfigureAwait(false);
            active.Muted = false;
        }

        active.Reset();
    }

    private async Task SendPlaystateAsync(
        string sessionId,
        PlaystateCommand command,
        long? seekTicks,
        CancellationToken cancellationToken)
    {
        var request = new PlaystateRequest { Command = command };
        if (seekTicks is not null)
        {
            request.SeekPositionTicks = Math.Max(0, seekTicks.Value);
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

    private async Task SendSeekAsync(
        string sessionId,
        long cueEndTicks,
        int paddingMs,
        CancellationToken cancellationToken)
    {
        var target = cueEndTicks + TimeSpan.FromMilliseconds(Math.Max(0, paddingMs)).Ticks;
        await SendPlaystateAsync(sessionId, PlaystateCommand.Seek, target, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task SendGeneralAsync(
        string sessionId,
        GeneralCommandType command,
        CancellationToken cancellationToken)
    {
        try
        {
            await _sessionManager.SendGeneralCommand(
                    null,
                    sessionId,
                    new GeneralCommand { Name = command },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to send {Command} to session {SessionId}", command, sessionId);
        }
    }

    private static string ExtractSessionId(string itemKey)
    {
        var index = itemKey.LastIndexOf(':');
        return index >= 0 ? itemKey[..index] : itemKey;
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

        public ProfanityFilterState State { get; set; }

        public DetectionResult? Detection { get; set; }

        public bool ActionSent { get; set; }

        public bool Paused { get; set; }

        public bool Muted { get; set; }

        public bool Completed { get; set; }

        public DateTime ActionSentAt { get; set; }

        public void Reset()
        {
            CueStartTicks = 0;
            CueEndTicks = 0;
            State = ProfanityFilterState.Off;
            Detection = null;
            ActionSent = false;
            Paused = false;
            Muted = false;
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

            if (_detections.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var result = await detector.DetectAsync(text, configuration, customWords, httpClient, cancellationToken)
                .ConfigureAwait(false);
            _detections[key] = result;
            return result;
        }
    }
}
