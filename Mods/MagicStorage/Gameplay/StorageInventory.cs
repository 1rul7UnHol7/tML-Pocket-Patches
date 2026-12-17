using MobileLauncher.Patches;
using System;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Input.Touch;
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
	private const string MagicBaseStorageStateName = "MagicStorage.UI.States.BaseStorageUI";
	private const string MagicStorageStateName = "MagicStorage.UI.States.StorageUIState";
	private const string MagicStoragePageName = "MagicStorage.UI.States.StorageUIState+StoragePage";
	private const string MagicCraftingStateName = "MagicStorage.UI.States.CraftingUIState";
	private const string MagicCraftingPageName = "MagicStorage.UI.States.CraftingUIState+RecipesPage";
	private const string MagicStorageSlotName = "MagicStorage.UI.MagicStorageItemSlot";
	private const string MagicStorageZoneName = "MagicStorage.UI.NewUISlotZone";
	private const string MagicStorageScrollbarName = "SerousCommonLib.UI.NewUIScrollbar";
	private const string MagicStorageResizeName = "MagicStorage.UI.UIResizeButton";
	private const string MagicStorageSearchBarName = "MagicStorage.UI.Input.NewUISearchBar";

	private static Type magicBaseStorageUiType, magicCraftingStateBaseType;
	private static FieldInfo storageGuiCurMouseField, storageGuiOldMouseField;
	private static Hook magicBaseUpdateHook;
	private static Type cachedBaseStorageUiType, cachedStoragePageType, cachedCraftingStateType, cachedCraftingPageType;
	private static Type cachedMagicSlotType, cachedMagicScrollbarType;
	private static FieldInfo baseCurrentPageField, storagePageSlotZoneField, storagePageTopBarField;
	private static FieldInfo craftingStorageZoneField, craftingStationZoneField;
	private static Func<object, Item> magicSlotStoredItemGet;
	private static PropertyInfo magicSlotStoredItemProp;
	private static Func<object, float> scrollbarViewPosGet, scrollbarViewSizeGet, scrollbarMaxViewSizeGet;
	private static Action<object, float> scrollbarViewPosSet;
	private static Func<object, bool> scrollbarVerticalGet;
	private static Func<object, Rectangle> scrollbarHandleRectGet;

	private static FieldInfo FindFieldInHierarchy(Type type, string name)
	{
		for (Type t = type; t != null && t != typeof(object); t = t.BaseType) {
			FieldInfo field = t.GetField(name, Flags | BindingFlags.DeclaredOnly);
			if (field != null) return field;
		}
		return null;
	}

	internal static Rectangle MagicStorageDropBounds(Vector2 point)
	{
		if (!TryGetMagicStorageDropTarget(point, out UIState state, out _, out UIElement highlight, out float scale))
			return Rectangle.Empty;
		var bounds = highlight.GetDimensions();
		return MobileSpriteLayerLayout.ScreenBounds(state, ScreenBounds(bounds.X, bounds.Y, bounds.Width, bounds.Height, scale));
	}

	internal static bool TryGetMagicStorageDropTarget(Vector2 screenPoint, out UIState state, out UIElement targetSlot, out UIElement highlightElement, out float scale)
	{
		state = null;
		targetSlot = null;
		highlightElement = null;
		scale = 1f;
		if (Main.gameMenu || Main.mapFullscreen || MobileJoystickConfig.Instance?.EnableMobileControls != true) return false;

		for (int pass = 0; pass < 2; pass++) {
			var panels = pass == 0 ? drawingInterfaces : visibleInterfaces;
			for (int i = panels.Count - 1; i >= 0; i--) {
				var panel = panels[i];
				if (!ReferenceEquals(panel.Interface.CurrentState, panel.State)) continue;
				bool isStorage = panel.State.GetType().FullName == MagicStorageStateName;
				bool isCrafting = !isStorage && IsMagicCraftingState(panel.State);
				if (!isStorage && !isCrafting) continue;

				Vector2 uiPoint = MobileSpriteLayerLayout.NativeScreenPoint(panel.State, screenPoint) / panel.Scale;
				UIElement hit = panel.State.GetElementAt(uiPoint);

				if (isStorage) {
					UIElement currentPage = GetCurrentStoragePage(panel.State);
					if (currentPage == null || currentPage.GetType().FullName != MagicStoragePageName) continue;
					if (IsExcludedStorageDropHit(hit, panel.State, currentPage)) continue;

					UIElement slot = null;
					UIElement zone = null;
					bool insidePage = false;
					for (UIElement current = hit; current != null && current != panel.State; current = current.Parent) {
						string name = current.GetType().FullName;
						if (slot == null && name == MagicStorageSlotName) slot = current;
						else if (zone == null && name == MagicStorageZoneName) zone = current;
						if (ReferenceEquals(current, currentPage)) insidePage = true;
					}

					UIElement pageZone = GetStoragePageSlotZone(currentPage);
					if (!insidePage) {
						// Only accept drop points inside the actual storage deposit grid.
						if (!ContainsUiPoint(pageZone, uiPoint)) continue;
					}
					if (zone == null && ContainsUiPoint(pageZone, uiPoint)) zone = pageZone;

					bool allowFirstSlotFallback = ReferenceEquals(zone, pageZone) && ContainsUiPoint(pageZone, uiPoint);
					targetSlot = slot ?? (allowFirstSlotFallback ? FirstMagicStorageSlot(pageZone) : null);
					if (targetSlot == null) continue;
					state = panel.State;
					highlightElement = zone ?? currentPage;
					scale = panel.Scale;
					return true;
				}

				// CraftingUIState / DecraftingUIState: allow dropping on stationZone or storageZone (never read-only resultZone).
				if (TryGetCraftingDropZone(panel.State, hit, uiPoint, out UIElement craftSlot, out UIElement craftZone)) {
					bool allowFirstSlotFallback = IsCraftingStorageZone(panel.State, craftZone) && ContainsUiPoint(craftZone, uiPoint);
					targetSlot = craftSlot ?? (allowFirstSlotFallback ? FirstMagicStorageSlot(craftZone) : null);
					if (targetSlot == null) continue;
					state = panel.State;
					highlightElement = craftZone;
					scale = panel.Scale;
					return true;
				}
			}
		}
		return false;
	}

	internal static bool TryGetMagicStorageDragSlot(Vector2 screenPoint, out UIState state, out UIElement targetSlot, out Item item, out float scale)
	{
		state = null;
		targetSlot = null;
		item = null;
		scale = 1f;
		if (Main.gameMenu || Main.mapFullscreen || MobileJoystickConfig.Instance?.EnableMobileControls != true) return false;

		for (int pass = 0; pass < 2; pass++) {
			var panels = pass == 0 ? drawingInterfaces : visibleInterfaces;
			for (int i = panels.Count - 1; i >= 0; i--) {
				var panel = panels[i];
				if (!ReferenceEquals(panel.Interface.CurrentState, panel.State)) continue;
				bool isStorage = panel.State.GetType().FullName == MagicStorageStateName;
				bool isCrafting = !isStorage && IsMagicCraftingState(panel.State);
				if (!isStorage && !isCrafting) continue;

				Vector2 uiPoint = MobileSpriteLayerLayout.NativeScreenPoint(panel.State, screenPoint) / panel.Scale;
				UIElement hit = panel.State.GetElementAt(uiPoint);
				if (hit == null || hit == panel.State) continue;

				UIElement slot = null;
				UIElement zone = null;
				UIElement storagePage = null;
				UIElement recipesPage = null;
				for (UIElement current = hit; current != null && current != panel.State; current = current.Parent) {
					string name = current.GetType().FullName;
					if (name == MagicStorageScrollbarName || name == MagicStorageResizeName) { slot = null; break; }
					if (slot == null && name == MagicStorageSlotName) slot = current;
					else if (zone == null && name == MagicStorageZoneName) zone = current;
					else if (isStorage && storagePage == null && name == MagicStoragePageName) storagePage = current;
					else if (isCrafting && recipesPage == null && name == MagicCraftingPageName) recipesPage = current;
				}

				if (slot == null) continue;
				if (isStorage && storagePage == null) continue;
				if (isCrafting && !IsDepositableCraftingZone(panel.State, recipesPage, zone)) continue;

				Item stored = ReadMagicSlotItem(slot);
				if (stored == null || stored.IsAir) continue;
				state = panel.State;
				targetSlot = slot;
				item = stored;
				scale = panel.Scale;
				return true;
			}
		}
		return false;
	}

	internal static bool TryFindMagicStorageScrollbar(Vector2 screenPoint, out UIState state, out UIElement scrollbar, out float scale)
	{
		state = null;
		scrollbar = null;
		scale = 1f;
		if (Main.gameMenu || Main.mapFullscreen || MobileJoystickConfig.Instance?.EnableMobileControls != true) return false;

		for (int pass = 0; pass < 2; pass++) {
			var panels = pass == 0 ? drawingInterfaces : visibleInterfaces;
			for (int i = panels.Count - 1; i >= 0; i--) {
				var panel = panels[i];
				if (!ReferenceEquals(panel.Interface.CurrentState, panel.State)) continue;
				if (!IsMagicStorageState(panel.State)) continue;

				Vector2 uiPoint = MobileSpriteLayerLayout.NativeScreenPoint(panel.State, screenPoint) / panel.Scale;
				UIElement found = FindHitScrollbar(panel.State, uiPoint);
				if (found == null) continue;
				state = panel.State;
				scrollbar = found;
				scale = panel.Scale;
				return true;
			}
		}
		return false;
	}

	internal static bool TryReadMagicScrollbarMetrics(UIElement scrollbar, out float viewPosition, out float viewSize, out float maxViewSize, out bool vertical, out Rectangle handleRect, bool includeHandleRect = true)
	{
		viewPosition = viewSize = maxViewSize = 0f;
		vertical = true;
		handleRect = Rectangle.Empty;
		if (scrollbar == null) return false;
		EnsureScrollbarMetadata(scrollbar.GetType());
		if (scrollbarViewPosGet == null || scrollbarViewSizeGet == null || scrollbarMaxViewSizeGet == null) return false;
		viewPosition = scrollbarViewPosGet(scrollbar);
		viewSize = scrollbarViewSizeGet(scrollbar);
		maxViewSize = scrollbarMaxViewSizeGet(scrollbar);
		vertical = scrollbarVerticalGet == null || scrollbarVerticalGet(scrollbar);
		if (includeHandleRect && scrollbarHandleRectGet != null) handleRect = scrollbarHandleRectGet(scrollbar);
		return maxViewSize > viewSize + 0.001f;
	}

	internal static void SetMagicScrollbarPosition(UIElement scrollbar, float position)
	{
		if (scrollbar == null) return;
		EnsureScrollbarMetadata(scrollbar.GetType());
		scrollbarViewPosSet?.Invoke(scrollbar, position);
	}

	private static Func<object, T> CompilePropertyGetter<T>(PropertyInfo prop)
	{
		MethodInfo getter = prop?.GetGetMethod(true);
		if (getter == null || prop.DeclaringType == null || getter.IsStatic
			|| getter.GetParameters().Length != 0 || getter.ReturnType == typeof(void)) return null;
		try {
			ParameterExpression target = Expression.Parameter(typeof(object), "target");
			Expression call = Expression.Call(Expression.Convert(target, prop.DeclaringType), getter);
			if (call.Type != typeof(T)) call = Expression.Convert(call, typeof(T));
			return Expression.Lambda<Func<object, T>>(call, target).Compile();
		} catch {
			return null;
		}
	}

	private static Action<object, T> CompilePropertySetter<T>(PropertyInfo prop)
	{
		MethodInfo setter = prop?.GetSetMethod(true);
		if (setter == null || prop.DeclaringType == null || setter.IsStatic
			|| setter.GetParameters().Length != 1) return null;
		try {
			ParameterExpression target = Expression.Parameter(typeof(object), "target");
			ParameterExpression value = Expression.Parameter(typeof(T), "value");
			Expression arg = prop.PropertyType == typeof(T) ? value : Expression.Convert(value, prop.PropertyType);
			Expression call = Expression.Call(Expression.Convert(target, prop.DeclaringType), setter, arg);
			return Expression.Lambda<Action<object, T>>(call, target, value).Compile();
		} catch {
			return null;
		}
	}

	private static Func<object, T> CompileZeroArgMethod<T>(MethodInfo method)
	{
		if (method == null || method.DeclaringType == null || method.IsStatic
			|| method.GetParameters().Length != 0 || method.ReturnType == typeof(void)) return null;
		try {
			ParameterExpression target = Expression.Parameter(typeof(object), "target");
			Expression call = Expression.Call(Expression.Convert(target, method.DeclaringType), method);
			if (call.Type != typeof(T)) call = Expression.Convert(call, typeof(T));
			return Expression.Lambda<Func<object, T>>(call, target).Compile();
		} catch {
			return null;
		}
	}

	private static Func<object, TArg, TRet> CompileOneArgMethod<TArg, TRet>(MethodInfo method)
	{
		if (method == null || method.DeclaringType == null || method.IsStatic
			|| method.ReturnType == typeof(void)) return null;
		ParameterInfo[] parameters = method.GetParameters();
		if (parameters.Length != 1) return null;
		try {
			ParameterExpression target = Expression.Parameter(typeof(object), "target");
			ParameterExpression arg = Expression.Parameter(typeof(TArg), "arg");
			Expression convertedArg = parameters[0].ParameterType == typeof(TArg) ? arg : Expression.Convert(arg, parameters[0].ParameterType);
			Expression call = Expression.Call(Expression.Convert(target, method.DeclaringType), method, convertedArg);
			if (call.Type != typeof(TRet)) call = Expression.Convert(call, typeof(TRet));
			return Expression.Lambda<Func<object, TArg, TRet>>(call, target, arg).Compile();
		} catch {
			return null;
		}
	}

	private static Func<object, T> CompileFieldGetter<T>(FieldInfo field)
	{
		if (field == null || field.DeclaringType == null || field.IsStatic) return null;
		try {
			ParameterExpression target = Expression.Parameter(typeof(object), "target");
			Expression access = Expression.Field(Expression.Convert(target, field.DeclaringType), field);
			if (access.Type != typeof(T)) access = Expression.Convert(access, typeof(T));
			return Expression.Lambda<Func<object, T>>(access, target).Compile();
		} catch {
			return null;
		}
	}

	private static void EnsureScrollbarMetadata(Type type)
	{
		if (cachedMagicScrollbarType == type) return;
		cachedMagicScrollbarType = type;
		PropertyInfo viewPosProp = type.GetProperty("ViewPosition", Flags);
		scrollbarViewPosGet = CompilePropertyGetter<float>(viewPosProp);
		scrollbarViewPosSet = CompilePropertySetter<float>(viewPosProp);
		scrollbarViewSizeGet = CompilePropertyGetter<float>(type.GetProperty("ViewSize", Flags));
		scrollbarMaxViewSizeGet = CompilePropertyGetter<float>(type.GetProperty("MaxViewSize", Flags));
		scrollbarVerticalGet = CompilePropertyGetter<bool>(type.GetProperty("VerticalScrolling", Flags));
		scrollbarHandleRectGet = CompileZeroArgMethod<Rectangle>(type.GetMethod("GetHandleRectangle", Flags, null, Type.EmptyTypes, null));
	}

	private static UIElement FindHitScrollbar(UIElement parent, Vector2 uiPoint)
	{
		foreach (UIElement child in parent.Children) {
			if (child.GetType().FullName == MagicStorageScrollbarName) {
				CalculatedStyle dims = child.GetDimensions();
				if (dims.Width > 1f && dims.Height > 1f) {
					// Generous horizontal touch margin around the 20px mouse scrollbar.
					const float padX = 24f;
					const float padY = 8f;
					if (uiPoint.X >= dims.X - padX && uiPoint.X <= dims.X + dims.Width + padX
						&& uiPoint.Y >= dims.Y - padY && uiPoint.Y <= dims.Y + dims.Height + padY
						&& TryReadMagicScrollbarMetrics(child, out _, out _, out _, out _, out _, includeHandleRect: false)) {
						return child;
					}
				}
			}
			UIElement nested = FindHitScrollbar(child, uiPoint);
			if (nested != null) return nested;
		}
		return null;
	}

	private static UIElement GetCurrentStoragePage(UIState state)
	{
		Type stateType = state.GetType();
		if (cachedBaseStorageUiType != stateType) {
			cachedBaseStorageUiType = stateType;
			baseCurrentPageField = FindFieldInHierarchy(stateType, "currentPage");
		}
		return baseCurrentPageField?.GetValue(state) as UIElement;
	}

	private static UIElement GetStoragePageSlotZone(UIElement page)
	{
		if (page == null) return null;
		Type pageType = page.GetType();
		if (cachedStoragePageType != pageType) {
			cachedStoragePageType = pageType;
			storagePageSlotZoneField = FindFieldInHierarchy(pageType, "slotZone");
			storagePageTopBarField = FindFieldInHierarchy(pageType, "topBar");
		}
		return storagePageSlotZoneField?.GetValue(page) as UIElement;
	}

	private static bool IsExcludedStorageDropHit(UIElement hit, UIState state, UIElement currentPage)
	{
		if (hit == null) return false;
		UIElement topBar = null;
		if (currentPage != null) {
			GetStoragePageSlotZone(currentPage);
			topBar = storagePageTopBarField?.GetValue(currentPage) as UIElement;
		}
		for (UIElement current = hit; current != null && current != state; current = current.Parent) {
			if (topBar != null && ReferenceEquals(current, topBar)) return true;
			string name = current.GetType().FullName;
			if (name == MagicStorageScrollbarName || name == MagicStorageResizeName || name == MagicStorageSearchBarName)
				return true;
		}
		return false;
	}

	private static bool TryGetCraftingDropZone(UIState state, UIElement hit, Vector2 uiPoint, out UIElement slot, out UIElement zone)
	{
		slot = null;
		zone = null;
		UIElement recipesPage = null;
		for (UIElement current = hit; current != null && current != state; current = current.Parent) {
			string name = current.GetType().FullName;
			if (name == MagicStorageScrollbarName || name == MagicStorageResizeName) return false;
			if (slot == null && name == MagicStorageSlotName) slot = current;
			else if (zone == null && name == MagicStorageZoneName) zone = current;
			else if (recipesPage == null && name == MagicCraftingPageName) recipesPage = current;
		}
		if (zone != null && IsDepositableCraftingZone(state, recipesPage, zone)) return true;

		// Direct bounds fallback for expanded/padded CraftingUIState zones.
		EnsureCraftingZoneFields(state.GetType());
		UIElement currentPage = GetCurrentStoragePage(state);
		if (currentPage != null && currentPage.GetType().FullName == MagicCraftingPageName) {
			EnsureCraftingPageFields(currentPage.GetType());
			if (craftingStationZoneField?.GetValue(currentPage) is UIElement stationZone && ContainsUiPoint(stationZone, uiPoint)) {
				zone = stationZone;
				return true;
			}
		}
		if (craftingStorageZoneField?.GetValue(state) is UIElement storageZone && ContainsUiPoint(storageZone, uiPoint)) {
			zone = storageZone;
			return true;
		}
		return false;
	}

	private static bool ContainsUiPoint(UIElement element, Vector2 uiPoint)
	{
		if (element == null || element.Parent == null) return false;
		CalculatedStyle d = element.GetDimensions();
		return d.Width > 1f && d.Height > 1f
			&& uiPoint.X >= d.X && uiPoint.X <= d.X + d.Width
			&& uiPoint.Y >= d.Y && uiPoint.Y <= d.Y + d.Height;
	}

	private static void EnsureCraftingZoneFields(Type stateType)
	{
		if (cachedCraftingStateType == stateType) return;
		cachedCraftingStateType = stateType;
		craftingStorageZoneField = FindFieldInHierarchy(stateType, "storageZone");
	}

	private static void EnsureCraftingPageFields(Type pageType)
	{
		if (cachedCraftingPageType == pageType) return;
		cachedCraftingPageType = pageType;
		craftingStationZoneField = FindFieldInHierarchy(pageType, "stationZone");
	}

	private static bool IsCraftingStorageZone(UIState state, UIElement zone)
	{
		if (state == null || zone == null) return false;
		EnsureCraftingZoneFields(state.GetType());
		return ReferenceEquals(zone, craftingStorageZoneField?.GetValue(state));
	}

	private static bool IsDepositableCraftingZone(UIState state, UIElement recipesPage, UIElement zone)
	{
		if (zone == null) return false;
		if (IsCraftingStorageZone(state, zone))
			return true;

		if (recipesPage != null) {
			EnsureCraftingPageFields(recipesPage.GetType());
			if (ReferenceEquals(zone, craftingStationZoneField?.GetValue(recipesPage)))
				return true;
		}
		return false;
	}

	internal static Item ReadVisibleMagicSlot(UIElement slot, bool currentFrameOnly, out Rectangle bounds)
	{
		bounds = Rectangle.Empty;
		if (slot?.Parent == null || Main.mapFullscreen || Main.hideUI) return null;
		UIElement root = slot;
		while (root.Parent != null) root = root.Parent;
		var d = slot.GetDimensions();
		Vector2 center = new(d.X + d.Width * 0.5f, d.Y + d.Height * 0.5f);
		for (int pass = 0; pass < (currentFrameOnly ? 1 : 2); pass++) {
			var panels = pass == 0 ? drawingInterfaces : visibleInterfaces;
			foreach (var panel in panels) {
				if (!ReferenceEquals(panel.State, root) || !ReferenceEquals(panel.Interface.CurrentState, root)) continue;
				// A filtered or scrolled grid can detach, cover, or reuse its slot widgets.
				for (UIElement hit = root.GetElementAt(center); hit != null; hit = hit.Parent) {
					if (!ReferenceEquals(hit, slot)) continue;
					bounds = MobileSpriteLayerLayout.ScreenBounds(panel.State, ScreenBounds(d.X, d.Y, d.Width, d.Height, panel.Scale));
					return ReadMagicSlotItem(slot);
				}
				return null;
			}
		}
		return null;
	}

	private static Item ReadMagicSlotItem(UIElement slot)
	{
		if (slot == null) return null;
		Type type = slot.GetType();
		if (cachedMagicSlotType != type) {
			cachedMagicSlotType = type;
			magicSlotStoredItemProp = type.GetProperty("StoredItem", Flags);
			magicSlotStoredItemGet = CompilePropertyGetter<Item>(magicSlotStoredItemProp);
		}
		return magicSlotStoredItemGet != null ? magicSlotStoredItemGet(slot) : magicSlotStoredItemProp?.GetValue(slot) as Item;
	}

	private static UIElement FirstMagicStorageSlot(UIElement parent)
	{
		if (parent == null) return null;
		foreach (UIElement child in parent.Children) {
			if (child.GetType().FullName == MagicStorageSlotName) return child;
			UIElement nested = FirstMagicStorageSlot(child);
			if (nested != null) return nested;
		}
		return null;
	}

	private static readonly System.Collections.Generic.HashSet<UIState> magicSearchRoots = new();

	private static bool IsMagicStorageState(UIState state) => state != null && (magicBaseStorageUiType != null
		? magicBaseStorageUiType.IsInstanceOfType(state)
		: state.GetType().FullName is MagicStorageStateName or MagicCraftingStateName);

	private static bool IsMagicCraftingState(UIState state) => state != null && (magicCraftingStateBaseType != null
		? magicCraftingStateBaseType.IsInstanceOfType(state)
		: state.GetType().FullName == MagicCraftingStateName);

	private static void UpdateMagicBaseState(Action<UIElement, GameTime> orig, UIElement self, GameTime gameTime)
	{
		// MagicUI.UpdateUI reads StorageGUI.curMouse = Mouse.GetState() before uiInterface.Update
		// enters our UIState PointerScope, while the outer ModUI scope parks ScopedUiMouse offscreen.
		// Sync curMouse/oldMouse from the active touch PointerScope so Craft, +1/+10/+100/Max/Reset,
		// Decraft, and sort/filter toggles see real press/hold/release edges on touch.
		if (storageGuiCurMouseField != null && storageGuiOldMouseField != null
			&& MobileJoystickConfig.Instance?.EnableMobileControls == true
			&& !MobileTouchInput.UsingKeyboardMouse && !PlayerInput.UsingGamepad
			&& MobileModPopupTouch.Current.HasValue) {
			MouseState cur = PlayerInput.MouseInfo;
			MouseState old = PlayerInput.MouseInfoOld;
			int curX = (int)MathF.Round(Main.mouseX * Main.UIScale);
			int curY = (int)MathF.Round(Main.mouseY * Main.UIScale);
			Vector2 oldMapped = MobileSpriteLayerLayout.NativeScreenPoint(self, new Vector2(old.X, old.Y));
			storageGuiCurMouseField.SetValue(null, new MouseState(curX, curY, cur.ScrollWheelValue,
				cur.LeftButton, cur.MiddleButton, cur.RightButton, cur.XButton1, cur.XButton2));
			storageGuiOldMouseField.SetValue(null, new MouseState((int)MathF.Round(oldMapped.X), (int)MathF.Round(oldMapped.Y), old.ScrollWheelValue,
				old.LeftButton, old.MiddleButton, old.RightButton, old.XButton1, old.XButton2));
		}
		orig(self, gameTime);
	}

	private static void ObserveMagicSearch(UIState state)
	{
		if (IsMagicStorageState(state) && magicSearchRoots.Add(state)) state.OnLeftClick += MagicSearchClicked;
	}

	private static void ClearMagicSearch()
	{
		foreach (var root in magicSearchRoots) root.OnLeftClick -= MagicSearchClicked;
		magicSearchRoots.Clear();
	}

	private static void MagicSearchClicked(UIMouseEvent evt, UIElement root)
	{
		if (Main.gameMenu || Main.mapFullscreen || MobileMenuSystem.DrawingEditorScene) return;
		for (UIElement element = evt.Target; element != null && element != root; element = element.Parent) {
			if (element.GetType().FullName != MagicStorageSearchBarName) continue;
			MobileTextInputSystem.FocusNativeField(PanelBounds(element));
			return;
		}
	}

	private static ILHook magicSlotRenderHook;

	private static void LoadMagicStorageDragRendering()
	{
		if (!ModLoader.TryGetMod("MagicStorage", out var mod)) return;
		magicBaseStorageUiType = mod.Code.GetType(MagicBaseStorageStateName);
		magicCraftingStateBaseType = mod.Code.GetType(MagicCraftingStateName);
		Type storageGuiType = mod.Code.GetType("MagicStorage.StorageGUI");
		storageGuiCurMouseField = storageGuiType?.GetField("curMouse", Flags);
		storageGuiOldMouseField = storageGuiType?.GetField("oldMouse", Flags);
		if (magicBaseStorageUiType?.GetMethod("Update", Flags, null, new[] { typeof(GameTime) }, null) is { IsStatic: false } baseUpdate
			&& storageGuiCurMouseField?.FieldType == typeof(MouseState)
			&& storageGuiOldMouseField?.FieldType == typeof(MouseState)) {
			try {
				magicBaseUpdateHook = new Hook(baseUpdate, (Action<Action<UIElement, GameTime>, UIElement, GameTime>)UpdateMagicBaseState);
			} catch (Exception error) {
				MobileControlsSession.Logger.Warn("Could not enable Magic Storage touch button sync.", error);
			}
		}
		if (BuiltinPatchSettings.Flag("touch-magicstorage", "searchKeyboard")) InterfaceDrawn += ObserveMagicSearch;
		InterfacesCleared += ClearMagicSearch;
		HandlesPanelScroll.Add(IsMagicStorageState);
		Type baseSlot = mod.Code.GetType(MagicStorageSlotName)?.BaseType;
		MethodInfo render = baseSlot?.GetMethod("Render", Flags, null, new[] { typeof(SpriteBatch) }, null);
		if (render == null || render.IsStatic) return;
		try {
			magicSlotRenderHook = new ILHook(render, il => {
				var cursor = new ILCursor(il);
				if (!cursor.TryGotoNext(MoveType.After, i => i.MatchCallvirt(baseSlot, "get_StoredItem"))) return;
				// Replace only the item passed to ItemSlot.Draw. The slot's click and hover handlers see its real item.
				cursor.Emit(OpCodes.Ldarg_0);
				cursor.EmitDelegate<Func<Item, UIElement, Item>>(MobileInventorySystem.MagicSlotDisplayItem);
			});
		} catch (Exception error) {
			MobileControlsSession.Logger.Warn("Could not enable Magic Storage drag source rendering.", error);
		}
	}

	private static void UnloadMagicStorage()
	{
		InterfaceDrawn -= ObserveMagicSearch;
		InterfacesCleared -= ClearMagicSearch;
		HandlesPanelScroll.Remove(IsMagicStorageState);
		ClearMagicSearch();
		magicBaseUpdateHook?.Dispose();
		magicBaseUpdateHook = null;
		magicSlotRenderHook?.Dispose();
		magicSlotRenderHook = null;
		magicBaseStorageUiType = null;
		magicCraftingStateBaseType = null;
		storageGuiCurMouseField = null;
		storageGuiOldMouseField = null;
		cachedBaseStorageUiType = null;
		cachedStoragePageType = null;
		cachedCraftingStateType = null;
		cachedCraftingPageType = null;
		cachedMagicSlotType = null;
		cachedMagicScrollbarType = null;
		baseCurrentPageField = null;
		storagePageSlotZoneField = null;
		storagePageTopBarField = null;
		craftingStorageZoneField = null;
		craftingStationZoneField = null;
		magicSlotStoredItemProp = null;
		magicSlotStoredItemGet = null;
		scrollbarViewPosGet = scrollbarViewSizeGet = scrollbarMaxViewSizeGet = null;
		scrollbarViewPosSet = null;
		scrollbarVerticalGet = null;
		scrollbarHandleRectGet = null;
	}
}

