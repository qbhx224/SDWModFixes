using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Input.Touch;
using SDWModFixes.Shared;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Tools;
using Toolbar = StardewValley.Menus.Toolbar;

namespace SDWModFixes;

/// <summary>
/// Adapts Alternative Textures' desktop mouse-based tools (Texture Catalogue, Paint Brush, Spray Can) to Android touch:
/// 1. Blocks <c>OnButtonChanged</c> / <c>UseTextureCatalogue</c> when tapping HUD / Toolbar / VirtualJoypad or right after closing a menu;
/// 2. Adds empty-tool auto-right-click and stationary long-press (450ms) right-click for Paint Brush (eyedropper)
///    and Spray Can (open SprayCanMenu), while keeping short-tap and drag-to-paint/spray intact without accidental overwrite.
/// </summary>
internal static class AlternativeTexturesToolGuard
{
    private const string AtAssemblyName = "AlternativeTextures";
    private const string AtModTypeName = "AlternativeTextures.AlternativeTextures";
    private const string ToolPatchTypeName = "AlternativeTextures.Framework.Patches.Tools.ToolPatch";
    private const string CatalogueMenuTypeName = "AlternativeTextures.Framework.UI.CatalogueMenu";
    private const string PaintBucketMenuTypeName = "AlternativeTextures.Framework.UI.PaintBucketMenu";
    private const string SprayCanMenuTypeName = "AlternativeTextures.Framework.UI.SprayCanMenu";

    private const string PaintBrushFlag = "AlternativeTextures.PaintBrushFlag";
    private const string SprayCanFlag = "AlternativeTextures.SprayCanFlag";
    private const string CatalogueFlag = "AlternativeTextures.CatalogueFlag";

    private const long ReopenCooldownMs = 350;
    private const long LongPressMs = 450;
    private const float DragThresholdSq = 36f * 36f;

    private static readonly FieldInfo? ToolbarButtonsField = AccessTools.Field(typeof(Toolbar), "buttons");
    private static readonly FieldInfo? ToolbarAlignTopField = AccessTools.Field(typeof(Toolbar), "alignTop");
    private static readonly FieldInfo? ToolbarSlotSizeField = AccessTools.Field(typeof(Toolbar), "_itemSlotSize");

    private static Harmony? PatchHarmony;
    private static IMonitor Monitor = null!;
    private static int Patched;

    // Cached AT methods
    private static MethodInfo? RightClickPaintBrushMethod;
    private static MethodInfo? LeftClickPaintBrushMethod;
    private static MethodInfo? RightClickSprayCanMethod;
    private static MethodInfo? LeftClickSprayCanMethod;
    private static MethodInfo? UsePaintBucketMethod;
    private static MethodInfo? UseTextureCatalogueMethod;

    // Menu close cooldown state
    private static bool WasAtMenuOpen;
    private static long LastAtMenuCloseMs;
    private static volatile bool RequireTouchRelease;
    private static bool CatalogueOpenedThisPress;

    // Pending touch state for PaintBrush / SprayCan short-tap vs drag vs long-press
    private enum PendingToolKind { None, PaintBrush, SprayCan }
    private static object? ActiveAtModInstance;
    private static GenericTool? PendingTool;
    private static PendingToolKind PendingKind;
    private static long PressStartMs;
    private static Vector2 PressScreenPos;
    private static int PressTileX;
    private static int PressTileY;
    private static bool DragMode;
    private static bool LongPressTriggered;
    private static bool IgnoreCurrentPress;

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
            Type? modType = assembly.GetType(AtModTypeName, throwOnError: false);
            Type? toolPatchType = assembly.GetType(ToolPatchTypeName, throwOnError: false);
            MethodInfo? onButtonChanged = modType is null
                ? null
                : AccessTools.DeclaredMethod(modType, "OnButtonChanged", [typeof(object), typeof(ButtonsChangedEventArgs)]);
            MethodInfo? useCatalogue = toolPatchType is null
                ? null
                : AccessTools.DeclaredMethod(toolPatchType, "UseTextureCatalogue", [typeof(Farmer)]);

