using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using SDWModFixes.Shared;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewModdingAPI.Mobile;
using StardewValley;

namespace SDWModFixes;

public sealed class MobilePhoneFixPlugin : IMobileFixPlugin
{
    private const int SafeMargin = 8;
    private static Settings Options = new();
    private static IMonitor Monitor = null!;
    private static PhoneFields Phone = null!;
    private static MethodInfo OriginalGetPhonePosition = null!;
    private static MethodInfo OriginalRefreshLayout = null!;
    private static Action GetArrowPositions = null!;
    private static Action<bool>? TogglePhoneAction;
    private static SpriteBatch? DrawingPhoneBatch;
    private static readonly (PhoneDimensions Original, PhoneDimensions Fixed)?[] FixedSizes = [null, null];

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        registry.RegisterOnModLoaded(DllNames.MobilePhone, assembly =>
            OnModLoaded(assembly, registry, registry.GetPluginDirectory(this)));
    }

    private static void OnModLoaded(Assembly assembly, IMobileFixRegistry registry, string? pluginDirectory)
    {
        Monitor = registry.Monitor;
        Options = ReadSettings(pluginDirectory);
        if (!Options.DockNextToQuestButton && !Options.KeepFixedPhoneSize)
            return;

        Type? entry = assembly.GetType("MobilePhone.ModEntry");
        Type? utils = assembly.GetType("MobilePhone.PhoneUtils");
        Type? visuals = assembly.GetType("MobilePhone.PhoneVisuals");
        Type? input = assembly.GetType("MobilePhone.PhoneInput");
        Type? phoneApp = assembly.GetType("MobilePhone.MobilePhoneApp");
        Type? themeApp = assembly.GetType("MobilePhone.ThemeApp");
        if (entry is null || utils is null || visuals is null || input is null || phoneApp is null || themeApp is null)
            return;

        Phone = new PhoneFields(entry, AccessTools.Field(utils, "Config"));
        OriginalGetPhonePosition = AccessTools.DeclaredMethod(utils, "GetPhonePosition", Type.EmptyTypes);
        OriginalRefreshLayout = AccessTools.DeclaredMethod(utils, "RefreshPhoneLayout", Type.EmptyTypes);
        MethodInfo? getArrowPositionsMethod = AccessTools.DeclaredMethod(utils, "GetArrowPositions", Type.EmptyTypes);
        if (OriginalGetPhonePosition is null || OriginalRefreshLayout is null || getArrowPositionsMethod is null)
        {
            Monitor.Log("[MobilePhoneFix] Required PhoneUtils members not found; skipping patches.", LogLevel.Warn);
            return;
        }

        GetArrowPositions = getArrowPositionsMethod.CreateDelegate<Action>();
        TogglePhoneAction = AccessTools.DeclaredMethod(utils, "TogglePhone", [typeof(bool)])?.CreateDelegate<Action<bool>>();

        Type[] renderParameters = [typeof(object), typeof(RenderedWorldEventArgs)];
        Type[] buttonParameters = [typeof(object), typeof(ButtonPressedEventArgs)];

        if (!ApplyPatchGroup(registry, "Core", [
            (AccessTools.DeclaredMethod(visuals, "Display_RenderedWorld", renderParameters), nameof(Prefix_RenderPhone), null, nameof(Transpile_RenderPhone), nameof(Finalizer_RenderPhone)),
            (AccessTools.DeclaredMethod(input, "Input_ButtonPressed", buttonParameters), nameof(Prefix_PhoneButtonPressed), null, nameof(Transpile_PhoneInput), null)
        ]))
        {
            Options.DockNextToQuestButton = false;
            Options.KeepFixedPhoneSize = false;
            return;
        }

        if (Options.DockNextToQuestButton && !ApplyPatchGroup(registry, "Docking", [
            (AccessTools.DeclaredMethod(utils, "GetPhoneIconPosition", Type.EmptyTypes), nameof(Prefix_GetPhoneIconPosition), null, null, null),
            (AccessTools.DeclaredMethod(utils, "CheckIconOffScreen", Type.EmptyTypes), nameof(Prefix_CheckIconOffScreen), null, null, null)
        ]))
        {
            Options.DockNextToQuestButton = false;
        }

        if (Options.KeepFixedPhoneSize && !ApplyPatchGroup(registry, "FixedSize", [
            (OriginalGetPhonePosition, nameof(Prefix_GetPhonePosition), null, null, null),
            (OriginalRefreshLayout, null, nameof(Postfix_RefreshPhoneLayout), nameof(Transpile_RefreshPhoneLayout), null),
            (AccessTools.DeclaredMethod(utils, "GetScreenSize", Type.EmptyTypes), nameof(Prefix_GetScreenSize), null, null, null),
            (AccessTools.DeclaredMethod(utils, "GetScreenSize", [typeof(bool)]), nameof(Prefix_GetRotatedScreenSize), null, null, null),
            (AccessTools.DeclaredMethod(phoneApp, "Display_RenderedWorld", renderParameters), nameof(Prefix_RenderPhone), null, null, nameof(Finalizer_RenderPhone)),
            (AccessTools.DeclaredMethod(phoneApp, "Input_ButtonPressed", buttonParameters), nameof(Prefix_BlockWhileMenuOpen), null, nameof(Transpile_PhoneInput), null),
            (AccessTools.DeclaredMethod(themeApp, "Display_RenderedWorld", renderParameters), nameof(Prefix_RenderPhone), null, null, nameof(Finalizer_RenderPhone)),
            (AccessTools.DeclaredMethod(themeApp, "Input_ButtonPressed", buttonParameters), nameof(Prefix_BlockWhileMenuOpen), null, nameof(Transpile_PhoneInput), null),
            (AccessTools.DeclaredMethod(phoneApp, "Input_MouseWheelScrolled", [typeof(object), typeof(MouseWheelScrolledEventArgs)]), null, null, nameof(Transpile_PhoneInput), null),
            (AccessTools.DeclaredMethod(assembly.GetType("MobilePhone.PhonePatches"), "Game1_pressSwitchToolButton_prefix", Type.EmptyTypes), null, null, nameof(Transpile_PhoneInput), null)
        ]))
        {
            Options.KeepFixedPhoneSize = false;
        }
    }

    private static bool ApplyPatchGroup(
        IMobileFixRegistry registry,
        string groupName,
        (MethodBase? Target, string? Prefix, string? Postfix, string? Transpiler, string? Finalizer)[] specs)
    {
        foreach (var spec in specs)
        {
            if (spec.Target is null)
            {
                Monitor.Log($"[MobilePhoneFix] Missing patch target in group '{groupName}'; skipping group.", LogLevel.Warn);
                return false;
            }
        }

        Harmony harmony = registry.CreateHarmony($"SDWModFixes.MobilePhoneFix.{groupName}");
        var patch = new MobilePatch(harmony, Monitor, typeof(MobilePhoneFixPlugin));
        foreach (var spec in specs)
        {
            if (!patch.Apply(spec.Target, prefix: spec.Prefix, postfix: spec.Postfix, transpiler: spec.Transpiler, finalizer: spec.Finalizer))
            {
                harmony.UnpatchAll(harmony.Id);
                Monitor.Log($"[MobilePhoneFix] Rolled back patch group '{groupName}' because a required patch failed.", LogLevel.Warn);
                return false;
            }
        }

        return true;
    }

    private static Settings ReadSettings(string? pluginDirectory)
    {
        if (pluginDirectory is null)
            return new();

        string path = Path.Combine(pluginDirectory, "config.json");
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
            return JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), options) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Monitor.Log($"[MobilePhoneFix] Could not read config.json: {ex.Message}", LogLevel.Warn);
            return new();
        }
    }

    private static bool UseUiCoordinates() => Phone.Open() ? Options.KeepFixedPhoneSize : Options.DockNextToQuestButton;

    private static void ClosePhoneIfOpen()
    {
        if (!Phone.Open())
            return;

        if (TogglePhoneAction is not null)
            TogglePhoneAction(false);
        else
            Phone.Open() = false;
    }

    private static bool Prefix_BlockWhileMenuOpen() => Game1.activeClickableMenu is null;

    private static void Prefix_RenderPhone(RenderedWorldEventArgs __1, out PhoneSpriteBatch? __state)
    {
        __state = null;
        if (Game1.activeClickableMenu is not null)
        {
            ClosePhoneIfOpen();
            return;
        }
        if (!UseUiCoordinates() || DrawingPhoneBatch is not null || Game1.game1.takingMapScreenshot)
            return;

        SpriteBatch batch = __1.SpriteBatch;
        __state = new PhoneSpriteBatch(batch);
        __state.Begin();
        DrawingPhoneBatch = batch;
        SyncHitBoxes();
        if (Phone.Open() && Phone.Dragging())
            Phone.Clicking() = false;
    }

    private static void Finalizer_RenderPhone(PhoneSpriteBatch? __state)
    {
        if (__state is null)
            return;

        try
        {
            __state.Restore();
        }
        finally
        {
            DrawingPhoneBatch = null;
        }
    }

    private static bool Prefix_PhoneButtonPressed(ButtonPressedEventArgs __1)
    {
        if (Game1.activeClickableMenu is not null)
        {
            ClosePhoneIfOpen();
            return false;
        }

        if (__1.Button == SButton.MouseLeft && Context.IsWorldReady && UseUiCoordinates())
            SyncHitBoxes();
        return true;
    }

    private static void SyncHitBoxes()
    {
        if (Phone.Open())
        {
            if (Phone.PhoneRect().Width > 0)
                UpdatePhonePosition();
        }
        else
        {
            Phone.DraggingIcon() = false;
            Phone.IconPosition() = GetDockedIconPosition();
        }
    }

    private static IEnumerable<CodeInstruction> Transpile_PhoneInput(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo mousePosition = AccessTools.DeclaredMethod(typeof(Game1), nameof(Game1.getMousePosition), Type.EmptyTypes);
        MethodInfo mouseY = AccessTools.DeclaredMethod(typeof(Game1), nameof(Game1.getMouseY), Type.EmptyTypes);
        foreach (CodeInstruction instruction in instructions)
        {
            if (instruction.Calls(mousePosition))
                instruction.operand = AccessTools.DeclaredMethod(typeof(MobilePhoneFixPlugin), nameof(GetPhoneMousePosition));
            else if (instruction.Calls(mouseY))
                instruction.operand = AccessTools.DeclaredMethod(typeof(MobilePhoneFixPlugin), nameof(GetPhoneMouseY));
            yield return instruction;
        }
    }

    private static Point GetPhoneMousePosition() => Game1.getMousePosition(UseUiCoordinates() || Game1.uiMode);

    private static int GetPhoneMouseY() => Game1.getMouseY(UseUiCoordinates() || Game1.uiMode);

    private static IEnumerable<CodeInstruction> Transpile_RenderPhone(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo movableIcon = AccessTools.PropertyGetter(Phone.ConfigType, "MovablePhoneIcon");
        MethodInfo draw = AccessTools.DeclaredMethod(typeof(SpriteBatch), nameof(SpriteBatch.Draw),
            [typeof(Texture2D), typeof(Vector2), typeof(Rectangle?), typeof(Color), typeof(float), typeof(Vector2), typeof(float), typeof(SpriteEffects), typeof(float)]);

        var codes = instructions.ToList();
        if (Options.DockNextToQuestButton)
        {
            // Mobile Phone 3.5.1 draws the folded background and skin with the first two scalar-scale draws.
            CodeInstruction[] iconDraws = codes.Where(code => code.Calls(draw)).Take(2).ToArray();
            CodeInstruction? canDrag = codes.Find(code => code.Calls(movableIcon));
            if (iconDraws.Length != 2 || canDrag is null)
                throw new InvalidOperationException("Could not locate the folded phone drawing and drag logic.");

            canDrag.opcode = OpCodes.Pop;
            canDrag.operand = null;
            codes.Insert(codes.IndexOf(canDrag) + 1, new CodeInstruction(OpCodes.Ldc_I4_0));
            foreach (CodeInstruction iconDraw in iconDraws)
            {
                iconDraw.opcode = OpCodes.Call;
                iconDraw.operand = AccessTools.DeclaredMethod(typeof(MobilePhoneFixPlugin), nameof(DrawDockedIcon));
            }
        }

        if (Options.KeepFixedPhoneSize)
        {
            CodeInstruction refreshWhileDragging = codes.Single(code => code.Calls(OriginalRefreshLayout));
            refreshWhileDragging.operand = AccessTools.DeclaredMethod(typeof(MobilePhoneFixPlugin), nameof(RefreshDragPosition));
        }
        return codes;
    }

    private static bool Prefix_GetPhoneIconPosition(ref Vector2 __result)
    {
        __result = GetDockedIconPosition();
        return false;
    }

    private static bool Prefix_CheckIconOffScreen() => false;

    private static Vector2 GetDockedIconPosition()
    {
        float scale = Game1.DateTimeScale;
        Rectangle quest = Game1.dayTimeMoneyBox?.questButton?.bounds ?? Rectangle.Empty;
        Texture2D? skin = Phone.Texture();
        float aspectRatio = skin is { Height: > 0 } ? (float)skin.Width / skin.Height : 36f / 64f;
        int height = quest.Height > 0 ? Math.Max(1, (int)MathF.Round(quest.Height * scale)) : 64;
        int width = Math.Max(1, (int)MathF.Round(height * aspectRatio));
        Phone.Set("PhoneIconWidth", width);
        Phone.Set("PhoneIconHeight", height);

        int gap = Math.Max(SafeMargin, (int)MathF.Round(10f * scale));
        int x = quest.Height > 0 ? (int)MathF.Round(quest.X * scale) - gap - width : Game1.uiViewport.Width;
        int y = quest.Height > 0 ? (int)MathF.Round((quest.Y + quest.Height / 2f) * scale - height / 2f) : SafeMargin;
        return ClampPosition(x, y, width, height);
    }

    private static void DrawDockedIcon(SpriteBatch batch, Texture2D texture, Vector2 position, Rectangle? sourceRectangle,
        Color color, float rotation, Vector2 origin, float scale, SpriteEffects effects, float layerDepth)
    {
        if (!ReferenceEquals(batch, DrawingPhoneBatch))
        {
            batch.Draw(texture, position, sourceRectangle, color, rotation, origin, scale, effects, layerDepth);
            return;
        }

        Vector2 size = new(Phone.Get<int>("PhoneIconWidth"), Phone.Get<int>("PhoneIconHeight"));
        Vector2 textureSize = new(texture.Width, texture.Height);
        batch.Draw(texture, Phone.IconPosition() + size / 2f, null, color, rotation, textureSize / 2f,
            size / textureSize, effects, layerDepth);
    }

    private static IEnumerable<CodeInstruction> Transpile_RefreshPhoneLayout(IEnumerable<CodeInstruction> instructions)
    {
        var codes = instructions.ToList();
        // Scale the runtime fields after Mobile Phone copies its config and before it builds any rectangles or textures.
        int index = codes.FindIndex(code => code.Calls(OriginalGetPhonePosition));
        if (index < 0)
            throw new InvalidOperationException("Could not locate the phone layout position calculation.");

        CodeInstruction applySize = new(OpCodes.Call, AccessTools.DeclaredMethod(typeof(MobilePhoneFixPlugin), nameof(ApplyFixedDimensions)));
        applySize.labels.AddRange(codes[index].labels);
        codes[index].labels.Clear();
        codes.Insert(index, applySize);
        return codes;
    }

    private static void ApplyFixedDimensions()
    {
        CacheFixedDimensions(rotated: false);
        CacheFixedDimensions(rotated: true);
        if (FixedSizes[Phone.Rotated() ? 1 : 0] is not { Fixed: var size })
            return;

        Phone.Width() = size.Width;
        Phone.Height() = size.Height;
        Phone.ScreenWidth() = size.ScreenWidth;
        Phone.ScreenHeight() = size.ScreenHeight;
        Phone.ScreenOffsetX() = size.ScreenOffsetX;
        Phone.ScreenOffsetY() = size.ScreenOffsetY;
    }

    private static void CacheFixedDimensions(bool rotated)
    {
        if (Game1.uiViewport.Width <= 0 || Game1.uiViewport.Height <= 0)
            return;

        string orientation = rotated ? "Rotated" : "";
        PhoneDimensions original = new(
            Phone.Get<int>($"Phone{orientation}Width"), Phone.Get<int>($"Phone{orientation}Height"),
            Phone.Get<int>($"Screen{orientation}Width"), Phone.Get<int>($"Screen{orientation}Height"),
            Phone.Get<int>($"Screen{orientation}OffsetX"), Phone.Get<int>($"Screen{orientation}OffsetY"));
        int index = rotated ? 1 : 0;
        if (FixedSizes[index]?.Original == original)
            return;

        int safeWidth = Math.Max(1, Game1.uiViewport.Width - 2 * (Game1.xEdge + SafeMargin));
        int uiHeight = Game1.uiViewport.Height;
        int safeHeight = Math.Max(1, Math.Min(uiHeight - 2 * SafeMargin, (int)(uiHeight * 0.88f)));
        float fitScale = Math.Min(safeWidth / (float)Math.Max(1, original.Width),
            safeHeight / (float)Math.Max(1, original.Height));
        float scale = Math.Clamp(fitScale, 0.5f, 1.35f);
        FixedSizes[index] = (original, new PhoneDimensions(
            ScaleLength(original.Width, scale), ScaleLength(original.Height, scale),
            ScaleLength(original.ScreenWidth, scale), ScaleLength(original.ScreenHeight, scale),
            (int)MathF.Round(original.ScreenOffsetX * scale), (int)MathF.Round(original.ScreenOffsetY * scale)));
    }

    private static int ScaleLength(int value, float scale) => Math.Max(1, (int)MathF.Round(value * scale));

    private static bool Prefix_GetScreenSize(ref Vector2 __result)
        => Prefix_GetRotatedScreenSize(Phone.Rotated(), ref __result);

    private static bool Prefix_GetRotatedScreenSize(bool __0, ref Vector2 __result)
    {
        if (FixedSizes[__0 ? 1 : 0] is not { Fixed: var size })
            return true;

        __result = new Vector2(size.ScreenWidth, size.ScreenHeight);
        return false;
    }

    private static void Postfix_RefreshPhoneLayout()
    {
        // Grid calculations can round down to zero when the phone is fitted to a small display.
        Phone.AppColumns() = Math.Max(1, Phone.AppColumns());
        Phone.AppRows() = Math.Max(1, Phone.AppRows());
        Phone.ContactColumns() = Math.Max(1, Phone.ContactColumns());
        Phone.ThemeColumns() = Math.Max(1, Phone.ThemeColumns());
    }

    private static bool Prefix_GetPhonePosition(ref Vector2 __result)
    {
        __result = GetClampedPhonePosition();
        return false;
    }

    private static Vector2 GetClampedPhonePosition()
    {
        Point anchor = GetPhoneAnchor();
        return ClampPosition(anchor.X + Phone.OffsetX(), anchor.Y + Phone.OffsetY(), Phone.Width(), Phone.Height());
    }

    private static Point GetPhoneAnchor()
    {
        int width = Phone.Width();
        int height = Phone.Height();
        int availableX = Game1.uiViewport.Width - width;
        int availableY = Game1.uiViewport.Height - height;
        string position = Phone.Get<string>("PhonePosition");
        return position.ToLowerInvariant() switch
        {
            "mid" => new Point(Game1.uiViewport.Width / 2 - width / 2, Game1.uiViewport.Height / 2 - height / 2),
            "top-right" => new Point(availableX, 0),
            "bottom-left" => new Point(0, availableY),
            "bottom-right" => new Point(availableX, availableY),
            _ => Point.Zero
        };
    }

    private static Vector2 ClampPosition(int x, int y, int width, int height)
    {
        int minX = Game1.xEdge + SafeMargin;
        return new Vector2(
            Math.Clamp(x, minX, Math.Max(minX, Game1.uiViewport.Width - minX - width)),
            Math.Clamp(y, SafeMargin, Math.Max(SafeMargin, Game1.uiViewport.Height - SafeMargin - height)));
    }

    private static void RefreshDragPosition()
    {
        string offsetX = Phone.Rotated() ? "PhoneRotatedOffsetX" : "PhoneOffsetX";
        string offsetY = Phone.Rotated() ? "PhoneRotatedOffsetY" : "PhoneOffsetY";
        Point anchor = GetPhoneAnchor();
        // Apply the original mouse delta to the visible position, including when an old offset was off-screen.
        int x = (int)Phone.Position().X + (Phone.Get<int>(offsetX) - Phone.OffsetX());
        int y = (int)Phone.Position().Y + (Phone.Get<int>(offsetY) - Phone.OffsetY());
        Vector2 position = ClampPosition(x, y, Phone.Width(), Phone.Height());
        // Apply the correction to the config offsets before Mobile Phone saves them on release.
        Phone.OffsetX() = (int)(position.X - anchor.X);
        Phone.OffsetY() = (int)(position.Y - anchor.Y);
        Phone.Set(offsetX, Phone.OffsetX());
        Phone.Set(offsetY, Phone.OffsetY());
        UpdatePhonePosition(position);
    }

    private static void UpdatePhonePosition() => UpdatePhonePosition(GetClampedPhonePosition());

    private static void UpdatePhonePosition(Vector2 position)
    {
        if (position == Phone.Position())
            return;

        Vector2 screen = position + new Vector2(Phone.ScreenOffsetX(), Phone.ScreenOffsetY());
        Phone.Position() = position;
        Phone.ScreenPosition() = screen;
        Phone.PhoneRect() = new Rectangle((int)position.X, (int)position.Y, Phone.Width(), Phone.Height());
        Phone.ScreenRect() = new Rectangle((int)screen.X, (int)screen.Y, Phone.ScreenWidth(), Phone.ScreenHeight());
        GetArrowPositions();
    }

    private readonly record struct PhoneDimensions(int Width, int Height, int ScreenWidth, int ScreenHeight, int ScreenOffsetX, int ScreenOffsetY);

    private sealed class Settings
    {
        public bool DockNextToQuestButton { get; set; } = true;
        public bool KeepFixedPhoneSize { get; set; } = true;
    }

    private sealed class PhoneFields(Type entry, FieldInfo config)
    {
        private readonly Dictionary<string, PropertyInfo> properties = config.FieldType.GetProperties().ToDictionary(property => property.Name);
        public Type ConfigType => config.FieldType;
        public readonly AccessTools.FieldRef<bool> Open = Bind<bool>(entry, "phoneOpen");
        public readonly AccessTools.FieldRef<bool> Rotated = Bind<bool>(entry, "phoneRotated");
        public readonly AccessTools.FieldRef<bool> Clicking = Bind<bool>(entry, "clicking");
        public readonly AccessTools.FieldRef<bool> Dragging = Bind<bool>(entry, "draggingPhone");
        public readonly AccessTools.FieldRef<bool> DraggingIcon = Bind<bool>(entry, "draggingPhoneIcon");
        public readonly AccessTools.FieldRef<Texture2D?> Texture = Bind<Texture2D?>(entry, "phoneTexture");
        public readonly AccessTools.FieldRef<int> Width = Bind<int>(entry, "phoneWidth");
        public readonly AccessTools.FieldRef<int> Height = Bind<int>(entry, "phoneHeight");
        public readonly AccessTools.FieldRef<int> OffsetX = Bind<int>(entry, "phoneOffsetX");
        public readonly AccessTools.FieldRef<int> OffsetY = Bind<int>(entry, "phoneOffsetY");
        public readonly AccessTools.FieldRef<int> ScreenWidth = Bind<int>(entry, "screenWidth");
        public readonly AccessTools.FieldRef<int> ScreenHeight = Bind<int>(entry, "screenHeight");
        public readonly AccessTools.FieldRef<int> ScreenOffsetX = Bind<int>(entry, "screenOffsetX");
        public readonly AccessTools.FieldRef<int> ScreenOffsetY = Bind<int>(entry, "screenOffsetY");
        public readonly AccessTools.FieldRef<int> AppColumns = Bind<int>(entry, "appColumns");
        public readonly AccessTools.FieldRef<int> AppRows = Bind<int>(entry, "appRows");
        public readonly AccessTools.FieldRef<int> ContactColumns = Bind<int>(entry, "gridWidth");
        public readonly AccessTools.FieldRef<int> ThemeColumns = Bind<int>(entry, "themeGridWidth");
        public readonly AccessTools.FieldRef<Rectangle> PhoneRect = Bind<Rectangle>(entry, "phoneRect");
        public readonly AccessTools.FieldRef<Rectangle> ScreenRect = Bind<Rectangle>(entry, "screenRect");
        public readonly AccessTools.FieldRef<Vector2> Position = Bind<Vector2>(entry, "phonePosition");
        public readonly AccessTools.FieldRef<Vector2> ScreenPosition = Bind<Vector2>(entry, "screenPosition");
        public readonly AccessTools.FieldRef<Vector2> IconPosition = Bind<Vector2>(entry, "phoneIconPosition");

        public T Get<T>(string name) => (T)properties[name].GetValue(config.GetValue(null))!;

        public void Set(string name, int value) => properties[name].SetValue(config.GetValue(null), value);

        private static AccessTools.FieldRef<T> Bind<T>(Type type, string field)
            => AccessTools.StaticFieldRefAccess<T>(AccessTools.Field(type, field));
    }
}
