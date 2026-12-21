using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Zero-visual-loss runtime optimization module for <c>NoxusBoss</c> (Wrath of the Gods v1.2.x+).
/// Automatically activates whenever <c>NoxusBoss</c> is loaded and cleans up on <see cref="ModLoader.Unload"/>.
/// <list type="bullet">
/// <item><c>PlayerPostProcessingShaderSystem.UpdateTargets</c>: skips full-screen RT bind/clear and
/// duplicate <c>Main.PlayerRenderer.DrawPlayers</c> pass every frame when no active player has any
/// queued <c>PostProcessingEffects</c>.</item>
/// <item><c>TileTargetManagers.RecordTiles / RecordLiquids</c>: demand-gates ~44 MiB/frame of
/// full-screen tile and liquid RT blits so they only run when a consumer actively reads
/// <c>TileTarget</c>/<c>LiquidTarget</c>/<c>LiquidSlopesTarget</c> (with a 120-frame grace window),
/// or when Permafrost's Keep forcefield / Cosmic Water shader is active on screen.</item>
/// <item><c>LightingMaskTargetManager.LightTarget</c>: reuses cached <c>short[]</c> and
/// <see cref="VertexPositionColorTexture"/> arrays instead of allocating ~300 KiB on the LOH per frame.</item>
/// </list>
/// </summary>
internal static class NoxusBossPerfPatch
{
    internal const string ScreenShatterEndCaptureSource =
        "NoxusBoss:NoxusBoss.Core.Graphics.ScreenShatter.ScreenShatterSystem.EndCaptureManager";

    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const uint DemandGraceFrames = 120u;

    private delegate void VoidStaticHook(Action orig);
    private delegate void VoidInstanceHook(Action<object> orig, object self);
    private delegate object StaticRefGetterHook(Func<object> orig);

    // ---- ScreenShatterSystem EndCapture inspection ----
    private static Func<bool>? _getShouldCreateSnapshot;

    internal static bool CanInspectEndCapture => _getShouldCreateSnapshot is not null;

    internal static bool HasActiveEndCaptureEffects() => _getShouldCreateSnapshot?.Invoke() ?? true;

    // ---- PlayerPostProcessingShaderSystem state ----
    private static Func<Player, bool>? _playerHasPostEffects;
    private static Func<IDictionary?>? _getFinalPlayerTargets;
    private static Action<int>? _setFinalPlayerTargetNull;

    // ---- TileTargetManagers demand-gating state ----
    private static bool _inInternalRecord;
    private static Action? _refreshTiles;
    private static Action? _refreshLiquids;
    private static bool _tileTargetEverRead;
    private static uint _tileTargetLastReadTick;
    private static bool _liquidTargetEverRead;
    private static uint _liquidTargetLastReadTick;
    private static Func<Rectangle>? _getPermafrostKeepArea;
    private static Func<string, object?>? _getLuminanceFilter;
    private static Func<object, float>? _getFilterOpacity;
    private static object? _cachedCosmicWaterFilter;

    // ---- LightingMaskTargetManager pooled buffers ----
    private static short[]? _cachedLightIndices;
    private static VertexPositionColorTexture[]? _cachedLightVertices;

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ResetState();

        var created = new List<IDisposable>();
        if (!config.HotLoopPooling)
        {
            return created;
        }

        if (!ModLoader.TryGetMod("NoxusBoss", out Mod? noxusMod) || noxusMod?.Code is null)
        {
            return created;
        }

