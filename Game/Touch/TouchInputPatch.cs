using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Threading;
using MobileLauncher.Bootstrap.Compatibility;
using MonoMod.RuntimeDetour;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Input.Touch;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameInput;

namespace MobileLauncher.Patches.Touch;

/// <summary>
/// Feeds FNA's native touch state into Terraria's existing cursor input path.
/// SDL touch-to-mouse synthesis stays disabled, so this is the only touch input
/// adapter for tModLoader.
/// </summary>
internal static class TouchInputPatch
{
    private const int NO_FINGER = -1;

    private delegate void OnIsMouseVisibleChangedOrig(bool visible);
    private delegate void OnIsMouseVisibleChangedHook(OnIsMouseVisibleChangedOrig orig, bool visible);
    private delegate MouseState MouseGetStateOrig();
    private delegate MouseState MouseGetStateHook(MouseGetStateOrig orig);
    private delegate void DrawCursorOrig(Vector2 bonus, bool smart);
    private delegate void DrawCursorHook(DrawCursorOrig orig, Vector2 bonus, bool smart);
    private delegate void DrawCursorSingleOrig(SpriteBatch sb, Color color, float rot, float scale, Vector2 manualPosition, int cursorSlot, int specialMode);
    private delegate void DrawCursorSingleHook(DrawCursorSingleOrig orig, SpriteBatch sb, Color color, float rot, float scale, Vector2 manualPosition, int cursorSlot, int specialMode);

    private static int _primaryFingerId = NO_FINGER;
    private static Vector2 _lastPosition;
    private static bool _touchPressed;
    private static bool _touchInputActive;
    private static bool _menuPressHeld, _menuPressConsumed;
    private static int _menuPressMode;
    private static Terraria.UI.UIState? _menuPressState;
    [DllImport("main", EntryPoint = "tml_pocket_hardware_input_active")]
    private static extern int HardwareInputActive();
    [DllImport("main", EntryPoint = "tml_pocket_read_surface_mouse")]
    private static extern int ReadSurfaceMouse(out float x, out float y, out int buttons);
    private static bool _hasSurfaceMouseBridge = true;
    private static bool _hasHardwareInputBridge = true;
    private static MouseState? _surfaceMouse;
    private static bool _usingHardwareMouse;
    private static long _hardwareMouseSeq;
    private static int _syntheticWheelDelta;
    private static bool _hasNativeMouse;
    private static long _nextIdleMousePollMs;
    private static int _lastNativeMouseX, _lastNativeMouseY, _lastNativeScrollWheel;
    [ThreadStatic] private static bool _samplingNativeMouse;
    private static long _activeTouchDevice;
    private static TouchLocation[] _touches = Array.Empty<TouchLocation>();
    private static TouchLocation[] _previousTouches = Array.Empty<TouchLocation>();
    private static readonly FieldInfo _touchDeviceExists = typeof(TouchPanel).GetField(
        "TouchDeviceExists", BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingFieldException("FNA TouchPanel.TouchDeviceExists not found");
    private static readonly Action<bool> _setTouchDeviceExists = CreateStaticFieldSetter<bool>(_touchDeviceExists);
    private static long _pollCount, _mouseInputCalls;
    private static long _nextPoll;
    private static long _nextDiagnostic, _nextError;
    private static int _lastDeviceCount = -1;
    private static bool _reportedFingers;
    private static bool _lastDiagnosticPressed;
    private static bool _lastFinalPressed;
    private static long _pressedSamples, _releasedSamples, _finalPressedSamples;
    private static bool _hadTouches;
    private static bool _nativeCursorHidden;
    private static long _nextAppContextRefreshMs;
    private static bool _cachedShowMouseCursor;
    private static Func<(Vector2 Position, bool Pressed)?>? _cachedTrackpadInput;
    private static Func<Vector2?>? _cachedMapRightClick;
    private static bool _mapRightDown;
    private static Func<int?>? _cachedFpsFinger;
    private static Func<int, bool>? _cachedKeyboardFinger;

    public static void Apply(List<IDisposable> hooks, Assembly tModLoaderAssembly)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var platform = typeof(TouchPanel).Assembly.GetType("Microsoft.Xna.Framework.SDL2_FNAPlatform", true)!;
        _touches = (TouchLocation[])typeof(TouchPanel).GetField("touches", flags)!.GetValue(null)!;
        _previousTouches = new TouchLocation[_touches.Length];
        // FrameworkDispatcher and input hooks run every frame (or up to 1 kHz).
        // Use strongly typed MonoMod hooks to avoid reflection dispatch, object[]
        // allocations, and MouseState boxing.
        hooks.Add(new Hook(platform.GetMethod("UpdateTouchPanelState", flags)!,
            (Action<Action>)PollTouchStateHook));
        hooks.Add(new Hook(typeof(FrameworkDispatcher).GetMethod("Update", flags)!,
            (Action<Action>)DispatcherHook));
        hooks.Add(new Hook(platform.GetMethod("OnIsMouseVisibleChanged", flags)!,
            (OnIsMouseVisibleChangedHook)OnIsMouseVisibleChangedHookImpl));
        hooks.Add(new Hook(typeof(PlayerInput).GetMethod("MouseInput", flags)!,
            (Action<Action>)PlayerInputMouseInputHook));
        var getState = typeof(Mouse).GetMethod("GetState", flags, null, Type.EmptyTypes, null)!;
        hooks.Add(new Hook(getState, (MouseGetStateHook)MouseGetStateHookImpl));
        foreach (var type in new[] { typeof(Main), typeof(Terraria.Utils) })
        {
            foreach (var method in type.GetMethods(flags).Where(method =>
                method.Name is "DrawCursor" or "DrawCursorSingle" or "DrawInterface_36_Cursor"))
            {
                hooks.Add(CreateCursorVisibilityHook(method));
            }
        }
        AppContext.SetData("MobileLauncher.HardwareMouseSeq", (Func<long>)(() => Volatile.Read(ref _hardwareMouseSeq)));
        AppContext.SetData("MobileLauncher.NotifySyntheticWheel", (Action<int>)(delta => Interlocked.Add(ref _syntheticWheelDelta, delta)));
        AppContext.SetData("MobileLauncher.SetShowMouseCursor", (Action<bool>)(visible => _cachedShowMouseCursor = visible));
        Patcher.Log($"Adapter applied; native contacts -> FNA -> MobileJoystick; capacity={_touches.Length}.");
    }

