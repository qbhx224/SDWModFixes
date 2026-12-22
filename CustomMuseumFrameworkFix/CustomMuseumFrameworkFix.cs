using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;

namespace SDWModFixes;

/// <summary>
/// Fixes Custom Museum Framework (Spiderbuttons.CMF) Harmony transpiler crashes on Android:
/// Android's ItemGrabMenu.receiveLeftClick checks Utility.IsNormalObjectAtParentSheetIndex(heldItem, "(O)326")
/// instead of PC 1.6's local QualifiedItemId string, causing CMF's LostBookPatches transpiler to emit
/// an invalid `ldloc.s NULL` instruction and abort CMF.Entry().
/// </summary>
public sealed class CustomMuseumFrameworkFix : IMobileFixPlugin
{
    private const string CmfDll = "CustomMuseumFramework.dll";

    private static IMonitor? _monitor;
    private static MethodInfo? _gotLostBookFromMenu;
    private static MethodInfo? _vanillaDonationTrigger;

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        _monitor = registry.Monitor;
        registry.RegisterOnModLoaded(CmfDll, asm => OnCmfLoaded(registry, asm));
    }

    private static void OnCmfLoaded(IMobileFixRegistry registry, Assembly asm)
    {
        IMonitor monitor = registry.Monitor;
        Harmony harmony = registry.CreateHarmony("SDWModFixes.CustomMuseumFrameworkFix");

        Type? lostBookPatches = asm.GetType("CustomMuseumFramework.Patches.LostBookPatches");
        if (lostBookPatches != null)
        {
            _gotLostBookFromMenu = AccessTools.Method(
                lostBookPatches,
                "gotLostBookFromMenu",
                [typeof(string), typeof(ItemGrabMenu), typeof(int), typeof(int)]);

            MethodInfo? itemGrabTranspiler = AccessTools.Method(lostBookPatches, "ItemGrabMenu_receiveLeftClick_Transpiler");
            if (itemGrabTranspiler != null)
            {
                harmony.Patch(
                    itemGrabTranspiler,
                    prefix: new HarmonyMethod(typeof(CustomMuseumFrameworkFix), nameof(BypassInvalidTranspiler_Prefix)));
                monitor.Log("[CustomMuseumFrameworkFix] Bypassed PC-specific LostBookPatches.ItemGrabMenu_receiveLeftClick_Transpiler.", LogLevel.Trace);
            }

            if (_gotLostBookFromMenu != null)
            {
                MethodInfo? receiveLeftClick = AccessTools.Method(
                    typeof(ItemGrabMenu),
                    nameof(ItemGrabMenu.receiveLeftClick),
                    [typeof(int), typeof(int), typeof(bool)]);
                if (receiveLeftClick != null)
                {
                    harmony.Patch(
                        receiveLeftClick,
                        postfix: new HarmonyMethod(typeof(CustomMuseumFrameworkFix), nameof(ItemGrabMenu_ReceiveLeftClick_Postfix)));
                    monitor.Log("[CustomMuseumFrameworkFix] Installed Android-safe ItemGrabMenu.receiveLeftClick postfix for custom lost books.", LogLevel.Trace);
                }
            }
        }

        Type? vanillaMuseumPatches = asm.GetType("CustomMuseumFramework.Patches.VanillaMuseumPatches");
        if (vanillaMuseumPatches != null)
        {
            _vanillaDonationTrigger = AccessTools.Method(vanillaMuseumPatches, "vanillaDonationTrigger", [typeof(string)]);

            MethodInfo? museumTranspiler = AccessTools.Method(vanillaMuseumPatches, "MuseumMenu_receiveLeftClick_Transpiler");
            if (museumTranspiler != null)
            {
                harmony.Patch(
                    museumTranspiler,
                    prefix: new HarmonyMethod(typeof(CustomMuseumFrameworkFix), nameof(BypassInvalidTranspiler_Prefix)));
                monitor.Log("[CustomMuseumFrameworkFix] Bypassed PC-specific VanillaMuseumPatches.MuseumMenu_receiveLeftClick_Transpiler.", LogLevel.Trace);
            }

            if (_vanillaDonationTrigger != null)
            {
                MethodInfo? museumClick = AccessTools.Method(
                    typeof(MuseumMenu),
                    nameof(MuseumMenu.receiveLeftClick),
                    [typeof(int), typeof(int), typeof(bool)]);
                if (museumClick != null)
                {
                    harmony.Patch(
                        museumClick,
                        prefix: new HarmonyMethod(typeof(CustomMuseumFrameworkFix), nameof(MuseumMenu_ReceiveLeftClick_Prefix)),
                        postfix: new HarmonyMethod(typeof(CustomMuseumFrameworkFix), nameof(MuseumMenu_ReceiveLeftClick_Postfix)));
                    monitor.Log("[CustomMuseumFrameworkFix] Installed Android-safe MuseumMenu.receiveLeftClick donation trigger.", LogLevel.Trace);
                }
            }
        }

        Type? descriptionPatches = asm.GetType("CustomMuseumFramework.Patches.DescriptionPatches");
        if (descriptionPatches != null)
        {
            MethodInfo? descPostfix = AccessTools.Method(descriptionPatches, "Postfix");
            if (descPostfix != null)
            {
                harmony.Patch(
                    descPostfix,
                    transpiler: new HarmonyMethod(typeof(CustomMuseumFrameworkFix), nameof(DescriptionPatches_Postfix_Transpiler)));
                monitor.Log("[CustomMuseumFrameworkFix] Patched DescriptionPatches.Postfix to include BindingFlags.Public for Item.getDescriptionWidth().", LogLevel.Trace);
            }
        }
    }

    private static IEnumerable<CodeInstruction> DescriptionPatches_Postfix_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        const int nonPublicInstance = (int)(BindingFlags.Instance | BindingFlags.NonPublic);
        const sbyte allInstance = (sbyte)(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        List<CodeInstruction> codes = new(instructions);
        for (int i = 0; i < codes.Count; i++)
        {
            if (codes[i].opcode == OpCodes.Ldstr && codes[i].operand is string s && s == "getDescriptionWidth")
            {
                for (int j = i + 1; j < Math.Min(i + 4, codes.Count); j++)
                {
                    if (codes[j].LoadsConstant(nonPublicInstance))
                    {
                        codes[j].opcode = OpCodes.Ldc_I4_S;
                        codes[j].operand = allInstance;
                        break;
                    }
                }
            }
        }
        return codes;
    }

    private static bool BypassInvalidTranspiler_Prefix(
        IEnumerable<CodeInstruction> instructions,
        ref IEnumerable<CodeInstruction> __result)
    {
        __result = instructions;
        return false;
    }

    private static void MuseumMenu_ReceiveLeftClick_Prefix(MuseumMenu __instance, out (string? QualifiedItemId, int PieceCount) __state)
    {
        int count = Game1.currentLocation is LibraryMuseum museum ? museum.museumPieces.Count() : -1;
        __state = (__instance?.heldItem?.QualifiedItemId, count);
    }

    private static void MuseumMenu_ReceiveLeftClick_Postfix(MuseumMenu __instance, (string? QualifiedItemId, int PieceCount) __state)
    {
        try
        {
            if (_vanillaDonationTrigger == null || string.IsNullOrEmpty(__state.QualifiedItemId) || __state.PieceCount < 0)
                return;

            if (Game1.currentLocation is LibraryMuseum museum
                && museum.museumPieces.Count() > __state.PieceCount
                && __instance?.heldItem == null)
            {
                _vanillaDonationTrigger.Invoke(null, [__state.QualifiedItemId]);
            }
        }
        catch (Exception ex)
        {
            _monitor?.LogOnce($"[CustomMuseumFrameworkFix] Error firing vanilla museum donation trigger: {ex.Message}", LogLevel.Warn);
        }
    }

    private static void ItemGrabMenu_ReceiveLeftClick_Postfix(ItemGrabMenu __instance, int x, int y)
    {
        try
        {
            Item? held = __instance?.heldItem;
            if (held == null || _gotLostBookFromMenu == null)
                return;

            string? qid = held.QualifiedItemId;
            if (!string.IsNullOrEmpty(qid))
            {
                _gotLostBookFromMenu.Invoke(null, [qid, __instance, x, y]);
            }
        }
        catch (Exception ex)
        {
            _monitor?.LogOnce($"[CustomMuseumFrameworkFix] Error handling custom lost book in ItemGrabMenu: {ex.Message}", LogLevel.Warn);
        }
    }
}