public partial class MobileInventorySystem
{
	private UIElement selectedMagicSlot;
	private int selectedMagicType, selectedMagicPrefix;
	internal bool HasSelectedMagicSlot => selectedMagicSlot != null;

	internal void ClearSelectedMagicItem() => selectedMagicSlot = null;

	internal Item GetSelectedMagicItem() => ResolveSelectedMagicItem(false, out _);

	private Item ResolveSelectedMagicItem(bool currentFrameOnly, out Rectangle bounds)
	{
		bounds = Rectangle.Empty;
		if (selectedMagicSlot == null) return null;
		Item current = Active ? MobileExternalUiSystem.ReadVisibleMagicSlot(selectedMagicSlot, currentFrameOnly, out bounds) : null;
		if (current is { IsAir: false } && current.type == selectedMagicType && current.prefix == selectedMagicPrefix)
			return current;
		ClearSelectedMagicItem();
		return null;
	}

	private void DrawSelectedMagicSlot()
	{
		if (ResolveSelectedMagicItem(true, out Rectangle bounds) != null) Border(bounds, Color.Gold);
	}

	private void SelectTappedMagicSlot(Vector2 pos)
	{
		if (!MobileExternalUiSystem.TryGetMagicStorageDragSlot(pos, out _, out var slot, out var current, out _)
			|| !ReferenceEquals(slot, magicDragSlot) || current.type != magicDragPreview.type || current.prefix != magicDragPreview.prefix) return;
		selectedMagicSlot = slot;
		selectedMagicType = current.type;
		selectedMagicPrefix = current.prefix;
		selectedContainerSlot = null;
	}