    private static Action<T> CreateStaticFieldSetter<T>(FieldInfo field)
    {
        try
        {
            var dm = new DynamicMethod(
                $"Set_{field.DeclaringType?.Name}_{field.Name}",
                typeof(void),
                new[] { typeof(T) },
                field.DeclaringType ?? typeof(TouchInputPatch),
                skipVisibility: true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Stsfld, field);
            il.Emit(OpCodes.Ret);
            return dm.CreateDelegate<Action<T>>();
        }
        catch
        {
            return value => field.SetValue(null, value);
        }
    }

    private static IDisposable CreateCursorVisibilityHook(MethodInfo method)
    {
        ParameterInfo[] parameters = method.GetParameters();
        if (parameters.Length == 0 && method.ReturnType == typeof(void))
        {
            return new Hook(method, (Action<Action>)DrawCursorNoArgHook);
        }

        if (parameters.Length == 2 &&
            parameters[0].ParameterType == typeof(Vector2) &&
            parameters[1].ParameterType == typeof(bool) &&
            method.ReturnType == typeof(void))
        {
            return new Hook(method, (DrawCursorHook)DrawCursorMainHook);
        }

        if (parameters.Length == 7 &&
            parameters[0].ParameterType == typeof(SpriteBatch) &&
            parameters[1].ParameterType == typeof(Color) &&
            parameters[2].ParameterType == typeof(float) &&
            parameters[3].ParameterType == typeof(float) &&
            parameters[4].ParameterType == typeof(Vector2) &&
            parameters[5].ParameterType == typeof(int) &&
            parameters[6].ParameterType == typeof(int) &&
            method.ReturnType == typeof(void))
        {
            return new Hook(method, (DrawCursorSingleHook)DrawCursorSingleHookImpl);
        }

        return new RuntimeMethodHook(method, (_, next) =>
            ShouldShowMouseCursor() ? next() : null);
    }

    private static void RefreshAppContextCacheIfNeeded()
    {
        long now = Environment.TickCount64;
        if (now < _nextAppContextRefreshMs)
        {
            return;
        }
        _nextAppContextRefreshMs = now + 250;
        _cachedShowMouseCursor = AppContext.TryGetSwitch("MobileLauncher.ShowMouseCursor", out var visible) && visible;
        _cachedTrackpadInput = AppContext.GetData("MobileLauncher.TrackpadInput") as Func<(Vector2 Position, bool Pressed)?>;
        _cachedMapRightClick = AppContext.GetData("MobileLauncher.MapRightClick") as Func<Vector2?>;
        _cachedFpsFinger = AppContext.GetData("MobileLauncher.FpsFinger") as Func<int?>;
        _cachedKeyboardFinger = AppContext.GetData("MobileLauncher.KeyboardFinger") as Func<int, bool>;
    }

