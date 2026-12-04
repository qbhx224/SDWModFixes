using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.BellsAndWhistles;
using SDWModFixes.Shared;
using ThreadMonitor = System.Threading.Monitor;

namespace SDWModFixes;

/// <summary>Adapts SVE's LoadMap facing direction and Clint's ambient audio to Android.</summary>
public sealed class SveFix : IMobileFixPlugin
{
    static IMonitor Monitor = null!;
    private static readonly FieldInfo? AmbientEngineField = AccessTools.Field(typeof(AmbientLocationSounds), "engine");
    private static readonly object ClintEnableGate = new();
    private static MethodInfo? ClintEnableMethod;
    private static Type? ClintCueWrapperType;
    private static FieldInfo? WrappedCueField;
    private static PropertyInfo? WrappedCueProperty;
    private static IModHelper? PendingClintHelper;
    private static IMonitor? PendingClintMonitor;

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        Monitor = registry.Monitor;
        registry.RegisterOnModLoaded(DllNames.StardewValleyExpanded, asm => OnModLoaded(registry, asm));
    }

    private static void OnModLoaded(IMobileFixRegistry registry, Assembly asm)
    {
        Harmony harmony = registry.CreateHarmony("SDWModFixes.SveFix");
        PatchClintVolumeControl(harmony, asm);

        Type? facingDirectionPatcher = asm.GetType("StardewValleyExpanded.HarmonyPatch_TMXLLoadMapFacingDirection");
        if (facingDirectionPatcher is not null && AccessTools.Method(facingDirectionPatcher, "ApplyPatch") is { } apply)
            harmony.Patch(apply, prefix: new(typeof(SveFix), nameof(TMXLLoadMapFacingDirection_ApplyPatch)));
    }

    private static void PatchClintVolumeControl(Harmony harmony, Assembly asm)
    {
        Type? control = asm.GetType("StardewValleyExpanded.ClintVolumeControl");
        if (control is null)
            return;

        ClintCueWrapperType = AccessTools.Inner(control, "CueWrapper");
        ClintEnableMethod = AccessTools.Method(control, "Enable", [typeof(IModHelper), typeof(IMonitor)]);
        MethodInfo? initShared = AccessTools.Method(typeof(AmbientLocationSounds), nameof(AmbientLocationSounds.InitShared), Type.EmptyTypes);
        if (AmbientEngineField is not null && ClintEnableMethod is { IsStatic: true } enable && initShared is not null)
        {
            harmony.Patch(initShared, postfix: new(typeof(SveFix), nameof(Postfix_AmbientInitShared)));
            harmony.Patch(enable,
                prefix: new(typeof(SveFix), nameof(Prefix_ClintEnable)),
                finalizer: new(typeof(SveFix), nameof(Finalizer_ClintEnable)));
        }

        if (ClintCueWrapperType is not { } wrapper)
            return;

        WrappedCueField = AccessTools.Field(wrapper, "<WrappedCue>k__BackingField") ?? AccessTools.Field(wrapper, "WrappedCue");
        WrappedCueProperty = AccessTools.Property(wrapper, "WrappedCue");
        if (WrappedCueField is null && WrappedCueProperty?.GetMethod is null)
            return;

        foreach (var (name, parameters) in new (string, Type[])[]
        {
            ("SetVariable", [typeof(string), typeof(float)]),
            ("SetVariable", [typeof(string), typeof(int)]),
            ("Play", Type.EmptyTypes),
            ("Pause", Type.EmptyTypes),
            ("Resume", Type.EmptyTypes),
            ("Stop", [typeof(AudioStopOptions)]),
            ("Dispose", Type.EmptyTypes)
        })
        {
            if (AccessTools.Method(wrapper, name, parameters) is { } operation)
                harmony.Patch(operation, prefix: new(typeof(SveFix), nameof(Prefix_CueOperation)));
        }

        if (AccessTools.Method(wrapper, "GetVariable", [typeof(string)]) is { ReturnType: var resultType } getVariable && resultType == typeof(float))
            harmony.Patch(getVariable, prefix: new(typeof(SveFix), nameof(Prefix_CueGetVariable)));
    }

    private static bool Prefix_ClintEnable(IModHelper __0, IMonitor __1, out bool __state)
    {
        __state = false;
        ThreadMonitor.Enter(ClintEnableGate, ref __state);
        object? engine = AmbientEngineField?.GetValue(null);
        if (engine is not null)
            return ClintCueWrapperType?.IsInstanceOfType(engine) != true;

        PendingClintHelper = __0;
        PendingClintMonitor = __1;
        __1.LogOnce("[SveFix] Waiting for the ambient engine before enabling Clint's volume control.", LogLevel.Trace);
        return false;
    }

    private static void Finalizer_ClintEnable(bool __state)
    {
        if (__state)
            ThreadMonitor.Exit(ClintEnableGate);
    }

    private static void Postfix_AmbientInitShared()
    {
        IModHelper helper;
        IMonitor monitor;
        lock (ClintEnableGate)
        {
            if (PendingClintHelper is not { } pendingHelper || PendingClintMonitor is not { } pendingMonitor
                || AmbientEngineField?.GetValue(null) is not { } engine)
                return;

            PendingClintHelper = null;
            PendingClintMonitor = null;
            if (ClintCueWrapperType?.IsInstanceOfType(engine) == true)
                return;

            helper = pendingHelper;
            monitor = pendingMonitor;
        }

        try
        {
            ClintEnableMethod?.Invoke(null, [helper, monitor]);
        }
        catch (Exception ex)
        {
            monitor.LogOnce($"[SveFix] Could not enable Clint's ambient volume control: {ex.GetBaseException().Message}", LogLevel.Warn);
        }
    }

    private static bool Prefix_CueOperation(object __instance)
    {
        object? cue = WrappedCueField is { } field ? field.GetValue(__instance) : WrappedCueProperty?.GetValue(__instance);
        return cue is not null;
    }

    private static bool Prefix_CueGetVariable(object __instance, ref float __result)
    {
        if (Prefix_CueOperation(__instance))
            return true;

        __result = 0f;
        return false;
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
            string? property = Game1.player.currentLocation?.doesTileHaveProperty((int)tile.X, (int)tile.Y, "TouchAction", "Back");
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
