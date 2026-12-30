using System.Reflection;
using HarmonyLib;
using StardewModdingAPI;

namespace SDWModFixes.Shared;

internal sealed class MobilePatch(Harmony harmony, IMonitor monitor, Type patchType)
{
    public bool Apply(MethodBase? target, string? prefix = null, string? postfix = null, string? finalizer = null, string? transpiler = null)
    {
        if (target is null)
        {
            monitor.Log($"[{patchType.Name}] Missing patch target for {prefix ?? postfix ?? finalizer ?? transpiler}.", LogLevel.Debug);
            return false;
        }

        try
        {
            // MonoMod can't emit methods with exception filters or ref struct locals/parameters on Android ARM64.
            MethodBody? body = target.GetMethodBody();
            if (body?.ExceptionHandlingClauses.Any(clause => (clause.Flags & ExceptionHandlingClauseOptions.Filter) != 0) == true)
            {
                monitor.Log($"[{patchType.Name}] Skipped {target.DeclaringType?.FullName}.{target.Name} because it has an exception filter.", LogLevel.Debug);
                return false;
            }
            if (HasByRefLike(target, body))
            {
                monitor.Log($"[{patchType.Name}] Skipped {target.DeclaringType?.FullName}.{target.Name} because it uses a ref struct (Mono ARM64 JIT hazard).", LogLevel.Debug);
                return false;
            }

            harmony.Patch(target,
                prefix: prefix is null ? null : new HarmonyMethod(patchType, prefix),
                postfix: postfix is null ? null : new HarmonyMethod(patchType, postfix),
                transpiler: transpiler is null ? null : new HarmonyMethod(patchType, transpiler),
                finalizer: finalizer is null ? null : new HarmonyMethod(patchType, finalizer));
            return true;
        }
        catch (Exception ex)
        {
            monitor.Log($"[{patchType.Name}] Failed to patch {target.DeclaringType?.FullName}.{target.Name}: {ex.Message}", LogLevel.Warn);
            return false;
        }
    }

    private static bool HasByRefLike(MethodBase target, MethodBody? body)
    {
        try
        {
            if (body is not null)
            {
                foreach (LocalVariableInfo local in body.LocalVariables)
                {
                    if (local.LocalType.IsByRefLike)
                        return true;
                }
            }
            foreach (ParameterInfo p in target.GetParameters())
            {
                Type pt = p.ParameterType;
                if (pt.IsByRef)
                    pt = pt.GetElementType() ?? pt;
                if (pt.IsByRefLike)
                    return true;
            }
        }
        catch
        {
            // Best-effort check; let Harmony attempt patching if reflection metadata cannot be inspected.
        }
        return false;
    }
}