    private static bool ShouldShowMouseCursor()
    {
        if (PlayerInput.UsingGamepad || _surfaceMouse.HasValue)
        {
            return true;
        }

        RefreshAppContextCacheIfNeeded();
        return _cachedShowMouseCursor;
    }

    private static void OnIsMouseVisibleChangedHookImpl(OnIsMouseVisibleChangedOrig orig, bool visible) =>
        HideNativeCursorPrefix();

    private static void PlayerInputMouseInputHook(Action original) => PlayerInputMouseInputPrefix();

    private static MouseState MouseGetStateHookImpl(MouseGetStateOrig orig)
    {
        var state = orig();
        if (_samplingNativeMouse)
        {
            return state;
        }

        MouseGetStatePostfix(ref state);
        return state;
    }

    private static MouseState ReadNativeMouseState()
    {
        _samplingNativeMouse = true;
        try
        {
            return Mouse.GetState();
        }
        finally
        {
            _samplingNativeMouse = false;
        }
    }

    private static void DrawCursorNoArgHook(Action orig)
    {
        if (ShouldShowMouseCursor()) orig();
    }

    private static void DrawCursorMainHook(DrawCursorOrig orig, Vector2 bonus, bool smart)
    {
        if (ShouldShowMouseCursor()) orig(bonus, smart);
    }

    private static void DrawCursorSingleHookImpl(
        DrawCursorSingleOrig orig,
        SpriteBatch sb,
        Color color,
        float rot,
        float scale,
        Vector2 manualPosition,
        int cursorSlot,
        int specialMode)
    {
        if (ShouldShowMouseCursor()) orig(sb, color, rot, scale, manualPosition, cursorSlot, specialMode);
    }

    private static void PollTouchStateHook(Action original) => UpdateTouchPanelStatePrefix();

    private static void DispatcherHook(Action original)
    {
        FrameworkDispatcherUpdatePrefix();
        original();
    }

    private static bool UpdateTouchPanelStatePrefix()
    {
        // FNA's wait loop may call this hundreds of thousands of times per second.
        // Poll at most 1 kHz; MobileJoystick separately preserves SDL press/release edges.
        long now = Stopwatch.GetTimestamp();
        if (now < _nextPoll) return false;
        _nextPoll = now + Math.Max(1, Stopwatch.Frequency / 1000);
        try
        {
            PollTouchState();
        }
        catch (Exception ex)
        {
            Array.Clear(_touches, 0, _touches.Length);
            ResetTouchState();
            ReportError("Native touch state polling failed", ex);
        }
        return false;
    }

    // FNA otherwise skips TouchPanel.Update until a device is detected at game
    // creation or a FINGERDOWN is dispatched. Keep its normal update path (and
    // mod hooks) running, including devices first discovered after startup.
    public static void FrameworkDispatcherUpdatePrefix()
    {
        _setTouchDeviceExists(true);
    }

