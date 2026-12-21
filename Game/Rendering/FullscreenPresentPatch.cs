using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MobileLauncher.Bootstrap.Platform;
using Terraria;

namespace MobileLauncher.Patches.Rendering;

internal static class FullscreenPresentPatch
{
    internal enum SurfaceBackend
    {
        Unknown,
        Egl,
        SdlGpu,
    }

    private readonly record struct PresentSizes(
        Point Surface, Point Backbuffer, Point Viewport, Point Preferred, Point Screen,
        Point? ScreenTarget, Point? TileTarget);

    private const long DisplaySizePollIntervalMs = 500;
    private const long EglSizePollIntervalMs = 250;
    private const int MaxPresentLogCheckFrames = 300;

    private static PresentSizes? _lastPresentSizes;
    private static int _presentLogCount;
    private static int _presentLogCheckedFrames;
    private static bool? _isAndroidVideoDriver;
    private static SurfaceBackend _surfaceBackend;
    private static GraphicsDevice? _lastDevice;
    private static IntPtr _lastWindow;
    private static Microsoft.Xna.Framework.Game? _observedGame;

    internal static void InvalidateSurface(object? sender, EventArgs args)
    {
        _surfaceBackend = SurfaceBackend.Unknown;
        _nextDisplayPollTickMs = 0;
        _lastSyncedWindow = IntPtr.Zero;
        _cachedDisplayWidth = _cachedDisplayHeight = 0;
    }

    private static void ObserveWindow(Microsoft.Xna.Framework.Game? game)
    {
        if (ReferenceEquals(game, _observedGame)) return;
        if (_observedGame is { } old)
        {
            old.Activated -= InvalidateSurface;
            old.Deactivated -= InvalidateSurface;
            old.Window.ClientSizeChanged -= InvalidateSurface;
            old.Window.OrientationChanged -= InvalidateSurface;
        }
        _observedGame = game;
        if (game is null) return;
        game.Activated += InvalidateSurface;
        game.Deactivated += InvalidateSurface;
        game.Window.ClientSizeChanged += InvalidateSurface;
        game.Window.OrientationChanged += InvalidateSurface;
    }

    private static int _cachedDisplayWidth;
    private static int _cachedDisplayHeight;
    private static long _nextDisplayPollTickMs;
    private static IntPtr _lastSyncedWindow;
    private static int _lastSyncedWidth;
    private static int _lastSyncedHeight;

    internal static SurfaceBackend CachedSurfaceBackend => _surfaceBackend;

    internal static void ResetCachedSurfaceState()
    {
        ObserveWindow(null);
        _lastPresentSizes = null;
        _presentLogCount = 0;
        _presentLogCheckedFrames = 0;
        _isAndroidVideoDriver = null;
        _surfaceBackend = SurfaceBackend.Unknown;
        _lastDevice = null;
        _lastWindow = IntPtr.Zero;
        _cachedDisplayWidth = 0;
        _cachedDisplayHeight = 0;
        _nextDisplayPollTickMs = 0;
        _lastSyncedWindow = IntPtr.Zero;
        _lastSyncedWidth = 0;
        _lastSyncedHeight = 0;
    }

    private static bool IsAndroidVideoDriver()
    {
        if (_isAndroidVideoDriver is bool cached)
        {
            return cached;
        }

        string? driver = SDL2.SDL.SDL_GetCurrentVideoDriver();
        if (string.IsNullOrEmpty(driver))
        {
            return false;
        }

        bool isAndroid = string.Equals(driver, "Android", StringComparison.Ordinal);
        _isAndroidVideoDriver = isAndroid;
        return isAndroid;
    }

    internal static bool SynchronizeDrawableSize(IntPtr window, int width, int height)
    {
        if (window == IntPtr.Zero || width <= 0 || height <= 0)
        {
            return false;
        }

        SDL2.SDL.SDL_GL_GetDrawableSize(window, out int oldWidth, out int oldHeight);
        if (oldWidth == width && oldHeight == height)
        {
            _lastSyncedWindow = window;
            _lastSyncedWidth = width;
            _lastSyncedHeight = height;
            return false;
        }

        // Android SDL2 reports its logical window size as the GL drawable size.
        // FNA3D must see the real Surface size to allocate a scaling backbuffer.
        SDL2.SDL.SDL_SetWindowSize(window, width, height);
        SDL2.SDL.SDL_GL_GetDrawableSize(window, out int newWidth, out int newHeight);
        _lastSyncedWindow = window;
        _lastSyncedWidth = newWidth;
        _lastSyncedHeight = newHeight;
        bool changed = newWidth != oldWidth || newHeight != oldHeight;
        if (changed)
        {
            Console.WriteLine($"[TModLoaderFullscreenPatch] SDL drawable synchronized: {oldWidth}x{oldHeight} -> {newWidth}x{newHeight}.");
        }

        return changed;
    }

    internal delegate bool EglSizeProbe(out int width, out int height);

