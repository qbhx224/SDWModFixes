using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input.Touch;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Menus;

namespace SDWModFixes;

/// <summary>
/// Self-developed Stardew-styled floating virtual key overlay powered by <see cref="IMobileFixRegistry"/> v2.
/// Uses native Stardew Valley wooden parchment frames (<c>IClickableMenu.drawTextureBox</c>),
/// Mod-bound auto-visibility (e.g., CJB -> P), Tap/Hold/Toggle/Chord keys, 1:1 uiViewport touch isolation,
/// clean long-press on the keyboard icon to enter drag-layout Edit Mode (with rectangular Save / Reset / Cancel bar),
/// and shareable <c>SDWKEY1:</c> presets editable from ReSDW Launcher.
/// </summary>
public sealed class ScreenKeyOverlayPlugin : IMobileFixPlugin
{
    public int ApiVersion => 2;

    private const int TogglePillSizeBase = 64;
    private const double LongPressEditSeconds = 0.55;
    private const int TapDebounceTicks = 6; // ~100ms anti-double-trigger guard (inspired by VirtualKeyboard)

    // Native Game1.menuTexture parchment 9-slice frame (0, 256, 60x60; 12px border + 36x36 light parchment center).
    // Matches Stardew's crisp native menu boxes, gives high contrast for Game1.textColor, and auto-adapts to UI recolor mods.
    private const int MenuBoxSrcX = 0;
    private const int MenuBoxSrcY = 256;
    private const int MenuBoxSrcSize = 60;
    private const int MenuBoxSrcBorder = 12;
    private const int MenuBoxSrcInner = MenuBoxSrcSize - MenuBoxSrcBorder * 2;
    private static readonly Color PressedTint = new(226, 208, 178);
    private static readonly Color ToggleActiveInk = new(165, 36, 22);
    private static readonly Color TextHighlightTint = new(255, 245, 222);

    private static IMobileFixRegistry Registry = null!;
    private static IMonitor Monitor = null!;
    private static string PluginDir = string.Empty;

    private static ScreenKeyConfig Config = new();
    private static ScreenKeyPreset ActivePreset = new();
    private static List<RuntimeKeyButton> Buttons = [];
    private static readonly Queue<SButton[]> PendingTapFrames = new();
    private static readonly HashSet<int> DrainingTouchIds = [];
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> PendingHudNotices = new();
    private static volatile bool CommandPromptOpen;
    private static string LastConsoleCommand = string.Empty;

    private static bool IsCollapsed;
    private static bool IsEditMode;
    private static bool ModsEvaluated;
    private static bool GmcmInitialized;
    private static int TicksAfterLaunch;
    private static int LastViewportW;
    private static int LastViewportH;
    private static int LastToolbarInsetLeft;
    private static int LastToolbarInsetTop;
    private static IClickableMenu? LastActiveMenu;
    private static int LastTogglePressTick = -100;
    private static readonly Dictionary<string, int> LastButtonPressTicks = new(StringComparer.OrdinalIgnoreCase);

    // Cached reflection members for Android Toolbar safe-area detection
    private static readonly FieldInfo? VerticalToolbarField = AccessTools.Field(typeof(Options), "verticalToolbar");
    private static readonly FieldInfo? ToolbarPaddingXField = AccessTools.Field(typeof(Game1), "toolbarPaddingX");
    private static readonly FieldInfo? ToolbarAlignTopField = AccessTools.Field(typeof(StardewValley.Menus.Toolbar), "alignTop");
    private static readonly PropertyInfo? ToolbarItemSlotSizeProp = AccessTools.Property(typeof(StardewValley.Menus.Toolbar), "itemSlotSize");
    private static readonly FieldInfo? ToolbarHeightField = AccessTools.Field(typeof(StardewValley.Menus.Toolbar), "toolbarHeight");

    // Layout rects in Game1.uiViewport coordinates
    private static Rectangle TogglePillBounds;
    private static Rectangle EditBarBounds;
    private static Rectangle EditSaveBtnBounds;
    private static Rectangle EditResetBtnBounds;
    private static Rectangle EditCancelBtnBounds;

    // Touch / drag state
    private static int ToggleTouchId = -1;
    private static long ToggleTouchStartTicks;
    private static Vector2 ToggleTouchStartPos;
    private static bool ToggleLongPressTriggered;
    private static bool DraggingTogglePill;
    private static Vector2 ToggleDragOffset;

    private static int EditBarTouchId = -1;
    private static int ActiveEditBarAction; // 1=save, 2=reset, 3=cancel

    private static RuntimeKeyButton? DraggingButton;
    private static Vector2 DragOffset;

    // Snapshot for clean Cancel inside Edit Mode
    private static float SavedToggleX;
    private static float SavedToggleY;
    private static Dictionary<string, (float X, float Y)>? SavedButtonRatios;

    public void Init(IMobileFixRegistry registry)
    {
        Registry = registry;
        Monitor = registry.Monitor;
        PluginDir = NormalizePluginDataDir(registry.GetPluginDirectory(this), "ScreenKeyOverlay");

        ScreenKeyPresetStore.EnsureSeeded(PluginDir, Monitor);
        ReloadPresetAndButtons(evaluateMods: false);

        if (!Config.Enabled)
        {
            Monitor.Log("[ScreenKeyOverlay] Disabled via config.json.");
            return;
        }

        IsCollapsed = Config.StartCollapsed;
        registry.RegisterOnCorePatched(ApplyPatches);
        registry.RegisterOnGameUpdating(OnGameUpdating);
        registry.OnRenderedStep += OnRenderedStep;
        registry.OnLifecycleChanged += OnLifecycleChanged;
    }

    private static void ApplyPatches(Harmony _)
    {
        try
        {
            Harmony harmony = Registry.CreateHarmony("SDWModFixes.ScreenKeyOverlay");

            MethodInfo? touchGetState = AccessTools.Method(typeof(TouchPanel), nameof(TouchPanel.GetState), Type.EmptyTypes);
            if (touchGetState is not null)
            {
                harmony.Patch(
                    original: touchGetState,
                    postfix: new HarmonyMethod(typeof(ScreenKeyOverlayPlugin), nameof(Postfix_TouchPanel_GetState))
                );
            }

            Monitor.Log($"[ScreenKeyOverlay] Active (preset='{ActivePreset.Id}', style='stardew', buttons={Buttons.Count}, opacity={Config.Opacity:F2}).");
        }
        catch (Exception ex)
        {
            Monitor.Log($"[ScreenKeyOverlay] Patch initialization failed: {ex}", LogLevel.Error);
        }
    }

    private static void OnLifecycleChanged(AndroidLifecycleEvent evt)
    {
        if (evt is AndroidLifecycleEvent.AppPause or AndroidLifecycleEvent.WindowDeactivated)
        {
            ResetTransientTouchState(clearDraining: true);
        }
        else if (evt == AndroidLifecycleEvent.AppResume)
        {
            if (IsEditMode)
                ExitEditMode(save: false);
            ReloadPresetAndButtons(evaluateMods: Context.IsGameLaunched);
            if (Context.IsGameLaunched && GmcmInitialized)
                RefreshFromGmcm(persistIfChanged: true);
            LastViewportW = 0;
        }
    }