    private static void PollTouchState()
    {
        _pollCount++;
        long device = GetActiveTouchDevice(out int deviceCount);
        int count = device == 0 ? 0 : Math.Max(0, Math.Min(SDL2.SDL.SDL_GetNumTouchFingers(device), _touches.Length));
        ReportPolling(device, count, deviceCount);
        if (count == 0 && !_hadTouches)
        {
            return;
        }

        Array.Copy(_touches, _previousTouches, _touches.Length);
        Array.Clear(_touches, 0, _touches.Length);
        int written = 0;
        for (int i = 0; i < count; i++)
        {
            var pointer = SDL2.SDL.SDL_GetTouchFinger(device, i);
            if (pointer == IntPtr.Zero) continue;
            SDL2.SDL.SDL_Finger finger;
            unsafe
            {
                finger = Unsafe.ReadUnaligned<SDL2.SDL.SDL_Finger>((void*)pointer);
            }
            int id = (int)finger.id;
            var position = new Vector2(
                (float)Math.Round(finger.x * TouchPanel.DisplayWidth),
                (float)Math.Round(finger.y * TouchPanel.DisplayHeight));
            var previous = default(TouchLocation);
            foreach (var touch in _previousTouches)
            {
                if (touch.Id == id && (touch.State == TouchLocationState.Pressed || touch.State == TouchLocationState.Moved))
                {
                    previous = touch;
                    break;
                }
            }
            // SDL compacts its finger list on release; only the ID is stable.
            _touches[written++] = previous.State == TouchLocationState.Invalid
                ? new TouchLocation(id, TouchLocationState.Pressed, position)
                : new TouchLocation(id, TouchLocationState.Moved, position, previous.State, previous.Position);
        }

        int activeCount = written;
        foreach (var previous in _previousTouches)
        {
            if (written == _touches.Length) break;
            if (previous.State != TouchLocationState.Pressed && previous.State != TouchLocationState.Moved) continue;
            bool stillDown = false;
            for (int i = 0; i < activeCount; i++)
            {
                if (_touches[i].Id == previous.Id)
                {
                    stillDown = true;
                    break;
                }
            }
            if (!stillDown)
                _touches[written++] = new TouchLocation(previous.Id, TouchLocationState.Released, previous.Position, previous.State, previous.Position);
        }
        _hadTouches = written > 0;
        if (Patcher.ShouldTrace("fna-touch"))
        {
            bool edge = false;
            for (int i = 0; i < written; i++)
                edge |= _touches[i].State == TouchLocationState.Pressed || _touches[i].State == TouchLocationState.Released;
            string contacts = "";
            for (int i = 0; i < written; i++)
                contacts += $" {_touches[i].Id}:{_touches[i].State}@{_touches[i].Position}";
            Patcher.TraceMessage(
                "fna-touch",
                $"polls={_pollCount}, device={device}, active={activeCount}, written={written}, " +
                $"display={TouchPanel.DisplayWidth}x{TouchPanel.DisplayHeight}, contacts=[{contacts.Trim()}]",
                edge);
        }
    }

    private static long GetActiveTouchDevice(out int deviceCount)
    {
        if (_activeTouchDevice != 0 && SDL2.SDL.SDL_GetNumTouchFingers(_activeTouchDevice) > 0)
        {
            deviceCount = -1;
            return _activeTouchDevice;
        }
        deviceCount = SDL2.SDL.SDL_GetNumTouchDevices();
        for (int i = 0; i < deviceCount; i++)
        {
            long device = SDL2.SDL.SDL_GetTouchDevice(i);
            // SDL_MOUSE_TOUCHID (-1) represents mouse-to-touch synthesis.
            if (device != 0 && device != -1 && SDL2.SDL.SDL_GetNumTouchFingers(device) > 0)
            {
                _activeTouchDevice = device;
                return device;
            }
        }
        _activeTouchDevice = 0;
        return 0;
    }

    private static bool ReadNativeHardwareInputActive()
    {
        if (!_hasHardwareInputBridge)
        {
            return false;
        }

        try
        {
            return HardwareInputActive() != 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _hasHardwareInputBridge = false;
            return false;
        }
    }

    internal static bool ShouldAcceptFallbackHardwareMouse(
        bool isAndroid,
        bool nativeHardwareInputActive,
        bool hwAnyButton,
        bool hwMoved,
        bool hwScrolled)
    {
        if (isAndroid && !nativeHardwareInputActive)
        {
            return false;
        }

        return hwAnyButton || hwMoved || hwScrolled;
    }

    private static void SyncNativeMouseBaseline(MouseState nativeMouse)
    {
        _lastNativeMouseX = nativeMouse.X;
        _lastNativeMouseY = nativeMouse.Y;
        _lastNativeScrollWheel = nativeMouse.ScrollWheelValue;
        _hasNativeMouse = true;
    }

