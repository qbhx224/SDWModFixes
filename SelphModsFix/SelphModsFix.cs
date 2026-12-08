using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Inventories;
using StardewValley.Menus;

namespace SDWModFixes;

/// <summary>
/// Adapts Selph's ExtraMachineConfig and ExtraAnimalConfig Harmony transpilers to Android StardewValley.dll IL.
/// </summary>
public sealed class SelphModsFix : IMobileFixPlugin
{
    private const string ExtraMachineConfigDll = "ExtraMachineConfig.dll";
    private const string ExtraAnimalConfigDll = "ExtraAnimalConfig.dll";

    private static IMonitor? _monitor;
    private static MethodInfo? _emcApplyChanges;
    private static MethodInfo? _emcGetAdjustedHeight;
    private static MethodInfo? _emcGetAdjustedWidth;
    private static MethodInfo? _emcDrawExtraBuffs;
    private static FieldInfo? _craftingHoverRecipeField;
    private static FieldInfo? _craftingMaterialContainersField;
    private static MethodInfo? _eacBuildingHasFeedOverride;

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        _monitor = registry.Monitor;
        registry.RegisterOnModLoaded(ExtraMachineConfigDll, asm => OnExtraMachineConfigLoaded(registry, asm));
        registry.RegisterOnModLoaded(ExtraAnimalConfigDll, asm => OnExtraAnimalConfigLoaded(registry, asm));
    }

    private static void OnExtraMachineConfigLoaded(IMobileFixRegistry registry, Assembly asm)
    {
        IMonitor monitor = registry.Monitor;
        Harmony harmony = registry.CreateHarmony("SDWModFixes.SelphModsFix.EMC");

        Type? craftingPatcher = asm.GetType("Selph.StardewMods.ExtraMachineConfig.CraftingHarmonyPatcher");
        _emcApplyChanges = AccessTools.DeclaredMethod(craftingPatcher, "ApplyChanges");
        _craftingHoverRecipeField = AccessTools.Field(typeof(CraftingPage), "hoverRecipe");
        _craftingMaterialContainersField = AccessTools.Field(typeof(CraftingPage), "_materialContainers");

        MethodInfo? clickTranspiler = AccessTools.DeclaredMethod(craftingPatcher, "CraftingPage_clickCraftingRecipe_Transpiler");
        if (clickTranspiler != null && _emcApplyChanges != null && _craftingHoverRecipeField != null)
        {
            harmony.Patch(
                clickTranspiler,
                prefix: new HarmonyMethod(typeof(SelphModsFix), nameof(Prefix_CraftingPageClickTranspiler)));
            monitor.Log("[SelphModsFix] Patched ExtraMachineConfig CraftingPage_clickCraftingRecipe_Transpiler for Android.", LogLevel.Trace);
        }

        Type? tooltipPatcher = asm.GetType("Selph.StardewMods.ExtraMachineConfig.TooltipPatcher");
        _emcGetAdjustedHeight = AccessTools.DeclaredMethod(tooltipPatcher, "GetAdjustedHeight");
        _emcGetAdjustedWidth = AccessTools.DeclaredMethod(tooltipPatcher, "GetAdjustedWidth");
        _emcDrawExtraBuffs = AccessTools.DeclaredMethod(tooltipPatcher, "DrawExtraBuffs");
        MethodInfo? drawHoverTranspiler = AccessTools.DeclaredMethod(tooltipPatcher, "IClickableMenu_drawHoverText_Transpiler");
        if (drawHoverTranspiler != null && _emcGetAdjustedHeight != null && _emcGetAdjustedWidth != null && _emcDrawExtraBuffs != null)
        {
            harmony.Patch(
                drawHoverTranspiler,
                prefix: new HarmonyMethod(typeof(SelphModsFix), nameof(Prefix_DrawHoverTextTranspiler)));
            monitor.Log("[SelphModsFix] Patched ExtraMachineConfig IClickableMenu_drawHoverText_Transpiler for Android.", LogLevel.Trace);
        }
    }

    private static void OnExtraAnimalConfigLoaded(IMobileFixRegistry registry, Assembly asm)
    {
        IMonitor monitor = registry.Monitor;
        Harmony harmony = registry.CreateHarmony("SDWModFixes.SelphModsFix.EAC");

        Type? animalPatcher = asm.GetType("Selph.StardewMods.ExtraAnimalConfig.AnimalDataPatcher");
        Type? animalUtils = asm.GetType("Selph.StardewMods.ExtraAnimalConfig.AnimalUtils");
        _eacBuildingHasFeedOverride = AccessTools.Method(animalUtils, "BuildingHasFeedOverride");

        if (_eacBuildingHasFeedOverride == null)
            return;

        MethodInfo? checkActionTranspiler = AccessTools.DeclaredMethod(animalPatcher, "AnimalHouse_checkAction_Transpiler");
        if (checkActionTranspiler != null)
        {
            harmony.Patch(
                checkActionTranspiler,
                prefix: new HarmonyMethod(typeof(SelphModsFix), nameof(Prefix_AnimalHouseTroughTranspiler)));
            monitor.Log("[SelphModsFix] Patched ExtraAnimalConfig AnimalHouse_checkAction_Transpiler for Android.", LogLevel.Trace);
        }

        MethodInfo? dropObjectTranspiler = AccessTools.DeclaredMethod(animalPatcher, "AnimalHouse_dropObject_Transpiler");
        if (dropObjectTranspiler != null)
        {
            harmony.Patch(
                dropObjectTranspiler,
                prefix: new HarmonyMethod(typeof(SelphModsFix), nameof(Prefix_AnimalHouseTroughTranspiler)));
            monitor.Log("[SelphModsFix] Patched ExtraAnimalConfig AnimalHouse_dropObject_Transpiler for Android.", LogLevel.Trace);
        }
    }

    public static Item ApplyCraftingChangesShim(Item item, CraftingPage page)
    {
        if (item == null || page == null || _emcApplyChanges == null || _craftingHoverRecipeField == null)
            return item!;

        try
        {
            if (_craftingHoverRecipeField.GetValue(page) is not CraftingRecipe recipe)
                return item;
            var containers = _craftingMaterialContainersField?.GetValue(page) as List<IInventory?>;
            if (_emcApplyChanges.Invoke(null, [recipe, item, containers]) is Item modified)
                return modified;
        }
        catch (Exception ex)
        {
            _monitor?.Log($"[SelphModsFix] ApplyCraftingChangesShim error: {ex.Message}", LogLevel.Warn);
        }
        return item;
    }

    private static bool Prefix_CraftingPageClickTranspiler(
        IEnumerable<CodeInstruction> instructions,
        ref IEnumerable<CodeInstruction> __result)
    {
        MethodInfo? createItem = AccessTools.DeclaredMethod(typeof(CraftingRecipe), "createItem");
        MethodInfo? shim = AccessTools.DeclaredMethod(typeof(SelphModsFix), nameof(ApplyCraftingChangesShim));
        if (createItem == null || shim == null)
            return true;

        var list = new List<CodeInstruction>(instructions);
        int injected = 0;

        for (int i = 0; i < list.Count; i++)
        {
            if ((list[i].opcode == OpCodes.Callvirt || list[i].opcode == OpCodes.Call)
                && Equals(list[i].operand, createItem))
            {
                list.InsertRange(i + 1,
                [
                    new CodeInstruction(OpCodes.Ldarg_0),
                    new CodeInstruction(OpCodes.Call, shim)
                ]);
                injected++;
                break;
            }
        }

        if (injected == 0)
        {
            _monitor?.Log("[SelphModsFix] Could not locate CraftingRecipe.createItem() in CraftingPage.clickCraftingRecipe; skipping transpiler.", LogLevel.Warn);
        }

        __result = list;
        return false;
    }

    private static bool Prefix_AnimalHouseTroughTranspiler(
        IEnumerable<CodeInstruction> instructions,
        ref IEnumerable<CodeInstruction> __result)
    {
        if (_eacBuildingHasFeedOverride == null)
            return true;

        var matcher = new CodeMatcher(instructions);
        matcher.MatchEndForward(
            new CodeMatch(OpCodes.Ldstr, "Trough"),
            new CodeMatch(OpCodes.Ldstr, "Back"),
            new CodeMatch(OpCodes.Ldc_I4_0),
            new CodeMatch(ci => ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call),
            new CodeMatch(ci => ci.opcode == OpCodes.Brfalse_S || ci.opcode == OpCodes.Brfalse));

        if (matcher.IsValid && matcher.Operand is Label skipLabel)
        {
            matcher.Advance(1).InsertAndAdvance(
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Call, _eacBuildingHasFeedOverride),
                new CodeInstruction(OpCodes.Brtrue, skipLabel));
            __result = matcher.InstructionEnumeration();
            return false;
        }

        _monitor?.Log("[SelphModsFix] Could not locate Trough check in AnimalHouse transpiler; skipping.", LogLevel.Warn);
        __result = instructions;
        return false;
    }

    private static bool Prefix_DrawHoverTextTranspiler(
        IEnumerable<CodeInstruction> instructions,
        ref IEnumerable<CodeInstruction> __result)
    {
        if (_emcGetAdjustedHeight == null || _emcGetAdjustedWidth == null || _emcDrawExtraBuffs == null)
            return true;

        var list = new List<CodeInstruction>(instructions);
        var matcher = new CodeMatcher(list);

        // 1. Height adjustment: locate first `if (buffIconsToDisplay != null)` and capture the height local from `height += 39`
        matcher.MatchEndForward(
            new CodeMatch(ci => IsLdargIndex(ci, 8)),
            new CodeMatch(ci => ci.opcode == OpCodes.Brfalse_S || ci.opcode == OpCodes.Brfalse));
        if (!matcher.IsValid)
        {
            _monitor?.Log("[SelphModsFix] drawHoverText: could not locate height buffIconsToDisplay check; skipping.", LogLevel.Warn);
            __result = list;
            return false;
        }
        int heightCheckEndPos = matcher.Pos;

        object? heightLocal = null;
        for (int i = heightCheckEndPos + 1; i < Math.Min(list.Count - 2, heightCheckEndPos + 60); i++)
        {
            if (IsLdcI4Value(list[i], 39) && list[i + 1].opcode == OpCodes.Add && TryGetStlocOperand(list[i + 2], out object? loc))
            {
                heightLocal = loc;
                break;
            }
        }

        // 2. Width adjustment: locate second `if (buffIconsToDisplay != null)` and capture the width local from `conv.i4; stloc <width>` after ItemHover_Buff
        matcher.Advance(1).MatchEndForward(
            new CodeMatch(ci => IsLdargIndex(ci, 8)),
            new CodeMatch(ci => ci.opcode == OpCodes.Brfalse_S || ci.opcode == OpCodes.Brfalse));
        if (!matcher.IsValid)
        {
            _monitor?.Log("[SelphModsFix] drawHoverText: could not locate width buffIconsToDisplay check; skipping.", LogLevel.Warn);
            __result = list;
            return false;
        }
        int widthCheckEndPos = matcher.Pos;

        object? widthLocal = null;
        for (int i = widthCheckEndPos + 1; i < Math.Min(list.Count - 2, widthCheckEndPos + 80); i++)
        {
            if (list[i].opcode == OpCodes.Ldstr && Equals(list[i].operand, "Strings\\UI:ItemHover_Buff"))
            {
                for (int j = i + 1; j < Math.Min(list.Count - 1, i + 30); j++)
                {
                    if (list[j].opcode == OpCodes.Conv_I4 && TryGetStlocOperand(list[j + 1], out object? loc))
                    {
                        widthLocal = loc;
                        break;
                    }
                }
                break;
            }
        }

        // 3. DrawExtraBuffs injection: locate final `Strings\UI:ItemHover_Buff`, search backwards for `ldloc k; ldc.i4.s 12; bne.un`,
        //    and extract x/y locals from `new Vector2(x + 16 + 4, y + 16)` inside the k == 12 branch.
        matcher.End().MatchStartBackwards(new CodeMatch(OpCodes.Ldstr, "Strings\\UI:ItemHover_Buff"));
        if (!matcher.IsValid)
        {
            _monitor?.Log("[SelphModsFix] drawHoverText: could not locate drawing ItemHover_Buff; skipping.", LogLevel.Warn);
            __result = list;
            return false;
        }
        matcher.MatchStartBackwards(
            new CodeMatch(ci => ci.IsLdloc()),
            new CodeMatch(ci => IsLdcI4Value(ci, 12)),
            new CodeMatch(ci => ci.opcode == OpCodes.Bne_Un || ci.opcode == OpCodes.Bne_Un_S));
        if (!matcher.IsValid)
        {
            _monitor?.Log("[SelphModsFix] drawHoverText: could not locate k == 12 branch; skipping.", LogLevel.Warn);
            __result = list;
            return false;
        }
        int k12BranchPos = matcher.Pos;

        object? xLocal = null;
        object? yLocal = null;
        for (int i = k12BranchPos + 3; i < Math.Min(list.Count - 9, k12BranchPos + 40); i++)
        {
            if (TryGetLdlocOperand(list[i], out object? xCand)
                && IsLdcI4Value(list[i + 1], 16)
                && list[i + 2].opcode == OpCodes.Add
                && IsLdcI4Value(list[i + 3], 4)
                && list[i + 4].opcode == OpCodes.Add
                && list[i + 5].opcode == OpCodes.Conv_R4
                && TryGetLdlocOperand(list[i + 6], out object? yCand)
                && IsLdcI4Value(list[i + 7], 16)
                && list[i + 8].opcode == OpCodes.Add)
            {
                xLocal = xCand;
                yLocal = yCand;
                break;
            }
        }

        if (heightLocal == null || widthLocal == null || xLocal == null || yLocal == null)
        {
            _monitor?.Log($"[SelphModsFix] drawHoverText: failed resolving locals (h={heightLocal != null}, w={widthLocal != null}, x={xLocal != null}, y={yLocal != null}); skipping.", LogLevel.Warn);
            __result = list;
            return false;
        }

        // Apply all 3 insertions in reverse order so earlier indices remain valid.
        // (3) Before `if (k == 12)`, duplicate the `if (k == 12)` check to call DrawExtraBuffs(b, font, hoveredItem, x, ref y)
        var k12CheckClone = new[]
        {
            new CodeInstruction(list[k12BranchPos].opcode, list[k12BranchPos].operand),
            new CodeInstruction(list[k12BranchPos + 1].opcode, list[k12BranchPos + 1].operand),
            new CodeInstruction(list[k12BranchPos + 2].opcode, list[k12BranchPos + 2].operand),
            new CodeInstruction(OpCodes.Ldarg_0),
            new CodeInstruction(OpCodes.Ldarg_2),
            new CodeInstruction(OpCodes.Ldarg_S, (byte)9),
            MakeLdloc(xLocal),
            MakeLdloca(yLocal),
            new CodeInstruction(OpCodes.Call, _emcDrawExtraBuffs)
        };
        // Transfer any branch labels on k12BranchPos to our first inserted instruction
        if (list[k12BranchPos].labels.Count > 0)
        {
            k12CheckClone[0].labels.AddRange(list[k12BranchPos].labels);
            list[k12BranchPos].labels.Clear();
        }
        list.InsertRange(k12BranchPos, k12CheckClone);

        // (2) After width `if (buffIconsToDisplay != null)` branch
        list.InsertRange(widthCheckEndPos + 1,
        [
            new CodeInstruction(OpCodes.Ldarg_S, (byte)9),
            MakeLdloc(widthLocal),
            new CodeInstruction(OpCodes.Ldarg_2),
            new CodeInstruction(OpCodes.Call, _emcGetAdjustedWidth),
            MakeStloc(widthLocal)
        ]);

        // (1) After height `if (buffIconsToDisplay != null)` branch
        list.InsertRange(heightCheckEndPos + 1,
        [
            new CodeInstruction(OpCodes.Ldarg_S, (byte)9),
            MakeLdloc(heightLocal),
            new CodeInstruction(OpCodes.Call, _emcGetAdjustedHeight),
            MakeStloc(heightLocal)
        ]);

        __result = list;
        return false;
    }

    private static bool IsLdargIndex(CodeInstruction ci, int index)
    {
        if (ci.opcode == OpCodes.Ldarg_S || ci.opcode == OpCodes.Ldarg)
        {
            if (ci.operand is byte b) return b == index;
            if (ci.operand is sbyte sb) return sb == index;
            if (ci.operand is int iv) return iv == index;
            if (ci.operand is ParameterInfo pi) return pi.Position == index;
        }
        return index switch
        {
            0 => ci.opcode == OpCodes.Ldarg_0,
            1 => ci.opcode == OpCodes.Ldarg_1,
            2 => ci.opcode == OpCodes.Ldarg_2,
            3 => ci.opcode == OpCodes.Ldarg_3,
            _ => false
        };
    }

    private static bool IsLdcI4Value(CodeInstruction ci, int value)
    {
        if (ci.opcode == OpCodes.Ldc_I4_S && ci.operand is sbyte sb) return sb == value;
        if (ci.opcode == OpCodes.Ldc_I4 && ci.operand is int iv) return iv == value;
        return value switch
        {
            0 => ci.opcode == OpCodes.Ldc_I4_0,
            1 => ci.opcode == OpCodes.Ldc_I4_1,
            2 => ci.opcode == OpCodes.Ldc_I4_2,
            3 => ci.opcode == OpCodes.Ldc_I4_3,
            4 => ci.opcode == OpCodes.Ldc_I4_4,
            5 => ci.opcode == OpCodes.Ldc_I4_5,
            6 => ci.opcode == OpCodes.Ldc_I4_6,
            7 => ci.opcode == OpCodes.Ldc_I4_7,
            8 => ci.opcode == OpCodes.Ldc_I4_8,
            _ => false
        };
    }

    private static bool TryGetLdlocOperand(CodeInstruction ci, out object? local)
    {
        if (ci.opcode == OpCodes.Ldloc_0) { local = 0; return true; }
        if (ci.opcode == OpCodes.Ldloc_1) { local = 1; return true; }
        if (ci.opcode == OpCodes.Ldloc_2) { local = 2; return true; }
        if (ci.opcode == OpCodes.Ldloc_3) { local = 3; return true; }
        if ((ci.opcode == OpCodes.Ldloc_S || ci.opcode == OpCodes.Ldloc) && ci.operand != null)
        {
            local = ci.operand;
            return true;
        }
        local = null;
        return false;
    }

    private static bool TryGetStlocOperand(CodeInstruction ci, out object? local)
    {
        if (ci.opcode == OpCodes.Stloc_0) { local = 0; return true; }
        if (ci.opcode == OpCodes.Stloc_1) { local = 1; return true; }
        if (ci.opcode == OpCodes.Stloc_2) { local = 2; return true; }
        if (ci.opcode == OpCodes.Stloc_3) { local = 3; return true; }
        if ((ci.opcode == OpCodes.Stloc_S || ci.opcode == OpCodes.Stloc) && ci.operand != null)
        {
            local = ci.operand;
            return true;
        }
        local = null;
        return false;
    }

    private static CodeInstruction MakeLdloc(object local) => local switch
    {
        0 => new CodeInstruction(OpCodes.Ldloc_0),
        1 => new CodeInstruction(OpCodes.Ldloc_1),
        2 => new CodeInstruction(OpCodes.Ldloc_2),
        3 => new CodeInstruction(OpCodes.Ldloc_3),
        LocalBuilder lb => new CodeInstruction(lb.LocalIndex <= 255 ? OpCodes.Ldloc_S : OpCodes.Ldloc, lb),
        byte b => new CodeInstruction(OpCodes.Ldloc_S, b),
        int i when i <= 255 => new CodeInstruction(OpCodes.Ldloc_S, (byte)i),
        _ => new CodeInstruction(OpCodes.Ldloc, local)
    };

    private static CodeInstruction MakeLdloca(object local) => local switch
    {
        LocalBuilder lb => new CodeInstruction(lb.LocalIndex <= 255 ? OpCodes.Ldloca_S : OpCodes.Ldloca, lb),
        byte b => new CodeInstruction(OpCodes.Ldloca_S, b),
        int i when i <= 255 => new CodeInstruction(OpCodes.Ldloca_S, (byte)i),
        _ => new CodeInstruction(OpCodes.Ldloca, local)
    };

    private static CodeInstruction MakeStloc(object local) => local switch
    {
        0 => new CodeInstruction(OpCodes.Stloc_0),
        1 => new CodeInstruction(OpCodes.Stloc_1),
        2 => new CodeInstruction(OpCodes.Stloc_2),
        3 => new CodeInstruction(OpCodes.Stloc_3),
        LocalBuilder lb => new CodeInstruction(lb.LocalIndex <= 255 ? OpCodes.Stloc_S : OpCodes.Stloc, lb),
        byte b => new CodeInstruction(OpCodes.Stloc_S, b),
        int i when i <= 255 => new CodeInstruction(OpCodes.Stloc_S, (byte)i),
        _ => new CodeInstruction(OpCodes.Stloc, local)
    };
}
