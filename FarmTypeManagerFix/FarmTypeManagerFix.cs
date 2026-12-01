using System.Reflection;
using HarmonyLib;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Monsters;
using SDWModFixes.Shared;

namespace SDWModFixes;

/// <summary>FarmTypeManager 安卓修复：拦截其 ApplyPatch（避免重复打补丁）并修复 Monster.findPlayer 空结果。</summary>
public sealed class FarmTypeManagerFix : IMobileFixPlugin
{
    static IMonitor Monitor = null!;

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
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
        Harmony harmony = new Harmony(nameof(FarmTypeManagerFix));

        Type? HarmonyPatch_OptimizeMonsterCode = ftm.GetType("FarmTypeManager.ModEntry+HarmonyPatch_OptimizeMonsterCode");
        MethodInfo ApplyPatch_Original = AccessTools.Method(HarmonyPatch_OptimizeMonsterCode, "ApplyPatch");
        harmony.Patch(
            original: ApplyPatch_Original,
            prefix: AccessTools.Method(typeof(FarmTypeManagerFix), nameof(ApplyPatch_EmptyImpl))
        );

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
