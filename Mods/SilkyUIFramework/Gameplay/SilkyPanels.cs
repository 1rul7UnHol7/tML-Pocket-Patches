using MobileLauncher.Patches;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;
using Terraria.UI;

namespace MobileJoystick;

public sealed partial class MobileExternalUiSystem
{
	private static List<(object Ui, string Name)> visibleSilkyPanels = new(), drawingSilkyPanels = new();
	private static readonly Dictionary<object, int> silkyLayerOrder = new(ReferenceEqualityComparer.Instance);
	private static readonly HashSet<object> finishedSilkyUis = new(ReferenceEqualityComparer.Instance);
	private static int silkyPickTraceCount;

	internal static void TraceSilkyPress(Vector2 screen, int finger)
	{
		if (silkyPickTraceCount >= 48) return;
		foreach (var (ui, _) in drawingSilkyPanels) {
			var root = silkyRoot?.Invoke(ui);
			if (root?.GetType().FullName != "ImproveGame.Modules.InfiniteBuff.UserInterface.InfiniteBuffController"
				|| silkyEnabled?.Invoke(root) != true) continue;
			var local = SilkyScreenPoint(ui, screen);
			var hit = silkyGetElement?.Invoke(root, local);
			silkyPickTraceCount++;
			Console.WriteLine($"[SilkyTouch] pick screen={screen} local={local} hit={hit?.GetType().Name ?? "-"} front={ReferenceEquals(FrontmostSilkyUi(screen), ui)} inventoryOwner={MobileInventorySystem.OwnsContact(finger)} buttonOwner={MobileJoystickInput.ButtonOwnsContact(finger)} stickOwner={MobileJoystickInput.IsStickFinger(finger)}");
			break;
		}
	}

	internal static bool IsOpenSilkyPanel(GameInterfaceLayer layer) => SilkyLayerUi(layer) is { } ui
		&& silkyRoot?.Invoke(ui) is { } root && silkyEnabled?.Invoke(root) == true && silkyInteractable?.Invoke(root) == true;

	private static object SilkyLayerUi(GameInterfaceLayer layer) => layer.Active && silkyLayerType?.IsInstanceOfType(layer) == true ? silkyUi?.Invoke(layer) : null;
	private static Type silkyLayerType, silkyChildrenOwnerType, silkyBoundsOwnerType;
	private static readonly List<ExternalUiBounds> drawnSilkyBounds = new();
	private static readonly Dictionary<Type, string> silkyOwners = new();
	private static Func<object, Vector2, object> silkyGetElement;
	private static Func<object, object> silkyUi, silkyRoot;
	private static Func<object, bool> silkyEnabled, silkyInteractable, silkyIgnoresMouse, silkyDisablesMouse;
	private static Func<object, IEnumerable> silkyChildren;
	private static Func<object, Vector4> silkyBoundsRect;

	private static Func<object, Vector4> CompileBoundsRectGetter(FieldInfo boundsField, PropertyInfo px, PropertyInfo py, PropertyInfo pw, PropertyInfo ph)
	{
		if (boundsField?.DeclaringType == null || boundsField.IsStatic || px == null || py == null || pw == null || ph == null) return null;
		MethodInfo gx = px.GetGetMethod(true), gy = py.GetGetMethod(true), gw = pw.GetGetMethod(true), gh = ph.GetGetMethod(true);
		if (gx == null || gy == null || gw == null || gh == null
			|| gx.IsStatic || gy.IsStatic || gw.IsStatic || gh.IsStatic
			|| gx.GetParameters().Length != 0 || gy.GetParameters().Length != 0 || gw.GetParameters().Length != 0 || gh.GetParameters().Length != 0
			|| gx.ReturnType == typeof(void) || gy.ReturnType == typeof(void) || gw.ReturnType == typeof(void) || gh.ReturnType == typeof(void))
			return null;
		ConstructorInfo vec4Ctor = typeof(Vector4).GetConstructor(new[] { typeof(float), typeof(float), typeof(float), typeof(float) });
		if (vec4Ctor == null) return null;
		try {
			ParameterExpression target = Expression.Parameter(typeof(object), "target");
			ParameterExpression boxVar = Expression.Variable(boundsField.FieldType, "box");
			Expression assignBox = Expression.Assign(boxVar, Expression.Field(Expression.Convert(target, boundsField.DeclaringType), boundsField));
			Expression x = Expression.Convert(Expression.Call(boxVar, gx), typeof(float));
			Expression y = Expression.Convert(Expression.Call(boxVar, gy), typeof(float));
			Expression w = Expression.Convert(Expression.Call(boxVar, gw), typeof(float));
			Expression h = Expression.Convert(Expression.Call(boxVar, gh), typeof(float));
			Expression rect = Expression.New(vec4Ctor, x, y, w, h);
			if (!boundsField.FieldType.IsValueType)
				rect = Expression.Condition(
					Expression.Equal(boxVar, Expression.Constant(null, boundsField.FieldType)),
					Expression.Default(typeof(Vector4)),
					rect);
			Expression body = Expression.Block(new[] { boxVar }, assignBox, rect);
			return Expression.Lambda<Func<object, Vector4>>(body, target).Compile();
		} catch {
			return null;
		}
	}

