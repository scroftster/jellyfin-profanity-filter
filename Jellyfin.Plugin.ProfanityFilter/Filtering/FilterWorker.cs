using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ProfanityFilter.Configuration;
using MediaBrowser.Controller.Session;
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
    private readonly CueProvider _cueProvider;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly UserSettingsStore _userSettingsStore;
    private readonly ILogger<FilterWorker> _logger;
    private readonly Dictionary<string, ActiveFilter> _active = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loggedStreamOnlyClients = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="FilterWorker"/> class.
    /// </summary>
    public FilterWorker(
        ISessionManager sessionManager,
        CueProvider cueProvider,
        IHttpClientFactory httpClientFactory,
        UserSettingsStore userSettingsStore,
        ILogger<FilterWorker> logger)
    {
        _sessionManager = sessionManager;
        _cueProvider = cueProvider;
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
                || string.IsNullOrEmpty(session.Id))
            {
                continue;
            }

            if (!session.SupportsMediaControl)
            {
                var container = session.TranscodingInfo?.Container;
                var canServerMute = string.IsNullOrEmpty(container)
                    || string.Equals(container, "ts", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(container, "mpegts", StringComparison.OrdinalIgnoreCase);

                if (canServerMute)
                {
                    // Clients such as the official Roku app do not implement Jellyfin
                    // remote control; HlsAudioFilterMiddleware silences their streams instead.
                    if (_loggedStreamOnlyClients.Add(session.Client ?? "Unknown"))
                    {
                        _logger.LogInformation(
                            "Client {Client} has no remote-control support; using server-side HLS audio muting",
                            session.Client);
                    }

                    continue;
                }

                if (_loggedStreamOnlyClients.Add((session.Client ?? "Unknown") + ":fallback"))
                {
                    _logger.LogInformation(
                        "Client {Client} reports no remote-control support but uses {Container} HLS; attempting remote-control commands as fallback",
                        session.Client,
                        container);
                }

                // Fall through: fMP4 segments cannot be server-muted by the HLS middleware.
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
            var cues = _cueProvider.GetCues(itemId);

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

            var cue = cues.FirstOrDefault(c =>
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

                var detected = await _cueProvider.GetProfaneCuesAsync(
                        itemId,
                        cue.StartTicks,
                        cue.EndTicks,
                        configuration,
                        WordListResolver.For(userSettings),
                        httpClient,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (detected.Count == 0)
                {
                    active.Reset();
                    continue;
                }

                active.Detection = new DetectionResult(true, 1F, Array.Empty<string>(), "Filter");
                _logger.LogInformation(
                    "Profanity detected for {User} at {StartSeconds:F1}s ({Action})",
                    session.UserName,
                    cue.StartTicks / (double)TimeSpan.TicksPerSecond,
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
                var supportsMute = session.Capabilities?.SupportedCommands?.Contains(GeneralCommandType.Mute) ?? true;
                var supportsUnmute = session.Capabilities?.SupportedCommands?.Contains(GeneralCommandType.Unmute) ?? true;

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
                        if (supportsMute)
                        {
                            await SendGeneralAsync(session.Id, GeneralCommandType.Mute, cancellationToken)
                                .ConfigureAwait(false);
                            active.Muted = true;
                            active.CanUnmute = supportsUnmute;
                            _logger.LogInformation("Bleep mute sent to session {SessionId} ({User}, client={Client})", session.Id, session.UserName, session.Client);
                        }
                        else
                        {
                            // Fallback: if the client cannot be muted remotely, pause instead.
                            var supported = session.Capabilities?.SupportedCommands is null
                                ? "(unknown)"
                                : string.Join(",", session.Capabilities.SupportedCommands);
                            _logger.LogWarning("Session {SessionId} ({Client}) does not support Mute (supported: {Supported}); falling back to pause", session.Id, session.Client, supported);
                            await SendPlaystateAsync(session.Id, PlaystateCommand.Pause, null, cancellationToken)
                                .ConfigureAwait(false);
                            active.Paused = true;
                            active.State = ProfanityFilterState.Mute;
                        }
                        break;

                    default:
                        await SendPlaystateAsync(session.Id, PlaystateCommand.Pause, null, cancellationToken)
                            .ConfigureAwait(false);
                        active.Paused = true;
                        _logger.LogDebug("Mute pause sent to session {SessionId} ({User})", session.Id, session.UserName);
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
                    if (active.CanUnmute)
                    {
                        await SendGeneralAsync(session.Id, GeneralCommandType.Unmute, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        _logger.LogWarning("Session {SessionId} was muted for bleep but cannot be unmuted remotely", session.Id);
                    }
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
            if (active.CanUnmute)
            {
                await SendGeneralAsync(sessionId, GeneralCommandType.Unmute, cancellationToken)
                    .ConfigureAwait(false);
            }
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

        public bool CanUnmute { get; set; }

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
            CanUnmute = false;
            Completed = false;
            ActionSentAt = default;
        }
    }
}
