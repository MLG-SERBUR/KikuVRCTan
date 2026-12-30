// FORK (feed-overlay): feed frame renderer, extracted from OverlayServer
// into a static class so the rendering logic can be tested in isolation
// (tests/FeedTests). DirectWrite text layout + Direct2D drawing into a
// WIC bitmap via Vortice — replaced SkiaSharp + HarfBuzz: DirectWrite
// does shaping, bidi, and font fallback natively, and the only natives
// are Windows system DLLs (dwrite/d2d1/windowscodecs).

using System.Drawing;
using System.IO.Compression;
using System.Numerics;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DirectWrite;
using Vortice.Mathematics;
using Vortice.WIC;
using DXGIFormat = Vortice.DXGI.Format;

namespace KikitanTranslator.Overlay;

/// <summary>
/// FORK: one rendered feed frame — straight (unpremultiplied) RGBA
/// pixels, row-major, Width*4 bytes per row. Replaces the SKBitmap the
/// renderer used to hand around.
/// </summary>
public sealed record FeedFrame(byte[] Pixels, int Width, int Height);

internal static class FeedRenderer
{
    private sealed class FeedLine
    {
        public string Ts = "";
        public string Body = "";
        public (byte R, byte G, byte B) Color;
        public bool FirstOfEntry;
        public bool IsLive;
    }

    // FORK: factories are process-wide and thread-safe (shared DWrite
    // factory, multi-threaded D2D factory); render targets, bitmaps,
    // brushes, and layouts are per-render and disposed.
    private static readonly Lazy<IDWriteFactory> DWriteFactory = new(() =>
        DWrite.DWriteCreateFactory<IDWriteFactory>(Vortice.DirectWrite.FactoryType.Shared));
    private static readonly Lazy<ID2D1Factory1> D2DFactory = new(() =>
        D2D1.D2D1CreateFactory<ID2D1Factory1>(Vortice.Direct2D1.FactoryType.MultiThreaded));
    private static readonly Lazy<IWICImagingFactory> WicFactory = new(() =>
        new IWICImagingFactory());

    // FORK: whole-string DirectWrite measurement (shaping + font
    // fallback included), cached per render — the wrap algorithm
    // measures many overlapping candidates. Replaces the old
    // char-by-char Skia measurement with per-char font matching.
    private sealed class TextMeasurer : IDisposable
    {
        private readonly Dictionary<string, float> _cache = new();

        public IDWriteTextFormat Format { get; }

        public TextMeasurer(float fontSize)
        {
            Format = DWriteFactory.Value.CreateTextFormat(
                "Arial", null, FontWeight.Normal, Vortice.DirectWrite.FontStyle.Normal,
                FontStretch.Normal, fontSize, "en-us");
            // Lines are pre-wrapped by WrapFeedLine; layouts must not
            // wrap again.
            Format.WordWrapping = WordWrapping.NoWrap;
        }

        public float Measure(string text)
        {
            if (text.Length == 0) return 0;
            if (_cache.TryGetValue(text, out var w)) return w;
            using var layout = DWriteFactory.Value.CreateTextLayout(
                text, Format, float.MaxValue, float.MaxValue);
            w = layout.Metrics.WidthIncludingTrailingWhitespace;
            _cache[text] = w;
            return w;
        }

        public void Dispose() => Format.Dispose();
    }

    // FORK: draw one pre-wrapped line with its baseline at baselineY.
    // DirectWrite shapes and bidi-reorders the whole string (Arabic
    // joining included — the old renderer needed HarfBuzz for that).
    // Color font (emoji) when the device context is available.
    private static void DrawText(ID2D1RenderTarget rt, ID2D1DeviceContext? dc,
        TextMeasurer measurer, string text, float x, float baselineY, ID2D1Brush brush)
    {
        using var layout = DWriteFactory.Value.CreateTextLayout(
            text, measurer.Format, float.MaxValue, float.MaxValue);
        var lineMetrics = new LineMetrics[1];
        layout.GetLineMetrics(lineMetrics, out _);
        float baseline = lineMetrics[0].Baseline;
        var origin = new Vector2(x, baselineY - baseline);
        if (dc != null)
            dc.DrawTextLayout(origin, layout, brush, DrawTextOptions.EnableColorFont);
        else
            rt.DrawTextLayout(origin, layout, brush);
    }