            if (modType is null || toolPatchType is null || onButtonChanged is null || useCatalogue is null)
            {
                Interlocked.Exchange(ref Patched, 0);
                return;
            }

            RightClickPaintBrushMethod = AccessTools.DeclaredMethod(modType, "RightClickPaintBrush", [typeof(GenericTool), typeof(int), typeof(int)]);
            LeftClickPaintBrushMethod = AccessTools.DeclaredMethod(modType, "LeftClickPaintBrush", [typeof(GenericTool), typeof(int), typeof(int)]);
            RightClickSprayCanMethod = AccessTools.DeclaredMethod(modType, "RightClickSprayCan", [typeof(GenericTool), typeof(int), typeof(int)]);
            LeftClickSprayCanMethod = AccessTools.DeclaredMethod(modType, "LeftClickSprayCan", [typeof(GenericTool), typeof(int), typeof(int)]);
            UsePaintBucketMethod = AccessTools.DeclaredMethod(toolPatchType, "UsePaintBucket", [typeof(GameLocation), typeof(int), typeof(int), typeof(Farmer), typeof(bool)]);
            UseTextureCatalogueMethod = useCatalogue;

            var patch = new MobilePatch(PatchHarmony, Monitor, typeof(AlternativeTexturesToolGuard));
            bool ok = patch.Apply(useCatalogue, prefix: nameof(Prefix_UseTextureCatalogue))
                && patch.Apply(onButtonChanged, prefix: nameof(Prefix_OnButtonChanged));