    private static readonly EglSizeProbe DefaultEglProbe = EglSurfaceSize.TryGetCurrentSurfaceSize;

    internal static bool TryResolveSurfaceSize(
        IAndroidBridge bridge,
        bool allowLockSdlGpu,
        long nowTickMs,
        EglSizeProbe probeEgl,
        out int width,
        out int height,
        out bool isEgl,
        out bool polledFreshDisplaySize)
    {
        polledFreshDisplaySize = false;

        // A Vulkan fallback is a short-lived cache entry, never a permanent lock.
        if (_surfaceBackend == SurfaceBackend.SdlGpu && nowTickMs < _nextDisplayPollTickMs)
        {
            isEgl = false;
            width = _cachedDisplayWidth;
            height = _cachedDisplayHeight;
            return true;
        }

        if (_surfaceBackend == SurfaceBackend.Egl &&
            _cachedDisplayWidth > 0 &&
            _cachedDisplayHeight > 0 &&
            nowTickMs < _nextDisplayPollTickMs)
        {
            isEgl = true;
            width = _cachedDisplayWidth;
            height = _cachedDisplayHeight;
            return true;
        }

        if (probeEgl(out width, out height) && width > 0 && height > 0)
        {
            _surfaceBackend = SurfaceBackend.Egl;
            _cachedDisplayWidth = width;
            _cachedDisplayHeight = height;
            _nextDisplayPollTickMs = nowTickMs + EglSizePollIntervalMs;
            polledFreshDisplaySize = true;
            isEgl = true;
            return true;
        }

        // SDL_GPU Vulkan has no EGL surface; fall back to Android display bounds
        // so SDL window dimensions stay synchronized across scaled backbuffers.
        polledFreshDisplaySize = true;
        if (bridge.TryGetDisplaySize(out width, out height) && width > 0 && height > 0)
        {
            isEgl = false;
            _cachedDisplayWidth = width;
            _cachedDisplayHeight = height;
            // Keep probing EGL after a transient resume/rotation failure. A
            // single EGL_NO_SURFACE result must not permanently lock SDL_GPU.
            bool retrySoon = !allowLockSdlGpu || _surfaceBackend != SurfaceBackend.SdlGpu;
            _surfaceBackend = allowLockSdlGpu ? SurfaceBackend.SdlGpu : SurfaceBackend.Unknown;
            _nextDisplayPollTickMs = nowTickMs + (retrySoon ? 16 : DisplaySizePollIntervalMs);

            return true;
        }

        isEgl = false;
        return false;
    }

    private static bool TryGetTargetSurfaceSize(
        IAndroidBridge bridge,
        bool allowLockSdlGpu,
        out int width,
        out int height,
        out bool isEgl,
        out bool polledFreshDisplaySize)
    {
        return TryResolveSurfaceSize(
            bridge,
            allowLockSdlGpu,
            Environment.TickCount64,
            DefaultEglProbe,
            out width,
            out height,
            out isEgl,
            out polledFreshDisplaySize);
    }

    internal static bool TryNormalizePortraitBackBufferSize(
        int backBufferWidth,
        int backBufferHeight,
        int surfaceWidth,
        int surfaceHeight,
        out int normalizedWidth,
        out int normalizedHeight)
    {
        if (surfaceWidth > surfaceHeight &&
            backBufferWidth > 0 &&
            backBufferHeight > 0 &&
            backBufferWidth < backBufferHeight)
        {
            normalizedWidth = backBufferHeight;
            normalizedHeight = backBufferWidth;
            return true;
        }

        normalizedWidth = backBufferWidth;
        normalizedHeight = backBufferHeight;
        return false;
    }

    internal static bool NormalizePortraitBackBufferIfLandscape(
        PresentationParameters presentationParameters,
        int surfaceWidth,
        int surfaceHeight)
    {
        bool changed = false;
        if (TryNormalizePortraitBackBufferSize(
                presentationParameters.BackBufferWidth,
                presentationParameters.BackBufferHeight,
                surfaceWidth,
                surfaceHeight,
                out int normalizedWidth,
                out int normalizedHeight))
        {
            presentationParameters.BackBufferWidth = normalizedWidth;
            presentationParameters.BackBufferHeight = normalizedHeight;
            changed = true;
        }

        if (surfaceWidth > surfaceHeight && presentationParameters.DisplayOrientation == DisplayOrientation.Portrait)
        {
            presentationParameters.DisplayOrientation = DisplayOrientation.Default;
            changed = true;
        }

        return changed;
    }

