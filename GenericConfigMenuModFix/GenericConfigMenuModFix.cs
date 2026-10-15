using System.Reflection;
using HarmonyLib;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewModdingAPI.Mobile;
using SDWModFixes.Shared;

namespace SDWModFixes;

/// <summary>GenericModConfigMenu 安卓修复：OnRendered 只在 Overlays 阶段执行，并驱动配置界面叠加绘制。</summary>
public sealed class GenericConfigMenuModFix : IMobileFixPlugin
{
    static IMonitor Monitor = null!;
    static IMobileFixRegistry Registry = null!;
    static MethodInfo ModEntry_OnRendered_MethodInfo;

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        Monitor = registry.Monitor;
        Registry = registry;
        registry.RegisterOnModLoaded(DllNames.GenericModConfigMenu, OnModLoaded);
    }

    static void OnModLoaded(Assembly asm)
    {
        Monitor.Log("[ModFixPlugin] Start GenericModConfigFix");

        var harmony = new Harmony("SDWModFixes.GenericConfigMenuModFix");
        var modEntry = asm.GetType("GenericModConfigMenu.Mod");
        ModEntry_OnRendered_MethodInfo = AccessTools.Method(modEntry, "OnRendered");
        harmony.Patch(
            original: ModEntry_OnRendered_MethodInfo,
            prefix: new(typeof(GenericConfigMenuModFix), nameof(ModEntry_OnRendered))
        );

        //new rendered on Overlays
        Registry.OnRenderedStep += SCore_OnRenderedStepEvent;

        Monitor.Log("Patch ModEntry.OnRendered()");
        Monitor.Log("[ModFixPlugin] Done GenericModConfigFix");
    }

    private static void SCore_OnRenderedStepEvent(MobileRenderStep step)
    {
        if (Registry.CurrentRenderedStep == MobileRenderStep.Overlays)
        {
            IMod? mod = Registry.GetMod("spacechase0.GenericModConfigMenu");
            if (mod != null)
                ModEntry_OnRendered_MethodInfo.Invoke(mod, [null, new RenderedEventArgs()]);
        }
    }

    static bool ModEntry_OnRendered(object sender, RenderedEventArgs e)
    {
        if (Registry.CurrentRenderedStep != MobileRenderStep.Overlays)
            return false;

        return true;
    }
}
