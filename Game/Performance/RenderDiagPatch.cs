using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using ReLogic.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.Graphics;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// FORK-ONLY DEBUG TOOL (never upstream). Cheap probe: watches only the six render-target
/// textures of Main (backgroundTarget, screenTarget, tileTarget, screenTargetSwap and the
/// decoupled world target) plus any texture whose size equals the world target, and records
/// the destination rect / viewport / bound target / SpriteBatch transform of each draw.
/// Non-matching sprites cost four reference compares so the game stays at full speed.
/// </summary>
internal static class RenderDiagPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    // Slot order: 0 backgroundTarget, 1 screenTarget, 2 tileTarget, 3 screenTargetSwap, 4 world target, 5 world-sized unknown.
    private const int SlotCount = 6;
    private static readonly string[] SlotName = { "B", "S", "T", "X", "W", "Z" };

    private static readonly List<IDisposable> Hooks = new();
    private static readonly object Gate = new();
    private static readonly string[] SlotLine = new string[SlotCount];
    private static readonly int[] SlotCounts = new int[SlotCount];
    private static bool _enabled;
    private static int _frame;

    private static FieldInfo? _bgField;
    private static FieldInfo? _screenField;
    private static FieldInfo? _tileField;
    private static FieldInfo? _swapField;
    private static FieldInfo? _offField;
    private static FieldInfo? _worldWField;
    private static FieldInfo? _worldHField;
    private static FieldInfo? _scaleField;
    private static FieldInfo? _boundField;
    private static FieldInfo? _worldTargetField;
    private static FieldInfo? _drawToScreenField;
    private static FieldInfo? _bgScaleField;
    private static FieldInfo? _batchTransformField;
    private static string _logPath = "";

    private static Texture2D? _bgTex;
    private static Texture2D? _screenTex;
    private static Texture2D? _tileTex;
    private static Texture2D? _swapTex;
    private static Texture2D? _worldTex;
    private static int _worldW;
    private static int _worldH;
    private static Dictionary<Texture2D, string>? _names;

    private delegate void DrawOrig(Main self, GameTime gameTime);
    private delegate void DrawHook(DrawOrig orig, Main self, GameTime gameTime);

    private delegate void PosColorOrig(SpriteBatch self, Texture2D texture, Vector2 position, Color color);
    private delegate void PosColorHook(PosColorOrig orig, SpriteBatch self, Texture2D texture, Vector2 position, Color color);

    private delegate void RectColorOrig(SpriteBatch self, Texture2D texture, Rectangle destinationRectangle, Color color);
    private delegate void RectColorHook(RectColorOrig orig, SpriteBatch self, Texture2D texture, Rectangle destinationRectangle, Color color);

    private delegate void FullOrig(SpriteBatch self, Texture2D texture, Vector2 position, Rectangle? sourceRectangle, Color color, float rotation, Vector2 origin, float scale, SpriteEffects effects, float layerDepth);
    private delegate void FullHook(FullOrig orig, SpriteBatch self, Texture2D texture, Vector2 position, Rectangle? sourceRectangle, Color color, float rotation, Vector2 origin, float scale, SpriteEffects effects, float layerDepth);

    internal static int Initialize()
    {
        var created = new List<IDisposable>();
        try
        {
            var order = new DetourConfig("app.com.tmlpocket.diag.rendersquare", priority: 30000);
            Type spriteBatch = typeof(SpriteBatch);

            MethodInfo? draw = typeof(Main).GetMethod("Draw", AnyFlags, null, new[] { typeof(GameTime) }, null);
            MethodInfo? posColor = spriteBatch.GetMethod("Draw", AnyFlags, null, new[] { typeof(Texture2D), typeof(Vector2), typeof(Color) }, null);
            MethodInfo? rectColor = spriteBatch.GetMethod("Draw", AnyFlags, null, new[] { typeof(Texture2D), typeof(Rectangle), typeof(Color) }, null);
            MethodInfo? full = spriteBatch.GetMethod("Draw", AnyFlags, null,
                new[] { typeof(Texture2D), typeof(Vector2), typeof(Rectangle?), typeof(Color), typeof(float), typeof(Vector2), typeof(float), typeof(SpriteEffects), typeof(float) }, null);

            if (draw is not null)
                created.Add(new Hook(draw, (DrawHook)OnDraw, order));
            if (posColor is not null)
                created.Add(new Hook(posColor, (PosColorHook)OnDrawPosColor, order));
            if (rectColor is not null)
                created.Add(new Hook(rectColor, (RectColorHook)OnDrawRectColor, order));
            if (full is not null)
                created.Add(new Hook(full, (FullHook)OnDrawFull, order));

            Type main = typeof(Main);
            _bgField = main.GetField("backgroundTarget", AnyFlags);
            _screenField = main.GetField("screenTarget", AnyFlags);
            _tileField = main.GetField("tileTarget", AnyFlags);
            _swapField = main.GetField("screenTargetSwap", AnyFlags);
            _offField = main.GetField("offScreenRange", AnyFlags);
            _batchTransformField = spriteBatch.GetField("transformMatrix", AnyFlags);
            _drawToScreenField = main.GetField("drawToScreen", AnyFlags);
            _bgScaleField = main.GetField("bgScale", AnyFlags);

            Type dws = typeof(DecoupledWorldScalePatch);
            _worldWField = dws.GetField("_worldW", AnyFlags);
            _worldHField = dws.GetField("_worldH", AnyFlags);
            _scaleField = dws.GetField("_activeScale", AnyFlags);
            _boundField = dws.GetField("_boundToWorldTarget", AnyFlags);
            _worldTargetField = dws.GetField("_worldTarget1", AnyFlags);

            lock (Gate)
            {
                Hooks.AddRange(created);
                created.Clear();
                _enabled = true;
            }

            Console.WriteLine($"[RenderDiag] v2 installed draw={draw is not null} pos={posColor is not null} rect={rectColor is not null} full={full is not null} bgField={_bgField is not null}");
            return 0;
        }
        catch (Exception ex)
        {
            lock (Gate)
            {
                _enabled = false;
            }

            for (int i = created.Count - 1; i >= 0; i--)
                created[i].Dispose();
            Console.WriteLine($"[RenderDiag] skipped ({ex.Message}).");
            return -1;
        }
    }

    internal static void Shutdown()
    {
        List<IDisposable> toDispose;
        lock (Gate)
        {
            _enabled = false;
            toDispose = new List<IDisposable>(Hooks);
            Hooks.Clear();
        }

        for (int i = toDispose.Count - 1; i >= 0; i--)
            toDispose[i].Dispose();
    }

    private static object? Read(FieldInfo? field)
    {
        if (field is null)
            return null;
        try
        {
            return field.IsStatic ? field.GetValue(null) : field.GetValue(Main.instance);
        }
        catch
        {
            return null;
        }
    }

    private static void RefreshTextureRefs()
    {
        _bgTex = Read(_bgField) as Texture2D;
        _screenTex = Read(_screenField) as Texture2D;
        _tileTex = Read(_tileField) as Texture2D;
        _swapTex = Read(_swapField) as Texture2D;
        _worldTex = Read(_worldTargetField) as Texture2D;
        _worldW = Read(_worldWField) is int w ? w : 0;
        _worldH = Read(_worldHField) is int h ? h : 0;
    }

    private static void OnDrawPosColor(PosColorOrig orig, SpriteBatch self, Texture2D texture, Vector2 position, Color color)
    {
        Probe(self, texture, position.X, position.Y, texture?.Width ?? 0, texture?.Height ?? 0);
        orig(self, texture, position, color);
    }

    private static void OnDrawRectColor(RectColorOrig orig, SpriteBatch self, Texture2D texture, Rectangle destinationRectangle, Color color)
    {
        Probe(self, texture, destinationRectangle.X, destinationRectangle.Y, destinationRectangle.Width, destinationRectangle.Height);
        orig(self, texture, destinationRectangle, color);
    }

    private static void OnDrawFull(
        FullOrig orig,
        SpriteBatch self,
        Texture2D texture,
        Vector2 position,
        Rectangle? sourceRectangle,
        Color color,
        float rotation,
        Vector2 origin,
        float scale,
        SpriteEffects effects,
        float layerDepth)
    {
        if (texture is not null)
        {
            float width = (sourceRectangle?.Width ?? texture.Width) * scale;
            float height = (sourceRectangle?.Height ?? texture.Height) * scale;
            Probe(self, texture, position.X - origin.X * scale, position.Y - origin.Y * scale, width, height);
        }

        orig(self, texture, position, sourceRectangle, color, rotation, origin, scale, effects, layerDepth);
    }

    private static void Probe(SpriteBatch batch, Texture2D? texture, float x, float y, float width, float height)
    {
        if (!_enabled || texture is null || Main.dedServ)
            return;

        int slot = -1;
        if (ReferenceEquals(texture, _bgTex))
            slot = 0;
        else if (ReferenceEquals(texture, _screenTex))
            slot = 1;
        else if (ReferenceEquals(texture, _tileTex))
            slot = 2;
        else if (ReferenceEquals(texture, _swapTex))
            slot = 3;
        else if (ReferenceEquals(texture, _worldTex))
            slot = 4;
        else if (_worldW > 0 && texture.Width == _worldW && texture.Height == _worldH &&
                 x > -512f && x < 512f && y > -512f && y < 512f)
            slot = 5;

        if (slot < 0)
            return;

        try
        {
            string line = $"{texture.Width}x{texture.Height} @({x:0},{y:0}) {width:0}x{height:0} {Target()} {Batch(batch)}";
            if (slot == 5)
                line = $"[{FieldName(texture)}] {line}";
            lock (Gate)
            {
                SlotLine[slot] = line;
                SlotCounts[slot]++;
            }
        }
        catch
        {
            // Probes must never disturb the frame.
        }
    }

    private static string FieldName(Texture2D texture)
    {
        try
        {
            Dictionary<Texture2D, string>? names = _names;
            if (names is null)
            {
                names = new Dictionary<Texture2D, string>(ReferenceComparer.Instance);
                Type main = typeof(Main);
                object? instance = Main.instance;
                foreach (FieldInfo field in main.GetFields(AnyFlags))
                {
                    Type ft = field.FieldType;
                    if (!typeof(Texture2D).IsAssignableFrom(ft))
                        continue;
                    object? value = field.IsStatic ? field.GetValue(null) : (instance is null ? null : field.GetValue(instance));
                    if (value is Texture2D tex && !names.ContainsKey(tex))
                        names[tex] = field.Name;
                }

                _names = names;
            }

            return names.TryGetValue(texture, out string? name) ? name : "unknown";
        }
        catch
        {
            return "?";
        }
    }

    private sealed class ReferenceComparer : IEqualityComparer<Texture2D>
    {
        public static readonly ReferenceComparer Instance = new();
        public bool Equals(Texture2D? x, Texture2D? y) => ReferenceEquals(x, y);
        public int GetHashCode(Texture2D obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }

    private static string Target()
    {
        try
        {
            GraphicsDevice? device = Main.graphics?.GraphicsDevice;
            if (device is null || device.IsDisposed)
                return "?";

            Viewport vp = device.Viewport;
            RenderTargetBinding[] bindings = device.GetRenderTargets();
            string bound = bindings is null || bindings.Length == 0
                ? $"bb{device.PresentationParameters.BackBufferWidth}x{device.PresentationParameters.BackBufferHeight}"
                : bindings[0].RenderTarget is Texture2D rt ? $"{rt.Width}x{rt.Height}" : "rt?";
            return $"{bound}/vp{vp.Width}x{vp.Height}";
        }
        catch
        {
            return "?";
        }
    }

    private static string Batch(SpriteBatch batch)
    {
        try
        {
            if (_batchTransformField?.GetValue(batch) is Matrix m)
                return $"m={m.M11:0.00},{m.M22:0.00} t={m.M41:0},{m.M42:0}";
        }
        catch
        {
            // ignore
        }

        return "m=?";
    }

    private static void OnDraw(DrawOrig orig, Main self, GameTime gameTime)
    {
        RefreshTextureRefs();
        orig(self, gameTime);
        if (!_enabled)
            return;

        try
        {
            DrawOverlay(self);
        }
        catch
        {
            // Diagnostics must never break the frame.
        }
    }

    private static void DrawOverlay(Main self)
    {
        GraphicsDevice? device = self?.GraphicsDevice;
        if (device is null || device.IsDisposed || Main.spriteBatch is null)
            return;

        _frame++;
        float scale = Read(_scaleField) is float activeScale ? activeScale : 0f;
        bool bound = Read(_boundField) is bool isBound && isBound;
        int off = Read(_offField) is int range ? range : 0;
        Viewport vp = device.Viewport;

        var lines = new List<string>
        {
            $"HOLY DIAG 2  s={scale:0.000} bound={(bound ? 1 : 0)} d2s={Bool(_drawToScreenField)} bgS={Num(_bgScaleField)}",
            $"bb={device.PresentationParameters.BackBufferWidth}x{device.PresentationParameters.BackBufferHeight} vp={vp.Width}x{vp.Height} off={off}",
            $"world={_worldW}x{_worldH} scr={Main.screenWidth}x{Main.screenHeight} zG={Zoom(Main.GameViewMatrix)} zB={Zoom(Main.BackgroundViewMatrix)}",
            $"bg={Size(_bgTex)} screen={Size(_screenTex)} tile={Size(_tileTex)} swap={Size(_swapTex)} wt={Size(_worldTex)}",
        };

        lock (Gate)
        {
            for (int i = 0; i < SlotCount; i++)
            {
                if (SlotCounts[i] > 0)
                    lines.Add($"{SlotName[i]}#{SlotCounts[i]} {SlotLine[i]}");
            }
        }

        SpriteBatch batch = Main.spriteBatch;
        batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
        try
        {
            DynamicSpriteFont font = FontAssets.MouseText.Value;
            const float FontScale = 1.15f;
            float lineHeight = 26f;
            float boxWidth = 0f;
            foreach (string line in lines)
            {
                Vector2 size = font.MeasureString(line) * FontScale;
                if (size.X > boxWidth)
                    boxWidth = size.X;
            }

            // Bottom-left on purpose: the misplaced square is anchored top-left.
            int boxHeight = (int)(lines.Count * lineHeight) + 20;
            float y = Math.Max(8f, device.PresentationParameters.BackBufferHeight - boxHeight - 8f);
            batch.Draw(TextureAssets.MagicPixel.Value,
                new Rectangle(0, (int)y - 10, (int)boxWidth + 24, boxHeight),
                new Color(0, 0, 0, 215));

            foreach (string line in lines)
            {
                batch.DrawString(font, line, new Vector2(12f, y), new Color(255, 235, 120), 0f, Vector2.Zero, FontScale, SpriteEffects.None, 0f);
                y += lineHeight;
            }
        }
        finally
        {
            batch.End();
        }

        if (_frame % 240 == 0)
            AppendLog(lines);
    }

    private static void AppendLog(List<string> lines)
    {
        try
        {
            if (_logPath.Length == 0)
            {
                string savePath = Main.SavePath;
                if (string.IsNullOrEmpty(savePath))
                    return;
                _logPath = Path.Combine(savePath, "holy-render-diag.log");
            }

            File.AppendAllText(_logPath, $"--- frame {_frame} {DateTime.Now:HH:mm:ss} ---\n{string.Join("\n", lines)}\n");
        }
        catch
        {
            // ignore
        }
    }

    private static string Bool(FieldInfo? field)
    {
        object? value = Read(field);
        return value is bool b ? (b ? "1" : "0") : "-";
    }

    private static string Num(FieldInfo? field)
    {
        object? value = Read(field);
        return value switch
        {
            float f => f.ToString("0.00"),
            bool b => b ? "1" : "0",
            null => "-",
            _ => value.ToString() ?? "?"
        };
    }

    private static string Zoom(SpriteViewMatrix? matrix)
    {
        try
        {
            return matrix is null ? "-" : matrix.Zoom.X.ToString("0.00");
        }
        catch
        {
            return "?";
        }
    }

    private static string Size(Texture2D? texture)
    {
        try
        {
            return texture is not null && !texture.IsDisposed ? $"{texture.Width}x{texture.Height}" : "-";
        }
        catch
        {
            return "?";
        }
    }
}
