using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Input.Touch;
using SDWModFixes.Shared;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;
using Toolbar = StardewValley.Menus.Toolbar;

namespace SDWModFixes;

/// <summary>
/// Prevents Alternative Textures' Texture Catalogue tool (<c>AlternativeTextures.CatalogueFlag</c>) from
/// hijacking every HUD / toolbar / post-close touch on Android.
/// Desktop Alternative Textures opens <c>CatalogueMenu</c> in <c>OnButtonChanged</c> whenever
/// <c>e.Held.Contains(SButton.MouseLeft)</c> without checking HUD bounds or touch release, which traps
/// mobile players because tapping the toolbar to switch items immediately re-opens <c>CatalogueMenu</c>.
/// </summary>
internal static class AlternativeTexturesToolGuard
{
    private const string AtAssemblyName = "AlternativeTextures";
    private const string ToolPatchTypeName = "AlternativeTextures.Framework.Patches.Tools.ToolPatch";
    private const string CatalogueMenuTypeName = "AlternativeTextures.Framework.UI.CatalogueMenu";
    private const long ReopenCooldownMs = 350;

    private static readonly FieldInfo? ToolbarButtonsField = AccessTools.Field(typeof(Toolbar), "buttons");
    private static readonly FieldInfo? ToolbarAlignTopField = AccessTools.Field(typeof(Toolbar), "alignTop");
    private static readonly FieldInfo? ToolbarSlotSizeField = AccessTools.Field(typeof(Toolbar), "_itemSlotSize");

    private static Harmony? PatchHarmony;
    private static IMonitor Monitor = null!;
    private static int Patched;
    private static bool WasCatalogueOpen;
    private static long LastCatalogueCloseMs;
    private static volatile bool RequireTouchRelease;

    internal static void Init(Harmony harmony, IMonitor monitor)
    {
        PatchHarmony = harmony;
        Monitor = monitor;

        AppDomain.CurrentDomain.AssemblyLoad += (_, args) => TryPatchAssembly(args.LoadedAssembly);
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            TryPatchAssembly(assembly);
    }

    private static void TryPatchAssembly(Assembly assembly)
    {
        if (PatchHarmony is null || assembly.IsDynamic || assembly.GetName().Name != AtAssemblyName)
            return;

        if (Interlocked.CompareExchange(ref Patched, 1, 0) != 0)
            return;

        try
        {
            Type? toolPatchType = assembly.GetType(ToolPatchTypeName, throwOnError: false);
            MethodInfo? useCatalogue = toolPatchType is null
                ? null
                : AccessTools.DeclaredMethod(toolPatchType, "UseTextureCatalogue", [typeof(Farmer)]);
            if (useCatalogue is null)
            {
                Interlocked.Exchange(ref Patched, 0);
                return;
            }

            var patch = new MobilePatch(PatchHarmony, Monitor, typeof(AlternativeTexturesToolGuard));
            if (patch.Apply(useCatalogue, prefix: nameof(Prefix_UseTextureCatalogue)))
                Monitor.Log("[MobileModUiFix] Patched AlternativeTextures.ToolPatch.UseTextureCatalogue for Android HUD/toolbar safety.", LogLevel.Trace);
            else
                Interlocked.Exchange(ref Patched, 0);
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref Patched, 0);
            Monitor.LogOnce($"[MobileModUiFix] Failed to patch AlternativeTextures.UseTextureCatalogue: {ex.Message}", LogLevel.Warn);
        }
    }

    internal static void ObserveTouch(TouchCollection touches)
    {
        if (RequireTouchRelease && touches.Count == 0 && Mouse.GetState().LeftButton == ButtonState.Released)
            RequireTouchRelease = false;
    }

    internal static void Update()
    {
        bool isCatalogueOpen = Game1.activeClickableMenu?.GetType().FullName == CatalogueMenuTypeName;
        if (WasCatalogueOpen && !isCatalogueOpen)
        {
            LastCatalogueCloseMs = Environment.TickCount64;
            RequireTouchRelease = true;
        }
        WasCatalogueOpen = isCatalogueOpen;
    }

    internal static void Reset()
    {
        WasCatalogueOpen = false;
        RequireTouchRelease = false;
    }

    private static bool Prefix_UseTextureCatalogue(ref bool __result)
    {
        if (Game1.activeClickableMenu is not null || !Context.IsPlayerFree || Game1.isWarping)
        {
            __result = false;
            return false;
        }

        if (RequireTouchRelease || Environment.TickCount64 - LastCatalogueCloseMs < ReopenCooldownMs)
        {
            __result = false;
            return false;
        }

        if (IsPointerOverHud())
        {
            __result = false;
            return false;
        }

        return true;
    }

    private static bool IsPointerOverHud()
    {
        if (Toolbar.toolbarPressed)
            return true;

        if (Game1.virtualJoypad is { joystickHeld: true })
            return true;

        int uiX = Game1.getMouseX(ui_scale: true);
        int uiY = Game1.getMouseY(ui_scale: true);

        if (IsPointOverToolbar(uiX, uiY))
            return true;

        if (Game1.dayTimeMoneyBox is { } clock && clock.isWithinBounds(uiX, uiY))
            return true;

        if (Game1.onScreenMenus is { } menus)
        {
            for (int i = 0; i < menus.Count; i++)
            {
                IClickableMenu? menu = menus[i];
                if (menu is not null && menu.isWithinBounds(uiX, uiY))
                    return true;
            }
        }

        return false;
    }

    private static bool IsPointOverToolbar(int uiX, int uiY)
    {
        Toolbar? toolbar = Toolbar.Instance ?? Toolbar.GetToolbar();
        if (toolbar is null)
            return false;

        if (toolbar.isWithinBounds(uiX, uiY))
            return true;

        if (ToolbarButtonsField?.GetValue(toolbar) is List<ClickableComponent> buttons)
        {
            for (int i = 0; i < buttons.Count; i++)
            {
                if (buttons[i]?.containsPoint(uiX, uiY) == true)
                    return true;
            }
        }

        int slotSize = ToolbarSlotSizeField?.GetValue(toolbar) is int s && s > 0
            ? s
            : Math.Max(Toolbar.toolBarItemWidth, Game1.maxItemSlotSize);
        if (slotSize <= 0)
            slotSize = 96;

        if (Game1.options.verticalToolbar)
        {
            int rightEdge = Game1.xEdge + Game1.toolbarPaddingX + slotSize + 24;
            if (uiX <= rightEdge)
                return true;
        }
        else
        {
            bool alignTop = ToolbarAlignTopField?.GetValue(toolbar) is true;
            if (alignTop)
            {
                if (uiY <= slotSize + 24)
                    return true;
            }
            else
            {
                if (uiY >= Game1.uiViewport.Height - slotSize - 28)
                    return true;
            }
        }

        return false;
    }
}
