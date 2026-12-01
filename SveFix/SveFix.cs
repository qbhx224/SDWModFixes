using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Network;
using SDWModFixes.Shared;

namespace SDWModFixes;

/// <summary>SVE 安卓修复：TMXL LoadMap 传送后自定义朝向参数修正。</summary>
public sealed class SveFix : IMobileFixPlugin
{
    static IMonitor Monitor = null!;
    static Type TMXLLoadMapFacingDirection;

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        Monitor = registry.Monitor;
        registry.RegisterOnModLoaded(DllNames.StardewValleyExpanded, OnModLoaded);
    }

    static void OnModLoaded(Assembly asm)
    {
        var harmony = new Harmony("SDWModFixes.SveFix");
        TMXLLoadMapFacingDirection = asm.GetType("StardewValleyExpanded.HarmonyPatch_TMXLLoadMapFacingDirection");
        harmony.Patch(
            original: AccessTools.Method(TMXLLoadMapFacingDirection, "ApplyPatch"),
            prefix: new(typeof(SveFix), nameof(TMXLLoadMapFacingDirection_ApplyPatch))
        );
    }

    static bool TMXLLoadMapFacingDirection_ApplyPatch(Harmony harmony, IMonitor monitor)
    {
        monitor.Log("Try fix TMXLLoadMapFacingDirection_ApplyPatch", LogLevel.Trace);
        monitor.Log("Applying Harmony patch \"Sve_TMXMapFacingDir_warpFarmer\": " +
            "prefixing SDV method \"Game1.warpFarmer(LocationRequest, int, int, int)\".");
        harmony.Patch(
            original: AccessTools.Method(typeof(Game1), "warpFarmer",
            [
                typeof(LocationRequest), typeof(int),
                typeof(int), typeof(int),
            ]),
            prefix: new(typeof(SveFix), nameof(Sve_TMXMapFacingDir_warpFarmer))
        );

        return false;
    }

    public static int WhichParameterIsFacingDirection { get; set; } = 4;

    /// <summary>Detects the "facing direction" parameter in a TMXL LoadMap tile property and, if found, modifies the local player's facing direction after warping.</summary>
    static void Sve_TMXMapFacingDir_warpFarmer(LocationRequest locationRequest, int tileX, int tileY,
       ref int facingDirectionAfterWarp)
    {
        try
        {
            //check the player's current tile for a LoadMap property and, if found, get its value
            Vector2 tile = Game1.player.Tile;
            string property = Game1.player.currentLocation?.doesTileHaveProperty((int)tile.X, (int)tile.Y, "TouchAction", "Back");
            if (property?.StartsWith("LoadMap", StringComparison.OrdinalIgnoreCase) == true) //if this is a TMXL LoadMap property
            {
                string[] args = property.Split(' '); //split into separate arguments

                if (args.Length > WhichParameterIsFacingDirection) //if the facing direction argument exists
                {
                    if (int.TryParse(args[WhichParameterIsFacingDirection], out int facingDirection) && facingDirection >= 0 && facingDirection <= 3) //if the value is valid
                    {
                        Monitor.VerboseLog($"SveFix: Applying custom facing direction for LoadMap warp: {facingDirection}");
                        facingDirectionAfterWarp = facingDirection; //edit the original method's argument
                    }
                    else if (string.IsNullOrWhiteSpace(args[WhichParameterIsFacingDirection]) == false) //if the argument was invalid but NOT blank
                    {
                        string locationName = Game1.player.currentLocation?.Name ?? Game1.currentLocation?.Name ?? "null";
                        Monitor.LogOnce(
                            $"SveFix: Ignoring invalid LoadMap facing direction '{args[WhichParameterIsFacingDirection]}' at '{locationName}' ({(int)tile.X},{(int)tile.Y}). TouchAction='{property}'.",
                            LogLevel.Debug);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Monitor.LogOnce($"SveFix: Harmony patch \"{nameof(Sve_TMXMapFacingDir_warpFarmer)}\" has encountered an error. LoadMap tile properties might ignore their custom \"facing direction\" values. Full error message: \n{ex}", LogLevel.Error);
        }
    }
}
