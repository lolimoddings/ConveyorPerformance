using HarmonyLib;
using Shared.Logging;
using VRage.Plugins;
// Define assembly version when compiled by Magnetar
#if !LOCAL_BUILD
using System.Reflection;

[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

#endif

namespace ServerPlugin;

// ReSharper disable once UnusedType.Global
public class Plugin : IPlugin
{
    private const string Name = "ConveyorPerformance";

    private static readonly PluginLogger Log = new(Name);

    public void Init(object gameInstance)
    {
        Log.Info("Loading");
        new Harmony(Name).PatchAll(typeof(Plugin).Assembly);
        Log.Debug("Successfully loaded");
    }

    public void Update()
    {
    }

    public void Dispose()
    {
        // Do NOT call harmony.UnpatchAll() here! It may break other plugins.
    }
}