    public static bool PlayerInputMouseInputPrefix()
    {
        try
        {
            _mouseInputCalls++;
            if (_mouseInputCalls == 1) Patcher.Log("Terraria input hook running.");

            RefreshAppContextCacheIfNeeded();
            var trackpad = _cachedTrackpadInput;
            var pointer = trackpad?.Invoke();
            // FNA may have consumed a wheel event even while a finger owns the cursor.
            MouseState nativeMouse = ReadNativeMouseState();
            int syntheticWheelDelta = Interlocked.Exchange(ref _syntheticWheelDelta, 0);
            if (syntheticWheelDelta != 0)
            {
                _lastNativeScrollWheel = unchecked(_lastNativeScrollWheel + syntheticWheelDelta);
            }
            PlayerInput.ScrollWheelValue += nativeMouse.ScrollWheelValue;
            var mapClick = _cachedMapRightClick?.Invoke();
            _mapRightDown = mapClick.HasValue;
            if (mapClick is Vector2 screen) {
                var scale = PlayerInput.RawMouseScale;
                pointer = (new Vector2(screen.X / scale.X, screen.Y / scale.Y), false);
            }
            int status = 0, buttons = 0;
            float x = 0, y = 0;
            if (_hasSurfaceMouseBridge)
            {
                try { status = ReadSurfaceMouse(out x, out y, out buttons); }
                catch (EntryPointNotFoundException) { _hasSurfaceMouseBridge = false; }
            }
            _surfaceMouse = null;
            if (status != 0 && (status == 2 || !PlayerInput.UsingGamepad))
            {
                // Android absolute positions are normalized in the game view. Map to the
                // backbuffer once, independent of FNA's cached SDL window dimensions.
                nativeMouse = SurfaceMouseState(x, y, buttons, nativeMouse.ScrollWheelValue,
                    PlayerInput.RealScreenWidth, PlayerInput.RealScreenHeight);
                _surfaceMouse = nativeMouse;
                _lastPosition = new Vector2(nativeMouse.X, nativeMouse.Y);
                _usingHardwareMouse = true;
                _touchInputActive = _touchPressed = _mapRightDown = false;
                _primaryFingerId = NO_FINGER;
                pointer = null;
                SyncNativeMouseBaseline(nativeMouse);
                if (status == 2) Interlocked.Increment(ref _hardwareMouseSeq);
            }
            else if (pointer is { } sample)
            {
                _primaryFingerId = NO_FINGER;
                _lastPosition = sample.Position;
                _touchPressed = sample.Pressed;
                _touchInputActive = true;
                _usingHardwareMouse = false;
                SyncNativeMouseBaseline(nativeMouse);
            }
            else
            {
                _touchInputActive = TryReadTouch(out _, out _);
                if (_touchInputActive)
                {
                    _usingHardwareMouse = false;
                    SyncNativeMouseBaseline(nativeMouse);
                }
                else
                {
                    bool isAndroid = OperatingSystem.IsAndroid();
                    bool nativeHwActive = isAndroid && ReadNativeHardwareInputActive();
                    long nowMs = Environment.TickCount64;
                    bool shouldPollMouse = _usingHardwareMouse || !_hasNativeMouse || nowMs >= _nextIdleMousePollMs;
                    bool hwAnyButton = false;
                    bool hwMoved = false;
                    bool hwScrolled = false;
                    if (shouldPollMouse)
                    {
                        if (!_usingHardwareMouse)
                        {
                            _nextIdleMousePollMs = nowMs + 100;
                        }
                        hwAnyButton = nativeMouse.LeftButton == ButtonState.Pressed
                            || nativeMouse.RightButton == ButtonState.Pressed
                            || nativeMouse.MiddleButton == ButtonState.Pressed
                            || nativeMouse.XButton1 == ButtonState.Pressed
                            || nativeMouse.XButton2 == ButtonState.Pressed;
                        hwMoved = _hasNativeMouse && (nativeMouse.X != _lastNativeMouseX || nativeMouse.Y != _lastNativeMouseY);
                        hwScrolled = _hasNativeMouse && nativeMouse.ScrollWheelValue != _lastNativeScrollWheel;
                        SyncNativeMouseBaseline(nativeMouse);
                    }

                    if (ShouldAcceptFallbackHardwareMouse(isAndroid, nativeHwActive, hwAnyButton, hwMoved, hwScrolled))
                    {
                        _usingHardwareMouse = true;
                        Interlocked.Increment(ref _hardwareMouseSeq);
                        _lastPosition = new Vector2(nativeMouse.X, nativeMouse.Y);
                    }
                    else if (PlayerInput.UsingGamepad || (isAndroid && !nativeHwActive))
                    {
                        _usingHardwareMouse = false;
                    }
                    else if (_usingHardwareMouse)
                    {
                        _lastPosition = new Vector2(nativeMouse.X, nativeMouse.Y);
                    }
                }
            }
            var position = _lastPosition;
            var pressed = _touchPressed;
            if (!_nativeCursorHidden)
            {
                SDL2.SDL.SDL_ShowCursor(0);
                _nativeCursorHidden = true;
            }
            ApplyTouchToPlayerInput(position, pressed, pointer.HasValue, nativeMouse, _touchInputActive || _usingHardwareMouse);
            if (pressed) _pressedSamples++; else _releasedSamples++;
            bool edge = pressed != _lastDiagnosticPressed;
            _lastDiagnosticPressed = pressed;
            if (Patcher.ShouldTrace("adapter"))
            {
                Patcher.TraceMessage(
                    "adapter",
                    $"calls={_mouseInputCalls}, pressSamples={_pressedSamples}, releaseSamples={_releasedSamples}, " +
                    $"selected={_primaryFingerId}, active={_touchInputActive}, pressed={pressed}, touch={position}, " +
                    $"surfaceMouse={_surfaceMouse.HasValue}, buttons={buttons}, rawScale={PlayerInput.RawMouseScale}, mouse={PlayerInput.MouseInfo.X},{PlayerInput.MouseInfo.Y}, " +
                    $"keys=[{string.Join(",", PlayerInput.MouseKeys)}], gameActive={Main.instance?.IsActive}, " +
                    $"menu={Main.gameMenu}/{Main.menuMode}, screen={Main.screenWidth}x{Main.screenHeight}",
                    edge);
            }
            return false;
        }
        catch (Exception ex)
        {
            ResetTouchState();
            PlayerInput.MouseKeys.Clear();
            PlayerInput.MouseInfoOld = PlayerInput.MouseInfo;
            PlayerInput.MouseInfo = default;
            ReportError("Touch adapter failed; mouse fallback is disabled", ex);
            return false;
        }
    }