	private static void FindSilkyBounds(Type rootType)
	{
		PropertyInfo childrenProp = rootType?.GetProperty("ElementsInOrder", Flags);
		silkyChildrenOwnerType = childrenProp?.DeclaringType;
		silkyChildren = CompilePropertyGetter<IEnumerable>(childrenProp);
		silkyIgnoresMouse = CompilePropertyGetter<bool>(rootType?.GetProperty("IgnoreMouseInteraction"));
		silkyDisablesMouse = CompilePropertyGetter<bool>(rootType?.GetProperty("DisableMouseInteraction"));
		FieldInfo boundsField = rootType?.GetField("Bounds");
		silkyBoundsOwnerType = boundsField?.DeclaringType;
		Type boundsType = boundsField?.FieldType;
		silkyBoundsRect = CompileBoundsRectGetter(
			boundsField,
			boundsType?.GetProperty("X"),
			boundsType?.GetProperty("Y"),
			boundsType?.GetProperty("Width"),
			boundsType?.GetProperty("Height"));
	}

	private static Type silkySlotType;
	private static Func<object, bool> silkyItemInteractive;
	private static Func<object, object> silkyParent;
	private static Func<object, Item> silkySlotItem;
	private static Action<object, Vector2> silkyDown, silkyUp, silkyClick;

	private static void BindSilkyMouse(Assembly assembly)
	{
		var view = assembly.GetType("SilkyUIFramework.Elements.UIView");
		var evt = assembly.GetType("SilkyUIFramework.UIMouseEvent");
		if (view == null || evt?.GetConstructor([view, typeof(Vector2)]) is not { } ctor) return;
		Action<object, Vector2> Bind(string name) {
			var method = view.GetMethod(name, Flags, [evt]);
			if (method == null) return null;
			return (element, position) => method.Invoke(element, [ctor.Invoke([element, position])]);
		}
		silkyDown = Bind("OnLeftMouseDown");
		silkyUp = Bind("OnLeftMouseUp");
		if (silkyDown != null && silkyUp != null) silkyClick = Bind("OnLeftMouseClick");
		silkySlotType = assembly.GetType("SilkyUIFramework.Elements.SUIItemSlot");
		silkyParent = CompilePropertyGetter<object>(view.GetProperty("Parent", Flags));
		silkyItemInteractive = CompilePropertyGetter<bool>(silkySlotType?.GetProperty("ItemInteractive", Flags));
		silkySlotItem = CompilePropertyGetter<Item>(silkySlotType?.GetProperty("Item", Flags));
	}

	internal readonly record struct SilkySlotHit(object Ui, object Element, object Slot, Vector2 EventPoint);

	internal static SilkySlotHit? SilkySlotAt(Vector2 screen)
	{
		if (silkyClick == null || silkySlotType == null || !Main.playerInventory || Main.hideUI || Main.mapFullscreen) return null;
		var ui = FrontmostSilkyUi(screen);
		if (ui == null && !HitsForeignInterface(screen) && !CellAt(screen).HasValue) ui = CreateWandUiAt(screen);
		if (ui == null || silkyRoot?.Invoke(ui) is not { } root || silkyEnabled?.Invoke(root) != true
			|| silkyInteractable?.Invoke(root) != true || CellAt(screen).HasValue) return null;
		// The event constructor applies the layout transform. Hit testing needs local coordinates now.
		var point = silkyCoordinates.TryGetValue(ui, out var coords) ? Vector2.Transform(screen, coords.Inverse)
			: screen / (silkyByUi.TryGetValue(ui, out var panel) ? panel.DrawScale : MobileUiScale.EffectiveModScale);
		var hit = silkyGetElement?.Invoke(root, SilkyLocalPoint(ui, point));
		for (var view = hit; view != null && !ReferenceEquals(view, root); view = silkyParent?.Invoke(view)) {
			if (silkyIgnoresMouse?.Invoke(view) == true || silkyDisablesMouse?.Invoke(view) == true) return null;
			if (silkySlotType.IsInstanceOfType(view))
				return silkyItemInteractive?.Invoke(view) == true ? new(ui, hit, view, point) : null;
		}
		return null;
	}