    // FORK: Arial ascent in px, for the first line's baseline — same
    // font metric the Skia renderer read via GetFontMetrics.
    private static float ArialAscent(float fontSize)
    {
        try
        {
            using var collection = DWriteFactory.Value.GetSystemFontCollection(false);
            if (!collection.FindFamilyName("Arial", out uint index))
                return fontSize * 0.8f;
            using var family = collection.GetFontFamily(index);
            using var font = family.GetFirstMatchingFont(
                FontWeight.Normal, FontStretch.Normal, Vortice.DirectWrite.FontStyle.Normal);
            using var face = font.CreateFontFace();
            var metrics = face.Metrics;
            return metrics.Ascent * fontSize / metrics.DesignUnitsPerEm;
        }
        catch
        {
            return fontSize * 0.8f;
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
    // The frame's default max canvas width. Display scaling references
    // this (half the screen per MaxCanvasWidth), so the text stays the
    // same on-screen size when the canvas shrinks to content. The
    // per-anchor max width (render.MaxWidthPx) overrides it for
    // wrapping/canvas sizing.
    internal const int MaxCanvasWidth = 2000;


    private static (byte,byte,byte) ParseHex(string s)
    {
        s = s.Trim().TrimStart('#');
        return s.Length == 6 && uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var v)
            ? ((byte)(v >> 16), (byte)(v >> 8), (byte)v) : ((byte)0xFF, (byte)0xA7, (byte)0x26);
    }

    /// <summary>
    /// FORK: renders one anchor's frame — font/max-entries/show-original
    /// come from that anchor's settings, timestamps stay shared.
    /// shrinkToContent is desktop-only: the canvas is only as wide as the
    /// longest line (plus padding), so short text doesn't leave a wide
    /// empty window. VR anchors keep the full width — their overlay width
    /// is fixed in meters and the height follows the texture aspect ratio,
    /// so a narrower texture would make the text bigger in VR.
    /// backgroundAlpha is the background round-rect's opacity (0-255).
    /// The desktop frame uses a translucent one (120) so the overlay is
    /// see-through — the layered window blends it per-pixel — while the
    /// text stays opaque and readable. VR keeps the near-opaque 235.
    /// </summary>
    internal static FeedFrame DrawFeedToFrame(FeedPipeState state, FeedPipeAnchorConfig render, bool shrinkToContent = false, byte backgroundAlpha = 235, byte textAlpha = 255, float cornerRadius = 40, float scale = 1, bool ccStyle = false)
    {
        // scale < 1 renders directly at display size (desktop):
        // DirectWrite AA at final size beats rendering large then
        // bilinear-downscaling, which broke up glyph edges.
        float padding = 32 * scale;
        // CC style (desktop only): each line gets its own tight
        // background box hugging its text, left-aligned stack, no
        // panel filling the space beside short lines.
        float ccPadX = 16 * scale;

        float fontSize = Math.Max(1, render.FontSize * scale);
        float lineHeight = fontSize * 1.42f;
        float entryGap = fontSize * 0.5f;
        // FORK: the text wraps at this anchor's max width (px).
        int maxWidthPx = Math.Max(1, (int)Math.Round(Math.Clamp(render.MaxWidthPx, 400, 4000) * scale));
        float maxTextWidth = maxWidthPx - padding * 2f;

        using var measurer = new TextMeasurer(fontSize);

        var lines = new List<FeedLine>();
        // Roll-up captions: paint-on live line at bottom, fixed
        // max lines, older lines scroll out. Entries only source.
        var entries = state.Entries;
        foreach (var e in entries)
        {
            var ts = (state.Config.ShowTimestamps ? $"[{e.Timestamp:HH:mm:ss}] " : "")
                + (e.Source.Length > 0 ? $"[{e.Source}] " : "");
            (byte, byte, byte) color = e.Source.Length > 0 ? ParseHex(state.Config.SecondSourceColor) : e.FromDesktop ? ((byte)0xFF, (byte)0xFF, (byte)0xFF) : ((byte)0x9E, (byte)0xCB, (byte)0xFF);
            // FORK: transcription and translation on separate lines.
            // Live entries may have a translation when an interim provider
            // is selected. Show the original when this anchor requests it,
            // or when there is no translation to show instead (finalized
            // transcription-only entries; live ones too in that mode,
            // where the transcription is the content). Entries translated
            // before switching to transcription-only keep honoring the
            // anchor switch — the mode flag alone must not resurrect
            // their originals.
            bool showOrig = render.ShowOriginal || e.Source.Length > 0
                || (e.Translation.Length == 0 && (!e.IsLive || state.Config.TranscriptionOnly));

            var orig = e.Original; var trans = e.Translation;
            if (e.IsLive && state.Config.InterimEllipsis)
            { if (trans.Trim().Length > 0) trans += " \u2026"; else orig += " \u2026"; }
            bool firstLine = true;
            if (showOrig && orig.Trim().Length > 0)
            {
                foreach (var (lts, lbody) in WrapFeedLine(ts, orig, maxTextWidth, measurer))
                {
                    lines.Add(new FeedLine { Ts = lts, Body = lbody, Color = color, FirstOfEntry = firstLine, IsLive = e.IsLive });
                    firstLine = false;
                }
            }
            if (trans.Trim().Length > 0)
            {
                var tts = firstLine ? ts : "";
                foreach (var (lts, lbody) in WrapFeedLine(tts, trans, maxTextWidth, measurer))
                {
                    lines.Add(new FeedLine { Ts = lts, Body = lbody, Color = color, FirstOfEntry = firstLine, IsLive = e.IsLive });
                    firstLine = false;
                }
            }
        }

        if (lines.Count > Math.Max(1, render.MaxEntries))
            lines.RemoveRange(0, lines.Count - Math.Max(1, render.MaxEntries));

        // FORK: no placeholder. An empty feed renders fully transparent, so
        // the overlay shows nothing until the first message arrives — never
        // a "Waiting for speech…" box at startup or before anything is
        // enabled. (This keeps the normal canvas size, just blank.)
        if (lines.Count == 0)
        {
            int blankWidth = shrinkToContent ? (int)(240 * scale) : maxWidthPx;
            int blankHeight = Math.Max(1, (int)(240 * scale));
            return new FeedFrame(new byte[blankWidth * blankHeight * 4], blankWidth, blankHeight);
        }

        float TotalHeight()
        {
            if (ccStyle)
            {
                int gaps = lines.Skip(1).Count(l => l.FirstOfEntry);
                return lines.Count * lineHeight + gaps * entryGap;
            }
            int entryCount = lines.Count(l => l.FirstOfEntry);
            return padding * 2 + lines.Count * lineHeight + Math.Max(0, entryCount - 1) * entryGap;
        }


        // FORK: shrink to content (desktop only) — the canvas is only as
        // wide as the longest line plus padding, up to the full width.
        // Long text still wraps at maxTextWidth above, so this never
        // re-wraps, it just trims the empty space on the right.
        int canvasWidth = maxWidthPx;
        if (shrinkToContent || ccStyle)
        {
            float padX = ccStyle ? ccPadX : padding;
            float contentWidth = padX * 2f;
            foreach (var line in lines)
            {
                float w = padX * 2f;
                if (line.Ts.Length > 0) w += measurer.Measure(line.Ts);
                w += measurer.Measure(line.Body);
                contentWidth = Math.Max(contentWidth, w);
            }
            canvasWidth = Math.Clamp((int)Math.Ceiling(contentWidth),
                ccStyle ? 1 : (int)(240 * scale), maxWidthPx);
        }

        // FORK: no height cap — frame height follows the user's font
        // size, max entries, and wrapped line count. A render failure
        // at absurd sizes is caught by the feed loop, not pre-clamped.
        int canvasHeight = ccStyle
            ? Math.Max(1, (int)Math.Ceiling(TotalHeight()))
            : Math.Max((int)(240 * scale), (int)Math.Ceiling(TotalHeight()));

        using var wicBitmap = WicFactory.Value.CreateBitmap(
            (uint)canvasWidth, (uint)canvasHeight,
            Vortice.WIC.PixelFormat.Format32bppPBGRA, BitmapCreateCacheOption.CacheOnLoad);
        var rtProps = new RenderTargetProperties(
            RenderTargetType.Default,
            new Vortice.DCommon.PixelFormat(DXGIFormat.B8G8R8A8_UNorm, AlphaMode.Premultiplied),
            96, 96, RenderTargetUsage.None, FeatureLevel.Default);
        using var rt = D2DFactory.Value.CreateWicBitmapRenderTarget(wicBitmap, rtProps);
        // Grayscale AA like the Skia renderer — ClearType fringes on a
        // transparent background.
        rt.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Grayscale;
        // Color-font (emoji) drawing needs the device context; the WIC
        // render target supports it on Windows 8+. Fall back to plain
        // DrawTextLayout (monochrome glyphs) if unavailable.
        ID2D1DeviceContext? dc = null;
        try { dc = rt.QueryInterface<ID2D1DeviceContext>(); }
        catch { /* plain path */ }

        var brushes = new Dictionary<(byte, byte, byte, byte), ID2D1SolidColorBrush>();
        ID2D1SolidColorBrush Brush(byte r, byte g, byte b, byte a)
        {
            if (!brushes.TryGetValue((r, g, b, a), out var brush))
            {
                brush = rt.CreateSolidColorBrush(new Color4(r / 255f, g / 255f, b / 255f, a / 255f));
                brushes[(r, g, b, a)] = brush;
            }
            return brush;
        }

        try
        {
            rt.BeginDraw();
            rt.Clear(new Color4(0, 0, 0, 0));
            if (!ccStyle)
                rt.FillRoundedRectangle(
                    new RoundedRectangle(new RectangleF(0, 0, canvasWidth, canvasHeight), cornerRadius, cornerRadius),
                    Brush(0x14, 0x14, 0x14, backgroundAlpha));

            float ascent = ArialAscent(fontSize);
            float y = padding + ascent;
            float boxTop = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line.FirstOfEntry && i > 0)
                {
                    if (ccStyle) boxTop += entryGap;
                    else
                    {
                        float sepY = y - ascent - entryGap * 0.5f;
                        rt.DrawLine(new Vector2(padding, sepY),
                            new Vector2(canvasWidth - padding, sepY),
                            Brush(0x3A, 0x3A, 0x3A, textAlpha), 2 * scale); // separator follows brightness
                    }
                }

                float baseline = y;
                float x = padding;
                if (ccStyle)
                {
                    float lineWidth = ccPadX * 2f
                        + (line.Ts.Length > 0 ? measurer.Measure(line.Ts) : 0)
                        + measurer.Measure(line.Body);
                    float radius = Math.Min(cornerRadius, lineHeight / 2f);
                    rt.FillRoundedRectangle(
                        new RoundedRectangle(new RectangleF(0, boxTop, lineWidth, lineHeight), radius, radius),
                        Brush(0x14, 0x14, 0x14, backgroundAlpha));
                    baseline = boxTop + ascent + (lineHeight - fontSize * 1.12f) / 2f;
                    x = ccPadX;
                }
                if (line.Ts.Length > 0)
                {
                    // FORK: live (interim) entries render dimmed (60%
                    // opacity, like the host feed's live entry) so they
                    // read as provisional.
                    DrawText(rt, dc, measurer, line.Ts, x, baseline,
                        Brush(0x99, 0x99, 0x99, line.IsLive && !state.Config.InterimEllipsis ? (byte)(textAlpha * 153 / 255) : textAlpha));
                    x += measurer.Measure(line.Ts);
                }

                DrawText(rt, dc, measurer, line.Body, x, baseline,
                    Brush(line.Color.R, line.Color.G, line.Color.B,
                        line.IsLive && !state.Config.InterimEllipsis ? (byte)(textAlpha * 153 / 255) : textAlpha));

                if (ccStyle) boxTop += lineHeight;
                else
                {
                    y += lineHeight;
                    bool entryEnds = i + 1 >= lines.Count || lines[i + 1].FirstOfEntry;
                    if (entryEnds && i + 1 < lines.Count) y += entryGap;
                }
            }
            rt.EndDraw();
        }
        finally
        {
            foreach (var brush in brushes.Values) brush.Dispose();
            dc?.Dispose();
        }

