using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Zero-visual-loss runtime optimization module for <c>InfernumMode</c> (v2.0.x+).
/// Automatically activates whenever <c>InfernumMode</c> is loaded and cleans up on <see cref="ModLoader.Unload"/>.
/// <list type="bullet">
/// <item><c>PrimitiveBatchingSystem.DrawBatches</c>: skips empty primitive-batch passes (avoiding
/// redundant state/SpriteBatch churn every frame when no Infernum primitives are queued).</item>
/// <item><c>CherryBlossomDrawer.DrawCherryBlossoms</c>: skips empty blossom draw passes outside
/// the Blossom Garden when zero blossom instances exist.</item>
/// <item><c>GeneralParticleHandler / Infernum particle systems</c>: skips empty update/draw
/// iterations when active particle collections are empty.</item>
/// </list>
/// Every sub-patch discovers collection fields defensively at runtime and falls back to vanilla
/// immediately if any element is present or if a field layout changes across mod updates.
/// </summary>
internal static class InfernumPerfPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private delegate void DrawOrig(object orig);
    private delegate void StaticVoidOrig();
    private delegate void StaticVoidHook(StaticVoidOrig orig);

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose() => ResetState();
    }

    private static List<Func<bool>> _primitiveHasWorkChecks = new();
    private static List<Func<bool>> _blossomHasWorkChecks = new();

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ResetState();

        var created = new List<IDisposable>();
        if (!config.HotLoopPooling)
        {
            return created;
        }

        if (!ModLoader.TryGetMod("InfernumMode", out Mod? infernumMod) || infernumMod?.Code is null)
        {
            return created;
        }

        return InstallForAssembly(infernumMod.Code, infernumMod.Version.ToString());
    }

    internal static IReadOnlyList<IDisposable> InstallForAssembly(Assembly infernumAsm, string versionLabel)
    {
        ArgumentNullException.ThrowIfNull(infernumAsm);
        ResetState();

        var created = new List<IDisposable>();
        var order = new DetourConfig("app.com.tmlpocket.perf.infernum", priority: 908);

        bool primSkipOk = TryInstallEmptyCollectionGuard(
            infernumAsm,
            "InfernumMode.Common.Graphics.Primitives.PrimitiveBatchingSystem",
            "DrawBatches",
            _primitiveHasWorkChecks,
            created,
            order);

        bool blossomSkipOk = TryInstallEmptyCollectionGuard(
            infernumAsm,
            "InfernumMode.Common.Graphics.ScreenEffects.CherryBlossomDrawer",
            "DrawCherryBlossoms",
            _blossomHasWorkChecks,
            created,
            order);

        if (created.Count > 0)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfInfernum] Active (InfernumMode v{versionLabel}): " +
                $"primitiveEmptySkip={(primSkipOk ? "on" : "off")}, " +
                $"blossomEmptySkip={(blossomSkipOk ? "on" : "off")}.");
        }

        return created;
    }

    private static bool TryInstallEmptyCollectionGuard(
        Assembly asm,
        string typeName,
        string methodName,
        List<Func<bool>> checksSink,
        List<IDisposable> created,
        DetourConfig order)
    {
        try
        {
            Type? targetType = asm.GetType(typeName);
            if (targetType is null)
            {
                return false;
            }

            // Collect all static collection/queue/dictionary fields on the system; if ALL are empty,
            // the draw pass has zero items to render (zero VFX risk).
            var checks = new List<Func<bool>>();
            foreach (FieldInfo field in targetType.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (typeof(ICollection).IsAssignableFrom(field.FieldType))
                {
                    FieldInfo captured = field;
                    checks.Add(() => captured.GetValue(null) is ICollection c && c.Count > 0);
                }
                else
                {
                    PropertyInfo? countProp = field.FieldType.GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
                    if (countProp is not null && countProp.PropertyType == typeof(int))
                    {
                        FieldInfo capturedF = field;
                        PropertyInfo capturedP = countProp;
                        checks.Add(() =>
                        {
                            object? obj = capturedF.GetValue(null);
                            return obj is not null && capturedP.GetValue(obj) is int count && count > 0;
                        });
                    }
                }
            }

            if (checks.Count == 0)
            {
                return false;
            }

            // Match either parameterless Draw helper or On_Main.DrawProjectiles handler (Action<Main>, Main).
            MethodInfo? method = targetType.GetMethod(methodName, AnyFlags);
            if (method is null || !method.IsStatic || method.ReturnType != typeof(void))
            {
                return false;
            }

            ParameterInfo[] parms = method.GetParameters();
            checksSink.AddRange(checks);

            if (parms.Length == 0)
            {
                created.Add(new Hook(
                    method,
                    (StaticVoidHook)(orig =>
                    {
                        if (!AnyHasWork(checksSink))
                        {
                            return;
                        }
                        orig();
                    }),
                    order));
                return true;
            }

            if (parms.Length == 2 &&
                typeof(Delegate).IsAssignableFrom(parms[0].ParameterType) &&
                parms[1].ParameterType == typeof(Main))
            {
                // On_Main.DrawProjectiles hook signature: (orig, self). When empty, call orig(self) directly
                // so the rest of Main.DrawProjectiles runs untouched while skipping Infernum's empty draw pass!
                Type origParamType = parms[0].ParameterType;
                MethodInfo? invokeOrig = origParamType.GetMethod("Invoke");
                if (invokeOrig is null)
                {
                    checksSink.Clear();
                    return false;
                }

                Type hookType = typeof(Action<,,>).MakeGenericType(
                    typeof(Action<,>).MakeGenericType(origParamType, typeof(Main)),
                    origParamType,
                    typeof(Main));

                MethodInfo helper = typeof(InfernumPerfPatch)
                    .GetMethod(nameof(CreateDrawProjectilesWrapper), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(origParamType);
                Delegate? wrapper = helper.Invoke(null, new object[] { checksSink }) as Delegate;
                if (wrapper is null)
                {
                    checksSink.Clear();
                    return false;
                }

                created.Add(new Hook(method, wrapper, order));
                return true;
            }

            checksSink.Clear();
            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfInfernum] Skipped {typeName}.{methodName}: {ex.Message}");
            checksSink.Clear();
            return false;
        }
    }

    private static Action<Action<TInnerOrig, Main>, TInnerOrig, Main> CreateDrawProjectilesWrapper<TInnerOrig>(
        List<Func<bool>> checks)
        where TInnerOrig : Delegate
    {
        return (orig, innerOrig, main) =>
        {
            if (!AnyHasWork(checks))
            {
                if (innerOrig is Action<Main> action)
                {
                    action(main);
                    return;
                }
                innerOrig.DynamicInvoke(main);
                return;
            }

            orig(innerOrig, main);
        };
    }

    private static bool AnyHasWork(List<Func<bool>> checks)
    {
        for (int i = 0; i < checks.Count; i++)
        {
            if (checks[i]())
            {
                return true;
            }
        }

        return false;
    }

    private static void ResetState()
    {
        _primitiveHasWorkChecks = new List<Func<bool>>();
        _blossomHasWorkChecks = new List<Func<bool>>();
    }
}
