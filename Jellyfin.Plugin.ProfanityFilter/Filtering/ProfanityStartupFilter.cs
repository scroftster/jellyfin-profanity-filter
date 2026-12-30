using System;
using Jellyfin.Plugin.ProfanityFilter.Filtering;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.ProfanityFilter;

/// <summary>
/// Inserts the plugin's HLS audio filter before Jellyfin's endpoint pipeline.
/// </summary>
public sealed class ProfanityStartupFilter : IStartupFilter
{
    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
    {
        return app =>
        {
            app.UseMiddleware<HlsAudioFilterMiddleware>();
            next(app);
        };
    }
}
