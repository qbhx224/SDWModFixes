using System.Reflection;
using System.Text;
using HarmonyLib;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Monsters;
using SDWModFixes.Shared;

namespace SDWModFixes;

/// <summary>FarmTypeManager 安卓修复：拦截其 ApplyPatch（避免重复打补丁）、修复 Monster.findPlayer 空结果，并跳过未变更 JSON 的重复写盘。</summary>
public sealed class FarmTypeManagerFix : IMobileFixPlugin
{
    static IMonitor Monitor = null!;
    static IMobileFixRegistry Registry = null!;
    static MethodInfo? JsonSerializeMethod;

    [ThreadStatic] static int FtmWriteScopeDepth;
    [ThreadStatic] static int UnchangedJsonFiles;
    [ThreadStatic] static long SkippedWriteBytes;

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        Registry = registry;
        Monitor = registry.Monitor;
        registry.RegisterOnModLoaded(DllNames.FarmTypeManager, OnAsmLoaded);
    }

    static void OnAsmLoaded(Assembly asm)
    {
        Monitor.Log("[ModFixPlugin] start FarmTypeManagerFix");
        try
        {
            ApplyFix(asm);
        }
        catch (Exception ex)
        {
            Monitor.Log(ex.ToString(), LogLevel.Error);
        }
        Monitor.Log("[ModFixPlugin] done FarmTypeManagerFix");
    }

    static void ApplyFix(Assembly ftm)
    {
        Monitor.Log("Start patching fix");
        Harmony harmony = Registry.CreateHarmony("SDWModFixes.FarmTypeManagerFix");

        Type? HarmonyPatch_OptimizeMonsterCode = ftm.GetType("FarmTypeManager.ModEntry+HarmonyPatch_OptimizeMonsterCode");
        MethodInfo? ApplyPatch_Original = HarmonyPatch_OptimizeMonsterCode is not null
            ? AccessTools.Method(HarmonyPatch_OptimizeMonsterCode, "ApplyPatch")
            : null;
        if (ApplyPatch_Original is not null)
        {
            harmony.Patch(
                original: ApplyPatch_Original,
                prefix: AccessTools.Method(typeof(FarmTypeManagerFix), nameof(ApplyPatch_EmptyImpl))
            );
        }

        Monitor.Log($"Applying Harmony patch \"{nameof(FarmTypeManagerFix)}\": prefixing SDV method \"Monster.findPlayer\".", LogLevel.Trace);
        harmony.Patch(
            original: AccessTools.Method(typeof(Monster), "findPlayer", new Type[] { }),
            prefix: new HarmonyMethod(typeof(FarmTypeManagerFix), nameof(Monster_findPlayer_Prefix))
        );

        Monitor.Log($"Applying Harmony patch \"{nameof(FarmTypeManagerFix)}\": postfixing SDV method \"Monster.findPlayer\".", LogLevel.Trace);
        harmony.Patch(
            original: AccessTools.Method(typeof(Monster), "findPlayer", new Type[] { }),
            postfix: new HarmonyMethod(typeof(FarmTypeManagerFix), nameof(Monster_findPlayer_Postfix))
        );

        TryInstallWriteJsonDedup(harmony, ftm);
    }

    static void TryInstallWriteJsonDedup(Harmony harmony, Assembly ftm)
    {
        try
        {
            Type? modEntry = ftm.GetType("FarmTypeManager.ModEntry");
            Type? utility = ftm.GetType("FarmTypeManager.ModEntry+Utility");
            Type? farmConfigType = ftm.GetType("FarmTypeManager.ModEntry+FarmConfig");
            Type? internalSaveDataType = ftm.GetType("FarmTypeManager.ModEntry+InternalSaveData");
            if (modEntry is null || utility is null || farmConfigType is null || internalSaveDataType is null)
                return;

            Type? jsonHelperType = AppDomain.CurrentDomain.GetAssemblies()
                .Select(a => a.GetType("StardewModdingAPI.Toolkit.Serialization.JsonHelper", throwOnError: false))
                .FirstOrDefault(t => t is not null);
            if (jsonHelperType is null)
                return;

            MethodInfo? writeJsonOpen = jsonHelperType
                .GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .FirstOrDefault(m => m.Name == "WriteJsonFile" && m.IsGenericMethodDefinition && m.GetParameters().Length == 2);
            JsonSerializeMethod = jsonHelperType
                .GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .FirstOrDefault(m => m.Name == "Serialize" && !m.IsGenericMethodDefinition && m.GetParameters().Length == 1);
            if (writeJsonOpen is null || JsonSerializeMethod is null)
                return;

            var scopePrefix = new HarmonyMethod(typeof(FarmTypeManagerFix), nameof(FtmWriteScope_Prefix));
            var scopeFinalizer = new HarmonyMethod(typeof(FarmTypeManagerFix), nameof(FtmWriteScope_Finalizer));

            int scopedMethods = 0;
            foreach (MethodInfo? m in new[]
            {
                AccessTools.Method(utility, "LoadFarmData"),
                AccessTools.Method(utility, "LoadFarmDataForApi"),
                AccessTools.Method(modEntry, "DayEnding"),
                AccessTools.Method(modEntry, "BeforeMidDaySave")
            })
            {
                if (m is null) continue;
                harmony.Patch(m, prefix: scopePrefix, finalizer: scopeFinalizer);
                scopedMethods++;
            }

            if (scopedMethods == 0)
                return;

            var writePrefix = new HarmonyMethod(typeof(FarmTypeManagerFix), nameof(JsonHelper_WriteJsonFile_Prefix));
            harmony.Patch(writeJsonOpen.MakeGenericMethod(farmConfigType), prefix: writePrefix);
            harmony.Patch(writeJsonOpen.MakeGenericMethod(internalSaveDataType), prefix: writePrefix);
            Monitor.Log($"[FarmTypeManagerFix] JSON write deduplication active ({scopedMethods} scopes).", LogLevel.Trace);
        }
        catch (Exception ex)
        {
            Monitor.Log($"[FarmTypeManagerFix] Could not enable JSON write deduplication: {ex.Message}", LogLevel.Trace);
        }
    }

    static void FtmWriteScope_Prefix(out bool __state)
    {
        __state = true;
        if (FtmWriteScopeDepth == 0)
        {
            UnchangedJsonFiles = 0;
            SkippedWriteBytes = 0;
        }
        FtmWriteScopeDepth++;
    }

    static void FtmWriteScope_Finalizer(bool __state)
    {
        if (!__state)
            return;

        if (FtmWriteScopeDepth > 0)
            FtmWriteScopeDepth--;

        if (FtmWriteScopeDepth == 0 && UnchangedJsonFiles > 0)
        {
            Monitor.Log($"[FarmTypeManagerFix] Skipped writing {UnchangedJsonFiles} unchanged JSON file(s) ({SkippedWriteBytes} B saved).", LogLevel.Trace);
            UnchangedJsonFiles = 0;
            SkippedWriteBytes = 0;
        }
    }

    static bool JsonHelper_WriteJsonFile_Prefix(object __instance, string __0, object? __1)
    {
        if (FtmWriteScopeDepth <= 0 || JsonSerializeMethod is null || string.IsNullOrWhiteSpace(__0) || __1 is null)
            return true;

        try
        {
            if (!File.Exists(__0))
                return true;

            if (JsonSerializeMethod.Invoke(__instance, [__1]) is not string serialized)
                return true;

            string existing = File.ReadAllText(__0, Encoding.UTF8);
            if (string.Equals(existing, serialized, StringComparison.Ordinal))
            {
                UnchangedJsonFiles++;
                SkippedWriteBytes += Encoding.UTF8.GetByteCount(serialized);
                return false;
            }
        }
        catch
        {
            // Fall back to standard write on any comparison error.
        }

        return true;
    }

    public static bool ApplyPatch_EmptyImpl(Harmony harmony) => false;

    static bool Monster_findPlayer_Prefix(ref Farmer __result)
    {
        try
        {
            if (!Context.IsMultiplayer) //if this is NOT a multiplayer session
            {
                __result = Game1.player; //return the current player
                return false; //skip the original method
            }
            else
                return true; //call the original method
        }
        catch (Exception ex)
        {
            Monitor.LogOnce($"Harmony patch \"{nameof(Monster_findPlayer_Prefix)}\" has encountered an error. Monsters might cause the game to run slower in single-player mode. Full error message: \n{ex}", LogLevel.Error);
            return true; //call the original method
        }
    }

    static void Monster_findPlayer_Postfix(ref Farmer __result)
    {
        try
        {
            if (__result == null) //if this method failed to return a farmer (possible due to other mods' patches, multiplayer/threading issues, etc)
            {
                __result = Game1.player; //assign the local player (should never be null because it causes immediate crashes in most contexts, but may still be possible)

                if (__result == null) //if the result is somehow still null
                {
                    Monitor.LogOnce("Monster.findPlayer and Game1.player both returned null. If errors occur, please share your full log file with this mod's developer.", LogLevel.Debug);
                    return;
                }
                else
                {
                    Monitor.LogOnce("Monster.findPlayer returned null. Using Game1.player instead.", LogLevel.Trace);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            Monitor.LogOnce($"Harmony patch \"{nameof(Monster_findPlayer_Postfix)}\" has encountered an error. Full error message: \n{ex}", LogLevel.Error);
            return; //call the original method
        }
    }
}
