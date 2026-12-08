using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;

namespace SDWModFixes;

/// <summary>
/// Fixes Android-specific transpiler mismatches in third-party Mod draw/UI patches
/// (e.g. WallDecorations + Alternative Textures, Fishing Assistant 3 Sonar preview).
/// </summary>
internal static class ModDrawCompatAdapter
{
    private static IMonitor Monitor = null!;
    private static MethodInfo? FishingFilterVanillaPreview;
    private static PropertyInfo? FishingIsInstalledProp;
    private static FieldInfo? FishingMonitorField;

    public static void Register(IMobileFixRegistry registry)
    {
        Monitor = registry.Monitor;
        registry.RegisterOnModLoaded("WallDecorations.dll", asm => PatchWallDecorations(registry, asm));
        registry.RegisterOnModLoaded("FishingAssistant.dll", asm => PatchFishingAssistant(registry, asm));
    }

    private static void PatchWallDecorations(IMobileFixRegistry registry, Assembly asm)
    {
        try
        {
            Type? patchesType = asm.GetType("WallDecorations.FurniturePatches");
            MethodInfo? transpiler = AccessTools.Method(patchesType, "AlternativeTextures_Draw_Transpiler");
            if (transpiler is null)
                return;

            Harmony harmony = registry.CreateHarmony("SDWModFixes.MobileModUiFix.WallDecorations");
            harmony.Patch(
                original: transpiler,
                finalizer: new HarmonyMethod(typeof(ModDrawCompatAdapter), nameof(Finalizer_WallDecorations_AtTranspiler))
            );
            Monitor.Log("[MobileModUiFix] Guarded WallDecorations AlternativeTextures_Draw_Transpiler for Android.", LogLevel.Trace);
        }
        catch (Exception ex)
        {
            Monitor.Log($"[MobileModUiFix] Failed guarding WallDecorations: {ex.Message}", LogLevel.Trace);
        }
    }

    private static Exception? Finalizer_WallDecorations_AtTranspiler(
        Exception? __exception,
        IEnumerable<CodeInstruction> __0,
        ref IEnumerable<CodeInstruction> __result)
    {
        if (__exception is null)
            return null;

        Monitor.Log($"[MobileModUiFix] Bypassed incompatible WallDecorations AT draw transpiler on Android ({__exception.GetBaseException().Message}); keeping remaining WallDecorations patches active.", LogLevel.Trace);
        __result = __0;
        return null;
    }

    private static void PatchFishingAssistant(IMobileFixRegistry registry, Assembly asm)
    {
        try
        {
            Type? sonarPatchType = asm.GetType("FishingAssistant.Fishing.SonarPreviewPatch");
            MethodInfo? transpileDraw = AccessTools.Method(sonarPatchType, "TranspileDraw");
            FishingFilterVanillaPreview = AccessTools.Method(sonarPatchType, "FilterVanillaPreview");
            FishingIsInstalledProp = AccessTools.Property(sonarPatchType, "IsInstalled");
            FishingMonitorField = AccessTools.Field(sonarPatchType, "monitor");

            if (transpileDraw is null || FishingFilterVanillaPreview is null)
                return;

            Harmony harmony = registry.CreateHarmony("SDWModFixes.MobileModUiFix.FishingAssistant");
            harmony.Patch(
                original: transpileDraw,
                prefix: new HarmonyMethod(typeof(ModDrawCompatAdapter), nameof(Prefix_FishingAssistant_TranspileDraw))
            );
            Monitor.Log("[MobileModUiFix] Adapted FishingAssistant SonarPreviewPatch for Android BobberBar.draw.", LogLevel.Trace);
        }
        catch (Exception ex)
        {
            Monitor.Log($"[MobileModUiFix] Failed adapting FishingAssistant: {ex.Message}", LogLevel.Trace);
        }
    }

    private static bool Prefix_FishingAssistant_TranspileDraw(
        IEnumerable<CodeInstruction> __0,
        ref IEnumerable<CodeInstruction> __result)
    {
        if (FishingFilterVanillaPreview is null)
            return true;

        List<CodeInstruction> codes = __0.ToList();
        var sonarIndices = new List<int>(2);
        for (int i = 0; i < codes.Count; i++)
        {
            if (codes[i].opcode == OpCodes.Ldstr
                && codes[i].operand is string s
                && string.Equals(s, "(O)SonarBobber", StringComparison.Ordinal))
            {
                sonarIndices.Add(i);
            }
        }

        // Let upstream handle PC/2-check builds directly.
        if (sonarIndices.Count != 1)
            return true;

        MethodInfo? listContains = AccessTools.Method(typeof(List<string>), nameof(List<string>.Contains), [typeof(string)]);
        if (listContains is null)
            return true;

        int start = sonarIndices[0];
        int limit = Math.Min(codes.Count, start + 6);
        int containsIdx = -1;
        for (int i = start + 1; i < limit; i++)
        {
            if (codes[i].Calls(listContains))
            {
                containsIdx = i;
                break;
            }
        }

        if (containsIdx < 0)
            return true;

        codes.Insert(containsIdx + 1, new CodeInstruction(OpCodes.Call, FishingFilterVanillaPreview));
        FishingIsInstalledProp?.SetValue(null, true);
        if (FishingMonitorField?.GetValue(null) is IMonitor modMonitor)
            modMonitor.Log("Installed Vanilla Sonar preview suppression compatibility hook.", LogLevel.Trace);

        __result = codes;
        return false;
    }
}
