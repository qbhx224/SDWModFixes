using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using SDWModFixes.Shared;

namespace SDWModFixes;

/// <summary>
/// Runtime Android optimizer &amp; compatibility fix for stock SDV-Radiance (phuicmt.SDVRadiance).
/// Injects mobile shader variants, selective fp16 precision, TBDR DiscardContents scratch targets,
/// 2-level BloomWide, RadianceCascades throttling/fallback, reflection 30Hz reuse, UMA memory caps,
/// background-resume cache invalidation, and Soft4x sprite-swap protection.
/// </summary>
public sealed class SdvRadianceFix : IMobileFixPlugin
{
    internal static IMonitor Monitor = null!;
    internal static Assembly? TargetAssembly;
    internal static MobileGpuTier GpuTier = MobileGpuTier.Mid;

    private static readonly byte[] HalfPrecision = "precision mediump float;"u8.ToArray();
    private static readonly byte[] FullPrecision = "precision highp   float;"u8.ToArray();

    private static readonly Dictionary<string, string> EmbeddedShaderResources = new(StringComparer.OrdinalIgnoreCase)
    {
        ["water.mgfxo"] = "SDWModFixes.SdvRadianceFix.Assets.water.mgfxo",
        ["floodlight.mgfxo"] = "SDWModFixes.SdvRadianceFix.Assets.floodlight.mgfxo",
        ["cascades.mgfxo"] = "SDWModFixes.SdvRadianceFix.Assets.cascades.mgfxo",
    };

    private static readonly HashSet<string> ScratchTargetFields = new(StringComparer.Ordinal)
    {
        "_sceneRenderTarget",
        "_halfResolutionScratchA",
        "_halfResolutionScratchB",
        "_quarterScratchA",
        "_quarterScratchB",
        "_floodHalfLit",
        "_classicHalfLight",
    };

    [ThreadStatic]
    private static string? _loadingEffectFile;

    private static bool _waterMobileLoaded;
    private static bool _floodMobileLoaded;
    private static bool _cascadeMobileLoaded;

