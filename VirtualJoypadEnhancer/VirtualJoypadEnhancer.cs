using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input.Touch;
using SDWModFixes.Shared;
using StardewModdingAPI;
using StardewModdingAPI.Mobile;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Minigames;
using StardewValley.Mobile;
using StardewValley.Monsters;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;

namespace SDWModFixes;

/// <summary>
/// 重制星露谷 Android 原版虚拟轮盘（<see cref="VirtualJoypad"/>）：
/// - 左摇杆：多指独立锁定、浮动/固定双模式、拖远柔和跟随、现代圆盘 / 8 向十字方向盘外观、修复原版回弹 Bug；
/// - 右 A 摇杆：4 向推拉指定攻击/工具方向（支持右走左砍）、近战智能索敌、弹弓 360° 无级旋转瞄准（拉回取消/拉出松手发射）、智能上下文切工具并实时显示原生图标；
/// - 右 B 键：保持原版交互键，增加热区容错与清晰按压反馈。
/// </summary>
public sealed class VirtualJoypadEnhancer : IMobileFixPlugin
{
    private const int DefaultJoystickSize = 210;
    private const int DefaultButtonASize = 150;
    private const int DefaultButtonBSize = 140;
    private const int TextureSize = 192;
    private const float DeadzoneRatio = 0.14f;
    private const float ButtonHitboxMultiplier = 1.25f;
    private const float BaseOpacity = 0.68f;
    private const float HybridDragActivatePx = 12f;
    private const float FixedPickupScale = 1.30f;
    private const float AutoAimRangePx = 224f;     // 近战自动面向最近怪物（3.5 格）
    private const float SmartCombatRangePx = 185f; // 智能切武器感应范围（约 2.9 格）
    private const long KiteSwingCooldownMs = 140;  // 走砍连挥的步幅窗口

    private static IMonitor Monitor = null!;
    private static string? PluginDir;
    private static JoypadConfig Config = new();
    private static DateTime LastConfigWriteUtc = DateTime.MinValue;
    private static long NextConfigCheckTick;

    // 反射同步 VirtualJoypad 私有字段，保持与原版及其他插件兼容
    private static readonly FieldInfo? CenterOfJoyField = AccessTools.Field(typeof(VirtualJoypad), "_centerOfJoystick");
    private static readonly FieldInfo? MaxRadiusField = AccessTools.Field(typeof(VirtualJoypad), "_maxJoystickMoveRadius");
    private static readonly FieldInfo? StartPosField = AccessTools.Field(typeof(VirtualJoypad), "_joystickStartPosition");
    private static readonly FieldInfo? TapPointField = AccessTools.Field(typeof(VirtualJoypad), "_joystickTapPoint");
    private static readonly FieldInfo? LastTapPointField = AccessTools.Field(typeof(VirtualJoypad), "_joystickLastTapPoint");
    private static readonly FieldInfo? AngleField = AccessTools.Field(typeof(VirtualJoypad), "_joystickAngle");
    private static readonly FieldInfo? TouchingJoyField = AccessTools.Field(typeof(VirtualJoypad), "_touchingJoystick");
    private static readonly FieldInfo? TouchingAField = AccessTools.Field(typeof(VirtualJoypad), "_touchingButtonA");
    private static readonly FieldInfo? TouchingBField = AccessTools.Field(typeof(VirtualJoypad), "_touchingButtonB");
    private static readonly FieldInfo? FadeAlphaField = AccessTools.Field(typeof(VirtualJoypad), "buttonFadeAlpha");
    private static readonly MethodInfo? SetGrabTileMethod = AccessTools.Method(typeof(VirtualJoypad), "SetGrabTile", Type.EmptyTypes);
    private static readonly MethodInfo? UpdateButtonSizesMethod = AccessTools.Method(typeof(VirtualJoypad), "UpdateButtonSizes", Type.EmptyTypes);

    // 多指触控独立锁定状态（-1 表示未锁定）
    private static int JoystickTouchId = -1;
    private static int PendingFloatTouchId = -1;
    private static Vector2 PendingFloatStart;
    private static int ButtonATouchId = -1;
    private static Vector2 ButtonAOrigin;
    private static Vector2 ButtonACurrentOffset;
    private static int ActiveADirection = -1;      // 0=Up, 1=Right, 2=Down, 3=Left, -1=未选向
    private static bool HasSlingshotAim;           // 弹弓 360° 瞄准是否已拉出取消死区
    private static Vector2 SlingshotAimDir;        // 弹弓 360° 归一化方向向量
    private static float SlingshotAimAngleRad;     // 弹弓 360° 角度（弧度）
    private static int ButtonBTouchId = -1;

    // 连挥节奏与智能上下文缓存
    private static bool WasUsingToolLastFrame;
    private static long ToolEndTickMs;
    private static long LastAutoSwingTickMs;
    private static long StuckCantMoveSinceMs;
    private static int SmartToolSlot = -1;
    private static Item? SmartPreviewItem;
    private static long NextSmartProbeTickMs;

    // 摇杆可视化状态
    private static Vector2 ActiveBaseCenter;
    private static bool HasActiveBase;
    private static Vector2 VisualKnobPos;
    private static bool HasVisualKnob;
    private static float CurrentAngleRad;
    private static bool HasActiveDirection;
    private static bool AppliedInitialDefaultUpgrade;
    private static float IdleVisibility = 1f;

    // 程序化抗锯齿贴图缓存
    private static GraphicsDevice? CachedDevice;
    private static Texture2D? BaseRingTex;
    private static Texture2D? DPadBaseTex;
    private static Texture2D? KnobTex;
    private static Texture2D? ActionBtnTex;
    private static Texture2D? AimBtnTex;
    private static Texture2D? DirectionArcTex;

    public int ApiVersion => 2;

    public void Init(IMobileFixRegistry registry)
    {
        Monitor = registry.Monitor;
        PluginDir = registry.GetPluginDirectory(this);
        ReloadConfig(force: true);

        var patch = new MobilePatch(registry.CreateHarmony("SDWModFixes.VirtualJoypadEnhancer"), Monitor, typeof(VirtualJoypadEnhancer));

        patch.Apply(
            AccessTools.DeclaredMethod(typeof(VirtualJoypad), nameof(VirtualJoypad.CheckForTapJoystickAndButtons)),
            prefix: nameof(Prefix_CheckForTapJoystickAndButtons));

        patch.Apply(
            AccessTools.DeclaredMethod(typeof(VirtualJoypad), nameof(VirtualJoypad.CheckForTapAttackJoystick)),
            prefix: nameof(Prefix_CheckForTapAttackJoystick));

        patch.Apply(
            AccessTools.DeclaredMethod(typeof(VirtualJoypad), "UpdateJoystick", Type.EmptyTypes),
            prefix: nameof(Prefix_UpdateJoystick));

        patch.Apply(
            AccessTools.DeclaredMethod(typeof(VirtualJoypad), "drawJoystickAndButtons", [typeof(SpriteBatch)]),
            prefix: nameof(Prefix_DrawJoystickAndButtons));

        patch.Apply(
            AccessTools.DeclaredMethod(typeof(VirtualJoypad), nameof(VirtualJoypad.resetJoypad)),
            postfix: nameof(Postfix_ResetJoypad));

        // 重写原版偏小且偏屏中上的默认尺寸/位置：改为左 210、右 A 150 / B 140 斜向人体工学布局
        patch.Apply(
            AccessTools.DeclaredMethod(typeof(VirtualJoypad), "SetJoystickDefaults", Type.EmptyTypes),
            prefix: nameof(Prefix_SetJoystickDefaults));

        patch.Apply(
            AccessTools.DeclaredMethod(typeof(VirtualJoypad), "SetButtonADefaults", Type.EmptyTypes),
            prefix: nameof(Prefix_SetButtonADefaults));

        patch.Apply(
            AccessTools.DeclaredMethod(typeof(VirtualJoypad), "SetButtonBDefaults", Type.EmptyTypes),
            prefix: nameof(Prefix_SetButtonBDefaults));

        // 挥剑与工具触发前锁定右手选向（或智能索敌方向）并应用智能切工具
        patch.Apply(
            AccessTools.DeclaredMethod(typeof(Game1), nameof(Game1.pressUseToolButton), Type.EmptyTypes),
            prefix: nameof(Prefix_PressUseToolButton));

        patch.Apply(
            AccessTools.DeclaredMethod(typeof(MeleeWeapon), nameof(MeleeWeapon.setFarmerAnimating), [typeof(Farmer)]),
            prefix: nameof(Prefix_MeleeSetFarmerAnimating));

        // 弹弓 360° 瞄准：覆写 aimPos 并支持拉回中心取消发射
        patch.Apply(
            AccessTools.DeclaredMethod(typeof(Slingshot), "updateAimPos", Type.EmptyTypes),
            postfix: nameof(Postfix_SlingshotUpdateAimPos));

        patch.Apply(
            AccessTools.DeclaredMethod(typeof(Slingshot), nameof(Slingshot.PerformFire), [typeof(GameLocation), typeof(Farmer)]),
            prefix: nameof(Prefix_SlingshotPerformFire));

        registry.OnLifecycleChanged += OnLifecycleChanged;
        registry.OnRenderedStep += OnRenderedStep;
        Monitor.Log($"[VirtualJoypadEnhancer] Initialized (mode={Config.JoypadMode}, style={Config.VisualStyle}, smartA={Config.SmartContextTool}, hideIdle={Config.HideIdleFloating}, virtualCursor={Config.EnableVirtualCursor}).", LogLevel.Info);
    }

