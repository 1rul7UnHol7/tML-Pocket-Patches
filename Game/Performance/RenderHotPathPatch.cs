using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.Drawing;
using Terraria.Graphics;
using Terraria.Graphics.Shaders;
using Terraria.ModLoader;
using Terraria.UI.Chat;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;
using EmitOpCodes = System.Reflection.Emit.OpCodes;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Universal zero-side-effect managed hot-path optimizations (Wave 1):
/// <list type="bullet">
/// <item><c>ChatManager</c> dead <c>Regex.Split</c>/<c>Split</c> removal and plain-text shadow fast path.</item>
/// <item><c>DynamicSpriteFont</c> 128-entry ASCII lookup cache and unrotated/unflipped fast path.</item>
/// <item><c>SpriteBatch</c> zero-rotation trig fast path and <c>TileBatch</c> unrotated/zero-origin vertex writer.</item>
/// <item>O(1) <c>EffectParameterCollection[string]</c> dictionary and cached <c>ShaderData</c> passes.</item>
/// <item>Unpainted fast path in <c>WallDrawing.GetTileDrawTexture</c> and <c>TileDrawing.GetTileDrawTexture</c>.</item>
/// </list>
/// Every hook/IL edit is guarded by <see cref="IlConflictGuard"/> so mod hooks always take precedence safely.
/// </summary>
internal static class RenderHotPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly char[] PlainTextStopChars = { '[', ':', '\r', '\n' };

    // ---- W1.2: ChatManager delegates ----
    private delegate List<TextSnippet> ParseMessageOrig(string text, Color baseColor);
    private delegate List<TextSnippet> ParseMessageHook(ParseMessageOrig orig, string text, Color baseColor);
    private delegate Vector2 DrawColorCodedStringShadowStrOrig(
        SpriteBatch spriteBatch, DynamicSpriteFont font, string text, Vector2 position, Color baseColor,
        float rotation, Vector2 origin, Vector2 baseScale, float maxWidth, float spread);
    private delegate Vector2 DrawColorCodedStringShadowStrHook(
        DrawColorCodedStringShadowStrOrig orig, SpriteBatch spriteBatch, DynamicSpriteFont font, string text,
        Vector2 position, Color baseColor, float rotation, Vector2 origin, Vector2 baseScale, float maxWidth, float spread);
    private delegate Vector2 DrawColorCodedStringShadowStr2Orig(
        SpriteBatch spriteBatch, DynamicSpriteFont font, string text, Vector2 position, Color baseColor, Color shadowColor,
        float rotation, Vector2 origin, Vector2 baseScale, float maxWidth, float spread);
    private delegate Vector2 DrawColorCodedStringShadowStr2Hook(
        DrawColorCodedStringShadowStr2Orig orig, SpriteBatch spriteBatch, DynamicSpriteFont font, string text,
        Vector2 position, Color baseColor, Color shadowColor, float rotation, Vector2 origin, Vector2 baseScale, float maxWidth, float spread);
    private delegate Vector2 DrawColorCodedStringSnippetsOrig(
        SpriteBatch spriteBatch, DynamicSpriteFont font, TextSnippet[] snippets, Vector2 position, Color baseColor,
        float rotation, Vector2 origin, Vector2 baseScale, out int hoveredSnippet, float maxWidth, bool ignoreColors);
    private delegate Vector2 DrawColorCodedStringSnippetsHook(
        DrawColorCodedStringSnippetsOrig orig, SpriteBatch spriteBatch, DynamicSpriteFont font, TextSnippet[] snippets,
        Vector2 position, Color baseColor, float rotation, Vector2 origin, Vector2 baseScale, out int hoveredSnippet, float maxWidth, bool ignoreColors);

    // ---- W1.3: DynamicSpriteFont delegates ----
    private delegate Vector2 MeasureStringOrig(DynamicSpriteFont self, string text);
    private delegate Vector2 MeasureStringHook(MeasureStringOrig orig, DynamicSpriteFont self, string text);
    private delegate void FontInternalDrawOrig(
        DynamicSpriteFont self, string text, SpriteBatch spriteBatch, Vector2 startPosition, Color color,
        float rotation, Vector2 origin, ref Vector2 scale, SpriteEffects spriteEffects, float depth);
    private delegate void FontInternalDrawHook(
        FontInternalDrawOrig orig, DynamicSpriteFont self, string text, SpriteBatch spriteBatch, Vector2 startPosition, Color color,
        float rotation, Vector2 origin, ref Vector2 scale, SpriteEffects spriteEffects, float depth);
    private delegate void PushSpriteFn(
        SpriteBatch batch, Texture2D texture,
        float sourceX, float sourceY, float sourceW, float sourceH,
        float destinationX, float destinationY, float destinationW, float destinationH,
        Color color, float originX, float originY,
        float rotationSin, float rotationCos, float depth, byte effects);

    // ---- W1.4: TileBatch delegates ----
    private delegate void TileBatchInternalDrawOrig(
        TileBatch self, Texture2D texture, Vector4 destinationRectangle, Rectangle? sourceRectangle,
        VertexColors colors, float rotation, Vector2 origin, SpriteEffects effect, float depth);
    private delegate void TileBatchInternalDrawHook(
        TileBatchInternalDrawOrig orig, TileBatch self, Texture2D texture, Vector4 destinationRectangle, Rectangle? sourceRectangle,
        VertexColors colors, float rotation, Vector2 origin, SpriteEffects effect, float depth);

    // ---- W1.5: EffectParameterCollection & ShaderData delegates ----
    private delegate EffectParameter? ParamGetByNameOrig(EffectParameterCollection self, string name);
    private delegate EffectParameter? ParamGetByNameHook(ParamGetByNameOrig orig, EffectParameterCollection self, string name);
    private delegate void ShaderDataApplyOrig(ShaderData self);
    private delegate void ShaderDataApplyHook(ShaderDataApplyOrig orig, ShaderData self);

    // ---- W1.8: WallDrawing / TileDrawing GetTileDrawTexture delegates ----
    private delegate Texture2D WallGetTexOrig(WallDrawing self, Tile tile, int tileX, int tileY);
    private delegate Texture2D WallGetTexHook(WallGetTexOrig orig, WallDrawing self, Tile tile, int tileX, int tileY);
    private delegate Texture2D TileGetTexOrig(TileDrawing self, Tile tile, int tileX, int tileY);
    private delegate Texture2D TileGetTexHook(TileGetTexOrig orig, TileDrawing self, Tile tile, int tileX, int tileY);

    private struct CachedGlyph
    {
        public Texture2D? Texture;
        public Rectangle Rect;
        public Rectangle Padding;
        public Vector3 Kerning;
        public float SourceX;
        public float SourceY;
        public float SourceW;
        public float SourceH;
        public float Width;
        public float Height;
    }

    private sealed class FontGlyphTable
    {
        public Dictionary<char, DynamicSpriteFont.SpriteCharacterData>? Source;
        public int Version;
        public Dictionary<char, DynamicSpriteFont.SpriteCharacterData>? FallbackSource;
        public int FallbackVersion;
        public int Generation;
        public readonly CachedGlyph[]?[] Pages = new CachedGlyph[256][];
        public CachedGlyph Default;
    }

    private sealed class ShaderPassCache
    {
        public Effect? Shader;
        public EffectTechnique? Technique;
        public string? PassName;
        public EffectPass? Pass;
    }

    private const int MeasureMemoSize = 1024;
    private static readonly ConditionalWeakTable<DynamicSpriteFont, FontGlyphTable> FontTables = new();
    private static readonly string?[] MemoText = new string?[MeasureMemoSize];
    private static readonly DynamicSpriteFont?[] MemoFont = new DynamicSpriteFont?[MeasureMemoSize];
    private static readonly int[] MemoGeneration = new int[MeasureMemoSize];
    private static readonly Vector2[] MemoSize = new Vector2[MeasureMemoSize];
    private static DynamicSpriteFont? _lastFont;
    private static FontGlyphTable? _lastFontTable;
    private static int _fontGenerations;
    private static PushSpriteFn? _pushSprite;
    private static Func<SpriteBatch, bool>? _spriteBatchBegun;
    private static Func<Dictionary<char, DynamicSpriteFont.SpriteCharacterData>, int>? _dictVersionOf;
    private static float _machineEpsilon = 1.1920929E-07f;
    private static MethodBase? _fontGetCharDataMethod;
    private static MethodBase? _spriteBatchDrawMethod;
    private static MethodBase? _spriteBatchPushMethod;
    private static volatile bool _fontCharDataBlocked;
    private static volatile bool _fontPushBlocked;
    private static bool _fontDetourEventsWired;

    private static readonly ConditionalWeakTable<EffectParameterCollection, Dictionary<string, EffectParameter>> ParamMaps = new();
    private static readonly ConditionalWeakTable<ShaderData, ShaderPassCache> PassCaches = new();

    private static bool _parseMessageExternallyHooked;
    private static Dictionary<int, int>? _plantStyleLimits;

    // TileBatch compiled fast accessor (merged single DynamicMethod for private nested BatchDrawGroup)
    private delegate VertexPositionColorTexture[]? TileBatchPrepareAndReserveDelegate(
        TileBatch self, Texture2D texture, out int vertexOffset);
    private static TileBatchPrepareAndReserveDelegate? _tileBatchPrepareAndReserve;

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct FastSpriteQuad
    {
        public Vector3 Position0;
        public Color Color0;
        public Vector2 TextureCoordinate0;
        public Vector3 Position1;
        public Color Color1;
        public Vector2 TextureCoordinate1;
        public Vector3 Position2;
        public Color Color2;
        public Vector2 TextureCoordinate2;
        public Vector3 Position3;
        public Color Color3;
        public Vector2 TextureCoordinate3;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetCharacterData")]
    private static extern DynamicSpriteFont.SpriteCharacterData CallGetCharacterData(DynamicSpriteFont font, char character);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_passName")]
    private static extern ref string? ShaderPassNameRef(ShaderData data);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_effectPass")]
    private static extern ref EffectPass? ShaderEffectPassRef(ShaderData data);

    internal static IReadOnlyList<IDisposable> Install(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var created = new List<IDisposable>();
        if (!config.HotLoopPooling && !config.TileBatching)
        {
            return created;
        }

        var hookOrder = new DetourConfig("app.com.tmlpocket.perf.renderhotpath", priority: 905);
        int installedCount = 0;

        installedCount += InstallChatManagerFastPaths(created, hookOrder);
        installedCount += InstallDynamicSpriteFontFastPaths(created, hookOrder);
        installedCount += InstallSpriteAndTileBatchFastPaths(created, hookOrder);
        installedCount += InstallShaderLookupFastPaths(created, hookOrder);
        installedCount += InstallUnpaintedTextureFastPaths(created, hookOrder);

        Console.WriteLine($"[MobilePerfRenderHotPath] Active ({installedCount} hooks).");
        return created;
    }

    // =========================================================================
    // W1.2: ChatManager dead regex/split removal & plain-text fast path
    // =========================================================================

    private static int InstallChatManagerFastPaths(List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            MethodInfo? parseMethod = typeof(ChatManager).GetMethod(
                nameof(ChatManager.ParseMessage), AnyFlags, null, new[] { typeof(string), typeof(Color) }, null);
            IlInspectionResult? parseInspection = parseMethod is not null ? IlConflictGuard.Inspect(parseMethod) : null;
            _parseMessageExternallyHooked = parseInspection is not null &&
                (parseInspection.HasExternalDetours || parseInspection.HasExternalILHooks);

            if (parseMethod is not null && !_parseMessageExternallyHooked)
            {
                created.Add(new Hook(parseMethod, (ParseMessageHook)OnParseMessage, order));
                count++;
            }

            MethodInfo? drawShadow1 = typeof(ChatManager).GetMethod(
                nameof(ChatManager.DrawColorCodedStringWithShadow), AnyFlags, null,
                new[]
                {
                    typeof(SpriteBatch), typeof(DynamicSpriteFont), typeof(string), typeof(Vector2),
                    typeof(Color), typeof(float), typeof(Vector2), typeof(Vector2), typeof(float), typeof(float),
                },
                null);
            if (drawShadow1 is not null && !HasExternalHooks(drawShadow1))
            {
                created.Add(new Hook(drawShadow1, (DrawColorCodedStringShadowStrHook)OnDrawColorCodedStringWithShadow1, order));
                count++;
            }

            MethodInfo? drawShadow2 = typeof(ChatManager).GetMethod(
                nameof(ChatManager.DrawColorCodedStringWithShadow), AnyFlags, null,
                new[]
                {
                    typeof(SpriteBatch), typeof(DynamicSpriteFont), typeof(string), typeof(Vector2),
                    typeof(Color), typeof(Color), typeof(float), typeof(Vector2), typeof(Vector2), typeof(float), typeof(float),
                },
                null);
            if (drawShadow2 is not null && !HasExternalHooks(drawShadow2))
            {
                created.Add(new Hook(drawShadow2, (DrawColorCodedStringShadowStr2Hook)OnDrawColorCodedStringWithShadow2, order));
                count++;
            }

            MethodInfo? drawSnippets = typeof(ChatManager).GetMethod(
                nameof(ChatManager.DrawColorCodedString), AnyFlags, null,
                new[]
                {
                    typeof(SpriteBatch), typeof(DynamicSpriteFont), typeof(TextSnippet[]), typeof(Vector2),
                    typeof(Color), typeof(float), typeof(Vector2), typeof(Vector2), typeof(int).MakeByRefType(),
                    typeof(float), typeof(bool),
                },
                null);
            if (drawSnippets is not null && !HasExternalHooks(drawSnippets))
            {
                created.Add(new Hook(drawSnippets, (DrawColorCodedStringSnippetsHook)OnDrawColorCodedStringSnippets, order));
                count++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfRenderHotPath] ChatManager fast path skipped: {ex.Message}");
        }

        return count;
    }

    private static List<TextSnippet> OnParseMessage(ParseMessageOrig orig, string text, Color baseColor)
    {
        if (text is null)
        {
            return orig(text!, baseColor);
        }

        if (text.IndexOf('[') < 0)
        {
            string clean = text.IndexOf('\r') >= 0 ? text.Replace("\r", string.Empty) : text;
            var list = new List<TextSnippet>(clean.Length > 0 ? 1 : 0);
            if (clean.Length > 0)
            {
                list.Add(new TextSnippet(clean, baseColor));
            }
            return list;
        }

        return orig(text, baseColor);
    }

    private static Vector2 OnDrawColorCodedStringWithShadow1(
        DrawColorCodedStringShadowStrOrig orig, SpriteBatch spriteBatch, DynamicSpriteFont font, string text,
        Vector2 position, Color baseColor, float rotation, Vector2 origin, Vector2 baseScale, float maxWidth, float spread)
    {
        if (!_parseMessageExternallyHooked && maxWidth <= 0f && rotation == 0f && text is not null && font is not null &&
            text.IndexOfAny(PlainTextStopChars) < 0)
        {
            return DrawPlainShadowedString(spriteBatch, font, text, position, baseColor, new Color(0, 0, 0, baseColor.A), rotation, origin, baseScale, spread);
        }

        return orig(spriteBatch, font, text!, position, baseColor, rotation, origin, baseScale, maxWidth, spread);
    }

    private static Vector2 OnDrawColorCodedStringWithShadow2(
        DrawColorCodedStringShadowStr2Orig orig, SpriteBatch spriteBatch, DynamicSpriteFont font, string text,
        Vector2 position, Color baseColor, Color shadowColor, float rotation, Vector2 origin, Vector2 baseScale, float maxWidth, float spread)
    {
        if (!_parseMessageExternallyHooked && maxWidth <= 0f && rotation == 0f && text is not null && font is not null &&
            text.IndexOfAny(PlainTextStopChars) < 0)
        {
            return DrawPlainShadowedString(spriteBatch, font, text, position, baseColor, shadowColor, rotation, origin, baseScale, spread);
        }

        return orig(spriteBatch, font, text!, position, baseColor, shadowColor, rotation, origin, baseScale, maxWidth, spread);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector2 DrawPlainShadowedString(
        SpriteBatch spriteBatch, DynamicSpriteFont font, string text, Vector2 position,
        Color color, Color shadowColor, float rotation, Vector2 origin, Vector2 baseScale, float spread)
    {
        if (text.Length == 0)
        {
            return position;
        }

        Vector2[] dirs = ChatManager.ShadowDirections;
        for (int i = 0; i < dirs.Length; i++)
        {
            spriteBatch.DrawString(font, text, position + dirs[i] * spread, shadowColor, rotation, origin, baseScale, SpriteEffects.None, 0f);
        }
        spriteBatch.DrawString(font, text, position, color, rotation, origin, baseScale, SpriteEffects.None, 0f);
        float w = font.MeasureString(text).X * baseScale.X;
        return new Vector2(Math.Max(position.X, position.X + w), position.Y);
    }

    private static Vector2 OnDrawColorCodedStringSnippets(
        DrawColorCodedStringSnippetsOrig orig, SpriteBatch spriteBatch, DynamicSpriteFont font, TextSnippet[] snippets,
        Vector2 position, Color baseColor, float rotation, Vector2 origin, Vector2 baseScale,
        out int hoveredSnippet, float maxWidth, bool ignoreColors)
    {
        if (snippets is null || font is null || spriteBatch is null)
        {
            return orig(spriteBatch!, font!, snippets!, position, baseColor, rotation, origin, baseScale, out hoveredSnippet, maxWidth, ignoreColors);
        }

        int hovered = -1;
        Vector2 mouse = new Vector2(Main.mouseX, Main.mouseY);
        Vector2 cursor = position;
        Vector2 result = cursor;
        float spaceWidth = font.MeasureString(" ").X;
        Color color = baseColor;
        float maxLineScale = 0f;

        for (int i = 0; i < snippets.Length; i++)
        {
            TextSnippet snippet = snippets[i];
            snippet.Update();
            if (!ignoreColors)
            {
                color = snippet.GetVisibleColor();
            }

            float snippetScale = snippet.Scale;
            if (snippet.UniqueDraw(justCheckingString: false, out Vector2 uniqueSize, spriteBatch, cursor, color, baseScale.X * snippetScale))
            {
                if (mouse.Between(cursor, cursor + uniqueSize))
                {
                    hovered = i;
                }
                cursor.X += uniqueSize.X;
                result.X = Math.Max(result.X, cursor.X);
                continue;
            }

            string text = snippet.Text;
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            Vector2 drawScale = baseScale * snippetScale * snippetScale;
            float scaledSpace = spaceWidth * baseScale.X * snippetScale;

            // Fast path: single-line, single-word snippet (zero substring allocations).
            if (text.IndexOf('\n') < 0 && text.IndexOf(' ') < 0)
            {
                if (maxWidth > 0f)
                {
                    float wordW = font.MeasureString(text).X * baseScale.X * snippetScale;
                    if (cursor.X - position.X + wordW > maxWidth)
                    {
                        cursor.X = position.X;
                        cursor.Y += font.LineSpacing * maxLineScale * baseScale.Y;
                        result.Y = Math.Max(result.Y, cursor.Y);
                        maxLineScale = 0f;
                    }
                }
                if (maxLineScale < snippetScale) maxLineScale = snippetScale;
                spriteBatch.DrawString(font, text, cursor, color, rotation, origin, drawScale, SpriteEffects.None, 0f);
                Vector2 sz = font.MeasureString(text);
                if (mouse.Between(cursor, cursor + sz)) hovered = i;
                cursor.X += sz.X * baseScale.X * snippetScale;
                result.X = Math.Max(result.X, cursor.X);
                continue;
            }

            int len = text.Length;
            int lineStart = 0;
            while (lineStart <= len)
            {
                int nl = lineStart < len ? text.IndexOf('\n', lineStart) : -1;
                int lineEnd = nl >= 0 ? nl : len;

                // Walk space-delimited words in [lineStart, lineEnd) without Regex.Split or string[].
                int wordStart = lineStart;
                int wordIdx = 0;
                while (wordStart <= lineEnd)
                {
                    int sp = wordStart < lineEnd ? text.IndexOf(' ', wordStart, lineEnd - wordStart) : -1;
                    int wordEnd = sp >= 0 ? sp : lineEnd;

                    if (wordIdx != 0)
                    {
                        cursor.X += scaledSpace;
                    }

                    int wordLen = wordEnd - wordStart;
                    if (wordLen > 0)
                    {
                        string word = (wordStart == 0 && wordEnd == len) ? text : text.Substring(wordStart, wordLen);
                        Vector2 wordSize = font.MeasureString(word);
                        if (maxWidth > 0f)
                        {
                            float scaledWordW = wordSize.X * baseScale.X * snippetScale;
                            if (cursor.X - position.X + scaledWordW > maxWidth)
                            {
                                cursor.X = position.X;
                                cursor.Y += font.LineSpacing * maxLineScale * baseScale.Y;
                                result.Y = Math.Max(result.Y, cursor.Y);
                                maxLineScale = 0f;
                            }
                        }
                        if (maxLineScale < snippetScale) maxLineScale = snippetScale;
                        spriteBatch.DrawString(font, word, cursor, color, rotation, origin, drawScale, SpriteEffects.None, 0f);
                        if (mouse.Between(cursor, cursor + wordSize)) hovered = i;
                        cursor.X += wordSize.X * baseScale.X * snippetScale;
                        result.X = Math.Max(result.X, cursor.X);
                    }
                    else
                    {
                        if (maxLineScale < snippetScale) maxLineScale = snippetScale;
                    }

                    if (sp < 0) break;
                    wordStart = sp + 1;
                    wordIdx++;
                }

                if (nl >= 0)
                {
                    cursor.Y += font.LineSpacing * maxLineScale * baseScale.Y;
                    cursor.X = position.X;
                    result.Y = Math.Max(result.Y, cursor.Y);
                    maxLineScale = 0f;
                    lineStart = nl + 1;
                    if (lineStart == len)
                    {
                        // Trailing '\n' already advanced line; nothing left to draw.
                        break;
                    }
                }
                else
                {
                    break;
                }
            }
        }

        hoveredSnippet = hovered;
        return result;
    }

    // =========================================================================
    // W1.3: DynamicSpriteFont 256-page full-BMP glyph cache, MeasureString memo,
    //       and direct SpriteBatch.PushSprite fast path (ItemStackFontFallback-aware)
    // =========================================================================

    private static int InstallDynamicSpriteFontFastPaths(List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            _fontGetCharDataMethod = typeof(DynamicSpriteFont).GetMethod("GetCharacterData", AnyFlags);
            if (_fontGetCharDataMethod is not null && HasExternalHooks(_fontGetCharDataMethod))
            {
                return 0;
            }

            _spriteBatchDrawMethod = typeof(SpriteBatch).GetMethod(
                nameof(SpriteBatch.Draw),
                new[]
                {
                    typeof(Texture2D), typeof(Vector2), typeof(Rectangle?), typeof(Color),
                    typeof(float), typeof(Vector2), typeof(Vector2), typeof(SpriteEffects), typeof(float),
                });
            MethodInfo? pushInfo = typeof(SpriteBatch).GetMethod("PushSprite", AnyFlags);
            _spriteBatchPushMethod = pushInfo;
            FieldInfo? beginField = typeof(SpriteBatch).GetField("beginCalled", AnyFlags);

            _pushSprite = null;
            _spriteBatchBegun = null;
            if (pushInfo is not null && beginField?.FieldType == typeof(bool))
            {
                try
                {
                    _pushSprite = (PushSpriteFn)Delegate.CreateDelegate(typeof(PushSpriteFn), null, pushInfo);
                    ParameterExpression sbParam = Expression.Parameter(typeof(SpriteBatch));
                    _spriteBatchBegun = Expression.Lambda<Func<SpriteBatch, bool>>(
                        Expression.Field(sbParam, beginField), sbParam).Compile();
                }
                catch
                {
                    _pushSprite = null;
                    _spriteBatchBegun = null;
                }
            }

            if (_dictVersionOf is null)
            {
                FieldInfo? versionField = typeof(Dictionary<char, DynamicSpriteFont.SpriteCharacterData>)
                    .GetField("_version", BindingFlags.Instance | BindingFlags.NonPublic);
                if (versionField?.FieldType == typeof(int))
                {
                    ParameterExpression dictParam = Expression.Parameter(typeof(Dictionary<char, DynamicSpriteFont.SpriteCharacterData>));
                    _dictVersionOf = Expression.Lambda<Func<Dictionary<char, DynamicSpriteFont.SpriteCharacterData>, int>>(
                        Expression.Field(dictParam, versionField), dictParam).Compile();
                }
            }

            if (typeof(MathHelper).GetField("MachineEpsilonFloat", AnyFlags)?.GetValue(null) is float eps && eps > 0f)
            {
                _machineEpsilon = eps;
            }

            MethodInfo? measure = typeof(DynamicSpriteFont).GetMethod(
                nameof(DynamicSpriteFont.MeasureString), AnyFlags, null, new[] { typeof(string) }, null);
            if (measure is not null && !HasExternalHooks(measure))
            {
                created.Add(new Hook(measure, (MeasureStringHook)OnMeasureString, order));
                count++;
            }

            MethodInfo? internalDraw = typeof(DynamicSpriteFont).GetMethod(
                "InternalDraw", AnyFlags, null,
                new[]
                {
                    typeof(string), typeof(SpriteBatch), typeof(Vector2), typeof(Color), typeof(float),
                    typeof(Vector2), typeof(Vector2).MakeByRefType(), typeof(SpriteEffects), typeof(float),
                },
                null);
            if (internalDraw is not null && !HasExternalHooks(internalDraw))
            {
                created.Add(new Hook(internalDraw, (FontInternalDrawHook)OnFontInternalDraw, order));
                count++;
            }

            if (count > 0)
            {
                RecheckFontHooks();
                if (!_fontDetourEventsWired)
                {
                    DetourManager.DetourApplied += OnFontDetourChanged;
                    DetourManager.DetourUndone += OnFontDetourChanged;
                    DetourManager.ILHookApplied += OnFontIlHookChanged;
                    DetourManager.ILHookUndone += OnFontIlHookChanged;
                    _fontDetourEventsWired = true;
                }

                created.Add(new PerfFixes.AssetMemoryPatch.CallbackDisposable(CleanupFontCache));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfRenderHotPath] DynamicSpriteFont fast path skipped: {ex.Message}");
        }

        return count;
    }

    private static bool IsWatchedFontMethod(MethodBase? method) =>
        method is not null &&
        (ReferenceEquals(method, _fontGetCharDataMethod) ||
         ReferenceEquals(method, _spriteBatchDrawMethod) ||
         ReferenceEquals(method, _spriteBatchPushMethod));

    private static void OnFontDetourChanged(DetourInfo info)
    {
        if (IsWatchedFontMethod(info?.Method?.Method))
        {
            ThreadPool.UnsafeQueueUserWorkItem(static _ => RecheckFontHooks(), null);
        }
    }

    private static void OnFontIlHookChanged(ILHookInfo info)
    {
        if (IsWatchedFontMethod(info?.Method?.Method))
        {
            ThreadPool.UnsafeQueueUserWorkItem(static _ => RecheckFontHooks(), null);
        }
    }

    private static void RecheckFontHooks()
    {
        _fontCharDataBlocked = _fontGetCharDataMethod is not null && HasExternalHooks(_fontGetCharDataMethod);
        _fontPushBlocked = (_spriteBatchDrawMethod is not null && HasExternalHooks(_spriteBatchDrawMethod)) ||
                           (_spriteBatchPushMethod is not null && HasExternalHooks(_spriteBatchPushMethod));
    }

    private static void CleanupFontCache()
    {
        if (_fontDetourEventsWired)
        {
            DetourManager.DetourApplied -= OnFontDetourChanged;
            DetourManager.DetourUndone -= OnFontDetourChanged;
            DetourManager.ILHookApplied -= OnFontIlHookChanged;
            DetourManager.ILHookUndone -= OnFontIlHookChanged;
            _fontDetourEventsWired = false;
        }

        _lastFont = null;
        _lastFontTable = null;
        Array.Clear(MemoText);
        Array.Clear(MemoFont);
        Array.Clear(MemoGeneration);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetDictVersion(Dictionary<char, DynamicSpriteFont.SpriteCharacterData> dict) =>
        _dictVersionOf is not null ? _dictVersionOf(dict) : dict.Count;

    private static FontGlyphTable GetFontGlyphTable(DynamicSpriteFont font)
    {
        FontGlyphTable table;
        if (Program.IsMainThread)
        {
            if (ReferenceEquals(font, _lastFont) && _lastFontTable is not null)
            {
                table = _lastFontTable;
            }
            else
            {
                table = FontTables.GetOrCreateValue(font);
                _lastFont = font;
                _lastFontTable = table;
            }
        }
        else
        {
            table = FontTables.GetOrCreateValue(font);
        }

        Dictionary<char, DynamicSpriteFont.SpriteCharacterData> source = font.SpriteCharacters;
        int version = GetDictVersion(source);

        Dictionary<char, DynamicSpriteFont.SpriteCharacterData>? fallbackSource = null;
        int fallbackVersion = 0;
        if (ReferenceEquals(font, FontAssets.ItemStack?.Value))
        {
            fallbackSource = FontAssets.MouseText?.Value?.SpriteCharacters;
            if (fallbackSource is not null)
            {
                fallbackVersion = GetDictVersion(fallbackSource);
            }
        }

        if (!ReferenceEquals(table.Source, source) ||
            table.Version != version ||
            !ReferenceEquals(table.FallbackSource, fallbackSource) ||
            table.FallbackVersion != fallbackVersion)
        {
            lock (table)
            {
                if (!ReferenceEquals(table.Source, source) ||
                    table.Version != version ||
                    !ReferenceEquals(table.FallbackSource, fallbackSource) ||
                    table.FallbackVersion != fallbackVersion)
                {
                    Array.Clear(table.Pages);
                    table.Default = MakeCachedGlyph(font.DefaultCharacterData);
                    table.Source = source;
                    table.Version = version;
                    table.FallbackSource = fallbackSource;
                    table.FallbackVersion = fallbackVersion;
                    table.Generation = Interlocked.Increment(ref _fontGenerations);
                }
            }
        }

        return table;
    }

    private static CachedGlyph MakeCachedGlyph(DynamicSpriteFont.SpriteCharacterData data)
    {
        Rectangle rect = data.Glyph;
        Texture2D? texture = data.Texture;
        CachedGlyph glyph = new()
        {
            Texture = texture,
            Rect = rect,
            Padding = data.Padding,
            Kerning = data.Kerning,
            Width = rect.Width,
            Height = rect.Height,
        };

        if (texture is not null && texture.Width > 0 && texture.Height > 0)
        {
            float invW = 1f / texture.Width;
            float invH = 1f / texture.Height;
            glyph.SourceX = rect.X * invW;
            glyph.SourceY = rect.Y * invH;
            glyph.SourceW = Math.Sign(rect.Width) * Math.Max(Math.Abs(rect.Width), _machineEpsilon) * invW;
            glyph.SourceH = Math.Sign(rect.Height) * Math.Max(Math.Abs(rect.Height), _machineEpsilon) * invH;
        }

        return glyph;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref CachedGlyph LookupGlyph(DynamicSpriteFont font, FontGlyphTable table, char c)
    {
        int pageIndex = c >> 8;
        CachedGlyph[]? page = Volatile.Read(ref table.Pages[pageIndex]);
        if (page is null)
        {
            page = BuildGlyphPage(font, table, pageIndex);
        }

        return ref page[c & 0xFF];
    }

    private static CachedGlyph[] BuildGlyphPage(DynamicSpriteFont font, FontGlyphTable table, int pageIndex)
    {
        lock (table)
        {
            CachedGlyph[]? existing = table.Pages[pageIndex];
            if (existing is not null)
            {
                return existing;
            }

            var page = new CachedGlyph[256];
            Dictionary<char, DynamicSpriteFont.SpriteCharacterData> source = table.Source ?? font.SpriteCharacters;
            bool useItemStackFallback = ReferenceEquals(font, FontAssets.ItemStack?.Value);
            CachedGlyph fallbackDefault = table.Default;
            int baseChar = pageIndex << 8;

            for (int i = 0; i < 256; i++)
            {
                char ch = (char)(baseChar | i);
                if (source.TryGetValue(ch, out DynamicSpriteFont.SpriteCharacterData data))
                {
                    page[i] = MakeCachedGlyph(data);
                }
                else if (useItemStackFallback)
                {
                    // Calls the IL-hooked GetCharacterData so ItemStackFontFallback resolves CJK/Cyrillic glyphs cleanly.
                    page[i] = MakeCachedGlyph(CallGetCharacterData(font, ch));
                }
                else
                {
                    page[i] = fallbackDefault;
                }
            }

            Volatile.Write(ref table.Pages[pageIndex], page);
            return page;
        }
    }

    private static Vector2 OnMeasureString(MeasureStringOrig orig, DynamicSpriteFont self, string text)
    {
        if (_fontCharDataBlocked || self is null || text is null)
        {
            return orig(self!, text!);
        }

        if (text.Length == 0)
        {
            return Vector2.Zero;
        }

        FontGlyphTable table = GetFontGlyphTable(self);
        if (Program.IsMainThread)
        {
            int slot = (RuntimeHelpers.GetHashCode(text) ^ RuntimeHelpers.GetHashCode(self)) & (MeasureMemoSize - 1);
            if (ReferenceEquals(MemoText[slot], text) &&
                ReferenceEquals(MemoFont[slot], self) &&
                MemoGeneration[slot] == table.Generation)
            {
                return MemoSize[slot];
            }

            Vector2 measured = ComputeStringSize(self, table, text);
            MemoText[slot] = text;
            MemoFont[slot] = self;
            MemoGeneration[slot] = table.Generation;
            MemoSize[slot] = measured;
            return measured;
        }

        return ComputeStringSize(self, table, text);
    }

    private static Vector2 ComputeStringSize(DynamicSpriteFont font, FontGlyphTable table, string text)
    {
        int len = text.Length;
        float charSpacing = font.CharacterSpacing;
        int lineSpacing = font.LineSpacing;

        float curX = 0f;
        float curY = lineSpacing;
        float maxW = 0f;
        int lineBreaks = 0;
        float prevRightBear = 0f;
        bool firstInLine = true;

        for (int i = 0; i < len; i++)
        {
            char c = text[i];
            if (c == '\n')
            {
                maxW = Math.Max(curX + Math.Max(prevRightBear, 0f), maxW);
                prevRightBear = 0f;
                curX = 0f;
                curY = lineSpacing;
                firstInLine = true;
                lineBreaks++;
                continue;
            }
            if (c == '\r')
            {
                continue;
            }

            ref CachedGlyph glyph = ref LookupGlyph(font, table, c);
            Vector3 kerning = glyph.Kerning;
            if (firstInLine)
            {
                kerning.X = Math.Max(kerning.X, 0f);
                firstInLine = false;
            }
            else
            {
                curX += charSpacing + prevRightBear;
            }

            curX += kerning.X + kerning.Y;
            prevRightBear = kerning.Z;
            if (glyph.Padding.Height > curY)
            {
                curY = glyph.Padding.Height;
            }
        }

        curX += Math.Max(prevRightBear, 0f);
        curY += lineBreaks * lineSpacing;
        return new Vector2(Math.Max(curX, maxW), curY);
    }

    private static void OnFontInternalDraw(
        FontInternalDrawOrig orig, DynamicSpriteFont self, string text, SpriteBatch spriteBatch,
        Vector2 startPosition, Color color, float rotation, Vector2 origin, ref Vector2 scale,
        SpriteEffects spriteEffects, float depth)
    {
        if (_fontCharDataBlocked || self is null || text is null || spriteBatch is null)
        {
            orig(self!, text!, spriteBatch!, startPosition, color, rotation, origin, ref scale, spriteEffects, depth);
            return;
        }

        int len = text.Length;
        if (len == 0)
        {
            return;
        }

        PushSpriteFn? push = !_fontPushBlocked && _spriteBatchBegun is not null && _spriteBatchBegun(spriteBatch)
            ? _pushSprite
            : null;

        bool simpleTransform = rotation == 0f && spriteEffects == SpriteEffects.None;
        if (!simpleTransform && push is null)
        {
            orig(self, text, spriteBatch, startPosition, color, rotation, origin, ref scale, spriteEffects, depth);
            return;
        }

        FontGlyphTable table = GetFontGlyphTable(self);
        float sx = scale.X;
        float sy = scale.Y;

        if (simpleTransform)
        {
            float baseX = startPosition.X - origin.X * sx;
            float baseY = startPosition.Y - origin.Y * sy;
            float charSpacingScaled = self.CharacterSpacing * sx;
            float lineStepY = self.LineSpacing * sy;

            float cursorX = 0f;
            float cursorY = 0f;
            bool firstInLine = true;

            for (int i = 0; i < len; i++)
            {
                char c = text[i];
                if (c == '\n')
                {
                    cursorX = 0f;
                    cursorY += lineStepY;
                    firstInLine = true;
                    continue;
                }
                if (c == '\r')
                {
                    continue;
                }

                ref CachedGlyph glyph = ref LookupGlyph(self, table, c);
                Vector3 kerning = glyph.Kerning;
                if (firstInLine)
                {
                    kerning.X = Math.Max(kerning.X, 0f);
                    firstInLine = false;
                }
                else
                {
                    cursorX += charSpacingScaled;
                }

                cursorX += kerning.X * sx;
                float drawX = baseX + cursorX + glyph.Padding.X * sx;
                float drawY = baseY + cursorY + glyph.Padding.Y * sy;

                if (push is not null && glyph.Texture is not null && glyph.Rect.Width != 0 && glyph.Rect.Height != 0)
                {
                    push(
                        spriteBatch,
                        glyph.Texture,
                        glyph.SourceX,
                        glyph.SourceY,
                        glyph.SourceW,
                        glyph.SourceH,
                        drawX,
                        drawY,
                        sx * glyph.Width,
                        sy * glyph.Height,
                        color,
                        0f,
                        0f,
                        0f,
                        1f,
                        depth,
                        0);
                }
                else
                {
                    spriteBatch.Draw(glyph.Texture, new Vector2(drawX, drawY), glyph.Rect, color, 0f, Vector2.Zero, scale, SpriteEffects.None, depth);
                }

                cursorX += (kerning.Y + kerning.Z) * sx;
            }

            return;
        }

        // Rotated and/or flipped fast path using full-BMP glyph table + PushSprite
        Matrix matrix = Matrix.CreateTranslation(-origin.X * sx, -origin.Y * sy, 0f) * Matrix.CreateRotationZ(rotation);
        Vector2 pen = Vector2.Zero;
        Vector2 sign = Vector2.One;
        bool first = true;
        float lineStart = 0f;
        bool flipX = (spriteEffects & SpriteEffects.FlipHorizontally) != 0;
        bool flipY = (spriteEffects & SpriteEffects.FlipVertically) != 0;
        int lineSpacing = self.LineSpacing;

        if (spriteEffects != SpriteEffects.None)
        {
            Vector2 size = self.MeasureString(text);
            if (flipX)
            {
                lineStart = size.X * sx;
                sign.X = -1f;
            }
            if (flipY)
            {
                pen.Y = (size.Y - lineSpacing) * sy;
                sign.Y = -1f;
            }
        }

        pen.X = lineStart;
        float sin = MathF.Sin(rotation);
        float cos = MathF.Cos(rotation);
        byte effects = (byte)(spriteEffects & (SpriteEffects.FlipHorizontally | SpriteEffects.FlipVertically));
        float spacing = self.CharacterSpacing;

        for (int i = 0; i < len; i++)
        {
            char c = text[i];
            if (c == '\n')
            {
                pen.X = lineStart;
                pen.Y += lineSpacing * sy * sign.Y;
                first = true;
                continue;
            }
            if (c == '\r')
            {
                continue;
            }

            ref CachedGlyph glyph = ref LookupGlyph(self, table, c);
            Vector3 kerning = glyph.Kerning;
            Rectangle padding = glyph.Padding;
            if (flipX)
            {
                padding.X -= padding.Width;
            }
            if (flipY)
            {
                padding.Y = lineSpacing - glyph.Rect.Height - padding.Y;
            }

            if (first)
            {
                kerning.X = Math.Max(kerning.X, 0f);
                first = false;
            }
            else
            {
                pen.X += spacing * sx * sign.X;
            }

            pen.X += kerning.X * sx * sign.X;
            Vector2 pos = new(pen.X + padding.X * sx, pen.Y + padding.Y * sy);
            Vector2.Transform(ref pos, ref matrix, out pos);
            pos += startPosition;

            if (glyph.Texture is not null && glyph.Rect.Width != 0 && glyph.Rect.Height != 0)
            {
                push!(
                    spriteBatch,
                    glyph.Texture,
                    glyph.SourceX,
                    glyph.SourceY,
                    glyph.SourceW,
                    glyph.SourceH,
                    pos.X,
                    pos.Y,
                    sx * glyph.Width,
                    sy * glyph.Height,
                    color,
                    0f,
                    0f,
                    sin,
                    cos,
                    depth,
                    effects);
            }
            else
            {
                spriteBatch.Draw(glyph.Texture, pos, glyph.Rect, color, rotation, Vector2.Zero, scale, spriteEffects, depth);
            }

            pen.X += (kerning.Y + kerning.Z) * sx * sign.X;
        }
    }

    // =========================================================================
    // W1.4: SpriteBatch zero-rotation trig & TileBatch unrotated/zero-origin writer
    // =========================================================================

    private static int InstallSpriteAndTileBatchFastPaths(List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            MethodInfo[] drawMethods =
            {
                PerfPatchManager.Method(typeof(SpriteBatch), nameof(SpriteBatch.Draw),
                    typeof(Texture2D), typeof(Vector2), typeof(Rectangle?), typeof(Color),
                    typeof(float), typeof(Vector2), typeof(float), typeof(SpriteEffects), typeof(float)),
                PerfPatchManager.Method(typeof(SpriteBatch), nameof(SpriteBatch.Draw),
                    typeof(Texture2D), typeof(Vector2), typeof(Rectangle?), typeof(Color),
                    typeof(float), typeof(Vector2), typeof(Vector2), typeof(SpriteEffects), typeof(float)),
                PerfPatchManager.Method(typeof(SpriteBatch), nameof(SpriteBatch.Draw),
                    typeof(Texture2D), typeof(Rectangle), typeof(Rectangle?), typeof(Color),
                    typeof(float), typeof(Vector2), typeof(SpriteEffects), typeof(float)),
            };

            for (int i = 0; i < drawMethods.Length; i++)
            {
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    $"SpriteBatch.DrawFastTrig.{i}",
                    drawMethods[i],
                    TryPatchSpriteBatchSinCos,
                    config: order);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfRenderHotPath] SpriteBatch trig fast path skipped: {ex.Message}");
        }

        try
        {
            MethodInfo? pushSprite = typeof(SpriteBatch).GetMethod("PushSprite", AnyFlags);
            if (pushSprite is not null)
            {
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    "SpriteBatch.PushSpriteFastQuad",
                    pushSprite,
                    TryPatchGenerateVertexInfoCalls,
                    config: order);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }

            MethodInfo? flushBatch = typeof(SpriteBatch).GetMethod("FlushBatch", AnyFlags);
            if (flushBatch is not null)
            {
                GuardedHookResult res = IlConflictGuard.TryInstallILHook(
                    "SpriteBatch.FlushBatchFastQuad",
                    flushBatch,
                    TryPatchGenerateVertexInfoCalls,
                    config: order);
                if (res.Hook is not null)
                {
                    created.Add(res.Hook);
                    count++;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfRenderHotPath] SpriteBatch GenerateVertexInfo fast path skipped: {ex.Message}");
        }

        try
        {
            MethodInfo? tbInternalDraw = typeof(TileBatch).GetMethod(
                "InternalDraw", AnyFlags, null,
                new[]
                {
                    typeof(Texture2D), typeof(Vector4), typeof(Rectangle?), typeof(VertexColors),
                    typeof(float), typeof(Vector2), typeof(SpriteEffects), typeof(float),
                },
                null);
            if (tbInternalDraw is not null && !HasExternalHooks(tbInternalDraw) && TryEnsureTileBatchWriters())
            {
                created.Add(new Hook(tbInternalDraw, (TileBatchInternalDrawHook)OnTileBatchInternalDraw, order));
                count++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfRenderHotPath] TileBatch fast path skipped: {ex.Message}");
        }

        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double FastSinDouble(double radians) => radians == 0.0 ? 0.0 : MathF.Sin((float)radians);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double FastCosDouble(double radians) => radians == 0.0 ? 1.0 : MathF.Cos((float)radians);

    private static bool TryPatchSpriteBatchSinCos(ILContext il)
    {
        MethodInfo? fastSin = typeof(RenderHotPathPatch).GetMethod(nameof(FastSinDouble), AnyFlags);
        MethodInfo? fastCos = typeof(RenderHotPathPatch).GetMethod(nameof(FastCosDouble), AnyFlags);
        if (fastSin is null || fastCos is null) return false;

        int replaced = 0;
        var cursor = new ILCursor(il);
        while (cursor.TryGotoNext(MoveType.Before, i =>
            i.OpCode == CecilOpCodes.Call &&
            i.Operand is MethodReference mr &&
            mr.DeclaringType.FullName == "System.Math" &&
            (mr.Name == "Sin" || mr.Name == "Cos")))
        {
            var mr = (MethodReference)cursor.Next.Operand;
            cursor.Next.Operand = il.Import(mr.Name == "Sin" ? fastSin : fastCos);
            cursor.Index++;
            replaced++;
        }

        return replaced >= 2;
    }

    private static bool TryPatchGenerateVertexInfoCalls(ILContext il)
    {
        MethodInfo? fastGen = typeof(RenderHotPathPatch).GetMethod(nameof(FastGenerateVertexInfo), AnyFlags);
        if (fastGen is null) return false;

        int replaced = 0;
        var cursor = new ILCursor(il);
        while (cursor.TryGotoNext(MoveType.Before, i =>
            i.OpCode == CecilOpCodes.Call &&
            i.Operand is MethodReference mr &&
            mr.Name == "GenerateVertexInfo" &&
            mr.DeclaringType.FullName == "Microsoft.Xna.Framework.Graphics.SpriteBatch"))
        {
            cursor.Next.Operand = il.Import(fastGen);
            cursor.Index++;
            replaced++;
        }

        return replaced > 0;
    }

    internal static unsafe void FastGenerateVertexInfo(
        void* spritePtr,
        float sourceX, float sourceY, float sourceW, float sourceH,
        float destinationX, float destinationY, float destinationW, float destinationH,
        Color color,
        float originX, float originY,
        float rotationSin, float rotationCos,
        float depth,
        byte effects)
    {
        float u0 = sourceX;
        float u1 = sourceX + sourceW;
        float v0 = sourceY;
        float v1 = sourceY + sourceH;
        if ((effects & 1) != 0)
        {
            (u0, u1) = (u1, u0);
        }
        if ((effects & 2) != 0)
        {
            (v0, v1) = (v1, v0);
        }

        if (Vector128.IsHardwareAccelerated)
        {
            Vector128<uint> xy01;
            Vector128<uint> xy23;

            if (rotationSin == 0f && rotationCos == 1f)
            {
                float x0 = destinationX - originX * destinationW;
                float y0 = destinationY - originY * destinationH;
                float x1 = x0 + destinationW;
                float y1 = y0 + destinationH;
                xy01 = Vector128.Create(x0, y0, x1, y0).AsUInt32();
                xy23 = Vector128.Create(x0, y1, x1, y1).AsUInt32();
            }
            else
            {
                float dx0 = -originX * destinationW;
                float dy0 = -originY * destinationH;
                float dx1 = (1f - originX) * destinationW;
                float dy1 = (1f - originY) * destinationH;

                Vector128<float> lx = Vector128.Create(dx0, dx1, dx0, dx1);
                Vector128<float> ly = Vector128.Create(dy0, dy0, dy1, dy1);
                Vector128<float> xs;
                Vector128<float> ys;
                if (AdvSimd.Arm64.IsSupported)
                {
                    xs = AdvSimd.FusedMultiplyAdd(
                        AdvSimd.FusedMultiplyAdd(Vector128.Create(destinationX), Vector128.Create(rotationCos), lx),
                        Vector128.Create(-rotationSin), ly);
                    ys = AdvSimd.FusedMultiplyAdd(
                        AdvSimd.FusedMultiplyAdd(Vector128.Create(destinationY), Vector128.Create(rotationSin), lx),
                        Vector128.Create(rotationCos), ly);
                    xy01 = AdvSimd.Arm64.ZipLow(xs, ys).AsUInt32();
                    xy23 = AdvSimd.Arm64.ZipHigh(xs, ys).AsUInt32();
                }
                else
                {
                    xs = Vector128.Create(destinationX) + Vector128.Create(rotationCos) * lx - Vector128.Create(rotationSin) * ly;
                    ys = Vector128.Create(destinationY) + Vector128.Create(rotationSin) * lx + Vector128.Create(rotationCos) * ly;
                    xy01 = Vector128.Create(xs.GetElement(0), ys.GetElement(0), xs.GetElement(1), ys.GetElement(1)).AsUInt32();
                    xy23 = Vector128.Create(xs.GetElement(2), ys.GetElement(2), xs.GetElement(3), ys.GetElement(3)).AsUInt32();
                }
            }

            Vector64<uint> zc = Vector64.Create(BitConverter.SingleToUInt32Bits(depth), color.PackedValue);
            Vector64<uint> uv0 = Vector64.Create(u0, v0).AsUInt32();
            Vector64<uint> uv1 = Vector64.Create(u1, v0).AsUInt32();
            Vector64<uint> uv2 = Vector64.Create(u0, v1).AsUInt32();
            Vector64<uint> uv3 = Vector64.Create(u1, v1).AsUInt32();

            uint* dst = (uint*)spritePtr;
            Vector128.Create(xy01.GetLower(), zc).Store(dst);
            Vector128.Create(uv0, xy01.GetUpper()).Store(dst + 4);
            Vector128.Create(zc, uv1).Store(dst + 8);
            Vector128.Create(xy23.GetLower(), zc).Store(dst + 12);
            Vector128.Create(uv2, xy23.GetUpper()).Store(dst + 16);
            Vector128.Create(zc, uv3).Store(dst + 20);
            return;
        }

        FastSpriteQuad* sprite = (FastSpriteQuad*)spritePtr;
        if (rotationSin == 0f && rotationCos == 1f)
        {
            float x0 = destinationX - originX * destinationW;
            float y0 = destinationY - originY * destinationH;
            float x1 = x0 + destinationW;
            float y1 = y0 + destinationH;
            sprite->Position0.X = x0;
            sprite->Position0.Y = y0;
            sprite->Position1.X = x1;
            sprite->Position1.Y = y0;
            sprite->Position2.X = x0;
            sprite->Position2.Y = y1;
            sprite->Position3.X = x1;
            sprite->Position3.Y = y1;
        }
        else
        {
            float dx0 = -originX * destinationW;
            float dy0 = -originY * destinationH;
            float dx1 = (1f - originX) * destinationW;
            float dy1 = (1f - originY) * destinationH;
            float cosDx0 = rotationCos * dx0 + destinationX;
            float sinDx0 = rotationSin * dx0 + destinationY;
            float cosDx1 = rotationCos * dx1 + destinationX;
            float sinDx1 = rotationSin * dx1 + destinationY;
            float negSinDy0 = -rotationSin * dy0;
            float cosDy0 = rotationCos * dy0;
            float negSinDy1 = -rotationSin * dy1;
            float cosDy1 = rotationCos * dy1;

            sprite->Position0.X = negSinDy0 + cosDx0;
            sprite->Position0.Y = cosDy0 + sinDx0;
            sprite->Position1.X = negSinDy0 + cosDx1;
            sprite->Position1.Y = cosDy0 + sinDx1;
            sprite->Position2.X = negSinDy1 + cosDx0;
            sprite->Position2.Y = cosDy1 + sinDx0;
            sprite->Position3.X = negSinDy1 + cosDx1;
            sprite->Position3.Y = cosDy1 + sinDx1;
        }

        sprite->TextureCoordinate0.X = u0;
        sprite->TextureCoordinate0.Y = v0;
        sprite->TextureCoordinate1.X = u1;
        sprite->TextureCoordinate1.Y = v0;
        sprite->TextureCoordinate2.X = u0;
        sprite->TextureCoordinate2.Y = v1;
        sprite->TextureCoordinate3.X = u1;
        sprite->TextureCoordinate3.Y = v1;

        sprite->Position0.Z = depth;
        sprite->Position1.Z = depth;
        sprite->Position2.Z = depth;
        sprite->Position3.Z = depth;
        sprite->Color0 = color;
        sprite->Color1 = color;
        sprite->Color2 = color;
        sprite->Color3 = color;
    }

    private static bool TryEnsureTileBatchWriters()
    {
        if (_tileBatchPrepareAndReserve is not null)
        {
            return true;
        }

        Type tbType = typeof(TileBatch);
        Type? groupType = tbType.GetNestedType("BatchDrawGroup", AnyFlags);
        MethodInfo? updateBatch = tbType.GetMethod("UpdateCurrentBatchDraw", AnyFlags, null, new[] { typeof(Texture2D) }, null);
        FieldInfo? groupsField = tbType.GetField("_batchDrawGroups", AnyFlags);
        FieldInfo? lastIdxField = tbType.GetField("_lastBatchDrawGroupIndex", AnyFlags);
        if (groupType is null || updateBatch is null || groupsField is null || lastIdxField is null)
        {
            return false;
        }

        FieldInfo? vertexArrayField = groupType.GetField("VertexArray", AnyFlags);
        FieldInfo? spriteCountField = groupType.GetField("SpriteCount", AnyFlags);
        MethodInfo? listGetItem = groupsField.FieldType.GetMethod("get_Item", new[] { typeof(int) });
        if (vertexArrayField is null || spriteCountField is null || listGetItem is null)
        {
            return false;
        }

        // Single merged DynamicMethod: UpdateCurrentBatchDraw(tex), fetch group once, reserve SpriteCount, return VertexArray.
        var dm = new DynamicMethod(
            "TileBatch_PrepareAndReserve",
            typeof(VertexPositionColorTexture[]),
            new[] { typeof(TileBatch), typeof(Texture2D), typeof(int).MakeByRefType() },
            tbType,
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        LocalBuilder gLocal = il.DeclareLocal(groupType);
        LocalBuilder scLocal = il.DeclareLocal(typeof(int));
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Ldarg_1);
        il.Emit(EmitOpCodes.Call, updateBatch);
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Ldfld, groupsField);
        il.Emit(EmitOpCodes.Ldarg_0);
        il.Emit(EmitOpCodes.Ldfld, lastIdxField);
        il.Emit(EmitOpCodes.Callvirt, listGetItem);
        il.Emit(EmitOpCodes.Stloc, gLocal);
        il.Emit(EmitOpCodes.Ldloc, gLocal);
        il.Emit(EmitOpCodes.Ldfld, spriteCountField);
        il.Emit(EmitOpCodes.Stloc, scLocal);
        il.Emit(EmitOpCodes.Ldloc, gLocal);
        il.Emit(EmitOpCodes.Ldloc, scLocal);
        il.Emit(EmitOpCodes.Ldc_I4_1);
        il.Emit(EmitOpCodes.Add);
        il.Emit(EmitOpCodes.Stfld, spriteCountField);
        il.Emit(EmitOpCodes.Ldarg_2);
        il.Emit(EmitOpCodes.Ldloc, scLocal);
        il.Emit(EmitOpCodes.Ldc_I4_2);
        il.Emit(EmitOpCodes.Shl);
        il.Emit(EmitOpCodes.Stind_I4);
        il.Emit(EmitOpCodes.Ldloc, gLocal);
        il.Emit(EmitOpCodes.Ldfld, vertexArrayField);
        il.Emit(EmitOpCodes.Ret);

        _tileBatchPrepareAndReserve = (TileBatchPrepareAndReserveDelegate)dm.CreateDelegate(
            typeof(TileBatchPrepareAndReserveDelegate));
        return true;
    }

    private static void OnTileBatchInternalDraw(
        TileBatchInternalDrawOrig orig, TileBatch self, Texture2D texture, Vector4 destinationRectangle,
        Rectangle? sourceRectangle, VertexColors colors, float rotation, Vector2 origin, SpriteEffects effect, float depth)
    {
        if (rotation != 0f || origin.X != 0f || origin.Y != 0f || self is null || texture is null)
        {
            orig(self!, texture!, destinationRectangle, sourceRectangle, colors, rotation, origin, effect, depth);
            return;
        }

        VertexPositionColorTexture[]? vertices = _tileBatchPrepareAndReserve!(self, texture, out int vIdx);
        if (vertices is null)
        {
            orig(self, texture, destinationRectangle, sourceRectangle, colors, rotation, origin, effect, depth);
            return;
        }
        float u0, v0, u1, v1;
        if (sourceRectangle.HasValue)
        {
            Rectangle sr = sourceRectangle.Value;
            float invW = 1f / texture.Width;
            float invH = 1f / texture.Height;
            u0 = sr.X * invW;
            v0 = sr.Y * invH;
            u1 = (sr.X + sr.Width) * invW;
            v1 = (sr.Y + sr.Height) * invH;
        }
        else
        {
            u0 = 0f;
            v0 = 0f;
            u1 = 1f;
            v1 = 1f;
        }

        if ((effect & SpriteEffects.FlipVertically) != 0)
        {
            (v0, v1) = (v1, v0);
        }
        if ((effect & SpriteEffects.FlipHorizontally) != 0)
        {
            (u0, u1) = (u1, u0);
        }

        float x0 = destinationRectangle.X;
        float y0 = destinationRectangle.Y;
        float x1 = x0 + destinationRectangle.Z;
        float y1 = y0 + destinationRectangle.W;

        ref VertexPositionColorTexture dst = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(vertices), vIdx);
        if (Vector128.IsHardwareAccelerated && Unsafe.SizeOf<VertexPositionColorTexture>() == 24)
        {
            uint depthBits = BitConverter.SingleToUInt32Bits(depth);
            Vector64<uint> p0 = Vector64.Create(x0, y0).AsUInt32();
            Vector64<uint> p1 = Vector64.Create(x1, y0).AsUInt32();
            Vector64<uint> p2 = Vector64.Create(x0, y1).AsUInt32();
            Vector64<uint> p3 = Vector64.Create(x1, y1).AsUInt32();
            Vector64<uint> zc0 = Vector64.Create(depthBits, colors.TopLeftColor.PackedValue);
            Vector64<uint> zc1 = Vector64.Create(depthBits, colors.TopRightColor.PackedValue);
            Vector64<uint> zc2 = Vector64.Create(depthBits, colors.BottomLeftColor.PackedValue);
            Vector64<uint> zc3 = Vector64.Create(depthBits, colors.BottomRightColor.PackedValue);
            Vector64<uint> uv0 = Vector64.Create(u0, v0).AsUInt32();
            Vector64<uint> uv1 = Vector64.Create(u1, v0).AsUInt32();
            Vector64<uint> uv2 = Vector64.Create(u0, v1).AsUInt32();
            Vector64<uint> uv3 = Vector64.Create(u1, v1).AsUInt32();

            ref byte dstBytes = ref Unsafe.As<VertexPositionColorTexture, byte>(ref dst);
            Unsafe.WriteUnaligned(ref dstBytes, Vector128.Create(p0, zc0));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstBytes, 16), Vector128.Create(uv0, p1));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstBytes, 32), Vector128.Create(zc1, uv1));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstBytes, 48), Vector128.Create(p2, zc2));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstBytes, 64), Vector128.Create(uv2, p3));
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstBytes, 80), Vector128.Create(zc3, uv3));
            return;
        }

        dst.Position.X = x0; dst.Position.Y = y0; dst.Position.Z = depth;
        dst.Color = colors.TopLeftColor;
        dst.TextureCoordinate.X = u0; dst.TextureCoordinate.Y = v0;

        ref VertexPositionColorTexture dst1 = ref Unsafe.Add(ref dst, 1);
        dst1.Position.X = x1; dst1.Position.Y = y0; dst1.Position.Z = depth;
        dst1.Color = colors.TopRightColor;
        dst1.TextureCoordinate.X = u1; dst1.TextureCoordinate.Y = v0;

        ref VertexPositionColorTexture dst2 = ref Unsafe.Add(ref dst, 2);
        dst2.Position.X = x0; dst2.Position.Y = y1; dst2.Position.Z = depth;
        dst2.Color = colors.BottomLeftColor;
        dst2.TextureCoordinate.X = u0; dst2.TextureCoordinate.Y = v1;

        ref VertexPositionColorTexture dst3 = ref Unsafe.Add(ref dst, 3);
        dst3.Position.X = x1; dst3.Position.Y = y1; dst3.Position.Z = depth;
        dst3.Color = colors.BottomRightColor;
        dst3.TextureCoordinate.X = u1; dst3.TextureCoordinate.Y = v1;
    }

    // =========================================================================
    // W1.5: O(1) EffectParameterCollection[string] & cached ShaderData passes
    // =========================================================================

    private static int InstallShaderLookupFastPaths(List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            MethodInfo? paramIndexer = typeof(EffectParameterCollection).GetMethod(
                "get_Item", AnyFlags, null, new[] { typeof(string) }, null);
            if (paramIndexer is not null && !HasExternalHooks(paramIndexer))
            {
                created.Add(new Hook(paramIndexer, (ParamGetByNameHook)OnGetEffectParameterByName, order));
                count++;
            }

            MethodInfo? shaderApply = typeof(ShaderData).GetMethod(
                nameof(ShaderData.Apply), BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                null, Type.EmptyTypes, null);
            if (shaderApply is not null && !HasExternalHooks(shaderApply))
            {
                created.Add(new Hook(shaderApply, (ShaderDataApplyHook)OnShaderDataApply, order));
                count++;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfRenderHotPath] Shader lookup fast path skipped: {ex.Message}");
        }

        return count;
    }

    private static EffectParameter? OnGetEffectParameterByName(ParamGetByNameOrig orig, EffectParameterCollection self, string name)
    {
        if (self is null || name is null)
        {
            return orig(self!, name!);
        }

        int count = self.Count;
        if (count < 6)
        {
            for (int i = 0; i < count; i++)
            {
                EffectParameter p = self[i];
                if (string.Equals(name, p.Name, StringComparison.Ordinal))
                {
                    return p;
                }
            }
            return null;
        }

        if (!ParamMaps.TryGetValue(self, out Dictionary<string, EffectParameter>? map))
        {
            map = new Dictionary<string, EffectParameter>(count, StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                EffectParameter p = self[i];
                if (p.Name is not null)
                {
                    map.TryAdd(p.Name, p);
                }
            }
            ParamMaps.AddOrUpdate(self, map);
        }

        return map.TryGetValue(name, out EffectParameter? found) ? found : null;
    }

    private static void OnShaderDataApply(ShaderDataApplyOrig orig, ShaderData self)
    {
        if (self is null)
        {
            orig(self!);
            return;
        }

        Effect? shader = self.Shader;
        string? passName = ShaderPassNameRef(self);
        if (shader is not null && passName is not null)
        {
            EffectTechnique? tech = shader.CurrentTechnique;
            ShaderPassCache cache = PassCaches.GetOrCreateValue(self);
            if (ReferenceEquals(cache.Shader, shader) &&
                ReferenceEquals(cache.Technique, tech) &&
                ReferenceEquals(cache.PassName, passName) &&
                cache.Pass is not null)
            {
                ShaderEffectPassRef(self) = cache.Pass;
                cache.Pass.Apply();
                return;
            }

            EffectPass? resolved = tech?.Passes[passName];
            if (resolved is null)
            {
                orig(self);
                return;
            }
            cache.Shader = shader;
            cache.Technique = tech;
            cache.PassName = passName;
            cache.Pass = resolved;
            ShaderEffectPassRef(self) = resolved;
            resolved.Apply();
            return;
        }

        orig(self);
    }

    // =========================================================================
    // W1.8: WallDrawing & TileDrawing unpainted texture fast path
    // =========================================================================

    private static int InstallUnpaintedTextureFastPaths(List<IDisposable> created, DetourConfig order)
    {
        int count = 0;
        try
        {
            _plantStyleLimits = typeof(PlantLoader).GetField("plantIdToStyleLimit", AnyFlags)?.GetValue(null) as Dictionary<int, int>;
            MethodInfo? wallGetTex = typeof(WallDrawing).GetMethod(
                "GetTileDrawTexture", AnyFlags, null, new[] { typeof(Tile), typeof(int), typeof(int) }, null);
            if (wallGetTex is not null)
            {
                MethodInfo fastWall = typeof(RenderHotPathPatch).GetMethod(
                    nameof(TryFastWallDrawTexture), BindingFlags.Static | BindingFlags.NonPublic)!;
                GuardedHookResult wallRes = TryInstallTextureFastPathILHook(
                    "WallDrawing.GetTileDrawTextureFast", wallGetTex, fastWall, order);
                if (wallRes.Hook is not null)
                {
                    created.Add(wallRes.Hook);
                    count++;
                }
            }

            MethodInfo? tileGetTex = typeof(TileDrawing).GetMethod(
                nameof(TileDrawing.GetTileDrawTexture), AnyFlags, null, new[] { typeof(Tile), typeof(int), typeof(int) }, null);
            if (tileGetTex is not null)
            {
                MethodInfo fastTile = typeof(RenderHotPathPatch).GetMethod(
                    nameof(TryFastTileDrawTexture), BindingFlags.Static | BindingFlags.NonPublic)!;
                GuardedHookResult tileRes = TryInstallTextureFastPathILHook(
                    "TileDrawing.GetTileDrawTextureFast", tileGetTex, fastTile, order);
                if (tileRes.Hook is not null)
                {
                    created.Add(tileRes.Hook);
                    count++;
                }
                else
                {
                    // Fallback when a mod (e.g. NoxusBoss RiftEclipseSnow) IL-hooks TileDrawing.GetTileDrawTexture:
                    // short-circuit unpainted/default-style lookups inside TilePaintSystemV2 so the mod's
                    // GetTileDrawTexture ILHook stays 100% intact while skipping paint dictionary hashing.
                    MethodInfo? paintLookup = typeof(TilePaintSystemV2).GetMethod(
                        nameof(TilePaintSystemV2.TryGetTileAndRequestIfNotReady),
                        AnyFlags,
                        null,
                        new[] { typeof(int), typeof(int), typeof(int) },
                        null);
                    MethodInfo shouldSkipPaint = typeof(RenderHotPathPatch).GetMethod(
                        nameof(ShouldSkipUnpaintedTileLookup), BindingFlags.Static | BindingFlags.NonPublic)!;
                    if (paintLookup is not null)
                    {
                        GuardedHookResult paintRes = IlConflictGuard.TryInstallILHook(
                            "TilePaintSystemV2.UnpaintedTileSkip",
                            paintLookup,
                            il => TryPatchUnpaintedTileSkip(il, shouldSkipPaint),
                            config: order);
                        if (paintRes.Hook is not null)
                        {
                            created.Add(paintRes.Hook);
                            count++;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfRenderHotPath] Unpainted texture fast path skipped: {ex.Message}");
        }

        return count;
    }

    private static GuardedHookResult TryInstallTextureFastPathILHook(
        string patchName, MethodInfo target, MethodInfo fastHelper, DetourConfig order)
    {
        return IlConflictGuard.TryInstallILHook(
            patchName,
            target,
            il =>
            {
                if (il.Instrs.Count == 0)
                {
                    return false;
                }

                Mono.Cecil.Cil.Instruction originalFirst = il.Instrs[0];
                var c = new ILCursor(il);
                c.Emit(CecilOpCodes.Ldarg_1);
                c.Emit(CecilOpCodes.Call, il.Import(fastHelper));
                c.Emit(CecilOpCodes.Dup);
                Mono.Cecil.Cil.Instruction popFallback = c.Emit(CecilOpCodes.Brfalse_S, originalFirst).Prev!;
                c.Emit(CecilOpCodes.Ret);
                Mono.Cecil.Cil.Instruction popInstr = c.Emit(CecilOpCodes.Pop).Prev!;
                popFallback.Operand = popInstr;
                return true;
            },
            config: order);
    }

    private static Texture2D? TryFastWallDrawTexture(Tile tile)
    {
        if (tile.WallColor == 0)
        {
            ushort wall = tile.WallType;
            if ((uint)wall < (uint)TextureAssets.Wall.Length)
            {
                var asset = TextureAssets.Wall[wall];
                if (asset is not null && asset.IsLoaded)
                {
                    return asset.Value;
                }
            }
        }

        return null;
    }

    private static Texture2D? TryFastTileDrawTexture(Tile tile)
    {
        if (tile.TileColor == 0)
        {
            ushort type = tile.TileType;
            if (type != 5 && type != 323 && type != 80 && type != 227 && type != 83 &&
                (_plantStyleLimits is null || !_plantStyleLimits.ContainsKey(type)) &&
                (uint)type < (uint)TextureAssets.Tile.Length)
            {
                var asset = TextureAssets.Tile[type];
                if (asset is not null && asset.IsLoaded)
                {
                    return asset.Value;
                }
            }
        }

        return null;
    }

    private static bool TryPatchUnpaintedTileSkip(ILContext il, MethodInfo shouldSkipPaint)
    {
        if (il.Instrs.Count == 0)
        {
            return false;
        }

        Mono.Cecil.Cil.Instruction originalFirst = il.Instrs[0];
        var c = new ILCursor(il);
        c.Emit(CecilOpCodes.Ldarg_1); // tileType
        c.Emit(CecilOpCodes.Ldarg_2); // tileStyle
        c.Emit(CecilOpCodes.Ldarg_3); // paintColor
        c.Emit(CecilOpCodes.Call, il.Import(shouldSkipPaint));
        c.Emit(CecilOpCodes.Brfalse_S, originalFirst);
        c.Emit(CecilOpCodes.Ldnull);
        c.Emit(CecilOpCodes.Ret);
        return true;
    }

    private static bool ShouldSkipUnpaintedTileLookup(int tileType, int tileStyle, int paintColor)
    {
        if (paintColor != 0 || tileStyle != 0)
        {
            return false;
        }

        if (tileType == 5 || tileType == 323 || tileType == 80 || tileType == 227 || tileType == 83)
        {
            return false;
        }

        return _plantStyleLimits is null || !_plantStyleLimits.ContainsKey(tileType);
    }

    private static bool HasExternalHooks(MethodBase method)
    {
        IlInspectionResult info = IlConflictGuard.Inspect(method);
        return info.HasExternalDetours || info.HasExternalILHooks;
    }
}