        // Read back premultiplied BGRA, convert to straight RGBA.
        var pixels = new byte[canvasWidth * canvasHeight * 4];
        using var bmpLock = wicBitmap.Lock(BitmapLockFlags.Read);
        int stride = (int)bmpLock.Stride;
        var src = bmpLock.GetDataPointer();
        var row = new byte[canvasWidth * 4];
        for (int yy = 0; yy < canvasHeight; yy++)
        {
            src.Slice(yy * stride, row.Length).CopyTo(row);
            int dst = yy * canvasWidth * 4;
            for (int xx = 0; xx < canvasWidth; xx++)
            {
                int s = xx * 4, d = dst + xx * 4;
                byte b = row[s], g = row[s + 1], r = row[s + 2], a = row[s + 3];
                if (a == 0) continue;
                if (a == 255)
                {
                    pixels[d] = r; pixels[d + 1] = g; pixels[d + 2] = b; pixels[d + 3] = 255;
                }
                else
                {
                    pixels[d] = (byte)Math.Min(255, (r * 255 + a / 2) / a);
                    pixels[d + 1] = (byte)Math.Min(255, (g * 255 + a / 2) / a);
                    pixels[d + 2] = (byte)Math.Min(255, (b * 255 + a / 2) / a);
                    pixels[d + 3] = a;
                }
            }
        }
        return new FeedFrame(pixels, canvasWidth, canvasHeight);
    }

    /// <summary>
    /// FORK: encode a frame as PNG (straight RGBA, zlib IDAT). Used by
    /// the VR file fallback and test render outputs — the desktop path
    /// and GPU texture consume pixels directly. Hand-rolled so the
    /// renderer needs no image library.
    /// </summary>
    internal static byte[] EncodePng(FeedFrame frame)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });

        var ihdr = new byte[13];
        WriteBE32(ihdr, 0, frame.Width);
        WriteBE32(ihdr, 4, frame.Height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // color type RGBA
        WriteChunk(ms, "IHDR", ihdr);

        using (var idat = new MemoryStream())
        {
            using (var zlib = new ZLibStream(idat, CompressionLevel.Fastest, leaveOpen: true))
            {
                int rowBytes = frame.Width * 4;
                for (int y = 0; y < frame.Height; y++)
                {
                    zlib.WriteByte(0); // filter: none
                    zlib.Write(frame.Pixels, y * rowBytes, rowBytes);
                }
            }
            WriteChunk(ms, "IDAT", idat.ToArray());
        }

        WriteChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    private static void WriteBE32(byte[] buf, int offset, int value)
    {
        buf[offset] = (byte)(value >> 24);
        buf[offset + 1] = (byte)(value >> 16);
        buf[offset + 2] = (byte)(value >> 8);
        buf[offset + 3] = (byte)value;
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var header = new byte[8];
        WriteBE32(header, 0, data.Length);
        for (int i = 0; i < 4; i++) header[4 + i] = (byte)type[i];
        stream.Write(header);
        stream.Write(data);
        var crc = new byte[4];
        WriteBE32(crc, 0, (int)Crc32(header.AsSpan(4), data));
        stream.Write(crc);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32(ReadOnlySpan<byte> type, byte[] data)
    {
        uint c = 0xFFFFFFFFu;
        foreach (var b in type) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        foreach (var b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}