    private static void ReloadPresetAndButtons(bool evaluateMods)
    {
        Config = ScreenKeyPresetStore.LoadConfig(PluginDir, Monitor);
        ActivePreset = ScreenKeyPresetStore.LoadPreset(PluginDir, Config.ActivePresetId, Monitor);

        Dictionary<string, ScreenKeyButtonSpec> merged = new(StringComparer.OrdinalIgnoreCase);
        List<ScreenKeyButtonSpec> ordered = [];

        foreach (ScreenKeyButtonSpec b in ActivePreset.Buttons)
        {
            if (string.IsNullOrWhiteSpace(b.Id))
                continue;
            merged[b.Id] = b;
            ordered.Add(b);
        }

        foreach (ScreenKeyButtonSpec custom in Config.CustomButtons)
        {
            if (string.IsNullOrWhiteSpace(custom.Id))
                continue;
            if (merged.ContainsKey(custom.Id))
            {
                int idx = ordered.FindIndex(x => string.Equals(x.Id, custom.Id, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                    ordered[idx] = custom;
                merged[custom.Id] = custom;
            }
            else
            {
                merged[custom.Id] = custom;
                ordered.Add(custom);
            }
        }

        List<RuntimeKeyButton> next = new(ordered.Count);
        foreach (ScreenKeyButtonSpec spec in ordered)
        {
            if (!spec.Enabled)
                continue;

            bool isSmapiCmd = ScreenKeyPresetStore.IsSmapiCommandButton(spec.Keys);
            SButton[] keys = isSmapiCmd ? [] : ScreenKeyPresetStore.ParseKeys(spec.Keys);
            if (!isSmapiCmd && keys.Length == 0)
                continue;

            bool visible = !spec.OnlyWhenModLoaded || string.IsNullOrWhiteSpace(spec.ModId);
            if (evaluateMods && spec.OnlyWhenModLoaded && !string.IsNullOrWhiteSpace(spec.ModId))
                visible = Registry.GetMod(spec.ModId) is not null;

            next.Add(new RuntimeKeyButton
            {
                Spec = spec,
                ParsedKeys = keys,
                IsSmapiCommand = isSmapiCmd,
                BaseColor = ScreenKeyPresetStore.ParseHexColor(spec.ColorHex, new Color(255, 240, 210)),
                Visible = visible
            });
        }

        Buttons = next;
        ModsEvaluated = evaluateMods;
    }

    private static bool ShouldShowOverlay()
    {
        if (!Config.Enabled)
            return false;
        if (Config.HideOnTitleScreen && !Context.IsWorldReady)
            return false;
        if (Config.HideInCutscenes && (Game1.eventUp || Game1.CurrentEvent is not null))
            return false;
        if (!IsEditMode && Config.HideInGameMenu && Game1.activeClickableMenu is GameMenu)
            return false;

        return HasAnyVisibleButton();
    }

    private static bool HasAnyVisibleButton()
    {
        for (int i = 0; i < Buttons.Count; i++)
        {
            if (Buttons[i].Visible)
                return true;
        }
        return false;
    }

    private static bool OnGameUpdating(GameTime gameTime)
    {
        if (!Config.Enabled)
            return false;

        if (!ModsEvaluated && Context.IsGameLaunched)
        {
            ModsEvaluated = true;
            int visibleCount = 0;
            for (int i = 0; i < Buttons.Count; i++)
            {
                RuntimeKeyButton btn = Buttons[i];
                if (btn.Spec.OnlyWhenModLoaded && !string.IsNullOrWhiteSpace(btn.Spec.ModId))
                    btn.Visible = Registry.GetMod(btn.Spec.ModId) is not null;
                if (btn.Visible)
                    visibleCount++;
            }
            Monitor.Log($"[ScreenKeyOverlay] Evaluated Mod bindings: {visibleCount}/{Buttons.Count} button(s) active for installed mods.");
        }

        if (Context.IsGameLaunched && !GmcmInitialized)
        {
            // Wait ~10 ticks after GameLaunched so all mods finish registering their GMCM keybinds.
            TicksAfterLaunch++;
            if (TicksAfterLaunch >= 10)
            {
                GmcmInitialized = true;
                ScreenKeyGmcmBridge.TryHookGmcmSave(Registry, Monitor, () => RefreshFromGmcm(persistIfChanged: true));
                RefreshFromGmcm(persistIfChanged: true);
            }
        }

        // Auto-collapse expanded keys whenever a game/mod menu opens so buttons never obstruct menus.
        IClickableMenu? currentMenu = Game1.activeClickableMenu;
        if (!ReferenceEquals(currentMenu, LastActiveMenu))
        {
            bool openedMenu = LastActiveMenu is null && currentMenu is not null;
            LastActiveMenu = currentMenu;
            if (openedMenu && !IsEditMode && !IsCollapsed)
            {
                IsCollapsed = true;
                ResetTransientTouchState(clearDraining: false);
            }
        }

        if (PendingTapFrames.Count > 0)
        {
            SButton[] frameKeys = PendingTapFrames.Dequeue();
            for (int i = 0; i < frameKeys.Length; i++)
                MobileInputTool.OverrideButton(frameKeys[i], true);
        }

        while (PendingHudNotices.TryDequeue(out string? notice))
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(notice))
                    Game1.addHUDMessage(new HUDMessage(notice, HUDMessage.newQuest_type));
            }
            catch { }
        }

        if (ShouldShowOverlay() && !IsEditMode)
        {
            for (int i = 0; i < Buttons.Count; i++)
            {
                RuntimeKeyButton btn = Buttons[i];
                if (!btn.Visible)
                    continue;

                bool assertDown = (btn.Spec.Mode == ScreenKeyButtonMode.Hold && btn.IsPressed)
                    || (btn.Spec.Mode == ScreenKeyButtonMode.Toggle && btn.IsToggled);
                if (assertDown)
                {
                    for (int k = 0; k < btn.ParsedKeys.Length; k++)
                        MobileInputTool.OverrideButton(btn.ParsedKeys[k], true);
                }
            }
        }

        // Long-press on the keyboard toggle button enters layout Edit Mode cleanly.
        if (ToggleTouchId != -1 && !ToggleLongPressTriggered && !IsEditMode && Config.AllowInGameDrag)
        {
            double heldSec = (Stopwatch.GetTimestamp() - ToggleTouchStartTicks) / (double)Stopwatch.Frequency;
            if (heldSec >= LongPressEditSeconds)
            {
                ToggleLongPressTriggered = true;
                EnterEditMode();
            }
        }