	private int magicDragFinger = -1;
	private UIState magicDragState;
	private UIElement magicDragSlot;
	private Item magicDragPreview, magicDragStored, magicDragRemainder;

	internal static Item MagicSlotDisplayItem(Item current, UIElement slot)
	{
		var inventory = Instance;
		return inventory?.magicDragging == true && ReferenceEquals(slot, inventory.magicDragSlot)
			&& inventory.MatchesMagicDragItem(current) ? inventory.magicDragRemainder : current;
	}

	private bool MatchesMagicDragItem(Item current) => current is { IsAir: false }
		&& ReferenceEquals(current, magicDragStored) && current.type == magicDragPreview.type
		&& current.prefix == magicDragPreview.prefix && current.stack == magicDragPreview.stack + magicDragRemainder.stack;

	private void ResetMagicDrag()
	{
		magicDragFinger = -1;
		magicDragState = null;
		magicDragSlot = null;
		magicDragStored = magicDragPreview = magicDragRemainder = null;
		magicDragging = magicDragPendingDrop = false;
	}
	private Vector2 magicDragStart, magicDragPos, magicDragReleasePos;
	private float magicDragScale = 1f;
	private bool magicDragging, magicDragPendingDrop;

	private int magicScrollFinger = -1;
	private UIState magicScrollState;
	private UIElement magicScrollBar;
	private float magicScrollScale = 1f;
	private float magicScrollDragOffset;
	private bool magicScrollVertical = true;

