using System;

namespace Jellyfin.Plugin.ProfanityFilter.Filtering;

/// <summary>
/// A single timed subtitle cue.
/// </summary>
/// <param name="Start">When the cue begins.</param>
/// <param name="End">When the cue ends.</param>
/// <param name="Text">The cue text.</param>
public sealed record SubtitleCue(TimeSpan Start, TimeSpan End, string Text)
{
    /// <summary>Gets the cue start time in ticks.</summary>
    public long StartTicks => Start.Ticks;

    /// <summary>Gets the cue end time in ticks.</summary>
    public long EndTicks => End.Ticks;
}