        return false;
    }

    private static void EnterEditMode()
    {
        if (IsEditMode)
            return;

        SavedToggleX = Config.TogglePillXRatio;
        SavedToggleY = Config.TogglePillYRatio;
        SavedButtonRatios = new Dictionary<string, (float, float)>(Buttons.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < Buttons.Count; i++)
            SavedButtonRatios[Buttons[i].Spec.Id] = (Buttons[i].Spec.XRatio, Buttons[i].Spec.YRatio);

        IsEditMode = true;
        IsCollapsed = false;
        Game1.playSound("dwop");
    }

    private static void ExitEditMode(bool save)
    {
        if (!IsEditMode)
            return;

        if (save)
        {
            PersistCurrentLayout();
            Game1.playSound("coin");
        }
        else if (SavedButtonRatios is not null)
        {
            Config.TogglePillXRatio = SavedToggleX;
            Config.TogglePillYRatio = SavedToggleY;
            for (int i = 0; i < Buttons.Count; i++)
            {
                if (SavedButtonRatios.TryGetValue(Buttons[i].Spec.Id, out (float X, float Y) pos))
                {
                    Buttons[i].Spec.XRatio = pos.X;
                    Buttons[i].Spec.YRatio = pos.Y;
                }
            }
            LastViewportW = 0;
            Game1.playSound("cancel");
        }

        IsEditMode = false;
        DraggingButton = null;
        DraggingTogglePill = false;
        SavedButtonRatios = null;
    }

    private static void ResetLayoutToPresetDefaults()
    {
        int vpW = Math.Max(640, Game1.uiViewport.Width);
        int vpH = Math.Max(360, Game1.uiViewport.Height);
        (int insetLeft, int insetTop) = GetToolbarSafeInsets();

        int startX = Math.Clamp(insetLeft + 14, 14, vpW - 120);
        int startY = Math.Clamp(insetTop + 14, 14, vpH - 120);
        Config.TogglePillXRatio = (float)startX / vpW;
        Config.TogglePillYRatio = (float)startY / vpH;

        int pillSize = (int)MathF.Round(TogglePillSizeBase * Config.GlobalScale);
        int cursorX = startX;
        int cursorY = startY + pillSize + 12;
        int maxRowX = vpW - 16;
        int rowHeight = 0;

        for (int i = 0; i < Buttons.Count; i++)
        {
            RuntimeKeyButton btn = Buttons[i];
            (int btnW, int btnH) = MeasureButtonPixelSize(btn);
            if (cursorX > startX && cursorX + btnW > maxRowX)
            {
                cursorX = startX;
                cursorY += Math.Max(rowHeight, btnH) + 10;
                rowHeight = 0;
            }

            int clampedX = Math.Clamp(cursorX, insetLeft + 8, Math.Max(insetLeft + 8, vpW - btnW - 8));
            int clampedY = Math.Clamp(cursorY, insetTop + 8, Math.Max(insetTop + 8, vpH - btnH - 8));
            btn.Spec.XRatio = (float)clampedX / vpW;
            btn.Spec.YRatio = (float)clampedY / vpH;

            if (btn.Visible)
            {
                cursorX = clampedX + btnW + 10;
                rowHeight = Math.Max(rowHeight, btnH);
            }
        }

        LastViewportW = 0;
        Game1.playSound("smallSelect");
    }

    private static (int InsetLeft, int InsetTop) GetToolbarSafeInsets()
    {
        int insetLeft = 6;
        int insetTop = 6;
        try
        {
            bool vertical = VerticalToolbarField is not null && Game1.options is not null
                && Convert.ToBoolean(VerticalToolbarField.GetValue(Game1.options));
            int padX = ToolbarPaddingXField is not null
                ? Convert.ToInt32(ToolbarPaddingXField.GetValue(null))
                : 0;

            if (Game1.onScreenMenus is not null)
            {
                foreach (IClickableMenu menu in Game1.onScreenMenus)
                {
                    if (menu is not StardewValley.Menus.Toolbar tb)
                        continue;

                    bool alignTop = ToolbarAlignTopField is not null && Convert.ToBoolean(ToolbarAlignTopField.GetValue(tb));
                    int slotSize = ToolbarItemSlotSizeProp is not null ? Convert.ToInt32(ToolbarItemSlotSizeProp.GetValue(tb)) : 64;
                    int tbHeight = ToolbarHeightField is not null ? Convert.ToInt32(ToolbarHeightField.GetValue(tb)) : 96;

                    if (vertical)
                        insetLeft = Math.Clamp(padX + slotSize + 12, 6, Math.Max(6, Game1.uiViewport.Width / 3));
                    else if (alignTop)
                        insetTop = Math.Clamp(tbHeight + 10, 6, Math.Max(6, Game1.uiViewport.Height / 3));
                    break;
                }
            }
        }
        catch
        {
            // Keep minimal safe margins if toolbar reflection fails.
        }
        return (insetLeft, insetTop);
    }

    private static (int Width, int Height) MeasureButtonPixelSize(RuntimeKeyButton btn)
    {
        int baseSize = Math.Clamp((int)MathF.Round(btn.Spec.SizePx * Config.GlobalScale), 48, 150);
        SpriteFont? font = Game1.smallFont;
        if (font is null)
            return (baseSize, baseSize);

        string keyHint = btn.IsSmapiCommand ? "CMD" : string.Join("+", btn.Spec.Keys);
        string rawLabel = DisplayLabel(btn.Spec, keyHint);
        string label = ResolveRenderableLabel(font, rawLabel, keyHint);
        if (string.IsNullOrEmpty(label))
            return (baseSize, baseSize);

        try
        {
            Vector2 measured = font.MeasureString(label);
            // Render near 1:1 native smallFont scale so Chinese/Latin labels stay razor-sharp without downscale blur.
            float targetScale = Math.Clamp(0.95f * Config.GlobalScale, 0.78f, 1.25f);
            int border = Math.Clamp((int)MathF.Round(10f * Config.GlobalScale), 7, 14);
            int desiredHeight = (int)MathF.Ceiling(measured.Y * targetScale) + border * 2 + 8;
            int height = Math.Clamp(Math.Max(baseSize, desiredHeight), 48, 150);

            int desiredWidth = (int)MathF.Ceiling(measured.X * targetScale) + border * 2 + 16;
            int minWidth = height; // keep single-char keys clean and square
            int maxWidth = Math.Clamp((int)MathF.Round(baseSize * 4.2f), minWidth, 420);
            int width = Math.Clamp(desiredWidth, minWidth, maxWidth);
            return (width, height);
        }
        catch
        {
            return (baseSize, baseSize);
        }
    }

    private static void EnsureLayout(int viewportW, int viewportH)
    {
        if (viewportW <= 0 || viewportH <= 0)
            return;
        (int insetLeft, int insetTop) = GetToolbarSafeInsets();
        if (viewportW == LastViewportW && viewportH == LastViewportH
            && insetLeft == LastToolbarInsetLeft && insetTop == LastToolbarInsetTop)
            return;

        LastViewportW = viewportW;
        LastViewportH = viewportH;
        LastToolbarInsetLeft = insetLeft;
        LastToolbarInsetTop = insetTop;

        int pillSize = (int)MathF.Round(TogglePillSizeBase * Config.GlobalScale);
        int pillX = Math.Clamp((int)(Config.TogglePillXRatio * viewportW), insetLeft, Math.Max(insetLeft, viewportW - pillSize - 6));
        int pillY = Math.Clamp((int)(Config.TogglePillYRatio * viewportH), insetTop, Math.Max(insetTop, viewportH - pillSize - 6));
        TogglePillBounds = new Rectangle(pillX, pillY, pillSize, pillSize);

        // Clean rectangular top Edit Mode toolbar (Save / Reset / Cancel)
        int barW = Math.Min(450, viewportW - 40);
        int barH = 66;
        int barX = (viewportW - barW) / 2;
        int barY = 12;
        EditBarBounds = new Rectangle(barX, barY, barW, barH);

        int padX = 16;
        int gap = 10;
        int btnW = (barW - padX * 2 - gap * 2) / 3;
        int btnH = 42;
        int btnY = barY + (barH - btnH) / 2;
        EditSaveBtnBounds = new Rectangle(barX + padX, btnY, btnW, btnH);
        EditResetBtnBounds = new Rectangle(barX + padX + btnW + gap, btnY, btnW, btnH);
        EditCancelBtnBounds = new Rectangle(barX + padX + (btnW + gap) * 2, btnY, btnW, btnH);

        for (int i = 0; i < Buttons.Count; i++)
        {
            RuntimeKeyButton btn = Buttons[i];
            (int w, int h) = MeasureButtonPixelSize(btn);
            int x = Math.Clamp((int)(btn.Spec.XRatio * viewportW), 6, Math.Max(6, viewportW - w - 6));
            int y = Math.Clamp((int)(btn.Spec.YRatio * viewportH), 6, Math.Max(6, viewportH - h - 6));
            btn.Bounds = new Rectangle(x, y, w, h);
        }
    }

    private static void Postfix_TouchPanel_GetState(ref TouchCollection __result)
    {
        if (__result.Count == 0)
        {
            if (HasAnyActiveOverlayTouch() || DrainingTouchIds.Count > 0)
                ResetTransientTouchState(clearDraining: true);
            return;
        }

        if (DrainingTouchIds.Count > 0)
        {
            // Prune any draining touch IDs that disappeared without delivering Released/Invalid.
            List<int>? stale = null;
            foreach (int id in DrainingTouchIds)
            {
                bool found = false;
                for (int i = 0; i < __result.Count; i++)
                {
                    if (__result[i].Id == id)
                    {
                        found = true;
                        break;
                    }
                }
                if (!found)
                    (stale ??= []).Add(id);
            }
            if (stale is not null)
            {
                for (int i = 0; i < stale.Count; i++)
                    DrainingTouchIds.Remove(stale[i]);
            }
        }

        bool allowNewTouches = ShouldShowOverlay();
        int uiW = Game1.uiViewport.Width;
        int uiH = Game1.uiViewport.Height;
        if (uiW <= 0 || uiH <= 0)
            return;

        if (allowNewTouches)
            EnsureLayout(uiW, uiH);

        int dispW = TouchPanel.DisplayWidth > 0 ? TouchPanel.DisplayWidth : (Game1.graphics?.GraphicsDevice?.Viewport.Width ?? uiW);
        int dispH = TouchPanel.DisplayHeight > 0 ? TouchPanel.DisplayHeight : (Game1.graphics?.GraphicsDevice?.Viewport.Height ?? uiH);
        float scaleX = dispW > 0 ? (float)uiW / dispW : 1f;
        float scaleY = dispH > 0 ? (float)uiH / dispH : 1f;

        bool anyClaimed = false;
        for (int i = 0; i < __result.Count; i++)
        {
            TouchLocation tl = __result[i];
            Vector2 pos = new(tl.Position.X * scaleX, tl.Position.Y * scaleY);
            if (IsTouchOwnedOrHitsOverlay(tl, pos, allowNewTouches))
            {
                anyClaimed = true;
                break;
            }
        }

        if (!anyClaimed)
            return;

        List<TouchLocation>? passThrough = null;
        for (int i = 0; i < __result.Count; i++)
        {
            TouchLocation tl = __result[i];
            Vector2 pos = new(tl.Position.X * scaleX, tl.Position.Y * scaleY);
            if (HandleOverlayTouch(tl, pos, uiW, uiH, allowNewTouches))
                continue;

            (passThrough ??= new List<TouchLocation>(__result.Count)).Add(tl);
        }

        __result = passThrough is null || passThrough.Count == 0
            ? default
            : new TouchCollection(passThrough.ToArray());
    }

    private static bool IsTouchOwnedOrHitsOverlay(TouchLocation tl, Vector2 pos, bool allowNewTouches)
    {
        if (DrainingTouchIds.Contains(tl.Id))
            return true;

        // Consume all screen touches in Edit Mode so dragging/tapping empty space never moves the farmer or swings tools.
        if (IsEditMode)
            return true;

        if (tl.Id == ToggleTouchId || tl.Id == EditBarTouchId)
            return true;

        Point pt = new((int)pos.X, (int)pos.Y);
        if (allowNewTouches && tl.State == TouchLocationState.Pressed)
        {
            if (IsEditMode && EditBarBounds.Contains(pt))
                return true;
            if (TogglePillBounds.Contains(pt))
                return true;
        }

        for (int i = 0; i < Buttons.Count; i++)
        {
            RuntimeKeyButton btn = Buttons[i];
            if (tl.Id == btn.ActiveTouchId
                || (allowNewTouches && !IsCollapsed && btn.Visible && tl.State == TouchLocationState.Pressed && btn.Bounds.Contains(pt)))
                return true;
        }

        return false;
    }

    private static bool HandleOverlayTouch(TouchLocation tl, Vector2 pos, int vpW, int vpH, bool allowNewTouches)
    {
        if (DrainingTouchIds.Contains(tl.Id))
        {
            if (tl.State is TouchLocationState.Released or TouchLocationState.Invalid)
                DrainingTouchIds.Remove(tl.Id);
            return true;
        }

        Point pt = new((int)pos.X, (int)pos.Y);

        // 0. Rectangular Edit-mode top toolbar (Save / Reset / Cancel)
        if (IsEditMode && (tl.Id == EditBarTouchId
            || (allowNewTouches && EditBarTouchId == -1 && tl.State == TouchLocationState.Pressed && EditBarBounds.Contains(pt))))
        {
            switch (tl.State)
            {
                case TouchLocationState.Pressed:
                    EditBarTouchId = tl.Id;
                    ActiveEditBarAction = EditSaveBtnBounds.Contains(pt) ? 1
                        : EditResetBtnBounds.Contains(pt) ? 2
                        : EditCancelBtnBounds.Contains(pt) ? 3
                        : 0;
                    break;
                case TouchLocationState.Released:
                case TouchLocationState.Invalid:
                    int action = ActiveEditBarAction;
                    EditBarTouchId = -1;
                    ActiveEditBarAction = 0;
                    if (action == 1 && EditSaveBtnBounds.Contains(pt))
                        ExitEditMode(save: true);
                    else if (action == 2 && EditResetBtnBounds.Contains(pt))
                        ResetLayoutToPresetDefaults();
                    else if (action == 3 && EditCancelBtnBounds.Contains(pt))
                        ExitEditMode(save: false);
                    break;
            }
            return true;
        }

        // 1. The keyboard toggle moves the whole layout in edit mode.
        if (tl.Id == ToggleTouchId
            || (allowNewTouches && ToggleTouchId == -1 && tl.State == TouchLocationState.Pressed && TogglePillBounds.Contains(pt)))
        {
            switch (tl.State)
            {
                case TouchLocationState.Pressed:
                    ToggleTouchId = tl.Id;
                    ToggleTouchStartTicks = Stopwatch.GetTimestamp();
                    ToggleTouchStartPos = pos;
                    ToggleLongPressTriggered = false;
                    if (IsEditMode)
                    {
                        DraggingTogglePill = true;
                        ToggleDragOffset = new Vector2(pos.X - TogglePillBounds.X, pos.Y - TogglePillBounds.Y);
                    }
                    break;

                case TouchLocationState.Moved:
                    if (IsEditMode && DraggingTogglePill)
                    {
                        MoveLayoutGroup(pos - ToggleDragOffset, vpW, vpH);
                        ToggleLongPressTriggered = true;
                    }
                    else if (Vector2.DistanceSquared(pos, ToggleTouchStartPos) > 225f)
                    {
                        ToggleLongPressTriggered = true;
                    }
                    break;

                case TouchLocationState.Released:
                case TouchLocationState.Invalid:
                    if (!IsEditMode && !ToggleLongPressTriggered)
                    {
                        int nowTick = Game1.ticks;
                        if (nowTick - LastTogglePressTick > TapDebounceTicks)
                        {
                            LastTogglePressTick = nowTick;
                            IsCollapsed = !IsCollapsed;
                            Game1.playSound("smallSelect");
                        }
                    }
                    ToggleTouchId = -1;
                    DraggingTogglePill = false;
                    ToggleLongPressTriggered = false;
                    break;
            }
            return true;
        }

        // 2. Action buttons handling
        for (int i = 0; i < Buttons.Count; i++)
        {
            RuntimeKeyButton btn = Buttons[i];
            bool match = tl.Id == btn.ActiveTouchId
                || (allowNewTouches && !IsCollapsed && btn.Visible && btn.ActiveTouchId == -1
                    && tl.State == TouchLocationState.Pressed && btn.Bounds.Contains(pt));
            if (!match)
                continue;

            switch (tl.State)
            {
                case TouchLocationState.Pressed:
                    btn.ActiveTouchId = tl.Id;
                    btn.IsPressed = true;
                    if (IsEditMode)
                    {
                        DraggingButton = btn;
                        DragOffset = new Vector2(pos.X - btn.Bounds.X, pos.Y - btn.Bounds.Y);
                    }
                    else
                    {
                        TriggerButtonPress(btn);
                    }
                    break;

                case TouchLocationState.Moved:
                    if (IsEditMode && ReferenceEquals(DraggingButton, btn))
                    {
                        int newX = Math.Clamp((int)(pos.X - DragOffset.X), 6, Math.Max(6, vpW - btn.Bounds.Width - 6));
                        int newY = Math.Clamp((int)(pos.Y - DragOffset.Y), 6, Math.Max(6, vpH - btn.Bounds.Height - 6));
                        btn.Bounds = new Rectangle(newX, newY, btn.Bounds.Width, btn.Bounds.Height);
                        btn.Spec.XRatio = (float)newX / Math.Max(1, vpW);
                        btn.Spec.YRatio = (float)newY / Math.Max(1, vpH);
                    }
                    break;

                case TouchLocationState.Released:
                case TouchLocationState.Invalid:
                    btn.ActiveTouchId = -1;
                    btn.IsPressed = false;
                    if (ReferenceEquals(DraggingButton, btn))
                        DraggingButton = null;
                    if (tl.State == TouchLocationState.Released && !IsEditMode
                        && Config.AutoCollapseAfterPress && btn.Spec.Mode == ScreenKeyButtonMode.Tap)
                        IsCollapsed = true;
                    break;
            }
            return true;
        }

        return IsEditMode;
    }

    private static void MoveLayoutGroup(Vector2 desiredPillPosition, int viewportWidth, int viewportHeight)
    {
        Rectangle group = TogglePillBounds;
        foreach (RuntimeKeyButton button in Buttons)
        {
            if (button.Visible)
                group = Rectangle.Union(group, button.Bounds);
        }

        int desiredDx = (int)desiredPillPosition.X - TogglePillBounds.X;
        int desiredDy = (int)desiredPillPosition.Y - TogglePillBounds.Y;
        int minDx = 6 - group.Left;
        int maxDx = viewportWidth - 6 - group.Right;
        int minDy = 6 - group.Top;
        int maxDy = viewportHeight - 6 - group.Bottom;
        int dx = minDx <= maxDx ? Math.Clamp(desiredDx, minDx, maxDx) : 0;
        int dy = minDy <= maxDy ? Math.Clamp(desiredDy, minDy, maxDy) : 0;
        if (dx == 0 && dy == 0)
            return;

        TogglePillBounds.Offset(dx, dy);
        Config.TogglePillXRatio = (float)TogglePillBounds.X / viewportWidth;
        Config.TogglePillYRatio = (float)TogglePillBounds.Y / viewportHeight;

        float dxRatio = (float)dx / viewportWidth;
        float dyRatio = (float)dy / viewportHeight;
        foreach (RuntimeKeyButton button in Buttons)
        {
            if (button.Visible)
            {
                button.Bounds.Offset(dx, dy);
                button.Spec.XRatio = (float)button.Bounds.X / viewportWidth;
                button.Spec.YRatio = (float)button.Bounds.Y / viewportHeight;
            }
            else
            {
                button.Spec.XRatio = Math.Clamp(button.Spec.XRatio + dxRatio, 0.01f, 0.92f);
                button.Spec.YRatio = Math.Clamp(button.Spec.YRatio + dyRatio, 0.01f, 0.92f);
            }
        }
    }

    private static void TriggerButtonPress(RuntimeKeyButton btn)
    {
        if (btn.IsSmapiCommand)
        {
            int nowTick = Game1.ticks;
            if (LastButtonPressTicks.TryGetValue(btn.Spec.Id, out int lastTick) && nowTick - lastTick <= TapDebounceTicks)
                return;
            LastButtonPressTicks[btn.Spec.Id] = nowTick;
            OpenSmapiCommandPrompt();
            return;
        }

        switch (btn.Spec.Mode)
        {
            case ScreenKeyButtonMode.Tap:
                int nowTick = Game1.ticks;
                if (LastButtonPressTicks.TryGetValue(btn.Spec.Id, out int lastTick) && nowTick - lastTick <= TapDebounceTicks)
                    return;
                LastButtonPressTicks[btn.Spec.Id] = nowTick;
                EnqueueTapKeys(btn.ParsedKeys);
                break;

            case ScreenKeyButtonMode.Toggle:
                btn.IsToggled = !btn.IsToggled;
                Game1.playSound("smallSelect");
                break;

            case ScreenKeyButtonMode.Hold:
                break;
        }
    }

    private static void OpenSmapiCommandPrompt()
    {
        if (CommandPromptOpen)
            return;

        try
        {
            Type? kbType = Type.GetType("Microsoft.Xna.Framework.Input.KeyboardInput, MonoGame.Framework")
                ?? AccessTools.TypeByName("Microsoft.Xna.Framework.Input.KeyboardInput");
            MethodInfo? showMethod = kbType?.GetMethod(
                "Show",
                BindingFlags.Static | BindingFlags.Public,
                binder: null,
                types: [typeof(string), typeof(string), typeof(string), typeof(bool)],
                modifiers: null);
            if (showMethod is null)
            {
                Monitor.Log("[ScreenKeyOverlay] KeyboardInput.Show is unavailable on this runtime.", LogLevel.Warn);
                return;
            }

            if (showMethod.Invoke(null, [UiText.Pick("SMAPI 调试命令", "SMAPI 偵錯命令", "SMAPI Commands"), UiText.Pick("输入命令（如 help / world_settime 0900 / patch summary）", "輸入命令（如 help / world_settime 0900 / patch summary）", "Enter a command (e.g. help, world_settime 0900, patch summary)"), LastConsoleCommand, false]) is not Task<string?> task)
                return;

            CommandPromptOpen = true;
            _ = task.ContinueWith(t =>
            {
                CommandPromptOpen = false;
                if (t.IsCanceled || t.IsFaulted)
                    return;

                string? raw = t.Result?.Trim();
                if (string.IsNullOrWhiteSpace(raw))
                    return;

                LastConsoleCommand = raw;
                try
                {
                    MobileCommandTool.SendCommand(raw);
                    Monitor.Log($"[ScreenKeyOverlay] Dispatched SMAPI command: {raw}", LogLevel.Info);
                    PendingHudNotices.Enqueue(string.Format(UiText.Pick("已发送命令：{0}", "已傳送命令：{0}", "Command sent: {0}"), raw));
                }
                catch (Exception ex)
                {
                    Monitor.Log($"[ScreenKeyOverlay] Failed dispatching SMAPI command '{raw}': {ex.Message}", LogLevel.Warn);
                }
            }, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            CommandPromptOpen = false;
            Monitor.Log($"[ScreenKeyOverlay] Failed opening SMAPI command prompt: {ex.Message}", LogLevel.Warn);
        }
    }

    private static void OnRenderedStep(MobileRenderStep step)
    {
        if (step != MobileRenderStep.Overlays || !ShouldShowOverlay())
            return;

        SpriteBatch? sb = Game1.spriteBatch;
        Texture2D? pixel = Game1.staminaRect;
        SpriteFont? font = Game1.smallFont;
        int uiW = Game1.uiViewport.Width;
        int uiH = Game1.uiViewport.Height;
        if (sb is null || pixel is null || font is null || uiW <= 0 || uiH <= 0)
            return;

        EnsureLayout(uiW, uiH);

        try
        {
            float boxAlpha = Math.Clamp(Config.Opacity + 0.16f, 0.55f, 1f);
            Texture2D? menuTex = Game1.menuTexture;
            Color inkColor = Game1.textColor;

            // 1. Crisp parchment keyboard toggle button (with physical press-down shift)
            bool togglePressed = ToggleTouchId != -1;
            Rectangle toggleRect = TogglePillBounds;
            if (togglePressed && !IsEditMode)
            {
                toggleRect.Y += 2;
                toggleRect.Height = Math.Max(1, toggleRect.Height - 2);
            }
            Color toggleTint = IsEditMode
                ? new Color(255, 228, 146)
                : (togglePressed
                    ? PressedTint * Math.Max(boxAlpha, 0.96f)
                    : (IsCollapsed ? new Color(242, 236, 226) * (boxAlpha * 0.78f) : Color.White * boxAlpha));

            Rectangle toggleInner = DrawParchmentButton(sb, menuTex, toggleRect, toggleTint, drawHighlightOutline: IsEditMode);
            DrawMiniKeyboardGlyph(sb, pixel, toggleInner, inkColor * (IsCollapsed ? 0.85f : 0.98f));

            // 2. Expanded Virtual Key Buttons (crisp Stardew menu parchment + near-1:1 high-contrast text)
            if (!IsCollapsed)
            {
                for (int i = 0; i < Buttons.Count; i++)
                {
                    RuntimeKeyButton btn = Buttons[i];
                    if (!btn.Visible)
                        continue;

                    bool pressed = btn.IsPressed && !IsEditMode;
                    Rectangle drawRect = btn.Bounds;
                    if (pressed)
                    {
                        drawRect.Y += 2;
                        drawRect.Height = Math.Max(1, drawRect.Height - 2);
                    }

                    Color tint;
                    if (IsEditMode)
                        tint = new Color(255, 238, 174);
                    else if (pressed)
                        tint = PressedTint * Math.Max(boxAlpha, 0.98f);
                    else if (btn.IsToggled)
                        tint = new Color(255, 232, 162) * Math.Max(boxAlpha, 0.96f);
                    else
                        tint = Color.Lerp(Color.White, btn.BaseColor, 0.08f) * boxAlpha;

                    Rectangle btnInner = DrawParchmentButton(sb, menuTex, drawRect, tint, drawHighlightOutline: IsEditMode);

                    string keyHint = btn.IsSmapiCommand ? "CMD" : string.Join("+", btn.Spec.Keys);
                    string rawLabel = DisplayLabel(btn.Spec, keyHint);
                    string label = ResolveRenderableLabel(font, rawLabel, keyHint);
                    DrawButtonLabel(sb, font, btnInner, label, btn.Spec.Mode == ScreenKeyButtonMode.Toggle && btn.IsToggled, pressed);
                }
            }

            // 3. Edit Mode clean rectangular Stardew mobile wooden top toolbar (Save / Reset / Cancel)
            if (IsEditMode)
            {
                IClickableMenu.drawTextureBox(
                    sb,
                    EditBarBounds.X, EditBarBounds.Y, EditBarBounds.Width, EditBarBounds.Height,
                    Color.White * 0.98f
                );

                DrawStardewBarButton(sb, font, menuTex, EditSaveBtnBounds, new Color(195, 245, 195), ActiveEditBarAction == 1, ResolveRenderableLabel(font, UiText.Pick("保存布局", "儲存配置", "Save layout"), "SAVE"));
                DrawStardewBarButton(sb, font, menuTex, EditResetBtnBounds, new Color(255, 232, 175), ActiveEditBarAction == 2, ResolveRenderableLabel(font, UiText.Pick("恢复默认", "恢復預設", "Reset"), "RESET"));
                DrawStardewBarButton(sb, font, menuTex, EditCancelBtnBounds, Color.White, ActiveEditBarAction == 3, ResolveRenderableLabel(font, UiText.Pick("取消", "取消", "Cancel"), "CANCEL"));
            }
        }
        catch
        {
            // Never crash game render loop
        }
    }

    private static Rectangle DrawParchmentButton(SpriteBatch sb, Texture2D? menuTex, Rectangle rect, Color tint, bool drawHighlightOutline)
    {
        Rectangle inner;
        if (menuTex is null || menuTex.IsDisposed)
        {
            IClickableMenu.drawTextureBox(sb, rect.X, rect.Y, rect.Width, rect.Height, tint);
            int pad = Math.Max(8, Math.Min(rect.Width, rect.Height) / 6);
            inner = new Rectangle(rect.X + pad, rect.Y + pad, Math.Max(1, rect.Width - pad * 2), Math.Max(1, rect.Height - pad * 2));
        }
        else
        {
            int maxBorder = Math.Max(5, Math.Min(rect.Width, rect.Height) / 3);
            int b = Math.Clamp((int)MathF.Round(10f * Config.GlobalScale), 7, Math.Min(14, maxBorder));
            int dMW = Math.Max(1, rect.Width - b * 2);
            int dMH = Math.Max(1, rect.Height - b * 2);

            const int sB = MenuBoxSrcBorder;
            const int sM = MenuBoxSrcInner;
            const int sRight = MenuBoxSrcX + MenuBoxSrcSize - sB;
            const int sBottom = MenuBoxSrcY + MenuBoxSrcSize - sB;

            // 9-slice using Game1.menuTexture (0, 256, 60, 60) for crisp borders and clean light parchment interior
            sb.Draw(menuTex, new Rectangle(rect.X, rect.Y, b, b), new Rectangle(MenuBoxSrcX, MenuBoxSrcY, sB, sB), tint);
            sb.Draw(menuTex, new Rectangle(rect.X + b, rect.Y, dMW, b), new Rectangle(MenuBoxSrcX + sB, MenuBoxSrcY, sM, sB), tint);
            sb.Draw(menuTex, new Rectangle(rect.X + b + dMW, rect.Y, b, b), new Rectangle(sRight, MenuBoxSrcY, sB, sB), tint);

            sb.Draw(menuTex, new Rectangle(rect.X, rect.Y + b, b, dMH), new Rectangle(MenuBoxSrcX, MenuBoxSrcY + sB, sB, sM), tint);
            sb.Draw(menuTex, new Rectangle(rect.X + b, rect.Y + b, dMW, dMH), new Rectangle(MenuBoxSrcX + sB, MenuBoxSrcY + sB, sM, sM), tint);
            sb.Draw(menuTex, new Rectangle(rect.X + b + dMW, rect.Y + b, b, dMH), new Rectangle(sRight, MenuBoxSrcY + sB, sB, sM), tint);

            sb.Draw(menuTex, new Rectangle(rect.X, rect.Y + b + dMH, b, b), new Rectangle(MenuBoxSrcX, sBottom, sB, sB), tint);
            sb.Draw(menuTex, new Rectangle(rect.X + b, rect.Y + b + dMH, dMW, b), new Rectangle(MenuBoxSrcX + sB, sBottom, sM, sB), tint);
            sb.Draw(menuTex, new Rectangle(rect.X + b + dMW, rect.Y + b + dMH, b, b), new Rectangle(sRight, sBottom, sB, sB), tint);

            inner = new Rectangle(rect.X + b, rect.Y + b, dMW, dMH);
        }

        if (drawHighlightOutline && Game1.staminaRect is not null)
        {
            const int bw = 2;
            Color gold = new(255, 215, 70);
            sb.Draw(Game1.staminaRect, new Rectangle(rect.X, rect.Y, rect.Width, bw), gold);
            sb.Draw(Game1.staminaRect, new Rectangle(rect.X, rect.Bottom - bw, rect.Width, bw), gold);
            sb.Draw(Game1.staminaRect, new Rectangle(rect.X, rect.Y, bw, rect.Height), gold);
            sb.Draw(Game1.staminaRect, new Rectangle(rect.Right - bw, rect.Y, bw, rect.Height), gold);
        }

        return inner;
    }

    private static void DrawStardewBarButton(SpriteBatch sb, SpriteFont font, Texture2D? menuTex, Rectangle rect, Color tint, bool pressed, string text)
    {
        Rectangle r = rect;
        if (pressed)
        {
            r.Y += 2;
            r.Height = Math.Max(1, r.Height - 2);
        }

        Color effectiveTint = pressed
            ? (tint == Color.White ? PressedTint : tint * 0.85f)
            : tint;

        Rectangle inner = DrawParchmentButton(sb, menuTex, r, effectiveTint, drawHighlightOutline: false);

        Vector2 size = font.MeasureString(text);
        float scale = Math.Clamp(MathF.Min((inner.Width - 6f) / MathF.Max(1f, size.X), (inner.Height - 2f) / MathF.Max(1f, size.Y)), 0.50f, 0.90f);
        Vector2 pos = new(
            MathF.Round(inner.X + (inner.Width - size.X * scale) * 0.5f),
            MathF.Round(inner.Y + (inner.Height - size.Y * scale) * 0.5f)
        );
        sb.DrawString(font, text, pos, Game1.textColor, 0f, Vector2.Zero, scale, SpriteEffects.None, 1f);
    }

    private static void DrawButtonLabel(SpriteBatch sb, SpriteFont font, Rectangle innerRect, string label, bool toggleActive, bool pressed)
    {
        if (string.IsNullOrEmpty(label))
            return;

        Vector2 textSize = font.MeasureString(label);
        float maxW = Math.Max(8f, innerRect.Width - 6f);
        float maxH = Math.Max(8f, innerRect.Height - 4f);
        float preferredMax = Math.Clamp(1.05f * Config.GlobalScale, 0.85f, 1.35f);
        float scale = MathF.Min(preferredMax, MathF.Min(maxW / MathF.Max(1f, textSize.X), maxH / MathF.Max(1f, textSize.Y)));
        scale = Math.Clamp(scale, 0.45f, preferredMax);

        // Snap to integer pixels so CJK & Latin glyphs stay sharp on mobile screens.
        Vector2 pos = new(
            MathF.Round(innerRect.X + (innerRect.Width - textSize.X * scale) * 0.5f),
            MathF.Round(innerRect.Y + (innerRect.Height - textSize.Y * scale) * 0.5f)
        );
        float textAlpha = pressed ? 1f : 0.98f;
        Color ink = (toggleActive ? ToggleActiveInk : Game1.textColor) * textAlpha;
        sb.DrawString(font, label, new Vector2(pos.X + 1f, pos.Y + 1f), TextHighlightTint * 0.42f, 0f, Vector2.Zero, scale, SpriteEffects.None, 1f);
        sb.DrawString(font, label, pos, ink, 0f, Vector2.Zero, scale, SpriteEffects.None, 1f);
    }

    private static void DrawMiniKeyboardGlyph(SpriteBatch sb, Texture2D pixel, Rectangle innerRect, Color tint)
    {
        int kw = Math.Clamp((int)(innerRect.Width * 0.78f), 20, Math.Max(20, innerRect.Width - 4));
        int kh = Math.Clamp((int)(innerRect.Height * 0.56f), 14, Math.Max(14, innerRect.Height - 4));
        int x0 = innerRect.X + (innerRect.Width - kw) / 2;
        int y0 = innerRect.Y + (innerRect.Height - kh) / 2;

        sb.Draw(pixel, new Rectangle(x0, y0, kw, 2), tint);
        sb.Draw(pixel, new Rectangle(x0, y0 + kh - 2, kw, 2), tint);
        sb.Draw(pixel, new Rectangle(x0, y0, 2, kh), tint);
        sb.Draw(pixel, new Rectangle(x0 + kw - 2, y0, 2, kh), tint);

        int keyW = Math.Max(3, (kw - 12) / 3);
        int keyH = Math.Max(3, (kh - 8) / 2);
        int topY = y0 + 4;
        for (int i = 0; i < 3; i++)
            sb.Draw(pixel, new Rectangle(x0 + 4 + i * (keyW + 2), topY, keyW, keyH), tint);
        sb.Draw(pixel, new Rectangle(x0 + 6, y0 + kh - keyH - 3, kw - 12, keyH), tint);
    }

    // Resolve only the stock labels at display time, without rewriting a saved layout.
    private static string DisplayLabel(ScreenKeyButtonSpec button, string keyHint) =>
        (button.Id, button.Label) switch
        {
            ("builtin-emote", "表情" or "Emote") => UiText.Pick("表情", "表情", "Emote"),
            ("builtin-smapi-cmd", "命令" or "指令" or "Command") => UiText.Pick("命令", "指令", "Command"),
            _ => string.IsNullOrWhiteSpace(button.Label) ? keyHint : button.Label
        };

    private static string ResolveRenderableLabel(SpriteFont font, string preferred, string fallback)
    {
        if (CanRender(font, preferred))
            return preferred;
        if (CanRender(font, fallback))
            return fallback;
        return "?";
    }

    private static bool CanRender(SpriteFont font, string text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        var chars = font.Characters;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r' || ch == '\n')
                continue;
            if (!chars.Contains(ch))
                return false;
        }
        return true;
    }

    private static string NormalizePluginDataDir(string? rawDir, string canonicalFolderName)
    {
        if (string.IsNullOrWhiteSpace(rawDir))
            return string.Empty;

        string trimmed = rawDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(Path.GetFileName(trimmed), "ModFixes", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(trimmed, canonicalFolderName);

        return trimmed;
    }

    private static void RefreshFromGmcm(bool persistIfChanged)
    {
        if (!ScreenKeyGmcmBridge.IsGmcmLoaded(Registry))
            return;

        if (!ScreenKeyGmcmBridge.TryCollectFromGmcm(Registry, Monitor, out DiscoveredHotkeyDocument doc))
            return;

        ScreenKeyPresetStore.SaveDiscoveredHotkeys(PluginDir, doc, Monitor);
        Monitor.Log($"[ScreenKeyOverlay] Captured {doc.Entries.Count} GMCM keybind(s) across loaded mods.");

        int changed = ScreenKeyGmcmBridge.SyncButtonsWithGmcm(Buttons, doc, Monitor);
        if (changed > 0 && persistIfChanged)
            PersistCurrentLayout();
    }

    private static void PersistCurrentLayout()
    {
        ScreenKeyPresetStore.SaveConfig(PluginDir, Config, Monitor);
        ScreenKeyPresetStore.SavePreset(PluginDir, ActivePreset, Monitor);
    }

    private static void EnqueueTapKeys(SButton[] keys)
    {
        if (keys.Length == 0)
            return;

        if (keys.Length > 1)
        {
            List<SButton>? modifiers = null;
            bool hasNonModifier = false;
            for (int i = 0; i < keys.Length; i++)
            {
                if (IsModifierButton(keys[i]))
                    (modifiers ??= []).Add(keys[i]);
                else
                    hasNonModifier = true;
            }

            // Stage modifier keys 1 tick before the main key so mods checking Game1.oldKBState
            // or held modifiers recognize chords identically to physical/virtual keyboards.
            if (modifiers is not null && hasNonModifier)
                PendingTapFrames.Enqueue(modifiers.ToArray());
        }

        PendingTapFrames.Enqueue(keys);
    }

    private static bool IsModifierButton(SButton button)
    {
        return button is SButton.LeftShift or SButton.RightShift
            or SButton.LeftControl or SButton.RightControl
            or SButton.LeftAlt or SButton.RightAlt;
    }

    private static bool HasAnyActiveOverlayTouch()
    {
        if (ToggleTouchId != -1 || EditBarTouchId != -1)
            return true;
        for (int i = 0; i < Buttons.Count; i++)
        {
            if (Buttons[i].ActiveTouchId != -1 || Buttons[i].IsPressed)
                return true;
        }
        return false;
    }

    private static void ResetTransientTouchState(bool clearDraining)
    {
        if (clearDraining)
        {
            DrainingTouchIds.Clear();
        }
        else
        {
            // Keep swallowing any finger currently held on our overlay until it lifts, so
            // auto-collapsing when a mod menu opens never leaks a Moved/Released touch into
            // the newly opened menu (which would trigger click-outside-to-close menus like EasyValley).
            if (ToggleTouchId != -1)
                DrainingTouchIds.Add(ToggleTouchId);
            if (EditBarTouchId != -1)
                DrainingTouchIds.Add(EditBarTouchId);
            for (int i = 0; i < Buttons.Count; i++)
            {
                if (Buttons[i].ActiveTouchId != -1)
                    DrainingTouchIds.Add(Buttons[i].ActiveTouchId);
            }
        }

        ToggleTouchId = -1;
        ToggleLongPressTriggered = false;
        DraggingTogglePill = false;
        EditBarTouchId = -1;
        ActiveEditBarAction = 0;
        DraggingButton = null;
        PendingTapFrames.Clear();

        for (int i = 0; i < Buttons.Count; i++)
        {
            Buttons[i].ActiveTouchId = -1;
            Buttons[i].IsPressed = false;
        }
    }
}
