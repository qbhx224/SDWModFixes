using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using SDWModFixes.Shared;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using SObject = StardewValley.Object;

namespace SDWModFixes;

public sealed class HarvestWithScytheFix : IMobileFixPlugin
{
    private sealed record PatchMembers(
        IMonitor Monitor,
        MethodInfo GetInstructions,
        MethodInfo AttachLabel,
        MethodInfo MayTriggerScythe);

    private static readonly ConcurrentDictionary<Type, PatchMembers> ModEntries = new();

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        registry.RegisterOnModLoaded(DllNames.HarvestWithScythe, asm => OnAsmLoaded(registry, asm));
    }

    private static void OnAsmLoaded(IMobileFixRegistry registry, Assembly hwsAsm)
    {
        Type? modEntry = hwsAsm.GetType("StardewHack.HarvestWithScythe.ModEntry");
        if (modEntry == null)
        {
            registry.Monitor.Log("[HarvestWithScytheFix] Could not find the Harvest With Scythe mod entry.", LogLevel.Warn);
            return;
        }

        MethodInfo? original = AccessTools.DeclaredMethod(modEntry, "GameLocation_checkAction", Type.EmptyTypes);
        MethodInfo? mayTriggerScythe = AccessTools.DeclaredMethod(
            modEntry, "MayTriggerScythe", [typeof(SObject), typeof(Farmer)]);
        MethodInfo? getInstructions = AccessTools.PropertyGetter(modEntry, "instructions");
        MethodInfo? attachLabel = AccessTools.Method(modEntry, "AttachLabel", [typeof(CodeInstruction)]);
        if (original is not { IsStatic: false } || original.ReturnType != typeof(void)
            || mayTriggerScythe is not { IsStatic: true } || mayTriggerScythe.ReturnType != typeof(bool)
            || getInstructions?.ReturnType != typeof(List<CodeInstruction>)
            || attachLabel?.ReturnType != typeof(Label))
        {
            registry.Monitor.Log("[HarvestWithScytheFix] Could not resolve the GameLocation_checkAction patch members.", LogLevel.Warn);
            return;
        }

        if (!ModEntries.TryAdd(modEntry, new PatchMembers(registry.Monitor, getInstructions, attachLabel, mayTriggerScythe)))
            return;

        try
        {
            var harmony = registry.CreateHarmony("SDWModFixes.HarvestWithScytheFix");
            harmony.Patch(original, prefix: new HarmonyMethod(typeof(HarvestWithScytheFix), nameof(GameLocationCheckActionPrefix)));
        }
        catch
        {
            ModEntries.TryRemove(modEntry, out _);
            throw;
        }
    }

    private static bool GameLocationCheckActionPrefix(object __instance, MethodBase __originalMethod)
    {
        if (__originalMethod.DeclaringType is not { } modEntry || !ModEntries.TryGetValue(modEntry, out var members))
            return true;

        try
        {
            if (members.GetInstructions.Invoke(__instance, null) is not List<CodeInstruction> instructions)
                return WarnAndRunOriginal(members.Monitor, "StardewHack did not provide the checkAction instructions.");

            for (int i = 0; i + 3 < instructions.Count; i++)
            {
                var original = instructions[i];
                var loadQuality = instructions[i + 1];
                var readQuality = instructions[i + 2].opcode;
                if (!LoadsObjectLocal(original)
                    || loadQuality.opcode != OpCodes.Ldfld
                    || loadQuality.operand is not FieldInfo { Name: "quality" } quality
                    || quality.DeclaringType != typeof(Item)
                    || (readQuality != OpCodes.Call && readQuality != OpCodes.Callvirt)
                    || !instructions[i + 3].IsStloc())
                {
                    continue;
                }

                var loadObj = new CodeInstruction(original.opcode, original.operand);
                loadObj.labels.AddRange(original.labels);
                original.labels.Clear();
                var skipLabel = (Label)members.AttachLabel.Invoke(__instance, [original])!;

                instructions.InsertRange(i,
                [
                    loadObj,
                    new CodeInstruction(OpCodes.Ldarg_3),
                    new CodeInstruction(OpCodes.Call, members.MayTriggerScythe),
                    new CodeInstruction(OpCodes.Brfalse, skipLabel),
                    new CodeInstruction(OpCodes.Ldc_I4_1),
                    new CodeInstruction(OpCodes.Ret)
                ]);

                members.Monitor.Log("[HarvestWithScytheFix] Applied the scythe check to GameLocation.checkAction.", LogLevel.Trace);
                return false;
            }

            return WarnAndRunOriginal(members.Monitor, "Could not find the Object quality read in GameLocation.checkAction.");
        }
        catch (TargetInvocationException ex)
        {
            return WarnAndRunOriginal(members.Monitor, ex.InnerException?.Message ?? ex.Message);
        }
    }

    private static bool LoadsObjectLocal(CodeInstruction instruction) =>
        instruction.opcode == OpCodes.Ldloc_3
        || ((instruction.opcode == OpCodes.Ldloc_S || instruction.opcode == OpCodes.Ldloc)
            && instruction.operand is LocalBuilder local && local.LocalType == typeof(SObject));

    private static bool WarnAndRunOriginal(IMonitor monitor, string reason)
    {
        monitor.Log($"[HarvestWithScytheFix] {reason} Running the original GameLocation_checkAction patch.", LogLevel.Warn);
        return true;
    }
}