    private static void OnRenderedStep(MobileRenderStep step)
    {
        if (step == MobileRenderStep.Overlays && Config.EnableVirtualCursor)
            VirtualCursorController.DrawCursorOverlay();
    }

    private static void OnLifecycleChanged(AndroidLifecycleEvent evt)
    {
        if (evt is AndroidLifecycleEvent.AppPause or AndroidLifecycleEvent.WindowDeactivated)
        {
            ClearTouchLocks();
        }
        else if (evt is AndroidLifecycleEvent.AppResume)
        {
            ClearTouchLocks();
            ReloadConfig(force: false);
        }
    }

    private static void ClearTouchLocks()
    {
        JoystickTouchId = -1;
        PendingFloatTouchId = -1;
        ButtonATouchId = -1;
        ButtonBTouchId = -1;
        ActiveADirection = -1;
        HasSlingshotAim = false;
        SlingshotAimDir = Vector2.Zero;
        ButtonACurrentOffset = Vector2.Zero;
        SmartToolSlot = -1;
        SmartPreviewItem = null;
        HasActiveBase = false;
        HasActiveDirection = false;
        VirtualCursorController.Reset();
    }

    private static void ReloadConfig(bool force)
    {
        if (PluginDir is null)
            return;

        long nowTicks = Environment.TickCount64;
        if (!force && nowTicks < NextConfigCheckTick)
            return;
        NextConfigCheckTick = nowTicks + 1500;

        string path = Path.Combine(PluginDir, "config.json");
        if (!File.Exists(path))
            return;

        try
        {
            DateTime writeUtc = File.GetLastWriteTimeUtc(path);
            if (!force && writeUtc == LastConfigWriteUtc)
                return;

            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                AllowTrailingCommas = true,
                ReadCommentHandling = JsonCommentHandling.Skip
            };
            JoypadConfig loaded = JsonSerializer.Deserialize<JoypadConfig>(File.ReadAllText(path), options) ?? new();
            loaded.Normalize();
            Config = loaded;
            LastConfigWriteUtc = writeUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            if (force)
                Monitor.Log($"[VirtualJoypadEnhancer] Couldn't read config.json: {ex.Message}", LogLevel.Warn);
        }
    }

    private static void Postfix_ResetJoypad()
    {
        ClearTouchLocks();
        HasVisualKnob = false;
    }

    // -------------------------------------------------------------------------
    // 黄金默认布局（左摇杆 210，右下方 A 150 / 右上方 B 140 斜向排布，避开工具栏与能量条）
    // -------------------------------------------------------------------------

    private static int GetBottomToolbarOffset()
    {
        if (Game1.options != null && !Game1.options.verticalToolbar
            && StardewValley.Menus.Toolbar.Instance != null && !StardewValley.Menus.Toolbar.Instance.alignTop)
        {
            return StardewValley.Menus.Toolbar.Instance.itemSlotSize + 12;
        }
        return 0;
    }

    private static int GetLeftToolbarOffset()
    {
        if (Game1.options != null && Game1.options.verticalToolbar && StardewValley.Menus.Toolbar.Instance != null)
            return Game1.toolbarPaddingX + StardewValley.Menus.Toolbar.Instance.itemSlotSize;
        return Game1.xEdge;
    }

    private static bool Prefix_SetJoystickDefaults(VirtualJoypad __instance)
    {
        __instance.sizeJoystick = DefaultJoystickSize;
        int half = DefaultJoystickSize / 2;
        int leftOffset = GetLeftToolbarOffset();
        int bottomOffset = GetBottomToolbarOffset();

        int x = leftOffset + half + 68;
        int y = Math.Max(half + 40, __instance.screenHeight - bottomOffset - half - 58);

        MaxRadiusField?.SetValue(__instance, half);
        StartPosField?.SetValue(__instance, new Point(x, y));
        __instance.SetPositionJoystick(x, y);
        CenterOfJoyField?.SetValue(__instance, new Vector2(x, y));
        return false;
    }

    private static bool Prefix_SetButtonBDefaults(VirtualJoypad __instance)
    {
        __instance.sizeButtonB = DefaultButtonBSize;
        int halfB = DefaultButtonBSize / 2;
        int bottomOffset = GetBottomToolbarOffset();
        int rightMargin = Math.Max(136, Game1.xEdge + 120);

        int bx = Math.Max(halfB + 40, __instance.screenWidth - rightMargin - halfB);
        int by = Math.Max(halfB + 80, __instance.screenHeight - bottomOffset - halfB - 215);
        __instance.SetPositionButtonB(bx, by);
        return false;
    }

    private static bool Prefix_SetButtonADefaults(VirtualJoypad __instance)
    {
        __instance.sizeButtonA = DefaultButtonASize;
        int halfA = DefaultButtonASize / 2;
        int halfB = DefaultButtonBSize / 2;
        int bottomOffset = GetBottomToolbarOffset();
        int rightMargin = Math.Max(136, Game1.xEdge + 120);

        int bx = Math.Max(halfB + 40, __instance.screenWidth - rightMargin - halfB);
        int ax = Math.Max(halfA + 40, bx - (int)(DefaultButtonASize * 0.94f));
        int ay = Math.Max(halfA + 80, __instance.screenHeight - bottomOffset - halfA - 52);
        __instance.SetPositionButtonA(ax, ay);
        return false;
    }

    /// <summary>
    /// 若检测到玩家仍处于原版未自定义过的默认尺寸（185 / 111 / 111），首次自动升级为黄金斜向布局；
    /// 已手动调整过大小或位置的玩家不受影响。
    /// </summary>
    private static void TryUpgradeVanillaDefaultsOnce(VirtualJoypad joypad)
    {
        if (AppliedInitialDefaultUpgrade || joypad.adjustmentMode || Game1.options == null)
            return;

        AppliedInitialDefaultUpgrade = true;
        if (joypad.sizeJoystick == VirtualJoypad.DEFAULT_JOYSTICK_DIAMETER
            && joypad.sizeButtonA == VirtualJoypad.DEFAULT_BUTTON_A_DIAMETER
            && joypad.sizeButtonB == VirtualJoypad.DEFAULT_BUTTON_B_DIAMETER)
        {
            joypad.OnClickSetToDefaults();
        }
    }

    // -------------------------------------------------------------------------
    // 工具 / 近战 / 弹弓 360° 瞄准 Harmony 钩子
    // -------------------------------------------------------------------------

    private static void Prefix_PressUseToolButton()
    {
        Farmer? who = Game1.player;
        if (who == null || Game1.activeClickableMenu != null)
            return;

        // 绝不在正在使用工具/挥剑/拉弹弓中途切换工具或强改朝向，避免打断挥剑动画结束回调导致 CanMove 卡死
        if (who.UsingTool || who.usingSlingshot)
            return;

        if (Config.SmartContextTool && ButtonATouchId != -1)
            ApplySmartToolSwitch(who, forceProbe: true);

        int dir = ResolveOverrideAimDirection(who);
        if (dir >= 0)
        {
            who.faceDirection(dir);
            if (Game1.virtualJoypad != null)
                SetGrabTileMethod?.Invoke(Game1.virtualJoypad, null);
        }
    }

    private static void Prefix_MeleeSetFarmerAnimating(Farmer? who)
    {
        if (who == null || !ReferenceEquals(who, Game1.player))
            return;

        int dir = ResolveOverrideAimDirection(who);
        if (dir >= 0)
            who.faceDirection(dir);
    }

    /// <summary>
    /// 弹弓 360° 瞄准核心：当通过 A 摇杆拉弓时，用连续 360° 拖拽向量写入 Slingshot.aimPos，
    /// 自动适配 useLegacySlingshotFiring，统一为「往哪推就往哪射」，原版瞄准准星自动绕角色 360° 旋转。
    /// </summary>
    private static void Postfix_SlingshotUpdateAimPos(Slingshot __instance)
    {
        Farmer? who = Game1.player;
        if (who == null || !who.usingSlingshot || !ReferenceEquals(who.CurrentTool, __instance))
            return;
        if (ButtonATouchId == -1 && !HasSlingshotAim)
            return;

        Vector2 dir = HasSlingshotAim && SlingshotAimDir.LengthSquared() > 0.01f
            ? SlingshotAimDir
            : FacingToVector(who.FacingDirection);

        // useLegacySlingshotFiring=true 时原版会向 aimPos 反方向射出；false 时向 aimPos 正方向射出
        Vector2 aimOffset = (Game1.options.useLegacySlingshotFiring ? -dir : dir) * 420f;
        Vector2 worldAim = __instance.GetShootOrigin(who) + aimOffset;
        __instance.aimPos.X = (int)MathF.Round(worldAim.X);
        __instance.aimPos.Y = (int)MathF.Round(worldAim.Y);
    }

    /// <summary>
    /// 若通过 A 摇杆拉弓但松手时手指拉回中心死区（未拉出外圈），直接取消发射以免误耗弹药。
    /// </summary>
    private static bool Prefix_SlingshotPerformFire(Slingshot __instance, Farmer? who)
    {
        if (who == null || !ReferenceEquals(who, Game1.player))
            return true;

        // 仅当本次拉弓由 A 摇杆发起且松手时未拉出瞄准死区时取消发射
        if (ButtonATouchId == -1 && !HasSlingshotAim && Game1.virtualJoypad?.mostRecentlyUsedControlType == ControlType.VIRTUAL_PAD)
        {
            __instance.canPlaySound = true;
            return false;
        }

        // 确保发射瞬间使用最新的 360° 方向，并在触发发射后立刻清掉缓存
        if (HasSlingshotAim)
            Postfix_SlingshotUpdateAimPos(__instance);

        return true;
    }

    private static int ResolveOverrideAimDirection(Farmer who)
    {
        if (ButtonATouchId == -1 || who.CurrentTool is Slingshot)
            return -1;

        if (ActiveADirection >= 0)
            return ActiveADirection;

        if (who.CurrentTool is MeleeWeapon weapon && !weapon.isScythe())
            return FindNearestMonsterDirection(who);

        return -1;
    }

    private static Vector2 FacingToVector(int dir) => dir switch
    {
        0 => new Vector2(0f, -1f),
        1 => new Vector2(1f, 0f),
        2 => new Vector2(0f, 1f),
        _ => new Vector2(-1f, 0f)
    };

    private static int FindNearestMonsterDirection(Farmer who)
    {
        GameLocation? loc = who.currentLocation;
        if (loc?.characters == null || loc.characters.Count == 0)
            return -1;

        Vector2 playerCenter = who.getStandingPosition();
        float bestDistSq = AutoAimRangePx * AutoAimRangePx;
        Vector2 bestDelta = Vector2.Zero;
        bool found = false;

        for (int i = 0; i < loc.characters.Count; i++)
        {
            if (loc.characters[i] is not Monster monster)
                continue;
            if (monster.Health <= 0 || monster.IsInvisible)
                continue;

            Vector2 delta = monster.getStandingPosition() - playerCenter;
            float distSq = delta.LengthSquared();
            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                bestDelta = delta;
                found = true;
            }
        }

        if (!found)
            return -1;

        return MathF.Abs(bestDelta.X) >= MathF.Abs(bestDelta.Y)
            ? (bestDelta.X >= 0f ? 1 : 3)
            : (bestDelta.Y >= 0f ? 2 : 0);
    }

    // -------------------------------------------------------------------------
    // 智能上下文切工具（A 键实时预览 + 按下切换）
    // -------------------------------------------------------------------------

    private static bool CanAutoSwitchFromCurrentItem(Farmer who)
    {
        Item? current = who.CurrentItem;
        if (current == null)
            return true;

        return current is Pickaxe or Axe or Hoe or WateringCan or MeleeWeapon;
    }

    private static void UpdateSmartToolPreview(Farmer who, bool force)
    {
        long nowMs = Environment.TickCount64;
        if (!force && nowMs < NextSmartProbeTickMs)
            return;
        NextSmartProbeTickMs = nowMs + 75;

        if (!CanAutoSwitchFromCurrentItem(who))
        {
            SmartToolSlot = -1;
            SmartPreviewItem = who.CurrentItem;
            return;
        }

        int slot = FindContextToolSlot(who);
        SmartToolSlot = slot;
        SmartPreviewItem = slot >= 0 && slot < who.Items.Count ? who.Items[slot] : who.CurrentItem;
    }

    private static void ApplySmartToolSwitch(Farmer who, bool forceProbe)
    {
        if (who.UsingTool || who.usingSlingshot || !who.CanMove)
            return;

        if (!CanAutoSwitchFromCurrentItem(who))
            return;

        if (forceProbe)
            UpdateSmartToolPreview(who, force: true);

        if (SmartToolSlot >= 0 && SmartToolSlot < who.Items.Count && SmartToolSlot != who.CurrentToolIndex)
            who.CurrentToolIndex = SmartToolSlot;
    }

    private static int FindContextToolSlot(Farmer who)
    {
        GameLocation? loc = who.currentLocation;
        if (loc == null)
            return -1;

        if (HasNearbyMonster(who, loc, SmartCombatRangePx))
        {
            int weaponSlot = FindBestMeleeWeaponSlot(who);
            if (weaponSlot >= 0)
                return weaponSlot;
        }

        // weaponControl == 5（仅战斗显示摇杆）下不切农具，避免切出镐子/斧子后原版隐藏摇杆
        if (Game1.options?.weaponControl == 5)
            return -1;

        // 模式 5/6 仅在手持武器时显示按钮，避免把武器切成农具导致原版立刻收起摇杆/按钮
        if (Game1.options?.weaponControl is 5 or 6)
            return -1;

        int dir = (ButtonATouchId != -1 && ActiveADirection >= 0) ? ActiveADirection : who.FacingDirection;
        Vector2 tile = GetDirectionalTile(who, dir);

        if (IsRockOrOreAt(loc, tile))
        {
            int slot = FindToolSlot<Pickaxe>(who);
            if (slot >= 0)
                return slot;
        }

        if (IsWoodOrTreeAt(loc, tile))
        {
            int slot = FindToolSlot<Axe>(who);
            if (slot >= 0)
                return slot;
        }

        if (IsWeedOrGrassAt(loc, tile))
        {
            int slot = FindScytheSlot(who);
            if (slot >= 0)
                return slot;
        }

        if (loc.terrainFeatures.TryGetValue(tile, out TerrainFeature? tf)
            && tf is HoeDirt dirt
            && dirt.state.Value == 0
            && dirt.crop != null
            && !dirt.crop.dead.Value)
        {
            int slot = FindWateringCanSlot(who);
            if (slot >= 0)
                return slot;
        }

        if (loc.Objects.TryGetValue(tile, out StardewValley.Object? spotObj)
            && (spotObj.QualifiedItemId == "(O)590" || spotObj.QualifiedItemId == "(O)SeedSpot"))
        {
            int slot = FindToolSlot<Hoe>(who);
            if (slot >= 0)
                return slot;
        }

        return -1;
    }

    private static bool HasNearbyMonster(Farmer who, GameLocation loc, float rangePx)
    {
        if (loc.characters == null || loc.characters.Count == 0)
            return false;

        Vector2 playerCenter = who.getStandingPosition();
        float maxSq = rangePx * rangePx;
        for (int i = 0; i < loc.characters.Count; i++)
        {
            if (loc.characters[i] is Monster m && m.Health > 0 && !m.IsInvisible)
            {
                if ((m.getStandingPosition() - playerCenter).LengthSquared() <= maxSq)
                    return true;
            }
        }
        return false;
    }

    private static Vector2 GetDirectionalTile(Farmer who, int dir)
    {
        Point center = who.TilePoint;
        return dir switch
        {
            0 => new Vector2(center.X, center.Y - 1),
            1 => new Vector2(center.X + 1, center.Y),
            2 => new Vector2(center.X, center.Y + 1),
            3 => new Vector2(center.X - 1, center.Y),
            _ => new Vector2(center.X, center.Y)
        };
    }

    private static bool IsRockOrOreAt(GameLocation loc, Vector2 tile)
    {
        if (loc.Objects.TryGetValue(tile, out StardewValley.Object? obj) && obj.IsBreakableStone())
            return true;

        if (loc.resourceClumps != null)
        {
            for (int i = 0; i < loc.resourceClumps.Count; i++)
            {
                ResourceClump clump = loc.resourceClumps[i];
                if (!clump.occupiesTile((int)tile.X, (int)tile.Y))
                    continue;
                int idx = clump.parentSheetIndex.Value;
                if (idx is ResourceClump.boulderIndex or ResourceClump.meteoriteIndex or ResourceClump.quarryBoulderIndex
                    or ResourceClump.mineRock1Index or ResourceClump.mineRock2Index or ResourceClump.mineRock3Index or ResourceClump.mineRock4Index)
                    return true;
            }
        }

        return false;
    }

    private static bool IsWoodOrTreeAt(GameLocation loc, Vector2 tile)
    {
        if (loc.Objects.TryGetValue(tile, out StardewValley.Object? obj) && obj.IsTwig())
            return true;

        if (loc.terrainFeatures.TryGetValue(tile, out TerrainFeature? tf) && tf is Tree or FruitTree)
            return true;

        if (loc.resourceClumps != null)
        {
            for (int i = 0; i < loc.resourceClumps.Count; i++)
            {
                ResourceClump clump = loc.resourceClumps[i];
                if (!clump.occupiesTile((int)tile.X, (int)tile.Y))
                    continue;
                if (clump is GiantCrop)
                    return true;
                int idx = clump.parentSheetIndex.Value;
                if (idx is ResourceClump.stumpIndex or ResourceClump.hollowLogIndex)
                    return true;
            }
        }

        return false;
    }

    private static bool IsWeedOrGrassAt(GameLocation loc, Vector2 tile)
    {
        if (loc.Objects.TryGetValue(tile, out StardewValley.Object? obj) && obj.IsWeeds())
            return true;

        if (loc.terrainFeatures.TryGetValue(tile, out TerrainFeature? tf) && tf is Grass)
            return true;

        return false;
    }

    private static int FindBestMeleeWeaponSlot(Farmer who)
    {
        if (who.CurrentItem is MeleeWeapon cur && !cur.isScythe())
            return who.CurrentToolIndex;

        int bestSlot = -1;
        int bestDmg = -1;
        int limit = Math.Min(who.MaxItems, who.Items.Count);
        for (int i = 0; i < limit; i++)
        {
            if (who.Items[i] is MeleeWeapon w && !w.isScythe() && w.maxDamage.Value > bestDmg)
            {
                bestDmg = w.maxDamage.Value;
                bestSlot = i;
            }
        }
        return bestSlot;
    }

    private static int FindScytheSlot(Farmer who)
    {
        if (who.CurrentItem is MeleeWeapon cur && cur.isScythe())
            return who.CurrentToolIndex;

        int bestSlot = -1;
        int bestDmg = -1;
        int limit = Math.Min(who.MaxItems, who.Items.Count);
        for (int i = 0; i < limit; i++)
        {
            if (who.Items[i] is MeleeWeapon w && w.isScythe() && w.maxDamage.Value > bestDmg)
            {
                bestDmg = w.maxDamage.Value;
                bestSlot = i;
            }
        }
        return bestSlot;
    }

    private static int FindWateringCanSlot(Farmer who)
    {
        if (who.CurrentItem is WateringCan cur && cur.WaterLeft > 0)
            return who.CurrentToolIndex;

        int limit = Math.Min(who.MaxItems, who.Items.Count);
        for (int i = 0; i < limit; i++)
        {
            if (who.Items[i] is WateringCan wc && wc.WaterLeft > 0)
                return i;
        }
        return -1;
    }

    private static int FindToolSlot<TTool>(Farmer who) where TTool : Tool
    {
        if (who.CurrentItem is TTool)
            return who.CurrentToolIndex;

        int bestSlot = -1;
        int bestLevel = -1;
        int limit = Math.Min(who.MaxItems, who.Items.Count);
        for (int i = 0; i < limit; i++)
        {
            if (who.Items[i] is TTool tool && tool.UpgradeLevel > bestLevel)
            {
                bestLevel = tool.UpgradeLevel;
                bestSlot = i;
            }
        }
        return bestSlot;
    }

    // -------------------------------------------------------------------------
    // 多指触控与摇杆核心驱动
    // -------------------------------------------------------------------------

    private static bool Prefix_CheckForTapAttackJoystick(VirtualJoypad __instance)
    {
        if (Game1.options?.weaponControl != 1)
            return false;

        ReloadConfig(force: false);

        if (Game1.player?.CurrentTool is not MeleeWeapon || Game1.player.CurrentTool.isScythe() || !__instance.showJoystick)
        {
            if (JoystickTouchId != -1 || __instance.joystickHeld)
            {
                JoystickTouchId = -1;
                HasActiveBase = false;
                HasActiveDirection = false;
                __instance.joystickHeld = false;
                TouchingJoyField?.SetValue(__instance, false);
                Game1.currentLocation?.tapToMove?.OnButtonARelease();
            }
            return false;
        }

        TouchCollection touches = Game1.input.GetTouchState;
        float uiScale = Math.Max(0.25f, Game1.options.uiScale);
        Vector2 homeCenter = new(__instance.positionJoystick.X, __instance.positionJoystick.Y);
        float joyRadius = Math.Max(36f, __instance.sizeJoystick * 0.5f);

        bool foundJoy = TryFindTouch(touches, JoystickTouchId, uiScale, out Vector2 joyPos);
        if (!foundJoy)
        {
            JoystickTouchId = -1;
            for (int i = 0; i < touches.Count; i++)
            {
                TouchLocation t = touches[i];
                if (t.State != TouchLocationState.Pressed && t.State != TouchLocationState.Moved)
                    continue;
                Vector2 pos = new(t.Position.X / uiScale, t.Position.Y / uiScale);
                if (Vector2.Distance(pos, homeCenter) <= joyRadius * FixedPickupScale)
                {
                    JoystickTouchId = t.Id;
                    joyPos = pos;
                    foundJoy = true;
                    ActiveBaseCenter = homeCenter;
                    HasActiveBase = true;
                    break;
                }
            }
        }

        TouchingJoyField?.SetValue(__instance, foundJoy);
        if (foundJoy)
        {
            __instance.joystickHeld = true;
            ProcessJoystickMove(__instance, joyPos, joyRadius, isAttackOnly: true);
        }
        else
        {
            HasActiveBase = false;
            HasActiveDirection = false;
            if (__instance.joystickHeld)
            {
                __instance.joystickHeld = false;
                Game1.currentLocation?.tapToMove?.OnButtonARelease();
            }
        }

        return false;
    }

    private static bool Prefix_CheckForTapJoystickAndButtons(VirtualJoypad __instance)
    {
        if (Game1.options == null || Game1.player == null || Game1.currentLocation?.tapToMove == null)
            return true;

        int mode = Game1.options.weaponControl;
        if (mode == 2 || mode == 3)
            return true;

        bool modeUsesVisibleJoypad = mode is 4 or 6 or 7 or 8
            || (mode == 5 && Game1.player.CurrentTool is MeleeWeapon or Slingshot && !Game1.player.CurrentTool.isScythe());

        if (!modeUsesVisibleJoypad)
            return true;

        ReloadConfig(force: false);

        if (!__instance.showJoystick || !Game1.displayHUD || Game1.activeClickableMenu != null)
        {
            ReleaseAllControls(__instance);
            return false;
        }

        bool hasActionButtons = mode is 4 or 8
            || ((mode is 5 or 6) && Game1.player.CurrentTool is MeleeWeapon or Slingshot && !Game1.player.CurrentTool.isScythe());

        bool isHybridTapMode = mode is 5 or 6 or 7 or 8;
        bool floating = Config.IsFloating;
        bool holdingSlingshot = Game1.player.CurrentTool is Slingshot;

        TouchCollection touches = Game1.input.GetTouchState;
        float uiScale = Math.Max(0.25f, Game1.options.uiScale);
        int cursorToggleTouchId = VirtualCursorController.HandleToggleTouch(touches, uiScale, __instance, Config.EnableVirtualCursor);
        Vector2 homeCenter = new(__instance.positionJoystick.X, __instance.positionJoystick.Y);
        float joyRadius = Math.Max(36f, __instance.sizeJoystick * 0.5f);

        Vector2 btnACenter = new(__instance.buttonA.bounds.X, __instance.buttonA.bounds.Y);
        Vector2 btnBCenter = new(__instance.buttonB.bounds.X, __instance.buttonB.bounds.Y);
        float btnARadius = Math.Max(24f, __instance.sizeButtonA * 0.5f * ButtonHitboxMultiplier);
        float btnBRadius = Math.Max(24f, __instance.sizeButtonB * 0.5f * ButtonHitboxMultiplier);

        // 1. 维护已锁定手指（弹弓拉弓时不限半径，只要手指不抬起就可自由 360° 拖拽瞄准）
        float holdARadius = holdingSlingshot ? float.MaxValue : btnARadius * 2.6f;
        Vector2 posA = Vector2.Zero;
        bool touchingA = hasActionButtons && TryFindTouch(touches, ButtonATouchId, uiScale, out posA)
            && Vector2.Distance(posA, btnACenter) <= holdARadius;
        if (!touchingA)
        {
            ButtonATouchId = -1;
            ActiveADirection = -1;
            ButtonACurrentOffset = Vector2.Zero;
        }

        bool touchingB = hasActionButtons && TryFindTouch(touches, ButtonBTouchId, uiScale, out Vector2 posB)
            && Vector2.Distance(posB, btnBCenter) <= btnBRadius * 1.35f;
        if (!touchingB)
            ButtonBTouchId = -1;

        bool touchingJoy = TryFindTouch(touches, JoystickTouchId, uiScale, out Vector2 joyPos);
        if (!touchingJoy)
            JoystickTouchId = -1;

        // 2. 分配新触摸点
        for (int i = 0; i < touches.Count; i++)
        {
            TouchLocation t = touches[i];
            if (t.State != TouchLocationState.Pressed && t.State != TouchLocationState.Moved)
                continue;

            int id = t.Id;
            if (id == JoystickTouchId || id == ButtonATouchId || id == ButtonBTouchId || id == cursorToggleTouchId)
                continue;

            Vector2 pos = new(t.Position.X / uiScale, t.Position.Y / uiScale);

            if (hasActionButtons)
            {
                float dA = Vector2.Distance(pos, btnACenter);
                float dB = Vector2.Distance(pos, btnBCenter);
                bool inA = !touchingA && dA <= btnARadius;
                bool inB = !touchingB && dB <= btnBRadius;
                if (inA && (!inB || dA <= dB))
                {
                    ButtonATouchId = id;
                    ButtonAOrigin = pos;
                    posA = pos;
                    ActiveADirection = -1;
                    HasSlingshotAim = false;
                    SlingshotAimDir = Vector2.Zero;
                    ButtonACurrentOffset = Vector2.Zero;
                    touchingA = true;
                    continue;
                }
                if (inB)
                {
                    ButtonBTouchId = id;
                    touchingB = true;
                    continue;
                }
            }

            if (!touchingJoy && !PinchZoom.Instance.Pinching)
            {
                if (Vector2.Distance(pos, homeCenter) <= joyRadius * FixedPickupScale)
                {
                    if (!IsBlockedByHud(__instance, pos))
                    {
                        JoystickTouchId = id;
                        PendingFloatTouchId = -1;
                        touchingJoy = true;
                        joyPos = pos;
                        ActiveBaseCenter = floating ? ClampBaseCenter(__instance, pos, joyRadius) : homeCenter;
                        HasActiveBase = true;
                        continue;
                    }
                }
                else if (floating && IsInFloatingZone(__instance, pos))
                {
                    if (!isHybridTapMode)
                    {
                        if (t.State == TouchLocationState.Pressed)
                        {
                            JoystickTouchId = id;
                            PendingFloatTouchId = -1;
                            touchingJoy = true;
                            joyPos = pos;
                            ActiveBaseCenter = ClampBaseCenter(__instance, pos, joyRadius);
                            HasActiveBase = true;
                            continue;
                        }
                    }
                    else
                    {
                        if (t.State == TouchLocationState.Pressed && PendingFloatTouchId == -1)
                        {
                            PendingFloatTouchId = id;
                            PendingFloatStart = pos;
                        }
                        else if (id == PendingFloatTouchId && Vector2.Distance(pos, PendingFloatStart) >= HybridDragActivatePx)
                        {
                            JoystickTouchId = id;
                            PendingFloatTouchId = -1;
                            touchingJoy = true;
                            joyPos = pos;
                            ActiveBaseCenter = ClampBaseCenter(__instance, PendingFloatStart, joyRadius);
                            HasActiveBase = true;
                            continue;
                        }
                    }
                }
            }
        }

        if (PendingFloatTouchId != -1 && !TryFindTouch(touches, PendingFloatTouchId, uiScale, out _))
            PendingFloatTouchId = -1;

        // 3. 驱动左摇杆
        TouchingJoyField?.SetValue(__instance, touchingJoy);
        TouchingAField?.SetValue(__instance, touchingA);
        TouchingBField?.SetValue(__instance, touchingB);

        if (touchingJoy)
        {
            __instance.joystickHeld = true;
            ProcessJoystickMove(__instance, joyPos, joyRadius, isAttackOnly: false);
        }
        else
        {
            HasActiveBase = false;
            HasActiveDirection = false;
            if (__instance.joystickHeld)
            {
                __instance.joystickHeld = false;
                Game1.currentLocation.tapToMove.StopMoving();
            }
        }

        // 4. 虚拟鼠标光标模式开启时：左摇杆照常移动，空白区滑动推光标，A/B 键映射为光标左/右键
        if (VirtualCursorController.IsActive)
        {
            VirtualCursorController.UpdateTrackpadAndActions(
                touches,
                uiScale,
                JoystickTouchId,
                ButtonATouchId,
                ButtonBTouchId,
                cursorToggleTouchId,
                touchingA,
                touchingB);
            return false;
        }

        // 4. 计算右 A 摇杆推拉方向（弹弓：360° 无级旋转瞄准；其他工具/武器：4 向推拉选方向）
        if (touchingA)
        {
            __instance.mostRecentlyUsedControlType = ControlType.VIRTUAL_PAD;
            Vector2 deltaA = posA - ButtonAOrigin;
            float distA = deltaA.Length();
            float dirThreshold = Math.Max(16f, btnARadius * 0.28f);
            float visualMax = Math.Max(10f, __instance.sizeButtonA * 0.18f);
            ButtonACurrentOffset = distA > visualMax && distA > 0.001f ? deltaA * (visualMax / distA) : deltaA;

            if (holdingSlingshot)
            {
                if (distA >= dirThreshold)
                {
                    SlingshotAimDir = deltaA / distA;
                    SlingshotAimAngleRad = MathF.Atan2(deltaA.Y, deltaA.X);
                    HasSlingshotAim = true;
                }
                else
                {
                    // 拉回中心死区即标记取消发射
                    HasSlingshotAim = false;
                }
            }
            else if (distA >= dirThreshold)
            {
                ActiveADirection = MathF.Abs(deltaA.X) >= MathF.Abs(deltaA.Y)
                    ? (deltaA.X >= 0f ? 1 : 3)
                    : (deltaA.Y >= 0f ? 2 : 0);
            }
        }

        // 5. 驱动 A 键（智能上下文切工具 + 弹弓 360° 拉弓/松手发射 + 工具/近战连挥）与 B 键
        var tapToMove = Game1.currentLocation.tapToMove;
        bool currentlyUsingTool = Game1.player.usingTool.Value;
        long nowMs = Environment.TickCount64;
        if (WasUsingToolLastFrame && !currentlyUsingTool)
            ToolEndTickMs = nowMs;
        WasUsingToolLastFrame = currentlyUsingTool;

        // 兜底防卡死看门狗：若未在使用工具/拉弹弓/对话/剧情/吃东西/坐下却持续 CanMove=false 超过 400ms，自动解锁
        if (!currentlyUsingTool && !Game1.player.CanMove && !Game1.player.usingSlingshot
            && Game1.CurrentEvent == null && !Game1.player.isEating && !Game1.player.IsSitting()
            && !Game1.player.isEmoteAnimating && Game1.pauseTime <= 0f)
        {
            if (StuckCantMoveSinceMs == 0)
                StuckCantMoveSinceMs = nowMs;
            else if (nowMs - StuckCantMoveSinceMs >= 400)
            {
                Game1.player.completelyStopAnimatingOrDoingAction();
                Game1.player.forceCanMove();
                StuckCantMoveSinceMs = 0;
            }
        }
        else
        {
            StuckCantMoveSinceMs = 0;
        }

        if (Config.SmartContextTool)
            UpdateSmartToolPreview(Game1.player, force: touchingA && !__instance.buttonAHeld);
        else
        {
            SmartToolSlot = -1;
            SmartPreviewItem = Game1.player.CurrentItem;
        }

        int aimDir = ResolveOverrideAimDirection(Game1.player);
        if (touchingA && aimDir >= 0 && !currentlyUsingTool && Game1.player.CanMove)
        {
            Game1.player.faceDirection(aimDir);
            SetGrabTileMethod?.Invoke(__instance, null);
        }

        bool canAutoRepeatSwing = Game1.player.CanMove
            && (!touchingJoy || (nowMs - ToolEndTickMs >= KiteSwingCooldownMs))
            && (nowMs - LastAutoSwingTickMs >= 160);

        if (touchingA && !__instance.buttonAHeld)
        {
            if (Config.SmartContextTool && !currentlyUsingTool && Game1.player.CanMove)
                ApplySmartToolSwitch(Game1.player, forceProbe: true);

            __instance.buttonAHeld = true;
            LastAutoSwingTickMs = nowMs;
            SetGrabTileMethod?.Invoke(__instance, null);
            tapToMove.mobileKeyStates.SetUseTool(useTool: true);
        }
        else if (touchingA && __instance.buttonAHeld)
        {
            tapToMove.mobileKeyStates.useToolButtonPressed = false;
            tapToMove.mobileKeyStates.useToolButtonReleased = false;
            tapToMove.mobileKeyStates.useToolHeld = true;

            if (!holdingSlingshot && Game1.player.CanMove)
            {
                if (Config.SmartContextTool && !currentlyUsingTool && canAutoRepeatSwing)
                    ApplySmartToolSwitch(Game1.player, forceProbe: true);

                bool isAutoRepeatTool = Game1.player.CurrentTool != null
                    && !currentlyUsingTool
                    && (Game1.player.CurrentTool.UpgradeLevel == 0
                        || (Game1.player.CurrentTool is MeleeWeapon && !Game1.player.CurrentTool.isScythe()));

                if (isAutoRepeatTool && canAutoRepeatSwing)
                {
                    LastAutoSwingTickMs = nowMs;
                    SetGrabTileMethod?.Invoke(__instance, null);
                    tapToMove.mobileKeyStates.useToolButtonPressed = true;
                }
            }
        }
        else if (!touchingA && __instance.buttonAHeld)
        {
            __instance.buttonAHeld = false;
            tapToMove.mobileKeyStates.SetUseTool(useTool: false);
            // 弹弓松手释放后下一拍清空瞄准状态（先让 onRelease/PerformFire 读完 HasSlingshotAim）
            if (!Game1.player.usingSlingshot)
                HasSlingshotAim = false;
        }
        else if (!touchingA && !Game1.player.usingSlingshot)
        {
            HasSlingshotAim = false;
        }

        if (touchingB && !__instance.buttonBHeld)
        {
            __instance.buttonBHeld = true;
            tapToMove.mobileKeyStates.actionButtonPressed = true;
        }
        else
        {
            if (__instance.buttonBHeld)
                tapToMove.mobileKeyStates.actionButtonPressed = false;
            if (!touchingB && __instance.buttonBHeld)
                __instance.buttonBHeld = false;
        }

        return false;
    }

    private static void ProcessJoystickMove(VirtualJoypad joypad, Vector2 touchPos, float joyRadius, bool isAttackOnly)
    {
        Vector2 baseCenter = HasActiveBase ? ActiveBaseCenter : new Vector2(joypad.positionJoystick.X, joypad.positionJoystick.Y);
        float maxOffset = joyRadius * 0.68f;
        float deadzone = Math.Max(8f, joyRadius * DeadzoneRatio);

        Vector2 delta = touchPos - baseCenter;
        float dist = delta.Length();

        // 浮动模式拖远时底座柔和跟随，反向拉动零延迟
        if (Config.IsFloating && !isAttackOnly && dist > joyRadius)
        {
            Vector2 dir = delta / dist;
            Vector2 desiredBase = touchPos - dir * joyRadius;
            baseCenter = ClampBaseCenter(joypad, desiredBase, joyRadius);
            ActiveBaseCenter = baseCenter;
            delta = touchPos - baseCenter;
            dist = delta.Length();
        }

        Vector2 knobOffset = dist > maxOffset && dist > 0.001f ? delta * (maxOffset / dist) : delta;
        VisualKnobPos = baseCenter + knobOffset;
        HasVisualKnob = true;

        joypad.joystick.bounds.X = (int)MathF.Round(VisualKnobPos.X);
        joypad.joystick.bounds.Y = (int)MathF.Round(VisualKnobPos.Y);
        StartPosField?.SetValue(joypad, new Point((int)MathF.Round(baseCenter.X), (int)MathF.Round(baseCenter.Y)));
        TapPointField?.SetValue(joypad, new Point((int)MathF.Round(baseCenter.X), (int)MathF.Round(baseCenter.Y)));
        LastTapPointField?.SetValue(joypad, new Point((int)MathF.Round(touchPos.X), (int)MathF.Round(touchPos.Y)));

        if (dist >= deadzone)
        {
            float angleRad = MathF.Atan2(delta.Y, delta.X);
            CurrentAngleRad = angleRad;
            HasActiveDirection = true;
            AngleField?.SetValue(joypad, (double)MathF.Atan2(-delta.Y, -delta.X));
            joypad.mostRecentlyUsedControlType = ControlType.VIRTUAL_PAD;

            float angleDeg = angleRad * (180f / MathF.PI);

            if (!(Game1.currentMinigame is TargetGame) && joypad.justUsedSlingshot)
            {
                Game1.currentLocation?.tapToMove?.StopMoving();
                return;
            }

            if (isAttackOnly)
                Game1.currentLocation?.tapToMove?.OnButtonAHeld(angleDeg);
            else
                Game1.currentLocation?.tapToMove?.MoveJoystickHeld(angleDeg);
        }
        else
        {
            HasActiveDirection = false;
            if (!isAttackOnly)
            {
                Game1.currentLocation?.tapToMove?.StopMoving();
                Game1.player?.Halt();
            }
        }
    }

    private static bool Prefix_UpdateJoystick(VirtualJoypad __instance)
    {
        if (__instance.joystickHeld)
        {
            IdleVisibility = 1f;
            return false;
        }

        Vector2 homeCenter = new(__instance.positionJoystick.X, __instance.positionJoystick.Y);
        if (!HasVisualKnob)
            VisualKnobPos = homeCenter;

        Vector2 diff = homeCenter - VisualKnobPos;
        if (diff.LengthSquared() < 2.25f)
            VisualKnobPos = homeCenter;
        else
            VisualKnobPos += diff * 0.38f;

        __instance.joystick.bounds.X = (int)MathF.Round(VisualKnobPos.X);
        __instance.joystick.bounds.Y = (int)MathF.Round(VisualKnobPos.Y);
        StartPosField?.SetValue(__instance, new Point((int)homeCenter.X, (int)homeCenter.Y));
        LastTapPointField?.SetValue(__instance, new Point(__instance.joystick.bounds.X, __instance.joystick.bounds.Y));

        float targetIdle = Config.IsFloating && Config.HideIdleFloating ? 0f : (Config.IsFloating ? 0.55f : 1f);
        IdleVisibility = MathHelper.Lerp(IdleVisibility, targetIdle, 0.2f);
        if (MathF.Abs(IdleVisibility - targetIdle) < 0.01f)
            IdleVisibility = targetIdle;

        return false;
    }

    // -------------------------------------------------------------------------
    // 渲染与程序化抗锯齿贴图
    // -------------------------------------------------------------------------

    private static bool Prefix_DrawJoystickAndButtons(VirtualJoypad __instance, SpriteBatch b)
    {
        if (Game1.options == null)
            return true;

        int mode = Game1.options.weaponControl;
        if (!__instance.adjustmentMode && (mode == 2 || mode == 3))
            return true;

        if (!__instance.showJoystick && !__instance.adjustmentMode)
        {
            FadeAlphaField?.SetValue(__instance, 0f);
            return false;
        }

        EnsureTextures(b.GraphicsDevice);
        if (BaseRingTex == null || KnobTex == null || ActionBtnTex == null || DirectionArcTex == null)
            return true;

        UpdateButtonSizesMethod?.Invoke(__instance, null);
        TryUpgradeVanillaDefaultsOnce(__instance);

        float fade = FadeAlphaField is not null ? (float)(FadeAlphaField.GetValue(__instance) ?? 1f) : 1f;
        if (fade < 1f)
        {
            fade = MathF.Min(fade + 0.12f, 1f);
            FadeAlphaField?.SetValue(__instance, fade);
        }

        float opacity = BaseOpacity * fade;
        bool inAdjust = __instance.adjustmentMode;

        // 1. 绘制左摇杆
        float joyAlphaFactor = inAdjust ? 1f : (__instance.joystickHeld ? 1.15f : IdleVisibility);
        float joyAlpha = Math.Clamp(opacity * joyAlphaFactor, 0f, 0.98f);

        if (joyAlpha > 0.01f)
        {
            Vector2 baseCenter = inAdjust
                ? new Vector2(__instance.joystick.bounds.X, __instance.joystick.bounds.Y)
                : (HasActiveBase ? ActiveBaseCenter : new Vector2(__instance.positionJoystick.X, __instance.positionJoystick.Y));

            Vector2 knobCenter = inAdjust
                ? baseCenter
                : (HasVisualKnob ? VisualKnobPos : baseCenter);

            float outerDiameter = Math.Max(72f, __instance.sizeJoystick);
            float baseScale = outerDiameter / TextureSize;
            Vector2 texOrigin = new(TextureSize * 0.5f, TextureSize * 0.5f);

            Texture2D activeBaseTex = Config.IsDPad && DPadBaseTex != null ? DPadBaseTex : BaseRingTex;
            b.Draw(activeBaseTex, baseCenter, null, Color.White * joyAlpha, 0f, texOrigin, baseScale, SpriteEffects.None, 0.001f);

            if (!inAdjust && __instance.joystickHeld && HasActiveDirection)
            {
                b.Draw(
                    DirectionArcTex,
                    baseCenter,
                    null,
                    new Color(255, 224, 130) * Math.Clamp(joyAlpha * 1.18f, 0f, 1f),
                    CurrentAngleRad,
                    texOrigin,
                    baseScale,
                    SpriteEffects.None,
                    0.0011f);
            }

            if (!Config.IsDPad)
            {
                float knobDiameter = outerDiameter * (__instance.joystickHeld && !inAdjust ? 0.48f : 0.44f);
                float knobScale = knobDiameter / TextureSize;
                Color knobTint = __instance.joystickHeld && !inAdjust ? new Color(255, 248, 225) : Color.White;
                b.Draw(KnobTex, knobCenter, null, knobTint * Math.Clamp(joyAlpha * 1.1f, 0f, 1f), 0f, texOrigin, knobScale, SpriteEffects.None, 0.0012f);
            }
            else if (!inAdjust && __instance.joystickHeld)
            {
                float dotScale = (outerDiameter * 0.26f) / TextureSize;
                b.Draw(KnobTex, knobCenter, null, new Color(255, 236, 170) * Math.Clamp(joyAlpha * 1.05f, 0f, 1f), 0f, texOrigin, dotScale, SpriteEffects.None, 0.0012f);
            }
        }

        // 2. 绘制右 A 摇杆与 B 交互键
        bool showAB = inAdjust
            || mode is 4 or 8
            || ((mode is 5 or 6) && Game1.player?.CurrentTool is MeleeWeapon or Slingshot && !Game1.player.CurrentTool.isScythe());

        if (showAB)
        {
            Item? aIconItem = !inAdjust
                ? (Config.SmartContextTool ? (SmartPreviewItem ?? Game1.player?.CurrentItem) : Game1.player?.CurrentItem)
                : null;

            bool hasAimArc = false;
            float aimArcRad = 0f;
            if (!inAdjust && __instance.ButtonAPressed)
            {
                if (Game1.player?.CurrentTool is Slingshot && HasSlingshotAim)
                {
                    hasAimArc = true;
                    aimArcRad = SlingshotAimAngleRad; // 360° 连续角度高亮弧
                }
                else if (ActiveADirection >= 0)
                {
                    hasAimArc = true;
                    aimArcRad = ActiveADirection switch
                    {
                        0 => -MathF.PI * 0.5f,
                        1 => 0f,
                        2 => MathF.PI * 0.5f,
                        _ => MathF.PI
                    };
                }
            }

            bool cursorOn = VirtualCursorController.IsActive && !inAdjust;
            DrawActionButton(
                b,
                new Vector2(__instance.buttonA.bounds.X, __instance.buttonA.bounds.Y),
                Math.Max(48f, __instance.sizeButtonA),
                cursorOn ? "L" : "A",
                __instance.ButtonAPressed && !inAdjust,
                opacity,
                cursorOn ? new Color(255, 224, 128) : new Color(255, 214, 128),
                useAimRing: !cursorOn,
                !cursorOn && hasAimArc,
                aimArcRad,
                !cursorOn && !inAdjust && __instance.ButtonAPressed ? ButtonACurrentOffset : Vector2.Zero,
                cursorOn ? null : aIconItem);

            DrawActionButton(
                b,
                new Vector2(__instance.buttonB.bounds.X, __instance.buttonB.bounds.Y),
                Math.Max(48f, __instance.sizeButtonB),
                cursorOn ? "R" : "B",
                __instance.ButtonBPressed && !inAdjust,
                opacity,
                new Color(148, 224, 255),
                useAimRing: false,
                false,
                0f,
                Vector2.Zero,
                null);

            if (!inAdjust && Config.EnableVirtualCursor)
            {
                VirtualCursorController.DrawToggleButton(b, __instance, ActionBtnTex, opacity, enabled: true);
                VirtualCursorController.DrawCursorWithBatch(b);
            }
        }

        return false;
    }

    private static void DrawActionButton(
        SpriteBatch b,
        Vector2 center,
        float diameter,
        string label,
        bool pressed,
        float baseOpacity,
        Color accentColor,
        bool useAimRing,
        bool hasAimArc,
        float aimArcRad,
        Vector2 labelOffset,
        Item? iconItem)
    {
        Texture2D? btnTex = useAimRing && AimBtnTex != null ? AimBtnTex : ActionBtnTex;
        if (btnTex == null)
            return;

        float pressScale = pressed ? 0.92f : 1.0f;
        float alpha = Math.Clamp(baseOpacity * (pressed ? 1.25f : 0.95f), 0f, 0.98f);
        float scale = (diameter * pressScale) / TextureSize;
        Vector2 origin = new(TextureSize * 0.5f, TextureSize * 0.5f);

        Color tint = pressed ? accentColor : Color.Lerp(Color.White, accentColor, 0.35f);
        b.Draw(btnTex, center, null, tint * alpha, 0f, origin, scale, SpriteEffects.None, 0.001f);

        if (hasAimArc && DirectionArcTex != null)
        {
            float arcScale = (diameter * 1.12f) / TextureSize;
            b.Draw(
                DirectionArcTex,
                center,
                null,
                new Color(255, 224, 130) * Math.Clamp(alpha * 1.2f, 0f, 1f),
                aimArcRad,
                origin,
                arcScale,
                SpriteEffects.None,
                0.0011f);
        }

        if (iconItem != null)
        {
            float iconScale = Math.Clamp((diameter * 0.52f) / 64f, 0.55f, 1.55f) * pressScale;
            Vector2 drawPos = center + labelOffset - new Vector2(32f, 32f);
            float iconAlpha = Math.Clamp(alpha * 1.25f, 0.55f, 1f);
            iconItem.drawInMenu(b, drawPos, iconScale, iconAlpha, 0.0012f, StackDrawType.Hide, Color.White, drawShadow: false);
            return;
        }

        SpriteFont? font = Game1.smallFont ?? Game1.dialogueFont;
        if (font != null)
        {
            Vector2 textSize = font.MeasureString(label);
            float fontScale = Math.Clamp((diameter * 0.42f) / Math.Max(1f, textSize.Y), 0.7f, 2.2f) * pressScale;
            Vector2 textOrigin = textSize * 0.5f;
            float textAlpha = Math.Clamp(alpha * 1.15f, 0f, 1f);
            Vector2 textPos = center + labelOffset;

            b.DrawString(font, label, textPos + new Vector2(2f, 2f), Color.Black * (textAlpha * 0.65f), 0f, textOrigin, fontScale, SpriteEffects.None, 0.0011f);
            b.DrawString(font, label, textPos, Color.White * textAlpha, 0f, textOrigin, fontScale, SpriteEffects.None, 0.0012f);
        }
    }

    private static void ReleaseAllControls(VirtualJoypad joypad)
    {
        ClearTouchLocks();
        TouchingJoyField?.SetValue(joypad, false);
        TouchingAField?.SetValue(joypad, false);
        TouchingBField?.SetValue(joypad, false);

        if (joypad.joystickHeld)
        {
            joypad.joystickHeld = false;
            Game1.currentLocation?.tapToMove?.StopMoving();
        }
        if (joypad.buttonAHeld)
        {
            joypad.buttonAHeld = false;
            Game1.currentLocation?.tapToMove?.mobileKeyStates?.SetUseTool(useTool: false);
        }
        if (joypad.buttonBHeld)
        {
            joypad.buttonBHeld = false;
            if (Game1.currentLocation?.tapToMove?.mobileKeyStates is { } keys)
                keys.actionButtonPressed = false;
        }
    }

    private static bool TryFindTouch(TouchCollection touches, int id, float uiScale, out Vector2 uiPos)
    {
        if (id != -1)
        {
            for (int i = 0; i < touches.Count; i++)
            {
                TouchLocation t = touches[i];
                if (t.Id == id && (t.State == TouchLocationState.Pressed || t.State == TouchLocationState.Moved))
                {
                    uiPos = new Vector2(t.Position.X / uiScale, t.Position.Y / uiScale);
                    return true;
                }
            }
        }
        uiPos = Vector2.Zero;
        return false;
    }

    private static bool IsInFloatingZone(VirtualJoypad joypad, Vector2 pos)
    {
        float w = joypad.screenWidth;
        float h = joypad.screenHeight;
        if (pos.X < 0f || pos.X > w * 0.46f || pos.Y < h * 0.14f || pos.Y > h)
            return false;

        return !IsBlockedByHud(joypad, pos);
    }

    private static bool IsBlockedByHud(VirtualJoypad joypad, Vector2 pos)
    {
        int x = (int)pos.X;
        int y = (int)pos.Y;

        if (Game1.options?.showToggleJoypadButton == true && joypad.buttonToggleJoypad?.containsPoint(x, y) == true)
            return true;

        if (StardewValley.Menus.Toolbar.visible && StardewValley.Menus.Toolbar.Instance != null && StardewValley.Menus.Toolbar.Instance.isWithinBounds(x, y))
            return true;

        if (Game1.onScreenMenus is { } menus)
        {
            int maxHudW = (int)(Game1.uiViewport.Width * 0.7f);
            int maxHudH = (int)(Game1.uiViewport.Height * 0.7f);
            for (int i = 0; i < menus.Count; i++)
            {
                IClickableMenu? menu = menus[i];
                if (menu == null || ReferenceEquals(menu, joypad) || menu.width <= 0 || menu.height <= 0)
                    continue;
                if (menu.width >= maxHudW || menu.height >= maxHudH)
                    continue;
                if (menu.isWithinBounds(x, y))
                    return true;
            }
        }

        return false;
    }

    private static Vector2 ClampBaseCenter(VirtualJoypad joypad, Vector2 center, float joyRadius)
    {
        float minX = Math.Max(joyRadius * 0.65f, Game1.xEdge + joyRadius * 0.55f);
        float maxX = Math.Max(minX, joypad.screenWidth * 0.45f);
        float minY = Math.Max(joyRadius * 0.65f, joypad.screenHeight * 0.22f);
        float maxY = Math.Max(minY, joypad.screenHeight - joyRadius * 0.65f);
        return new Vector2(Math.Clamp(center.X, minX, maxX), Math.Clamp(center.Y, minY, maxY));
    }

    private static void EnsureTextures(GraphicsDevice? device)
    {
        if (device == null || device.IsDisposed)
            return;

        if (ReferenceEquals(CachedDevice, device) && BaseRingTex is { IsDisposed: false })
            return;

        BaseRingTex?.Dispose();
        DPadBaseTex?.Dispose();
        KnobTex?.Dispose();
        ActionBtnTex?.Dispose();
        AimBtnTex?.Dispose();
        DirectionArcTex?.Dispose();

        CachedDevice = device;
        BaseRingTex = CreateBaseRingTexture(device, TextureSize);
        DPadBaseTex = CreateDPadTexture(device, TextureSize);
        KnobTex = CreateKnobTexture(device, TextureSize);
        ActionBtnTex = CreateActionButtonTexture(device, TextureSize);
        AimBtnTex = CreateAimButtonTexture(device, TextureSize);
        DirectionArcTex = CreateDirectionArcTexture(device, TextureSize);
    }

    private static Texture2D CreateBaseRingTexture(GraphicsDevice device, int size)
    {
        var tex = new Texture2D(device, size, size);
        var data = new Color[size * size];
        float c = (size - 1) * 0.5f;
        float maxR = size * 0.47f;
        float ringOuter = maxR;
        float ringInner = maxR * 0.87f;
        float innerGuideOuter = maxR * 0.34f;
        float innerGuideInner = maxR * 0.30f;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x - c;
                float dy = y - c;
                float r = Hypot(dx, dy);
                if (r > ringOuter + 2f)
                    continue;

                float discAlpha = SmoothStep(ringOuter + 1.5f, ringOuter - 1.0f, r) * 0.36f;
                Vector4 col = new(0.08f, 0.09f, 0.11f, discAlpha);

                float ringAlpha = SmoothStep(ringOuter + 1.2f, ringOuter - 1.0f, r)
                                * SmoothStep(ringInner - 1.2f, ringInner + 1.0f, r) * 0.88f;
                col = BlendOver(col, new Vector4(0.96f, 0.94f, 0.89f, ringAlpha));

                float guideAlpha = SmoothStep(innerGuideOuter + 1.0f, innerGuideOuter - 0.8f, r)
                                 * SmoothStep(innerGuideInner - 1.0f, innerGuideInner + 0.8f, r) * 0.24f;
                col = BlendOver(col, new Vector4(1f, 1f, 1f, guideAlpha));

                float tickDist = maxR * 0.72f;
                float tickR = size * 0.028f;
                float dTick = MathF.Min(
                    MathF.Min(Hypot(dx - tickDist, dy), Hypot(dx + tickDist, dy)),
                    MathF.Min(Hypot(dx, dy - tickDist), Hypot(dx, dy + tickDist)));
                float tickAlpha = SmoothStep(tickR + 1.0f, tickR - 0.8f, dTick) * 0.65f;
                col = BlendOver(col, new Vector4(0.98f, 0.95f, 0.86f, tickAlpha));

                data[y * size + x] = Premultiply(col);
            }
        }

        tex.SetData(data);
        return tex;
    }

    private static Texture2D CreateDPadTexture(GraphicsDevice device, int size)
    {
        var tex = new Texture2D(device, size, size);
        var data = new Color[size * size];
        float c = (size - 1) * 0.5f;
        float maxR = size * 0.47f;
        float armHalfLen = maxR * 0.86f;
        float armHalfWidth = maxR * 0.29f;
        float cornerR = maxR * 0.09f;
        float diagDist = maxR * 0.66f;
        float diagDotR = size * 0.025f;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x - c;
                float dy = y - c;
                float r = Hypot(dx, dy);
                if (r > maxR + 2f)
                    continue;

                float bgAlpha = SmoothStep(maxR + 1.2f, maxR - 1.0f, r) * 0.28f;
                Vector4 col = new(0.08f, 0.09f, 0.11f, bgAlpha);

                float outerRing = SmoothStep(maxR + 1.0f, maxR - 0.8f, r)
                                * SmoothStep(maxR - 4.5f, maxR - 2.5f, r) * 0.45f;
                col = BlendOver(col, new Vector4(0.95f, 0.93f, 0.88f, outerRing));

                float adx = MathF.Abs(dx) - diagDist * 0.7071f;
                float ady = MathF.Abs(dy) - diagDist * 0.7071f;
                float diagAlpha = SmoothStep(diagDotR + 1.0f, diagDotR - 0.8f, Hypot(adx, ady)) * 0.55f;
                col = BlendOver(col, new Vector4(0.98f, 0.95f, 0.86f, diagAlpha));

                float dCross = MathF.Min(
                    RoundedBoxSdf(dx, dy, armHalfLen, armHalfWidth, cornerR),
                    RoundedBoxSdf(dx, dy, armHalfWidth, armHalfLen, cornerR));

                if (dCross <= 2.5f)
                {
                    float fill = SmoothStep(1.2f, -1.0f, dCross);
                    float light = Math.Clamp(1.0f - (dx * 0.25f + dy * 0.35f) / (maxR * 2.4f), 0.80f, 1.08f);
                    Vector4 crossBody = new(
                        Math.Clamp(0.88f * light, 0f, 1f),
                        Math.Clamp(0.86f * light, 0f, 1f),
                        Math.Clamp(0.82f * light, 0f, 1f),
                        fill * 0.86f);
                    col = BlendOver(col, crossBody);

                    float border = SmoothStep(1.2f, -0.5f, dCross) * SmoothStep(-4.5f, -2.0f, dCross) * 0.60f;
                    col = BlendOver(col, new Vector4(1f, 1f, 1f, border));

                    float centerDimple = SmoothStep(maxR * 0.20f, maxR * 0.04f, r) * fill * 0.22f;
                    col = BlendOver(col, new Vector4(0.10f, 0.11f, 0.14f, centerDimple));
                }

                data[y * size + x] = Premultiply(col);
            }
        }

        tex.SetData(data);
        return tex;
    }

    private static float RoundedBoxSdf(float x, float y, float halfW, float halfH, float r)
    {
        float qx = MathF.Abs(x) - (halfW - r);
        float qy = MathF.Abs(y) - (halfH - r);
        return Hypot(MathF.Max(qx, 0f), MathF.Max(qy, 0f)) + MathF.Min(MathF.Max(qx, qy), 0f) - r;
    }

    private static Texture2D CreateKnobTexture(GraphicsDevice device, int size)
    {
        var tex = new Texture2D(device, size, size);
        var data = new Color[size * size];
        float c = (size - 1) * 0.5f;
        float maxR = size * 0.45f;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x - c;
                float dy = y - c;
                float r = Hypot(dx, dy);
                if (r > maxR + 5f)
                    continue;

                float shadowAlpha = SmoothStep(maxR + 4.5f, maxR - 2f, Hypot(dx, dy - 3f)) * 0.40f;
                Vector4 col = new(0f, 0f, 0f, shadowAlpha);

                float bodyAlpha = SmoothStep(maxR + 1.0f, maxR - 1.0f, r);
                if (bodyAlpha > 0f)
                {
                    float light = Math.Clamp(1.0f - (dx * 0.35f + dy * 0.45f) / (maxR * 2.2f), 0.78f, 1.06f);
                    Vector4 body = new(
                        Math.Clamp(0.94f * light, 0f, 1f),
                        Math.Clamp(0.92f * light, 0f, 1f),
                        Math.Clamp(0.88f * light, 0f, 1f),
                        bodyAlpha * 0.94f);
                    col = BlendOver(col, body);

                    float rimAlpha = SmoothStep(maxR - 1f, maxR - 3f, r) * SmoothStep(maxR - 8f, maxR - 5f, r) * 0.45f;
                    col = BlendOver(col, new Vector4(1f, 1f, 1f, rimAlpha));
                }

                data[y * size + x] = Premultiply(col);
            }
        }

        tex.SetData(data);
        return tex;
    }

    private static Texture2D CreateActionButtonTexture(GraphicsDevice device, int size)
    {
        var tex = new Texture2D(device, size, size);
        var data = new Color[size * size];
        float c = (size - 1) * 0.5f;
        float maxR = size * 0.46f;
        float ringInner = maxR * 0.85f;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x - c;
                float dy = y - c;
                float r = Hypot(dx, dy);
                if (r > maxR + 2f)
                    continue;

                float fillAlpha = SmoothStep(maxR + 1.2f, maxR - 1.0f, r) * 0.46f;
                Vector4 col = new(0.10f, 0.11f, 0.14f, fillAlpha);

                float ringAlpha = SmoothStep(maxR + 1.2f, maxR - 1.0f, r)
                                * SmoothStep(ringInner - 1.2f, ringInner + 1.0f, r) * 0.92f;
                col = BlendOver(col, new Vector4(1f, 1f, 1f, ringAlpha));

                data[y * size + x] = Premultiply(col);
            }
        }

        tex.SetData(data);
        return tex;
    }

    private static Texture2D CreateAimButtonTexture(GraphicsDevice device, int size)
    {
        var tex = new Texture2D(device, size, size);
        var data = new Color[size * size];
        float c = (size - 1) * 0.5f;
        float maxR = size * 0.47f;
        float outerInner = maxR * 0.87f;
        float innerOuter = maxR * 0.72f;
        float innerInner = maxR * 0.66f;
        float tickHalfW = size * 0.018f;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x - c;
                float dy = y - c;
                float r = Hypot(dx, dy);
                if (r > maxR + 2f)
                    continue;

                float fillAlpha = SmoothStep(maxR + 1.2f, maxR - 1.0f, r) * 0.44f;
                Vector4 col = new(0.10f, 0.11f, 0.14f, fillAlpha);

                float outerRing = SmoothStep(maxR + 1.2f, maxR - 1.0f, r)
                                * SmoothStep(outerInner - 1.2f, outerInner + 1.0f, r) * 0.90f;
                col = BlendOver(col, new Vector4(1f, 1f, 1f, outerRing));

                float innerRing = SmoothStep(innerOuter + 1.0f, innerOuter - 0.8f, r)
                                * SmoothStep(innerInner - 1.0f, innerInner + 0.8f, r) * 0.48f;
                col = BlendOver(col, new Vector4(1f, 1f, 1f, innerRing));

                bool onAxisX = MathF.Abs(dy) <= tickHalfW + 1.2f && MathF.Abs(dx) >= innerInner - 3f && MathF.Abs(dx) <= maxR - 1f;
                bool onAxisY = MathF.Abs(dx) <= tickHalfW + 1.2f && MathF.Abs(dy) >= innerInner - 3f && MathF.Abs(dy) <= maxR - 1f;
                if (onAxisX || onAxisY)
                {
                    float perp = onAxisX ? MathF.Abs(dy) : MathF.Abs(dx);
                    float tickAlpha = SmoothStep(tickHalfW + 1.0f, tickHalfW - 0.8f, perp) * 0.85f;
                    col = BlendOver(col, new Vector4(1f, 1f, 1f, tickAlpha));
                }

                data[y * size + x] = Premultiply(col);
            }
        }

        tex.SetData(data);
        return tex;
    }

    private static Texture2D CreateDirectionArcTexture(GraphicsDevice device, int size)
    {
        var tex = new Texture2D(device, size, size);
        var data = new Color[size * size];
        float c = (size - 1) * 0.5f;
        float maxR = size * 0.47f;
        float outerR = maxR + 1.5f;
        float innerR = maxR * 0.81f;
        const float halfArcRad = 0.48f;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = x - c;
                float dy = y - c;
                float r = Hypot(dx, dy);
                if (r < innerR - 2f || r > outerR + 2f)
                    continue;

                float angle = MathF.Abs(MathF.Atan2(dy, dx));
                if (angle > halfArcRad + 0.12f)
                    continue;

                float radial = SmoothStep(outerR + 1.2f, outerR - 1.0f, r)
                             * SmoothStep(innerR - 1.2f, innerR + 1.0f, r);
                float angular = SmoothStep(halfArcRad + 0.10f, halfArcRad - 0.16f, angle);
                float alpha = radial * angular * 0.95f;
                if (alpha > 0.001f)
                    data[y * size + x] = Premultiply(new Vector4(1f, 1f, 1f, alpha));
            }
        }

        tex.SetData(data);
        return tex;
    }

    private static float Hypot(float x, float y) => MathF.Sqrt(x * x + y * y);

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static Vector4 BlendOver(Vector4 dst, Vector4 src)
    {
        float outA = src.W + dst.W * (1f - src.W);
        if (outA <= 0.0001f)
            return Vector4.Zero;
        float invA = 1f / outA;
        return new Vector4(
            (src.X * src.W + dst.X * dst.W * (1f - src.W)) * invA,
            (src.Y * src.W + dst.Y * dst.W * (1f - src.W)) * invA,
            (src.Z * src.W + dst.Z * dst.W * (1f - src.W)) * invA,
            outA);
    }

    private static Color Premultiply(Vector4 rgba)
    {
        float a = Math.Clamp(rgba.W, 0f, 1f);
        return new Color(
            Math.Clamp(rgba.X * a, 0f, 1f),
            Math.Clamp(rgba.Y * a, 0f, 1f),
            Math.Clamp(rgba.Z * a, 0f, 1f),
            a);
    }

    private sealed class JoypadConfig
    {
        public string JoypadMode { get; set; } = "Floating";
        public string VisualStyle { get; set; } = "Disc";
        public bool SmartContextTool { get; set; } = true;
        public bool HideIdleFloating { get; set; } = false;
        public bool EnableVirtualCursor { get; set; } = true;

        public bool IsFloating => !string.Equals(JoypadMode, "Fixed", StringComparison.OrdinalIgnoreCase);
        public bool IsDPad => string.Equals(VisualStyle, "DPad", StringComparison.OrdinalIgnoreCase);

        public void Normalize()
        {
            JoypadMode = string.Equals(JoypadMode, "Fixed", StringComparison.OrdinalIgnoreCase) ? "Fixed" : "Floating";
            VisualStyle = string.Equals(VisualStyle, "DPad", StringComparison.OrdinalIgnoreCase) ? "DPad" : "Disc";
        }
    }
}
