// FORK (feed-overlay): feed frame renderer, extracted from OverlayServer
// into a static class so the rendering logic can be tested in isolation
// (it depends only on SkiaSharp + the feed DTOs).

using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace KikitanTranslator.Overlay;

internal static class FeedRenderer
{
    private sealed class FeedLine
    {
        public string Ts = "";
        public string Body = "";
        public SKColor Color;
        public bool FirstOfEntry;
        public bool IsLive;
    }
    private static bool ContainsRtl(string s)
    {
        foreach (var c in s)
            if (c is >= '\u0590' and <= '\u08FF') return true;
        return false;
    }

    // FORK: HarfBuzz shaping for RTL text (Arabic/Hebrew). The char-by-char
    // path below breaks Arabic joining and ordering; HarfBuzz does proper
    // complex-text shaping, bidi, and glyph selection.
    private static void DrawTextShaped(SKCanvas canvas, string text, float x, float y, SKPaint paint, float fontSize)
    {
        var style = new SKFontStyle(SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        var typeface = SKFontManager.Default.MatchCharacter(null, style, null, 'ا')
                       ?? SKTypeface.FromFamilyName("Arial");
        using var font = new SKFont(typeface, fontSize);
        using var shaper = new SKShaper(typeface);
        using var dp = paint.Clone();
        dp.TextAlign = SKTextAlign.Left;
        canvas.DrawShapedText(shaper, text, x, y, SKTextAlign.Left, font, dp);
    }

    private static void DrawTextLeftWithFallback(SKCanvas canvas, string text, float x, float y, SKPaint paint, float fontSize)
    {
        if (ContainsRtl(text))
        {
            DrawTextShaped(canvas, text, x, y, paint, fontSize);
            return;
        }

        var fontManager = SKFontManager.Default;
        var style = new SKFontStyle(
            paint.FakeBoldText ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal,
            SKFontStyleWidth.Normal,
            SKFontStyleSlant.Upright);

        float cursorX = x;
        foreach (var c in text)
        {
            var typeface = fontManager.MatchCharacter(null, style, null, c)
                           ?? SKTypeface.FromFamilyName("Arial Unicode MS");
            var charStr = c.ToString();
            using var charPaint = paint.Clone();
            charPaint.Typeface = typeface;
            charPaint.TextSize = fontSize;
            charPaint.TextAlign = SKTextAlign.Left;

            canvas.DrawText(charStr, cursorX, y, charPaint);
            cursorX += charPaint.MeasureText(charStr);
        }
    }
    private static List<(string ts, string body)> WrapFeedLine(string ts, string body, float maxWidth, float fontSize, SKPaint paint)
    {
        var lines = new List<(string ts, string body)>();
        bool charWrap = !body.Contains(' ');
        string sep = charWrap ? "" : " ";
        var words = charWrap ? body.Select(c => c.ToString()).ToArray() : body.Split(' ');

        var current = "";
        bool first = true;

        float TsWidth(string t) => t.Length > 0 ? MeasureWidthWithFallback(t, fontSize, paint) : 0;

        void Flush()
        {
            if (current.Length > 0) lines.Add((first ? ts : "", current));
            current = "";
            first = false;
        }

        foreach (var w in words)
        {
            var candidate = current.Length == 0 ? w : current + sep + w;
            float avail = first ? maxWidth - TsWidth(ts) : maxWidth;

            if (MeasureWidthWithFallback(candidate, fontSize, paint) <= avail)
            {
                current = candidate;
                continue;
            }

            // Doesn't fit: emit the current line, then hard-split the word.
            // The timestamp goes on exactly one line: the first emitted.
            string pendingTs = first ? ts : "";
            if (current.Length > 0)
            {
                lines.Add((pendingTs, current));
                current = "";
                pendingTs = "";
            }
            first = false;

            avail = maxWidth - TsWidth(pendingTs);
            candidate = w;
            bool firstChunk = true;
            while (MeasureWidthWithFallback(candidate, fontSize, paint) > avail && candidate.Length > 1)
            {
                int lo = 1, hi = candidate.Length;
                while (lo < hi)
                {
                    int mid = (lo + hi + 1) / 2;
                    if (MeasureWidthWithFallback(candidate[..mid], fontSize, paint) <= avail) lo = mid;
                    else hi = mid - 1;
                }
                lines.Add((firstChunk ? pendingTs : "", candidate[..lo]));
                firstChunk = false;
                avail = maxWidth;
                candidate = candidate[lo..];
            }
            current = candidate;
        }

        Flush();
        return lines;
    }
    // FORK: the frame's default max canvas width. Form1 scales from this
    // (half the screen per MaxCanvasWidth), so the text stays the same
    // on-screen size when the canvas shrinks to content. The per-anchor
    // max width (render.MaxWidthPx) overrides it for wrapping/canvas
    // sizing; Form1 keeps this as the scale reference.
    internal const int MaxCanvasWidth = 2000;

    // FORK: renders one anchor's frame — font/max-entries/show-original
    // come from that anchor's settings, timestamps stay shared.
    // shrinkToContent is desktop-only: the canvas is only as wide as the
    // longest line (plus padding), so short text doesn't leave a wide
    // empty window. VR anchors keep the full width — their overlay width
    // is fixed in meters and the height follows the texture aspect ratio,
    // so a narrower texture would make the text bigger in VR.
    // backgroundAlpha is the background round-rect's opacity (0-255).
    // The desktop frame uses a translucent one (120) so the overlay is
    // see-through — the layered window blends it per-pixel — while the
    // text stays opaque and readable. VR keeps the near-opaque 235.
    internal static byte[] DrawFeedOnCanvas(FeedPipeState state, FeedPipeAnchorConfig render, bool shrinkToContent = false, byte backgroundAlpha = 235)
    {
        using var bitmap = RenderFeed(state, render, shrinkToContent, backgroundAlpha, SKAlphaType.Premul);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>
    /// FORK: render the feed to a bitmap with straight (unpremultiplied)
    /// RGBA pixels, for the D3D11 GPU texture path. The caller owns the
    /// returned bitmap. Pixels are Rgba8888, row-major, width*4 per row.
    /// </summary>
    internal static SKBitmap DrawFeedToBitmap(FeedPipeState state, FeedPipeAnchorConfig render, bool shrinkToContent = false, byte backgroundAlpha = 235)
    {
        return RenderFeed(state, render, shrinkToContent, backgroundAlpha, SKAlphaType.Unpremul);
    }

    private static SKBitmap RenderFeed(FeedPipeState state, FeedPipeAnchorConfig render, bool shrinkToContent, byte backgroundAlpha, SKAlphaType alphaType)
    {
        const int maxCanvasHeight = 1500;
        const int padding = 32;

        float fontSize = Math.Clamp(render.FontSize, 24, 160);
        float lineHeight = fontSize * 1.42f;
        float entryGap = fontSize * 0.5f;
        // FORK: the text wraps at this anchor's max width (px).
        int maxWidthPx = Math.Clamp(render.MaxWidthPx, 400, 4000);
        float maxTextWidth = maxWidthPx - padding * 2f;

        var paint = new SKPaint { IsAntialias = true };
        var tsPaint = new SKPaint { Color = new SKColor(0x99, 0x99, 0x99), IsAntialias = true };
        // FORK: live (interim) entries render dimmed (60% opacity, like
        // the host feed's live entry) so they read as provisional.
        var tsPaintLive = new SKPaint { Color = new SKColor(0x99, 0x99, 0x99, 153), IsAntialias = true };

        var lines = new List<FeedLine>();
        // FORK: the live (interim) entry is extra — it does not count
        // against max-entries, so it never pushes a finalized entry off
        // the frame. It is the newest, so it renders last (bottom).
        var live = state.Entries.LastOrDefault(e => e.IsLive);
        var entries = state.Entries.Where(e => !e.IsLive).TakeLast(Math.Max(1, render.MaxEntries)).ToList();
        if (live != null) entries.Add(live);
        foreach (var e in entries)
        {
            var ts = state.Config.ShowTimestamps ? $"[{e.Timestamp:HH:mm:ss}] " : "";
            var color = e.FromDesktop ? new SKColor(0x9E, 0xCB, 0xFF) : SKColors.White;
            // FORK: transcription and translation on separate lines.
            // A live entry is only the original transcription (Bing/Groq
            // interims carry no translation), so it only shows the
            // original when this anchor shows it — except in
            // transcription-only mode, where the transcription IS the
            // content and shows regardless of the switch. Finalized
            // entries keep the fallback so transcription-only mode still
            // shows something when there is no translation.
            bool showOrig = render.ShowOriginal || state.Config.TranscriptionOnly || (e.Translation.Length == 0 && !e.IsLive);

            bool firstLine = true;
            if (showOrig && e.Original.Trim().Length > 0)
            {
                foreach (var (lts, lbody) in WrapFeedLine(ts, e.Original, maxTextWidth, fontSize, paint))
                {
                    lines.Add(new FeedLine { Ts = lts, Body = lbody, Color = color, FirstOfEntry = firstLine, IsLive = e.IsLive });
                    firstLine = false;
                }
            }
            if (e.Translation.Trim().Length > 0)
            {
                var tts = firstLine ? ts : "";
                foreach (var (lts, lbody) in WrapFeedLine(tts, e.Translation, maxTextWidth, fontSize, paint))
                {
                    lines.Add(new FeedLine { Ts = lts, Body = lbody, Color = color, FirstOfEntry = firstLine, IsLive = e.IsLive });
                    firstLine = false;
                }
            }
        }

        // FORK: no placeholder. An empty feed renders fully transparent, so
        // the overlay shows nothing until the first message arrives — never
        // a "Waiting for speech…" box at startup or before anything is
        // enabled. (A 1x1 image would divide by zero in Form1's scaler, so
        // this keeps the normal canvas size, just blank.)
        if (lines.Count == 0)
        {
            int blankWidth = shrinkToContent ? 240 : maxWidthPx;
            var blankInfo = new SKImageInfo(blankWidth, 240, SKColorType.Rgba8888, alphaType);
            var blankBitmap = new SKBitmap(blankInfo);
            using (var blankCanvas = new SKCanvas(blankBitmap))
                blankCanvas.Clear(SKColors.Transparent);
            return blankBitmap;
        }

        float TotalHeight()
        {
            int entryCount = lines.Count(l => l.FirstOfEntry);
            return padding * 2 + lines.Count * lineHeight + Math.Max(0, entryCount - 1) * entryGap;
        }

        while (TotalHeight() > maxCanvasHeight && lines.Count > 1)
        {
            lines.RemoveAt(0);
            if (lines.Count > 0) lines[0].FirstOfEntry = true;
        }

        // FORK: shrink to content (desktop only) — the canvas is only as
        // wide as the longest line plus padding, up to the full width.
        // Long text still wraps at maxTextWidth above, so this never
        // re-wraps, it just trims the empty space on the right.
        int canvasWidth = maxWidthPx;
        if (shrinkToContent)
        {
            float contentWidth = padding * 2f;
            foreach (var line in lines)
            {
                float w = padding * 2f;
                if (line.Ts.Length > 0) w += MeasureWidthWithFallback(line.Ts, fontSize, paint);
                w += MeasureWidthWithFallback(line.Body, fontSize, paint);
                contentWidth = Math.Max(contentWidth, w);
            }
            canvasWidth = Math.Clamp((int)Math.Ceiling(contentWidth), 240, maxWidthPx);
        }

        int canvasHeight = Math.Max(240, (int)Math.Ceiling(TotalHeight()));

        var imageInfo = new SKImageInfo(canvasWidth, canvasHeight, SKColorType.Rgba8888, alphaType);
        var bitmap = new SKBitmap(imageInfo);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);

            using var bgPaint = new SKPaint { Color = new SKColor(0x14, 0x14, 0x14, backgroundAlpha), IsAntialias = true };
            canvas.DrawRoundRect(new SKRoundRect(new SKRect(0, 0, canvasWidth, canvasHeight), 40, 40), bgPaint);

            using var sepPaint = new SKPaint { Color = new SKColor(0x3A, 0x3A, 0x3A), IsAntialias = true, StrokeWidth = 2 };

            using var font = new SKFont(SKTypeface.FromFamilyName("Arial"), fontSize);
            font.GetFontMetrics(out var metrics);
            float ascent = Math.Abs(metrics.Ascent);

            float y = padding + ascent;
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line.FirstOfEntry && i > 0)
                {
                    float sepY = y - ascent - entryGap * 0.5f;
                    canvas.DrawLine(padding, sepY, canvasWidth - padding, sepY, sepPaint);
                }

                float x = padding;
                if (line.Ts.Length > 0)
                {
                    DrawTextLeftWithFallback(canvas, line.Ts, x, y, line.IsLive ? tsPaintLive : tsPaint, fontSize);
                    x += MeasureWidthWithFallback(line.Ts, fontSize, paint);
                }

                using var bodyPaint = new SKPaint { Color = line.IsLive ? line.Color.WithAlpha(153) : line.Color, IsAntialias = true };
                DrawTextLeftWithFallback(canvas, line.Body, x, y, bodyPaint, fontSize);

                y += lineHeight;
                bool entryEnds = i + 1 >= lines.Count || lines[i + 1].FirstOfEntry;
                if (entryEnds && i + 1 < lines.Count) y += entryGap;
            }
        }
        return bitmap;
    }

    // Duplicated from OverlayServer (upstream) so this class stays self-contained.
    private static float MeasureWidthWithFallback(string text, float fontSize, SKPaint paint)
    {
        var fontManager = SKFontManager.Default;
        var style = new SKFontStyle(
            paint.FakeBoldText ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal,
            SKFontStyleWidth.Normal,
            SKFontStyleSlant.Upright);

        float totalWidth = 0f;
        foreach (var c in text)
        {
            var typeface = fontManager.MatchCharacter(null, style, null, c)
                           ?? SKTypeface.FromFamilyName("Arial Unicode MS");

            using var measurePaint = paint.Clone();
            measurePaint.Typeface = typeface;
            measurePaint.TextSize = fontSize;
            measurePaint.TextAlign = SKTextAlign.Left;

            totalWidth += measurePaint.MeasureText(c.ToString());
        }
        return totalWidth;
    }
}
