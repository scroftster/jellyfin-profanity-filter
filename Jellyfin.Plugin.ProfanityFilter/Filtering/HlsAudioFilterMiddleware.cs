using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Jellyfin.Plugin.ProfanityFilter.Configuration;
using MediaBrowser.Common.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ProfanityFilter.Filtering;

/// <summary>
/// Silences profane speech in transcoded HLS segments on the server, so clients
/// that do not implement Jellyfin remote control (such as the official Roku app)
/// still get muted audio.
/// </summary>
public sealed partial class HlsAudioFilterMiddleware
{
    private const long TicksPerSecond = TimeSpan.TicksPerSecond;
    private const double LeadSeconds = 0.05;
    private const double TailSeconds = 0.10;

    private static readonly Regex SegmentRoute = new(
        @"^/(?:Videos|Audio)/([0-9a-fA-F-]{36})/hls1/[^/]+/(-?\d+)\.([a-z0-9]+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex AudioCodecLine = new(
        @"Stream\s+#\d+:\d+[^\n]*?Audio:\s*([a-zA-Z0-9_]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly RequestDelegate _next;
    private readonly UserSettingsStore _userSettingsStore;
    private readonly CueProvider _cueProvider;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfigurationManager _configurationManager;
    private readonly ILogger<HlsAudioFilterMiddleware> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="HlsAudioFilterMiddleware"/> class.
    /// </summary>
    public HlsAudioFilterMiddleware(
        RequestDelegate next,
        UserSettingsStore userSettingsStore,
        CueProvider cueProvider,
        IHttpClientFactory httpClientFactory,
        IConfigurationManager configurationManager,
        ILogger<HlsAudioFilterMiddleware> logger)
    {
        _next = next;
        _userSettingsStore = userSettingsStore;
        _cueProvider = cueProvider;
        _httpClientFactory = httpClientFactory;
        _configurationManager = configurationManager;
        _logger = logger;
    }

    /// <summary>
    /// Buffers candidate HLS segment responses, then replaces profane audio windows
    /// with silence using FFmpeg when the user's settings call for it.
    /// </summary>
    public async Task InvokeAsync(HttpContext context)
    {
        if (!TryParseSegment(context.Request, out var segment)
            || !string.Equals(segment.Container, "ts", StringComparison.OrdinalIgnoreCase))
        {
            // Only self-contained MPEG-TS segments can be re-encoded safely. fMP4
            // segments depend on their init segment and are passed through untouched.
            await _next(context).ConfigureAwait(false);
            return;
        }

        var originalFeature = context.Features.Get<IHttpResponseBodyFeature>();
        if (originalFeature is null)
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        using var buffer = new MemoryStream();
        var bufferFeature = new StreamResponseBodyFeature(buffer, originalFeature);
        context.Features.Set<IHttpResponseBodyFeature>(bufferFeature);

        try
        {
            await _next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Features.Set(originalFeature);
            bufferFeature.Dispose();
        }

        // Auth runs inside _next, so claims are only populated now.
        var userId = GetUserId(context.User);
        var configuration = Plugin.Instance?.Configuration;
        if (userId is null || configuration is null || !configuration.Enabled
            || context.Response.StatusCode != StatusCodes.Status200OK
            || buffer.Length == 0
            || context.Request.Headers.ContainsKey("Range")
            || context.Response.Headers.ContainsKey("Content-Range"))
        {
            await WriteOriginalAsync(context, buffer, originalFeature).ConfigureAwait(false);
            return;
        }

        var settings = _userSettingsStore.Get(userId.Value);
        if (settings.FilterState is not (ProfanityFilterState.Bleep or ProfanityFilterState.Mute))
        {
            await WriteOriginalAsync(context, buffer, originalFeature).ConfigureAwait(false);
            return;
        }

        var fromTicks = segment.StartOffsetTicks + segment.RuntimeTicks;
        var toTicks = fromTicks + segment.LengthTicks;
        var segmentSeconds = segment.LengthTicks / (double)TicksPerSecond;

        using var httpClient = _httpClientFactory.CreateClient("Jellyfin.Plugin.ProfanityFilter");
        httpClient.Timeout = TimeSpan.FromSeconds(Math.Max(1, configuration.AiTimeoutSeconds));

        IReadOnlyList<SubtitleCue> profaneCues;
        try
        {
            profaneCues = await _cueProvider.GetProfaneCuesAsync(
                    segment.ItemId,
                    fromTicks,
                    toTicks,
                    configuration,
                    WordListResolver.For(settings),
                    httpClient,
                    context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Profanity detection failed for HLS segment of item {ItemId}", segment.ItemId);
            await WriteOriginalAsync(context, buffer, originalFeature).ConfigureAwait(false);
            return;
        }

        var windows = new List<(double Start, double End)>();
        foreach (var cue in profaneCues)
        {
            var start = Math.Max(0, (cue.StartTicks - fromTicks) / (double)TicksPerSecond - LeadSeconds);
            var end = Math.Min(segmentSeconds, (cue.EndTicks - fromTicks) / (double)TicksPerSecond + TailSeconds);
            if (end > start)
            {
                windows.Add((start, end));
            }
        }

        if (windows.Count == 0)
        {
            await WriteOriginalAsync(context, buffer, originalFeature).ConfigureAwait(false);
            return;
        }

        byte[]? silenced = null;
        try
        {
            silenced = await SilenceAudioAsync(buffer.ToArray(), windows, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to silence audio for item {ItemId} at {FromSeconds:F1}s", segment.ItemId, fromTicks / (double)TicksPerSecond);
        }

        if (silenced is null || silenced.Length == 0)
        {
            await WriteOriginalAsync(context, buffer, originalFeature).ConfigureAwait(false);
            return;
        }

        context.Response.Headers.Remove("Content-Length");
        context.Response.ContentLength = silenced.Length;
        await WriteToOriginalAsync(originalFeature, silenced, context.RequestAborted).ConfigureAwait(false);

        _logger.LogInformation(
            "Silenced {Count} profane window(s) in HLS audio for user {UserId}, item {ItemId} at {FromSeconds:F1}s",
            windows.Count,
            userId,
            segment.ItemId,
            fromTicks / (double)TicksPerSecond);
    }

    private static bool TryParseSegment(HttpRequest request, out SegmentRequest segment)
    {
        segment = default;
        if (!string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var match = SegmentRoute.Match(request.Path.Value ?? string.Empty);
        if (!match.Success)
        {
            return false;
        }

        if (!Guid.TryParse(match.Groups[1].Value, out var itemId)
            || !int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var segmentId)
            || segmentId < 0)
        {
            return false;
        }

        var query = request.Query;
        if (!query.TryGetValue("runtimeTicks", out var runtimeValues)
            || !long.TryParse(runtimeValues.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var runtimeTicks)
            || !query.TryGetValue("actualSegmentLengthTicks", out var lengthValues)
            || !long.TryParse(lengthValues.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var lengthTicks)
            || lengthTicks <= 0)
        {
            return false;
        }

        long startOffsetTicks = 0;
        if (query.TryGetValue("startTimeTicks", out var startValues))
        {
            long.TryParse(startValues.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out startOffsetTicks);
        }

        segment = new SegmentRequest(itemId, runtimeTicks, lengthTicks, Math.Max(0, startOffsetTicks), match.Groups[3].Value);
        return true;
    }

    private static Guid? GetUserId(System.Security.Claims.ClaimsPrincipal? user)
    {
        var claim = user?.FindFirst("Jellyfin-UserId")?.Value
            ?? user?.FindFirst("UserId")?.Value
            ?? user?.FindFirst("sub")?.Value;

        return Guid.TryParse(claim, out var userId) && userId != Guid.Empty ? userId : null;
    }

    private static async Task WriteOriginalAsync(HttpContext context, MemoryStream buffer, IHttpResponseBodyFeature originalFeature)
    {
        if (buffer.Length > 0)
        {
            await WriteToOriginalAsync(
                    originalFeature,
                    buffer.GetBuffer().AsMemory(0, (int)buffer.Length),
                    context.RequestAborted)
                .ConfigureAwait(false);
            return;
        }

        await originalFeature.CompleteAsync().ConfigureAwait(false);
    }

    private static async Task WriteToOriginalAsync(
        IHttpResponseBodyFeature originalFeature,
        ReadOnlyMemory<byte> bytes,
        System.Threading.CancellationToken cancellationToken)
    {
        // Write via the original response body feature rather than context.Response.Body:
        // the latter can be cached by another middleware wrapping the response feature.
        await originalFeature.StartAsync(cancellationToken).ConfigureAwait(false);
        await originalFeature.Stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await originalFeature.CompleteAsync().ConfigureAwait(false);
    }

    private async Task<byte[]?> SilenceAudioAsync(byte[] segmentBytes, IReadOnlyList<(double Start, double End)> windows, System.Threading.CancellationToken cancellationToken)
    {
        var ffmpeg = _configurationManager.GetEncodingOptions().EncoderAppPath;
        if (string.IsNullOrWhiteSpace(ffmpeg) || !File.Exists(ffmpeg))
        {
            ffmpeg = "ffmpeg";
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "jf-profanity-filter");
        Directory.CreateDirectory(tempDir);
        var id = Guid.NewGuid().ToString("N");
        var inputPath = Path.Combine(tempDir, id + ".in.ts");
        var outputPath = Path.Combine(tempDir, id + ".out.ts");

        try
        {
            await File.WriteAllBytesAsync(inputPath, segmentBytes, cancellationToken).ConfigureAwait(false);

            var codec = await DetectAudioCodecAsync(ffmpeg, inputPath, cancellationToken).ConfigureAwait(false);
            var encoder = MapEncoder(codec);

            var expressions = windows.Select(w =>
                string.Format(
                    CultureInfo.InvariantCulture,
                    "between(t,{0:0.000},{1:0.000})",
                    w.Start,
                    w.End));

            var filter = "volume=enable='" + string.Join("+", expressions) + "':volume=0";

            var psi = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8
            };

            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(inputPath);
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:v:0?");
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:a:0?");
            psi.ArgumentList.Add("-c:v");
            psi.ArgumentList.Add("copy");
            psi.ArgumentList.Add("-c:a");
            psi.ArgumentList.Add(encoder);
            psi.ArgumentList.Add("-af");
            psi.ArgumentList.Add(filter);
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("mpegts");
            psi.ArgumentList.Add(outputPath);

            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("Could not start FFmpeg.");
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0 || !File.Exists(outputPath))
            {
                throw new InvalidOperationException("FFmpeg failed: " + stderr.Trim());
            }

            return await File.ReadAllBytesAsync(outputPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(inputPath);
            TryDelete(outputPath);
        }
    }

    private static async Task<string?> DetectAudioCodecAsync(string ffmpeg, string inputPath, System.Threading.CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(inputPath);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Could not start FFmpeg for stream inspection.");
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        var match = AudioCodecLine.Match(stderr);
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    private static string MapEncoder(string? codec) => codec switch
    {
        "ac3" => "ac3",
        "eac3" => "eac3",
        "aac" => "aac",
        "mp3" => "libmp3lame",
        "opus" => "libopus",
        "flac" => "flac",
        "vorbis" => "libvorbis",
        "mp2" => "mp2",
        _ => "ac3"
    };

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private readonly record struct SegmentRequest(
        Guid ItemId,
        long RuntimeTicks,
        long LengthTicks,
        long StartOffsetTicks,
        string Container);
}
