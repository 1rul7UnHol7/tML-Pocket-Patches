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
/// FORK-ONLY DEBUG TOOL (never upstream). Shows the live render-target geometry of the frame
/// and, for every draw of <c>Main.backgroundTarget</c>, the destination rectangle, the bound
/// render target, the SpriteBatch transform and the view matrix zoom. One screenshot of this
/// overlay is enough to tell whether the misplaced background square comes from a
/// world-sized background target, a stale view-matrix viewport, or a 1:1 composite.
/// </summary>
internal static class RenderDiagPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly List<IDisposable> Hooks = new();
    private static readonly object Gate = new();
    private static bool _enabled;
    private static int _frame;

    private static FieldInfo? _bgField;
    private static FieldInfo? _screenField;
    private static FieldInfo? _tileField;
    private static FieldInfo? _offField;
    private static FieldInfo? _worldWField;
    private static FieldInfo? _worldHField;
    private static FieldInfo? _scaleField;
    private static FieldInfo? _boundField;
    private static FieldInfo? _drawToScreenField;
    private static FieldInfo? _bgScaleField;
    private static FieldInfo? _batchTransformField;
    private static string _bgDraw = "-";
    private static string _topLeftDraw = "-";
    private static string _logPath = "";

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
            _offField = main.GetField("offScreenRange", AnyFlags);
            _batchTransformField = spriteBatch.GetField("transformMatrix", AnyFlags);

            Type dws = typeof(DecoupledWorldScalePatch);
            _worldWField = dws.GetField("_worldW", AnyFlags);
            _worldHField = dws.GetField("_worldH", AnyFlags);
            _scaleField = dws.GetField("_activeScale", AnyFlags);
            _boundField = dws.GetField("_boundToWorldTarget", AnyFlags);
            _drawToScreenField = main.GetField("drawToScreen", AnyFlags);
            _bgScaleField = main.GetField("bgScale", AnyFlags);

            lock (Gate)
            {
                Hooks.AddRange(created);
                created.Clear();
                _enabled = true;
            }

            Console.WriteLine($"[RenderDiag] installed draw={draw is not null} pos={posColor is not null} rect={rectColor is not null} full={full is not null} bg={_bgField is not null} xf={_batchTransformField is not null}");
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
        if (!_enabled || texture is null || texture.IsDisposed || Main.dedServ)
            return;

        try
        {
            bool isBackground = ReferenceEquals(texture, _bgField?.GetValue(null));
            bool nearOrigin = x > -64f && x < 64f && y > -64f && y < 64f && width >= 96f && height >= 96f;
            if (!isBackground && !nearOrigin)
                return;

            string line =
                $"{(isBackground ? "BG" : "TL")} {texture.Width}x{texture.Height} @({x:0},{y:0}) {width:0}x{height:0} tgt={Target()} {Batch(batch)}";

            if (isBackground)
                _bgDraw = line;
            else
                _topLeftDraw = line;
        }
        catch
        {
            // Probes must never disturb the frame.
        }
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
        int worldW = _worldWField?.GetValue(null) is int worldWidth ? worldWidth : 0;
        int worldH = _worldHField?.GetValue(null) is int worldHeight ? worldHeight : 0;
        float scale = _scaleField?.GetValue(null) is float activeScale ? activeScale : 0f;
        bool bound = _boundField?.GetValue(null) is bool isBound && isBound;
        int off = _offField?.GetValue(null) is int range ? range : 0;
        Viewport vp = device.Viewport;

        var lines = new List<string>
        {
            $"HOLY DIAG 1  s={scale:0.000} bound={(bound ? 1 : 0)} d2s={Num(_drawToScreenField)} bgS={Num(_bgScaleField)}",
            $"bb={device.PresentationParameters.BackBufferWidth}x{device.PresentationParameters.BackBufferHeight} vp={vp.Width}x{vp.Height} off={off}",
            $"world={worldW}x{worldH} scr={Main.screenWidth}x{Main.screenHeight}",
            $"bg={Size(_bgField)} screen={Size(_screenField)} tile={Size(_tileField)}",
            $"zG={Zoom(Main.GameViewMatrix)} zB={Zoom(Main.BackgroundViewMatrix)}",
            _bgDraw,
            _topLeftDraw,
        };

        SpriteBatch batch = Main.spriteBatch;
        batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
        try
        {
            DynamicSpriteFont font = FontAssets.MouseText.Value;
            const float FontScale = 1.35f;
            float lineHeight = 30f;
            float boxWidth = 0f;
            foreach (string line in lines)
            {
                Vector2 size = font.MeasureString(line) * FontScale;
                if (size.X > boxWidth)
                    boxWidth = size.X;
            }

            // Bottom-left on purpose: the misplaced background square is anchored top-left,
            // so the overlay must not cover it.
            int boxHeight = (int)(lines.Count * lineHeight) + 20;
            float y = Math.Max(12f, device.PresentationParameters.BackBufferHeight - boxHeight - 10f);
            batch.Draw(TextureAssets.MagicPixel.Value,
                new Rectangle(0, (int)y - 10, (int)boxWidth + 24, boxHeight),
                new Color(0, 0, 0, 210));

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

    private static string Num(FieldInfo? field)
    {
        try
        {
            object? value = field?.GetValue(null);
            return value switch
            {
                bool b => b ? "1" : "0",
                float f => f.ToString("0.00"),
                null => "-",
                _ => value.ToString() ?? "?"
            };
        }
        catch
        {
            return "?";
        }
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

    private static string Size(FieldInfo? field)
    {
        try
        {
            return field?.GetValue(null) is Texture2D texture && !texture.IsDisposed ? $"{texture.Width}x{texture.Height}" : "-";
        }
        catch
        {
            return "?";
        }
    }
}
