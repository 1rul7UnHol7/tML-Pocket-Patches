using System;
using System.Collections.Generic;
using System.Diagnostics;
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
/// FORK-ONLY DEBUG TOOL (never upstream). Lightweight probe: watches the six render-target
/// textures of Main and separately flags any SpriteBatch/TileBatch draw whose final on-screen
/// rectangle is the decoupled world-target rect anchored at the origin (the misplaced
/// background square), printing the call stack of the drawing code (e.g. a mod method).
/// </summary>
internal static class RenderDiagPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int SlotCount = 6;
    private static readonly string[] SlotName = { "B", "S", "T", "X", "W", "Z" };

    private static readonly List<IDisposable> Hooks = new();
    private static readonly object Gate = new();
    private static readonly string[] SlotLine = new string[SlotCount];
    private static readonly int[] SlotCounts = new int[SlotCount];
    private static readonly List<string> SquareLines = new();
    private static readonly HashSet<string> SquareSeen = new();
    private static int _squareHits;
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
    private static FieldInfo? _tileBatchInnerField;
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

    private delegate void PCOrig(SpriteBatch self, Texture2D texture, Vector2 position, Color color);
    private delegate void PCHook(PCOrig orig, SpriteBatch self, Texture2D texture, Vector2 position, Color color);

    private delegate void PC4Orig(SpriteBatch self, Texture2D texture, Vector2 position, Rectangle? sourceRectangle, Color color);
    private delegate void PC4Hook(PC4Orig orig, SpriteBatch self, Texture2D texture, Vector2 position, Rectangle? sourceRectangle, Color color);

    private delegate void Full1Orig(SpriteBatch self, Texture2D texture, Vector2 position, Rectangle? sourceRectangle, Color color, float rotation, Vector2 origin, float scale, SpriteEffects effects, float layerDepth);
    private delegate void Full1Hook(Full1Orig orig, SpriteBatch self, Texture2D texture, Vector2 position, Rectangle? sourceRectangle, Color color, float rotation, Vector2 origin, float scale, SpriteEffects effects, float layerDepth);

    private delegate void Full2Orig(SpriteBatch self, Texture2D texture, Vector2 position, Rectangle? sourceRectangle, Color color, float rotation, Vector2 origin, Vector2 scale, SpriteEffects effects, float layerDepth);
    private delegate void Full2Hook(Full2Orig orig, SpriteBatch self, Texture2D texture, Vector2 position, Rectangle? sourceRectangle, Color color, float rotation, Vector2 origin, Vector2 scale, SpriteEffects effects, float layerDepth);

    private delegate void RCOrig(SpriteBatch self, Texture2D texture, Rectangle destinationRectangle, Color color);
    private delegate void RCHook(RCOrig orig, SpriteBatch self, Texture2D texture, Rectangle destinationRectangle, Color color);

    private delegate void RC4Orig(SpriteBatch self, Texture2D texture, Rectangle destinationRectangle, Rectangle? sourceRectangle, Color color);
    private delegate void RC4Hook(RC4Orig orig, SpriteBatch self, Texture2D texture, Rectangle destinationRectangle, Rectangle? sourceRectangle, Color color);

    private delegate void RC4FullOrig(SpriteBatch self, Texture2D texture, Rectangle destinationRectangle, Rectangle? sourceRectangle, Color color, float rotation, Vector2 origin, SpriteEffects effects, float layerDepth);
    private delegate void RC4FullHook(RC4FullOrig orig, SpriteBatch self, Texture2D texture, Rectangle destinationRectangle, Rectangle? sourceRectangle, Color color, float rotation, Vector2 origin, SpriteEffects effects, float layerDepth);

    private delegate void TileOrig(TileBatch self, Texture2D texture, ref Vector4 destination, bool scaleDestination, ref Rectangle? sourceRectangle, ref VertexColors colors, ref Vector2 origin, SpriteEffects effects, float rotation);
    private delegate void TileHook(TileOrig orig, TileBatch self, Texture2D texture, ref Vector4 destination, bool scaleDestination, ref Rectangle? sourceRectangle, ref VertexColors colors, ref Vector2 origin, SpriteEffects effects, float rotation);

    internal static int Initialize()
    {
        var created = new List<IDisposable>();
        try
        {
            var order = new DetourConfig("app.com.tmlpocket.diag.rendersquare", priority: 30000);
            Type spriteBatch = typeof(SpriteBatch);

            AddHook(created, order, typeof(Main).GetMethod("Draw", AnyFlags, null, new[] { typeof(GameTime) }, null), (DrawHook)OnDraw);
            AddHook(created, order, FindDraw(spriteBatch, typeof(Vector2), typeof(Color)), (PCHook)OnDrawPC);
            AddHook(created, order, FindDraw(spriteBatch, typeof(Vector2), typeof(Rectangle?), typeof(Color)), (PC4Hook)OnDrawPC4);
            AddHook(created, order, FindDraw(spriteBatch, typeof(Vector2), typeof(Rectangle?), typeof(Color), typeof(float), typeof(Vector2), typeof(float), typeof(SpriteEffects), typeof(float)), (Full1Hook)OnDrawFull1);
            AddHook(created, order, FindDraw(spriteBatch, typeof(Vector2), typeof(Rectangle?), typeof(Color), typeof(float), typeof(Vector2), typeof(Vector2), typeof(SpriteEffects), typeof(float)), (Full2Hook)OnDrawFull2);
            AddHook(created, order, FindDraw(spriteBatch, typeof(Rectangle), typeof(Color)), (RCHook)OnDrawRC);
            AddHook(created, order, FindDraw(spriteBatch, typeof(Rectangle), typeof(Rectangle?), typeof(Color)), (RC4Hook)OnDrawRC4);
            AddHook(created, order, FindDraw(spriteBatch, typeof(Rectangle), typeof(Rectangle?), typeof(Color), typeof(float), typeof(Vector2), typeof(SpriteEffects), typeof(float)), (RC4FullHook)OnDrawRC4Full);

            _tileBatchInnerField = typeof(TileBatch).GetField("_spriteBatch", AnyFlags);
            try
            {
                MethodInfo? tileDraw = typeof(TileBatch).GetMethod("InternalDraw", AnyFlags);
                if (tileDraw is not null)
                    created.Add(new Hook(tileDraw, (TileHook)OnTileDraw, order));
                Console.WriteLine($"[RenderDiag] tileBatch hook={(tileDraw is not null ? "on" : "missing")}");
            }
            catch (Exception tex)
            {
                Console.WriteLine($"[RenderDiag] tileBatch hook skipped ({tex.Message})");
            }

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

            Console.WriteLine($"[RenderDiag] v3 installed hooks={created.Count} inner={_tileBatchInnerField is not null} bgField={_bgField is not null}");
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

    private static MethodInfo? FindDraw(Type spriteBatch, params Type[] parameterTypes)
    {
        foreach (MethodInfo m in spriteBatch.GetMethods(AnyFlags))
        {
            if (m.Name != "Draw")
                continue;
            ParameterInfo[] ps = m.GetParameters();
            if (ps.Length != parameterTypes.Length)
                continue;
            bool match = true;
            for (int i = 0; i < ps.Length; i++)
            {
                if (ps[i].ParameterType != parameterTypes[i])
                {
                    match = false;
                    break;
                }
            }

            if (match)
                return m;
        }

        return null;
    }

    private static void AddHook(List<IDisposable> created, DetourConfig order, MethodInfo? target, Delegate hook)
    {
        if (target is null)
        {
            Console.WriteLine($"[RenderDiag] missing target for {hook.Method.Name}");
            return;
        }

        created.Add(new Hook(target, hook, order));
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

    private static void OnDrawPC(PCOrig orig, SpriteBatch self, Texture2D texture, Vector2 position, Color color)
    {
        Probe(self, texture, position.X, position.Y, texture?.Width ?? 0, texture?.Height ?? 0);
        orig(self, texture, position, color);
    }

    private static void OnDrawPC4(PC4Orig orig, SpriteBatch self, Texture2D texture, Vector2 position, Rectangle? sourceRectangle, Color color)
    {
        Probe(self, texture, position.X, position.Y,
            sourceRectangle?.Width ?? texture?.Width ?? 0, sourceRectangle?.Height ?? texture?.Height ?? 0);
        orig(self, texture, position, sourceRectangle, color);
    }

    private static void OnDrawFull1(Full1Orig orig, SpriteBatch self, Texture2D texture, Vector2 position, Rectangle? sourceRectangle, Color color, float rotation, Vector2 origin, float scale, SpriteEffects effects, float layerDepth)
    {
        if (texture is not null)
        {
            Probe(self, texture, position.X - origin.X * scale, position.Y - origin.Y * scale,
                (sourceRectangle?.Width ?? texture.Width) * scale, (sourceRectangle?.Height ?? texture.Height) * scale);
        }

        orig(self, texture, position, sourceRectangle, color, rotation, origin, scale, effects, layerDepth);
    }

    private static void OnDrawFull2(Full2Orig orig, SpriteBatch self, Texture2D texture, Vector2 position, Rectangle? sourceRectangle, Color color, float rotation, Vector2 origin, Vector2 scale, SpriteEffects effects, float layerDepth)
    {
        if (texture is not null)
        {
            Probe(self, texture, position.X - origin.X * scale.X, position.Y - origin.Y * scale.Y,
                (sourceRectangle?.Width ?? texture.Width) * scale.X, (sourceRectangle?.Height ?? texture.Height) * scale.Y);
        }

        orig(self, texture, position, sourceRectangle, color, rotation, origin, scale, effects, layerDepth);
    }

    private static void OnDrawRC(RCOrig orig, SpriteBatch self, Texture2D texture, Rectangle destinationRectangle, Color color)
    {
        Probe(self, texture, destinationRectangle.X, destinationRectangle.Y, destinationRectangle.Width, destinationRectangle.Height);
        orig(self, texture, destinationRectangle, color);
    }

    private static void OnDrawRC4(RC4Orig orig, SpriteBatch self, Texture2D texture, Rectangle destinationRectangle, Rectangle? sourceRectangle, Color color)
    {
        Probe(self, texture, destinationRectangle.X, destinationRectangle.Y, destinationRectangle.Width, destinationRectangle.Height);
        orig(self, texture, destinationRectangle, sourceRectangle, color);
    }

    private static void OnDrawRC4Full(RC4FullOrig orig, SpriteBatch self, Texture2D texture, Rectangle destinationRectangle, Rectangle? sourceRectangle, Color color, float rotation, Vector2 origin, SpriteEffects effects, float layerDepth)
    {
        Probe(self, texture, destinationRectangle.X, destinationRectangle.Y, destinationRectangle.Width, destinationRectangle.Height);
        orig(self, texture, destinationRectangle, sourceRectangle, color, rotation, origin, effects, layerDepth);
    }

    private static void OnTileDraw(TileOrig orig, TileBatch self, Texture2D texture, ref Vector4 destination, bool scaleDestination, ref Rectangle? sourceRectangle, ref VertexColors colors, ref Vector2 origin, SpriteEffects effects, float rotation)
    {
        if (_enabled && texture is not null)
        {
            float w = scaleDestination ? destination.Z * texture.Width : destination.Z;
            float h = scaleDestination ? destination.W * texture.Height : destination.W;
            SpriteBatch? inner = _tileBatchInnerField?.GetValue(self) as SpriteBatch;
            Probe(inner, texture, destination.X, destination.Y, w, h);
        }

        orig(self, texture, ref destination, scaleDestination, ref sourceRectangle, ref colors, ref origin, effects, rotation);
    }

    private static void Probe(SpriteBatch? batch, Texture2D? texture, float x, float y, float width, float height)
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

        if (slot >= 0)
        {
            try
            {
                string line = $"{texture.Width}x{texture.Height} @({x:0},{y:0}) {width:0}x{height:0} {Target()} {Batch(batch)}";
                lock (Gate)
                {
                    SlotLine[slot] = line;
                    SlotCounts[slot]++;
                }
            }
            catch
            {
                // ignore
            }
        }

        // Square probe: cheap bounding-box prefilter before touching the batch transform.
        if (x < -700f || x > 700f || y < -700f || y > 700f || width < 200f || width > 4000f || height < 100f || height > 3000f)
            return;

        float fx, fy, fw, fh;
        if (batch is not null && _batchTransformField?.GetValue(batch) is Matrix m && m.M11 != 0f && m.M22 != 0f)
        {
            fx = x * m.M11 + y * m.M21 + m.M41;
            fy = x * m.M12 + y * m.M22 + m.M42;
            fw = width * Math.Abs(m.M11);
            fh = height * Math.Abs(m.M22);
        }
        else
        {
            fx = x;
            fy = y;
            fw = width;
            fh = height;
        }

        int worldW = _worldW > 0 ? _worldW : 1080;
        int worldH = _worldH > 0 ? _worldH : 720;
        bool square = Math.Abs(fx) < 48f && Math.Abs(fy) < 48f &&
                      Math.Abs(fw - worldW) < 80f && Math.Abs(fh - worldH) < 80f;
        if (!square)
            return;

        try
        {
            lock (Gate)
            {
                _squareHits++;
            }

            string line = $"SQ {texture.Width}x{texture.Height} raw=({x:0},{y:0},{width:0},{height:0}) fin=({fx:0},{fy:0},{fw:0},{fh:0}) {Target()} {Batch(batch)}";
            string stack = Stack();
            string key = line + "|" + stack;
            lock (Gate)
            {
                if (!SquareSeen.Contains(key))
                {
                    SquareSeen.Add(key);
                    if (SquareLines.Count >= 6)
                        SquareLines.RemoveAt(0);
                    SquareLines.Add(line);
                    SquareLines.Add("  " + stack);
                }
            }
        }
        catch
        {
            // ignore
        }
    }

    private static string Stack()
    {
        try
        {
            var trace = new StackTrace(1, false);
            var parts = new List<string>();
            for (int i = 0; i < trace.FrameCount && parts.Count < 5; i++)
            {
                MethodBase? method = trace.GetFrame(i)?.GetMethod();
                if (method is null)
                    continue;
                Type? declaring = method.DeclaringType;
                if (declaring == typeof(RenderDiagPatch) || declaring?.Namespace == "MonoMod.RuntimeDetour")
                    continue;
                parts.Add($"{declaring?.Name}.{method.Name}");
            }

            return string.Join(" <- ", parts);
        }
        catch
        {
            return "?";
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

    private static string Batch(SpriteBatch? batch)
    {
        try
        {
            if (batch is not null && _batchTransformField?.GetValue(batch) is Matrix m)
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
            $"HOLY DIAG 3  s={scale:0.000} bound={(bound ? 1 : 0)} d2s={Bool(_drawToScreenField)} bgS={Num(_bgScaleField)} sq={_squareHits}",
            $"bb={device.PresentationParameters.BackBufferWidth}x{device.PresentationParameters.BackBufferHeight} vp={vp.Width}x{vp.Height} off={off} world={_worldW}x{_worldH}",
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

        lock (Gate)
        {
            lines.AddRange(SquareLines);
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
