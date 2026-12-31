using System;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.ProfanityFilter;

/// <summary>Payload passed by File Transformation.</summary>
public sealed class PatchRequestPayload
{
    /// <summary>Gets or sets the file contents.</summary>
    public string? contents { get; set; }
}

/// <summary>
/// Registers startup services for the plugin.
/// </summary>
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHostedService<PreferencesMenuInjector>();
    }
}

/// <summary>
/// Injects a "Profanity Filter" link into the Jellyfin user preferences menu using the File Transformation plugin when available.
/// </summary>
internal sealed class PreferencesMenuInjector : IHostedService
{
    private const string TransformationId = "ceddc4db-41db-44b4-a706-91e0fbb7b704";

    public Task StartAsync(CancellationToken cancellationToken)
    {
        TryRegister();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        TryRemove();
        return Task.CompletedTask;
    }

    private static void TryRegister()
    {
        try
        {
            Assembly? ftAssembly = AssemblyLoadContext.All
                .SelectMany(x => x.Assemblies)
                .FirstOrDefault(x => x.FullName?.Contains(".FileTransformation") ?? false);

            Type? pluginInterface = ftAssembly?.GetType("Jellyfin.Plugin.FileTransformation.PluginInterface");
            MethodInfo? register = pluginInterface?.GetMethod("RegisterTransformation");
            if (register is null)
            {
                return;
            }

            string payload = "{\"id\":\"" + TransformationId + "\"," +
                "\"fileNamePattern\":\"index.html\"," +
                "\"callbackAssembly\":\"" + typeof(PreferencesMenuInjector).Assembly.FullName + "\"," +
                "\"callbackClass\":\"Jellyfin.Plugin.ProfanityFilter.PreferencesMenuInjector\"," +
                "\"callbackMethod\":\"Inject\"}";

            // Payload is a JObject in FileTransformation; build via Newtonsoft.Json if present.
            Type? jObjectType = ftAssembly!.GetType("Newtonsoft.Json.Linq.JObject", throwOnError: false)
                ?? Type.GetType("Newtonsoft.Json.Linq.JObject, Newtonsoft.Json");
            if (jObjectType is null)
            {
                return;
            }

            MethodInfo? parse = jObjectType.GetMethod("Parse", new[] { typeof(string) });
            object? obj = parse?.Invoke(null, new object[] { payload });
            if (obj is not null)
            {
                register.Invoke(null, new[] { obj });
            }
        }
        catch
        {
            // File Transformation plugin not installed or incompatible; ignore.
        }
    }

    private static void TryRemove()
    {
        try
        {
            Assembly? ftAssembly = AssemblyLoadContext.All
                .SelectMany(x => x.Assemblies)
                .FirstOrDefault(x => x.FullName?.Contains(".FileTransformation") ?? false);
            Type? pluginInterface = ftAssembly?.GetType("Jellyfin.Plugin.FileTransformation.PluginInterface");
            MethodInfo? remove = pluginInterface?.GetMethod("RemoveTransformation");
            remove?.Invoke(null, new object[] { Guid.Parse(TransformationId) });
        }
        catch
        {
        }
    }

    /// <summary>
    /// Called by File Transformation plugin. Injects a small script into index.html.
    /// </summary>
    public static string Inject(PatchRequestPayload payload)
    {
        string contents = payload?.contents ?? string.Empty;
        const string marker = "/* ProfanityFilter prefs link */";
        if (contents.Contains(marker, StringComparison.Ordinal))
        {
            return contents;
        }

        const string script = @"<script>/* ProfanityFilter prefs link */
(function(){
  function inject(){
    var anchor=document.querySelector('a[href*=""mypreferencesdisplay""]')||document.querySelector('a[href*=""mypreferencescontrols""]')||document.querySelector('a[href*=""mypreferencesplayback""]');
    if(!anchor||document.querySelector('#pfMySettingsLink')) return;
    var link=anchor.cloneNode(true);
    link.id='pfMySettingsLink';
    link.setAttribute('href','#/configurationpage?name=ProfanityFilterUserSettings');
    link.setAttribute('data-role','button');
    link.className=anchor.className;
    var text=link.querySelector('.listItemBodyText,.listItemBody,.sectionTitle,span');
    if(text) text.textContent='Profanity Filter';
    else link.textContent='Profanity Filter';
    anchor.parentNode.insertBefore(link, anchor.nextSibling);
  }
  function tryInject(){ setTimeout(inject,50); setTimeout(inject,300); setTimeout(inject,1000); }
  document.addEventListener('viewshow', function(e){
    var t=e.target;
    if(t && (t.id==='myPreferencesMenuPage' || (t.classList && t.classList.contains('userPreferencesPage')) || (t.querySelector && t.querySelector('a[href*=""mypreferencesdisplay""]')) || (t.querySelector && t.querySelector('a[href*=""mypreferencesmenu""]')) || location.hash.indexOf('mypreferencesmenu')!==-1)){
      tryInject();
    }
  });
  document.addEventListener('pageshow', tryInject);
  if(document.readyState==='loading') document.addEventListener('DOMContentLoaded', tryInject); else tryInject();
  new MutationObserver(tryInject).observe(document.body||document.documentElement,{childList:true,subtree:true});
})();
</script>";

        if (contents.Contains("</body>", StringComparison.OrdinalIgnoreCase))
        {
            return contents.Replace("</body>", script + "</body>", StringComparison.OrdinalIgnoreCase);
        }

        return contents + script;
    }
}
