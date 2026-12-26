using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewModdingAPI.Utilities;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Objects;

namespace SDWModFixes;

/// <summary>
/// Enables the original PC version of Wear More Rings (bcmpinc.WearMoreRings) on Android:
/// - Safely bypasses PC-specific StardewHack IL transpilers on InventoryPage and ForgeMenu
///   that fail against Android's mobile UI bytecode.
/// - Provides a touch-friendly ring tray and toggle button on InventoryPage backed directly
///   by Wear More Rings's own PerScreen RingMap and config.Rings slot count.
/// - Redraws vanilla Left/Right Ring slots from RingMap[0..1] and intercepts taps so the
///   internal CombinedRing container is never accidentally unequipped.
/// - Removes Ring1/Ring2 equipment icons from ForgeMenu to protect the container ring.
/// </summary>
public sealed class WearMoreRingsFix : IMobileFixPlugin
{
    private const string TargetDll = "WearMoreRings.dll";
    private const string ToggleButtonName = "ReSDW.WearMoreRingsToggle";
    private const string MaskedLeftRingName = "__ReSDW_MaskedLeftRing";
    private const string MaskedRightRingName = "__ReSDW_MaskedRightRing";
    private const int ToggleButtonId = 194320;
    private const int TraySlotBaseId = 194400;

    private static IMonitor? _monitor;
    private static readonly PerScreen<bool> TrayOpen = new(() => false);
    private static readonly PerScreen<ClickableComponent?> ToggleButton = new();

