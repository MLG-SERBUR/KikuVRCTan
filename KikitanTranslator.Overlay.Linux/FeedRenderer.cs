// FORK (linux): SkiaSharp + HarfBuzz port of the Windows overlay's
// FeedRenderer (DirectWrite/Direct2D there). Same layout algorithm,
// geometry, colors, and alphas; text is shaped with HarfBuzz (Arabic
// joining, bidi) and measured/drawn in fallback-font runs, like the
// renderer this fork had before DirectWrite replaced Skia on Windows.

using SkiaSharp;
using SkiaSharp.HarfBuzz;

namespace KikitanTranslator.Overlay;

/// <summary>
/// FORK: one rendered feed frame — straight (unpremultiplied) RGBA
/// pixels, row-major, Width*4 bytes per row. Same shape as Windows.
/// </summary>
public sealed record FeedFrame(byte[] Pixels, int Width, int Height);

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

    // FORK: text measurement/drawing in runs of one fallback typeface.
    // Whole-string shaping per run (HarfBuzz) instead of the old
    // char-by-char advances, cached per render — the wrap algorithm
    // measures many overlapping candidates.
    private sealed class TextMeasurer : IDisposable
    {
        private readonly float _fontSize;
        private readonly Dictionary<string, float> _cache = new();
        private readonly Dictionary<int, SKTypeface> _typefaces = new();
        private readonly Dictionary<SKTypeface, SKShaper> _shapers = new();
        private readonly SKPaint _paint = new() { IsAntialias = true };

        public TextMeasurer(float fontSize) => _fontSize = fontSize;

        private SKTypeface TypefaceFor(int codepoint)
        {
            if (_typefaces.TryGetValue(codepoint, out var tf)) return tf;
            var style = new SKFontStyle(SKFontStyleWeight.Normal,
                SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
            // Arial on Windows; fontconfig substitutes Liberation Sans
            // (metric-compatible) on Arch. MatchCharacter covers
            // CJK/Arabic/emoji via installed fallback fonts.
            tf = SKFontManager.Default.MatchCharacter("Arial", style, null, codepoint)
                 ?? SKTypeface.FromFamilyName("Arial")
                 ?? SKTypeface.Default;
            _typefaces[codepoint] = tf;
            return tf;
        }

        private SKShaper ShaperFor(SKTypeface tf)
        {
            if (!_shapers.TryGetValue(tf, out var shaper))
                _shapers[tf] = shaper = new SKShaper(tf);
            return shaper;
        }

        // Runs of consecutive codepoints sharing a fallback typeface.
        private IEnumerable<(SKTypeface Typeface, string Text)> Runs(string text)
        {
            int start = 0;
            SKTypeface? current = null;
            for (int i = 0; i < text.Length;)
            {
                int cp = char.ConvertToUtf32(text, i);
                int len = cp > 0xFFFF ? 2 : 1;
                var tf = TypefaceFor(cp);
                if (current != null && tf != current)
                {
                    yield return (current, text[start..i]);
                    start = i;
                }
                current = tf;
                i += len;
            }
            if (current != null && start < text.Length)
                yield return (current, text[start..]);
        }

        public float Measure(string text)
        {
            if (text.Length == 0) return 0;
            if (_cache.TryGetValue(text, out var w)) return w;
            w = 0;
            using var font = new SKFont { Size = _fontSize };
            foreach (var (tf, run) in Runs(text))
            {
                font.Typeface = tf;
                w += ShaperFor(tf).Shape(run, font).Width;
            }
            _cache[text] = w;
            return w;
        }

        public void Draw(SKCanvas canvas, string text, float x, float baselineY, SKColor color)
        {
            _paint.Color = color;
            using var font = new SKFont { Size = _fontSize };
            float cursor = x;
            foreach (var (tf, run) in Runs(text))
            {
                font.Typeface = tf;
                var shaper = ShaperFor(tf);
                canvas.DrawShapedText(shaper, run, cursor, baselineY, SKTextAlign.Left, font, _paint);
                cursor += shaper.Shape(run, font).Width;
            }
        }

        public float Ascent
        {
            get
            {
                using var font = new SKFont(TypefaceFor('A'), _fontSize);
                font.GetFontMetrics(out var metrics);
                return Math.Abs(metrics.Ascent);
            }
        }

        public void Dispose()
        {
            foreach (var shaper in _shapers.Values) shaper.Dispose();
            _paint.Dispose();
        }
    }

    private static List<(string ts, string body)> WrapFeedLine(string ts, string body, float maxWidth, TextMeasurer measurer)
    {
        var lines = new List<(string ts, string body)>();
        bool charWrap = !body.Contains(' ');
        string sep = charWrap ? "" : " ";
        var words = charWrap ? body.Select(c => c.ToString()).ToArray() : body.Split(' ');

        var current = "";
        bool first = true;

        float TsWidth(string t) => t.Length > 0 ? measurer.Measure(t) : 0;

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

            if (measurer.Measure(candidate) <= avail)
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
            while (measurer.Measure(candidate) > avail && candidate.Length > 1)
            {
                int lo = 1, hi = candidate.Length;
                while (lo < hi)
                {
                    int mid = (lo + hi + 1) / 2;
                    if (measurer.Measure(candidate[..mid]) <= avail) lo = mid;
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

    // FORK: the frame's default max canvas width. The desktop window
    // scales from this (half the screen per MaxCanvasWidth), so the
    // text stays the same on-screen size when the canvas shrinks to
    // content. Same constant as Windows.
    internal const int MaxCanvasWidth = 2000;

    /// <summary>
    /// FORK: renders one anchor's frame — same contract as Windows:
    /// shrinkToContent trims canvas width to the longest line,
    /// backgroundAlpha is the background round-rect's opacity
    /// (desktop 120 translucent, VR 235 near-opaque).
    /// </summary>
    internal static FeedFrame DrawFeedToFrame(FeedPipeState state, FeedPipeAnchorConfig render, bool shrinkToContent = false, byte backgroundAlpha = 235)
    {
        const int padding = 32;

        float fontSize = Math.Max(1, render.FontSize);
        float lineHeight = fontSize * 1.42f;
        float entryGap = fontSize * 0.5f;
        int maxWidthPx = Math.Clamp(render.MaxWidthPx, 400, 4000);
        float maxTextWidth = maxWidthPx - padding * 2f;

        using var measurer = new TextMeasurer(fontSize);

        var lines = new List<FeedLine>();
        var live = state.Entries.LastOrDefault(e => e.IsLive);
        var entries = state.Entries.Where(e => !e.IsLive).TakeLast(Math.Max(1, render.MaxEntries)).ToList();
        if (live != null) entries.Add(live);
        foreach (var e in entries)
        {
            var ts = state.Config.ShowTimestamps ? $"[{e.Timestamp:HH:mm:ss}] " : "";
            var color = e.FromDesktop ? new SKColor(0x9E, 0xCB, 0xFF) : SKColors.White;
            bool showOrig = render.ShowOriginal
                || (e.Translation.Length == 0 && (!e.IsLive || state.Config.TranscriptionOnly));

            bool firstLine = true;
            if (showOrig && e.Original.Trim().Length > 0)
            {
                foreach (var (lts, lbody) in WrapFeedLine(ts, e.Original, maxTextWidth, measurer))
                {
                    lines.Add(new FeedLine { Ts = lts, Body = lbody, Color = color, FirstOfEntry = firstLine, IsLive = e.IsLive });
                    firstLine = false;
                }
            }
            if (e.Translation.Trim().Length > 0)
            {
                var tts = firstLine ? ts : "";
                foreach (var (lts, lbody) in WrapFeedLine(tts, e.Translation, maxTextWidth, measurer))
                {
                    lines.Add(new FeedLine { Ts = lts, Body = lbody, Color = color, FirstOfEntry = firstLine, IsLive = e.IsLive });
                    firstLine = false;
                }
            }
        }

        // FORK: no placeholder. An empty feed renders fully transparent.
        if (lines.Count == 0)
        {
            int blankWidth = shrinkToContent ? 240 : maxWidthPx;
            return new FeedFrame(new byte[blankWidth * 240 * 4], blankWidth, 240);
        }

        float TotalHeight()
        {
            int entryCount = lines.Count(l => l.FirstOfEntry);
            return padding * 2 + lines.Count * lineHeight + Math.Max(0, entryCount - 1) * entryGap;
        }

        int canvasWidth = maxWidthPx;
        if (shrinkToContent)
        {
            float contentWidth = padding * 2f;
            foreach (var line in lines)
            {
                float w = padding * 2f;
                if (line.Ts.Length > 0) w += measurer.Measure(line.Ts);
                w += measurer.Measure(line.Body);
                contentWidth = Math.Max(contentWidth, w);
            }
            canvasWidth = Math.Clamp((int)Math.Ceiling(contentWidth), 240, maxWidthPx);
        }

        // FORK: no height cap, like Windows.
        int canvasHeight = Math.Max(240, (int)Math.Ceiling(TotalHeight()));

        var info = new SKImageInfo(canvasWidth, canvasHeight,
            SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bitmap = new SKBitmap(info);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            using var bgPaint = new SKPaint
            {
                Color = new SKColor(0x14, 0x14, 0x14, backgroundAlpha),
                IsAntialias = true,
            };
            canvas.DrawRoundRect(
                new SKRoundRect(new SKRect(0, 0, canvasWidth, canvasHeight), 40, 40), bgPaint);

            using var sepPaint = new SKPaint
            {
                Color = new SKColor(0x3A, 0x3A, 0x3A),
                IsAntialias = true,
                StrokeWidth = 2,
            };

            float ascent = measurer.Ascent;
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
                byte alpha = line.IsLive ? (byte)153 : (byte)255;
                if (line.Ts.Length > 0)
                {
                    measurer.Draw(canvas, line.Ts, x, y, new SKColor(0x99, 0x99, 0x99, alpha));
                    x += measurer.Measure(line.Ts);
                }
                measurer.Draw(canvas, line.Body, x, y, line.Color.WithAlpha(alpha));

                y += lineHeight;
                bool entryEnds = i + 1 >= lines.Count || lines[i + 1].FirstOfEntry;
                if (entryEnds && i + 1 < lines.Count) y += entryGap;
            }
        }

        var pixels = new byte[canvasWidth * canvasHeight * 4];
        System.Runtime.InteropServices.Marshal.Copy(bitmap.GetPixels(), pixels, 0, pixels.Length);
        return new FeedFrame(pixels, canvasWidth, canvasHeight);
    }
}
