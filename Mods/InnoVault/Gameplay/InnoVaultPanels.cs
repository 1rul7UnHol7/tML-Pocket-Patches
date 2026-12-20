using MobileLauncher.Patches;
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameInput;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	private const string InnoVaultKey = ".InnoVault/";
	private static Assembly innoVaultAssembly;
	private static readonly List<IDisposable> innoVaultHooks = new();
	private static readonly Dictionary<string, InnoVaultHandleState> innoVaultHandles = new(StringComparer.Ordinal);
	private static readonly Dictionary<Type, bool> innoVaultFullScreenTypes = new();
	private static readonly Dictionary<Type, string> innoVaultOwners = new();
	private static readonly Dictionary<object, string> innoVaultIds = new(ReferenceEqualityComparer.Instance);
	private static Func<object, bool> innoVaultActive, innoVaultIsOpen;
	private static Func<object, float> innoVaultOpenProgress;
	private static Func<object, Mod> innoVaultMod;
	private static Action<object, SpriteBatch> innoVaultDraw;
	private static Func<int> getVaultLeftKey, getVaultRightKey, getVaultMiddleKey;
	private static Action<int> setVaultLeftKey, setVaultRightKey, setVaultMiddleKey;
	private static bool innoVaultHasLayouts;
	private static int innoVaultDrawOrder;

	[ThreadStatic] private static bool inInnoVaultHandle;
	[ThreadStatic] private static ActiveVaultDraw activeVaultDraw;
	internal static bool HasActiveInnoVaultTransform;
	internal static bool NeedsInnoVaultCapture => innoVaultAssembly != null && (MobileMenuSystem.DrawingModLayout || innoVaultHasLayouts);

	private struct ActiveVaultDraw
	{
		internal bool Placed;
		internal Matrix OriginalUi, PlacedUi, ScreenMatrix;
		internal float Scale;
		internal Vector2 Offset;
		internal InnoVaultHandleState State;
	}

	private sealed class InnoVaultHandleState
	{
		internal readonly string Id, ModName, DisplayName;
		internal string LayerName;
		internal Rectangle Native;
		internal int ScreenWidth, ScreenHeight;
		internal float UiScale;
		internal int LastVisible = -1, DrawOrder;
		internal bool DrewPlaced;
		internal readonly List<Rectangle> Quads = new();
		private Rectangle measured;
		private bool registered, drawingPlaced;
		private float drawScale = 1f;
		private Vector2 drawOffset;

		internal InnoVaultHandleState(string id, string modName, string displayName)
		{
			Id = id;
			ModName = modName;
			DisplayName = displayName;
		}

		internal bool Visible() => LastVisible == observedFrame && !Native.IsEmpty;

		internal bool TryTransform(out float scale, out Vector2 offset)
		{
			scale = 1f;
			offset = Vector2.Zero;
			if (Main.gameMenu || Main.hideUI || Main.mapFullscreen
				|| MobileJoystickConfig.Instance?.EnableMobileControls != true
				|| ExternalUiLayoutRegistry.Layout(Id) is not { } layout) return false;
			int width = PlayerInput.RealScreenWidth, height = PlayerInput.RealScreenHeight;
			float ui = Main.UIScale;
			if (width <= 0 || height <= 0 || !(ui > 0f)) return false;
			if (!Native.IsEmpty && (ScreenWidth != width || ScreenHeight != height || MathF.Abs(UiScale - ui) > .001f))
				Native = Rectangle.Empty;
			if (Native.IsEmpty) return false;
			scale = Math.Clamp(layout.Scale, .5f, 2f);
			Vector2 target = Center(layout, scale, width, height);
			Vector2 nativeCenter = Native.Location.ToVector2() + Native.Size() * .5f;
			offset = target - nativeCenter * scale;
			return MathF.Abs(scale - 1f) > .0001f || offset.LengthSquared() > .0001f;
		}

		private Vector2 Center(MobileInterfaceRegionLayout layout, float scale, int width, int height)
		{
			var screen = new Vector2(width, height);
			var half = Vector2.Min(screen, Native.Size() * scale) * .5f;
			return Vector2.Clamp(new Vector2(layout.CenterX, layout.CenterY) * screen, half, screen - half);
		}

		internal Rectangle Bounds()
		{
			if (Native.IsEmpty) return Rectangle.Empty;
			if (ExternalUiLayoutRegistry.Layout(Id) is not { } layout) return Native;
			int width = PlayerInput.RealScreenWidth, height = PlayerInput.RealScreenHeight;
			if (width <= 0 || height <= 0) return Native;
			float scale = Math.Clamp(layout.Scale, .5f, 2f);
			Vector2 size = Native.Size() * scale;
			Vector2 corner = Center(layout, scale, width, height) - size * .5f;
			return new Rectangle((int)MathF.Round(corner.X), (int)MathF.Round(corner.Y),
				Math.Max(1, (int)MathF.Round(size.X)), Math.Max(1, (int)MathF.Round(size.Y)));
		}

		internal void BeginDraw(bool placed, float scale, Vector2 offset)
		{
			measured = Rectangle.Empty;
			Quads.Clear();
			drawingPlaced = placed;
			drawScale = placed ? scale : 1f;
			drawOffset = placed ? offset : Vector2.Zero;
		}

		internal void ObserveQuads(ReadOnlySpan<VertexPositionColorTexture> verts, Matrix transform, Rectangle viewport)
		{
			var screenSize = viewport.Size();
			for (int i = 0; i < verts.Length; i += 4) {
				if (verts[i].Color == Color.Transparent) continue;
				Vector2 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
				for (int j = i; j < i + 4; j++) {
					var pos = verts[j].Position;
					var point = Vector2.Transform(new Vector2(pos.X, pos.Y), transform);
					min = Vector2.Min(min, point);
					max = Vector2.Max(max, point);
				}
				if (!float.IsFinite(min.X) || !float.IsFinite(min.Y) || !float.IsFinite(max.X) || !float.IsFinite(max.Y)) continue;
				Vector2 nativeMin = drawingPlaced ? (min - drawOffset) / drawScale : min;
				Vector2 nativeMax = drawingPlaced ? (max - drawOffset) / drawScale : max;
				if (drawingPlaced && Quads.Count < 2048) {
					Vector2 pMin = Vector2.Max(min, Vector2.Zero);
					Vector2 pMax = Vector2.Min(max, screenSize);
					if (pMax.X > pMin.X && pMax.Y > pMin.Y) {
						int px = (int)MathF.Floor(pMin.X), py = (int)MathF.Floor(pMin.Y);
						Quads.Add(new Rectangle(px, py, (int)MathF.Ceiling(pMax.X) - px, (int)MathF.Ceiling(pMax.Y) - py));
					}
				}
				nativeMin = Vector2.Max(nativeMin, Vector2.Zero);
				nativeMax = Vector2.Min(nativeMax, screenSize);
				if (!(nativeMax.X > nativeMin.X && nativeMax.Y > nativeMin.Y)) continue;
				int left = (int)MathF.Floor(nativeMin.X), top = (int)MathF.Floor(nativeMin.Y);
				var bounds = new Rectangle(left, top, (int)MathF.Ceiling(nativeMax.X) - left, (int)MathF.Ceiling(nativeMax.Y) - top);
				measured = measured.IsEmpty ? bounds : Rectangle.Union(measured, bounds);
			}
		}

		internal void Finish(string layer, bool freezeNative)
		{
			int width = PlayerInput.RealScreenWidth, height = PlayerInput.RealScreenHeight;
			var screen = new Rectangle(0, 0, width, height);
			if (measured.IsEmpty || measured.Width <= 1 || measured.Height <= 1 || CoversViewport(measured, screen)) {
				LastVisible = -1;
				DrewPlaced = false;
				Quads.Clear();
				return;
			}
			// Keep the anchor stable during active touch/hover so cursor tooltips never shift buttons under a finger.
			if (Native.IsEmpty || MobileMenuSystem.DrawingEditorScene || !freezeNative) {
				Native = measured;
				ScreenWidth = width;
				ScreenHeight = height;
				UiScale = Main.UIScale;
			}
			LayerName = layer;
			LastVisible = observedFrame;
			DrawOrder = ++innoVaultDrawOrder;
			DrewPlaced = drawingPlaced;
			if (!registered)
				registered = ExternalUiLayoutRegistry.RegisterProfile(Id, "ModUI", Visible, Bounds, () => { }, canScale: true, displayName: DisplayName);
		}

		internal bool HitPlaced(Vector2 screen)
		{
			if (!DrewPlaced || Quads.Count == 0) return false;
			var point = new Point((int)MathF.Floor(screen.X), (int)MathF.Floor(screen.Y));
			for (int i = Quads.Count - 1; i >= 0; i--)
				if (Quads[i].Contains(point)) return true;
			return false;
		}
	}

	private static readonly FieldInfo innoVaultLayerDraw = typeof(LegacyGameInterfaceLayer).GetField("_drawMethod", BindingFlags.Instance | BindingFlags.NonPublic);

	internal static bool IsInnoVaultLayer(GameInterfaceLayer layer)
	{
		if (innoVaultAssembly == null || layer == null || string.IsNullOrEmpty(layer.Name)) return false;
		if (!layer.Name.StartsWith("UIHander: ", StringComparison.Ordinal)
			&& !layer.Name.StartsWith("UIHandler: ", StringComparison.Ordinal)) return false;
		if (layer is LegacyGameInterfaceLayer && innoVaultLayerDraw?.GetValue(layer) is Delegate draw
			&& draw.Method.DeclaringType?.Assembly == innoVaultAssembly) return true;
		return string.Equals(MobileMenuSystem.GetLayerModName(layer), "InnoVault", StringComparison.OrdinalIgnoreCase);
	}

	internal static void TransformInnoVaultBatch(SpriteBatch batch, ref Matrix transform)
	{
		if (!HasActiveInnoVaultTransform || batch != Main.spriteBatch) return;
		var current = activeVaultDraw;
		if (!current.Placed || batch.GraphicsDevice.GetRenderTargetsNoAllocEXT(null) != 0) return;
		if (transform == current.PlacedUi) return;
		if (transform == current.OriginalUi || transform == Matrix.Identity
			|| transform == Matrix.CreateScale(Main.UIScale, Main.UIScale, 1f)
			|| transform == Matrix.CreateScale(Main.UIScale))
			transform *= current.ScreenMatrix;
	}

	private static void NextInnoVaultFrame()
	{
		innoVaultDrawOrder = 0;
		innoVaultHasLayouts = false;
		if (innoVaultAssembly == null) return;
		var profile = MobileMenuSystem.InterfaceLayoutDraft ?? MobileJoystickConfig.Instance?.InterfaceLayout;
		if (profile?.ExternalElements == null) return;
		foreach (var id in profile.ExternalElements.Keys) {
			if (!id.Contains(InnoVaultKey, StringComparison.Ordinal)) continue;
			innoVaultHasLayouts = true;
			break;
		}
	}

	private static void FindInnoVaultPanels()
	{
		if (!BuiltinPatchSettings.Flag("touch-innovault", "panelInput")) return;
		if (ModLoader.TryGetMod("InnoVault", out var vault) && vault.Code != null)
			BindInnoVault(vault.Code);
	}

	internal static bool BindInnoVault(Assembly assembly)
	{
		UnloadInnoVaultPanels();
		if (assembly == null) return false;
		try {
			var handleType = assembly.GetType("InnoVault.UIHandles.UIHandle");
			var loaderType = assembly.GetType("InnoVault.UIHandles.UIHandleLoader");
			if (handleType == null || loaderType == null) return false;

			var activeProp = handleType.GetProperty("Active", Flags);
			var drawMethod = handleType.GetMethod("Draw", Flags, null, [typeof(SpriteBatch)], null);
			if (activeProp == null || drawMethod == null) return false;

			innoVaultActive = CompilePropertyGetter<bool>(activeProp);
			innoVaultMod = CompilePropertyGetter<Mod>(handleType.GetProperty("Mod", Flags));
			innoVaultIsOpen = CompilePropertyGetter<bool>(handleType.GetProperty("IsOpen", Flags));
			innoVaultOpenProgress = CompileOpenProgressGetter(handleType);
			innoVaultDraw = CompileVirtualDraw(handleType, drawMethod);
			if (innoVaultActive == null || innoVaultDraw == null) return false;

			BindVaultKeyField(loaderType, "keyLeftPressState", out getVaultLeftKey, out setVaultLeftKey);
			BindVaultKeyField(loaderType, "keyRightPressState", out getVaultRightKey, out setVaultRightKey);
			BindVaultKeyField(loaderType, "keyMiddlePressState", out getVaultMiddleKey, out setVaultMiddleKey);

			// InnoVault 2026-12+ moved the core loop to private UIHanderElementUpdateCore(UIHandle, float);
			// older releases run the same body directly in public UIHanderElementUpdate(UIHandle).
			var coreTwoArg = loaderType.GetMethod("UIHanderElementUpdateCore", Flags, null, [handleType, typeof(float)], null);
			var coreOneArg = coreTwoArg == null ? loaderType.GetMethod("UIHanderElementUpdate", Flags, null, [handleType], null) : null;
			var target = coreTwoArg ?? coreOneArg;
			if (target == null || !target.IsStatic) return false;

			var drawHook = new ILHook(target, il => {
				var cursor = new ILCursor(il);
				if (!cursor.TryGotoNext(MoveType.Before, i => i.OpCode == OpCodes.Callvirt
					&& i.Operand is MethodReference m && m.Name == "Draw" && m.Parameters.Count == 1
					&& m.Parameters[0].ParameterType.FullName == typeof(SpriteBatch).FullName))
					throw new MissingMethodException("UIHandle.Draw callsite");
				cursor.Remove();
				cursor.EmitDelegate<Action<object, SpriteBatch>>(DrawInnoVaultHandle);
			});
			innoVaultHooks.Add(drawHook);

			if (coreTwoArg != null) {
				var origType = typeof(Action<,>).MakeGenericType(handleType, typeof(float));
				var hookType = typeof(Action<,,>).MakeGenericType(origType, handleType, typeof(float));
				var wrapper = typeof(MobileExternalUiSystem).GetMethod(nameof(WrapInnoVaultCore), Flags).MakeGenericMethod(handleType);
				innoVaultHooks.Add(new Hook(coreTwoArg, wrapper.CreateDelegate(hookType)));
			} else {
				var origType = typeof(Action<>).MakeGenericType(handleType);
				var hookType = typeof(Action<,>).MakeGenericType(origType, handleType);
				var wrapper = typeof(MobileExternalUiSystem).GetMethod(nameof(WrapInnoVaultUpdate), Flags).MakeGenericMethod(handleType);
				innoVaultHooks.Add(new Hook(coreOneArg, wrapper.CreateDelegate(hookType)));
			}

			innoVaultAssembly = assembly;
			return true;
		} catch (Exception error) {
			UnloadInnoVaultPanels();
			MobileControlsSession.Logger.Warn("Could not bind InnoVault UIHandle layout", error);
			return false;
		}
	}

	private static Action<object, SpriteBatch> CompileVirtualDraw(Type handleType, MethodInfo drawMethod)
	{
		var handle = Expression.Parameter(typeof(object), "handle");
		var batch = Expression.Parameter(typeof(SpriteBatch), "batch");
		var call = Expression.Call(Expression.Convert(handle, handleType), drawMethod, batch);
		return Expression.Lambda<Action<object, SpriteBatch>>(call, handle, batch).Compile();
	}

	private static Func<object, float> CompileOpenProgressGetter(Type handleType)
	{
		var field = handleType.GetField("OpenProgress", Flags);
		if (field == null) return null;
		var target = Expression.Parameter(typeof(object), "handle");
		Expression owner = Expression.Field(Expression.Convert(target, handleType), field);
		Expression value;
		if (field.FieldType.GetProperty("Current", Flags) is { PropertyType: var pt } prop && pt == typeof(float))
			value = Expression.Property(owner, prop);
		else if (field.FieldType.GetField("Current", Flags) is { FieldType: var ft } cf && ft == typeof(float))
			value = Expression.Field(owner, cf);
		else return null;
		return Expression.Lambda<Func<object, float>>(value, target).Compile();
	}

	private static void BindVaultKeyField(Type loaderType, string name, out Func<int> getter, out Action<int> setter)
	{
		getter = null; setter = null;
		var field = loaderType.GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
		if (field == null || !field.FieldType.IsEnum) return;
		getter = Expression.Lambda<Func<int>>(Expression.Convert(Expression.Field(null, field), typeof(int))).Compile();
		var value = Expression.Parameter(typeof(int), "value");
		setter = Expression.Lambda<Action<int>>(Expression.Assign(Expression.Field(null, field), Expression.Convert(value, field.FieldType)), value).Compile();
	}

	private static string InnoVaultOwner(object handle)
	{
		var type = handle.GetType();
		if (innoVaultOwners.TryGetValue(type, out string cached)) return cached;
		string owner = null;
		try { owner = innoVaultMod?.Invoke(handle)?.Name; } catch { }
		if (string.IsNullOrEmpty(owner)) {
			var assembly = type.Assembly;
			foreach (var mod in ModLoader.Mods) {
				if (mod.Code == assembly && mod.Name != "ModLoader") { owner = mod.Name; break; }
			}
		}
		return innoVaultOwners[type] = owner;
	}

	private static string InnoVaultHandleId(object handle, string owner)
	{
		if (innoVaultIds.TryGetValue(handle, out string id)) return id;
		string fullName = handle.GetType().FullName ?? handle.GetType().Name;
		id = owner + InnoVaultKey + fullName;
		if (id.Length > 1024)
			id = owner + InnoVaultKey + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullName)), 0, 12);
		return innoVaultIds[handle] = id;
	}

	private static bool IsFullScreenVaultHandle(object handle)
	{
		var type = handle.GetType();
		if (!innoVaultFullScreenTypes.TryGetValue(type, out bool tagged)) {
			tagged = false;
			foreach (var iface in type.GetInterfaces()) {
				if (iface.Name == "IFullScreenUIHandle") { tagged = true; break; }
			}
			innoVaultFullScreenTypes[type] = tagged;
		}
		if (!tagged) return false;
		bool open = false;
		try {
			open = innoVaultIsOpen?.Invoke(handle) == true || (innoVaultOpenProgress?.Invoke(handle) ?? 0f) > .01f;
		} catch { }
		return open;
	}

	private static InnoVaultHandleState GetOrCreateVaultState(object handle, string owner)
	{
		string id = InnoVaultHandleId(handle, owner);
		if (!innoVaultHandles.TryGetValue(id, out var state)) {
			state = new InnoVaultHandleState(id, owner, handle.GetType().Name);
			innoVaultHandles.Add(id, state);
		}
		return state;
	}

	private static void WrapInnoVaultCore<T>(Action<T, float> next, T handle, float frames) where T : class
		=> RunInnoVaultHandle(handle, () => next(handle, frames));

	private static void WrapInnoVaultUpdate<T>(Action<T> next, T handle) where T : class
		=> RunInnoVaultHandle(handle, () => next(handle));

	private static void RunInnoVaultHandle(object handle, Action invoke)
	{
		if (inInnoVaultHandle || handle == null || Main.gameMenu || drawingUiLayer == null
			|| MobileJoystickConfig.Instance?.EnableMobileControls != true) {
			invoke();
			return;
		}
		string owner = InnoVaultOwner(handle);
		if (owner == null) { invoke(); return; }
		if (MobileMenuSystem.DrawingModLayout && !MobileMenuSystem.EditingMod(owner)) return;
		if (!innoVaultActive(handle)) { invoke(); return; }

		bool dedicated = MobileOverhaulIconLayout.Handles(handle.GetType().FullName);
		bool fullScreen = IsFullScreenVaultHandle(handle);
		InnoVaultHandleState state = !dedicated && !fullScreen ? GetOrCreateVaultState(handle, owner) : null;
		float scale = 1f;
		Vector2 offset = Vector2.Zero;
		bool placed = state != null && state.TryTransform(out scale, out offset);

		bool editorScene = MobileMenuSystem.DrawingEditorScene;
		var touch = layerSample ?? MobileModPopupTouch.Current;
		bool blockedByOtherHandle = !editorScene && touch is { Custom.HandleId: { } targetId }
			&& (state == null || targetId != state.Id);

		inInnoVaultHandle = true;
		var previousDraw = activeVaultDraw;
		activeVaultDraw = state != null ? new ActiveVaultDraw { State = state, Placed = placed, Scale = scale, Offset = offset } : default;
		using var pointer = new VaultPointerScope(editorScene || blockedByOtherHandle, placed, scale, offset, layerSample.HasValue);
		bool wasInterface = Main.LocalPlayer?.mouseInterface == true;
		try {
			invoke();
		} finally {
			bool interacted = !wasInterface && Main.LocalPlayer?.mouseInterface == true;
			if (state != null && activeVaultDraw.State == state && drawFinished)
				state.Finish(drawingUiLayer, MobileModPopupTouch.Captured || interacted);
			drawFinished = false;
			activeVaultDraw = previousDraw;
			HasActiveInnoVaultTransform = previousDraw.Placed;
			inInnoVaultHandle = false;
		}
	}

	[ThreadStatic] private static bool drawFinished;

	private static void DrawInnoVaultHandle(object handle, SpriteBatch batch)
	{
		var current = activeVaultDraw;
		var state = current.State;
		if (state == null || batch == null || batch != Main.spriteBatch || (!MobileMenuSystem.DrawingModLayout && !current.Placed && ExternalUiLayoutRegistry.Layout(state.Id) == null)) {
			innoVaultDraw(handle, batch);
			return;
		}
		if (!MobileItemDrawing.Begun(batch) || !MobileSpriteLayerLayout.EnsureQuadCapture(includeImmediate: true)) {
			innoVaultDraw(handle, batch);
			return;
		}

		var originalTransform = MobileItemDrawing.Transform(batch);
		var originalUi = Main.UIScaleMatrix;
		var savedSort = MobileItemDrawing.Sort(batch);
		var savedBlend = MobileItemDrawing.Blend(batch);
		var savedSampler = MobileItemDrawing.Sampler(batch);
		var savedDepth = MobileItemDrawing.Depth(batch);
		var savedRaster = MobileItemDrawing.Rasterizer(batch);
		var savedEffect = MobileItemDrawing.BatchEffect(batch);
		var screenMatrix = current.Placed
			? Matrix.CreateScale(current.Scale, current.Scale, 1f) * Matrix.CreateTranslation(current.Offset.X, current.Offset.Y, 0f)
			: Matrix.Identity;
		var placedTransform = current.Placed ? originalTransform * screenMatrix : originalTransform;
		var placedUi = current.Placed ? originalUi * screenMatrix : originalUi;

		// Flush any prior UIHandle's sprites before installing the observer.
		MobileItemDrawing.RestartWithTransform(batch, placedTransform);
		current.OriginalUi = originalUi;
		current.PlacedUi = placedUi;
		current.ScreenMatrix = screenMatrix;
		activeVaultDraw = current;
		HasActiveInnoVaultTransform = current.Placed;
		if (current.Placed) MobileItemDrawing.UiMatrix(null) = placedUi;

		state.BeginDraw(current.Placed, current.Scale, current.Offset);
		var previousObserver = MobileSpriteLayerLayout.SetQuadObserver(state.ObserveQuads);
		try {
			innoVaultDraw(handle, batch);
			drawFinished = true;
		} finally {
			try {
				if (MobileItemDrawing.Begun(batch))
					MobileItemDrawing.RestartWithTransform(batch, originalTransform);
				else
					batch.Begin(savedSort, savedBlend, savedSampler, savedDepth, savedRaster, savedEffect, originalTransform);
			} finally {
				MobileSpriteLayerLayout.SetQuadObserver(previousObserver);
				if (current.Placed) MobileItemDrawing.UiMatrix(null) = originalUi;
				HasActiveInnoVaultTransform = false;
			}
		}
	}

	private readonly struct VaultPointerScope : IDisposable
	{
		private readonly bool restoreMouse, restoreKeys, restoreTriggers;
		private readonly int x, y, lastX, lastY, inputX, inputY;
		private readonly int leftKey, rightKey, middleKey;
		private readonly bool trigCur, trigOld, trigPress, trigRel;
		private readonly bool mouseLeft, mouseRight, mouseLeftRel, mouseRightRel;
		private readonly MouseState mouseInfo, mouseInfoOld;
		private readonly MobileModPopupTouch.PointerScope.LayerCoordinates layerCoords;

		internal VaultPointerScope(bool mask, bool placed, float scale, Vector2 offset, bool touchActive)
		{
			restoreMouse = restoreKeys = restoreTriggers = false;
			x = y = lastX = lastY = inputX = inputY = 0;
			leftKey = rightKey = middleKey = 0;
			trigCur = trigOld = trigPress = trigRel = false;
			mouseLeft = mouseRight = mouseLeftRel = mouseRightRel = false;
			mouseInfo = mouseInfoOld = default;
			layerCoords = default;

			if (!Program.IsMainThread) return;
			if (mask) {
				restoreMouse = restoreTriggers = true;
				x = Main.mouseX; y = Main.mouseY; lastX = Main.lastMouseX; lastY = Main.lastMouseY;
				inputX = PlayerInput.MouseX; inputY = PlayerInput.MouseY;
				mouseInfo = PlayerInput.MouseInfo; mouseInfoOld = PlayerInput.MouseInfoOld;
				mouseLeft = Main.mouseLeft; mouseRight = Main.mouseRight;
				mouseLeftRel = Main.mouseLeftRelease; mouseRightRel = Main.mouseRightRelease;
				var triggers = PlayerInput.Triggers;
				trigCur = triggers.Current.MouseLeft; trigOld = triggers.Old.MouseLeft;
				trigPress = triggers.JustPressed.MouseLeft; trigRel = triggers.JustReleased.MouseLeft;

				Main.mouseX = Main.mouseY = Main.lastMouseX = Main.lastMouseY = -10000;
				PlayerInput.MouseX = PlayerInput.MouseY = -10000;
				PlayerInput.MouseInfo = MobileMouseButtons.WithUiPointer(mouseInfo, new Vector2(-10000f), false);
				PlayerInput.MouseInfoOld = MobileMouseButtons.WithUiPointer(mouseInfoOld, new Vector2(-10000f), false);
				Main.mouseLeft = Main.mouseRight = Main.mouseLeftRelease = Main.mouseRightRelease = false;
				triggers.Current.MouseLeft = triggers.Old.MouseLeft = triggers.JustPressed.MouseLeft = triggers.JustReleased.MouseLeft = false;

				if (getVaultLeftKey != null && setVaultLeftKey != null) {
					restoreKeys = true;
					leftKey = getVaultLeftKey();
					rightKey = getVaultRightKey?.Invoke() ?? 0;
					middleKey = getVaultMiddleKey?.Invoke() ?? 0;
					setVaultLeftKey(0);
					setVaultRightKey?.Invoke(0);
					setVaultMiddleKey?.Invoke(0);
				}
				return;
			}

			if (placed && Main.UIScale > 0f) {
				restoreMouse = true;
				x = Main.mouseX; y = Main.mouseY; lastX = Main.lastMouseX; lastY = Main.lastMouseY;
				inputX = PlayerInput.MouseX; inputY = PlayerInput.MouseY;
				mouseInfo = PlayerInput.MouseInfo; mouseInfoOld = PlayerInput.MouseInfoOld;
				float ui = Main.UIScale;
				if (MobileMouseButtons.ScopedUiMouse.HasValue) {
					layerCoords = new MobileModPopupTouch.PointerScope.LayerCoordinates(offset, scale, ui);
				} else {
					Vector2 shift = offset / ui;
					Main.mouseX = (int)MathF.Round((x - shift.X) / scale);
					Main.mouseY = (int)MathF.Round((y - shift.Y) / scale);
					Main.lastMouseX = (int)MathF.Round((lastX - shift.X) / scale);
					Main.lastMouseY = (int)MathF.Round((lastY - shift.Y) / scale);
					Vector2 now = (new Vector2(inputX, inputY) - offset) / scale;
					PlayerInput.MouseX = (int)MathF.Round(now.X);
					PlayerInput.MouseY = (int)MathF.Round(now.Y);
					Vector2 infoNow = (new Vector2(mouseInfo.X, mouseInfo.Y) - offset) / scale;
					Vector2 infoOld = (new Vector2(mouseInfoOld.X, mouseInfoOld.Y) - offset) / scale;
					PlayerInput.MouseInfo = MobileMouseButtons.WithUiPointer(mouseInfo, infoNow, mouseInfo.LeftButton == ButtonState.Pressed);
					PlayerInput.MouseInfoOld = MobileMouseButtons.WithUiPointer(mouseInfoOld, infoOld, mouseInfoOld.LeftButton == ButtonState.Pressed);
				}
			}

			// UIHandleLoader.UpdateKeyState ran during ModifyInterfaceLayers before PointerScope activated.
			// Mirror the active touch edge into keyLeftPressState so UIHandles receive direct taps cleanly.
			if (touchActive && getVaultLeftKey != null && setVaultLeftKey != null) {
				restoreKeys = true;
				leftKey = getVaultLeftKey();
				rightKey = getVaultRightKey?.Invoke() ?? 0;
				middleKey = getVaultMiddleKey?.Invoke() ?? 0;
				var triggers = PlayerInput.Triggers;
				int synced = triggers.JustPressed.MouseLeft ? 1
					: triggers.JustReleased.MouseLeft ? 2
					: triggers.Current.MouseLeft ? 3 : 0;
				setVaultLeftKey(synced);
			}
		}

		public void Dispose()
		{
			if (restoreKeys) {
				setVaultLeftKey?.Invoke(leftKey);
				setVaultRightKey?.Invoke(rightKey);
				setVaultMiddleKey?.Invoke(middleKey);
			}
			layerCoords.Dispose();
			if (restoreTriggers) {
				var triggers = PlayerInput.Triggers;
				triggers.Current.MouseLeft = trigCur; triggers.Old.MouseLeft = trigOld;
				triggers.JustPressed.MouseLeft = trigPress; triggers.JustReleased.MouseLeft = trigRel;
				Main.mouseLeft = mouseLeft; Main.mouseRight = mouseRight;
				Main.mouseLeftRelease = mouseLeftRel; Main.mouseRightRelease = mouseRightRel;
			}
			if (restoreMouse) {
				Main.mouseX = x; Main.mouseY = y;
				Main.lastMouseX = lastX; Main.lastMouseY = lastY;
				PlayerInput.MouseX = inputX; PlayerInput.MouseY = inputY;
				PlayerInput.MouseInfo = mouseInfo; PlayerInput.MouseInfoOld = mouseInfoOld;
			}
		}
	}

	private static MobileModPopupTouch.Route? PlacedInnoVaultAt(Vector2 screen, int minLayer = -1)
	{
		if (!innoVaultHasLayouts || Main.gameMenu || Main.hideUI || Main.mapFullscreen || MobileMenuSystem.DrawingEditorScene) return null;
		MobileModPopupTouch.Route? found = null;
		int highest = minLayer - 1, topOrder = -1;
		foreach (var state in innoVaultHandles.Values) {
			if (!state.DrewPlaced || state.LayerName == null
				|| state.LastVisible != observedFrame && (state.LastVisible != observedFrame - 1 || finishedLayers.Contains(state.LayerName))
				|| !layerOrder.TryGetValue(state.LayerName, out int z) || z < highest || (z == highest && state.DrawOrder <= topOrder)
				|| ExternalUiLayoutRegistry.Layout(state.Id) == null
				|| !state.HitPlaced(screen)) continue;
			found = new(state.LayerName, state.ModName, null, state.Id);
			highest = z;
			topOrder = state.DrawOrder;
		}
		return found;
	}

	private static bool HitsInnoVaultHandle(Vector2 screen, int minLayer = -1)
		=> PlacedInnoVaultAt(screen, minLayer).HasValue;

	private static void ClearInnoVaultLayouts()
	{
		foreach (var id in innoVaultHandles.Keys) ExternalUiLayoutRegistry.Remove(id);
		innoVaultHandles.Clear();
		innoVaultIds.Clear();
		HasActiveInnoVaultTransform = false;
		activeVaultDraw = default;
		drawFinished = false;
	}

	private static void UnloadInnoVaultPanels()
	{
		for (int i = innoVaultHooks.Count - 1; i >= 0; i--) innoVaultHooks[i].Dispose();
		innoVaultHooks.Clear();
		ClearInnoVaultLayouts();
		innoVaultFullScreenTypes.Clear();
		innoVaultOwners.Clear();
		innoVaultAssembly = null;
		innoVaultHasLayouts = false;
		innoVaultActive = innoVaultIsOpen = null;
		innoVaultOpenProgress = null;
		innoVaultMod = null;
		innoVaultDraw = null;
		getVaultLeftKey = getVaultRightKey = getVaultMiddleKey = null;
		setVaultLeftKey = setVaultRightKey = setVaultMiddleKey = null;
	}
}
