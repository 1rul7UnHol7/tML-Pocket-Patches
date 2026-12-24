using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.GameInput;
using Terraria.ModLoader;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	private static Hook silkyInputHook;
	[ThreadStatic] private static bool dispatchingSilkyPointer;
	private static readonly ConditionalWeakTable<object, DrawCoordinates> silkyCoordinates = new();
	private sealed class DrawCoordinates
	{
		internal Matrix Matrix = Matrix.Identity, Inverse = Matrix.Identity;
	}
	private static readonly List<IDisposable> silkyLayoutHooks = new();
	private static readonly Dictionary<string, SilkyPlacement> silkyPlacements = new(StringComparer.Ordinal);
	private static readonly Dictionary<object, SilkyPlacement> silkyByUi = new(ReferenceEqualityComparer.Instance);
	private static readonly List<ExternalUiBounds> silkyMeasurement = new();
	private static Func<object, object> silkyViewUi;
	private static MethodInfo silkyBaseDraw, silkyTargetDraw;

	private sealed class SilkyPlacement(string id)
	{
		internal Rectangle Native;
		internal object Ui;
		internal int Seen = -1;
		internal float DrawScale;

		internal LegacyUiTransform Transform()
		{
			if (Main.gameMenu || MobileJoystickConfig.Instance?.EnableMobileControls != true || Native.IsEmpty
				|| ExternalUiLayoutRegistry.Layout(id) is not { } layout || DrawScale <= 0) return LegacyUiTransform.Identity;
			var screen = new Vector2(PlayerInput.RealScreenWidth, PlayerInput.RealScreenHeight);
			float scale = Math.Clamp(layout.Scale, .5f, 2f);
			Vector2 half = Vector2.Min(screen, Native.Size() * scale) * .5f;
			var center = Vector2.Clamp(new Vector2(layout.CenterX, layout.CenterY) * screen, half, screen - half);
			Vector2 originalCenter = Native.Location.ToVector2() + Native.Size() * .5f;
			return new(scale, (center - originalCenter * scale) / DrawScale);
		}

		internal Rectangle Bounds()
		{
			var transform = Transform();
			var corner = Native.Location.ToVector2() * transform.Scale + transform.Offset * DrawScale;
			return ScreenBounds(corner.X, corner.Y, Native.Width * transform.Scale, Native.Height * transform.Scale, 1f);
		}
	}

	private static Rectangle SilkyScreenBounds(Vector4 box, LegacyUiTransform transform)
	{
		var position = transform.Place(new Vector2(box.X, box.Y));
		return ScreenBounds(position.X, position.Y, box.Z * transform.Scale, box.W * transform.Scale, MobileUiScale.EffectiveModScale);
	}

	private static SilkyPlacement ObserveSilkyLayout(object ui, object root, string owner, string layer, Rectangle screen)
	{
		if (owner == null || silkyLayoutHooks.Count == 0 || silkyBoundsRect == null || silkyGetElement == null) return null;
		Type type = root.GetType();
		// Consumers that replace the compositing pipeline can still use the sprite layer adapter.
		if (type.GetMethod("HandleDraw", Flags)?.DeclaringType != silkyBaseDraw.DeclaringType
			|| type.GetMethod("DrawWithRenderTarget", Flags)?.DeclaringType != silkyTargetDraw.DeclaringType) return null;
		var native = SilkyScreenBounds(silkyBoundsRect(root), LegacyUiTransform.Identity);
		if (CoversViewport(native, screen)) {
			silkyMeasurement.Clear();
			CollectSilkyChildren(silkyMeasurement, root, layer, MobileUiScale.EffectiveModScale, screen, owner, LegacyUiTransform.Identity);
			native = Rectangle.Empty;
			foreach (var child in silkyMeasurement) native = native.IsEmpty ? child.Bounds : Rectangle.Union(native, child.Bounds);
		}
		if (native.Width <= 1 || native.Height <= 1) return null;
		string id = owner + ".Silky/" + type.FullName;
		if (!silkyPlacements.TryGetValue(id, out var panel)) {
			panel = new SilkyPlacement(id) { Native = native, DrawScale = MobileUiScale.EffectiveModScale };
			if (!ExternalUiLayoutRegistry.RegisterProfile(id, "ModUI", () => panel.Seen == observedFrame,
				panel.Bounds, () => { }, true, layer)) return null;
			silkyPlacements.Add(id, panel);
		}
		if (panel.Ui != ui) {
			if (panel.Ui != null) silkyByUi.Remove(panel.Ui);
			silkyByUi[ui] = panel;
			panel.Ui = ui;
		}
		panel.Native = native;
		// Preserve the mod layer's coordinate scale when drawing has finished.
		panel.DrawScale = MobileUiScale.EffectiveModScale;
		panel.Seen = observedFrame;
		return panel;
	}

	private static bool HasSavedSilkyLayout(Terraria.UI.GameInterfaceLayer layer)
	{
		return silkyLayerType?.IsInstanceOfType(layer) == true && silkyUi?.Invoke(layer) is { } ui
			&& SilkyTransform(ui) != LegacyUiTransform.Identity;
	}

	private static LegacyUiTransform SilkyTransform(object ui) => ui != null && silkyByUi.TryGetValue(ui, out var panel)
		? panel.Transform() : LegacyUiTransform.Identity;

	private static Vector2 SilkyLocalPoint(object ui, Vector2 point)
	{
		var transform = SilkyTransform(ui);
		return (point - transform.Offset) / transform.Scale;
	}

	private static void RememberSilkyMatrix(object ui, Matrix matrix)
	{
		var coords = silkyCoordinates.GetOrCreateValue(ui);
		if (coords.Matrix == matrix) return;
		float determinant = matrix.Determinant();
		if (!float.IsFinite(determinant) || determinant == 0f) {
			silkyCoordinates.Remove(ui);
			return;
		}
		coords.Matrix = matrix;
		coords.Inverse = Matrix.Invert(matrix);
	}

	private static Vector2 SilkyScreenPoint(object ui, Vector2 screen)
	{
		// The placement is composed after the framework's own draw matrix.
		// Undo it in screen pixels first, including for a matrix with a translated origin.
		float pixels = silkyByUi.TryGetValue(ui, out var panel) && panel.DrawScale > 0f
			? panel.DrawScale : MobileUiScale.EffectiveModScale;
		var transform = SilkyTransform(ui);
		var native = (screen - transform.Offset * pixels) / transform.Scale;
		return silkyCoordinates.TryGetValue(ui, out var coords)
			? Vector2.Transform(native, coords.Inverse) : native / pixels;
	}

	private static Vector2 SilkyEventPoint(Vector2 position, object source)
	{
		if (source == null || silkyViewUi(source) is not { } ui) return position;
		return dispatchingSilkyPointer && silkyCoordinates.TryGetValue(ui, out _)
			? SilkyScreenPoint(ui, SilkyScreenPointer(ui))
			: SilkyLocalPoint(ui, position);
	}

	private static Vector2 SilkyHitPoint(Vector2 point, object ui)
	{
		var owner = MobileModPopupTouch.Current?.SilkyUi;
		if (owner != null && !ReferenceEquals(owner, ui)) return new Vector2(-10000f);
		if (dispatchingSilkyPointer && silkyCoordinates.TryGetValue(ui, out _))
			return SilkyScreenPoint(ui, SilkyScreenPointer(ui));
		// HitTest has applied this layer's draw matrix. The manager's argument
		// still uses the zoom at which it sampled the mouse before visiting layers.
		if (owner != null || dispatchingSilkyPointer)
			point = new Vector2(Main.mouseX, Main.mouseY);
		return SilkyLocalPoint(ui, point);
	}

	private static Vector2 SilkyScreenPointer(object ui) =>
		MobileModPopupTouch.Current is { } sample && ReferenceEquals(sample.SilkyUi, ui)
			? sample.Point : MobileModPopupTouch.PointerScope.ScreenPosition;

	private static int silkyPressTraceCount;
	private static void HookSilkyLeftEvent(ILCursor cursor, Type view, Type mouseEvent, string name)
	{
		var method = view.GetMethod(name, [mouseEvent]);
		cursor.GotoNext(MoveType.Before, i => i.MatchCallvirt(method));
		// Preserve virtual dispatch, including bubbling from the thumb or track to its slider.
		var target = Expression.Parameter(typeof(object));
		var argument = Expression.Parameter(typeof(object));
		var invoke = Expression.Lambda<Action<object, object>>(Expression.Call(Expression.Convert(target, view),
			method, Expression.Convert(argument, mouseEvent)), target, argument).Compile();
		cursor.Remove();
		cursor.EmitDelegate<Action<object, object>>((element, evt) => {
			var ui = silkyViewUi(element);
			if (!dispatchingSilkyPointer || ui == null || !silkyCoordinates.TryGetValue(ui, out _)) {
				invoke(element, evt);
				return;
			}
			int x = Main.mouseX, y = Main.mouseY, lastX = Main.lastMouseX, lastY = Main.lastMouseY;
			try {
				MapSilkyDrawPointer(ui);
				if (name == "OnLeftMouseDown" && silkyPressTraceCount < 48 && MobileModPopupTouch.Current is { } sample) {
					silkyPressTraceCount++;
					Console.WriteLine($"[SilkyTouch] down screen={sample.Point} local={Main.MouseScreen} target={element.GetType().FullName} inventory={Main.playerInventory}");
				}
				invoke(element, evt);
			} finally {
				Main.mouseX = x; Main.mouseY = y; Main.lastMouseX = lastX; Main.lastMouseY = lastY;
			}
		});
	}

	private static void LoadSilkyLayout(Mod mod, Type ui, Type root)
	{
		// Silky dispatches its events before Main.UpdateUIStates calls the mod UI update loop.
		// Share that tick's pointer sample across hit testing, event callbacks and element updates.
		var manager = mod.Code.GetType("SilkyUIFramework.SilkyUIManager");
		try {
			if (manager?.GetMethod("Update", [typeof(GameTime)]) is { IsStatic: false } update && update.ReturnType == typeof(void)) {
				var callback = typeof(MobileExternalUiSystem).GetMethod(nameof(UpdateSilkyManager), Flags).MakeGenericMethod(manager);
				var original = typeof(Action<,>).MakeGenericType(manager, typeof(GameTime));
				silkyInputHook = new Hook(update, callback.CreateDelegate(typeof(Action<,,>).MakeGenericType(original, manager, typeof(GameTime))));
			}
		} catch (Exception error) { MobileControlsSession.Logger.Warn("Could not bind SilkyUI input", error); }
		try {
			Type view = mod.Code.GetType("SilkyUIFramework.Elements.UIView", true);
			var mouseEvent = mod.Code.GetType("SilkyUIFramework.UIMouseEvent", true);
			silkyViewUi = CompilePropertyGetter<object>(view.GetProperty("SilkyUI"));
			if (silkyViewUi == null) throw new MissingMemberException("UIView.SilkyUI");
			silkyBaseDraw = root.GetMethod("HandleDraw", Flags);
			silkyTargetDraw = root.GetMethod("DrawWithRenderTarget", Flags);
			// Use the framework's final screen-space composite. Its native layout, SDF elements,
			// nested scissor rectangles and blur sampling remain in the same coordinate system.
			silkyLayoutHooks.Add(new ILHook(silkyBaseDraw, PatchSilkyUseTarget));
			silkyLayoutHooks.Add(new ILHook(silkyTargetDraw, il => {
				PatchSilkyUseTarget(il);
				var c = new ILCursor(il);
				c.GotoNext(MoveType.After, i => i.MatchLdfld(root, "RenderTargetMatrix"));
				c.Emit(OpCodes.Ldarg_0);
				c.EmitDelegate<Func<Matrix, object, Matrix>>((matrix, body) => {
					var t = SilkyTransform(silkyViewUi(body));
					return matrix * Matrix.CreateScale(t.Scale, t.Scale, 1f)
						* Matrix.CreateTranslation(t.Offset.X * MobileUiScale.EffectiveModScale, t.Offset.Y * MobileUiScale.EffectiveModScale, 0f);
				});
			}));
			// HitTest's argument and UIMouseEvent's captured point are independent of Main.mouseX/Y.
			silkyLayoutHooks.Add(new ILHook(ui.GetMethod("HitTest", [typeof(Vector2)]), il => {
				var c = new ILCursor(il);
				c.GotoNext(MoveType.Before, i => i.Operand is MethodReference m && m.Name == "GetElementAt");
				c.Emit(OpCodes.Ldarg_0);
				c.EmitDelegate<Func<Vector2, object, Vector2>>(SilkyHitPoint);
			}));
			silkyLayoutHooks.Add(new ILHook(mouseEvent.GetConstructor([view, typeof(Vector2)]), il => {
				var c = new ILCursor(il);
				c.GotoNext(MoveType.Before, i => i.MatchStfld(mouseEvent, "<MousePosition>k__BackingField"));
				c.Emit(OpCodes.Ldarg_1);
				c.EmitDelegate<Func<Vector2, object, Vector2>>(SilkyEventPoint);
			}));
			var inputState = mod.Code.GetType("SilkyUIFramework.SilkyUIInputState", true);
			silkyLayoutHooks.Add(new ILHook(inputState.GetMethod("HandleMouseDown", Flags), il =>
				HookSilkyLeftEvent(new ILCursor(il), view, mouseEvent, "OnLeftMouseDown")));
			silkyLayoutHooks.Add(new ILHook(inputState.GetMethod("HandleMouseUp", Flags), il => {
				var c = new ILCursor(il);
				HookSilkyLeftEvent(c, view, mouseEvent, "OnLeftMouseUp");
				HookSilkyLeftEvent(c, view, mouseEvent, "OnLeftMouseClick");
			}));
			// Preserve screen dimensions from the framework's SetZoom, then remap the mouse
			// before it updates dragging, sliders and text selection.
			silkyLayoutHooks.Add(new ILHook(ui.GetMethod("Draw", [typeof(GameTime), typeof(SpriteBatch)]), il => {
				var c = new ILCursor(il);
				c.GotoNext(MoveType.After, i => i.Operand is MethodReference m && m.Name == "SetZoom"
					&& m.DeclaringType.FullName == "SilkyUIFramework.Helper.PlayerInputHelper");
				c.Emit(OpCodes.Ldarg_0);
				c.EmitDelegate<Action<object>>(MapSilkyDrawPointer);
			}));
			HookSilkyUpdate(ui, "Draw", nameof(DrawSilkyUi), typeof(Action<,,>), typeof(Action<,,,>), [typeof(GameTime), typeof(SpriteBatch)]);
			HookSilkyUpdate(ui, "Update", nameof(UpdateSilkyUi), typeof(Action<,>), typeof(Action<,,>), [typeof(GameTime)]);
		}
		catch (Exception error) {
			UnloadSilkyLayout();
			MobileControlsSession.Logger.Warn("Could not bind SilkyUI layout", error);
		}
	}

	private static void PatchSilkyUseTarget(ILContext il)
	{
		var c = new ILCursor(il);
		c.GotoNext(MoveType.After, i => i.Operand is MethodReference m && m.Name == "get_UseRenderTarget");
		c.Emit(OpCodes.Ldarg_0);
		c.EmitDelegate<Func<bool, object, bool>>((useTarget, body) => useTarget || SilkyTransform(silkyViewUi(body)) != LegacyUiTransform.Identity);
	}

	private static void HookSilkyUpdate(Type ui, string name, string wrapper, Type originalType, Type hookType, Type[] parameters)
	{
		Type[] args = [ui, .. parameters];
		Type original = originalType.MakeGenericType(args);
		var callback = typeof(MobileExternalUiSystem).GetMethod(wrapper, Flags).MakeGenericMethod(ui);
		silkyLayoutHooks.Add(new Hook(ui.GetMethod(name, parameters), callback.CreateDelegate(hookType.MakeGenericType([original, .. args]))));
	}

	private static void MapSilkyDrawPointer(object ui)
	{
		if (!Main.gameMenu && MobileJoystickConfig.Instance?.EnableMobileControls == true && silkyCoordinates.TryGetValue(ui, out _)) {
			var screen = SilkyScreenPointer(ui);
			var previous = MobileModPopupTouch.PointerScope.LastScreenPosition;
			if (MobileModPopupTouch.Current is { } sample && ReferenceEquals(sample.SilkyUi, ui)) {
				previous = sample.Phase is MobileModPopupTouch.Phase.Hold or MobileModPopupTouch.Phase.Up
					&& MobileModPopupTouch.Previous is { } prior && ReferenceEquals(prior.SilkyUi, ui) ? prior.Point : screen;
			}
			var point = SilkyScreenPoint(ui, screen);
			var last = SilkyScreenPoint(ui, previous);
			Main.mouseX = (int)point.X; Main.mouseY = (int)point.Y;
			Main.lastMouseX = (int)last.X; Main.lastMouseY = (int)last.Y;
			return;
		}
		var t = SilkyTransform(ui);
		if (t == LegacyUiTransform.Identity) return;
		Main.mouseX = (int)MathF.Round((Main.mouseX - t.Offset.X) / t.Scale);
		Main.mouseY = (int)MathF.Round((Main.mouseY - t.Offset.Y) / t.Scale);
		Main.lastMouseX = (int)MathF.Round((Main.lastMouseX - t.Offset.X) / t.Scale);
		Main.lastMouseY = (int)MathF.Round((Main.lastMouseY - t.Offset.Y) / t.Scale);
	}

	private static void UpdateSilkyManager<T>(Action<T, GameTime> next, T manager, GameTime time) where T : class
	{
		// InputState caches Main.mouseX/Y before any SilkyUI.HitTest calls SetZoom.
		// Hover and mouse-button events also run on frames with no captured touch.
		bool mobileUi = !Main.gameMenu && MobileJoystickConfig.Instance?.EnableMobileControls == true;
		using var scale = new MobileUiScale.ModScope(mobileUi);
		var sample = MobileModPopupTouch.Current;
		// CreateWand already received its native events in the touch update. Keep hover and dragging coordinates.
		if (sample is { } tap && IsCreateWandUi(tap.SilkyUi)) sample = tap with { Phase = MobileModPopupTouch.Phase.Hover };
		using var pointer = new MobileModPopupTouch.PointerScope(sample, MobileUiScale.EffectiveModScale, null, customPanel: true, silky: true);
		bool previous = dispatchingSilkyPointer;
		dispatchingSilkyPointer = mobileUi;
		try { next(manager, time); }
		finally { dispatchingSilkyPointer = previous; }
	}

	private static void DrawSilkyUi<T>(Action<T, GameTime, SpriteBatch> next, T ui, GameTime time, SpriteBatch batch) where T : class
	{
		RememberSilkyMatrix(ui, MobileItemDrawing.Transform(batch));
		bool owner = ReferenceEquals(MobileModPopupTouch.Current?.SilkyUi, ui);
		using var pointer = new MobileModPopupTouch.PointerScope(true, MobileUiScale.EffectiveModScale, customPanel: owner, silky: true);
		int x = Main.mouseX, y = Main.mouseY, lastX = Main.lastMouseX, lastY = Main.lastMouseY;
		try { next(ui, time, batch); }
		finally {
			Main.mouseX = x; Main.mouseY = y;
			Main.lastMouseX = lastX; Main.lastMouseY = lastY;
		}
	}

	private static void UpdateSilkyUi<T>(Action<T, GameTime> next, T ui, GameTime time) where T : class
	{
		if (dispatchingSilkyPointer && silkyCoordinates.TryGetValue(ui, out _)) {
			int x = Main.mouseX, y = Main.mouseY, lastX = Main.lastMouseX, lastY = Main.lastMouseY;
			try {
				MapSilkyDrawPointer(ui);
				next(ui, time);
			} finally {
				Main.mouseX = x; Main.mouseY = y;
				Main.lastMouseX = lastX; Main.lastMouseY = lastY;
			}
			return;
		}
		var t = SilkyTransform(ui);
		if (t == LegacyUiTransform.Identity) { next(ui, time); return; }
		using var pointer = t.MapPointer();
		next(ui, time);
	}

	private static void UnloadSilkyLayout()
	{
		foreach (var hook in silkyLayoutHooks) hook.Dispose();
		foreach (var id in silkyPlacements.Keys) ExternalUiLayoutRegistry.Remove(id);
		silkyPlacements.Clear(); silkyByUi.Clear(); silkyMeasurement.Clear(); silkyLayoutHooks.Clear();
		silkyCoordinates.Clear();
		silkyPressTraceCount = 0;
		silkyViewUi = null;
		silkyBaseDraw = silkyTargetDraw = null;
	}
}