    // Reflected members from bcmpinc.WearMoreRings
    private static FieldInfo? _perScreenContainerField;
    private static PropertyInfo? _perScreenValueProp;
    private static FieldInfo? _ringMapContainerField;
    private static MethodInfo? _ringMapGetItem;
    private static MethodInfo? _ringMapSetItem;
    private static MethodInfo? _getInstanceMethod;
    private static MethodInfo? _ringSlotCountMethod;
    private static FieldInfo? _configField;
    private static FieldInfo? _bonusTrinketField;
    private static MethodInfo? _i18nRingsNameMethod;

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        _monitor = registry.Monitor;
        registry.RegisterOnModLoaded(TargetDll, asm => OnWearMoreRingsLoaded(registry, asm));
    }

    private static void OnWearMoreRingsLoaded(IMobileFixRegistry registry, Assembly asm)
    {
        IMonitor monitor = registry.Monitor;
        Type? modEntryType = asm.GetType("StardewHack.WearMoreRings.ModEntry");
        if (modEntryType == null)
        {
            monitor.Log("[WearMoreRingsFix] Could not find StardewHack.WearMoreRings.ModEntry.", LogLevel.Warn);
            return;
        }

        // Skip if any third-party PE-patched WearMoreRings build is already installed
        if (AccessTools.DeclaredMethod(modEntryType, "PatchInventoryPage") != null
            || AccessTools.DeclaredMethod(modEntryType, "InventoryPage_draw_Postfix") != null
            || asm.GetType("StardewHack.WearMoreRings.IWearMoreRingsAPI_3") != null)
        {
            monitor.Log("[WearMoreRingsFix] Detected an already mobile-patched WearMoreRings build; skipping plugin patches.", LogLevel.Trace);
            return;
        }

        Type? ringMapType = asm.GetType("StardewHack.WearMoreRings.RingMap");
        if (ringMapType == null)
        {
            monitor.Log("[WearMoreRingsFix] Could not find StardewHack.WearMoreRings.RingMap.", LogLevel.Warn);
            return;
        }

        _perScreenContainerField = AccessTools.Field(modEntryType, "container");
        _perScreenValueProp = _perScreenContainerField?.FieldType.GetProperty("Value");
        _ringMapContainerField = AccessTools.Field(ringMapType, "container");
        _ringMapGetItem = AccessTools.Method(ringMapType, "get_Item", [typeof(int)]);
        _ringMapSetItem = AccessTools.Method(ringMapType, "set_Item", [typeof(int), typeof(Ring)]);
        _ringSlotCountMethod = AccessTools.Method(modEntryType, "RingSlotCount", Type.EmptyTypes);
        _getInstanceMethod = AccessTools.Method(modEntryType, "getInstance", Type.EmptyTypes);
        _configField = AccessTools.Field(modEntryType, "config");
        _bonusTrinketField = _configField?.FieldType != null
            ? AccessTools.Field(_configField.FieldType, "BonusTrinket")
            : null;

        Type? i18nType = asm.GetType("StardewHack.WearMoreRings.I18n");
        _i18nRingsNameMethod = i18nType != null ? AccessTools.Method(i18nType, "RingsName", Type.EmptyTypes) : null;

        if (_perScreenContainerField == null || _perScreenValueProp == null
            || _ringMapGetItem == null || _ringMapSetItem == null)
        {
            monitor.Log("[WearMoreRingsFix] Failed to resolve RingMap members; aborting patch.", LogLevel.Warn);
            return;
        }

        Harmony harmony = registry.CreateHarmony("SDWModFixes.WearMoreRingsFix");

        // 1. Bypass the 5 PC-only StardewHack IL patch methods so WearMoreRings loads with 0 errors
        string[] pcPatchMethods =
        [
            "InventoryPage_ctor",
            "InventoryPage_draw",
            "InventoryPage_performHoverAction",
            "InventoryPage_receiveLeftClick",
            "ForgeMenu_CreateButtons"
        ];
        var skipPrefix = new HarmonyMethod(typeof(WearMoreRingsFix), nameof(SkipPcTranspiler_Prefix));
        int bypassed = 0;
        foreach (string methodName in pcPatchMethods)
        {
            MethodInfo? m = AccessTools.DeclaredMethod(modEntryType, methodName, Type.EmptyTypes);
            if (m != null)
            {
                harmony.Patch(m, prefix: skipPrefix);
                bypassed++;
            }
        }

        // 2. Attach Android-safe Harmony patches to InventoryPage & ForgeMenu
        ConstructorInfo? invCtor = AccessTools.Constructor(
            typeof(InventoryPage), [typeof(int), typeof(int), typeof(int), typeof(int)]);
        if (invCtor != null)
        {
            harmony.Patch(invCtor, postfix: new HarmonyMethod(typeof(WearMoreRingsFix), nameof(InventoryPage_Ctor_Postfix)));
        }

        MethodInfo? invDraw = AccessTools.Method(typeof(InventoryPage), nameof(InventoryPage.draw), [typeof(SpriteBatch)]);
        if (invDraw != null)
        {
            harmony.Patch(
                invDraw,
                prefix: new HarmonyMethod(typeof(WearMoreRingsFix), nameof(InventoryPage_Draw_Prefix)),
                finalizer: new HarmonyMethod(typeof(WearMoreRingsFix), nameof(InventoryPage_Draw_Finalizer)),
                postfix: new HarmonyMethod(typeof(WearMoreRingsFix), nameof(InventoryPage_Draw_Postfix)));
        }

        MethodInfo? invHover = AccessTools.Method(typeof(InventoryPage), nameof(InventoryPage.performHoverAction), [typeof(int), typeof(int)]);
        if (invHover != null)
        {
            harmony.Patch(invHover, postfix: new HarmonyMethod(typeof(WearMoreRingsFix), nameof(InventoryPage_Hover_Postfix)));
        }

        MethodInfo? invClick = AccessTools.Method(typeof(InventoryPage), nameof(InventoryPage.receiveLeftClick), [typeof(int), typeof(int), typeof(bool)]);
        if (invClick != null)
        {
            harmony.Patch(invClick, prefix: new HarmonyMethod(typeof(WearMoreRingsFix), nameof(InventoryPage_LeftClick_Prefix)));
        }

        MethodInfo? forgeButtons = AccessTools.Method(typeof(ForgeMenu), "_CreateButtons", Type.EmptyTypes);
        if (forgeButtons != null)
        {
            harmony.Patch(forgeButtons, postfix: new HarmonyMethod(typeof(WearMoreRingsFix), nameof(ForgeMenu_CreateButtons_Postfix)));
        }

        monitor.Log($"[WearMoreRingsFix] Activated mobile touch ring tray and forge protection (bypassed {bypassed} PC transpilers).", LogLevel.Info);
    }

    private static bool SkipPcTranspiler_Prefix() => false;

    // ─── RingMap Reflection Bridge ──────────────────────────────────────────

    private static object? GetActiveRingMap()
    {
        try
        {
            object? perScreen = _perScreenContainerField?.GetValue(null);
            return perScreen != null ? _perScreenValueProp?.GetValue(perScreen) : null;
        }
        catch
        {
            return null;
        }
    }

    private static Ring? GetRingAt(object ringMap, int slot)
    {
        try
        {
            return _ringMapGetItem?.Invoke(ringMap, [slot]) as Ring;
        }
        catch
        {
            return null;
        }
    }

    private static void SetRingAt(object ringMap, int slot, Ring? ring)
    {
        try
        {
            _ringMapSetItem?.Invoke(ringMap, [slot, ring]);
        }
        catch (Exception ex)
        {
            _monitor?.Log($"[WearMoreRingsFix] SetRingAt({slot}) failed: {ex.InnerException?.Message ?? ex.Message}", LogLevel.Warn);
        }
    }

    private static bool IsInternalContainerRing(object ringMap, Ring ring)
    {
        try
        {
            object? internalContainer = _ringMapContainerField?.GetValue(ringMap);
            return ReferenceEquals(internalContainer, ring);
        }
        catch
        {
            return false;
        }
    }

    private static int GetSlotCount()
    {
        try
        {
            object? modEntry = _getInstanceMethod?.Invoke(null, null);
            if (modEntry != null && _ringSlotCountMethod?.Invoke(modEntry, null) is int count)
                return Math.Clamp(count, 2, 20);
        }
        catch { }
        return 6;
    }

    private static string GetRingsLabel()
    {
        try
        {
            if (_i18nRingsNameMethod?.Invoke(null, null) is string label && !string.IsNullOrWhiteSpace(label))
                return label;
        }
        catch { }
        return "Wear More Rings";
    }

    private static bool IsBonusTrinketEnabled()
    {
        try
        {
            object? modEntry = _getInstanceMethod?.Invoke(null, null);
            object? config = modEntry != null ? _configField?.GetValue(modEntry) : null;
            if (config != null && _bonusTrinketField?.GetValue(config) is bool enabled)
                return enabled;
        }
        catch { }
        return false;
    }

    // ─── InventoryPage Patches ──────────────────────────────────────────────

    private static void InventoryPage_Ctor_Postfix(InventoryPage __instance)
    {
        TrayOpen.Value = false;
        if (Game1.player == null)
            return;

        // Honor Wear More Rings's BonusTrinket config on Android:
        // Android's InventoryPage natively handles multi-trinket draw/click via myID - 120,
        // but hardcodes MaximumTrinkets = 1. Place the 2nd trinket directly below Trinket 0 (Row 1, Col 2).
        if (Game1.player.stats.Get("trinketSlots") != 0 && IsBonusTrinketEnabled())
        {
            bool hasSecondTrinket = __instance.equipmentIcons.Any(icon => icon.name == "Trinket" && icon.myID == 121);
            ClickableComponent? firstTrinket = __instance.equipmentIcons.FirstOrDefault(icon => icon.name == "Trinket" && icon.myID == 120);
            if (!hasSecondTrinket && firstTrinket != null)
            {
                Farmer.MaximumTrinkets = Math.Max(Farmer.MaximumTrinkets, 2);
                Rectangle secondBounds = new(
                    firstTrinket.bounds.X,
                    firstTrinket.bounds.Y + firstTrinket.bounds.Height,
                    firstTrinket.bounds.Width,
                    firstTrinket.bounds.Height);
                __instance.equipmentIcons.Add(new ClickableComponent(secondBounds, "Trinket")
                {
                    myID = 121,
                    upNeighborID = 120,
                    rightNeighborID = 105,
                    leftNeighborID = 109,
                    fullyImmutable = true,
                    scale = firstTrinket.scale
                });
            }
        }

        EnsureToggleButton(__instance);
    }

    private static void InventoryPage_Draw_Prefix(InventoryPage __instance)
    {
        if (GetActiveRingMap() == null)
            return;

        // Temporarily mask Left/Right Ring names during vanilla InventoryPage.draw so vanilla
        // does not render WMR's internal CombinedRing container behind our empty slot icon.
        foreach (ClickableComponent icon in __instance.equipmentIcons)
        {
            if (icon.name == "Left Ring")
                icon.name = MaskedLeftRingName;
            else if (icon.name == "Right Ring")
                icon.name = MaskedRightRingName;
        }
    }

    private static void InventoryPage_Draw_Finalizer(InventoryPage __instance)
    {
        foreach (ClickableComponent icon in __instance.equipmentIcons)
        {
            if (icon.name == MaskedLeftRingName)
                icon.name = "Left Ring";
            else if (icon.name == MaskedRightRingName)
                icon.name = "Right Ring";
        }
    }

    private static void InventoryPage_Draw_Postfix(InventoryPage __instance, SpriteBatch b)
    {
        // Restore names before drawing so DrawVanillaRingSlots sees Left/Right Ring
        InventoryPage_Draw_Finalizer(__instance);

        object? ringMap = GetActiveRingMap();
        if (ringMap == null)
            return;

        DrawVanillaRingSlots(__instance, ringMap, b);
        if (TrayOpen.Value)
            DrawRingTray(__instance, ringMap, b);
        DrawToggleButton(EnsureToggleButton(__instance), b, TrayOpen.Value);
    }

    private static void InventoryPage_Hover_Postfix(
        InventoryPage __instance,
        int x,
        int y,
        ref Item? ___hoveredItem,
        ref string ___hoverText,
        ref string ___hoverTitle)
    {
        object? ringMap = GetActiveRingMap();
        if (ringMap == null)
            return;

        ClickableComponent toggleBtn = EnsureToggleButton(__instance);
        if (toggleBtn.containsPoint(x, y))
        {
            ___hoveredItem = null;
            ___hoverText = GetRingsLabel();
            ___hoverTitle = string.Empty;
            return;
        }

        if (TryFindVanillaRingIcon(__instance, x, y, out int vanillaSlot))
        {
            Ring? ring = GetRingAt(ringMap, vanillaSlot);
            if (ring != null)
            {
                ___hoveredItem = ring;
                ___hoverText = ring.getDescription();
                ___hoverTitle = ring.DisplayName;
            }
        }
    }

    private static bool InventoryPage_LeftClick_Prefix(InventoryPage __instance, int x, int y)
    {
        object? ringMap = GetActiveRingMap();
        if (ringMap == null)
            return true;

        // 1. Toggle button click
        if (EnsureToggleButton(__instance).containsPoint(x, y))
        {
            TrayOpen.Value = !TrayOpen.Value;
            Game1.playSound("bigSelect");
            return false;
        }

        // 2. Vanilla Left/Right Ring click -> open ring tray (protects internal CombinedRing container)
        if (TryFindVanillaRingIcon(__instance, x, y, out _))
        {
            if (!TrayOpen.Value)
            {
                TrayOpen.Value = true;
                Game1.playSound("bigSelect");
            }
            return false;
        }

        // 3. Ring tray slot click (when open)
        if (TrayOpen.Value)
        {
            var traySlots = ComputeTraySlots(__instance, out Rectangle trayBounds);
            for (int i = 0; i < traySlots.Count; i++)
            {
                if (traySlots[i].containsPoint(x, y))
                {
                    HandleTraySlotTap(__instance, ringMap, i);
                    return false;
                }
            }

            // Swallow taps on tray background padding so they don't pass through to hidden controls
            if (trayBounds.Contains(x, y))
                return false;
        }

        return true;
    }

    private static void ForgeMenu_CreateButtons_Postfix(ForgeMenu __instance)
    {
        __instance.equipmentIcons.RemoveAll(icon => icon.name == "Ring1" || icon.name == "Ring2");
    }

    // ─── Touch Interaction & Drawing Helpers ────────────────────────────────

    private static void HandleTraySlotTap(InventoryPage page, object ringMap, int slotIndex)
    {
        int slotCount = GetSlotCount();
        if (slotIndex < 0 || slotIndex >= slotCount)
        {
            Game1.playSound("cancel");
            return;
        }

        Item? selectedItem = GetSelectedInventoryItem(page);
        int selectedIndex = page.inventory.currentlySelectedItem;
        Ring? equippedRing = GetRingAt(ringMap, slotIndex);

        // Non-ring item selected -> reject
        if (selectedItem != null && selectedItem is not Ring)
        {
            Game1.playSound("cancel");
            return;
        }

        // Equip or swap selected ring into slot
        if (selectedItem is Ring incomingRing)
        {
            if (selectedIndex < 0 || IsInternalContainerRing(ringMap, incomingRing))
            {
                Game1.playSound("cancel");
                return;
            }

            incomingRing.onDetachedFromParent();
            equippedRing?.onDetachedFromParent();

            page.inventory.SetItemAt(selectedIndex, equippedRing);
            Game1.player.Equip(equippedRing, incomingRing, updated => SetRingAt(ringMap, slotIndex, updated));
            ClearInventorySelection(page);
            Game1.playSound("crit");
            return;
        }

        // Empty hand tap on empty slot
        if (equippedRing == null)
        {
            Game1.playSound("smallSelect");
            return;
        }

        // Empty hand tap on occupied slot -> unequip back to inventory
        if (!Utility.canItemBeAddedToThisInventoryList(equippedRing, page.inventory.actualInventory, Game1.player.MaxItems))
        {
            Game1.playSound("cancel");
            return;
        }

        equippedRing.onDetachedFromParent();
        Game1.player.Equip(equippedRing, null, updated => SetRingAt(ringMap, slotIndex, updated));
        if (!Utility.ifPossibleAddItemToThisInventoryList(equippedRing, page.inventory.actualInventory, Game1.player.MaxItems))
        {
            // Roll back if inventory insertion failed unexpectedly
            Game1.player.Equip(null, equippedRing, updated => SetRingAt(ringMap, slotIndex, updated));
            Game1.playSound("cancel");
            return;
        }

        ClearInventorySelection(page);
        Game1.playSound("dwop");
    }

    private static Item? GetSelectedInventoryItem(InventoryPage page)
    {
        int idx = page.inventory.currentlySelectedItem;
        if (idx >= 0 && idx < page.inventory.inventory.Count)
            return page.inventory.getItemFromClickableComponent(page.inventory.inventory[idx]);
        return null;
    }

    private static void ClearInventorySelection(InventoryPage page)
    {
        page.inventory.currentlySelectedItem = -1;
        page.inventory.currentlyHeldStack = -1;
        page.inventory.currentlyStackingItem = -1;
        page.inventory.dragItem = -1;
        page.inventory.showItemInfo = false;
    }

    private static bool TryFindVanillaRingIcon(InventoryPage page, int x, int y, out int slot)
    {
        slot = -1;
        foreach (ClickableComponent icon in page.equipmentIcons)
        {
            if (icon.name == "Left Ring" && icon.containsPoint(x, y))
            {
                slot = 0;
                return true;
            }
            if (icon.name == "Right Ring" && icon.containsPoint(x, y))
            {
                slot = 1;
                return true;
            }
        }
        return false;
    }

    private static Rectangle FindIconBoundsOrFallback(List<ClickableComponent> icons, string name, Rectangle fallback)
    {
        foreach (ClickableComponent icon in icons)
        {
            if (icon.name == name)
                return icon.bounds;
        }
        return fallback;
    }

    private static ClickableComponent EnsureToggleButton(InventoryPage page)
    {
        Rectangle fallback = new(page.xPositionOnScreen + page.width / 2, page.yPositionOnScreen + page.height / 2, 64, 64);
        Rectangle rightRing = FindIconBoundsOrFallback(page.equipmentIcons, "Right Ring", fallback);
        Rectangle leftRing = FindIconBoundsOrFallback(page.equipmentIcons, "Left Ring", rightRing);
        Rectangle boots = FindIconBoundsOrFallback(page.equipmentIcons, "Boots", new Rectangle(rightRing.X, rightRing.Y + rightRing.Height * 2, rightRing.Width, rightRing.Height));
        Rectangle pants = FindIconBoundsOrFallback(page.equipmentIcons, "Pants", new Rectangle(rightRing.X, rightRing.Y + rightRing.Height, rightRing.Width, rightRing.Height));

        ClickableComponent? firstTrinket = page.equipmentIcons.FirstOrDefault(i => i.name == "Trinket");
        int size = Math.Clamp(boots.Width, 48, 64);
        int gap = Math.Max(6, boots.Width / 8);

        Rectangle bounds;
        if (TrayOpen.Value)
        {
            // When the ring tray is open, dock a native Stardew pixel "X" close button at the tray's upper-right corner.
            ComputeTraySlots(page, out Rectangle trayBounds);
            const int closeSize = 48;
            int closeX = Math.Min(page.xPositionOnScreen + page.width - closeSize - 4, trayBounds.Right - closeSize / 2);
            int closeY = Math.Max(page.yPositionOnScreen + 8, trayBounds.Y - closeSize / 2);
            bounds = new Rectangle(closeX, closeY, closeSize, closeSize);
        }
        else
        {
            // Align the toggle button with the Trinket column at Row 2 (right of Boots) so it NEVER
            // overlaps Trinket 0 (Row 0, right of Right Ring) or BonusTrinket Trinket 1 (Row 1, right of Pants).
            int col2X = firstTrinket != null
                ? firstTrinket.bounds.X + (firstTrinket.bounds.Width - size) / 2
                : boots.Right + gap;

            Rectangle[] candidates =
            [
                new Rectangle(col2X, boots.Y + (boots.Height - size) / 2, size, size),
                new Rectangle(col2X, pants.Y + (pants.Height - size) / 2, size, size),
                new Rectangle(leftRing.X - size - gap, leftRing.Y + (leftRing.Height - size) / 2, size, size),
                new Rectangle(boots.X + (boots.Width - size) / 2, boots.Bottom + gap, size, size)
            ];

            int minX = page.xPositionOnScreen + 8;
            int maxX = page.xPositionOnScreen + page.width - size - 8;
            int minY = page.yPositionOnScreen + 8;
            int maxY = page.yPositionOnScreen + page.height - size - 8;

            bounds = candidates[0];
            foreach (Rectangle cand in candidates)
            {
                if (cand.X < minX || cand.X > maxX || cand.Y < minY || cand.Y > maxY)
                    continue;
                bool overlapsAnyIcon = page.equipmentIcons.Any(icon => icon.bounds.Intersects(cand));
                if (!overlapsAnyIcon)
                {
                    bounds = cand;
                    break;
                }
            }
        }

        ClickableComponent? existing = ToggleButton.Value;
        if (existing == null)
        {
            existing = new ClickableComponent(bounds, ToggleButtonName)
            {
                myID = ToggleButtonId,
                fullyImmutable = true,
                scale = size / 64f
            };
            ToggleButton.Value = existing;
        }
        else
        {
            existing.bounds = bounds;
            existing.scale = size / 64f;
        }

        return existing;
    }

    private static List<ClickableComponent> ComputeTraySlots(InventoryPage page, out Rectangle trayBounds)
    {
        int count = GetSlotCount();
        const int spacing = 8;
        const int padding = 20;
        const int headerHeight = 30;
        int maxInnerWidth = Math.Max(220, page.width - 96 - padding * 2);

        int slotSize = 60;
        int cols = Math.Max(1, Math.Min(count, (maxInnerWidth + spacing) / (slotSize + spacing)));
        int rows = (count + cols - 1) / cols;
        while (rows > 2 && slotSize > 44)
        {
            slotSize -= 4;
            cols = Math.Max(1, Math.Min(count, (maxInnerWidth + spacing) / (slotSize + spacing)));
            rows = (count + cols - 1) / cols;
        }

        int gridWidth = cols * slotSize + (cols - 1) * spacing;
        int gridHeight = rows * slotSize + (rows - 1) * spacing;
        int panelWidth = Math.Min(page.width - 64, Math.Max(gridWidth + padding * 2, 260));
        int panelHeight = headerHeight + gridHeight + padding * 2;
        int panelX = page.xPositionOnScreen + (page.width - panelWidth) / 2;
        int panelY = page.yPositionOnScreen + page.height - panelHeight - 14;
        trayBounds = new Rectangle(panelX, panelY, panelWidth, panelHeight);

        int startX = panelX + (panelWidth - gridWidth) / 2;
        int startY = panelY + padding + headerHeight;
        var slots = new List<ClickableComponent>(count);
        for (int i = 0; i < count; i++)
        {
            int col = i % cols;
            int row = i / cols;
            Rectangle rect = new(startX + col * (slotSize + spacing), startY + row * (slotSize + spacing), slotSize, slotSize);
            slots.Add(new ClickableComponent(rect, $"Ring {i}")
            {
                myID = TraySlotBaseId + i,
                fullyImmutable = true,
                scale = slotSize / 64f
            });
        }
        return slots;
    }

    private static void DrawVanillaRingSlots(InventoryPage page, object ringMap, SpriteBatch b)
    {
        foreach (ClickableComponent icon in page.equipmentIcons)
        {
            int slot = icon.name == "Left Ring" ? 0 : icon.name == "Right Ring" ? 1 : -1;
            if (slot < 0)
                continue;

            Ring? ring = GetRingAt(ringMap, slot);
            if (ring != null)
            {
                b.Draw(Game1.menuTexture, icon.bounds, Game1.getSourceRectForStandardTileSheet(Game1.menuTexture, 10), Color.White);
                ring.itemSlotSize = 64;
                ring.drawInMenu(b, new Vector2(icon.bounds.X, icon.bounds.Y), icon.bounds.Width / 64f, 1f, 0.866f, StackDrawType.Hide);
                ring.itemSlotSize = 64;
            }
            else
            {
                b.Draw(Game1.menuTexture, icon.bounds, Game1.getSourceRectForStandardTileSheet(Game1.menuTexture, 41), Color.White);
            }
        }
    }

    private static void DrawToggleButton(ClickableComponent button, SpriteBatch b, bool isOpen)
    {
        if (isOpen)
        {
            // Native Stardew Valley red pixel-art "X" close button (same sprite as InventoryPage.upperRightCloseButton)
            b.Draw(
                Game1.mouseCursors,
                button.bounds,
                new Rectangle(337, 494, 12, 12),
                Color.White,
                0f,
                Vector2.Zero,
                SpriteEffects.None,
                0.92f);
            return;
        }

        // Native 64x64 equipment slot tile with two crisp overlapping pixel-art rings
        b.Draw(
            Game1.menuTexture,
            button.bounds,
            Game1.getSourceRectForStandardTileSheet(Game1.menuTexture, 10),
            Color.White);

        Rectangle backRingSrc = Game1.getSourceRectForStandardTileSheet(Game1.objectSpriteSheet, 534, 16, 16);
        Rectangle frontRingSrc = Game1.getSourceRectForStandardTileSheet(Game1.objectSpriteSheet, 527, 16, 16);
        int iconSize = (int)(button.bounds.Width * 0.66f);
        Rectangle backDest = new(
            button.bounds.X + (int)(button.bounds.Width * 0.10f),
            button.bounds.Y + (int)(button.bounds.Height * 0.12f),
            iconSize,
            iconSize);
        Rectangle frontDest = new(
            button.bounds.X + (int)(button.bounds.Width * 0.26f),
            button.bounds.Y + (int)(button.bounds.Height * 0.24f),
            iconSize,
            iconSize);
        b.Draw(Game1.objectSpriteSheet, backDest, backRingSrc, Color.White * 0.94f);
        b.Draw(Game1.objectSpriteSheet, frontDest, frontRingSrc, Color.White);
    }

    private static void DrawRingTray(InventoryPage page, object ringMap, SpriteBatch b)
    {
        var slots = ComputeTraySlots(page, out Rectangle trayBounds);
        IClickableMenu.drawTextureBox(b, trayBounds.X, trayBounds.Y, trayBounds.Width, trayBounds.Height, Color.White);

        int equippedCount = 0;
        for (int i = 0; i < slots.Count; i++)
        {
            if (GetRingAt(ringMap, i) != null)
                equippedCount++;
        }

        string headerText = $"{GetRingsLabel()}  {equippedCount}/{slots.Count}";
        float headerScale = 0.85f;
        Vector2 headerSize = Game1.smallFont.MeasureString(headerText) * headerScale;
        float maxHeaderWidth = Math.Max(80f, trayBounds.Width - 64f);
        if (headerSize.X > maxHeaderWidth)
        {
            headerScale = Math.Max(0.60f, headerScale * (maxHeaderWidth / headerSize.X));
            headerSize = Game1.smallFont.MeasureString(headerText) * headerScale;
        }
        Vector2 headerPos = new(
            trayBounds.Center.X - headerSize.X / 2f,
            trayBounds.Y + 18f + (28f - headerSize.Y) / 2f);
        b.DrawString(Game1.smallFont, headerText, headerPos + new Vector2(1.5f, 1.5f), Color.SaddleBrown * 0.35f, 0f, Vector2.Zero, headerScale, SpriteEffects.None, 0.90f);
        b.DrawString(Game1.smallFont, headerText, headerPos, Game1.textColor, 0f, Vector2.Zero, headerScale, SpriteEffects.None, 0.91f);

        Item? selectedItem = GetSelectedInventoryItem(page);
        int mouseX = Game1.getMouseX();
        int mouseY = Game1.getMouseY();
        Item? hoveredRing = null;

        for (int i = 0; i < slots.Count; i++)
        {
            ClickableComponent slot = slots[i];
            Ring? ring = GetRingAt(ringMap, i);
            if (ring != null)
            {
                b.Draw(Game1.menuTexture, slot.bounds, Game1.getSourceRectForStandardTileSheet(Game1.menuTexture, 10), Color.White);
                ring.itemSlotSize = 64;
                ring.drawInMenu(b, new Vector2(slot.bounds.X, slot.bounds.Y), slot.scale, 1f, 0.866f, StackDrawType.Hide);
                ring.itemSlotSize = 64;
            }
            else
            {
                b.Draw(Game1.menuTexture, slot.bounds, Game1.getSourceRectForStandardTileSheet(Game1.menuTexture, 41), Color.White);
            }

            if (slot.containsPoint(mouseX, mouseY))
            {
                if (selectedItem is Ring)
                {
                    b.Draw(
                        Game1.mouseCursors,
                        slot.bounds,
                        new Rectangle(194, 388, 16, 16),
                        Color.White,
                        0f,
                        Vector2.Zero,
                        SpriteEffects.None,
                        0.5f);
                }
                hoveredRing = ring;
            }
        }

        if (hoveredRing != null)
            IClickableMenu.drawToolTip(b, hoveredRing.getDescription(), hoveredRing.DisplayName, hoveredRing);
    }
}
