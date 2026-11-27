using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Menus;

namespace SDWModFixes;

/// <summary>
/// Self-developed PC-to-Android menu auto-fit plugin powered by <see cref="IMobileFixRegistry"/> v2.
/// Scales overflowing PC mod menus into the visible mobile UI viewport and inverse-maps touch/mouse coordinates
/// without modifying SMAPI core or allocating Mono SGen-hostile dynamic descriptors.
/// </summary>
public sealed class MenuAutoFitPlugin : IMobileFixPlugin
{
    public int ApiVersion => 2;

    private sealed class SpriteBatchState
    {
        public SpriteBatch Batch = null!;
        public bool Active;
        public SpriteSortMode SortMode;
        public BlendState? Blend;
        public SamplerState? Sampler;
        public DepthStencilState? Depth;
        public RasterizerState? Rasterizer;
        public Effect? Effect;
        public Matrix? Transform;

        public SpriteBatchState Clone() => (SpriteBatchState)this.MemberwiseClone();

        public void Begin(SpriteBatch batch)
        {
            batch.Begin(this.SortMode, this.Blend, this.Sampler, this.Depth, this.Rasterizer, this.Effect, this.Transform);
        }
    }

    private sealed class ActiveScope
    {
        public readonly AutoFitLayout Layout;
        public readonly SpriteBatch? Batch;
        public readonly SpriteBatchState? SavedState;
        public readonly RenderTargetBinding[]? RenderTargets;
        public readonly IClickableMenu Menu;

        public ActiveScope(AutoFitLayout layout, IClickableMenu menu, SpriteBatch? batch = null, SpriteBatchState? savedState = null)
        {
            this.Layout = layout;
            this.Menu = menu;
            this.Batch = batch;
            this.SavedState = savedState;
            this.RenderTargets = batch?.GraphicsDevice.GetRenderTargets();
        }
    }

    private static IMonitor Monitor = null!;
    private static MenuAutoFitConfig Config = new();
    private static Harmony? Patcher;

    // Lightweight fixed-size caches (avoids ConditionalWeakTable on Mono .NET 9 ARM64).
    private static readonly List<SpriteBatchState> BatchStates = new(4);
    private static readonly HashSet<Type> InspectedTypes = [];
    private static readonly HashSet<Type> UnsupportedTypes = [];
    private static readonly HashSet<MethodBase> PatchedMethods = [];
    private static readonly Dictionary<Type, bool> ModMenuCache = [];
    private static readonly Dictionary<Type, FieldInfo[]> ComponentFieldCache = [];

    private static readonly FieldInfo? GlobalMatrixField = AccessTools.Field(typeof(SpriteBatch), "globalMatrix");
    private static readonly FieldInfo? DialogueXField = AccessTools.Field(typeof(DialogueBox), "x");
    private static readonly FieldInfo? DialogueYField = AccessTools.Field(typeof(DialogueBox), "y");
    private static readonly FieldInfo? DialogueQuestionHeightField = AccessTools.Field(typeof(DialogueBox), "heightForQuestions");
    private static readonly FieldInfo? DialogueIsQuestionField = AccessTools.Field(typeof(DialogueBox), "isQuestion");
    private static readonly Dictionary<Type, bool> NativeDialogueCache = [];

    // Most recently drawn auto-fit menu (for input coordinate inverse mapping).
    private static WeakReference<IClickableMenu>? LastPresentedMenu;
    private static AutoFitLayout LastPresentedLayout;

    [ThreadStatic]
    private static ActiveScope? CurrentScope;

    public void Init(IMobileFixRegistry registry)
    {
        Monitor = registry.Monitor;
        string? pluginDir = registry.GetPluginDirectory(this);
        Config = MenuAutoFitConfig.Load(pluginDir, Monitor);

        if (!Config.Enabled)
        {
            Monitor.Log("[MenuAutoFit] Disabled via config.json.");
            return;
        }

        registry.RegisterOnCorePatched(_ => ApplyCorePatches(registry));
        registry.OnLifecycleChanged += OnLifecycleChanged;
    }

    private static void OnLifecycleChanged(AndroidLifecycleEvent evt)
    {
        if (evt is AndroidLifecycleEvent.AppPause or AndroidLifecycleEvent.WindowDeactivated)
        {
            CurrentScope = null;
            LastPresentedMenu = null;
        }
    }

