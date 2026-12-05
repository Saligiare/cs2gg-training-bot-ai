using System.Reflection;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Plugin.Host;

namespace CS2GGTrainingAim;

internal static class EmbeddedHost {
    // CSS builds an isolated service provider for each plugin. Its
    // IPluginManager exists only in the application container, so requesting
    // it in a plugin constructor prevents that plugin from being created.
    // Read the pinned host registry; never create a second plugin manager.
    public static IPluginManager Plugins(Application application) {
        var field=typeof(Application).GetField("_pluginManager",BindingFlags.Instance|BindingFlags.NonPublic);
        if(field?.FieldType!=typeof(IPluginManager) || field.GetValue(application) is not IPluginManager manager)
            throw new InvalidOperationException("Pinned CSS application plugin registry is unavailable");
        return manager;
    }

    public static string EnsureBaseDirectory(string apiAssembly) {
        if(!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))return AppContext.BaseDirectory;
        // Native hosting can leave this unset. The original damage recap
        // walks it as a DirectoryInfo; an empty value throws on round start.
        var directory=Path.GetDirectoryName(Path.GetFullPath(apiAssembly));
        if(directory is null || !Directory.Exists(directory))throw new DirectoryNotFoundException("CSS API directory is unavailable");
        AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY",Path.TrimEndingDirectorySeparator(directory)+Path.DirectorySeparatorChar);
        return AppContext.BaseDirectory;
    }
}