    public static void FinalInputDiagnosticPostfix()
    {
        bool pressed = Main.mouseLeft;
        if (pressed) _finalPressedSamples++;
        bool edge = pressed != _lastFinalPressed;
        _lastFinalPressed = pressed;
        if (Patcher.ShouldTrace("terraria-input"))
        {
            Patcher.TraceMessage(
                "terraria-input",
                $"left={Main.mouseLeft}, leftRelease={Main.mouseLeftRelease}, " +
                $"triggerLeft={PlayerInput.Triggers.Current.MouseLeft}, pressedSamples={_finalPressedSamples}, " +
                $"mouse={Main.mouseX},{Main.mouseY}, inputMode={PlayerInput.CurrentInputMode}, " +
                $"gameActive={Main.instance?.IsActive}, menu={Main.gameMenu}/{Main.menuMode}",
                edge);
        }
    }

    public static void MouseGetStatePostfix(ref MouseState __result)
    {
        if (_surfaceMouse is { } mouse)
        {
            // Consumers of Mouse.GetState apply RawMouseScale themselves.
            var scale = PlayerInput.RawMouseScale;
            __result = new MouseState((int)MathF.Round(mouse.X / (scale.X > 0 ? scale.X : 1)),
                (int)MathF.Round(mouse.Y / (scale.Y > 0 ? scale.Y : 1)), __result.ScrollWheelValue,
                mouse.LeftButton, mouse.MiddleButton, mouse.RightButton, mouse.XButton1, mouse.XButton2);
            return;
        }
        bool blockMenuPress = MenuPressConsumed();
        if ((_usingHardwareMouse || PlayerInput.UsingGamepad) && !_touchInputActive && !blockMenuPress)
        {
            return;
        }

        // Mirror PlayerInput's primary button even on the touch UP sample. The
        // Android SDL mouse can still say DOWN while the finger queue says UP.
        __result = new MouseState(
            (int)_lastPosition.X,
            (int)_lastPosition.Y,
            __result.ScrollWheelValue,
            blockMenuPress || _mapRightDown ? ButtonState.Released : _touchInputActive
                ? (_touchPressed ? ButtonState.Pressed : ButtonState.Released) : __result.LeftButton,
            __result.MiddleButton,
            _mapRightDown ? ButtonState.Pressed : __result.RightButton,
            __result.XButton1,
            __result.XButton2
        );
    }

    public static bool HideGameCursorPrefix()
    {
        SDL2.SDL.SDL_ShowCursor(0);
        return false;
    }

    public static bool SkipGameCursorLayer()
    {
        return false;
    }

    public static bool SkipDirectCursorTextureDraw()
    {
        return false;
    }

    public static bool HideNativeCursorPrefix()
    {
        SDL2.SDL.SDL_ShowCursor(0);
        _nativeCursorHidden = true;
        return false;
    }