    private static void ApplyCorePatches(IMobileFixRegistry registry)
    {
        try
        {
            Patcher = registry.CreateHarmony("SDWModFixes.MenuAutoFit");

            MethodInfo? beginMethod = AccessTools.Method(typeof(SpriteBatch), nameof(SpriteBatch.Begin), [
                typeof(SpriteSortMode),
                typeof(BlendState),
                typeof(SamplerState),
                typeof(DepthStencilState),
                typeof(RasterizerState),
                typeof(Effect),
                typeof(Matrix?)
            ]);
            MethodInfo? endMethod = AccessTools.Method(typeof(SpriteBatch), nameof(SpriteBatch.End));

            if (beginMethod is null || endMethod is null)
            {
                Monitor.Log("[MenuAutoFit] Could not locate SpriteBatch.Begin/End; plugin inactive.", LogLevel.Warn);
                return;
            }

            Patcher.Patch(
                original: beginMethod,
                prefix: new HarmonyMethod(typeof(MenuAutoFitPlugin), nameof(Prefix_SpriteBatch_Begin)),
                postfix: new HarmonyMethod(typeof(MenuAutoFitPlugin), nameof(Postfix_SpriteBatch_Begin))
            );
            Patcher.Patch(
                original: endMethod,
                postfix: new HarmonyMethod(typeof(MenuAutoFitPlugin), nameof(Postfix_SpriteBatch_End))
            );

            if (Config.ExpandBackdropRects)
            {
                foreach (MethodInfo drawMethod in typeof(SpriteBatch).GetMethods(BindingFlags.Instance | BindingFlags.Public))
                {
                    if (drawMethod.Name != nameof(SpriteBatch.Draw))
                        continue;

                    ParameterInfo[] ps = drawMethod.GetParameters();
                    if (ps.Length >= 3 && ps[0].ParameterType == typeof(Texture2D) && ps[1].ParameterType == typeof(Rectangle))
                    {
                        string prefixName = ps.Length == 8
                            ? nameof(Prefix_SpriteBatch_DrawRotatedRect)
                            : nameof(Prefix_SpriteBatch_DrawRect);
                        Patcher.Patch(drawMethod, prefix: new HarmonyMethod(typeof(MenuAutoFitPlugin), prefixName));
                    }
                }
            }

            MethodInfo? drawGame = AccessTools.Method(typeof(Game1), "_draw");
            MethodInfo? updateMenu = AccessTools.Method(typeof(Game1), "updateActiveMenu");
            if (drawGame is not null)
                Patcher.Patch(drawGame, prefix: new HarmonyMethod(typeof(MenuAutoFitPlugin), nameof(DiscoverActiveMenus)));
            if (updateMenu is not null)
                Patcher.Patch(updateMenu, prefix: new HarmonyMethod(typeof(MenuAutoFitPlugin), nameof(DiscoverActiveMenus)));

            MethodInfo? getMouseX = AccessTools.Method(typeof(Game1), nameof(Game1.getMouseX), [typeof(bool)]);
            MethodInfo? getMouseY = AccessTools.Method(typeof(Game1), nameof(Game1.getMouseY), [typeof(bool)]);
            if (getMouseX is not null)
                Patcher.Patch(getMouseX, postfix: new HarmonyMethod(typeof(MenuAutoFitPlugin), nameof(Postfix_GetMouseX)));
            if (getMouseY is not null)
                Patcher.Patch(getMouseY, postfix: new HarmonyMethod(typeof(MenuAutoFitPlugin), nameof(Postfix_GetMouseY)));

            PatchMenuHierarchy(typeof(IClickableMenu));
            if (Config.AutoFitDialogueBoxes)
                PatchMenuHierarchy(typeof(DialogueBox));

            Monitor.Log(
                $"[MenuAutoFit] Active (margin={Config.MarginPx}px, scale={Config.MinScale:F2}..{Config.MaxScale:F2}, " +
                $"backdrop={Config.ExpandBackdropRects}, cutout={Config.RespectDisplayCutout}, dialogue={Config.AutoFitDialogueBoxes})."
            );
        }
        catch (Exception ex)
        {
            Monitor.Log($"[MenuAutoFit] Initialization failed: {ex}", LogLevel.Error);
        }
    }

