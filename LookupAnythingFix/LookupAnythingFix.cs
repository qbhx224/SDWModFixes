using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Input.Touch;
using SDWModFixes.Shared;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Menus;

namespace SDWModFixes;

public sealed class LookupAnythingFix : IMobileFixPlugin
{
    private const string ModNamespace = "Pathoschild.Stardew.LookupAnything";
    private const int DragThreshold = 14;
    private const int LongPressTolerance = 24;
    private const int ArrowTouchSize = 48;
    private static readonly FieldInfo? GlobalMatrix = AccessTools.Field(typeof(SpriteBatch), "globalMatrix");
    private static readonly MethodInfo? ShowKeyboard = AccessTools.Method(typeof(TextBox), "ShowAndroidKeyboard", Type.EmptyTypes);
    private static readonly MethodInfo? HideStatusBar = AccessTools.Method(typeof(TextBox), "HideStatusBar", Type.EmptyTypes);
    private static readonly DeferredTouch Touch = new();
    private static IMonitor Monitor = null!;
    private static LookupAnythingFixConfig Config = new();
    private static ScrollMenu? LookupMenu;
    private static ScrollMenu? SearchMenu;
    private static FieldInfo? SearchBox;
    private static FieldInfo? SearchResultArea;
    private static FieldInfo? IsFirstSearchTick;
    private static TextBox? OpenKeyboardBox;
    private static WeakReference<object>? ModEntry;
    private static MethodInfo? ShowLookup;
    private static object? ForceCheck;
    private static bool AimModeActive;
    private static int ResetTouch;
    private static TouchMode Gesture;
    private static IClickableMenu? ScrollingMenu;
    private static float ScrollAnchorY;
    private static bool Dragged;
    private static long PressStarted;
    [ThreadStatic] private static LookupCoordinates? TargetOverride;
    [ThreadStatic] private static DrawClip Clip;

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        Monitor = registry.Monitor;
        Config = ReadConfig(registry.GetPluginDirectory(this));
        var patch = new MobilePatch(registry.CreateHarmony("SDWModFixes.LookupAnythingFix"), Monitor, typeof(LookupAnythingFix));
        registry.RegisterOnModLoaded(DllNames.LookupAnything, asm => OnModLoaded(asm, patch));
        registry.OnRenderedStep += DrawAimHint;
        registry.OnLifecycleChanged += OnLifecycleChanged;
    }

    private static LookupAnythingFixConfig ReadConfig(string? directory)
    {
        if (directory is null)
            return new();

        string path = Path.Combine(directory, "config.json");
        if (!File.Exists(path))
            return new();

        try
        {
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                AllowTrailingCommas = true,
                ReadCommentHandling = JsonCommentHandling.Skip
            };
            LookupAnythingFixConfig config = JsonSerializer.Deserialize<LookupAnythingFixConfig>(File.ReadAllText(path), options) ?? new();
            config.LongPressMs = Math.Clamp(config.LongPressMs, 200, 1500);
            return config;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Monitor.Log($"[LookupAnythingFix] Couldn't read config.json: {ex.Message}", LogLevel.Warn);
            return new();
        }
    }

    private static void OnModLoaded(Assembly asm, MobilePatch patch)
    {
        if (asm.GetType($"{ModNamespace}.Components.LookupMenu") is { } lookup)
            LookupMenu = new ScrollMenu(lookup);

        if (asm.GetType($"{ModNamespace}.Components.SearchMenu") is { } search)
        {
            SearchMenu = new ScrollMenu(search);
            SearchBox = AccessTools.Field(search, "SearchTextbox");
            SearchResultArea = AccessTools.Field(search, "SearchResultArea");
            IsFirstSearchTick = AccessTools.Field(search, "IsFirstTick");
            if (SearchBox is not null && IsFirstSearchTick is not null
                && patch.Apply(AccessTools.DeclaredMethod(search, "SelectSearchBox", Type.EmptyTypes), prefix: nameof(Prefix_SelectSearchBox)))
            {
                patch.Apply(AccessTools.DeclaredMethod(search, nameof(IClickableMenu.update), [typeof(GameTime)]), postfix: nameof(Postfix_SearchUpdate));
            }
        }

        if (LookupMenu is { } lookupMembers)
            patch.Apply(AccessTools.DeclaredMethod(lookupMembers.Type, "UpdateLayout", Type.EmptyTypes), postfix: nameof(Postfix_UpdateLayout));
        if (SearchMenu is { } searchMembers)
            patch.Apply(AccessTools.DeclaredMethod(searchMembers.Type, "UpdateLayout", Type.EmptyTypes), postfix: nameof(Postfix_UpdateLayout));

        RegisterClipping(patch);
        if (patch.Apply(AccessTools.Method(typeof(TouchPanel), nameof(TouchPanel.GetState), Type.EmptyTypes), postfix: nameof(Postfix_GetTouchState)))
            RegisterLookupTarget(asm, patch);
    }

    private static void RegisterClipping(MobilePatch patch)
    {
        if (GlobalMatrix is null || (LookupMenu is null && SearchMenu is null))
            return;

        Type? hooks = typeof(IMobileFixPlugin).Assembly.GetType("StardewModdingAPI.Framework.SModHooks");
        if (hooks is null || !patch.Apply(AccessTools.DeclaredMethod(hooks, "TryDrawMenu", [typeof(IClickableMenu), typeof(Action)]),
                prefix: nameof(Prefix_DrawMenu), finalizer: nameof(Finalizer_DrawMenu)))
            return;

        if (patch.Apply(AccessTools.PropertySetter(typeof(GraphicsDevice), nameof(GraphicsDevice.ScissorRectangle)), prefix: nameof(Prefix_SetScissor)))
            patch.Apply(AccessTools.PropertyGetter(typeof(GraphicsDevice), nameof(GraphicsDevice.ScissorRectangle)), postfix: nameof(Postfix_GetScissor));
    }

    private static void RegisterLookupTarget(Assembly asm, MobilePatch patch)
    {
        if ((!Config.EnableAimMode && !Config.EnableLongPress)
            || asm.GetType($"{ModNamespace}.ModEntry") is not { } entry
            || asm.GetType($"{ModNamespace}.Framework.LookupCursorMode") is not { IsEnum: true } mode
            || asm.GetType($"{ModNamespace}.GameHelper") is not { } helper
            || asm.GetType($"{ModNamespace}.Framework.TargetFactory") is not { } targets
            || !Enum.TryParse(mode, "ForceCheck", out object? forceCheck)
            || AccessTools.DeclaredMethod(entry, "ShowLookup", [mode]) is not { } show)
            return;

        if (!patch.Apply(AccessTools.DeclaredMethod(helper, "GetScreenCoordinatesFromCursor", Type.EmptyTypes), postfix: nameof(Postfix_CursorPosition))
            || !patch.Apply(AccessTools.DeclaredMethod(targets, "GetTargetFromScreenCoordinate", [typeof(GameLocation), typeof(Vector2), typeof(Vector2)]),
                prefix: nameof(Prefix_WorldTarget))
            || !patch.Apply(AccessTools.DeclaredMethod(entry, nameof(Mod.Entry), [typeof(IModHelper)]), postfix: nameof(Postfix_ModEntry)))
            return;

        ShowLookup = show;
        ForceCheck = forceCheck;
        if (Config.EnableAimMode)
            patch.Apply(AccessTools.DeclaredMethod(entry, "ToggleLookup", [mode]), prefix: nameof(Prefix_ToggleLookup));
    }

    private static bool Prefix_SelectSearchBox(object __instance)
    {
        if (SearchBox?.GetValue(__instance) is not TextBox search)
            return true;

        if (IsFirstSearchTick?.GetValue(__instance) is true)
        {
            search.Selected = false;
            return false;
        }
        if (KeyboardInput.IsVisible || Game1.textEntry is not null)
            return false;

        search.Selected = true;
        OpenKeyboardBox = search;
        try
        {
            if (ShowKeyboard is not null)
            {
                ShowKeyboard.Invoke(search, null);
                return false;
            }
        }
        catch (TargetInvocationException ex)
        {
            Monitor.LogOnce($"[LookupAnythingFix] Android keyboard failed: {ex.InnerException?.Message ?? ex.Message}", LogLevel.Debug);
        }

        Game1.showTextEntry(search);
        return false;
    }

    private static void Postfix_SearchUpdate() => RestoreStatusBar();

    private static void RestoreStatusBar()
    {
        if (OpenKeyboardBox is not { } search || KeyboardInput.IsVisible || Game1.textEntry is not null)
            return;

        OpenKeyboardBox = null;
        try
        {
            HideStatusBar?.Invoke(search, null);
        }
        catch (TargetInvocationException ex)
        {
            Monitor.LogOnce($"[LookupAnythingFix] Couldn't restore fullscreen after text entry: {ex.InnerException?.Message ?? ex.Message}", LogLevel.Debug);
        }
    }

    private static void Prefix_DrawMenu(IClickableMenu __0, out (bool Entered, DrawClip Previous) __state)
    {
        __state = (true, Clip);
        Clip = new DrawClip { Active = GetScrollMenu(__0) is not null };
    }

    private static void Finalizer_DrawMenu((bool Entered, DrawClip Previous) __state)
    {
        if (__state.Entered)
            Clip = __state.Previous;
    }

    private static void Prefix_SetScissor(GraphicsDevice __instance, ref Rectangle __0)
    {
        if (!Clip.Active)
            return;

        if (ReferenceEquals(Clip.Device, __instance) && __0 == Clip.Restore)
        {
            Clip.Device = null;
            return;
        }
        if (GlobalMatrix?.GetValue(null) is not Matrix matrix || matrix == Matrix.Identity)
            return;

        Vector2 topLeft = Vector2.Transform(new Vector2(__0.Left, __0.Top), matrix);
        Vector2 bottomRight = Vector2.Transform(new Vector2(__0.Right, __0.Bottom), matrix);
        if (!float.IsFinite(topLeft.X) || !float.IsFinite(topLeft.Y) || !float.IsFinite(bottomRight.X) || !float.IsFinite(bottomRight.Y))
            return;

        Rectangle viewport = __instance.Viewport.Bounds;
        int left = (int)Math.Clamp(MathF.Floor(Math.Min(topLeft.X, bottomRight.X)), viewport.Left, viewport.Right);
        int top = (int)Math.Clamp(MathF.Floor(Math.Min(topLeft.Y, bottomRight.Y)), viewport.Top, viewport.Bottom);
        int right = (int)Math.Clamp(MathF.Ceiling(Math.Max(topLeft.X, bottomRight.X)), viewport.Left, viewport.Right);
        int bottom = (int)Math.Clamp(MathF.Ceiling(Math.Max(topLeft.Y, bottomRight.Y)), viewport.Top, viewport.Bottom);

        if (!ReferenceEquals(Clip.Device, __instance))
            Clip.Restore = __instance.ScissorRectangle;
        Clip.Device = __instance;
        Clip.Logical = __0;
        Clip.Physical = right > left && bottom > top ? new Rectangle(left, top, right - left, bottom - top) : viewport;
        __0 = Clip.Physical;
    }

    private static void Postfix_GetScissor(GraphicsDevice __instance, ref Rectangle __result)
    {
        // LookupMenu reads this back for layout. MonoGame applies the clip from its backing field.
        if (ReferenceEquals(Clip.Device, __instance) && __result == Clip.Physical)
            __result = Clip.Logical;
    }

    private static ScrollMenu? GetScrollMenu(IClickableMenu? menu)
    {
        if (LookupMenu?.Matches(menu) == true)
            return LookupMenu;
        return SearchMenu?.Matches(menu) == true ? SearchMenu : null;
    }

    private static void Postfix_UpdateLayout(IClickableMenu __instance)
    {
        if (GetScrollMenu(__instance) is not { } members
            || members.Up?.GetValue(__instance) is not ClickableComponent up
            || members.Down?.GetValue(__instance) is not ClickableComponent down)
            return;

        up.bounds.Width = Math.Max(up.bounds.Width, ArrowTouchSize);
        down.bounds.Width = Math.Max(down.bounds.Width, ArrowTouchSize);
        up.bounds.Height = Math.Max(up.bounds.Height, ArrowTouchSize);
        down.bounds.Height = Math.Max(down.bounds.Height, ArrowTouchSize);
        int top = Math.Max(0, __instance.yPositionOnScreen);
        int bottom = Math.Min(Game1.uiViewport.Height, __instance.yPositionOnScreen + __instance.height);
        up.bounds.Y = Math.Clamp(up.bounds.Y, top, Math.Max(top, bottom - up.bounds.Height - down.bounds.Height));
        down.bounds.Y = Math.Clamp(down.bounds.Y, up.bounds.Bottom, Math.Max(up.bounds.Bottom, bottom - down.bounds.Height));
    }

    private static bool IsScrollableContent(IClickableMenu menu, ScrollMenu members, Vector2 position)
    {
        Point point = new((int)position.X, (int)position.Y);
        if (menu.upperRightCloseButton?.bounds.Contains(point) == true
            || (members.Up?.GetValue(menu) is ClickableComponent up && up.bounds.Contains(point))
            || (members.Down?.GetValue(menu) is ClickableComponent down && down.bounds.Contains(point)))
            return false;

        if (ReferenceEquals(members, SearchMenu))
        {
            if (SearchBox?.GetValue(menu) is TextBox search
                && new Rectangle(search.X, search.Y, search.Width, search.Height).Contains(point))
                return false;
            if (SearchResultArea?.GetValue(menu) is Rectangle results)
                return results.Contains(point);
        }
        return menu.isWithinBounds(point.X, point.Y);
    }

    private static void Postfix_ModEntry(object __instance) => ModEntry = new WeakReference<object>(__instance);

    private static bool Prefix_ToggleLookup(object __instance)
    {
        if (!Context.IsWorldReady || ModEntry?.TryGetTarget(out object? mod) != true || !ReferenceEquals(mod, __instance)
            || LookupMenu?.Matches(Game1.activeClickableMenu) == true)
        {
            AimModeActive = false;
            return true;
        }

        AimModeActive = !AimModeActive;
        return false;
    }

    private static void Postfix_CursorPosition(ref Vector2 __result)
    {
        if (TargetOverride is { } coordinates)
            __result = Game1.uiMode || Game1.activeClickableMenu is not null ? coordinates.UiPos : coordinates.WorldScreenPos;
    }

    private static void Prefix_WorldTarget(ref Vector2 __1, ref Vector2 __2)
    {
        if (TargetOverride is { } coordinates)
        {
            __1 = coordinates.WorldTile;
            __2 = coordinates.WorldScreenPos;
        }
    }

    private static bool TryShowLookup(Vector2 physicalPosition)
    {
        if (ModEntry?.TryGetTarget(out object? mod) != true || ShowLookup is not { } show || ForceCheck is null)
            return false;

        Viewport display = Game1.graphics.GraphicsDevice.Viewport;
        int displayWidth = TouchPanel.DisplayWidth > 0 ? TouchPanel.DisplayWidth : display.Width;
        int displayHeight = TouchPanel.DisplayHeight > 0 ? TouchPanel.DisplayHeight : display.Height;
        if (displayWidth <= 0 || displayHeight <= 0)
            return false;

        LookupCoordinates? previous = TargetOverride;
        // Keep the mod's menu and HUD hit tests in UI coordinates. World targeting has its own override.
        Game1.PushUIMode();
        try
        {
            var ui = Game1.uiViewport;
            var world = Game1.viewport;
            Vector2 normalized = new(physicalPosition.X / displayWidth, physicalPosition.Y / displayHeight);
            Vector2 uiPos = new(normalized.X * ui.Width, normalized.Y * ui.Height);
            Vector2 worldPos = new(normalized.X * world.Width, normalized.Y * world.Height);
            Vector2 tile = new(MathF.Floor((worldPos.X + world.X) / 64f), MathF.Floor((worldPos.Y + world.Y) / 64f));
            TargetOverride = new LookupCoordinates(uiPos, worldPos, tile);
            IClickableMenu? previousMenu = Game1.activeClickableMenu;
            show.Invoke(mod, [ForceCheck]);
            IClickableMenu? currentMenu = Game1.activeClickableMenu;
            return !ReferenceEquals(currentMenu, previousMenu) && LookupMenu?.Matches(currentMenu) == true;
        }
        catch (TargetInvocationException ex)
        {
            Monitor.LogOnce($"[LookupAnythingFix] Touch lookup failed: {ex.InnerException?.Message ?? ex.Message}", LogLevel.Warn);
            return false;
        }
        finally
        {
            TargetOverride = previous;
            Game1.PopUIMode();
        }
    }

    private static void DrawAimHint(MobileRenderStep step)
    {
        if (step != MobileRenderStep.Overlays || !AimModeActive || !Context.IsWorldReady
            || Game1.smallFont is not { } font || Game1.uiViewport.Width <= 32)
            return;

        string text = LocalizedContentManager.CurrentLanguageCode == LocalizedContentManager.LanguageCode.zh
            ? UiText.Pick("查询模式：轻点目标查看详情（再按一次取消）", "查詢模式：輕點目標查看詳情（再按一次取消）", "Lookup mode: tap a target for details. Press again to cancel.")
            : "Lookup mode: tap a target (press again to cancel)";
        Vector2 size = font.MeasureString(text);
        float scale = Math.Min(1f, (Game1.uiViewport.Width - 32f) / Math.Max(1f, size.X));
        int width = (int)MathF.Ceiling(size.X * scale) + 16;
        int x = (Game1.uiViewport.Width - width) / 2;
        var bar = new Rectangle(x, 8, width, (int)MathF.Ceiling(size.Y * scale) + 8);
        Game1.spriteBatch.Draw(Game1.staminaRect, bar, Color.Black * 0.65f);
        Game1.spriteBatch.DrawString(font, text, new Vector2(x + 8, bar.Y + 4), Color.White, 0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
    }

    private static void OnLifecycleChanged(AndroidLifecycleEvent evt)
    {
        if (evt is AndroidLifecycleEvent.AppPause or AndroidLifecycleEvent.WindowDeactivated)
            Interlocked.Exchange(ref ResetTouch, 1);
    }

    [HarmonyAfter(["SDWModFixes.ScreenKeyOverlay"])]
    private static void Postfix_GetTouchState(ref TouchCollection __result)
    {
        if (Interlocked.Exchange(ref ResetTouch, 0) != 0)
        {
            Touch.Reset();
            AimModeActive = false;
            ScrollingMenu = null;
        }

        if (OpenKeyboardBox is not null)
            RestoreStatusBar();
        if (Touch.DeliverRelease(ref __result))
            return;
        if (Touch.TryRead(__result, out TouchLocation touch))
        {
            switch (Gesture)
            {
                case TouchMode.Scroll:
                    UpdateScroll(ref __result, touch);
                    break;
                case TouchMode.LongPress:
                    UpdateLongPress(ref __result, touch);
                    break;
                case TouchMode.Consume:
                    Touch.Consume(ref __result, touch);
                    break;
            }
            return;
        }

        ScrollingMenu = null;
        if (!Context.IsWorldReady)
            AimModeActive = false;
        if (!DeferredTouch.TryGetSinglePress(__result, out touch) || KeyboardInput.IsVisible || Game1.textEntry is not null)
            return;

        if (AimModeActive)
        {
            AimModeActive = false;
            _ = TryShowLookup(touch.Position);
            Gesture = TouchMode.Consume;
        }
        else if (Config.EnableTouchDragScroll && DeferredTouch.FrontMenu() is { } menu
            && GetScrollMenu(menu) is { CanScroll: true } members
            && IsScrollableContent(menu, members, DeferredTouch.ToMenuPosition(touch.Position)))
        {
            Gesture = TouchMode.Scroll;
            ScrollingMenu = menu;
            ScrollAnchorY = DeferredTouch.ToMenuPosition(touch.Position).Y;
            Dragged = false;
        }
        else if (Config.EnableLongPress && ShowLookup is not null && ModEntry?.TryGetTarget(out _) == true
            && Context.IsPlayerFree && !IsOverWorldControls(DeferredTouch.ToMenuPosition(touch.Position)))
        {
            Gesture = TouchMode.LongPress;
            PressStarted = Environment.TickCount64;
        }
        else
            return;

        Touch.Start(touch);
        Touch.Consume(ref __result, touch);
    }

    private static void UpdateScroll(ref TouchCollection touches, TouchLocation touch)
    {
        if (ScrollingMenu is not { } menu || !ReferenceEquals(menu, DeferredTouch.FrontMenu()) || GetScrollMenu(menu) is not { } members)
        {
            Touch.Consume(ref touches, touch);
            return;
        }

        Vector2 position = DeferredTouch.ToMenuPosition(touch.Position);
        float distance = ScrollAnchorY - position.Y;
        Dragged |= Math.Abs(distance) > DragThreshold;
        if (Dragged)
        {
            int pixels = (int)distance;
            if (pixels != 0)
            {
                members.Scroll(menu, pixels);
                ScrollAnchorY -= pixels;
            }
        }
        else if (touch.State == TouchLocationState.Released
            && Vector2.DistanceSquared(position, DeferredTouch.ToMenuPosition(Touch.Origin)) <= DragThreshold * DragThreshold)
        {
            Touch.Replay(ref touches, touch);
            return;
        }

        Touch.Consume(ref touches, touch);
    }

    private static void UpdateLongPress(ref TouchCollection touches, TouchLocation touch)
    {
        if (!Context.IsPlayerFree)
        {
            Gesture = TouchMode.Consume;
        }
        else if (touches.Count != 1 || Vector2.DistanceSquared(touch.Position, Touch.Origin) >= LongPressTolerance * LongPressTolerance)
        {
            Touch.Replay(ref touches, touch);
            return;
        }
        else if (Environment.TickCount64 - PressStarted >= Config.LongPressMs)
        {
            if (!TryShowLookup(Touch.Origin))
            {
                Touch.Replay(ref touches, touch);
                return;
            }

            Gesture = TouchMode.Consume;
        }
        else if (touch.State == TouchLocationState.Released)
        {
            Touch.Replay(ref touches, touch);
            return;
        }

        Touch.Consume(ref touches, touch);
    }

    private static bool IsOverWorldControls(Vector2 position)
    {
        if (Game1.onScreenMenus is { } menus)
        {
            int maxHudW = (int)(Game1.uiViewport.Width * 0.7f);
            int maxHudH = (int)(Game1.uiViewport.Height * 0.7f);
            int px = (int)position.X;
            int py = (int)position.Y;
            for (int i = 0; i < menus.Count; i++)
            {
                IClickableMenu? menu = menus[i];
                if (menu is null || menu.width <= 0 || menu.height <= 0)
                    continue;
                if (menu.width >= maxHudW || menu.height >= maxHudH)
                    continue;
                if (menu.isWithinBounds(px, py))
                    return true;
            }
        }

        if (Game1.virtualJoypad is not { showJoypad: true } joypad)
            return false;
        return (joypad.showJoystick && IsWithinControl(position, joypad.positionJoystick, joypad.sizeJoystick))
            || IsWithinControl(position, joypad.positionButtonA, joypad.sizeButtonA)
            || IsWithinControl(position, joypad.positionButtonB, joypad.sizeButtonB);
    }

    private static bool IsWithinControl(Vector2 position, Point center, int diameter)
    {
        float radius = diameter / 2f;
        return Vector2.DistanceSquared(position, new Vector2(center.X, center.Y)) <= radius * radius;
    }

    private sealed class ScrollMenu(Type type)
    {
        public Type Type { get; } = type;
        public FieldInfo? Up { get; } = AccessTools.Field(type, "ScrollUpButton");
        public FieldInfo? Down { get; } = AccessTools.Field(type, "ScrollDownButton");
        private FieldInfo? Current { get; } = AccessTools.Field(type, "CurrentScroll");
        private FieldInfo? Max { get; } = AccessTools.Field(type, "MaxScroll");
        public bool CanScroll => Current?.FieldType == typeof(int) && Max?.FieldType == typeof(int);

        public bool Matches(IClickableMenu? menu) => menu?.GetType() == Type;

        public void Scroll(IClickableMenu menu, int pixels)
        {
            if (Current?.GetValue(menu) is int current && Max?.GetValue(menu) is int max)
                Current.SetValue(menu, Math.Clamp(current + pixels, 0, Math.Max(0, max)));
        }
    }

    private enum TouchMode { Scroll, LongPress, Consume }

    private readonly record struct LookupCoordinates(Vector2 UiPos, Vector2 WorldScreenPos, Vector2 WorldTile);

    private struct DrawClip
    {
        public bool Active;
        public GraphicsDevice? Device;
        public Rectangle Restore;
        public Rectangle Logical;
        public Rectangle Physical;
    }
}
