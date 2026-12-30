using System.Collections;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewValley;
using SDWModFixes.Shared;

namespace SDWModFixes;

/// <summary>
/// Runtime patches for SDV-Radiance reflection throttling, UMA memory caps, Android resume recovery,
/// 3-tier GPU render-scale capping, Android dead-option hiding, and Soft4x sprite-swap protection.
/// </summary>
internal static class SdvRadianceRuntimePatches
{
    private const long MobileSheetPixelBudget = 16_000_000;

    private static GameLocation? _lastReflectLocation;
    private static int _lastReflectViewportX = int.MinValue;
    private static int _lastReflectViewportY = int.MinValue;
    private static bool _reflectSkipNext;

    private static GameLocation? _lastSpriteMaskLocation;
    private static int _lastSpriteMaskViewportX = int.MinValue;
    private static int _lastSpriteMaskViewportY = int.MinValue;
    private static bool _spriteMaskSkipNext;

    private static readonly LinkedList<Texture2D> SheetLru = new();
    private static FieldInfo? _heldSheetsField;
    private static FieldInfo? _pixelsHeldField;

    private static FieldInfo? _reflectRtField;
    private static FieldInfo? _spriteMaskRtField;
    private static FieldInfo? _cloudMaskTickField;
    private static FieldInfo? _sheetNormalsField;
    private static MethodInfo? _releaseWindowGlassMethod;
    private static FieldInfo? _bakedObjectCacheField;
    private static FieldInfo? _casterBakeCacheField;
    private static FieldInfo? _objectBakeQueueField;
    private static WeakReference<object>? _livePipeline;
    private static bool _resumeHooksInstalled;

    private static PropertyInfo? _renderScaleAutoProp;
    private static PropertyInfo? _sheetUpscaleEnabledProp;
    private static PropertyInfo? _sheetUpscaleStyleProp;
    private static object? _scale2xEnumValue;

    internal static int ApplyAll(Harmony harmony, Assembly asm)
    {
        var patcher = new MobilePatch(harmony, SdvRadianceFix.Monitor, typeof(SdvRadianceRuntimePatches));
        int applied = 0;

        Type? pipelineType = asm.GetType("SDVRadiance.RenderPipeline");
        Type? configType = asm.GetType("SDVRadiance.ModConfig");
        Type? sheetPixelsType = asm.GetType("SDVRadiance.SheetPixels");
        Type? shadowRendererType = asm.GetType("SDVRadiance.ShadowRenderer");
        Type? tunerType = asm.GetType("SDVRadiance.RadianceTunerMenu");
        Type? gmcmType = asm.GetType("SDVRadiance.GmcmRegistration");

        if (configType is not null)
        {
            _renderScaleAutoProp = AccessTools.Property(configType, "RenderScaleAuto");
            _sheetUpscaleEnabledProp = AccessTools.Property(configType, "SheetUpscaleEnabled");
            _sheetUpscaleStyleProp = AccessTools.Property(configType, "SheetUpscaleStyle");
            if (_sheetUpscaleStyleProp?.PropertyType is { IsEnum: true } styleEnum)
            {
                try { _scale2xEnumValue = Enum.Parse(styleEnum, "Scale2x"); } catch { }
            }

            if (patcher.Apply(AccessTools.Method(configType, "Clamp"), postfix: nameof(Postfix_ConfigClamp)))
                applied++;
        }

        if (pipelineType is not null)
        {
            _reflectRtField = AccessTools.Field(pipelineType, "_reflectionRenderTarget");
            _spriteMaskRtField = AccessTools.Field(pipelineType, "_spriteMaskRenderTarget");
            _cloudMaskTickField = AccessTools.Field(pipelineType, "_cloudMaskTick");
            _sheetNormalsField = AccessTools.Field(pipelineType, "_sheetNormals");
            _releaseWindowGlassMethod = AccessTools.Method(pipelineType, "ReleaseWindowGlass");

            if (patcher.Apply(AccessTools.Method(pipelineType, "BakeWaterReflectionCore"),
                prefix: nameof(Prefix_BakeWaterReflectionCore)))
                applied++;

            if (patcher.Apply(AccessTools.Method(pipelineType, "BakeWaterSpriteMaskCore"),
                prefix: nameof(Prefix_BakeWaterSpriteMaskCore)))
                applied++;

            if (patcher.Apply(AccessTools.Method(pipelineType, "AutoRenderScale"),
                postfix: nameof(Postfix_AutoRenderScale)))
                applied++;

            ConstructorInfo? ctor = AccessTools.FirstConstructor(pipelineType, _ => true);
            if (patcher.Apply(ctor, postfix: nameof(Postfix_PipelineCtor)))
                applied++;
        }

        if (sheetPixelsType is not null)
        {
            _heldSheetsField = AccessTools.Field(sheetPixelsType, "_heldSheets");
            _pixelsHeldField = AccessTools.Field(sheetPixelsType, "_pixelsHeld");
            if (patcher.Apply(AccessTools.Method(sheetPixelsType, "WholeSheet", [typeof(Texture2D), typeof(string)]),
                postfix: nameof(Postfix_SheetPixelsWholeSheet)))
                applied++;
        }

        if (shadowRendererType is not null)
        {
            _bakedObjectCacheField = AccessTools.Field(shadowRendererType, "_bakedObjectCache");
            _casterBakeCacheField = AccessTools.Field(shadowRendererType, "_casterBakeCache");
            _objectBakeQueueField = AccessTools.Field(shadowRendererType, "_objectBakeQueue");
        }

        // Hide Android-dead / desktop-only options in RadianceTunerMenu & GMCM
        // (ZoomAreaFilter, SheetUpscaleEnabled + entire Smoothing tab/page, WetWorldPuddleReflection, MapScreenshotEffects).
        if (tunerType is not null)
        {
            if (patcher.Apply(AccessTools.Method(tunerType, "Toggle"),
                prefix: nameof(Prefix_TunerToggle)))
                applied++;

            if (patcher.Apply(AccessTools.Method(tunerType, "Slider"),
                prefix: nameof(Prefix_TunerSlider)))
                applied++;

            if (patcher.Apply(AccessTools.Method(tunerType, "BuildSmoothing"),
                prefix: nameof(Prefix_SkipMethod)))
                applied++;
        }

        if (gmcmType is not null)
        {
            if (patcher.Apply(AccessTools.Method(gmcmType, "RegisterSmoothingPage"),
                prefix: nameof(Prefix_SkipMethod)))
                applied++;
        }

        return applied;
    }