    private static bool TryReadTouch(out Vector2 position, out bool pressed)
    {
        var touches = TouchPanel.GetState();
        int? hudFinger = _cachedFpsFinger?.Invoke();
        var keyboardFinger = _cachedKeyboardFinger;
        TouchLocation selected = default;
        var found = false;

        if (_primaryFingerId != NO_FINGER)
        {
            foreach (var touch in touches)
            {
                if (touch.Id == _primaryFingerId && touch.Id != hudFinger && keyboardFinger?.Invoke(touch.Id) != true)
                {
                    selected = touch;
                    found = true;
                    break;
                }
            }
        }

        if (!found)
        {
            foreach (var touch in touches)
            {
                if (touch.Id != hudFinger && keyboardFinger?.Invoke(touch.Id) != true && (touch.State == TouchLocationState.Pressed || touch.State == TouchLocationState.Moved))
                {
                    selected = touch;
                    _primaryFingerId = touch.Id;
                    found = true;
                    break;
                }
            }
        }

        if (!found)
        {
            _primaryFingerId = NO_FINGER;
            _touchPressed = false;
            position = _lastPosition;
            pressed = false;
            return false;
        }

        position = selected.Position;
        pressed = selected.State is TouchLocationState.Pressed or TouchLocationState.Moved;
        _lastPosition = position;
        _touchPressed = pressed;

        if (!pressed)
        {
            _primaryFingerId = NO_FINGER;
        }

        return true;
    }

    private static bool MenuPressConsumed()
    {
        // A held press belongs to the menu that received its DOWN. Widgets may
        // poll Mouse.GetState again after switching UIState in the same frame.
        if (!_menuPressHeld || _menuPressConsumed) return _menuPressConsumed;
        var state = Main.gameMenu && Main.menuMode == 888 ? Main.MenuUI?.CurrentState : null;
        bool fromHub = _menuPressState is Terraria.GameContent.UI.States.UIWorkshopHub;
        bool toHub = state is Terraria.GameContent.UI.States.UIWorkshopHub;
        if ((fromHub || toHub) && (!Main.hasFocus || Main.menuMode != _menuPressMode
            || !ReferenceEquals(state, _menuPressState)))
            _menuPressConsumed = true;
        return _menuPressConsumed;
    }

    private static void ApplyTouchToPlayerInput(Vector2 position, bool pressed, bool relative, MouseState nativeMouse, bool hasPointerInput)
    {
        bool primaryDown = pressed || (_usingHardwareMouse && nativeMouse.LeftButton == ButtonState.Pressed);
        if (!pressed) {
            _menuPressHeld = _menuPressConsumed = false;
            _menuPressState = null;
        } else if (!_menuPressHeld && Main.gameMenu && HardwareInputActive() == 0) {
            // SDL mouse mirroring can also supply a physical mouse sample.
            _menuPressHeld = true;
            _menuPressMode = Main.menuMode;
            _menuPressState = Main.menuMode == 888 ? Main.MenuUI?.CurrentState : null;
        }
        bool blockMenuPress = MenuPressConsumed();
        if (!hasPointerInput && PlayerInput.UsingGamepad)
        {
            // Keep Terraria's gamepad UI navigation cursor and input mode intact while touch and hardware mouse are idle.
            PlayerInput.MouseInfoOld = PlayerInput.MouseInfo;
            PlayerInput.MouseKeys.Clear();
            PlayerInput.Triggers.Current.UsedMovementKey = false;
            return;
        }
        var scaledPosition = _surfaceMouse.HasValue ? position : ScaleTouchPosition(position);
        var scaledX = (int)scaledPosition.X;
        var scaledY = (int)scaledPosition.Y;
        var oldMouse = PlayerInput.MouseInfo;
        var leftButton = primaryDown && !blockMenuPress ? ButtonState.Pressed : ButtonState.Released;
        var mouseState = new MouseState(
            scaledX,
            scaledY,
            nativeMouse.ScrollWheelValue,
            leftButton,
            nativeMouse.MiddleButton,
            _mapRightDown ? ButtonState.Pressed : nativeMouse.RightButton,
            nativeMouse.XButton1,
            nativeMouse.XButton2
        );

        PlayerInput.MouseInfoOld = oldMouse;
        PlayerInput.MouseInfo = mouseState;

        var changed = scaledX != oldMouse.X || scaledY != oldMouse.Y
            || mouseState.LeftButton != oldMouse.LeftButton
            || mouseState.RightButton != oldMouse.RightButton
            || mouseState.MiddleButton != oldMouse.MiddleButton
            || mouseState.XButton1 != oldMouse.XButton1
            || mouseState.XButton2 != oldMouse.XButton2
            || mouseState.ScrollWheelValue != oldMouse.ScrollWheelValue;
        if (changed || relative)
        {
            PlayerInput.MouseX = scaledX;
            PlayerInput.MouseY = scaledY;
        }
        if (changed)
        {
            if (!PlayerInput.PreventFirstMousePositionGrab)
            {
                PlayerInput.SettingsForUI.SetCursorMode(CursorMode.Mouse);
            }

            PlayerInput.PreventFirstMousePositionGrab = false;
        }

        PlayerInput.MouseKeys.Clear();
        bool anyPressed = leftButton == ButtonState.Pressed
            || mouseState.RightButton == ButtonState.Pressed
            || mouseState.MiddleButton == ButtonState.Pressed
            || mouseState.XButton1 == ButtonState.Pressed
            || mouseState.XButton2 == ButtonState.Pressed;
        if (Main.instance != null && Main.instance.IsActive)
        {
            if (leftButton == ButtonState.Pressed) PlayerInput.MouseKeys.Add("Mouse1");
            if (mouseState.RightButton == ButtonState.Pressed) PlayerInput.MouseKeys.Add("Mouse2");
            if (mouseState.MiddleButton == ButtonState.Pressed) PlayerInput.MouseKeys.Add("Mouse3");
            if (mouseState.XButton1 == ButtonState.Pressed) PlayerInput.MouseKeys.Add("Mouse4");
            if (mouseState.XButton2 == ButtonState.Pressed) PlayerInput.MouseKeys.Add("Mouse5");
        }

        if (anyPressed || changed)
        {
            PlayerInput.CurrentInputMode = InputMode.Mouse;
        }
        PlayerInput.Triggers.Current.UsedMovementKey = false;
    }

