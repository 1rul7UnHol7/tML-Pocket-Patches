using System;
using System.Collections.Generic;
using System.Reflection;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;

namespace MobileLauncher.Patches.Performance;

public sealed record IlInspectionResult(
    bool HasExternalILHooks,
    bool HasExternalDetours,
    IReadOnlyList<string> ExternalILHookSources,
    IReadOnlyList<string> ExternalDetourSources);

public sealed record GuardedHookResult(
    bool InstalledILHook,
    bool InstalledFallback,
    IDisposable? Hook,
    string Reason);

/// <summary>
/// Inspects MonoMod detour chains and IL bytecode before installing performance IL hooks.
/// If a Workshop mod already mutated the target method unexpectedly, skips the IL patch
/// and delegates to a safe <c>On_</c> fallback or vanilla behavior.
/// </summary>
public static class IlConflictGuard
{
    private sealed class GuardAbortException : Exception
    {
        public GuardAbortException(string message)
            : base(message)
        {
        }
    }

    private static readonly Assembly PatchesAssembly = typeof(IlConflictGuard).Assembly;

    public static IlInspectionResult Inspect(MethodBase target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var externalILHooks = new List<string>();
        var externalDetours = new List<string>();

        try
        {
            MethodDetourInfo info = DetourManager.GetDetourInfo(target);
            using (info.WithLock())
            {
                foreach (ILHookInfo ilHook in info.ILHooks)
                {
                    if (!ilHook.IsApplied)
                    {
                        continue;
                    }

                    MethodInfo? manipulator = ilHook.ManipulatorMethod;
                    if (!IsInternalAssembly(manipulator?.DeclaringType?.Assembly))
                    {
                        externalILHooks.Add(FormatMethod(manipulator));
                    }
                }

                foreach (DetourInfo detour in info.Detours)
                {
                    if (!detour.IsApplied)
                    {
                        continue;
                    }

                    MethodBase? entry = detour.Entry;
                    if (!IsInternalAssembly(entry?.DeclaringType?.Assembly))
                    {
                        externalDetours.Add(FormatMethod(entry));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfGuard] Unable to inspect detour chain for {FormatMethod(target)}: {ex.Message}");
        }

        return new IlInspectionResult(
            externalILHooks.Count > 0,
            externalDetours.Count > 0,
            externalILHooks,
            externalDetours);
    }

    public static GuardedHookResult TryInstallILHook(
        string patchName,
        MethodBase? target,
        Func<ILContext, bool> tryApply,
        Func<IDisposable?>? fallback = null,
        bool skipIfExternalILHook = true,
        DetourConfig? config = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(patchName);
        ArgumentNullException.ThrowIfNull(tryApply);

        if (target is null)
        {
            Console.WriteLine($"[MobilePerfGuard] Skipping ILHook '{patchName}': target method was not found.");
            return TryInstallFallback(patchName, "target-missing", fallback);
        }

        IlInspectionResult inspection = Inspect(target);
        if (skipIfExternalILHook && inspection.HasExternalILHooks)
        {
            Console.WriteLine(
                $"[MobilePerfGuard] Skipping ILHook '{patchName}' on {FormatMethod(target)}: " +
                $"external ILHook(s) active [{string.Join(", ", inspection.ExternalILHookSources)}].");
            return TryInstallFallback(patchName, "external-ilhook", fallback);
        }

        if (inspection.HasExternalDetours)
        {
            Console.WriteLine(
                $"[MobilePerfGuard] External On_/Detour(s) present on {FormatMethod(target)} " +
                $"[{string.Join(", ", inspection.ExternalDetourSources)}]; verifying IL layout for '{patchName}'.");
        }

        ILHook? created = null;
        try
        {
            void Manipulator(ILContext il)
            {
                if (!tryApply(il))
                {
                    throw new GuardAbortException($"IL layout did not match expected pattern for '{patchName}'.");
                }
            }

            DetourConfig safeConfig = BuildSafeILHookConfig(target, patchName, config);
            created = new ILHook(target, Manipulator, safeConfig);

            return new GuardedHookResult(true, false, created, "installed");
        }
        catch (Exception ex)
        {
            created?.Dispose();
            string reason = ex is GuardAbortException
                ? "unexpected-il-layout"
                : $"ilhook-exception:{ex.GetType().Name}";
            Console.WriteLine(
                $"[MobilePerfGuard] Skipping ILHook '{patchName}' on {FormatMethod(target)}: {ex.Message}");
            return TryInstallFallback(patchName, reason, fallback);
        }
    }

    public static GuardedHookResult TryInstallFastPathILHook(
        string patchName,
        MethodBase? target,
        MethodInfo fastPath,
        DetourConfig? config = null)
    {
        ArgumentNullException.ThrowIfNull(fastPath);
        if (!fastPath.IsStatic)
        {
            throw new ArgumentException("Fast-path replacement method must be static.", nameof(fastPath));
        }

        return TryInstallILHook(
            patchName,
            target,
            il =>
            {
                if (target is not MethodInfo targetMethod || il.Instrs.Count == 0)
                {
                    return false;
                }

                int expectedArgs = targetMethod.GetParameters().Length + (targetMethod.IsStatic ? 0 : 1);
                if (fastPath.GetParameters().Length != expectedArgs)
                {
                    return false;
                }

                bool isVoidFallback = targetMethod.ReturnType == typeof(void) && fastPath.ReturnType == typeof(bool);
                bool isDirectReplace = targetMethod.ReturnType == fastPath.ReturnType;
                if (!isVoidFallback && !isDirectReplace)
                {
                    return false;
                }

                Instruction originalFirst = il.Instrs[0];
                var cursor = new ILCursor(il);
                for (int i = 0; i < expectedArgs; i++)
                {
                    cursor.Emit(OpCodes.Ldarg, i);
                }

                cursor.Emit(OpCodes.Call, il.Import(fastPath));
                if (isVoidFallback)
                {
                    cursor.Emit(OpCodes.Brfalse, originalFirst);
                }

                cursor.Emit(OpCodes.Ret);
                return true;
            },
            config: config);
    }

    public static bool HasExpectedPattern(ILContext il, params Func<Instruction, bool>[] sequentialPredicates)
    {
        ArgumentNullException.ThrowIfNull(il);
        if (sequentialPredicates is null || sequentialPredicates.Length == 0)
        {
            return true;
        }

        var cursor = new ILCursor(il);
        foreach (Func<Instruction, bool> predicate in sequentialPredicates)
        {
            if (!cursor.TryGotoNext(MoveType.After, predicate))
            {
                return false;
            }
        }

        return true;
    }

    private static GuardedHookResult TryInstallFallback(string patchName, string reason, Func<IDisposable?>? fallback)
    {
        if (fallback is null)
        {
            Console.WriteLine($"[MobilePerfGuard] '{patchName}' degraded cleanly to vanilla ({reason}).");
            return new GuardedHookResult(false, false, null, reason);
        }

        try
        {
            IDisposable? fallbackHook = fallback();
            if (fallbackHook is not null)
            {
                Console.WriteLine($"[MobilePerfGuard] '{patchName}' fell back to safe hook ({reason}).");
                return new GuardedHookResult(false, true, fallbackHook, $"{reason}:fallback");
            }

            Console.WriteLine($"[MobilePerfGuard] '{patchName}' fallback returned null; using vanilla ({reason}).");
            return new GuardedHookResult(false, false, null, reason);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfGuard] Fallback hook for '{patchName}' failed ({reason}); using vanilla: {ex.Message}");
            return new GuardedHookResult(false, false, null, $"{reason}:fallback-failed");
        }
    }

    /// <summary>
    /// Ensures every performance ILHook runs strictly AFTER Workshop mod ILHooks.
    /// MonoMod's DepGraph.PrioInsert places any non-null priority (even negative values) BEFORE
    /// all priority:null Workshop mod hooks, which causes mod IL edits to fail when rebuilt.
    /// </summary>
    internal static DetourConfig BuildSafeILHookConfig(MethodBase target, string patchName, DetourConfig? config)
    {
        DetourConfig effective = config is not null
            ? config.WithPriority(null)
            : new DetourConfig($"app.com.tmlpocket.perf.il.{patchName}", priority: null);

        var externalIds = new List<string>();
        try
        {
            MethodDetourInfo info = DetourManager.GetDetourInfo(target);
            using (info.WithLock())
            {
                foreach (ILHookInfo ilHook in info.ILHooks)
                {
                    if (!ilHook.IsApplied || IsInternalAssembly(ilHook.ManipulatorMethod?.DeclaringType?.Assembly))
                    {
                        continue;
                    }

                    string? extId = ilHook.Config?.Id;
                    if (!string.IsNullOrEmpty(extId) &&
                        !string.Equals(extId, effective.Id, StringComparison.Ordinal) &&
                        !externalIds.Contains(extId))
                    {
                        externalIds.Add(extId);
                    }
                }
            }
        }
        catch
        {
            // Keep priority:null even if detour inspection fails.
        }

        return externalIds.Count > 0 ? effective.AddAfter(externalIds) : effective;
    }

    private static bool IsInternalAssembly(Assembly? assembly)
    {
        if (assembly is null)
        {
            return false;
        }

        if (assembly == PatchesAssembly)
        {
            return true;
        }

        string? name = assembly.GetName().Name;
        return name is not null && name.StartsWith("MobileLauncher.", StringComparison.Ordinal);
    }

    private static string FormatMethod(MethodBase? method)
    {
        if (method is null)
        {
            return "<unknown>";
        }

        string asm = method.DeclaringType?.Assembly.GetName().Name ?? "<unknown-asm>";
        string owner = method.DeclaringType?.FullName ?? "<global>";
        return $"{asm}:{owner}.{method.Name}";
    }
}