            if (ok)
                Monitor.Log("[MobileModUiFix] Patched AlternativeTextures tools for Android HUD safety & long-press right-click.", LogLevel.Trace);
            else
                Interlocked.Exchange(ref Patched, 0);
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref Patched, 0);
            Monitor.LogOnce($"[MobileModUiFix] Failed to patch AlternativeTextures tools: {ex.Message}", LogLevel.Warn);
        }
    }

    internal static void ObserveTouch(TouchCollection touches)
    {
        bool allReleased = touches.Count == 0 && Mouse.GetState().LeftButton == ButtonState.Released;
        if (RequireTouchRelease && allReleased)
            RequireTouchRelease = false;

        if (allReleased)
        {
            if (PendingKind != PendingToolKind.None && !DragMode && !LongPressTriggered && !IgnoreCurrentPress)
            {
                // Short tap released before LongPressMs -> execute primary left-click action on original tile
                ExecuteShortTapAction();
            }
            ClearPendingPress();
            return;
        }

        if (PendingKind != PendingToolKind.None && !DragMode && !LongPressTriggered && !IgnoreCurrentPress)
        {
            Vector2 current = GetCurrentScreenPos(touches);
            if (Vector2.DistanceSquared(current, PressScreenPos) >= DragThresholdSq)
            {
                // Finger moved -> switch to continuous drag paint/spray mode and apply initial tile immediately
                DragMode = true;
                ExecuteShortTapAction();
            }
        }
    }

    internal static void Update()
    {
        string? activeMenu = Game1.activeClickableMenu?.GetType().FullName;
        bool isAtMenuOpen = activeMenu is CatalogueMenuTypeName or PaintBucketMenuTypeName or SprayCanMenuTypeName;
        if (WasAtMenuOpen && !isAtMenuOpen)
        {
            LastAtMenuCloseMs = Environment.TickCount64;
            RequireTouchRelease = true;
            ClearPendingPress();
        }
        WasAtMenuOpen = isAtMenuOpen;

        if (isAtMenuOpen || Game1.activeClickableMenu is not null || !Context.IsPlayerFree)
        {
            if (PendingKind != PendingToolKind.None)
                ClearPendingPress();
            return;
        }

        if (PendingKind != PendingToolKind.None
            && !DragMode
            && !LongPressTriggered
            && !IgnoreCurrentPress
            && Environment.TickCount64 - PressStartMs >= LongPressMs)
        {
            LongPressTriggered = true;
            ExecuteRightClickAction(ActiveAtModInstance, PendingTool, PendingKind, PressTileX, PressTileY);
        }
    }

    internal static void Reset()
    {
        WasAtMenuOpen = false;
        RequireTouchRelease = false;
        ClearPendingPress();
    }

    private static void ClearPendingPress()
    {
        PendingKind = PendingToolKind.None;
        PendingTool = null;
        DragMode = false;
        LongPressTriggered = false;
        IgnoreCurrentPress = false;
        CatalogueOpenedThisPress = false;
    }

    private static bool Prefix_UseTextureCatalogue(ref bool __result)
    {
        if (ShouldBlockToolActivation())
        {
            __result = false;
            return false;
        }

        return true;
    }

    private static bool Prefix_OnButtonChanged(object __instance, ButtonsChangedEventArgs e)
    {
        if (Game1.activeClickableMenu is not null)
            return true;

        if (Game1.player?.CurrentTool is not GenericTool tool)
            return true;

        bool isCatalogue = tool.modData.ContainsKey(CatalogueFlag);
        bool isPaintBrush = !isCatalogue && tool.modData.ContainsKey(PaintBrushFlag);
        bool isSprayCan = !isCatalogue && !isPaintBrush && tool.modData.ContainsKey(SprayCanFlag);
        if (!isCatalogue && !isPaintBrush && !isSprayCan)
            return true;

        bool isPressed = e.Pressed.Contains(SButton.MouseLeft);
        bool isHeld = e.Held.Contains(SButton.MouseLeft);
        if (!isPressed && !isHeld)
            return false;

        if (IgnoreCurrentPress)
            return false;

        if (ShouldBlockToolActivation())
        {
            IgnoreCurrentPress = true;
            return false;
        }

        if (isCatalogue)
        {
            if (CatalogueOpenedThisPress)
                return false;

            CatalogueOpenedThisPress = true;
            try
            {
                UseTextureCatalogueMethod?.Invoke(null, [Game1.player]);
            }
            catch (Exception ex)
            {
                Monitor.LogOnce($"[MobileModUiFix] Failed opening AlternativeTextures catalogue: {ex.GetBaseException().Message}", LogLevel.Warn);
            }
            return false;
        }

        int xTile = (int)e.Cursor.Tile.X * 64;
        int yTile = (int)e.Cursor.Tile.Y * 64;
        PendingToolKind kind = isPaintBrush ? PendingToolKind.PaintBrush : PendingToolKind.SprayCan;

        // If this press already triggered long-press or started on HUD, suppress further OnButtonChanged calls until release
        if (IgnoreCurrentPress || LongPressTriggered)
            return false;

        // If already in drag mode (user swiping across tiles), let AT's original OnButtonChanged handle continuous painting/spraying
        if (DragMode && PendingKind == kind && ReferenceEquals(PendingTool, tool))
            return true;

        // Fresh press: check if tool is empty -> immediately perform right-click action (eyedropper / open SprayCanMenu)
        if (PendingKind == PendingToolKind.None)
        {
            ActiveAtModInstance = __instance;
            if ((kind == PendingToolKind.PaintBrush && IsPaintBrushEmpty(tool))
                || (kind == PendingToolKind.SprayCan && IsSprayCanEmpty()))
            {
                LongPressTriggered = true;
                PendingKind = kind;
                PendingTool = tool;
                ExecuteRightClickAction(__instance, tool, kind, xTile, yTile);
                return false;
            }

            // Filled tool: defer primary action briefly so a stationary long-press can trigger right-click without overwriting the target
            PendingKind = kind;
            PendingTool = tool;
            PressStartMs = Environment.TickCount64;
            PressScreenPos = new Vector2(Game1.getMouseX(ui_scale: true), Game1.getMouseY(ui_scale: true));
            PressTileX = xTile;
            PressTileY = yTile;
            DragMode = false;
            LongPressTriggered = false;
            return false;
        }

        // Still waiting for short-tap release, drag threshold, or long-press timer
        return false;
    }

    private static bool IsPaintBrushEmpty(GenericTool tool)
        => !tool.modData.TryGetValue(PaintBrushFlag, out string? value) || string.IsNullOrEmpty(value);

    private static bool IsSprayCanEmpty()
    {
        if (Game1.player?.modData is null
            || !Game1.player.modData.TryGetValue("Stardew.Default", out string? json)
            || string.IsNullOrWhiteSpace(json))
            return true;

        string trimmed = json.Trim();
        return trimmed == "{}" || trimmed == "null";
    }

    private static void ExecuteShortTapAction()
    {
        object? mod = ActiveAtModInstance;
        GenericTool? tool = PendingTool;
        PendingToolKind kind = PendingKind;
        if (mod is null || tool is null || Game1.activeClickableMenu is not null || !Context.IsPlayerFree)
            return;

        try
        {
            if (kind == PendingToolKind.PaintBrush)
                LeftClickPaintBrushMethod?.Invoke(mod, [tool, PressTileX, PressTileY]);
            else if (kind == PendingToolKind.SprayCan)
                LeftClickSprayCanMethod?.Invoke(mod, [tool, PressTileX, PressTileY]);
        }
        catch (Exception ex)
        {
            Monitor.LogOnce($"[MobileModUiFix] AlternativeTextures primary action failed: {ex.GetBaseException().Message}", LogLevel.Warn);
        }
    }

    private static void ExecuteRightClickAction(object? mod, GenericTool? tool, PendingToolKind kind, int xTile, int yTile)
    {
        if (mod is null || tool is null || Game1.activeClickableMenu is not null || !Context.IsPlayerFree)
            return;

        try
        {
            if (kind == PendingToolKind.PaintBrush)
            {
                RightClickPaintBrushMethod?.Invoke(mod, [tool, xTile, yTile]);
            }
            else if (kind == PendingToolKind.SprayCan)
            {
                if (RightClickSprayCanMethod?.Invoke(mod, [tool, xTile, yTile]) is true)
                {
                    UsePaintBucketMethod?.Invoke(null, [Game1.player.currentLocation, xTile, yTile, Game1.player, true]);
                }
            }
        }
        catch (Exception ex)
        {
            Monitor.LogOnce($"[MobileModUiFix] AlternativeTextures right-click action failed: {ex.GetBaseException().Message}", LogLevel.Warn);
        }
    }

    private static Vector2 GetCurrentScreenPos(TouchCollection touches)
    {
        if (touches.Count > 0)
            return DeferredTouch.ToMenuPosition(touches[0].Position);
        return new Vector2(Game1.getMouseX(ui_scale: true), Game1.getMouseY(ui_scale: true));
    }

    private static bool ShouldBlockToolActivation()
    {
        if (Game1.activeClickableMenu is not null || !Context.IsPlayerFree || Game1.isWarping)
            return true;

        if (RequireTouchRelease || Environment.TickCount64 - LastAtMenuCloseMs < ReopenCooldownMs)
            return true;

        return IsPointerOverHud();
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
            int maxHudW = (int)(Game1.uiViewport.Width * 0.7f);
            int maxHudH = (int)(Game1.uiViewport.Height * 0.7f);
            for (int i = 0; i < menus.Count; i++)
            {
                IClickableMenu? menu = menus[i];
                if (menu is null || menu.width <= 0 || menu.height <= 0)
                    continue;
                // Ignore full-screen transparent overlay containers so they never swallow world taps.
                if (menu.width >= maxHudW || menu.height >= maxHudH)
                    continue;
                if (menu.isWithinBounds(uiX, uiY))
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