    public static void ResetPrefix(PresentationParameters presentationParameters, IAndroidBridge bridge)
    {
        // Always re-query display bounds and drawable size across a device reset.
        _nextDisplayPollTickMs = 0;
        _lastSyncedWindow = IntPtr.Zero;
        _presentLogCheckedFrames = 0;
        if (presentationParameters.DeviceWindowHandle != _lastWindow)
        {
            _lastWindow = presentationParameters.DeviceWindowHandle;
            _surfaceBackend = SurfaceBackend.Unknown;
        }

        if (IsAndroidVideoDriver() &&
            TryGetTargetSurfaceSize(bridge, allowLockSdlGpu: false, out int width, out int height, out _, out _))
        {
            NormalizePortraitBackBufferIfLandscape(presentationParameters, width, height);
            SynchronizeDrawableSize(presentationParameters.DeviceWindowHandle, width, height);
        }
    }

    public static bool PresentPrefix(GraphicsDevice device, IAndroidBridge bridge, out bool presented)
    {
        presented = false;
        try
        {
            if (!IsAndroidVideoDriver())
            {
                return true;
            }

            ObserveWindow(Main.instance);
            var parameters = device.PresentationParameters;
            IntPtr window = parameters.DeviceWindowHandle;
            if (!ReferenceEquals(device, _lastDevice) || window != _lastWindow)
            {
                _lastDevice = device;
                _lastWindow = window;
                _surfaceBackend = SurfaceBackend.Unknown;
                _nextDisplayPollTickMs = 0;
                _lastSyncedWindow = IntPtr.Zero;
            }

            if (!TryGetTargetSurfaceSize(
                    bridge,
                    allowLockSdlGpu: window != IntPtr.Zero,
                    out int width,
                    out int height,
                    out bool isEgl,
                    out bool polledFreshDisplaySize))
            {
                return true;
            }

            bool skipDrawableSync = !polledFreshDisplaySize &&
                window != IntPtr.Zero &&
                window == _lastSyncedWindow &&
                width == _lastSyncedWidth &&
                height == _lastSyncedHeight;

            if (!skipDrawableSync && SynchronizeDrawableSize(window, width, height))
            {
                _lastPresentSizes = null;
                _presentLogCheckedFrames = 0;
                // SDL_GPU scales at swap time. Reset only for a real backbuffer correction.
                if (isEgl && NormalizePortraitBackBufferIfLandscape(parameters, width, height))
                {
                    device.Reset(parameters);
                    return false;
                }
            }

            if (_presentLogCount < 20 && _presentLogCheckedFrames < MaxPresentLogCheckFrames)
            {
                _presentLogCheckedFrames++;
                var viewport = device.Viewport;
                var manager = Main.graphics;
                var screenTarget = Main.screenTarget;
                var tileTarget = Main.instance?.tileTarget;
                var sizes = new PresentSizes(
                    new Point(width, height),
                    new Point(parameters.BackBufferWidth, parameters.BackBufferHeight),
                    new Point(viewport.Width, viewport.Height),
                    new Point(manager?.PreferredBackBufferWidth ?? -1, manager?.PreferredBackBufferHeight ?? -1),
                    new Point(Main.screenWidth, Main.screenHeight),
                    screenTarget is null ? null : new Point(screenTarget.Width, screenTarget.Height),
                    tileTarget is null ? null : new Point(tileTarget.Width, tileTarget.Height));
                if (sizes != _lastPresentSizes)
                {
                    _lastPresentSizes = sizes;
                    _presentLogCount++;
                    var scissor = device.ScissorRectangle;
                    string backendLabel = ResolvePresentBackendLabel(isEgl, Environment.GetEnvironmentVariable("FNA3D_OPENGL_DRIVER"));
                    Console.WriteLine(
                        $"[TModLoaderFullscreenPatch] Present ({backendLabel}) surface={width}x{height}, " +
                        $"backbuffer={parameters.BackBufferWidth}x{parameters.BackBufferHeight}, " +
                        $"viewport={viewport.X},{viewport.Y} {viewport.Width}x{viewport.Height}, " +
                        $"scissor={scissor.Width}x{scissor.Height}, " +
                        $"preferred={sizes.Preferred.X}x{sizes.Preferred.Y}, " +
                        $"screen={sizes.Screen.X}x{sizes.Screen.Y}, " +
                        $"screenTarget={FormatSize(sizes.ScreenTarget)}, tileTarget={FormatSize(sizes.TileTarget)}."
                    );
                }
            }

            if (!isEgl)
            {
                // SDLGPU_SwapBuffers blits fauxBackbufferColorTexture to the acquired Vulkan swapchain size.
                return true;
            }

            device.Present(null, new Rectangle(0, 0, width, height), window);
            presented = true;
            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[TModLoaderFullscreenPatch] Fullscreen present failed; using FNA default: {ex.Message}");
            return true;
        }
    }

    internal static string ResolvePresentBackendLabel(bool isEgl, string? openGlDriverEnv)
    {
        if (isEgl) return "EGL";
        if (!string.IsNullOrWhiteSpace(openGlDriverEnv)) return openGlDriverEnv.Trim().ToUpperInvariant();
        return "SDL_GPU";
    }

    private static string FormatSize(Point? size) => size is Point value ? $"{value.X}x{value.Y}" : "null";
}