    private static bool IsEligibleModMenu(Type type)
    {
        if (ModMenuCache.TryGetValue(type, out bool cached))
            return cached;

        string asmName = type.Assembly.GetName().Name ?? string.Empty;
        if (type.Assembly == typeof(IClickableMenu).Assembly
            || Config.ExcludedAssemblies.Contains(asmName, StringComparer.OrdinalIgnoreCase)
            || Config.ExcludedMenuTypes.Contains(type.FullName ?? type.Name, StringComparer.OrdinalIgnoreCase))
        {
            ModMenuCache[type] = false;
            return false;
        }

        MethodInfo? draw = AccessTools.Method(type, "draw", [typeof(SpriteBatch)]);
        bool eligible = draw is not null && draw.DeclaringType?.Assembly != typeof(IClickableMenu).Assembly;
        ModMenuCache[type] = eligible;
        return eligible;
    }

    private static void DiscoverActiveMenus()
    {
        IClickableMenu? menu = Game1.activeClickableMenu;
        if (menu is null || Patcher is null)
            return;
        if (menu is TitleMenu && TitleMenu.subMenu is not null)
            menu = TitleMenu.subMenu;

        if (menu is GameMenu gameMenu && gameMenu.pages is not null && gameMenu.currentTab >= 0 && gameMenu.currentTab < gameMenu.pages.Count)
        {
            IClickableMenu? page = gameMenu.GetCurrentPage();
            if (page is not null && IsEligibleModMenu(page.GetType()))
                PatchMenuHierarchy(page.GetType());
        }

        for (IClickableMenu? cursor = menu; cursor is not null; cursor = cursor.GetChildMenu())
        {
            if (IsEligibleModMenu(cursor.GetType()))
                PatchMenuHierarchy(cursor.GetType());
        }
    }

    private static void PatchMenuHierarchy(Type startType)
    {
        if (Patcher is null)
            return;

        for (Type? current = startType; current is not null && typeof(IClickableMenu).IsAssignableFrom(current); current = current.BaseType)
        {
            if (!InspectedTypes.Add(current))
                continue;

            const BindingFlags flags = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (MethodInfo method in current.GetMethods(flags))
            {
                if (method.IsAbstract || method.ContainsGenericParameters || PatchedMethods.Contains(method))
                    continue;

                // Skip menu types that directly manipulate RenderTargets or ScissorRectangle.
                if (current.Assembly != typeof(IClickableMenu).Assembly && UsesUnsafeGraphicsState(method))
                    UnsupportedTypes.Add(current);

                ParameterInfo[] parameters = method.GetParameters();
                string? prefix = null;
                string? finalizer = null;

                if (method.Name == "draw" && parameters.Length == 1 && parameters[0].ParameterType == typeof(SpriteBatch))
                {
                    prefix = nameof(Prefix_Menu_Draw);
                    finalizer = nameof(Finalizer_Menu_Draw);
                }
                else if (method.Name is ("receiveLeftClick" or "receiveRightClick" or "performHoverAction" or "leftClickHeld" or "releaseLeftClick")
                    && parameters.Length >= 2
                    && parameters[0].ParameterType == typeof(int)
                    && parameters[1].ParameterType == typeof(int))
                {
                    prefix = nameof(Prefix_Menu_PointerInput);
                    finalizer = nameof(Finalizer_Menu_Callback);
                }
                else if ((method.Name == "update" && parameters.Length == 1 && parameters[0].ParameterType == typeof(GameTime))
                    || (method.Name == "receiveScrollWheelAction" && parameters.Length == 1 && parameters[0].ParameterType == typeof(int)))
                {
                    prefix = nameof(Prefix_Menu_Update);
                    finalizer = nameof(Finalizer_Menu_Callback);
                }

                if (prefix is not null && finalizer is not null)
                {
                    Patcher.Patch(
                        original: method,
                        prefix: new HarmonyMethod(typeof(MenuAutoFitPlugin), prefix),
                        finalizer: new HarmonyMethod(typeof(MenuAutoFitPlugin), finalizer)
                    );
                    PatchedMethods.Add(method);
                }
            }
        }
    }

    private static bool UsesUnsafeGraphicsState(MethodInfo method)
    {
        if (method.GetMethodBody() is null)
            return false;

        try
        {
            foreach (CodeInstruction ins in PatchProcessor.GetOriginalInstructions(method))
            {
                if (ins.operand is MethodInfo target
                    && target.DeclaringType == typeof(GraphicsDevice)
                    && target.Name is ("SetRenderTarget" or "SetRenderTargets" or "set_ScissorRectangle"))
                    return true;
            }
        }
        catch
        {
            return true;
        }

        return false;
    }

    private static bool IsUnsupportedType(Type type)
    {
        for (Type? cur = type; cur is not null && typeof(IClickableMenu).IsAssignableFrom(cur); cur = cur.BaseType)
        {
            if (UnsupportedTypes.Contains(cur))
                return true;
        }
        return false;
    }

