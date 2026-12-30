using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ProfanityFilter.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ProfanityFilter.Filtering;

/// <summary>
/// Wraps Jellyfin's subtitle encoder so text subtitle streams can be filtered
/// according to the current user's settings.
/// </summary>
public sealed class FilteringSubtitleEncoder : ISubtitleEncoder
{
    private readonly ISubtitleEncoder _inner;
    private readonly IHttpContextAccessor? _httpContextAccessor;
    private readonly UserSettingsStore _userSettingsStore;
    private readonly ILogger<FilteringSubtitleEncoder> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="FilteringSubtitleEncoder"/> class.
    /// </summary>
    public FilteringSubtitleEncoder(
        ISubtitleEncoder inner,
        IHttpContextAccessor? httpContextAccessor,
        UserSettingsStore userSettingsStore,
        ILogger<FilteringSubtitleEncoder> logger)
    {
        _inner = inner;
        _httpContextAccessor = httpContextAccessor;
        _userSettingsStore = userSettingsStore;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<Stream> GetSubtitles(
        BaseItem item,
        string mediaSourceId,
        int subtitleStreamIndex,
        string outputFormat,
        long startTimeTicks,
        long endTimeTicks,
        bool preserveOriginalTimestamps,
        CancellationToken cancellationToken)
    {
        var stream = await _inner.GetSubtitles(
                item,
                mediaSourceId,
                subtitleStreamIndex,
                outputFormat,
                startTimeTicks,
                endTimeTicks,
                preserveOriginalTimestamps,
                cancellationToken)
            .ConfigureAwait(false);

        var userId = GetCurrentUserId();
        if (userId is null || !SubtitleFilter.IsTextFormat(outputFormat))
        {
            return stream;
        }

        var settings = _userSettingsStore.Get(userId.Value);
        if (settings.SubtitleFilterState == SubtitleFilterState.Off)
        {
            return stream;
        }

        string content;
        System.Text.Encoding encoding;
        using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8, true, 4096, leaveOpen: false))
        {
            content = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            encoding = reader.CurrentEncoding;
        }

        var filtered = SubtitleFilter.Apply(content, settings, WordListResolver.For(settings));
        if (string.Equals(filtered, content, StringComparison.Ordinal))
        {
            return new MemoryStream(encoding.GetBytes(filtered), writable: false);
        }

        _logger.LogDebug(
            "Filtered subtitles for user {UserId} ({State})",
            userId,
            settings.SubtitleFilterState);

        return new MemoryStream(encoding.GetBytes(filtered), writable: false);
    }

    /// <inheritdoc />
    public Task<string> GetSubtitleFileCharacterSet(
        MediaStream subtitleStream,
        string language,
        MediaSourceInfo mediaSource,
        CancellationToken cancellationToken)
    {
        return _inner.GetSubtitleFileCharacterSet(subtitleStream, language, mediaSource, cancellationToken);
    }

    /// <inheritdoc />
    public Task<string> GetSubtitleFilePath(
        MediaStream subtitleStream,
        MediaSourceInfo mediaSource,
        CancellationToken cancellationToken)
    {
        return _inner.GetSubtitleFilePath(subtitleStream, mediaSource, cancellationToken);
    }

    /// <inheritdoc />
    public Task ExtractAllExtractableSubtitles(MediaSourceInfo mediaSource, CancellationToken cancellationToken)
    {
        return _inner.ExtractAllExtractableSubtitles(mediaSource, cancellationToken);
    }

    private Guid? GetCurrentUserId()
    {
        var user = _httpContextAccessor?.HttpContext?.User;
        if (user is null)
        {
            return null;
        }

        var claim = user.FindFirst("Jellyfin-UserId")?.Value
            ?? user.FindFirst("UserId")?.Value
            ?? user.FindFirst("sub")?.Value;

        return Guid.TryParse(claim, out var userId) && userId != Guid.Empty ? userId : null;
    }
}