	// StorageAccess and portable access anchor a tile entity, but Magic Storage
	// draws its own panel in a layer above the inventory.
	private static bool RequiresNativeTileInventory()
	{
		var anchor = Main.LocalPlayer.tileEntityAnchor;
		if (!anchor.InUse) return false;
		var entity = anchor.GetTileEntity();
		if (entity is ModTileEntity modded && modded.Mod.Name == "MagicStorage") return false;
		return DisplayInventory.Read(entity).Owner == null
			|| !WorldGen.InWorld(entity.Position.X, entity.Position.Y)
			|| !entity.IsTileValidForEntity(entity.Position.X, entity.Position.Y);
	}

	private void ClearMagicStorageTouch()
	{
		if (!Active) ClearSelectedMagicItem();
		ResetMagicDrag();
		magicScrollFinger = -1;
		magicScrollState = null;
		magicScrollBar = null;
	}

	private void UpdateMagicStorageTouch()
	{
		if (!Active || MobileTrackpad.Enabled || !Main.hasFocus || dragSource.HasValue || splitSource.HasValue) {
			ClearMagicStorageTouch();
			return;
		}

		TouchCollection touches = MobileTouchInput.GetState();

		// 1. Touch-friendly Magic Storage scrollbar dragging (wider hit-target than the 20px mouse bar).
		if (magicScrollFinger >= 0) {
			bool found = false;
			foreach (var touch in touches) {
				if (touch.Id != magicScrollFinger) continue;
				found = true;
				if (touch.State is TouchLocationState.Released or TouchLocationState.Invalid || magicScrollBar?.Parent == null) {
					magicScrollFinger = -1;
					magicScrollState = null;
					magicScrollBar = null;
				} else {
					ApplyMagicScrollbarDrag(MobileJoystickInput.ScaleTouchPosition(touch.Position));
				}
				break;
			}
			if (!found) {
				magicScrollFinger = -1;
				magicScrollState = null;
				magicScrollBar = null;
			}
		} else if (magicDragFinger < 0 && touchId < 0) {
			foreach (var touch in touches) {
				if (touch.State != TouchLocationState.Pressed || MobileJoystickInput.ButtonOwnsContact(touch.Id)) continue;
				Vector2 pos = MobileJoystickInput.ScaleTouchPosition(touch.Position);
				if (!MobileExternalUiSystem.TryFindMagicStorageScrollbar(pos, out UIState scrollState, out UIElement bar, out float scale)) continue;
				if (!MobileExternalUiSystem.TryReadMagicScrollbarMetrics(bar, out _, out float viewSize, out float maxViewSize, out bool vertical, out Rectangle handleRect)) continue;
				magicScrollFinger = touch.Id;
				magicScrollState = scrollState;
				magicScrollBar = bar;
				magicScrollScale = scale;
				magicScrollVertical = vertical;
				Vector2 uiPos = MobileSpriteLayerLayout.NativeScreenPoint(scrollState, pos) / scale;
				CalculatedStyle inner = bar.GetInnerDimensions();
				if (handleRect.Contains(new Point((int)uiPos.X, (int)uiPos.Y))) {
					magicScrollDragOffset = vertical ? uiPos.Y - handleRect.Y : uiPos.X - handleRect.X;
				} else {
					magicScrollDragOffset = (vertical ? handleRect.Height : handleRect.Width) * 0.5f;
					ApplyMagicScrollbarDrag(pos);
				}
				Main.LocalPlayer.mouseInterface = true;
				break;
			}
		}

		if (magicScrollFinger >= 0) {
			ResetMagicDrag();
			return;
		}

		// 2. Drag items OUT of Magic Storage slots (Storage grid & Crafting stations/result) into Mobile Inventory.
		if (magicDragFinger >= 0) {
			if (!MatchesMagicDragItem(MobileExternalUiSystem.ReadVisibleMagicSlot(magicDragSlot, false, out _))) {
				ResetMagicDrag();
				return;
			}
			bool found = false;
			foreach (var touch in touches) {
				if (touch.Id != magicDragFinger) continue;
				found = true;
				Vector2 pos = MobileJoystickInput.ScaleTouchPosition(touch.Position);
				magicDragPos = pos;
				float dragThresholdScale = layout.Scale > 0f ? layout.Scale : 1f;
				if (!magicDragging && Vector2.DistanceSquared(pos, magicDragStart) >= 64f * dragThresholdScale * dragThresholdScale)
					magicDragging = true;
				if (touch.State == TouchLocationState.Released) {
					if (magicDragging) {
						magicDragPendingDrop = true;
						magicDragReleasePos = pos;
					} else {
						SelectTappedMagicSlot(pos);
						ResetMagicDrag();
					}
					magicDragFinger = -1;
					magicDragging = false;
				} else if (touch.State == TouchLocationState.Invalid) {
					ClearMagicStorageTouch();
				}
				break;
			}
			if (!found) {
				if (magicDragging) {
					magicDragPendingDrop = true;
					magicDragReleasePos = magicDragPos;
				} else {
					ResetMagicDrag();
				}
				magicDragFinger = -1;
				magicDragging = false;
			}
		} else if (!magicDragPendingDrop && touchId < 0 && Main.mouseItem.IsAir
			&& Main.LocalPlayer.itemAnimation == 0 && Main.LocalPlayer.itemTime == 0) {
			foreach (var touch in touches) {
				if (touch.State != TouchLocationState.Pressed || MobileJoystickInput.ButtonOwnsContact(touch.Id)) continue;
				Vector2 pos = MobileJoystickInput.ScaleTouchPosition(touch.Position);
				if (!MobileExternalUiSystem.TryGetMagicStorageDragSlot(pos, out UIState dragState, out UIElement slot, out Item stored, out float scale)) continue;
				magicDragFinger = touch.Id;
				magicDragState = dragState;
				magicDragSlot = slot;
				magicDragStored = stored;
				magicDragPreview = stored.Clone();
				magicDragPreview.stack = Math.Min(stored.stack, stored.maxStack);
				int remaining = stored.stack - magicDragPreview.stack;
				magicDragRemainder = remaining > 0 ? stored.Clone() : new Item();
				magicDragRemainder.stack = remaining;
				magicDragStart = magicDragPos = pos;
				magicDragScale = scale;
				magicDragging = false;
				break;
			}
		}
	}