    internal static void ApplySoft4xGuardOnly(Harmony harmony, Assembly asm)
    {
        Type? configType = asm.GetType("SDVRadiance.ModConfig");
        if (configType is null)
            return;

        _sheetUpscaleEnabledProp = AccessTools.Property(configType, "SheetUpscaleEnabled");
        _sheetUpscaleStyleProp = AccessTools.Property(configType, "SheetUpscaleStyle");
        if (_sheetUpscaleStyleProp?.PropertyType is { IsEnum: true } styleEnum)
        {
            try { _scale2xEnumValue = Enum.Parse(styleEnum, "Scale2x"); } catch { }
        }

        var patcher = new MobilePatch(harmony, SdvRadianceFix.Monitor, typeof(SdvRadianceRuntimePatches));
        patcher.Apply(AccessTools.Method(configType, "Clamp"), postfix: nameof(Postfix_ConfigClamp));
    }

    private static void Postfix_ConfigClamp(object __instance)
    {
        // Disable SheetUpscaleEnabled on Android to avoid upstream sprite-swapping glitches and SpriteBatch.Draw overhead.
        if (_sheetUpscaleEnabledProp is not null && _sheetUpscaleEnabledProp.GetValue(__instance) is true)
        {
            _sheetUpscaleEnabledProp.SetValue(__instance, false);
            SdvRadianceFix.Monitor.LogOnce(
                "[SdvRadianceFix] Disabled SheetUpscaleEnabled on Android to prevent sprite-swapping glitches and SpriteBatch.Draw overhead.",
                LogLevel.Info);
        }

        if (_sheetUpscaleStyleProp is null || _scale2xEnumValue is null)
            return;

        object? current = _sheetUpscaleStyleProp.GetValue(__instance);
        if (current is not null && string.Equals(current.ToString(), "Soft4x", StringComparison.Ordinal))
            _sheetUpscaleStyleProp.SetValue(__instance, _scale2xEnumValue);
    }

    private static bool Prefix_BakeWaterReflectionCore(object __instance)
    {
        if (_reflectRtField?.GetValue(__instance) is not RenderTarget2D rt || rt.IsDisposed)
        {
            _reflectSkipNext = false;
            return true;
        }

        GameLocation? loc = Game1.currentLocation;
        Point center = Game1.viewportCenter;
        int vx = center.X;
        int vy = center.Y;
        bool stationary = ReferenceEquals(loc, _lastReflectLocation)
            && Math.Abs(vx - _lastReflectViewportX) <= 2
            && Math.Abs(vy - _lastReflectViewportY) <= 2;

        if (stationary && _reflectSkipNext)
        {
            _reflectSkipNext = false;
            return false;
        }

        _lastReflectLocation = loc;
        _lastReflectViewportX = vx;
        _lastReflectViewportY = vy;
        _reflectSkipNext = stationary;
        return true;
    }

    private static bool Prefix_BakeWaterSpriteMaskCore(object __instance)
    {
        if (_spriteMaskRtField?.GetValue(__instance) is not RenderTarget2D rt || rt.IsDisposed)
        {
            _spriteMaskSkipNext = false;
            return true;
        }

        GameLocation? loc = Game1.currentLocation;
        Point center = Game1.viewportCenter;
        int vx = center.X;
        int vy = center.Y;
        bool stationary = ReferenceEquals(loc, _lastSpriteMaskLocation)
            && Math.Abs(vx - _lastSpriteMaskViewportX) <= 2
            && Math.Abs(vy - _lastSpriteMaskViewportY) <= 2;

        if (stationary && _spriteMaskSkipNext)
        {
            _spriteMaskSkipNext = false;
            return false;
        }

        _lastSpriteMaskLocation = loc;
        _lastSpriteMaskViewportX = vx;
        _lastSpriteMaskViewportY = vy;
        _spriteMaskSkipNext = stationary;
        return true;
    }

