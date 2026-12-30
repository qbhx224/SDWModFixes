using System.Collections;
using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewModdingAPI.Mobile;
using StardewModdingAPI.Utilities;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Objects;
using XnaRect = Microsoft.Xna.Framework.Rectangle;

namespace SDWModFixes;

/// <summary>
/// Enables Custom Backpack Framework (platinummyr.CustomBackpackFramework) and its Content Patcher
/// backpack packs (such as Pack Collection) on Android:
/// - Replaces CBF's PC-only 10-param InventoryMenu constructor patch and broken SeedShop.draw delegate
///   so CBF initializes cleanly with 0 errors and Pierre's shop displays and sells custom backpack tiers.
/// - Preserves Android's native 36-slot InventoryMenu scaling and touch drag-and-drop while exposing
///   >36 slots through a zero-copy paged IList&lt;Item&gt; window with native pixel-art Up/Down page buttons.
/// - Pads InventoryMenu.inventory with empty bounds up to Game1.player.maxItems so Android's
///   receiveLeftClick/addItemAt loops never throw ArgumentOutOfRangeException when maxItems &gt; 36.
/// </summary>
public sealed class CustomBackpackFix : IMobileFixPlugin
{
    private const string TargetDll = "CustomBackpackFramework.dll";

    private static IMonitor? _monitor;
    private static Harmony? _harmony;
    private static bool _inventoryPatchesApplied;

    // Reflected members from CustomBackpack.ModEntry
    private static Type? _cbfModEntryType;
    private static Type? _cbfConfigType;
    private static Type? _cbfPatchesType;
    private static FieldInfo? _cbfDataDictField;
    private static FieldInfo? _cbfConfigField;
    private static PropertyInfo? _cbfModEnabledProp;
    private static PropertyInfo? _cbfBackpackPosProp;
    private static FieldInfo? _cbfDataTextureField;
    private static FieldInfo? _cbfDataTextureRectField;

    // Per-screen paging state
    private static readonly PerScreen<int> CurrentPage = new(() => 0);

    // Re-entrant windowing state (supports nested InventoryMenu calls like draw -> drawInfoPanel)
    private sealed class ActiveScope
    {
        public required IList<Item> OriginalList;
        public int Depth;
    }

