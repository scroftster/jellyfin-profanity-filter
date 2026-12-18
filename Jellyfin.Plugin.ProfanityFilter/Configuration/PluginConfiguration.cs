using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.ProfanityFilter.Configuration;

/// <summary>
/// How the plugin reacts when profanity is detected.
/// </summary>
public enum FilterAction
{
    /// <summary>Pause playback until the filtered cue ends.</summary>
    Mute,

    /// <summary>Seek past the filtered cue.</summary>
    Skip,

    /// <summary>Pause, then seek past the filtered cue.</summary>
    Both
}

/// <summary>
/// Plugin configuration.
/// </summary>
public sealed class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PluginConfiguration"/> class.
    /// </summary>
    public PluginConfiguration()
    {
        Enabled = true;
        AiServiceUrl = string.Empty;
        ConfidenceThreshold = 0.5F;
        Action = FilterAction.Both;
        CustomWords = "fuck\nshit\nbitch\nasshole\ndamn";
        SkipPaddingMs = 250;
    }

    /// <summary>Gets or sets a value indicating whether filtering is enabled.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Gets or sets the optional base URL of an external AI classifier.
    /// Leave empty to use the built-in word matcher.
    /// </summary>
    public string AiServiceUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the minimum confidence required to filter audio.</summary>
    public float ConfidenceThreshold { get; set; }

    /// <summary>Gets or sets the action to take when profanity is detected.</summary>
    public FilterAction Action { get; set; }

    /// <summary>Gets or sets custom words, one per line or comma separated.</summary>
    public string CustomWords { get; set; } = string.Empty;

    /// <summary>Gets or sets extra milliseconds to skip past a filtered cue.</summary>
    public int SkipPaddingMs { get; set; }
}