    private static bool IsNativeDialogueType(Type type)
    {
        if (!typeof(DialogueBox).IsAssignableFrom(type))
            return false;

        if (!NativeDialogueCache.TryGetValue(type, out bool cached))
        {
            MethodInfo? draw = AccessTools.Method(type, "draw", [typeof(SpriteBatch)]);
            cached = draw?.DeclaringType == typeof(DialogueBox);
            NativeDialogueCache[type] = cached;
        }
        return cached;
    }

    private static Rectangle GetSafeUiViewport()
    {
        int uiW = Game1.uiViewport.Width;
        int uiH = Game1.uiViewport.Height;
        int edgeX = Config.RespectDisplayCutout ? Math.Clamp(Game1.xEdge, 0, Math.Max(0, uiW / 6)) : 0;
        int marginX = Math.Max(Config.MarginPx, edgeX);
        int marginY = Config.MarginPx;

        int safeW = Math.Max(32, uiW - (marginX * 2));
        int safeH = Math.Max(32, uiH - (marginY * 2));
        return new Rectangle(marginX, marginY, safeW, safeH);
    }

    private static bool IsEmbeddedGameMenuPage(IClickableMenu menu)
    {
        if (Game1.activeClickableMenu is not GameMenu gameMenu || gameMenu.pages is null)
            return false;

        int tab = gameMenu.currentTab;
        return tab >= 0 && tab < gameMenu.pages.Count && ReferenceEquals(gameMenu.pages[tab], menu);
    }

    private static bool TryComputeMenuLayout(IClickableMenu menu, out AutoFitLayout layout)
    {
        layout = default;
        Type menuType = menu.GetType();

        if (Config.AutoFitDialogueBoxes
            && IsNativeDialogueType(menuType)
            && DialogueXField is not null
            && DialogueYField is not null
            && DialogueIsQuestionField is not null
            && DialogueQuestionHeightField is not null)
        {
            bool isQuestion = DialogueIsQuestionField.GetValue(menu) is bool q && q;
            int effectiveHeight = isQuestion && DialogueQuestionHeightField.GetValue(menu) is int qh ? qh : menu.height;
            if (menu.width <= 0 || effectiveHeight <= 0)
                return false;

            int dx = DialogueXField.GetValue(menu) is int xVal ? xVal : menu.xPositionOnScreen;
            int dy = DialogueYField.GetValue(menu) is int yVal ? yVal : menu.yPositionOnScreen;
            Rectangle dlgBounds = new(dx, dy - (effectiveHeight - menu.height), menu.width, effectiveHeight);
            dlgBounds.Inflate(16, 16);

            return AutoFitLayout.TryCompute(dlgBounds, GetSafeUiViewport(), Config.MinScale, Config.MaxScale, out layout);
        }

        if (!IsEligibleModMenu(menuType) || menu.width <= 0 || menu.height <= 0 || IsUnsupportedType(menuType))
            return false;

        Rectangle bounds = new(menu.xPositionOnScreen, menu.yPositionOnScreen, menu.width, menu.height);

        // Pages hosted inside GameMenu share the full-width top tab bar.
        // If a page already fits inside the UI viewport, never shrink/offset it (avoids breaking tab alignment
        // or picking up hidden off-frame scrollbars such as SpaceCore's NewSkillsPage).
        if (IsEmbeddedGameMenuPage(menu))
        {
            int uiW = Game1.uiViewport.Width;
            int uiH = Game1.uiViewport.Height;
            const int tolerance = 16;
            if (bounds.Left >= -tolerance
                && bounds.Top >= -tolerance
                && bounds.Right <= uiW + tolerance
                && bounds.Bottom <= uiH + tolerance)
            {
                return false;
            }

            Rectangle safe = GetSafeUiViewport();
            int tabBottom = Math.Clamp(GameMenu.tabHeight, 0, Math.Max(0, uiH - 64));
            if (safe.Top < tabBottom)
            {
                int delta = tabBottom - safe.Top;
                safe = new Rectangle(safe.X, tabBottom, safe.Width, Math.Max(32, safe.Height - delta));
            }
            return AutoFitLayout.TryCompute(bounds, safe, Config.MinScale, Config.MaxScale, out layout);
        }

        // Expand logical bounds to cover any visible ClickableComponent protruding outside the base frame.
        if (!ComponentFieldCache.TryGetValue(menuType, out FieldInfo[]? fields))
        {
            List<FieldInfo> collected = [];
            for (Type? t = menuType; t is not null && typeof(IClickableMenu).IsAssignableFrom(t); t = t.BaseType)
            {
                foreach (FieldInfo f in t.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (typeof(ClickableComponent).IsAssignableFrom(f.FieldType))
                        collected.Add(f);
                }
            }
            fields = collected.ToArray();
            ComponentFieldCache[menuType] = fields;
        }

        for (int i = 0; i < fields.Length; i++)
        {
            if (fields[i].GetValue(menu) is ClickableComponent comp
                && comp.visible
                && comp.bounds.Width > 0
                && comp.bounds.Height > 0
                && comp.bounds.Width < 4096
                && comp.bounds.Height < 4096)
            {
                bounds = Rectangle.Union(bounds, comp.bounds);
            }
        }

        bounds.Inflate(16, 16);
        return AutoFitLayout.TryCompute(bounds, GetSafeUiViewport(), Config.MinScale, Config.MaxScale, out layout);
    }