	private void ApplyMagicScrollbarDrag(Vector2 screenPos)
	{
		if (magicScrollBar == null) return;
		if (!MobileExternalUiSystem.TryReadMagicScrollbarMetrics(magicScrollBar, out _, out float viewSize, out float maxViewSize, out bool vertical, out _, includeHandleRect: false))
			return;
		CalculatedStyle inner = magicScrollBar.GetInnerDimensions();
		float size = vertical ? inner.Height : inner.Width;
		if (size <= 1f) return;
		Vector2 uiPos = MobileSpriteLayerLayout.NativeScreenPoint(magicScrollState, screenPos) / magicScrollScale;
		float coord = (vertical ? uiPos.Y - inner.Y : uiPos.X - inner.X) - magicScrollDragOffset;
		float target = MathHelper.Clamp(coord / size * maxViewSize, 0f, maxViewSize - viewSize);
		MobileExternalUiSystem.SetMagicScrollbarPosition(magicScrollBar, target);
		Main.LocalPlayer.mouseInterface = true;
	}

	private void CommitPendingMagicStorageDragOut(bool fresh)
	{
		if (!fresh || !magicDragPendingDrop) return;
		UIState dragState = magicDragState;
		UIElement slot = magicDragSlot;
		Vector2 startPos = magicDragStart;
		Vector2 dropPos = magicDragReleasePos;
		float scale = magicDragScale;
		bool sourceValid = MatchesMagicDragItem(MobileExternalUiSystem.ReadVisibleMagicSlot(slot, false, out _));
		ResetMagicDrag();
		if (!sourceValid || !Main.mouseItem.IsAir
			|| Main.LocalPlayer.itemAnimation != 0 || Main.LocalPlayer.itemTime != 0)
			return;
		// Cancelled back inside Magic Storage or dropped outside the inventory area.
		if (MobileExternalUiSystem.BlocksInventory(dropPos)) return;

		Point dropPoint = dropPos.ToPoint();
		InventoryGestureSlot? targetSlot = null;
		foreach (var candidate in gestureSlots) {
			if (!candidate.Locked && candidate.Bounds.Contains(dropPoint)) {
				targetSlot = candidate;
				break;
			}
		}
		if (!targetSlot.HasValue && !HitArea(dropPos)) return;

		int previousOverride = Main.cursorOverride;
		try {
			Main.cursorOverride = 0;
			// Withdraw through Magic Storage's own LeftClick handler for stacking, sound, refresh and net sync.
			Vector2 slotPoint = MobileSpriteLayerLayout.NativeScreenPoint(dragState, startPos) / scale;
			slot.LeftClick(new UIMouseEvent(slot, slotPoint));
			if (Main.mouseItem.IsAir) return;

			if (targetSlot is { } target) {
				if (target.Accepts(Main.mouseItem)) {
					NativeTouchClick(() => ItemSlot.LeftClick(target.Items, target.Context, target.Index));
					if (ReferenceEquals(target.Items, Main.LocalPlayer.inventory) && target.Index < 50) {
						ClearSelectedMagicItem();
						selectedContainerSlot = null;
						selectedSlot = target.Index;
						Main.LocalPlayer.selectedItem = target.Index;
					}
				}
			}

			if (!Main.mouseItem.IsAir)
				Main.mouseItem = Main.LocalPlayer.GetItem(Main.myPlayer, Main.mouseItem, GetItemSettings.InventoryUIToInventorySettingsShowAsNew);
			if (!Main.mouseItem.IsAir)
				slot.LeftClick(new UIMouseEvent(slot, slotPoint));

			Recipe.FindRecipes();
			Main.LocalPlayer.mouseInterface = true;
		} finally {
			Main.cursorOverride = previousOverride;
		}
	}

