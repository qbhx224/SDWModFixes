using System.Reflection;
using HarmonyLib;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley.Menus;
using SDWModFixes.Shared;

namespace SDWModFixes;

/// <summary>Unlockable Bundles 安卓修复：GameMenu.setupMenus 后重建物品栏页（补回 mod 的构造后置逻辑）。</summary>
public sealed class UnlockableBundlesModFix : IMobileFixPlugin
{
    static IMonitor Monitor = null!;
    private static MethodInfo? ModConstructorPostfix;

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        Monitor = registry.Monitor;
        registry.RegisterOnModLoaded(DllNames.UnlockableBundles, asm => OnModLoaded(asm, registry));
        registry.RegisterOnPostModEntry(DllNames.UnlockableBundles, OnPostModEntry);
    }

    static void OnPostModEntry(IMod mod)
    {
        Monitor.Log("[ModFixPlugin] OnPostModEntry on UnlockableBundlesModFix");
        if (ModConstructorPostfix is not { } postfix
            || AccessTools.Constructor(typeof(InventoryPage), [typeof(int), typeof(int), typeof(int), typeof(int)]) is not { } constructor)
            return;

        var harmony = new Harmony("DLX.Bundles");
        harmony.Unpatch(constructor, postfix);
        Monitor.Log("Unpatched: " + postfix);
    }

    private static void OnModLoaded(Assembly assembly, IMobileFixRegistry registry)
    {
        Monitor.Log("[ModFixPlugin] Start UnlockableBundlesModFix");

        var harmony = registry.CreateHarmony("SDWModFixes.UnlockableBundlesModFix");
        try
        {
            ModConstructorPostfix = assembly.GetType("Unlockable_Bundles.Lib._InventoryPage") is { } modPage
                ? AccessTools.Method(modPage, "Constructor_Postfix")
                : null;
            if (ModConstructorPostfix is null || AccessTools.Method(typeof(GameMenu), "setupMenus") is not { } setupMenus)
                return;

            harmony.Patch(
                original: setupMenus,
                postfix: new(typeof(UnlockableBundlesModFix), nameof(Postfix_GameMenu_setupMenus))
            );
        }
        catch (Exception ex)
        {
            Monitor.Log(ex.ToString(), LogLevel.Error);
        }

        Monitor.Log("[ModFixPlugin] Done UnlockableBundlesModFix");
    }

    private static void Postfix_GameMenu_setupMenus(
        GameMenu __instance,
        bool standardTabs, bool optionsOnly)
    {
        if (__instance.pages.Count == 0 || __instance.pages[0] is not InventoryPage inventoryPage
            || inventoryPage.inventory is not { } menu || ModConstructorPostfix is not { } postfix)
            return;

        inventoryPage.organizeButton = menu.organizeButton;
        inventoryPage.junimoNoteIcon = __instance.junimoNoteIcon;
        try
        {
            postfix.Invoke(null, [inventoryPage]);
        }
        finally
        {
            inventoryPage.organizeButton = inventoryPage.junimoNoteIcon = null;
        }
    }
}