        Assembly? luminanceAsm = ModLoader.TryGetMod("Luminance", out Mod? lumMod) ? lumMod?.Code : null;
        return InstallForAssembly(noxusMod.Code, luminanceAsm, noxusMod.Version.ToString());
    }

    internal static IReadOnlyList<IDisposable> InstallForAssembly(
        Assembly noxusAsm, Assembly? luminanceAsm, string versionLabel)
    {
        ArgumentNullException.ThrowIfNull(noxusAsm);
        ResetState();

        var created = new List<IDisposable>();
        var order = new DetourConfig("app.com.tmlpocket.perf.noxusboss", priority: 907);

        bool playerPpOk = TryInstallPlayerPostProcessingSkip(noxusAsm, created, order);
        int tileTargetsHooks = InstallTileTargetDemandGating(noxusAsm, luminanceAsm, created, order);
        bool lightMaskPoolOk = TryInstallLightingMaskPooling(noxusAsm, created, order);
        bool shatterInspectOk = TryBindScreenShatterInspection(noxusAsm);

        if (created.Count > 0 || shatterInspectOk)
        {
            created.Insert(0, new StateResetDisposable());
            Console.WriteLine(
                $"[MobilePerfNoxusBoss] Active (NoxusBoss v{versionLabel}): " +
                $"playerPostSkip={(playerPpOk ? "on" : "off")}, " +
                $"tileTargetDemand={tileTargetsHooks}/5, " +
                $"lightMaskPool={(lightMaskPoolOk ? "on" : "off")}, " +
                $"shatterInspect={(shatterInspectOk ? "on" : "off")}.");
        }

        return created;
    }

    // =========================================================================
    // 1. PlayerPostProcessingShaderSystem.UpdateTargets: skip when no effects
    // =========================================================================

    private static bool TryInstallPlayerPostProcessingSkip(
        Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? sysType = asm.GetType("NoxusBoss.Core.Graphics.Players.PlayerPostProcessingShaderSystem");
            Type? playerDataType = asm.GetType("NoxusBoss.Core.GlobalInstances.PlayerDataManager");
            Type? registryType = asm.GetType("NoxusBoss.Core.DataStructures.ReferencedValueRegistry");
            if (sysType is null || playerDataType is null || registryType is null)
            {
                return false;
            }

            MethodInfo? updateTargets = sysType.GetMethod("UpdateTargets", AnyFlags, null, Type.EmptyTypes, null);
            FieldInfo? finalTargetsF = sysType.GetField("FinalPlayerTargets", AnyFlags);
            FieldInfo? registryF = playerDataType.GetField("valueRegistry", AnyFlags);
            FieldInfo? localValuesF = registryType.GetField("localValues", AnyFlags);
            if (updateTargets is null || finalTargetsF is null || registryF is null || localValuesF is null)
            {
                return false;
            }

            Type[] dictArgs = localValuesF.FieldType.GetGenericArguments();
            if (dictArgs.Length != 2)
            {
                return false;
            }

            Type referencedObjType = dictArgs[1];
            PropertyInfo? refValueProp = referencedObjType.GetProperty("Value", AnyFlags);
            MethodInfo? refValueGetter = refValueProp?.GetGetMethod(true);
            MethodInfo? tryGetValue = localValuesF.FieldType.GetMethod("TryGetValue", BindingFlags.Instance | BindingFlags.Public);
            MethodInfo? tryGetModPlayerGeneric = null;
            foreach (MethodInfo m in typeof(Player).GetMethods(BindingFlags.Instance | BindingFlags.Public))
            {
                if (m.Name == nameof(Player.TryGetModPlayer) && m.IsGenericMethodDefinition && m.GetParameters().Length == 1)
                {
                    tryGetModPlayerGeneric = m;
                    break;
                }
            }

            if (refValueGetter is null || tryGetValue is null || tryGetModPlayerGeneric is null)
            {
                return false;
            }

            MethodInfo closedTryGetModPlayer = tryGetModPlayerGeneric.MakeGenericMethod(playerDataType);
            _playerHasPostEffects = CompilePlayerHasPostEffects(
                closedTryGetModPlayer, playerDataType, registryF, localValuesF, tryGetValue, referencedObjType, refValueGetter);
            _getFinalPlayerTargets = CompileStaticRefGetter<IDictionary>(finalTargetsF);
            _setFinalPlayerTargetNull = CompileSetDictValueNull(finalTargetsF);

            created.Add(new Hook(updateTargets, (VoidStaticHook)OnUpdatePlayerPostProcessTargets, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfNoxusBoss] playerPostSkip skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnUpdatePlayerPostProcessTargets(Action orig)
    {
        if (Main.gameMenu)
        {
            return;
        }

        Func<Player, bool>? hasEffects = _playerHasPostEffects;
        if (hasEffects is null)
        {
            orig();
            return;
        }

        bool anyActive = false;
        foreach (Player p in Main.ActivePlayers)
        {
            if (hasEffects(p))
            {
                anyActive = true;
                break;
            }
        }

        if (!anyActive)
        {
            // Preserve vanilla dictionary keys (FinalPlayerTargets[p.whoAmI] = null) so consumers like
            // TerminusProjectiveBeam / TerminusStairAppearanceBeam never throw KeyNotFoundException.
            Action<int>? setNull = _setFinalPlayerTargetNull;
            if (setNull is not null)
            {
                foreach (Player p in Main.ActivePlayers)
                {
                    setNull(p.whoAmI);
                }
            }
            else
            {
                IDictionary? finalTargets = _getFinalPlayerTargets?.Invoke();
                if (finalTargets is not null)
                {
                    foreach (Player p in Main.ActivePlayers)
                    {
                        finalTargets[p.whoAmI] = null;
                    }
                }
            }

            return;
        }

        orig();
    }

    // =========================================================================
    // 2. TileTargetManagers: demand-gate ~44 MiB/frame tile & liquid blits
    // =========================================================================

    private static int InstallTileTargetDemandGating(
        Assembly noxusAsm, Assembly? luminanceAsm, List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            Type? mgrType = noxusAsm.GetType("NoxusBoss.Core.Graphics.SpecificEffectManagers.TileTargetManagers");
            if (mgrType is null)
            {
                return 0;
            }

            MethodInfo? getTileTarget = mgrType.GetProperty("TileTarget", AnyFlags)?.GetGetMethod(true);
            MethodInfo? getLiquidTarget = mgrType.GetProperty("LiquidTarget", AnyFlags)?.GetGetMethod(true);
            MethodInfo? getLiquidSlopes = mgrType.GetProperty("LiquidSlopesTarget", AnyFlags)?.GetGetMethod(true);
            MethodInfo? recordTiles = mgrType.GetMethod("RecordTiles", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? recordLiquids = mgrType.GetMethod("RecordLiquids", AnyFlags, null, Type.EmptyTypes, null);
            if (getTileTarget is null || getLiquidTarget is null || getLiquidSlopes is null ||
                recordTiles is null || recordLiquids is null)
            {
                return 0;
            }

            // Optional proactive checks so Permafrost Keep & Cosmic Water work on frame 0 without even a 1-frame warmup.
            Type? permafrostType = noxusAsm.GetType("NoxusBoss.Core.World.WorldGeneration.PermafrostKeepWorldGen");
            MethodInfo? keepAreaGet = permafrostType?.GetProperty("KeepArea", AnyFlags)?.GetGetMethod(true);
            if (keepAreaGet is not null && keepAreaGet.ReturnType == typeof(Rectangle))
            {
                _getPermafrostKeepArea = (Func<Rectangle>)Delegate.CreateDelegate(typeof(Func<Rectangle>), keepAreaGet);
            }

            if (luminanceAsm is not null)
            {
                Type? shaderMgrType = luminanceAsm.GetType("Luminance.Core.Graphics.ShaderManager");
                Type? filterType = luminanceAsm.GetType("Luminance.Core.Graphics.ManagedScreenFilter");
                MethodInfo? getFilterM = shaderMgrType?.GetMethod("GetFilter", AnyFlags, null, new[] { typeof(string) }, null);
                MethodInfo? opacityGet = filterType?.GetProperty("Opacity", AnyFlags)?.GetGetMethod(true);
                if (getFilterM is not null && opacityGet is not null)
                {
                    _getLuminanceFilter = CompileStaticStringToObj(getFilterM);
                    _getFilterOpacity = CompileInstanceFloatGetter(filterType!, opacityGet);
                }
            }

            created.Add(new Hook(getTileTarget, (StaticRefGetterHook)OnGetTileTarget, order));
            count++;
            created.Add(new Hook(getLiquidTarget, (StaticRefGetterHook)OnGetLiquidTarget, order));
            count++;
            created.Add(new Hook(getLiquidSlopes, (StaticRefGetterHook)OnGetLiquidTarget, order));
            count++;
            created.Add(new Hook(recordTiles, (VoidInstanceHook)OnRecordTiles, order));
            count++;
            created.Add(new Hook(recordLiquids, (VoidInstanceHook)OnRecordLiquids, order));
            count++;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfNoxusBoss] tileTargetDemand skipped: {ex.Message}");
        }

        return count;
    }

    private static object OnGetTileTarget(Func<object> orig)
    {
        if (!_inInternalRecord)
        {
            _tileTargetEverRead = true;
            _tileTargetLastReadTick = Main.GameUpdateCount;
            if (Program.IsMainThread && !Main.gameMenu) RefreshOnDemand(ref _refreshTiles);
        }

        return orig();
    }

    private static object OnGetLiquidTarget(Func<object> orig)
    {
        if (!_inInternalRecord)
        {
            _liquidTargetEverRead = true;
            _liquidTargetLastReadTick = Main.GameUpdateCount;
            if (Program.IsMainThread && !Main.gameMenu) RefreshOnDemand(ref _refreshLiquids);
        }

        return orig();
    }

    private static void RefreshOnDemand(ref Action? pending)
    {
        Action? refresh = pending;
        pending = null;
        if (refresh is null) return;
        var gd = Main.instance.GraphicsDevice;
        var batch = Main.spriteBatch;
        // A read can arrive inside a mod draw. Rebinding a discard target would
        // wipe that draw. The read timestamp guarantees a refresh next frame.
        if (gd is null || gd.IsDisposed || batch is null) return;
        var state = PerfFixes.EntityReplayPatch.CaptureBatchState(batch);
        var targets = gd.GetRenderTargets();
        foreach (var binding in targets)
            if (binding.RenderTarget is not RenderTarget2D { RenderTargetUsage: RenderTargetUsage.PreserveContents })
                return;
        var viewport = gd.Viewport;
        var scissor = gd.ScissorRectangle;
        if (state.Begun) batch.End();
        try
        {
            refresh();
        }
        finally
        {
            gd.SetRenderTargets(targets);
            gd.Viewport = viewport;
            gd.ScissorRectangle = scissor;
            if (state.Begun)
                batch.Begin(state.Sort, state.Blend, state.Sampler, state.Depth, state.Raster, state.Effect, state.Matrix);
        }
    }

    private static bool IsPermafrostKeepOnScreen()
    {
        Func<Rectangle>? getKeep = _getPermafrostKeepArea;
        if (getKeep is null)
        {
            return false;
        }

        Rectangle keep = getKeep();
        if (keep.Width <= 0 || keep.Height <= 0)
        {
            return false;
        }

        if (!ParticleBudgetPatch.TryGetViewport(out float left, out float top, out float width, out float height))
            return true;
        return keep.Intersects(new Rectangle((int)MathF.Floor(left / 16f) - 4, (int)MathF.Floor(top / 16f) - 4,
            (int)MathF.Ceiling(width / 16f) + 9, (int)MathF.Ceiling(height / 16f) + 9));
    }

    private static bool IsCosmicWaterShaderActive()
    {
        Func<object, float>? getOpacity = _getFilterOpacity;
        if (getOpacity is null)
        {
            return false;
        }

        object? filter = _cachedCosmicWaterFilter;
        if (filter is null)
        {
            Func<string, object?>? getFilter = _getLuminanceFilter;
            if (getFilter is null)
            {
                return false;
            }

            try
            {
                filter = getFilter("NoxusBoss.CosmicWaterShader");
                _cachedCosmicWaterFilter = filter;
            }
            catch
            {
                return false;
            }
        }

        return filter is not null && getOpacity(filter) > 0f;
    }

    private static void OnRecordTiles(Action<object> orig, object self)
    {
        if (Main.gameMenu)
        {
            return;
        }

        bool recentRead = _tileTargetEverRead && unchecked(Main.GameUpdateCount - _tileTargetLastReadTick) <= DemandGraceFrames;
        if (!recentRead && !IsPermafrostKeepOnScreen())
        {
            _refreshTiles ??= (Action)Delegate.CreateDelegate(typeof(Action), self, "RecordTiles");
            return;
        }

        _refreshTiles = null;
        _inInternalRecord = true;
        try
        {
            orig(self);
        }
        finally
        {
            _inInternalRecord = false;
        }
    }

    private static void OnRecordLiquids(Action<object> orig, object self)
    {
        if (Main.gameMenu)
        {
            return;
        }

        bool recentRead = _liquidTargetEverRead && unchecked(Main.GameUpdateCount - _liquidTargetLastReadTick) <= DemandGraceFrames;
        if (!recentRead && !IsCosmicWaterShaderActive())
        {
            _refreshLiquids ??= (Action)Delegate.CreateDelegate(typeof(Action), self, "RecordLiquids");
            return;
        }

        _refreshLiquids = null;
        _inInternalRecord = true;
        try
        {
            orig(self);
        }
        finally
        {
            _inInternalRecord = false;
        }
    }

    // =========================================================================
    // 3. LightingMaskTargetManager: pool ~300 KiB LOH vertex/index arrays
    // =========================================================================

    private static bool TryInstallLightingMaskPooling(
        Assembly asm, List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? mgrType = asm.GetType("NoxusBoss.Core.Graphics.LightingMask.LightingMaskTargetManager");
            if (mgrType is null)
            {
                return false;
            }

            // Locate the compiler-generated Action lambda inside `get_LightTarget` (nested `<>c` type).
            MethodInfo? lambdaMethod = null;
            foreach (Type nested in mgrType.GetNestedTypes(AnyFlags))
            {
                foreach (MethodInfo m in nested.GetMethods(AnyFlags))
                {
                    if (m.ReturnType == typeof(void) && m.GetParameters().Length == 0 &&
                        m.Name.Contains("LightTarget", StringComparison.Ordinal))
                    {
                        lambdaMethod = m;
                        break;
                    }
                }

                if (lambdaMethod is not null)
                {
                    break;
                }
            }

            if (lambdaMethod is null)
            {
                return false;
            }

            MethodInfo rentIndices = typeof(NoxusBossPerfPatch).GetMethod(
                nameof(RentLightIndices), BindingFlags.Static | BindingFlags.NonPublic)!;
            MethodInfo rentVertices = typeof(NoxusBossPerfPatch).GetMethod(
                nameof(RentLightVertices), BindingFlags.Static | BindingFlags.NonPublic)!;

            GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                "NoxusBoss.LightingMaskTargetManager.PoolArrays",
                lambdaMethod,
                il =>
                {
                    var c = new ILCursor(il);
                    bool patchedIdx = false;
                    bool patchedVert = false;

                    while (c.TryGotoNext(MoveType.Before, i => i.OpCode == CecilOpCodes.Newarr))
                    {
                        if (c.Next?.Operand is not TypeReference tr)
                        {
                            c.Index++;
                            continue;
                        }

                        if (!patchedIdx && tr.FullName == "System.Int16")
                        {
                            c.Next.OpCode = CecilOpCodes.Call;
                            c.Next.Operand = il.Import(rentIndices);
                            patchedIdx = true;
                        }
                        else if (!patchedVert && tr.Name == nameof(VertexPositionColorTexture))
                        {
                            c.Next.OpCode = CecilOpCodes.Call;
                            c.Next.Operand = il.Import(rentVertices);
                            patchedVert = true;
                        }

                        c.Index++;
                    }

                    return patchedIdx && patchedVert;
                },
                config: order);

            if (res.Hook is not null)
            {
                created.Add(res.Hook);
                return true;
            }

            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfNoxusBoss] lightMaskPool skipped: {ex.Message}");
            return false;
        }
    }

    private static short[] RentLightIndices(int count)
    {
        short[]? arr = _cachedLightIndices;
        if (arr is null || arr.Length != count)
        {
            arr = new short[count];
            _cachedLightIndices = arr;
        }

        return arr;
    }

    private static VertexPositionColorTexture[] RentLightVertices(int count)
    {
        VertexPositionColorTexture[]? arr = _cachedLightVertices;
        if (arr is null || arr.Length != count)
        {
            arr = new VertexPositionColorTexture[count];
            _cachedLightVertices = arr;
        }

        return arr;
    }

    // =========================================================================
    // DynamicMethod compiled accessor builders
    // =========================================================================

    private static Func<Player, bool> CompilePlayerHasPostEffects(
        MethodInfo closedTryGetModPlayer,
        Type playerDataType,
        FieldInfo registryField,
        FieldInfo localValuesField,
        MethodInfo dictTryGetValue,
        Type referencedObjType,
        MethodInfo refValueGetter)
    {
        MethodInfo listCountGetter = typeof(ICollection).GetProperty(nameof(ICollection.Count))!.GetGetMethod()!;

        var dm = new DynamicMethod(
            "Noxus_PlayerHasPostEffects",
            typeof(bool),
            new[] { typeof(Player) },
            typeof(NoxusBossPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();

        LocalBuilder modPlayerLoc = il.DeclareLocal(playerDataType);
        LocalBuilder refLoc = il.DeclareLocal(referencedObjType);
        LocalBuilder colLoc = il.DeclareLocal(typeof(ICollection));
        Label retFalse = il.DefineLabel();

        // if (player == null) return false;
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Brfalse, retFalse);

        // if (!player.TryGetModPlayer<PlayerDataManager>(out modPlayer)) return false;
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Ldloca, modPlayerLoc);
        il.Emit(EmitOpCodes.Call, closedTryGetModPlayer);
        il.Emit(EmitOpCodes.Brfalse, retFalse);

        // var reg = modPlayer.valueRegistry; if (reg == null) return false;
        il.Emit(EmitOpCodes.Ldloc, modPlayerLoc);
        il.Emit(EmitOpCodes.Ldfld, registryField);
        il.Emit(EmitOpCodes.Dup);
        Label regOk = il.DefineLabel();
        il.Emit(EmitOpCodes.Brtrue_S, regOk);
        il.Emit(EmitOpCodes.Pop);
        il.Emit(EmitOpCodes.Br, retFalse);

        il.MarkLabel(regOk);
        // if (!reg.localValues.TryGetValue("PostProcessingEffects", out refObj)) return false;
        il.Emit(EmitOpCodes.Ldfld, localValuesField);
        il.Emit(EmitOpCodes.Ldstr, "PostProcessingEffects");
        il.Emit(EmitOpCodes.Ldloca, refLoc);
        il.Emit(EmitOpCodes.Callvirt, dictTryGetValue);
        il.Emit(EmitOpCodes.Brfalse, retFalse);

        // if (refObj == null) return false;
        il.Emit(EmitOpCodes.Ldloc, refLoc);
        il.Emit(EmitOpCodes.Brfalse, retFalse);

        // var col = refObj.Value as ICollection; if (col == null) return false;
        il.Emit(EmitOpCodes.Ldloc, refLoc);
        il.Emit(EmitOpCodes.Callvirt, refValueGetter);
        il.Emit(EmitOpCodes.Isinst, typeof(ICollection));
        il.Emit(EmitOpCodes.Stloc, colLoc);
        il.Emit(EmitOpCodes.Ldloc, colLoc);
        il.Emit(EmitOpCodes.Brfalse, retFalse);

        // return col.Count > 0;
        il.Emit(EmitOpCodes.Ldloc, colLoc);
        il.Emit(EmitOpCodes.Callvirt, listCountGetter);
        il.Emit(EmitOpCodes.Ldc_I4_0);
        il.Emit(EmitOpCodes.Cgt);
        il.Emit(EmitOpCodes.Ret);

        il.MarkLabel(retFalse);
        il.Emit(EmitOpCodes.Ldc_I4_0);
        il.Emit(EmitOpCodes.Ret);

        return (Func<Player, bool>)dm.CreateDelegate(typeof(Func<Player, bool>));
    }

    private static Func<T?> CompileStaticRefGetter<T>(FieldInfo field) where T : class
    {
        var dm = new DynamicMethod(
            "Noxus_StaticRef_" + field.Name,
            typeof(T),
            Type.EmptyTypes,
            typeof(NoxusBossPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldsfld, field);
        il.Emit(EmitOpCodes.Ret);
        return (Func<T?>)dm.CreateDelegate(typeof(Func<T?>));
    }

    internal static Action<int>? CompileSetDictValueNull(FieldInfo field)
    {
        Type dictType = field.FieldType;
        if (!dictType.IsGenericType)
        {
            return null;
        }

        Type[] args = dictType.GetGenericArguments();
        if (args.Length != 2 || args[0] != typeof(int) || args[1].IsValueType)
        {
            return null;
        }

        MethodInfo? setItem = dictType.GetMethod("set_Item", BindingFlags.Instance | BindingFlags.Public, null, args, null);
        if (setItem is null)
        {
            return null;
        }

        var dm = new DynamicMethod(
            "Noxus_SetNull_" + field.Name,
            typeof(void),
            new[] { typeof(int) },
            typeof(NoxusBossPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        Label done = il.DefineLabel();
        LocalBuilder dictLoc = il.DeclareLocal(dictType);

        il.Emit(EmitOpCodes.Ldsfld, field);
        il.Emit(EmitOpCodes.Stloc, dictLoc);
        il.Emit(EmitOpCodes.Ldloc, dictLoc);
        il.Emit(EmitOpCodes.Brfalse_S, done);

        il.Emit(EmitOpCodes.Ldloc, dictLoc);
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Ldnull);
        il.Emit(EmitOpCodes.Callvirt, setItem);

        il.MarkLabel(done);
        il.Emit(EmitOpCodes.Ret);
        return (Action<int>)dm.CreateDelegate(typeof(Action<int>));
    }

    private static Func<string, object?> CompileStaticStringToObj(MethodInfo method)
    {
        var dm = new DynamicMethod(
            "Noxus_StaticStrObj_" + method.Name,
            typeof(object),
            new[] { typeof(string) },
            typeof(NoxusBossPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Call, method);
        il.Emit(EmitOpCodes.Ret);
        return (Func<string, object?>)dm.CreateDelegate(typeof(Func<string, object?>));
    }

    private static Func<object, float> CompileInstanceFloatGetter(Type ownerType, MethodInfo getter)
    {
        var dm = new DynamicMethod(
            "Noxus_GetFloat_" + getter.Name,
            typeof(float),
            new[] { typeof(object) },
            typeof(NoxusBossPerfPatch).Module,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Castclass, ownerType);
        il.Emit(EmitOpCodes.Callvirt, getter);
        il.Emit(EmitOpCodes.Ret);
        return (Func<object, float>)dm.CreateDelegate(typeof(Func<object, float>));
    }

    private static bool TryBindScreenShatterInspection(Assembly asm)
    {
        try
        {
            Type? shatterType = asm.GetType("NoxusBoss.Core.Graphics.ScreenShatter.ScreenShatterSystem");
            MethodInfo? getSnap = shatterType?.GetProperty("ShouldCreateSnapshot", AnyFlags)?.GetGetMethod(true);
            if (getSnap is null || !getSnap.IsStatic || getSnap.ReturnType != typeof(bool))
            {
                return false;
            }

            _getShouldCreateSnapshot = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), getSnap);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfNoxusBoss] shatterInspect skipped: {ex.Message}");
            return false;
        }
    }

    internal static void OnWorldUnload()
    {
        _refreshTiles = _refreshLiquids = null;
        _inInternalRecord = false;
        _tileTargetEverRead = _liquidTargetEverRead = false;
        _tileTargetLastReadTick = _liquidTargetLastReadTick = 0;
        _cachedCosmicWaterFilter = null;
    }

    private static void ResetState()
    {
        _getShouldCreateSnapshot = null;
        _playerHasPostEffects = null;
        _getFinalPlayerTargets = null;
        _setFinalPlayerTargetNull = null;

        OnWorldUnload();
        _getPermafrostKeepArea = null;
        _getLuminanceFilter = null;
        _getFilterOpacity = null;
        _cachedCosmicWaterFilter = null;

        _cachedLightIndices = null;
        _cachedLightVertices = null;
    }

    private sealed class StateResetDisposable : IDisposable
    {
        public void Dispose()
        {
            ResetState();
        }
    }
}
