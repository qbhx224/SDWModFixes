using System.Text.Json;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Input.Touch;
using SDWModFixes.Shared;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Menus;

namespace SDWModFixes;

public sealed class MobileModUiFixPlugin : IMobileFixPlugin
{
    private static bool TextInputEnabled;
    private static bool BackButtonEnabled;
    private static bool ClipboardEnabled;
    private static int ResetRequested;

    public int ApiVersion => 2;

    internal static bool IsDrawingFrame { get; private set; }
    internal static bool IsKeyboardOpen => KeyboardInput.IsVisible || Game1.textEntry is not null;
    internal static bool IsResetPending => Volatile.Read(ref ResetRequested) != 0;

    public void Init(IMobileFixRegistry registry)
    {
        MobileModUiFixConfig config = ReadConfig(registry.GetPluginDirectory(this), registry.Monitor);
        if (!config.EnableTextInput && !config.EnableBackButton && !config.EnlargeCutsceneSkip)
            return;

        registry.RegisterOnCorePatched(_ => ApplyPatches(registry, config));
        ModDrawCompatAdapter.Register(registry);
        registry.RegisterOnGameUpdating(OnGameUpdating);
        registry.OnLifecycleChanged += OnLifecycleChanged;
        if (config.EnableBackButton)
            registry.OnRenderedStep += OnRenderedStep;
    }

    private static MobileModUiFixConfig ReadConfig(string? directory, IMonitor monitor)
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
            return JsonSerializer.Deserialize<MobileModUiFixConfig>(File.ReadAllText(path), options) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            monitor.Log($"[MobileModUiFix] Couldn't read config.json: {ex.Message}", LogLevel.Warn);
            return new();
        }
    }

    private static void ApplyPatches(IMobileFixRegistry registry, MobileModUiFixConfig config)
    {
        Harmony harmony = registry.CreateHarmony("SDWModFixes.MobileModUiFix");
        bool cutsceneSkipEnabled = config.EnlargeCutsceneSkip && CutsceneSkipAdapter.ApplyPatches(harmony, registry.Monitor);
        ClipboardEnabled = ClipboardAdapter.ApplyPatches(harmony, registry.Monitor);
        bool emoteCustomizeEnabled = EmoteMenuAdapter.ApplyPatches(harmony, registry.Monitor);
        TouchScrollAdapter.Init(registry.Monitor);
        AlternativeTexturesToolGuard.Init(harmony, registry.Monitor);

        var patch = new MobilePatch(harmony, registry.Monitor, typeof(MobileModUiFixPlugin));
        bool touchPatched = patch.Apply(
            AccessTools.Method(typeof(TouchPanel), nameof(TouchPanel.GetState), Type.EmptyTypes),
            postfix: nameof(Postfix_TouchState));

        if ((config.EnableTextInput || config.EnableBackButton) && touchPatched)
        {
            // The runner includes SMAPI overlays drawn after the active menu.
            if (patch.Apply(AccessTools.DeclaredMethod(typeof(GameRunner), "Draw", [typeof(GameTime)]),
                    prefix: nameof(Prefix_DrawFrame), finalizer: nameof(Finalizer_DrawFrame)))
            {
                TextInputEnabled = config.EnableTextInput && TextInputAdapter.ApplyPatches(harmony, registry.Monitor);
                BackButtonEnabled = config.EnableBackButton && BackButtonAdapter.ApplyPatches(harmony, registry.Monitor);
            }
        }

        registry.Monitor.Log($"[MobileModUiFix] Active (textInput={TextInputEnabled}, backButton={BackButtonEnabled}, cutsceneSkip={cutsceneSkipEnabled}, clipboard={ClipboardEnabled}, emoteCustomize={emoteCustomizeEnabled}).", LogLevel.Trace);
    }

    internal static IClickableMenu? GetFrontMenu()
    {
        IClickableMenu? menu = Game1.activeClickableMenu;
        if (menu is TitleMenu && TitleMenu.subMenu is { } subMenu)
            menu = subMenu;

        while (menu?.GetChildMenu() is { } child)
            menu = child;
        return menu;
    }

    private static void Prefix_DrawFrame(out bool __state)
    {
        __state = true;
        IsDrawingFrame = true;
        if (TextInputEnabled)
            TextInputAdapter.BeginFrame();
        if (BackButtonEnabled)
            BackButtonAdapter.BeginFrame();
    }

    private static void Finalizer_DrawFrame(Exception? __exception, bool __state)
    {
        if (!__state)
            return;
        IsDrawingFrame = false;
        if (TextInputEnabled)
            TextInputAdapter.EndFrame(__exception is null);
        if (BackButtonEnabled && __exception is not null)
            BackButtonAdapter.BeginFrame();
    }

    [HarmonyAfter(["SDWModFixes.ScreenKeyOverlay", "SDWModFixes.LookupAnythingFix", "SDWModFixes.CjbItemSpawnerFix"])]
    private static void Postfix_TouchState(ref TouchCollection __result)
    {
        if (IsResetPending)
            return;
        AlternativeTexturesToolGuard.ObserveTouch(__result);
        if (BackButtonEnabled && BackButtonAdapter.HandleTouch(ref __result))
            return;
        if (TextInputEnabled)
            TextInputAdapter.ObserveTouch(__result);
        TouchScrollAdapter.HandleTouch(ref __result);
    }

    private static bool OnGameUpdating(GameTime gameTime)
    {
        if (Interlocked.Exchange(ref ResetRequested, 0) != 0)
        {
            if (TextInputEnabled)
                TextInputAdapter.Reset();
            if (BackButtonEnabled)
                BackButtonAdapter.Reset();
            TouchScrollAdapter.Reset();
            AlternativeTexturesToolGuard.Reset();
            EmoteMenuAdapter.Reset();
        }

        AlternativeTexturesToolGuard.Update();
        if (BackButtonEnabled)
            BackButtonAdapter.Update();
        if (TextInputEnabled)
            TextInputAdapter.Update();
        return false;
    }

    private static void OnRenderedStep(MobileRenderStep step)
    {
        if (BackButtonEnabled && IsDrawingFrame && step == MobileRenderStep.Overlays && !IsResetPending)
            BackButtonAdapter.DrawOverlay();
    }

    private static void OnLifecycleChanged(AndroidLifecycleEvent evt)
    {
        if (evt is AndroidLifecycleEvent.AppPause or AndroidLifecycleEvent.WindowDeactivated)
            Interlocked.Exchange(ref ResetRequested, 1);
    }
}