	[DropTarget("MagicStorage", 30)]
	private bool TryTransferToMagicStorage(Vector2 dropPosition)
	{
		var source = dragSource.Value;
		if (source.Locked || source.Item.IsAir || !Main.mouseItem.IsAir
			|| Main.LocalPlayer.itemAnimation != 0 || Main.LocalPlayer.itemTime != 0)
			return false;
		if (!MobileExternalUiSystem.TryGetMagicStorageDropTarget(dropPosition, out UIState dropState, out UIElement slot, out _, out float scale))
			return false;

		int previousOverride = Main.cursorOverride;
		try {
			Main.cursorOverride = 0;
			if (dragAmount > 0 && dragAmount < source.Item.stack)
				Main.mouseItem = ItemLoader.TransferWithLimit(source.Item, dragAmount);
			else
				NativeTouchClick(() => ItemSlot.LeftClick(source.Items, source.Context, source.Index));

			if (Main.mouseItem.IsAir) return true;
			try {
				// Magic Storage handles stacking, capacity checks, sound, refresh and multiplayer sync.
				slot.LeftClick(new UIMouseEvent(slot, MobileSpriteLayerLayout.NativeScreenPoint(dropState, dropPosition) / scale));
			} finally {
				if (!Main.mouseItem.IsAir) {
					if (source.Item.IsAir || (source.Item.type == Main.mouseItem.type && source.Item.prefix == Main.mouseItem.prefix))
						NativeTouchClick(() => ItemSlot.LeftClick(source.Items, source.Context, source.Index));
					if (!Main.mouseItem.IsAir)
						Main.mouseItem = Main.LocalPlayer.GetItem(Main.myPlayer, Main.mouseItem, GetItemSettings.InventoryUIToInventorySettingsShowAsNew);
				}
			}
			splitSource = null;
			Recipe.FindRecipes();
			Main.LocalPlayer.mouseInterface = true;
			return true;
		} finally {
			Main.cursorOverride = previousOverride;
		}
	}
}
