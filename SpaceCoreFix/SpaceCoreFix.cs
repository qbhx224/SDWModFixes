using System.Reflection;
using HarmonyLib;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using SDWModFixes.Shared;

namespace SDWModFixes;

/// <summary>SpaceCore 安卓修复：Harmony 禁掉 GatherLocals（该方法在安卓运行时不可用）。</summary>
public sealed class SpaceCoreFix : IMobileFixPlugin
{
    public int ApiVersion => 1;

    public void Init(IMobileFixRegistry registry)
    {
        registry.RegisterOnModLoaded(DllNames.SpaceCore, asm => OnModLoaded(registry, asm));
    }

    static void OnModLoaded(IMobileFixRegistry registry, Assembly asm)
    {
        var monitor = registry.Monitor;
        monitor.Log("[ModFixPlugin] Start SpaceCoreFix");
        try
        {
            var harmony = new Harmony("SDWModFixes.SpaceCoreFix");
            var spaceCoreType = asm.GetType("SpaceCore.SpaceCore");
            harmony.Patch(
                original: AccessTools.Method(spaceCoreType, "GatherLocals"),
                prefix: AccessTools.Method(typeof(SpaceCoreFix), nameof(Prefix_GatherLocals))
            );
            monitor.Log("[ModFixPlugin] Disable GatherLocals()");
        }
        catch (Exception ex)
        {
            monitor.Log(ex.ToString(), LogLevel.Error);
        }
        monitor.Log("[ModFixPlugin] Done SpaceCoreFix");
    }

    static bool Prefix_GatherLocals() => false;
}