    private static readonly Dictionary<InventoryMenu, ActiveScope> ActiveScopes = new();

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        _monitor = registry.Monitor;
        registry.RegisterOnModLoaded(TargetDll, asm => OnCbfLoaded(registry, asm));
    }

    private static void OnCbfLoaded(IMobileFixRegistry registry, Assembly asm)
    {
        IMonitor monitor = registry.Monitor;
        _cbfModEntryType = asm.GetType("CustomBackpack.ModEntry");
        _cbfConfigType = asm.GetType("CustomBackpack.ModConfig");
        _cbfPatchesType = asm.GetType("CustomBackpack.ModEntry+ObjectPatches");
        Type? backpackDataType = asm.GetType("CustomBackpack.BackPackData");

        if (_cbfModEntryType == null || _cbfConfigType == null || _cbfPatchesType == null || backpackDataType == null)
        {
            monitor.Log("[CustomBackpackFix] Could not resolve CustomBackpackFramework types.", LogLevel.Warn);
            return;
        }

        _cbfDataDictField = AccessTools.Field(_cbfModEntryType, "dataDict");
        _cbfConfigField = AccessTools.Field(_cbfModEntryType, "Config");
        _cbfModEnabledProp = AccessTools.Property(_cbfConfigType, "ModEnabled");
        _cbfBackpackPosProp = AccessTools.Property(_cbfConfigType, "BackpackPosition");
        _cbfDataTextureField = AccessTools.Field(backpackDataType, "texture");
        _cbfDataTextureRectField = AccessTools.Field(backpackDataType, "textureRect");

        _harmony = registry.CreateHarmony("SDWModFixes.CustomBackpackFix");

        MethodInfo? entryMethod = AccessTools.DeclaredMethod(_cbfModEntryType, "Entry", [typeof(IModHelper)]);
        if (entryMethod == null)
        {
            monitor.Log("[CustomBackpackFix] Could not find CustomBackpack.ModEntry.Entry.", LogLevel.Warn);
            return;
        }

        _harmony.Patch(
            entryMethod,
            prefix: new HarmonyMethod(typeof(CustomBackpackFix), nameof(CbfEntry_Prefix)));
        monitor.Log("[CustomBackpackFix] Installed Android-safe bootstrap for Custom Backpack Framework.", LogLevel.Info);
    }

    /// <summary>
    /// Replaces CBF's Entry() to skip the PC-only 10-param InventoryMenu ctor &amp; broken SeedShop.draw
    /// patches while preserving all content-pack loading, Pierre's shop upgrades, commands, and GMCM.
    /// </summary>
    private static bool CbfEntry_Prefix(Mod __instance, IModHelper helper)
    {
        if (_cbfModEntryType == null || _cbfConfigType == null || _cbfPatchesType == null || _harmony == null)
            return true;

        try
        {
            // 1. Read CBF ModConfig via helper.ReadConfig<ModConfig>()
            MethodInfo? readConfigGeneric = typeof(IModHelper).GetMethod(nameof(IModHelper.ReadConfig));
            object? config = readConfigGeneric?.MakeGenericMethod(_cbfConfigType).Invoke(helper, null);
            if (config == null)
            {
                _monitor?.Log("[CustomBackpackFix] Failed to read CBF ModConfig; falling back to default Entry().", LogLevel.Warn);
                return true;
            }

            _cbfConfigField?.SetValue(null, config);
            bool modEnabled = _cbfModEnabledProp?.GetValue(config) is bool b && b;
            if (!modEnabled)
                return false;

            AccessTools.Field(_cbfModEntryType, "context")?.SetValue(null, __instance);
            AccessTools.Field(_cbfModEntryType, "SMonitor")?.SetValue(null, __instance.Monitor);
            AccessTools.Field(_cbfModEntryType, "SHelper")?.SetValue(null, helper);

            // 2. Wire CBF's own lifecycle events & console command
            BindModEvent(helper.Events.Content, nameof(IContentEvents.AssetRequested), __instance, "Content_AssetRequested");
            BindModEvent(helper.Events.GameLoop, nameof(IGameLoopEvents.GameLaunched), __instance, "GameLoop_GameLaunched");
            BindModEvent(helper.Events.GameLoop, nameof(IGameLoopEvents.SaveLoaded), __instance, "GameLoop_SaveLoaded");
            BindModEvent(helper.Events.GameLoop, nameof(IGameLoopEvents.DayStarted), __instance, "GameLoop_DayStarted");

            MethodInfo? setSlotsMethod = AccessTools.DeclaredMethod(_cbfModEntryType, "SetSlots", [typeof(string), typeof(string[])]);
            if (setSlotsMethod != null)
            {
                var cmdDelegate = (Action<string, string[]>)Delegate.CreateDelegate(typeof(Action<string, string[]>), __instance, setSlotsMethod);
                helper.ConsoleCommands.Add("custombackpack", "Manually set backpack slots. Usage: custombackpack <slotnumber>", cmdDelegate);
            }

            // 3. Apply CBF's Android-safe shop/upgrade/toolbar Harmony patches
            var cbfHarmony = new Harmony("platinummyr.CustomBackpackFramework");
            MethodInfo? performAction = AccessTools.GetDeclaredMethods(typeof(GameLocation))
                .FirstOrDefault(m => m.Name == nameof(GameLocation.performAction)
                    && m.GetParameters().Length == 3
                    && m.GetParameters()[0].ParameterType == typeof(string[]));
            PatchIfFound(cbfHarmony,
                performAction,
                prefix: new HarmonyMethod(_cbfPatchesType, "GameLocation_performAction_Prefix"));
            PatchIfFound(cbfHarmony,
                AccessTools.Method(typeof(GameLocation), nameof(GameLocation.answerDialogueAction), [typeof(string), typeof(string[])]),
                prefix: new HarmonyMethod(_cbfPatchesType, "GameLocation_answerDialogueAction_Prefix"));
            PatchIfFound(cbfHarmony,
                AccessTools.PropertyGetter(typeof(SpecialItem), "displayName"),
                prefix: new HarmonyMethod(_cbfPatchesType, "SpecialItem_displayName_Prefix"));
            PatchIfFound(cbfHarmony,
                AccessTools.Method(typeof(SpecialItem), nameof(SpecialItem.getTemporarySpriteForHoldingUp)),
                prefix: new HarmonyMethod(_cbfPatchesType, "SpecialItem_getTemporarySpriteForHoldingUp_Prefix"));
            PatchIfFound(cbfHarmony,
                AccessTools.Method(typeof(Farmer), nameof(Farmer.shiftToolbar)),
                prefix: new HarmonyMethod(_cbfPatchesType, "Farmer_shiftToolbar_Prefix"));

            // 4. Apply our Android-safe SeedShop.draw postfix + paged InventoryMenu patches
            PatchIfFound(_harmony,
                AccessTools.Method(typeof(SeedShop), nameof(SeedShop.draw), [typeof(SpriteBatch)]),
                postfix: new HarmonyMethod(typeof(CustomBackpackFix), nameof(SeedShop_Draw_Postfix)));

            ApplyAndroidInventoryPatches(_harmony);

            _monitor?.Log("[CustomBackpackFix] Custom Backpack Framework initialized cleanly for Android.", LogLevel.Info);
            return false;
        }
        catch (Exception ex)
        {
            _monitor?.Log($"[CustomBackpackFix] Bootstrap failed ({ex.Message}); falling back to original Entry().", LogLevel.Error);
            return true;
        }
    }

    private static void BindModEvent(object eventSource, string eventName, object target, string handlerMethodName)
    {
        EventInfo? ev = eventSource.GetType().GetEvent(eventName);
        MethodInfo? handler = AccessTools.DeclaredMethod(target.GetType(), handlerMethodName);
        if (ev?.EventHandlerType == null || handler == null)
            return;
        Delegate del = Delegate.CreateDelegate(ev.EventHandlerType, target, handler);
        ev.AddEventHandler(eventSource, del);
    }

    private static void PatchIfFound(Harmony harmony, MethodBase? target, HarmonyMethod? prefix = null, HarmonyMethod? postfix = null, HarmonyMethod? finalizer = null)
    {
        if (target == null)
            return;
        harmony.Patch(target, prefix: prefix, postfix: postfix, finalizer: finalizer);
    }

    private static void ApplyAndroidInventoryPatches(Harmony harmony)
    {
        if (_inventoryPatchesApplied)
            return;
        _inventoryPatchesApplied = true;

        // Pad inventory slots on all InventoryMenu constructors so Android's maxItems loops never throw
        foreach (ConstructorInfo ctor in AccessTools.GetDeclaredConstructors(typeof(InventoryMenu)))
        {
            harmony.Patch(ctor, postfix: new HarmonyMethod(typeof(CustomBackpackFix), nameof(InventoryMenu_Ctor_Postfix)));
        }

        // Draw (4-param overload is called by 1-param draw(SpriteBatch))
        PatchIfFound(harmony,
            AccessTools.Method(typeof(InventoryMenu), nameof(InventoryMenu.draw), [typeof(SpriteBatch), typeof(int), typeof(int), typeof(int)]),
            prefix: new HarmonyMethod(typeof(CustomBackpackFix), nameof(InventoryMenu_Draw_Prefix)),
            postfix: new HarmonyMethod(typeof(CustomBackpackFix), nameof(InventoryMenu_Draw_Postfix)),
            finalizer: new HarmonyMethod(typeof(CustomBackpackFix), nameof(Window_Finalizer)));

        // Click / touch / drag lifecycle
        PatchIfFound(harmony,
            AccessTools.Method(typeof(InventoryMenu), nameof(InventoryMenu.receiveLeftClick), [typeof(int), typeof(int), typeof(bool)]),
            prefix: new HarmonyMethod(typeof(CustomBackpackFix), nameof(InventoryMenu_ReceiveLeftClick_Prefix)),
            finalizer: new HarmonyMethod(typeof(CustomBackpackFix), nameof(Window_Finalizer)));

        PatchIfFound(harmony,
            AccessTools.Method(typeof(InventoryMenu), nameof(InventoryMenu.releaseLeftClick), [typeof(int), typeof(int)]),
            prefix: new HarmonyMethod(typeof(CustomBackpackFix), nameof(InventoryMenu_ReleaseLeftClick_Prefix)),
            finalizer: new HarmonyMethod(typeof(CustomBackpackFix), nameof(Window_Finalizer)));

        // Standard windowed methods (enter window in Prefix, restore in Finalizer)
        var enterPrefix = new HarmonyMethod(typeof(CustomBackpackFix), nameof(Window_Prefix));
        var exitFinalizer = new HarmonyMethod(typeof(CustomBackpackFix), nameof(Window_Finalizer));

        string[] windowedMethods =
        [
            nameof(InventoryMenu.leftClickHeld),
            nameof(InventoryMenu.selectItemAt),
            nameof(InventoryMenu.drawDragItem),
            nameof(InventoryMenu.getItemFromClickableComponent),
            nameof(InventoryMenu.GetItemAt),
            nameof(InventoryMenu.SetItemAt),
            nameof(InventoryMenu.addItemAt),
            nameof(InventoryMenu.tryToAddItemAt),
            nameof(InventoryMenu.tryToAddItemToSlotNumber),
            nameof(InventoryMenu.hover),
            nameof(InventoryMenu.getInventoryPositionOfClick),
            nameof(InventoryMenu.leftClick),
            nameof(InventoryMenu.rightClick)
        ];

        foreach (string name in windowedMethods)
        {
            foreach (MethodInfo m in AccessTools.GetDeclaredMethods(typeof(InventoryMenu)))
            {
                if (m.Name == name)
                    harmony.Patch(m, prefix: enterPrefix, finalizer: exitFinalizer);
            }
        }
    }

    // ─── Safe SeedShop Backpack Counter Drawing ─────────────────────────────

    private static void SeedShop_Draw_Postfix(SeedShop __instance, SpriteBatch b)
    {
        try
        {
            if (!IsCbfEnabled() || Game1.player == null)
                return;

            if (_cbfDataDictField?.GetValue(null) is not IDictionary dict || dict.Count == 0)
                return;

            var tiers = new List<int>(dict.Count);
            foreach (object key in dict.Keys)
            {
                if (key is int tier)
                    tiers.Add(tier);
            }
            tiers.Sort();

            object? config = _cbfConfigField?.GetValue(null);
            Vector2 worldPos = config != null && _cbfBackpackPosProp?.GetValue(config) is Vector2 pos
                ? pos
                : new Vector2(456f, 1088f);

            int currentMax = Game1.player.maxItems.Value;
            foreach (int tier in tiers)
            {
                if (currentMax >= tier)
                    continue;

                object? entry = dict[tier];
                if (entry == null)
                    continue;

                Texture2D? tex = _cbfDataTextureField?.GetValue(entry) as Texture2D;
                if (tex == null)
                    continue;

                XnaRect srcRect = _cbfDataTextureRectField?.GetValue(entry) is XnaRect r
                    ? r
                    : new XnaRect(0, 0, tex.Width, tex.Height);

                b.Draw(tex, Game1.GlobalToLocal(worldPos), srcRect, Color.White, 0f, Vector2.Zero, 4f, SpriteEffects.None, 0.1235f);
                return;
            }
        }
        catch { }
    }

    private static bool IsCbfEnabled()
    {
        try
        {
            object? config = _cbfConfigField?.GetValue(null);
            return config != null && _cbfModEnabledProp?.GetValue(config) is bool enabled && enabled;
        }
        catch
        {
            return false;
        }
    }

    // ─── Paged InventoryMenu Window Logic ───────────────────────────────────

    private static bool IsPlayerBackingInventory(InventoryMenu menu, out IList<Item> backing)
    {
        if (ActiveScopes.TryGetValue(menu, out ActiveScope? scope))
        {
            backing = scope.OriginalList;
            return ReferenceEquals(backing, Game1.player?.Items);
        }

        backing = menu.actualInventory;
        return Game1.player != null && ReferenceEquals(backing, Game1.player.Items);
    }

    private static bool IsPagedPlayerInventory(InventoryMenu menu, out IList<Item> backing, out int pageSize, out int totalPages)
    {
        pageSize = Math.Max(12, menu.capacity > 0 ? menu.capacity : 36);
        if (!IsPlayerBackingInventory(menu, out backing) || Game1.player == null)
        {
            totalPages = 1;
            return false;
        }

        int totalSlots = Math.Max(backing.Count, Game1.player.maxItems.Value);
        totalPages = (totalSlots + pageSize - 1) / pageSize;
        return totalPages > 1;
    }

    private static int GetClampedPage(int totalPages)
    {
        int clamped = Math.Clamp(CurrentPage.Value, 0, Math.Max(0, totalPages - 1));
        if (clamped != CurrentPage.Value)
            CurrentPage.Value = clamped;
        return clamped;
    }

    private static void EnsurePaddedSlotComponents(InventoryMenu menu)
    {
        if (!menu.playerInventory || Game1.player == null)
            return;

        int needed = Math.Max(Game1.player.maxItems.Value, Game1.player.Items.Count);
        while (menu.inventory.Count < needed)
        {
            int idx = menu.inventory.Count;
            menu.inventory.Add(new ClickableComponent(XnaRect.Empty, idx.ToString())
            {
                myID = -99999,
                fullyImmutable = true
            });
        }
    }

    private static bool EnterWindow(InventoryMenu menu)
    {
        EnsurePaddedSlotComponents(menu);

        if (ActiveScopes.TryGetValue(menu, out ActiveScope? existing))
        {
            existing.Depth++;
            return true;
        }

        if (!IsPagedPlayerInventory(menu, out IList<Item> backing, out int pageSize, out int totalPages))
            return false;

        int page = GetClampedPage(totalPages);
        int offset = page * pageSize;

        ActiveScopes[menu] = new ActiveScope
        {
            OriginalList = backing,
            Depth = 1
        };
        menu.actualInventory = new PagedInventoryList(backing, offset, pageSize);
        return true;
    }

    private static void ExitWindow(InventoryMenu menu)
    {
        if (!ActiveScopes.TryGetValue(menu, out ActiveScope? scope))
            return;

        scope.Depth--;
        if (scope.Depth <= 0)
        {
            menu.actualInventory = scope.OriginalList;
            ActiveScopes.Remove(menu);
        }
    }

    private static void InventoryMenu_Ctor_Postfix(InventoryMenu __instance)
    {
        EnsurePaddedSlotComponents(__instance);
        if (IsPagedPlayerInventory(__instance, out _, out _, out int totalPages))
            GetClampedPage(totalPages);
    }

    private static void Window_Prefix(InventoryMenu __instance, out bool __state) => __state = EnterWindow(__instance);

    private static void Window_Finalizer(InventoryMenu __instance, bool __state)
    {
        if (__state)
            ExitWindow(__instance);
    }

    private static void InventoryMenu_Draw_Prefix(InventoryMenu __instance, out bool __state) => __state = EnterWindow(__instance);

    private static void InventoryMenu_Draw_Postfix(InventoryMenu __instance, SpriteBatch b)
    {
        if (!IsPagedPlayerInventory(__instance, out _, out int pageSize, out int totalPages))
            return;

        int page = GetClampedPage(totalPages);
        int offset = page * pageSize;

        // Gray out any trailing slots on the final page that exceed Game1.player.maxItems
        if (__instance.drawSlots && Game1.player != null)
        {
            int maxItems = Game1.player.maxItems.Value;
            int visibleCount = Math.Min(__instance.capacity, __instance.inventory.Count);
            for (int j = 0; j < visibleCount; j++)
            {
                if (offset + j >= maxItems && __instance.inventory[j].bounds != XnaRect.Empty)
                {
                    b.Draw(
                        Game1.menuTexture,
                        __instance.inventory[j].bounds,
                        Game1.getSourceRectForStandardTileSheet(Game1.menuTexture, 57),
                        Color.White * 0.5f);
                }
            }
        }

        DrawPageControls(__instance, b, page, totalPages);
    }

    private static bool InventoryMenu_ReceiveLeftClick_Prefix(InventoryMenu __instance, int x, int y, out bool __state)
    {
        __state = false;
        if (IsPagedPlayerInventory(__instance, out _, out _, out int totalPages))
        {
            int page = GetClampedPage(totalPages);
            GetPageControlBounds(__instance, out XnaRect upBounds, out XnaRect downBounds, out _);

            if (page > 0 && upBounds.Contains(x, y))
            {
                CurrentPage.Value = page - 1;
                __instance.ClearSelection();
                Game1.playSound("shwip");
                return false;
            }

            if (page < totalPages - 1 && downBounds.Contains(x, y))
            {
                CurrentPage.Value = page + 1;
                __instance.ClearSelection();
                Game1.playSound("shwip");
                return false;
            }
        }

        __state = EnterWindow(__instance);
        return true;
    }

    private static void InventoryMenu_ReleaseLeftClick_Prefix(InventoryMenu __instance, int x, int y, out bool __state)
    {
        // If user is releasing on the Organize button, keep the full backing list unwrapped
        // so ItemGrabMenu.organizeItemsInList sorts the ENTIRE expanded backpack!
        if (__instance.showOrganizeButton
            && __instance.organizeButton != null
            && __instance.organizeButton.containsPoint(x, y))
        {
            __state = false;
            return;
        }

        __state = EnterWindow(__instance);
    }

    // ─── Native Pixel-Art Page Controls ─────────────────────────────────────

    private static void GetPageControlBounds(InventoryMenu menu, out XnaRect upBounds, out XnaRect downBounds, out Vector2 labelCenter)
    {
        int visibleCount = Math.Min(menu.capacity, menu.inventory.Count);
        int cols = Math.Max(1, menu.capacity / Math.Max(1, menu.rows));

        int rightEdge = menu.xPositionOnScreen + menu.width;
        int topEdge = menu.yPositionOnScreen;
        int bottomEdge = menu.yPositionOnScreen + menu.height;

        if (visibleCount >= cols)
        {
            XnaRect firstRowEnd = menu.inventory[cols - 1].bounds;
            XnaRect lastSlot = menu.inventory[visibleCount - 1].bounds;
            if (firstRowEnd != XnaRect.Empty && lastSlot != XnaRect.Empty)
            {
                rightEdge = firstRowEnd.Right;
                topEdge = firstRowEnd.Y;
                bottomEdge = lastSlot.Bottom;
            }
        }

        const int arrowW = 44;
        const int arrowH = 48;
        int midY = (topEdge + bottomEdge) / 2;

        int viewportW = Game1.uiViewport.Width > 0
            ? Game1.uiViewport.Width
            : (menu.xPositionOnScreen + menu.width + 64);
        int x = rightEdge + 12;
        if (x + arrowW > viewportW - 8)
            x = Math.Max(8, rightEdge - arrowW - 4);

        // Avoid overlapping menu's own organize/trash buttons if they sit right beside the grid
        if (menu.showOrganizeButton && menu.organizeButton != null && menu.organizeButton.bounds.Intersects(new XnaRect(x, midY - 64, arrowW, 128)))
            x = Math.Max(8, menu.organizeButton.bounds.Right + 10);
        x = Math.Clamp(x, 8, Math.Max(8, viewportW - arrowW - 8));

        upBounds = new XnaRect(x, midY - arrowH - 16, arrowW, arrowH);
        downBounds = new XnaRect(x, midY + 16, arrowW, arrowH);
        labelCenter = new Vector2(x + arrowW / 2f, midY);
    }

    private static void DrawPageControls(InventoryMenu menu, SpriteBatch b, int page, int totalPages)
    {
        GetPageControlBounds(menu, out XnaRect upBounds, out XnaRect downBounds, out Vector2 labelCenter);

        // Stardew native Up/Down scroll arrow sprites from Game1.mouseCursors
        b.Draw(
            Game1.mouseCursors,
            upBounds,
            new XnaRect(421, 459, 11, 12),
            page > 0 ? Color.White : Color.White * 0.35f,
            0f,
            Vector2.Zero,
            SpriteEffects.None,
            0.90f);

        b.Draw(
            Game1.mouseCursors,
            downBounds,
            new XnaRect(421, 472, 11, 12),
            page < totalPages - 1 ? Color.White : Color.White * 0.35f,
            0f,
            Vector2.Zero,
            SpriteEffects.None,
            0.90f);

        string label = $"{page + 1}/{totalPages}";
        const float scale = 0.8f;
        Vector2 size = Game1.smallFont.MeasureString(label) * scale;
        Vector2 pos = new(labelCenter.X - size.X / 2f, labelCenter.Y - size.Y / 2f);
        b.DrawString(Game1.smallFont, label, pos + new Vector2(1.5f, 1.5f), Color.SaddleBrown * 0.35f, 0f, Vector2.Zero, scale, SpriteEffects.None, 0.90f);
        b.DrawString(Game1.smallFont, label, pos, Game1.textColor, 0f, Vector2.Zero, scale, SpriteEffects.None, 0.91f);
    }

    // ─── Zero-Copy IList<Item> Paged Window Adapter ─────────────────────────

    private sealed class PagedInventoryList : IList<Item>
    {
        private readonly IList<Item> _backing;
        private readonly int _offset;
        private readonly int _windowCapacity;

        public PagedInventoryList(IList<Item> backing, int offset, int windowCapacity)
        {
            _backing = backing;
            _offset = Math.Max(0, offset);
            _windowCapacity = Math.Max(1, windowCapacity);
        }

        public int Count => Math.Max(0, Math.Min(_windowCapacity, _backing.Count - _offset));
        public bool IsReadOnly => _backing.IsReadOnly;

        public Item this[int index]
        {
            get
            {
                int real = _offset + index;
                return real >= 0 && real < _backing.Count ? _backing[real] : null!;
            }
            set
            {
                int real = _offset + index;
                if (real >= 0 && real < _backing.Count)
                    _backing[real] = value;
            }
        }

        public int IndexOf(Item item)
        {
            int count = Count;
            for (int i = 0; i < count; i++)
            {
                if (EqualityComparer<Item>.Default.Equals(_backing[_offset + i], item))
                    return i;
            }
            return -1;
        }

        public bool Contains(Item item) => IndexOf(item) >= 0;

        public void CopyTo(Item[] array, int arrayIndex)
        {
            int count = Count;
            for (int i = 0; i < count; i++)
                array[arrayIndex + i] = _backing[_offset + i];
        }

        public void Add(Item item) => _backing.Add(item);

        public void Insert(int index, Item item) => _backing.Insert(_offset + index, item);

        public void RemoveAt(int index)
        {
            int real = _offset + index;
            if (real >= 0 && real < _backing.Count)
                _backing[real] = null!;
        }

        public bool Remove(Item item)
        {
            int idx = IndexOf(item);
            if (idx < 0)
                return false;
            RemoveAt(idx);
            return true;
        }

        public void Clear()
        {
            int count = Count;
            for (int i = 0; i < count; i++)
                _backing[_offset + i] = null!;
        }

        public IEnumerator<Item> GetEnumerator()
        {
            int count = Count;
            for (int i = 0; i < count; i++)
                yield return _backing[_offset + i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
