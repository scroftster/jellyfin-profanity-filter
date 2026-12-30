using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.ProfanityFilter.Configuration;

/// <summary>
/// Server-wide settings. Per-user choices are stored separately.
/// </summary>
public sealed class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PluginConfiguration"/> class.
    /// </summary>
    public PluginConfiguration()
    {
        Enabled = true;
        DefaultWords = UserSettings.DefaultWords;
        ConfidenceThreshold = 0.5F;
        SkipPaddingMs = 250;
        AiEnabled = false;
        AiServiceUrl = string.Empty;
        AiApiKey = string.Empty;
        AiModel = "tinyllama";
        AiTimeoutSeconds = 3;
        FallbackToLocal = true;
    }

    /// <summary>Gets or sets a value indicating whether filtering is enabled server-wide.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Gets or sets the server-wide default word list. Users with no personal word
    /// list inherit this list; admins can add words or remove built-in defaults.
    /// </summary>
    public string DefaultWords { get; set; } = string.Empty;

    /// <summary>Gets or sets the minimum confidence required to act on a detection.</summary>
    public float ConfidenceThreshold { get; set; }

    /// <summary>Gets or sets extra milliseconds added after a skipped cue.</summary>
    public int SkipPaddingMs { get; set; }

    /// <summary>Gets or sets a value indicating whether the AI companion is used.</summary>
    public bool AiEnabled { get; set; }

    /// <summary>Gets or sets the base URL of the AI companion service.</summary>
    public string AiServiceUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the API key sent to the AI companion service.</summary>
    public string AiApiKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the model name sent to the AI companion service.</summary>
    public string AiModel { get; set; } = string.Empty;

    /// <summary>Gets or sets the AI companion request timeout in seconds.</summary>
    public int AiTimeoutSeconds { get; set; }

    /// <summary>Gets or sets a value indicating whether to fall back to local matching if AI fails.</summary>
    public bool FallbackToLocal { get; set; }
}
