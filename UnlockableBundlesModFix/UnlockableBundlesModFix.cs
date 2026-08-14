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
    static Assembly asm;

    public int ApiVersion => 1;

    public void Init(IMobileFixRegistry registry)
    {
        Monitor = registry.Monitor;
        registry.RegisterOnModLoaded(DllNames.UnlockableBundles, OnModLoaded);
        registry.RegisterOnPostModEntry(DllNames.UnlockableBundles, OnPostModEntry);
    }

    static void OnPostModEntry(IMod mod)
    {
        Monitor.Log("[ModFixPlugin] OnPostModEntry on UnlockableBundlesModFix");
        var harmony = new Harmony("DLX.Bundles");
        var InvPage_Ctor = AccessTools.Constructor(typeof(InventoryPage), [typeof(int), typeof(int), typeof(int), typeof(int)]);
        harmony.Unpatch(InvPage_Ctor, Mod_Constructor_Postfix_MethodInfo);
        Monitor.Log("Unpatched: " + Mod_Constructor_Postfix_MethodInfo);
    }

    static Type Mod_InventoryPage_Type;
    static MethodInfo Mod_Constructor_Postfix_MethodInfo;

    private static void OnModLoaded(Assembly assembly)
    {
        Monitor.Log("[ModFixPlugin] Start UnlockableBundlesModFix");
        asm = assembly;

        var harmony = new Harmony("SDWModFixes.UnlockableBundlesModFix");
        try
        {
            Mod_InventoryPage_Type = asm.GetType("Unlockable_Bundles.Lib._InventoryPage");
            Mod_Constructor_Postfix_MethodInfo = AccessTools.Method(Mod_InventoryPage_Type, "Constructor_Postfix");

            harmony.Patch(
                original: AccessTools.Method(typeof(GameMenu), "setupMenus"),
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
        if (__instance.pages.Count == 0)
            return;

        var inventoryPage = __instance.pages[0] as InventoryPage;
        var menu = inventoryPage.inventory;

        //prepare state
        inventoryPage.organizeButton = menu.organizeButton;
        inventoryPage.junimoNoteIcon = __instance.junimoNoteIcon;

        //ready
        Mod_Constructor_Postfix_MethodInfo.Invoke(null, [inventoryPage]);

        //restore
        inventoryPage.organizeButton = inventoryPage.junimoNoteIcon = null;
    }
}
