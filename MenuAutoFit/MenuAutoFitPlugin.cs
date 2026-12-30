using System.Collections;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.BellsAndWhistles;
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

    private const int BatchStateCapacity = 16;
    private static readonly List<SpriteBatchState> BatchStates = new(BatchStateCapacity);
    private static readonly HashSet<Type> InspectedTypes = [];
    private static readonly HashSet<Type> UnsupportedTypes = [];
    private static readonly HashSet<Type> CallerScopedInputTypes = [];
    private static readonly HashSet<MethodBase> PatchedMethods = [];
    private static readonly Dictionary<Type, bool> ModMenuCache = [];
    private static readonly Dictionary<Type, FieldInfo[]> ComponentFieldCache = [];
    private static readonly Dictionary<Type, FieldInfo[]> ComponentListFieldCache = [];
    private static readonly Dictionary<Type, bool> ScrollBannerCache = [];

    private static readonly FieldInfo? GlobalMatrixField = AccessTools.Field(typeof(SpriteBatch), "globalMatrix");
    private static readonly FieldInfo? SpriteBatchBeginCalledField = AccessTools.Field(typeof(SpriteBatch), "_beginCalled");
    private static readonly FieldInfo? DialogueXField = AccessTools.Field(typeof(DialogueBox), "x");
    private static readonly FieldInfo? DialogueYField = AccessTools.Field(typeof(DialogueBox), "y");
    private static readonly FieldInfo? DialogueQuestionHeightField = AccessTools.Field(typeof(DialogueBox), "heightForQuestions");
    private static readonly FieldInfo? DialogueIsQuestionField = AccessTools.Field(typeof(DialogueBox), "isQuestion");
    private static readonly Dictionary<Type, bool> NativeDialogueCache = [];

    // Most recently drawn auto-fit menu (for input coordinate inverse mapping).
    private static WeakReference<IClickableMenu>? LastPresentedMenu;
    private static AutoFitLayout LastPresentedLayout;

    private static volatile bool _pendingReset;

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
        if (evt is AndroidLifecycleEvent.AppPause or AndroidLifecycleEvent.AppResume
            or AndroidLifecycleEvent.WindowDeactivated or AndroidLifecycleEvent.WindowActivated)
            _pendingReset = true;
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
            {
                Patcher.Patch(
                    updateMenu,
                    prefix: new HarmonyMethod(typeof(MenuAutoFitPlugin), nameof(Prefix_UpdateActiveMenu)),
                    finalizer: new HarmonyMethod(typeof(MenuAutoFitPlugin), nameof(Finalizer_Menu_Callback))
                );
            }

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
            || type.FullName == MenuAutoFitConfig.CjbItemMenuType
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
        if (_pendingReset)
        {
            _pendingReset = false;
            CurrentScope = null;
            LastPresentedMenu = null;
            LastPresentedLayout = default;
        }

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
        Harmony? harmony = Patcher;
        if (harmony is null)
            return;

        for (Type? current = startType; current is not null && typeof(IClickableMenu).IsAssignableFrom(current); current = current.BaseType)
        {
            if (!InspectedTypes.Add(current))
                continue;

            MethodInfo? inspecting = null;
            try
            {
                const BindingFlags flags = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                List<(MethodInfo Method, string Prefix, string Finalizer)> candidates = [];
                bool unsupported = UnsupportedTypes.Contains(current);

                foreach (MethodInfo method in current.GetMethods(flags))
                {
                    inspecting = method;
                    if (method.IsAbstract || method.ContainsGenericParameters || PatchedMethods.Contains(method))
                        continue;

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

                    bool isDrawMethod = prefix == nameof(Prefix_Menu_Draw);
                    if (prefix is not null && (HasExceptionFilter(method) || HasByRefLikeLocal(method)))
                    {
                        string reason = HasExceptionFilter(method)
                            ? "exception filter"
                            : "ref struct local (Mono ARM64 JIT OP_STOREV_MEMBASE hazard)";
                        if (isDrawMethod)
                        {
                            unsupported = true;
                            Monitor.LogOnce($"[MenuAutoFit] Skipping {current.FullName}.{method.Name} because it has a {reason}.", LogLevel.Debug);
                            break;
                        }

                        // Pointer/update methods with ref struct locals cannot be patched directly on Mono ARM64,
                        // so leave the method unpatched and map Game1.getMouseX/Y from Game1.updateActiveMenu instead.
                        CallerScopedInputTypes.Add(current);
                        Monitor.LogOnce($"[MenuAutoFit] Using caller-scoped input mapping for {current.FullName}.{method.Name} ({reason}).", LogLevel.Debug);
                        continue;
                    }

                    if (current.Assembly != typeof(IClickableMenu).Assembly && !unsupported && UsesUnsafeGraphicsState(method))
                    {
                        unsupported = true;
                        break;
                    }

                    if (prefix is not null && finalizer is not null)
                        candidates.Add((method, prefix, finalizer));
                }

                if (unsupported)
                {
                    UnsupportedTypes.Add(current);
                    continue;
                }

                foreach ((MethodInfo method, string prefix, string finalizer) in candidates)
                {
                    inspecting = method;
                    harmony.Patch(
                        original: method,
                        prefix: new HarmonyMethod(typeof(MenuAutoFitPlugin), prefix),
                        finalizer: new HarmonyMethod(typeof(MenuAutoFitPlugin), finalizer)
                    );
                    PatchedMethods.Add(method);
                }
            }
            catch (Exception ex)
            {
                UnsupportedTypes.Add(current);
                string target = inspecting is null ? current.FullName ?? current.Name : $"{current.FullName}.{inspecting.Name}";
                Monitor.LogOnce($"[MenuAutoFit] Skipping incompatible menu method {target}: {ex.Message}", LogLevel.Warn);
            }
        }
    }

    private static bool HasExceptionFilter(MethodInfo method)
        => method.GetMethodBody()?.ExceptionHandlingClauses.Any(clause => (clause.Flags & ExceptionHandlingClauseOptions.Filter) != 0) == true;

    private static bool HasByRefLikeLocal(MethodInfo method)
    {
        MethodBody? body = method.GetMethodBody();
        if (body is not null)
        {
            foreach (LocalVariableInfo local in body.LocalVariables)
            {
                if (local.LocalType.IsByRefLike)
                    return true;
            }
        }

        foreach (ParameterInfo param in method.GetParameters())
        {
            if (param.ParameterType.IsByRefLike)
                return true;
        }

        return false;
    }

    private static bool UsesUnsafeGraphicsState(MethodInfo method)
        => method.DeclaringType is { } menuType && UsesUnsafeGraphicsState(method, menuType, [], remainingDepth: 2);

    private static bool UsesUnsafeGraphicsState(MethodInfo method, Type menuType, HashSet<MethodBase> visited, int remainingDepth)
    {
        if (method.GetMethodBody() is null || !visited.Add(method))
            return false;
        try
        {
            foreach (CodeInstruction instruction in PatchProcessor.GetOriginalInstructions(method))
            {
                if (instruction.operand is not MethodInfo { DeclaringType: { } targetType } target
                    || (instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt
                        && instruction.opcode != OpCodes.Ldftn && instruction.opcode != OpCodes.Ldvirtftn))
                    continue;

                if (targetType == typeof(GraphicsDevice) && target.Name is ("SetRenderTarget" or "SetRenderTargets" or "set_ScissorRectangle"))
                    return true;

                if (remainingDepth > 0 && targetType.Assembly == menuType.Assembly && IsInMenuType(targetType, menuType)
                    && UsesUnsafeGraphicsState(target, menuType, visited, remainingDepth - 1))
                    return true;
            }
            return false;
        }
        finally
        {
            visited.Remove(method);
        }
    }

    private static bool IsInMenuType(Type declaringType, Type menuType)
    {
        for (Type? current = declaringType; current is not null; current = current.DeclaringType)
        {
            if (current == menuType)
                return true;
        }
        return false;
    }

    private static bool UsesCallerInputScope(Type type)
    {
        for (Type? cur = type; cur is not null && typeof(IClickableMenu).IsAssignableFrom(cur); cur = cur.BaseType)
        {
            if (CallerScopedInputTypes.Contains(cur))
                return true;
        }
        return false;
    }

    private static void Prefix_UpdateActiveMenu(out ActiveScope? __state)
    {
        __state = null;
        DiscoverActiveMenus();

        if (CurrentScope is not null)
            return;

        IClickableMenu? menu = Game1.activeClickableMenu;
        if (menu is null)
            return;
        if (menu is TitleMenu && TitleMenu.subMenu is not null)
            menu = TitleMenu.subMenu;
        while (menu.GetChildMenu() is { } child)
            menu = child;
        if (menu is GameMenu gameMenu && gameMenu.GetCurrentPage() is { } page && IsEligibleModMenu(page.GetType()))
            menu = page;

        if (UsesCallerInputScope(menu.GetType()) && TryGetPresentedLayout(menu, out AutoFitLayout layout))
            CurrentScope = __state = new ActiveScope(layout, menu);
    }

    /// <summary>Maps a screen UI coordinate into a scaled menu's logical coordinate space if MenuAutoFit is actively presenting it.</summary>
    public static bool TryMapScreenToLogical(IClickableMenu menu, Vector2 screenPos, out Vector2 logicalPos)
    {
        if (TryGetPresentedLayout(menu, out AutoFitLayout layout))
        {
            logicalPos = layout.ScreenToLogical(screenPos.X, screenPos.Y);
            return true;
        }
        logicalPos = screenPos;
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
        if (IsUnsupportedType(menuType))
            return false;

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

        if (!IsEligibleModMenu(menuType) || menu.width <= 0 || menu.height <= 0)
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
            List<FieldInfo> collectedLists = [];
            for (Type? t = menuType; t is not null && typeof(IClickableMenu).IsAssignableFrom(t); t = t.BaseType)
            {
                foreach (FieldInfo f in t.GetFields(BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (typeof(ClickableComponent).IsAssignableFrom(f.FieldType))
                        collected.Add(f);
                    else if (IsClickableComponentListType(f.FieldType))
                        collectedLists.Add(f);
                }
            }
            fields = collected.ToArray();
            ComponentFieldCache[menuType] = fields;
            ComponentListFieldCache[menuType] = collectedLists.ToArray();
        }

        Rectangle baseFrame = bounds;
        for (int i = 0; i < fields.Length; i++)
        {
            if (fields[i].GetValue(menu) is ClickableComponent comp)
                UnionVisibleComponent(ref bounds, baseFrame, comp, checkProximity: false);
        }

        if (ComponentListFieldCache.TryGetValue(menuType, out FieldInfo[]? listFields))
        {
            for (int i = 0; i < listFields.Length; i++)
            {
                if (listFields[i].GetValue(menu) is not IList list)
                    continue;
                int limit = Math.Min(list.Count, 32);
                for (int j = 0; j < limit; j++)
                {
                    if (list[j] is ClickableComponent comp)
                        UnionVisibleComponent(ref bounds, baseFrame, comp, checkProximity: true);
                }
            }
        }

        if (UsesScrollBanner(menuType))
        {
            // PC mod menus commonly draw a SpriteText scroll banner above the frame (yPositionOnScreen - 64)
            // and/or a footer hint just below the frame. Include that vertical envelope so the banner is never clipped.
            bounds = new Rectangle(bounds.X, bounds.Y - 76, bounds.Width, bounds.Height + 100);
        }

        bounds.Inflate(16, 16);
        return AutoFitLayout.TryCompute(bounds, GetSafeUiViewport(), Config.MinScale, Config.MaxScale, out layout);
    }

    private static bool IsClickableComponentListType(Type type)
    {
        if (!typeof(IList).IsAssignableFrom(type))
            return false;
        if (type.IsArray)
            return typeof(ClickableComponent).IsAssignableFrom(type.GetElementType());
        if (type.IsGenericType)
        {
            Type[] args = type.GetGenericArguments();
            return args.Length == 1 && typeof(ClickableComponent).IsAssignableFrom(args[0]);
        }
        return false;
    }

    private static void UnionVisibleComponent(ref Rectangle bounds, Rectangle baseFrame, ClickableComponent comp, bool checkProximity)
    {
        if (!comp.visible
            || comp.bounds.Width <= 0
            || comp.bounds.Height <= 0
            || comp.bounds.Width >= 4096
            || comp.bounds.Height >= 4096)
            return;

        if (checkProximity)
        {
            const int maxProtrusion = 256;
            if (comp.bounds.Right < baseFrame.Left - maxProtrusion
                || comp.bounds.Left > baseFrame.Right + maxProtrusion
                || comp.bounds.Bottom < baseFrame.Top - maxProtrusion
                || comp.bounds.Top > baseFrame.Bottom + maxProtrusion)
                return;
        }

        bounds = Rectangle.Union(bounds, comp.bounds);
    }

    private static bool UsesScrollBanner(Type menuType)
    {
        if (ScrollBannerCache.TryGetValue(menuType, out bool cached))
            return cached;

        bool found = false;
        try
        {
            MethodInfo? draw = AccessTools.Method(menuType, "draw", [typeof(SpriteBatch)]);
            if (draw?.GetMethodBody() is not null)
            {
                foreach (CodeInstruction instruction in PatchProcessor.GetOriginalInstructions(draw))
                {
                    if (instruction.operand is MethodInfo target
                        && target.DeclaringType == typeof(SpriteText)
                        && target.Name.StartsWith("drawStringWithScroll", StringComparison.Ordinal))
                    {
                        found = true;
                        break;
                    }
                }
            }
        }
        catch
        {
            found = false;
        }

        ScrollBannerCache[menuType] = found;
        return found;
    }

    private static SpriteBatchState GetOrCreateBatchState(SpriteBatch batch)
    {
        if (TryGetBatchState(batch) is { } existing)
            return existing;

        if (BatchStates.Count >= BatchStateCapacity)
        {
            int inactive = BatchStates.FindIndex(static entry => !entry.Active
                && !ReferenceEquals(entry.Batch, Game1.spriteBatch) && !IsBatchActive(entry.Batch));
            if (inactive >= 0)
                BatchStates.RemoveAt(inactive);
        }
        SpriteBatchState state = new() { Batch = batch };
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

    private static bool IsBatchActive(SpriteBatch batch)
        => SpriteBatchBeginCalledField?.GetValue(batch) is bool active ? active : TryGetBatchState(batch)?.Active == true;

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
        if (TryGetBatchState(__instance) is not { } state)
            return;

        state.Active = false;
        if (!ReferenceEquals(__instance, Game1.spriteBatch))
            BatchStates.Remove(state);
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
        if (batchState is null || !IsBatchActive(__0) || batchState.Rasterizer?.ScissorTestEnable == true)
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

        bool restored = false;
        try
        {
            if (IsBatchActive(__state.Batch))
                __state.Batch.End();
        }
        catch (Exception ex)
        {
            Monitor.LogOnce($"[MenuAutoFit] Could not end the scaled sprite batch: {ex.Message}", LogLevel.Warn);
        }
        finally
        {
            CurrentScope = null;
            try
            {
                if (!IsBatchActive(__state.Batch))
                {
                    __state.SavedState.Begin(__state.Batch);
                    restored = true;
                }
            }
            catch (Exception ex)
            {
                Monitor.LogOnce($"[MenuAutoFit] Could not restore the sprite batch: {ex.Message}", LogLevel.Warn);
            }
        }

        if (__exception is null && restored)
        {
            LastPresentedMenu = new WeakReference<IClickableMenu>(__state.Menu);
            LastPresentedLayout = __state.Layout;
        }
        else
        {
            ClearPresentedIf(__state.Menu);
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
        if (LastPresentedMenu is not null && LastPresentedMenu.TryGetTarget(out IClickableMenu? target)
            && ReferenceEquals(target, menu) && !IsUnsupportedType(menu.GetType()))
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
