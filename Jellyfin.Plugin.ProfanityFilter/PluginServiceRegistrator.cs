using System;
using System.Linq;
using Jellyfin.Plugin.ProfanityFilter.Configuration;
using Jellyfin.Plugin.ProfanityFilter.Filtering;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ProfanityFilter;

/// <summary>
/// Registers the plugin's services with Jellyfin.
/// </summary>
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        if (!serviceCollection.Any(descriptor => descriptor.ServiceType == typeof(IHttpContextAccessor)))
        {
            serviceCollection.AddHttpContextAccessor();
        }

        serviceCollection.AddSingleton<UserSettingsStore>(provider => new UserSettingsStore(
            provider.GetRequiredService<IApplicationPaths>(),
            provider.GetRequiredService<ILogger<UserSettingsStore>>()));

        serviceCollection.AddSingleton<CueProvider>(provider => new CueProvider(
            provider.GetRequiredService<ILibraryManager>(),
            provider.GetRequiredService<IMediaSourceManager>(),
            provider.GetRequiredService<ILogger<CueProvider>>()));

        serviceCollection.AddSingleton<IStartupFilter, ProfanityStartupFilter>();

        WrapSubtitleEncoder(serviceCollection);

        serviceCollection.AddHostedService<FilterWorker>();
    }

    private static void WrapSubtitleEncoder(IServiceCollection serviceCollection)
    {
        var descriptors = serviceCollection
            .Where(descriptor => descriptor.ServiceType == typeof(ISubtitleEncoder))
            .ToArray();

        if (descriptors.Length == 0)
        {
            return;
        }

        var original = descriptors[^1];
        foreach (var descriptor in descriptors)
        {
            serviceCollection.Remove(descriptor);
        }

        serviceCollection.AddSingleton<ISubtitleEncoder>(provider =>
        {
            object? instance = original.ImplementationInstance;
            if (instance is null && original.ImplementationFactory is not null)
            {
                instance = original.ImplementationFactory(provider);
            }

            if (instance is null && original.ImplementationType is not null)
            {
                instance = ActivatorUtilities.CreateInstance(provider, original.ImplementationType);
            }

            if (instance is not ISubtitleEncoder inner)
            {
                throw new InvalidOperationException("Could not resolve Jellyfin's subtitle encoder.");
            }

            return new FilteringSubtitleEncoder(
                inner,
                provider.GetService<IHttpContextAccessor>(),
                provider.GetRequiredService<UserSettingsStore>(),
                provider.GetRequiredService<ILogger<FilteringSubtitleEncoder>>());
        });
    }
}