    private static void Postfix_AutoRenderScale(object config, ref float __result)
    {
        if (_renderScaleAutoProp?.GetValue(config) is not true)
            return;
        if (Game1.game1?.takingMapScreenshot == true)
            return;

        GraphicsDevice? device = Game1.graphics?.GraphicsDevice;
        if (device is null)
            return;

        int longSide = Math.Max(device.PresentationParameters.BackBufferWidth, device.PresentationParameters.BackBufferHeight);
        if (longSide <= 0)
            return;

        int capEdge = SdvRadianceFix.GpuTier switch
        {
            MobileGpuTier.High => 1280,
            MobileGpuTier.Mid => 960,
            _ => 720,
        };

        if (longSide > capEdge)
        {
            float mobileCap = MathHelper.Clamp(capEdge / (float)longSide, 0.35f, 1f);
            if (__result > mobileCap)
                __result = mobileCap;
        }
    }

    private static void Postfix_SheetPixelsWholeSheet(Texture2D texture)
    {
        if (texture is null || _heldSheetsField is null || _pixelsHeldField is null)
            return;
        if (_heldSheetsField.GetValue(null) is not IDictionary held)
            return;

        lock (SheetLru)
        {
            if (held.Contains(texture))
            {
                SheetLru.Remove(texture);
                SheetLru.AddLast(texture);
            }

            long pixelsHeld = _pixelsHeldField.GetValue(null) is long p ? p : 0;
            while (pixelsHeld > MobileSheetPixelBudget && SheetLru.First is { } oldestNode)
            {
                Texture2D oldest = oldestNode.Value;
                if (ReferenceEquals(oldest, texture))
                    break;
                SheetLru.RemoveFirst();
                if (held.Contains(oldest))
                {
                    if (held[oldest] is Color[] arr)
                        pixelsHeld = Math.Max(0, pixelsHeld - arr.Length);
                    held.Remove(oldest);
                }
            }
            _pixelsHeldField.SetValue(null, pixelsHeld);
        }
    }

    private static void Postfix_PipelineCtor(object __instance)
    {
        _livePipeline = new WeakReference<object>(__instance);
        if (_resumeHooksInstalled)
            return;
        _resumeHooksInstalled = true;

        try
        {
            if (Game1.graphics?.GraphicsDevice is { } device)
                device.DeviceReset += OnContextReset;
            if (GameRunner.instance is { } runner)
                runner.Activated += OnContextReset;
        }
        catch (Exception ex)
        {
            SdvRadianceFix.Monitor.Log($"[SdvRadianceFix] Could not subscribe resume hooks: {ex.Message}", LogLevel.Debug);
        }
    }

    private static void OnContextReset(object? sender, EventArgs e)
    {
        try
        {
            if (_livePipeline?.TryGetTarget(out object? pipeline) == true)
            {
                _cloudMaskTickField?.SetValue(pipeline, int.MinValue);
                if (_sheetNormalsField?.GetValue(pipeline) is IDictionary normals)
                    normals.Clear();
                _releaseWindowGlassMethod?.Invoke(pipeline, null);
            }

            if (_bakedObjectCacheField?.GetValue(null) is IDictionary baked)
                baked.Clear();
            if (_casterBakeCacheField?.GetValue(null) is IDictionary casters)
                casters.Clear();
            if (_objectBakeQueueField?.GetValue(null) is object queue)
                AccessTools.Method(queue.GetType(), "Clear")?.Invoke(queue, null);

            _reflectSkipNext = false;
            _spriteMaskSkipNext = false;
        }
        catch (Exception ex)
        {
            SdvRadianceFix.Monitor.LogOnce($"[SdvRadianceFix] Resume cache invalidation skipped: {ex.Message}", LogLevel.Debug);
        }
    }

    private static bool Prefix_SkipMethod() => false;

    private static bool Prefix_TunerToggle(string __0)
    {
        // Hide Android-dead / desktop-only toggles.
        if (string.Equals(__0, "config.zoomareafilter.name", StringComparison.Ordinal)
            || string.Equals(__0, "config.sheetupscale.name", StringComparison.Ordinal)
            || string.Equals(__0, "config.mapshot.name", StringComparison.Ordinal))
            return false;
        return true;
    }

    private static bool Prefix_TunerSlider(string __0)
    {
        // Hide Android-dead wet puddle scene reflection slider.
        if (string.Equals(__0, "tuner.wetworldpuddlereflection", StringComparison.Ordinal))
            return false;
        return true;
    }
}