    private static SpriteBatchState GetOrCreateBatchState(SpriteBatch batch)
    {
        for (int i = 0; i < BatchStates.Count; i++)
        {
            if (ReferenceEquals(BatchStates[i].Batch, batch))
                return BatchStates[i];
        }

        SpriteBatchState state = new() { Batch = batch };
        if (BatchStates.Count >= 4)
            BatchStates.RemoveAt(0);
        BatchStates.Add(state);
        return state;
    }

    private static SpriteBatchState? TryGetBatchState(SpriteBatch batch)
    {
        for (int i = 0; i < BatchStates.Count; i++)
        {
            if (ReferenceEquals(BatchStates[i].Batch, batch))
                return BatchStates[i];
        }
        return null;
    }

    private static void Prefix_SpriteBatch_Begin(
        SpriteBatch __instance,
        SpriteSortMode sortMode,
        BlendState blendState,
        SamplerState samplerState,
        DepthStencilState depthStencilState,
        RasterizerState rasterizerState,
        Effect effect,
        ref Matrix? transformMatrix)
    {
        // Fast path: skip all SpriteBatch tracking during normal world gameplay with no active menu.
        if (Game1.activeClickableMenu is null && CurrentScope is null)
            return;

        SpriteBatchState state = GetOrCreateBatchState(__instance);
        state.SortMode = sortMode;
        state.Blend = blendState;
        state.Sampler = samplerState;
        state.Depth = depthStencilState;
        state.Rasterizer = rasterizerState;
        state.Effect = effect;
        state.Transform = transformMatrix;

        ActiveScope? scope = CurrentScope;
        if (scope?.Batch == __instance && SameRenderTargets(scope.RenderTargets, __instance.GraphicsDevice.GetRenderTargets()))
        {
            Matrix fit = scope.Layout.CreateMatrix();
            if (GlobalMatrixField?.GetValue(null) is Matrix global && MathF.Abs(global.Determinant()) > 1e-6f)
                fit = Matrix.Invert(global) * fit * global;

            transformMatrix = fit * (transformMatrix ?? Matrix.Identity);
        }
    }

    private static void Postfix_SpriteBatch_Begin(SpriteBatch __instance)
    {
        if (Game1.activeClickableMenu is null && CurrentScope is null)
            return;

        GetOrCreateBatchState(__instance).Active = true;
    }

    private static void Postfix_SpriteBatch_End(SpriteBatch __instance)
    {
        if (Game1.activeClickableMenu is null && CurrentScope is null)
            return;

        SpriteBatchState? state = TryGetBatchState(__instance);
        if (state is not null)
            state.Active = false;
    }

    private static void Prefix_SpriteBatch_DrawRect(SpriteBatch __instance, Texture2D __0, ref Rectangle __1, Color color)
    {
        ActiveScope? scope = CurrentScope;
        if (scope is null || !ReferenceEquals(scope.Batch, __instance) || __0 is null)
            return;

        bool isBackdropTexture = ReferenceEquals(__0, Game1.fadeToBlackRect)
            || (ReferenceEquals(__0, Game1.staminaRect) && color.R == 0 && color.G == 0 && color.B == 0);
        if (!isBackdropTexture)
            return;

        if (!SameRenderTargets(scope.RenderTargets, __instance.GraphicsDevice.GetRenderTargets()))
            return;

        Rectangle uiViewport = new(0, 0, Game1.uiViewport.Width, Game1.uiViewport.Height);
        Rectangle deviceViewport = __instance.GraphicsDevice.Viewport.Bounds;
        if (scope.Layout.TryExpandBackdrop(__1, uiViewport, deviceViewport, out Rectangle expanded))
            __1 = expanded;
    }