    private static MethodInfo? _shaderPrecisionRaised;
    private static FieldInfo? _pipelineDeviceField;
    private static MethodInfo? _vramTrackMethod;
    private static FieldInfo? _wideGlowLevelsField;

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        Monitor = registry.Monitor;
        registry.RegisterOnModLoaded(DllNames.SdvRadiance, asm => OnModLoaded(registry, asm));
    }

    private static void OnModLoaded(IMobileFixRegistry registry, Assembly asm)
    {
        TargetAssembly = asm;
        GpuTier = MobileGpuClassifier.Tier;
        string renderer = MobileGpuClassifier.RendererName ?? "unknown";
        Monitor.Log($"[SdvRadianceFix] Detected mobile GPU '{renderer}' -> tier {GpuTier}.", LogLevel.Info);

        Harmony harmony = registry.CreateHarmony("SDWModFixes.SdvRadianceFix");
        var patcher = new MobilePatch(harmony, Monitor, typeof(SdvRadianceFix));

        // Detect if an upstream SDV-Radiance build already includes our mobile optimization PR.
        Type? platformReport = asm.GetType("SDVRadiance.PlatformReport");
        bool upstreamAlreadyOptimized = platformReport?.GetProperty("MobileTier", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) is not null;
        if (upstreamAlreadyOptimized)
        {
            Monitor.Log("[SdvRadianceFix] Detected native mobile optimizations in SDV-Radiance; yielding perf patches and keeping Soft4x Android guard only.", LogLevel.Info);
            SdvRadianceRuntimePatches.ApplySoft4xGuardOnly(harmony, asm);
            return;
        }

        int applied = 0;

        // 1. Mobile shader replacement + selective fp16 (bloom #3, tiltshift #2).
        Type? pipelineType = asm.GetType("SDVRadiance.RenderPipeline");
        Type? shaderPrecisionType = asm.GetType("SDVRadiance.ShaderPrecision");
        Type? vramTallyType = asm.GetType("SDVRadiance.VramTally");
        _pipelineDeviceField = pipelineType is null ? null : AccessTools.Field(pipelineType, "_device");
        _wideGlowLevelsField = pipelineType is null ? null : AccessTools.Field(pipelineType, "_wideGlowLevels");
        _shaderPrecisionRaised = shaderPrecisionType is null ? null : AccessTools.Method(shaderPrecisionType, "Raised", [typeof(IMonitor)]);
        _vramTrackMethod = vramTallyType is null ? null : AccessTools.Method(vramTallyType, "Track", [typeof(RenderTarget2D), typeof(string)]);

        if (pipelineType is not null && shaderPrecisionType is not null)
        {
            if (patcher.Apply(AccessTools.Method(pipelineType, "LoadEffect", [typeof(string)]),
                prefix: nameof(Prefix_LoadEffect),
                postfix: nameof(Postfix_LoadEffect),
                finalizer: nameof(Finalizer_LoadEffect)))
                applied++;

            if (patcher.Apply(AccessTools.Method(shaderPrecisionType, "Prepare", [typeof(byte[]), typeof(IMonitor)]),
                prefix: nameof(Prefix_ShaderPrecisionPrepare)))
                applied++;

            // 2. Switch Water / FloodLight / Cascade techniques to Mobile variants when loaded.
            if (patcher.Apply(AccessTools.Method(pipelineType, "RenderWater"),
                transpiler: nameof(Transpiler_UseWaterMobile)))
                applied++;

            if (patcher.Apply(AccessTools.Method(pipelineType, "RenderFloodLight"),
                transpiler: nameof(Transpiler_UseFloodMobile)))
                applied++;

            // 3. TBDR DiscardContents on strictly single-write scratch RenderTargets.
            foreach (string methodName in new[] { "EnsureTargets", "EnsureSoftEffectTargets", "QuarterScratch" })
            {
                if (patcher.Apply(AccessTools.Method(pipelineType, methodName),
                    transpiler: nameof(Transpiler_ScratchTargetsDiscardContents)))
                    applied++;
            }

            // 4. BloomWide: 2 Mip levels instead of 3 on mobile.
            if (patcher.Apply(AccessTools.Method(pipelineType, "EnsureWideGlowLevels"),
                prefix: nameof(Prefix_EnsureWideGlowLevels)))
                applied++;
        }

        // 5. RadianceCascades: Low-tier fallback via BuildCascades (no ref struct) + Mobile technique via DrawPass.
        if (pipelineType is not null)
        {
            if (patcher.Apply(AccessTools.Method(pipelineType, "BuildCascades"),
                prefix: nameof(Prefix_BuildCascades)))
                applied++;
        }

        Type? cascadesType = asm.GetType("SDVRadiance.RadianceCascades");
        if (cascadesType is not null)
        {
            if (patcher.Apply(AccessTools.Method(cascadesType, "DrawPass"),
                prefix: nameof(Prefix_CascadeDrawPass)))
                applied++;
        }

        // 6. Reflection throttling, SheetPixels budget, resume recovery, GPU tier scaling, UI cleanup, Soft4x guard.
        applied += SdvRadianceRuntimePatches.ApplyAll(harmony, asm);

        Monitor.Log($"[SdvRadianceFix] Active ({applied} patch group(s) applied for tier {GpuTier}).", LogLevel.Info);
    }

    private static void Prefix_LoadEffect(string file, out bool __state)
    {
        _loadingEffectFile = file;
        __state = true;
    }

    private static bool _gpuTierLoggedFromGl;

    internal static void RefreshGpuTierOnGlThread()
    {
        if (_gpuTierLoggedFromGl)
            return;
        string? renderer = MobileGpuClassifier.RendererName;
        if (string.IsNullOrWhiteSpace(renderer))
            return;
        _gpuTierLoggedFromGl = true;
        GpuTier = MobileGpuClassifier.Classify(renderer);
        Monitor.Log($"[SdvRadianceFix] Resolved GL renderer '{renderer}' -> tier {GpuTier}.", LogLevel.Info);
    }

    private static void Postfix_LoadEffect(string file, Effect? __result)
    {
        RefreshGpuTierOnGlThread();
        if (__result is null)
            return;
        if (string.Equals(file, "water.mgfxo", StringComparison.OrdinalIgnoreCase))
            _waterMobileLoaded = __result.Techniques["WaterMobile"] is not null;
        else if (string.Equals(file, "floodlight.mgfxo", StringComparison.OrdinalIgnoreCase))
            _floodMobileLoaded = __result.Techniques["FloodLightMobile"] is not null;
        else if (string.Equals(file, "cascades.mgfxo", StringComparison.OrdinalIgnoreCase))
            _cascadeMobileLoaded = __result.Techniques["CascadeMobile"] is not null;
    }

    private static void Finalizer_LoadEffect(bool __state)
    {
        if (__state)
            _loadingEffectFile = null;
    }

    private static bool Prefix_ShaderPrecisionPrepare(ref byte[] compiled, IMonitor monitor, ref byte[] __result)
    {
        string? file = _loadingEffectFile;
        if (!string.IsNullOrEmpty(file) && EmbeddedShaderResources.TryGetValue(file, out string? resourceName))
        {
            byte[]? embedded = ReadEmbeddedResource(resourceName);
            if (embedded is { Length: > 0 })
                compiled = embedded;
        }

        bool raised = _shaderPrecisionRaised?.Invoke(null, [monitor]) is true;
        if (!raised)
        {
            __result = compiled;
            return false;
        }

        int highpOnlyIndex = -1;
        if (string.Equals(file, "bloom.mgfxo", StringComparison.OrdinalIgnoreCase))
            highpOnlyIndex = 3;
        else if (string.Equals(file, "tiltshift.mgfxo", StringComparison.OrdinalIgnoreCase))
            highpOnlyIndex = 2;

        byte[] prepared = (byte[])compiled.Clone();
        int at = 0;
        int shaderIndex = 0;
        while (true)
        {
            int found = prepared.AsSpan(at).IndexOf(HalfPrecision);
            if (found < 0)
                break;
            at += found;
            if (highpOnlyIndex < 0 || shaderIndex == highpOnlyIndex)
                FullPrecision.CopyTo(prepared, at);
            shaderIndex++;
            at += HalfPrecision.Length;
        }

        __result = prepared;
        return false;
    }

    private static byte[]? ReadEmbeddedResource(string resourceName)
    {
        try
        {
            using Stream? stream = typeof(SdvRadianceFix).Assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
                return null;
            using var ms = new MemoryStream((int)stream.Length);
            stream.CopyTo(ms);
            return ms.ToArray();
        }
        catch (Exception ex)
        {
            Monitor.LogOnce($"[SdvRadianceFix] Failed to read embedded shader '{resourceName}': {ex.Message}", LogLevel.Warn);
            return null;
        }
    }

    internal static EffectTechnique SelectTechnique(EffectTechniqueCollection techniques, string desktopName, string mobileName, bool mobileLoaded)
    {
        if (mobileLoaded)
        {
            EffectTechnique? mobile = techniques[mobileName];
            if (mobile is not null)
                return mobile;
        }
        return techniques[desktopName];
    }

    private static IEnumerable<CodeInstruction> Transpiler_UseWaterMobile(IEnumerable<CodeInstruction> instructions)
        => ReplaceTechniqueLookup(instructions, "Water", nameof(SelectWaterTechnique));

    private static IEnumerable<CodeInstruction> Transpiler_UseFloodMobile(IEnumerable<CodeInstruction> instructions)
        => ReplaceTechniqueLookup(instructions, "FloodLight", nameof(SelectFloodTechnique));

    private static IEnumerable<CodeInstruction> Transpiler_UseCascadeMobile(IEnumerable<CodeInstruction> instructions)
        => ReplaceTechniqueLookup(instructions, "Cascade", nameof(SelectCascadeTechnique));

    private static EffectTechnique SelectWaterTechnique(EffectTechniqueCollection techniques)
        => SelectTechnique(techniques, "Water", "WaterMobile", _waterMobileLoaded);

    private static EffectTechnique SelectFloodTechnique(EffectTechniqueCollection techniques)
        => SelectTechnique(techniques, "FloodLight", "FloodLightMobile", _floodMobileLoaded);

    private static EffectTechnique SelectCascadeTechnique(EffectTechniqueCollection techniques)
        => SelectTechnique(techniques, "Cascade", "CascadeMobile", _cascadeMobileLoaded);

    private static IEnumerable<CodeInstruction> ReplaceTechniqueLookup(IEnumerable<CodeInstruction> instructions, string desktopName, string helperName)
    {
        List<CodeInstruction> list = new(instructions);
        MethodInfo? indexer = AccessTools.Method(typeof(EffectTechniqueCollection), "get_Item", [typeof(string)]);
        MethodInfo? helper = AccessTools.Method(typeof(SdvRadianceFix), helperName, [typeof(EffectTechniqueCollection)]);
        if (indexer is null || helper is null)
            return list;

        for (int i = 0; i < list.Count - 1; i++)
        {
            if (list[i].opcode == OpCodes.Ldstr
                && list[i].operand is string s
                && string.Equals(s, desktopName, StringComparison.Ordinal)
                && list[i + 1].Calls(indexer))
            {
                list[i].opcode = OpCodes.Nop;
                list[i].operand = null;
                list[i + 1] = new CodeInstruction(OpCodes.Call, helper);
                break;
            }
        }
        return list;
    }

    private static IEnumerable<CodeInstruction> Transpiler_ScratchTargetsDiscardContents(IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> list = new(instructions);
        MethodInfo? helper = AccessTools.Method(typeof(SdvRadianceFix), nameof(CreateScratchRenderTarget));
        if (helper is null)
            return list;

        for (int i = 0; i < list.Count - 1; i++)
        {
            if ((list[i].opcode == OpCodes.Call || list[i].opcode == OpCodes.Callvirt)
                && list[i].operand is MethodInfo mi
                && string.Equals(mi.Name, "CreateRenderTarget", StringComparison.Ordinal)
                && mi.GetParameters().Length == 3
                && list[i + 1].opcode == OpCodes.Stfld
                && list[i + 1].operand is FieldInfo fi
                && ScratchTargetFields.Contains(fi.Name))
            {
                list[i] = new CodeInstruction(OpCodes.Call, helper);
            }
        }
        return list;
    }

    private static RenderTarget2D CreateScratchRenderTarget(object pipeline, int width, int height, SurfaceFormat format)
    {
        var device = (GraphicsDevice)_pipelineDeviceField!.GetValue(pipeline)!;
        var rt = new RenderTarget2D(device, width, height, false, format, DepthFormat.None, 0, RenderTargetUsage.DiscardContents);
        if (_vramTrackMethod is not null)
        {
            try
            {
                if (_vramTrackMethod.Invoke(null, [rt, "effect chain buffers"]) is RenderTarget2D tracked)
                    return tracked;
            }
            catch
            {
                // Ignore tracking mismatch on future versions.
            }
        }
        return rt;
    }

    private static void Prefix_EnsureWideGlowLevels(object __instance)
    {
        if (_wideGlowLevelsField is null)
            return;
        if (_wideGlowLevelsField.GetValue(__instance) is RenderTarget2D?[] levels && levels.Length > 2)
        {
            for (int i = 2; i < levels.Length; i++)
            {
                try { levels[i]?.Dispose(); } catch { }
            }
            var resized = new RenderTarget2D?[2];
            resized[0] = levels[0];
            resized[1] = levels[1];
            _wideGlowLevelsField.SetValue(__instance, resized);
        }
    }

    private static bool Prefix_BuildCascades(ref bool __result)
    {
        // Low-tier mobile GPUs fall back to lightweight CPU Flood lightmap.
        if (GpuTier == MobileGpuTier.Low)
        {
            __result = false;
            return false;
        }
        return true;
    }

    private static void Prefix_CascadeDrawPass(Effect __1)
    {
        if (_cascadeMobileLoaded && __1?.Techniques["CascadeMobile"] is { } mobile)
            __1.CurrentTechnique = mobile;
    }
}
