using System;
using System.Collections.Generic;
using System.Globalization;
using Jellyfin.Plugin.ProfanityFilter.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.ProfanityFilter;

/// <summary>
/// The main plugin entry point. Jellyfin discovers this class through the
/// <see cref="BasePlugin{TConfigurationType}"/> implementation.
/// </summary>
public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    /// <param name="applicationPaths">Instance of the <see cref="IApplicationPaths"/> interface.</param>
    /// <param name="xmlSerializer">Instance of the <see cref="IXmlSerializer"/> interface.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <summary>
    /// Gets the current plugin instance.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "Profanity Filter";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("ceddc4db-41db-44b4-a706-91e0fbb7b703");

    /// <inheritdoc />
    public override string Description => "Filters profanity during playback using a local AI service.";

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}.Configuration.configPage.html",
                    GetType().Namespace)
            },
            new PluginPageInfo
            {
                Name = "ProfanityFilterUserSettings",
                DisplayName = "Profanity Filter - My Settings",
                EnableInMainMenu = true,
                EmbeddedResourcePath = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}.Configuration.userSettingsPage.html",
                    GetType().Namespace)
            }
        ];
    }
}