	internal static bool AcceptsSilkySplit(SilkySlotHit hit, Item item)
	{
		// A split leaves an occupied source. Never swap a different stack onto the cursor.
		if (silkySlotItem == null) return false;
		var existing = silkySlotItem(hit.Slot);
		return existing == null || existing.IsAir || existing.type == item.type && existing.prefix == item.prefix && existing.stack < existing.maxStack
			&& ItemLoader.CanStack(existing, item);
	}

	internal static void DispatchSilkyDrop(SilkySlotHit target, Vector2 screen, bool split)
	{
		bool SameSlot(SilkySlotHit hit) => ReferenceEquals(hit.Ui, target.Ui) && ReferenceEquals(hit.Slot, target.Slot)
			&& ReferenceEquals(hit.Element, target.Element);
		if (SilkySlotAt(screen) is not { } current || !SameSlot(current) || split && !AcceptsSilkySplit(current, Main.mouseItem)) return;
		using var scale = new MobileUiScale.ModScope(true);
		var down = new MobileModPopupTouch.Sample(screen, MobileModPopupTouch.Phase.Down, null, SilkyUi: target.Ui);
		using (new MobileModPopupTouch.PointerScope(down, Main.UIScale, null, customPanel: true, silky: true, syntheticClick: true))
			silkyDown(current.Element, current.EventPoint);
		using var up = new MobileModPopupTouch.PointerScope(down with { Phase = MobileModPopupTouch.Phase.Up },
			Main.UIScale, null, customPanel: true, silky: true, syntheticClick: true);
		silkyUp(current.Element, current.EventPoint);
		if (SilkySlotAt(screen) is { } after && SameSlot(after)) silkyClick(after.Element, after.EventPoint);
	}

	private static void FindSilkyPanels()
	{
		if (!BuiltinPatchSettings.Flag("touch-silkyuiframework", "panelInput")) return;
		if (ModLoader.TryGetMod("SilkyUIFramework", out Mod silky)) {
			BindSilkyMouse(silky.Code);
			silkyLayerType = silky.Code.GetType("SilkyUIFramework.SilkyUILayer");
			PropertyInfo uiProp = silkyLayerType?.GetProperty("SilkyUI", BindingFlags.NonPublic | BindingFlags.Instance);
			silkyUi = CompilePropertyGetter<object>(uiProp);
			PropertyInfo rootProp = uiProp?.PropertyType.GetProperty("RootNode");
			silkyRoot = CompilePropertyGetter<object>(rootProp);
			Type rootType = rootProp?.PropertyType;
			FindSilkyBounds(rootType);
			silkyEnabled = CompilePropertyGetter<bool>(rootType?.GetProperty("Enabled"));
			silkyInteractable = CompilePropertyGetter<bool>(rootType?.GetProperty("IsInteractable"));
			// The framework's public HitTest also changes Terraria's global zoom.
			silkyGetElement = CompileOneArgMethod<Vector2, object>(rootType?.GetMethod("GetElementAt", [typeof(Vector2)]));
			LoadSilkyLayout(silky, uiProp?.PropertyType, rootType);
		}
	}

	private static void UnloadSilkyPanels()
	{
		silkyPickTraceCount = 0;
		silkyInputHook?.Dispose();
		silkyInputHook = null;
		UnloadSilkyLayout();
		silkyLayerType = silkySlotType = null;
		silkyDown = silkyUp = silkyClick = null;
		silkyParent = null;
		silkyItemInteractive = null;
		silkySlotItem = null;
		silkyOwners.Clear();
		drawnSilkyBounds.Clear();
		silkyGetElement = null;
		silkyUi = silkyRoot = null;
		silkyEnabled = silkyInteractable = null;
		FindSilkyBounds(null);
	}

	internal static string SilkyLayerModName(GameInterfaceLayer layer)
	{
		if (silkyLayerType?.IsInstanceOfType(layer) != true || silkyUi?.Invoke(layer) is not { } ui || silkyRoot?.Invoke(ui) is not { } root) return null;
		Type type = root.GetType();
		if (silkyOwners.TryGetValue(type, out string owner)) return owner;
		foreach (var mod in ModLoader.Mods) {
			if (mod.Code != type.Assembly || mod.Name == "SilkyUIFramework") continue;
			owner = mod.Name;
			break;
		}
		return silkyOwners[type] = owner;
	}