    private static MouseState SurfaceMouseState(float x, float y, int buttons, int wheel, int width, int height)
    {
        ButtonState Button(int mask) => (buttons & mask) != 0 ? ButtonState.Pressed : ButtonState.Released;
        return new MouseState((int)MathF.Round(x * Math.Max(0, width - 1)), (int)MathF.Round(y * Math.Max(0, height - 1)),
            wheel, Button(1), Button(4), Button(2), Button(8), Button(16));
    }

    private static Vector2 ScaleTouchPosition(Vector2 position)
    {
        return new Vector2(
            position.X * PlayerInput.RawMouseScale.X,
            position.Y * PlayerInput.RawMouseScale.Y
        );
    }

    private static void ResetTouchState()
    {
        _primaryFingerId = NO_FINGER;
        _lastPosition = default;
        _surfaceMouse = null;
        _mapRightDown = false;
        _menuPressHeld = _menuPressConsumed = false;
        _menuPressState = null;
        _touchPressed = false;
        _touchInputActive = false;
        _usingHardwareMouse = false;
    }

    private static void ReportPolling(long device, int fingers, int knownDeviceCount)
    {
        long now = Environment.TickCount64;
        if (now < _nextDiagnostic && _lastDeviceCount >= 0 && (fingers == 0 || _reportedFingers) && (knownDeviceCount < 0 || knownDeviceCount == _lastDeviceCount))
        {
            return;
        }
        int devices = knownDeviceCount >= 0 ? knownDeviceCount : SDL2.SDL.SDL_GetNumTouchDevices();
        if (devices == _lastDeviceCount && now < _nextDiagnostic && (fingers == 0 || _reportedFingers)) return;
        _lastDeviceCount = devices;
        _nextDiagnostic = now + 30000;
        _reportedFingers |= fingers > 0;
        string deviceList = "";
        for (int i = 0; i < devices; i++)
        {
            long id = SDL2.SDL.SDL_GetTouchDevice(i);
            deviceList += $" {id}:{SDL2.SDL.SDL_GetNumTouchFingers(id)}";
        }
        Patcher.Log($"Runtime: mode=mod, mouseFallback=disabled, polls={_pollCount}, mouseInputCalls={_mouseInputCalls}, devices={devices} [{deviceList.Trim()}], activeDevice={device}, fingers={fingers}, display={TouchPanel.DisplayWidth}x{TouchPanel.DisplayHeight}, adapterActive={_touchInputActive}.");
    }

    internal static void ReportHeartbeat()
    {
        // Read counters only. SDL polling and game state must stay on the game thread.
        Patcher.Log($"Heartbeat: tick={Environment.TickCount64}, polls={System.Threading.Volatile.Read(ref _pollCount)}, " +
            $"mouseInputCalls={System.Threading.Volatile.Read(ref _mouseInputCalls)}, " +
            $"pressSamples={System.Threading.Volatile.Read(ref _pressedSamples)}, " +
            $"releaseSamples={System.Threading.Volatile.Read(ref _releasedSamples)}, " +
            $"finalPressedSamples={System.Threading.Volatile.Read(ref _finalPressedSamples)}.");
    }

    private static void ReportError(string message, Exception error)
    {
        long now = Environment.TickCount64;
        if (now < _nextError) return;
        _nextError = now + 5000;
        Patcher.Log($"{message}: {error}");
    }
}
