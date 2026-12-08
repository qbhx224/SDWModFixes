using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using System.Xml;
using System.Xml.Serialization;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using SDWModFixes.Shared;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Quests;
using StardewValley.SaveSerialization;
using SObject = StardewValley.Object;

namespace SDWModFixes;

/// <summary>Adapts upstream and community Android builds of SpaceCore to the Android game and .NET runtime.</summary>
public sealed class SpaceCoreFix : IMobileFixPlugin
{
    private const string ModTypeName = "SpaceCore.SpaceCore";
    private const string CurrencyPatchName = "SpaceCore.VanillaAssetExpansion.FarmerAlwaysAcceptVirtualCurrencyPatch1";
    private const string NpcDrawPatchName = "SpaceCore.Patches.AnimatedSpriteDrawExtrasPatch3";
    private const string NpcMarriagePatchName = "SpaceCore.Patches.NpcIsMarriedNotReallyInSomeCasesPatch";

    private static readonly Type[] PatcherApplyParameters = [typeof(Harmony), typeof(IMonitor)];
    private static readonly Type[] InitializeSerializerParameters = [typeof(Type), typeof(Type[])];
    private static readonly ConcurrentDictionary<Type, object> SerializerLocks = new();
    private static readonly ConcurrentDictionary<Type, FieldInfo> LegacySerializerCaches = new();
    private static readonly (Type RootType, string ExtrasField)[] SerializerRoots =
    [
        (typeof(SaveGame), "VanillaMainTypes"),
        (typeof(Farmer), "VanillaFarmerTypes"),
        (typeof(GameLocation), "VanillaGameLocationTypes"),
        (typeof(DescriptionElement), "VanillaDescriptionElementTypes"),
        (typeof(DescriptionElement), "VanillaLegacyDescriptionElementTypes")
    ];

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        registry.RegisterOnModLoaded(DllNames.SpaceCore, asm => OnModLoaded(registry, asm));
    }

    private static void OnModLoaded(IMobileFixRegistry registry, Assembly asm)
    {
        IMonitor monitor = registry.Monitor;
        Harmony harmony = registry.CreateHarmony("SDWModFixes.SpaceCoreFix");
        Type fix = typeof(SpaceCoreFix);
        Type? modType = asm.GetType(ModTypeName);
        TryPatch(harmony, monitor, FindMethod(modType, "GatherLocals", Type.EmptyTypes), fix, prefix: nameof(Prefix_GatherLocals));

        Type? patcherInterface = asm.GetType("Spacechase.Shared.Patching.IPatcher");
        if (patcherInterface?.IsInterface == true)
        {
            Type? patcher = asm.GetType("Spacechase.Shared.Patching.HarmonyPatcher");
            MethodInfo? apply = FindMethod(patcher, "Apply", [typeof(Mod), patcherInterface.MakeArrayType()]);
            if (apply is { IsStatic: true } && apply.ReturnType == typeof(Harmony))
                TryPatch(harmony, monitor, apply, fix, prefix: nameof(Prefix_HarmonyPatcherApply));
        }

        foreach (var (patcherName, prefix) in new (string, string)[]
        {
            ("SerializationPatcher", nameof(Prefix_SerializationPatcherApply)),
            ("Game1Patcher", nameof(Prefix_Game1PatcherApply)),
            ("ForgeMenuPatcher", nameof(Prefix_ForgeMenuPatcherApply)),
            ("SkillBuffPatcher", nameof(Prefix_SkillBuffPatcherApply))
        })
        {
            Type? patcher = asm.GetType("SpaceCore.Patches." + patcherName);
            TryPatch(harmony, monitor, FindMethod(patcher, "Apply", PatcherApplyParameters), fix, prefix: prefix);
        }

        Type? manager = asm.GetType("SpaceCore.Framework.SerializerManager");
        if (manager is not null)
        {
            FieldInfo? cache = AccessTools.DeclaredField(manager, "serializersAlreadyDone");
            if (cache?.FieldType == typeof(Dictionary<Type, XmlSerializer>))
                LegacySerializerCaches[manager] = cache;

            TryPatch(harmony, monitor, FindMethod(manager, "InitializeSerializer", InitializeSerializerParameters), fix,
                prefix: nameof(Prefix_InitializeSerializer), finalizer: nameof(Finalizer_InitializeSerializer));
            TryPatch(harmony, monitor, FindMethod(manager, "InitializeSerializers", Type.EmptyTypes), fix,
                prefix: nameof(Prefix_InitializeSerializers), postfix: nameof(Postfix_InitializeSerializers));
        }

        Type? savePatcher = asm.GetType("SpaceCore.Patches.SaveGamePatcher");
        TryPatch(harmony, monitor, FindMethod(savePatcher, "GetLoadEnumeratorMethods", Type.EmptyTypes), fix,
            prefix: nameof(Prefix_GetLoadEnumeratorMethods));

        MethodInfo? serializeProxy = FindMethod(savePatcher, "SerializeProxy", [typeof(XmlWriter), typeof(object)]);
        if (serializeProxy is not { IsStatic: true })
            return;

        try
        {
            if (PatchProcessor.GetOriginalInstructions(serializeProxy).Any(LoadsLegacyFarmerSerializer))
                TryPatch(harmony, monitor, serializeProxy, fix, transpiler: nameof(Transpile_SerializeProxy));
        }
        catch (Exception ex)
        {
            monitor.Log($"[SpaceCoreFix] Could not inspect SerializeProxy: {ex.GetBaseException().Message}", LogLevel.Warn);
        }
    }

    private static bool Prefix_GatherLocals() => false;

    private static bool Prefix_GetLoadEnumeratorMethods(ref IEnumerable<MethodBase> __result)
    {
        var ret = new List<MethodBase>();
        foreach (Type nested in typeof(SaveGame).GetNestedTypes(BindingFlags.NonPublic))
        {
            if (nested.Name.Contains("getLoadEnumerator", StringComparison.Ordinal))
            {
                MethodInfo? moveNext = nested.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (moveNext is not null)
                    ret.Add(moveNext);
            }
            else if (nested.Name.Contains("<>", StringComparison.Ordinal) && nested.Name != "<>c")
            {
                foreach (MethodInfo m in nested.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (m.Name.Contains("getLoadEnumerator", StringComparison.Ordinal) && m.GetParameters().Length == 0)
                    {
                        ret.Add(m);
                        break;
                    }
                }
            }
        }

        foreach (MethodInfo m in typeof(LoadGameMenu).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (m.Name.Contains("<FindSaveGames>", StringComparison.Ordinal)
                && (m.Name.Contains("TryReadSaveData", StringComparison.Ordinal)
                    || m.Name.Contains("TryReadSaveInfo", StringComparison.Ordinal)))
            {
                ret.Add(m);
            }
        }

        // Android 1.6.15.3 legitimately contains 5 targets (extra TryReadSaveInfo/TryReadSaveData local function).
        // Returning them directly preserves all SpaceCore deserialization hooks without emitting the PC-only "expected 4" warning.
        MethodInfo? tryReadSaveFile = AccessTools.Method(typeof(SaveGame), "TryReadSaveFile");
        if (tryReadSaveFile is not null)
            ret.Add(tryReadSaveFile);

        __result = ret;
        return false;
    }

    private static bool Prefix_HarmonyPatcherApply(Mod __0, object[] __1, MethodBase __originalMethod, ref Harmony __result)
    {
        Harmony harmony = new(__0.ModManifest.UniqueID);
        IMonitor monitor = __0.Monitor;
        Assembly asm = __originalMethod.DeclaringType!.Assembly;
        Type?[] types;
        try
        {
            types = asm.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types;
            monitor.Log($"[SpaceCoreFix] Some SpaceCore types could not be loaded: {ex.Message}", LogLevel.Debug);
        }

        foreach (Type? type in types)
        {
            if (type is null)
                continue;

            try
            {
                if (!type.IsDefined(typeof(HarmonyPatch), inherit: false) || type.FullName == NpcMarriagePatchName)
                    continue;

                if (type.FullName == CurrencyPatchName)
                {
                    MethodInfo? target = FindMethod(typeof(Farmer), "couldInventoryAcceptThisItem", [typeof(Item), typeof(bool)])
                        ?? FindMethod(typeof(Farmer), "couldInventoryAcceptThisItem", [typeof(Item)]);
                    TryPatch(harmony, monitor, target, type, prefix: "Prefix");
                    continue;
                }

                if (type.FullName == NpcDrawPatchName && FindMethod(typeof(SpriteBatch), nameof(SpriteBatch.Draw),
                    [typeof(Texture2D), typeof(Vector2), typeof(Rectangle), typeof(Color), typeof(float),
                        typeof(Vector2), typeof(Vector2), typeof(SpriteEffects), typeof(float)]) is null)
                {
                    monitor.Log("[SpaceCoreFix] Skipped AnimatedSpriteDrawExtrasPatch3 because its SpriteBatch.Draw overload is unavailable.", LogLevel.Debug);
                    continue;
                }

                harmony.CreateClassProcessor(type).Patch();
            }
            catch (Exception ex)
            {
                monitor.Log($"[SpaceCoreFix] Skipped {type.FullName}: {ex.GetBaseException().Message}", LogLevel.Debug);
            }
        }

        Type? patcherInterface = __originalMethod.GetParameters()[1].ParameterType.GetElementType();
        MethodInfo? apply = FindMethod(patcherInterface, "Apply", PatcherApplyParameters);
        if (apply is not null && __1 is not null)
        {
            foreach (object? patcher in __1)
            {
                if (patcher is null)
                    continue;

                try
                {
                    apply.Invoke(patcher, [harmony, monitor]);
                }
                catch (Exception ex)
                {
                    monitor.Log($"[SpaceCoreFix] Skipped {patcher.GetType().FullName}: {ex.GetBaseException().Message}", LogLevel.Debug);
                }
            }
        }

        __result = harmony;
        return false;
    }

    private static bool Prefix_SerializationPatcherApply(object __instance, Harmony __0, IMonitor __1)
    {
        Type patcher = __instance.GetType();
        Type? structModel = typeof(XmlSerializer).Assembly.GetType("System.Xml.Serialization.StructModel");
        MethodInfo? getMembers = FindMethod(structModel, "GetMemberInfos", Type.EmptyTypes);
        MethodInfo? getPropertyModel = FindMethod(structModel, "GetPropertyModel", [typeof(PropertyInfo)]);
        if (structModel is null || getMembers is null || getPropertyModel is null
            || AccessTools.Field(structModel, "_type")?.FieldType != typeof(Type))
        {
            __1.Log("[SpaceCoreFix] StructModel serializer hooks are unavailable.", LogLevel.Debug);
        }
        else if (TryPatch(__0, __1, getPropertyModel, patcher, postfix: "After_GetPropertyModel"))
        {
            TryPatch(__0, __1, getMembers, patcher, postfix: "After_GetMemberInfos");
        }

        return false;
    }

    private static bool Prefix_Game1PatcherApply(object __instance, Harmony __0, IMonitor __1)
    {
        Type patcher = __instance.GetType();
        TryPatch(__0, __1, FindMethod(typeof(Game1), "eventFinished", Type.EmptyTypes), patcher, prefix: "Before_EventFinished");
        TryPatch(__0, __1, FindMethod(typeof(Game1), "loadForNewGame", [typeof(bool)]), patcher, postfix: "After_LoadForNewGame");

        try
        {
            MethodInfo? findNightMethod = FindMethod(patcher, "TryGetEndOfNightMethod", [typeof(IMonitor), typeof(MethodInfo).MakeByRefType()]);
            object?[] args = [__1, null];
            if (findNightMethod?.Invoke(__instance, args) is true && args[1] is MethodInfo nightMethod)
                TryPatch(__0, __1, nightMethod, patcher, transpiler: "Transpile_ShowEndOfNightStuff");
        }
        catch (Exception ex)
        {
            __1.Log($"[SpaceCoreFix] Could not locate SpaceCore's end-of-night patch target: {ex.GetBaseException().Message}", LogLevel.Debug);
        }

        MethodInfo? warp = FindMethod(typeof(Game1), "warpFarmer", [typeof(LocationRequest), typeof(int), typeof(int), typeof(int)]);
        TryPatch(__0, __1, warp, patcher, prefix: "Before_WarpFarmer");
        return false;
    }

    private static bool Prefix_ForgeMenuPatcherApply(IMonitor __1)
    {
        __1.Log("[SpaceCoreFix] Skipped SpaceCore's forge patches for the Android menu.", LogLevel.Trace);
        return false;
    }

    private static bool Prefix_SkillBuffPatcherApply(object __instance, Harmony __0, IMonitor __1)
    {
        Type patcher = __instance.GetType();
        TryPatch(__0, __1, FindMethod(typeof(SObject), "GetFoodOrDrinkBuffs", Type.EmptyTypes), patcher, postfix: "After_Object_GetFoodOrDrinkBuffs");
        TryPatch(__0, __1, FindMethod(typeof(BuffsDisplay), "getClickableComponents", [typeof(Buff)]), patcher, postfix: "After_BuffsDisplay_GetClickableComponents");
        return false;
    }

    private static void Prefix_InitializeSerializer(object __instance, Type? __0, out object? __state)
    {
        __state = null;
        if (__0 is null)
            return;

        // The upstream Dictionary also needs protection when two different types are being initialized.
        object gate = LegacySerializerCaches.GetValueOrDefault(__instance.GetType())?.GetValue(__instance)
            ?? SerializerLocks.GetOrAdd(__0, static _ => new object());
        Monitor.Enter(gate);
        __state = gate;
    }

    private static void Finalizer_InitializeSerializer(object? __state)
    {
        if (__state is not null && Monitor.IsEntered(__state))
            Monitor.Exit(__state);
    }

    private static bool Prefix_InitializeSerializers(object __instance, out FieldInfo? __state)
    {
        __state = null;
        Type manager = __instance.GetType();
        FieldInfo? initialized = AccessTools.DeclaredField(manager, "InitializedSerializers");
        if (initialized?.GetValue(__instance) is not bool alreadyInitialized)
            return true;
        if (alreadyInitialized)
            return false;

        // Community Android builds wait for their own warmup here; their worker calls InitializeSerializer through the per-type guard.
        if (AccessTools.DeclaredField(manager, "m_taskInitializeSerializers")?.GetValue(__instance) is Task)
            return true;

        MethodInfo? initialize = FindMethod(manager, "InitializeSerializer", InitializeSerializerParameters);
        Type? modType = manager.Assembly.GetType(ModTypeName);
        if (initialize is null || modType is null || AccessTools.DeclaredField(modType, "ModTypes")?.GetValue(null) is not IEnumerable<Type> modTypes)
            return true;

        if (modTypes.Any() || AccessTools.DeclaredField(manager, "HasPyTk")?.GetValue(__instance) is true)
        {
            foreach (var (rootType, extrasField) in SerializerRoots)
            {
                Type[]? extras = AccessTools.DeclaredField(manager, extrasField)?.GetValue(__instance) as Type[];
                initialize.Invoke(__instance, [rootType, extras]);
            }
        }

        __state = initialized;
        return false;
    }

    private static void Postfix_InitializeSerializers(object __instance, FieldInfo? __state)
    {
        if (__state is null)
            return;

        if (Game1.otherFarmers is not { } otherFarmers)
            return;

        otherFarmers.Serializer = SaveSerializer.GetSerializer(typeof(Farmer));
        __state.SetValue(__instance, true);
    }

    private static bool LoadsLegacyFarmerSerializer(CodeInstruction instruction)
    {
        return instruction.operand switch
        {
            FieldInfo field => instruction.opcode == OpCodes.Ldsfld
                && field.DeclaringType == typeof(SaveGame) && field.Name == "farmerSerializer",
            MethodInfo method => instruction.opcode == OpCodes.Call
                && method.Name == "get_farmerSerializer"
                && method.DeclaringType is { } declaringType
                && typeof(SaveGame).IsAssignableFrom(declaringType),
            _ => false
        };
    }

    private static IEnumerable<CodeInstruction> Transpile_SerializeProxy(IEnumerable<CodeInstruction> instructions)
    {
        List<CodeInstruction> code = instructions.ToList();
        int getter = code.FindIndex(LoadsLegacyFarmerSerializer);
        MethodInfo? currentSavePath = AccessTools.PropertyGetter(typeof(Constants), nameof(Constants.CurrentSavePath));
        int path = currentSavePath is null ? -1 : code.FindIndex(instruction => instruction.Calls(currentSavePath));
        if (getter < 1 || getter + 1 >= code.Count || !code[getter - 1].IsLdloc()
            || (code[getter + 1].opcode != OpCodes.Beq && code[getter + 1].opcode != OpCodes.Beq_S) || path < 0)
        {
            throw new InvalidOperationException("SpaceCore's legacy serializer comparison or save path was not found.");
        }

        // Replace the serializer identity comparison with an object type check, leaving the sidecar format intact.
        code[getter - 1].opcode = OpCodes.Ldarg_1;
        code[getter - 1].operand = null;
        code[getter].opcode = OpCodes.Isinst;
        code[getter].operand = typeof(Farmer);
        code[getter + 1].opcode = OpCodes.Brtrue;
        code[path].operand = AccessTools.DeclaredMethod(typeof(SpaceCoreFix), nameof(GetOrCreateSaveDirectory));
        return code;
    }

    private static string GetOrCreateSaveDirectory()
    {
        string? directory = Constants.CurrentSavePath;
        if (!string.IsNullOrWhiteSpace(directory))
            return directory;

        string saveName = SaveGame.FilterFileName(Game1.GetSaveGameName(true));
        string savesPath = string.IsNullOrWhiteSpace(Game1.savesPath) ? Constants.SavesPath : Game1.savesPath;
        directory = Path.Combine(savesPath, $"{saveName}_{Game1.uniqueIDForThisGame}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static MethodInfo? FindMethod(Type? type, string name, Type[]? parameters = null)
        => type is null ? null : AccessTools.DeclaredMethod(type, name, parameters);

    private static bool TryPatch(Harmony harmony, IMonitor monitor, MethodBase? target, Type patchType,
        string? prefix = null, string? postfix = null, string? transpiler = null, string? finalizer = null)
    {
        string patchName = prefix ?? postfix ?? transpiler ?? finalizer ?? patchType.Name;
        if (target is null)
        {
            monitor.Log($"[SpaceCoreFix] Patch target for {patchType.Name}.{patchName} is unavailable.", LogLevel.Trace);
            return false;
        }

        try
        {
            harmony.Patch(target, GetHook(prefix), GetHook(postfix), GetHook(transpiler), GetHook(finalizer));
            return true;
        }
        catch (Exception ex)
        {
            monitor.Log($"[SpaceCoreFix] Could not patch {target.DeclaringType?.Name}.{target.Name}: {ex.GetBaseException().Message}", LogLevel.Debug);
            return false;
        }

        HarmonyMethod? GetHook(string? name)
        {
            return name is null ? null : new HarmonyMethod(FindMethod(patchType, name) ?? throw new MissingMethodException(patchType.FullName, name));
        }
    }
}