    private static void Prefix_SpriteBatch_DrawRotatedRect(SpriteBatch __instance, Texture2D __0, ref Rectangle __1, Color color, float __4, Vector2 __5)
    {
        if (CurrentScope is null)
            return;

        if (__4 == 0f && __5 == Vector2.Zero)
            Prefix_SpriteBatch_DrawRect(__instance, __0, ref __1, color);
    }

    private static void Prefix_Menu_Draw(IClickableMenu __instance, SpriteBatch __0, out ActiveScope? __state)
    {
        __state = null;
        if (CurrentScope is not null)
            return;

        if (!TryComputeMenuLayout(__instance, out AutoFitLayout layout))
        {
            ClearPresentedIf(__instance);
            return;
        }

        SpriteBatchState? batchState = TryGetBatchState(__0);
        if (batchState is null || !batchState.Active || batchState.Rasterizer?.ScissorTestEnable == true)
        {
            ClearPresentedIf(__instance);
            return;
        }

        SpriteBatchState saved = batchState.Clone();
        __0.End();
        CurrentScope = __state = new ActiveScope(layout, __instance, __0, saved);
        saved.Begin(__0);
    }

    private static void Finalizer_Menu_Draw(ActiveScope? __state, Exception? __exception)
    {
        if (__state is null || __state.Batch is null || __state.SavedState is null)
            return;

        try
        {
            if (TryGetBatchState(__state.Batch)?.Active == true)
                __state.Batch.End();
        }
        finally
        {
            CurrentScope = null;
            __state.SavedState.Begin(__state.Batch);

            if (__exception is null)
            {
                LastPresentedMenu = new WeakReference<IClickableMenu>(__state.Menu);
                LastPresentedLayout = __state.Layout;
            }
            else
            {
                ClearPresentedIf(__state.Menu);
            }
        }
    }

    private static void Prefix_Menu_PointerInput(IClickableMenu __instance, ref int __0, ref int __1, out ActiveScope? __state)
    {
        __state = null;
        if (CurrentScope is null && TryGetPresentedLayout(__instance, out AutoFitLayout layout))
        {
            Vector2 logical = layout.ScreenToLogical(__0, __1);
            __0 = ClampRound(logical.X);
            __1 = ClampRound(logical.Y);
            CurrentScope = __state = new ActiveScope(layout, __instance);
        }
    }

    private static void Prefix_Menu_Update(IClickableMenu __instance, out ActiveScope? __state)
    {
        __state = null;
        if (CurrentScope is null && TryGetPresentedLayout(__instance, out AutoFitLayout layout))
            CurrentScope = __state = new ActiveScope(layout, __instance);
    }

    private static void Finalizer_Menu_Callback(ActiveScope? __state)
    {
        if (__state is not null)
            CurrentScope = null;
    }

    private static void Postfix_GetMouseX(bool __0, ref int __result)
    {
        if (__0 && CurrentScope is { } scope)
            __result = ClampRound((__result - scope.Layout.Offset.X) / scope.Layout.Scale);
    }

    private static void Postfix_GetMouseY(bool __0, ref int __result)
    {
        if (__0 && CurrentScope is { } scope)
            __result = ClampRound((__result - scope.Layout.Offset.Y) / scope.Layout.Scale);
    }

    private static bool TryGetPresentedLayout(IClickableMenu menu, out AutoFitLayout layout)
    {
        if (LastPresentedMenu is not null && LastPresentedMenu.TryGetTarget(out IClickableMenu? target) && ReferenceEquals(target, menu))
        {
            layout = LastPresentedLayout;
            return true;
        }
        layout = default;
        return false;
    }

    private static void ClearPresentedIf(IClickableMenu menu)
    {
        if (LastPresentedMenu is not null && LastPresentedMenu.TryGetTarget(out IClickableMenu? target) && ReferenceEquals(target, menu))
            LastPresentedMenu = null;
    }

    private static bool SameRenderTargets(RenderTargetBinding[]? a, RenderTargetBinding[]? b)
    {
        if (a is null || b is null)
            return a is null && b is null;
        if (a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i].RenderTarget != b[i].RenderTarget)
                return false;
        }
        return true;
    }

    private static int ClampRound(float value)
    {
        return (int)Math.Clamp(Math.Round(value), int.MinValue, int.MaxValue);
    }
}
