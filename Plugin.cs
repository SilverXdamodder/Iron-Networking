using BepInEx;
using HarmonyLib;

namespace IronNetworking
{
    [BepInPlugin(PluginInfo.GUID, PluginInfo.Name, PluginInfo.Version)]
    public class Plugin : BaseUnityPlugin
    {
        void Start()
        {
            new Harmony(PluginInfo.GUID).PatchAll();
            Console.LoadConsole();
        }
    }
}
