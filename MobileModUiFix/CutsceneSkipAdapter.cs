using HarmonyLib;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using SDWModFixes.Shared;
using StardewModdingAPI;
using StardewValley;

namespace SDWModFixes;

internal static class CutsceneSkipAdapter
{
    private const float Scale = 6f;
    private const int Width = 132;
    private const int Height = 90;
    private static readonly Rectangle Source = new(205, 406, 22, 15);
    private static IMonitor Monitor = null!;

    internal static bool ApplyPatches(Harmony harmony, IMonitor monitor)
    {
        Monitor = monitor;
        var patch = new MobilePatch(harmony, monitor, typeof(CutsceneSkipAdapter));
        var bounds = AccessTools.DeclaredMethod(typeof(Event), "skipBounds", Type.EmptyTypes);
        if (bounds is null || !patch.Apply(bounds, postfix: nameof(Postfix_SkipBounds)))
            return false;

        if (patch.Apply(AccessTools.DeclaredMethod(typeof(Event), nameof(Event.drawAfterMap), [typeof(SpriteBatch)]),
                prefix: nameof(Prefix_DrawAfterMap), finalizer: nameof(Finalizer_DrawAfterMap)))
            return true;

        harmony.Unpatch(bounds, HarmonyPatchType.Postfix, harmony.Id);
        return false;
    }

    private static Rectangle ComputeSkipBounds()
    {
        int marginRight = Math.Max(Game1.xEdge, 16);
        int x = Math.Max(8, Game1.viewport.Width - Width - marginRight);
        return new Rectangle(x, 16, Width, Height);
    }

    private static void Postfix_SkipBounds(ref Rectangle __result) => __result = ComputeSkipBounds();

    private static void Prefix_DrawAfterMap(Event __instance, out bool __state)
    {
        __state = __instance.skippable && !Game1.options.SnappyMenus && !Game1.game1.takingMapScreenshot;
        if (__state)
            __instance.skippable = false;
    }

    private static void Finalizer_DrawAfterMap(Event __instance, SpriteBatch __0, bool __state, Exception? __exception)
    {
        if (!__state)
            return;

        __instance.skippable = true;
        if (__exception is not null || __0 is null || Game1.mouseCursors is not { } texture)
            return;

        Point position = ComputeSkipBounds().Location;
        try
        {
            __0.Draw(texture, new Vector2(position.X, position.Y), Source, Color.White, 0f, Vector2.Zero, Scale, SpriteEffects.None, 0.92f);
        }
        catch (Exception ex)
        {
            Monitor.LogOnce($"[MobileModUiFix] Couldn't draw the cutscene skip button: {ex.Message}", LogLevel.Warn);
        }
    }
}