	private static void RecordSilkyLayer(GameInterfaceLayer layer)
	{
		if (drawingUiLayer == null || silkyLayerType?.IsInstanceOfType(layer) != true || silkyUi?.Invoke(layer) is not { } ui) return;
		finishedSilkyUis.Add(ui);
		if (drawingSilkyPanels.Count == 0) drawnSilkyBounds.Clear();
		drawingSilkyPanels.Add((ui, layer.Name));
		object root = silkyRoot?.Invoke(ui);
		if (root == null || silkyEnabled?.Invoke(root) != true) return;
		var screen = new Rectangle(0, 0, Terraria.GameInput.PlayerInput.RealScreenWidth, Terraria.GameInput.PlayerInput.RealScreenHeight);
		string owner = SilkyLayerModName(layer);
		var panel = ObserveSilkyLayout(ui, root, owner, layer.Name, screen);
		if (panel != null) MobileSpriteLayerLayout.PreferElementAdapter();
		if (silkyInteractable?.Invoke(root) != true || silkyDisablesMouse?.Invoke(root) == true) return;
		var transform = panel?.Transform() ?? LegacyUiTransform.Identity;
		var box = silkyBoundsRect?.Invoke(root) ?? default;
		var native = ScreenBounds(box.X, box.Y, box.Z, box.W, MobileUiScale.EffectiveModScale);
		if (!CoversViewport(native, screen) && silkyIgnoresMouse?.Invoke(root) != true)
			AddBounds(drawnSilkyBounds, layer.Name, SilkyScreenBounds(box, transform), screen, modName: owner);
		CollectSilkyChildren(drawnSilkyBounds, root, layer.Name, MobileUiScale.EffectiveModScale, screen, owner, transform);
	}

	private static void CollectSilkyBounds(List<ExternalUiBounds> result, Rectangle screen)
	{
		if (drawingSilkyPanels.Count == 0) return;
		foreach (var panel in drawnSilkyBounds) AddBounds(result, panel.Name, panel.Bounds, screen, modName: panel.ModName);
	}

	private static void CollectSilkyChildren(List<ExternalUiBounds> result, object root, string name, float scale, Rectangle screen, string modName, LegacyUiTransform transform)
	{
		if (silkyChildrenOwnerType?.IsInstanceOfType(root) != true || silkyChildren?.Invoke(root) is not IEnumerable children)
			return;
		foreach (object child in children) {
			if (child == null || silkyDisablesMouse?.Invoke(child) == true
				|| silkyBoundsRect == null || silkyBoundsOwnerType?.IsInstanceOfType(child) != true)
				continue;
			Vector4 box = silkyBoundsRect(child);
			Rectangle bounds = ScreenBounds(box.X, box.Y, box.Z, box.W, scale);
			if (CoversViewport(bounds, screen) || silkyIgnoresMouse?.Invoke(child) == true)
				CollectSilkyChildren(result, child, name, scale, screen, modName, transform);
			else AddBounds(result, name, SilkyScreenBounds(box, transform), screen, modName: modName);
		}
	}

	private static bool HitsSilkyPanel(List<(object Ui, string Name)> panels, Vector2 point, int minLayer = -1)
		=> HitSilkyUi(panels, point, ref minLayer) != null;

	internal static object FrontmostSilkyUi(Vector2 point)
	{
		if (drawingSilkyPanels.Count == 0 && visibleSilkyPanels.Count == 0) return null;
		int order = -1;
		var previous = HitSilkyUi(visibleSilkyPanels, point, ref order);
		var top = HitSilkyUi(drawingSilkyPanels, point, ref order) ?? previous;
		return top != null && !HitsLegacyView(point, order) && FrontmostModRoot(point) == null ? top : null;
	}

	private static object HitSilkyUi(List<(object Ui, string Name)> panels, Vector2 point, ref int minLayer)
	{
		object top = null;
		foreach (var (ui, name) in panels) {
			if (!silkyLayerOrder.TryGetValue(ui, out int order) || order < minLayer || panels == visibleSilkyPanels && finishedSilkyUis.Contains(ui)) continue;
			object root = silkyRoot?.Invoke(ui);
			if (root != null && silkyEnabled?.Invoke(root) == true && silkyInteractable?.Invoke(root) == true
				&& silkyGetElement?.Invoke(root, SilkyScreenPoint(ui, point)) is object hit) {
				if (silkyIgnoresMouse?.Invoke(hit) == true || silkyDisablesMouse?.Invoke(hit) == true) continue;
				if (silkyBoundsRect != null && silkyBoundsOwnerType?.IsInstanceOfType(hit) == true) {
					Vector4 box = silkyBoundsRect(hit);
					if (CoversViewport(ScreenBounds(box.X, box.Y, box.Z, box.W, MobileUiScale.EffectiveModScale), new Rectangle(0, 0,
						Terraria.GameInput.PlayerInput.RealScreenWidth, Terraria.GameInput.PlayerInput.RealScreenHeight))) continue;
				}
				top = ui;
				minLayer = order;
			}
		}
		return top;
	}
}
