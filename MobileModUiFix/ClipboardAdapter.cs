using Android.App;
using Android.Content;
using Android.OS;
using HarmonyLib;
using SDWModFixes.Shared;
using StardewModdingAPI;
using StardewValley;

namespace SDWModFixes;

/// <summary>
/// Bridges Stardew Valley's no-op Android <see cref="DesktopClipboard"/> methods to Android's system
/// <see cref="ClipboardManager"/> so PC mods (e.g. Happy Home Designer blueprint copy/paste) work natively.
/// </summary>
internal static class ClipboardAdapter
{
    private const int MainThreadTimeoutMs = 500;
    private static IMonitor Monitor = null!;

    internal static bool ApplyPatches(Harmony harmony, IMonitor monitor)
    {
        Monitor = monitor;
        var patch = new MobilePatch(harmony, monitor, typeof(ClipboardAdapter));
        bool setPatched = patch.Apply(
            AccessTools.DeclaredMethod(typeof(DesktopClipboard), nameof(DesktopClipboard.SetText), [typeof(string)]),
            prefix: nameof(Prefix_SetText));
        bool getPatched = patch.Apply(
            AccessTools.DeclaredMethod(typeof(DesktopClipboard), nameof(DesktopClipboard.GetText), [typeof(string).MakeByRefType()]),
            prefix: nameof(Prefix_GetText));
        return setPatched && getPatched;
    }

    private static bool Prefix_SetText(string text, ref bool __result)
    {
        if (text is null)
        {
            __result = false;
            return false;
        }

        __result = RunOnMainLooper(() =>
        {
            if (Application.Context?.GetSystemService(Android.Content.Context.ClipboardService) is not ClipboardManager clipboard)
                return false;
            ClipData? clip = ClipData.NewPlainText("StardewValley", text);
            if (clip is null)
                return false;
            clipboard.PrimaryClip = clip;
            return true;
        });
        return false;
    }

    private static bool Prefix_GetText(ref string output, ref bool __result)
    {
        string? text = RunOnMainLooper(() =>
        {
            if (Application.Context?.GetSystemService(Android.Content.Context.ClipboardService) is not ClipboardManager clipboard
                || !clipboard.HasPrimaryClip
                || clipboard.PrimaryClip is not { ItemCount: > 0 } clip)
                return null;
            return clip.GetItemAt(0)?.CoerceToText(Application.Context);
        });

        if (text is not null)
        {
            output = text;
            __result = true;
        }
        else
        {
            __result = false;
        }
        return false;
    }

    private static T? RunOnMainLooper<T>(Func<T?> action)
    {
        try
        {
            Looper? mainLooper = Looper.MainLooper;
            if (mainLooper is null || Looper.MyLooper() == mainLooper)
                return action();

            T? result = default;
            Exception? error = null;
            using var done = new ManualResetEventSlim(false);
            var handler = new Handler(mainLooper);
            if (!handler.Post(() =>
            {
                try
                {
                    result = action();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                finally
                {
                    done.Set();
                }
            }))
            {
                return default;
            }

            if (!done.Wait(MainThreadTimeoutMs))
                return default;

            if (error is not null)
                Monitor.LogOnce($"[MobileModUiFix] Android clipboard error: {error.Message}", LogLevel.Warn);

            return result;
        }
        catch (Exception ex)
        {
            Monitor.LogOnce($"[MobileModUiFix] Android clipboard error: {ex.Message}", LogLevel.Warn);
            return default;
        }
    }
}
