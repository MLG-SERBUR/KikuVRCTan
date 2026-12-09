// FORK (feed-overlay): Linux-runnable verification. Exercises the real
// FeedPipeWriter -> FeedPipeReader round-trip and renders real feed frames
// with FeedRenderer.DrawFeedOnCanvas for visual inspection.

using KikitanTranslator.Overlay;
using KikitanTranslator.Uno;

var failures = new List<string>();
void Check(bool cond, string name)
{
    Console.WriteLine((cond ? "PASS " : "FAIL ") + name);
    if (!cond) failures.Add(name);
}

// ---------- 1. MMF pipe round-trip (Windows-only; named maps unsupported on Linux) ----------
try
{
    using var writer = new FeedPipeWriter();
    using var reader = new FeedPipeReader();

    var entries = new[]
    {
        new FeedEntry { Timestamp = new DateTime(2026, 10, 10, 12, 0, 1), FromDesktop = false, Original = "Hello everyone", Translation = "みなさんこんにちは" },
        new FeedEntry { Timestamp = new DateTime(2026, 10, 10, 12, 0, 5), FromDesktop = true, Original = "こんにちは", Translation = "Hello" },
        new FeedEntry { Timestamp = new DateTime(2026, 10, 10, 12, 0, 9), FromDesktop = false, Original = "How is the quest performance today", Translation = "" },
    };
    var config = new FeedPipeConfigDto { LeftEnabled = true, ShowTimestamps = true, DesktopOverlay = true, Hmd = new FeedPipeAnchorConfigDto { FontSize = 64, MaxEntries = 6, WidthCm = 90, Opacity = 85 } };

    writer.Write(entries, config);
    var s1 = reader.Read();
    Check(s1 != null, "pipe: first read returns state");
    Check(s1?.Entries.Count == 3, "pipe: 3 entries round-trip");
    Check(s1?.Entries[0].Original == "Hello everyone" && s1?.Entries[0].Translation == "みなさんこんにちは", "pipe: CJK content intact");
    Check(s1?.Entries[1].FromDesktop == true, "pipe: direction flag intact");
    Check(s1?.Config.LeftEnabled == true && s1?.Config.Hmd.WidthCm == 90 && s1?.Config.DesktopOverlay == true, "pipe: config intact");

    var s2 = reader.Read();
    Check(s2 == null, "pipe: no-change read returns null");

    config.Hmd.Opacity = 50;
    writer.Write(entries, config);
    var s3 = reader.Read();
    Check(s3 != null && s3.Config.Hmd.Opacity == 50 && s3.Counter > s1!.Counter, "pipe: update detected via counter");
}
catch (PlatformNotSupportedException)
{
    Console.WriteLine("SKIP pipe tests: named memory maps are Windows-only");
}

// ---------- 1b. JSON wire-format contract (no MMF needed) ----------
{
    var dto = new FeedPipeStateDto
    {
        Counter = 42,
        Config = new FeedPipeConfigDto { LeftEnabled = true, ShowTimestamps = true, DesktopOverlay = true, Hmd = new FeedPipeAnchorConfigDto { FontSize = 64, MaxEntries = 6, WidthCm = 90, Opacity = 85 }, Left = new FeedPipeAnchorConfigDto { DisplayDurationSec = 10, FadeoutDurationSec = 3, ShowOriginal = false }, PosXLeft = 0.1, PosYLeft = -0.2, PosZLeft = 0.3 },
        Entries = [new FeedPipeEntryDto { Timestamp = new DateTime(2026, 10, 10, 12, 0, 1), FromDesktop = true, Original = "orig", Translation = "trans" }],
    };
    // Mirror FeedPipeWriter.Write's serialization:
    var json = Newtonsoft.Json.JsonConvert.SerializeObject(dto);
    var back = Newtonsoft.Json.JsonConvert.DeserializeObject<FeedPipeState>(json);
    Check(back != null && back.Counter == 42, "wire: counter survives");
    Check(back?.Entries.Count == 1 && back.Entries[0].Original == "orig" && back.Entries[0].FromDesktop, "wire: entry survives");
    Check(back?.Config.LeftEnabled == true && back.Config.Left.ShowOriginal == false && back.Config.Left.DisplayDurationSec == 10
        && Math.Abs(back.Config.PosYLeft - (-0.2)) < 1e-9, "wire: config survives");
    // FORK: live (interim) flag survives the wire.
    var liveDto = new FeedPipeStateDto
    {
        Counter = 43,
        Config = new FeedPipeConfigDto { ShowTimestamps = true, DesktopOverlay = true },
        Entries = [new FeedPipeEntryDto { Timestamp = new DateTime(2026, 10, 10, 12, 0, 2), FromDesktop = true, Original = "live interim", Translation = "", IsLive = true }],
    };
    var liveBack = Newtonsoft.Json.JsonConvert.DeserializeObject<FeedPipeState>(Newtonsoft.Json.JsonConvert.SerializeObject(liveDto));
    Check(liveBack?.Entries.Count == 1 && liveBack.Entries[0].IsLive && liveBack.Entries[0].Original == "live interim", "wire: live flag survives");
}

// ---------- 2. Renderer scenarios ----------
Directory.CreateDirectory("test-output");

byte[] Render(string name, FeedPipeState state, int minBytes = 1000)
{
    var png = FeedRenderer.DrawFeedOnCanvas(state, state.Config.Desktop);
    File.WriteAllBytes(Path.Combine("test-output", name + ".png"), png);
    using var ms = new MemoryStream(png);
    using var bmp = SkiaSharp.SKBitmap.Decode(ms);
    Console.WriteLine($"RENDER {name}: {bmp.Width}x{bmp.Height} ({png.Length} bytes)");
    Check(png.Length > minBytes, $"render {name}: non-trivial output");
    return png;
}

var baseConfig = new FeedPipeConfig { ShowTimestamps = true, DesktopOverlay = true, Desktop = new FeedPipeAnchorConfig { FontSize = 64, MaxEntries = 6, Opacity = 85, WidthCm = 90 } };

var emptyPng = Render("empty", new FeedPipeState { Counter = 1, Config = baseConfig, Entries = [] }, minBytes: 0);
// FORK: an empty feed renders fully transparent — no placeholder box.
{
    using var ms = new MemoryStream(emptyPng);
    using var bmp = SkiaSharp.SKBitmap.Decode(ms);
    bool transparent = true;
    for (int x = 0; x < bmp.Width && transparent; x += 137)
        for (int y = 0; y < bmp.Height && transparent; y += 53)
            if (bmp.GetPixel(x, y).Alpha != 0) transparent = false;
    Check(transparent, "render empty: fully transparent, no placeholder");
}

Render("mixed", new FeedPipeState
{
    Counter = 2,
    Config = baseConfig,
    Entries =
    [
        new() { Timestamp = new DateTime(2026, 10, 10, 12, 0, 1), FromDesktop = false, Original = "Hello everyone, how are you doing today?", Translation = "みなさんこんにちは、今日はお元気ですか？" },
        new() { Timestamp = new DateTime(2026, 10, 10, 12, 0, 20), FromDesktop = true, Original = "元気ですよ！クエストのパフォーマンスはどう？", Translation = "I'm good! How is the quest performance?" },
    ],
});

Render("long", new FeedPipeState
{
    Counter = 3,
    Config = baseConfig,
    Entries =
    [
        new() { Timestamp = new DateTime(2026, 10, 10, 12, 1, 0), FromDesktop = false, Original = "This is a deliberately very long English sentence designed to exercise the word-wrapping logic across multiple visual lines in the overlay renderer", Translation = "これはオーバーレイの折り返し処理をテストするための意図的に長い日本語の文章です複数行にわたって正しく表示されるか確認します" },
        new() { Timestamp = new DateTime(2026, 10, 10, 12, 1, 30), FromDesktop = true, Original = "短い", Translation = "short" },
    ],
});

Render("overflow", new FeedPipeState
{
    Counter = 4,
    Config = baseConfig,
    Entries = Enumerable.Range(1, 10).Select(i => new FeedPipeEntry
    {
        Timestamp = new DateTime(2026, 10, 10, 12, 2, i),
        FromDesktop = i % 2 == 0,
        Original = $"Message number {i} from the {(i % 2 == 0 ? "desktop" : "microphone")} pipeline",
        Translation = $"メッセージ {i}",
    }).ToList(),
});

Render("stt-only", new FeedPipeState
{
    Counter = 5,
    Config = baseConfig,
    Entries =
    [
        new() { Timestamp = new DateTime(2026, 10, 10, 12, 3, 0), FromDesktop = false, Original = "Transcription only mode, no translation available", Translation = "" },
    ],
});

// FORK: live (interim) entry renders dimmed after a finalized one.
// Visual check: live.png should show the finalized line full-opacity
// and the interim line dimmed below it.
Render("live", new FeedPipeState
{
    Counter = 10,
    Config = baseConfig,
    Entries =
    [
        new() { Timestamp = new DateTime(2026, 10, 10, 12, 6, 0), FromDesktop = true, Original = "Finalized message", Translation = "確定したメッセージ" },
        new() { Timestamp = new DateTime(2026, 10, 10, 12, 6, 5), FromDesktop = true, Original = "live interim transcription", Translation = "", IsLive = true },
    ],
});

// FORK: in transcription-only mode the live entry shows regardless of
// the show-original switch — the transcription is the content, there is
// no translation. With ShowOriginal=false and TranscriptionOnly=true,
// the frame is taller than a single-entry frame (live entry renders).
{
    var sttConfig = new FeedPipeConfig { ShowTimestamps = true, DesktopOverlay = true, TranscriptionOnly = true, Desktop = new FeedPipeAnchorConfig { FontSize = 64, MaxEntries = 6, Opacity = 85, WidthCm = 90, ShowOriginal = false } };
    var png = FeedRenderer.DrawFeedOnCanvas(new FeedPipeState
    {
        Counter = 12,
        Config = sttConfig,
        Entries =
        [
            new() { Timestamp = new DateTime(2026, 10, 10, 12, 8, 0), FromDesktop = true, Original = "Finalized transcription", Translation = "" },
            new() { Timestamp = new DateTime(2026, 10, 10, 12, 8, 5), FromDesktop = true, Original = "live interim transcription", Translation = "", IsLive = true },
        ],
    }, sttConfig.Desktop);
    File.WriteAllBytes(Path.Combine("test-output", "live-stt-only.png"), png);
    using var ms = new MemoryStream(png);
    using var bmp = SkiaSharp.SKBitmap.Decode(ms);
    // Two single-line entries render taller than the 240px minimum for
    // one. If the live entry were hidden (show-original off), only the
    // finalized entry would show (240px).
    Check(bmp.Height > 240, $"render live transcription-only: height {bmp.Height} (live shows despite show-original off)");
}

// FORK: the live entry does not count against max-entries — with
// MaxEntries=1 and two finalized entries plus a live one, the frame
// still shows the newest finalized entry AND the live entry (two
// entries, taller than a single-entry frame).
{
    var oneConfig = new FeedPipeConfig { ShowTimestamps = true, DesktopOverlay = true, Desktop = new FeedPipeAnchorConfig { FontSize = 64, MaxEntries = 1, Opacity = 85, WidthCm = 90 } };
    var png = FeedRenderer.DrawFeedOnCanvas(new FeedPipeState
    {
        Counter = 11,
        Config = oneConfig,
        Entries =
        [
            new() { Timestamp = new DateTime(2026, 10, 10, 12, 7, 0), FromDesktop = true, Original = "older finalized", Translation = "" },
            new() { Timestamp = new DateTime(2026, 10, 10, 12, 7, 5), FromDesktop = true, Original = "newer finalized", Translation = "" },
            new() { Timestamp = new DateTime(2026, 10, 10, 12, 7, 10), FromDesktop = true, Original = "live interim", Translation = "", IsLive = true },
        ],
    }, oneConfig.Desktop);
    File.WriteAllBytes(Path.Combine("test-output", "live-maxentries.png"), png);
    using var ms = new MemoryStream(png);
    using var bmp = SkiaSharp.SKBitmap.Decode(ms);
    // One single-line entry renders at the 240px minimum; two entries
    // are 278px. If the live entry counted, only it would show (240px).
    Check(bmp.Height > 240, $"render live max-entries: height {bmp.Height} (live extra, newest finalized kept)");
}

Render("no-timestamps", new FeedPipeState
{
    Counter = 6,
    Config = new FeedPipeConfig { RightEnabled = true, ShowTimestamps = false, DesktopOverlay = true, Desktop = new FeedPipeAnchorConfig { FontSize = 96, MaxEntries = 4, Opacity = 100, WidthCm = 70 } },
    Entries =
    [
        new() { Timestamp = new DateTime(2026, 10, 10, 12, 4, 0), FromDesktop = true, Original = "Bigger font test", Translation = "大きいフォントのテスト" },
    ],
});

// FORK: shrink-to-content (desktop only) — a short frame is narrower
// than the full 2000 canvas; a long one still caps at 2000. Without
// the flag (VR anchors) the width stays 2000.
{
    byte[] ShrinkPng(string name, FeedPipeState state)
    {
        var png = FeedRenderer.DrawFeedOnCanvas(state, state.Config.Desktop, shrinkToContent: true);
        File.WriteAllBytes(Path.Combine("test-output", name + ".png"), png);
        return png;
    }
    using var ms = new MemoryStream(ShrinkPng("shrink-short", new FeedPipeState
    {
        Counter = 7, Config = baseConfig,
        Entries = [new() { Timestamp = new DateTime(2026, 10, 10, 12, 5, 0), FromDesktop = true, Original = "短い", Translation = "short" }],
    }));
    using var bmp = SkiaSharp.SKBitmap.Decode(ms);
    Check(bmp.Width < 2000 && bmp.Width >= 240, $"render shrink short: width {bmp.Width} (narrower than 2000, >= min 240)");
    using var ms2 = new MemoryStream(ShrinkPng("shrink-long", new FeedPipeState
    {
        Counter = 8, Config = baseConfig,
        Entries = [new() { Timestamp = new DateTime(2026, 10, 10, 12, 5, 30), FromDesktop = true, Original = "This is a deliberately very long English sentence designed to exercise the word-wrapping logic across multiple visual lines in the overlay renderer", Translation = "これはオーバーレイの折り返し処理をテストするための意図的に長い日本語の文章です複数行にわたって正しく表示されるか確認します" }],
    }));
    using var bmp2 = SkiaSharp.SKBitmap.Decode(ms2);
    // (Long lines wrap to the max width, so the longest line is just
    // under it — the frame is essentially full width, not shrunk.)
    Check(bmp2.Width >= 1800, $"render shrink long: width {bmp2.Width} (essentially full width, not shrunk)");
    using var ms3 = new MemoryStream(ShrinkPng("shrink-empty", new FeedPipeState { Counter = 9, Config = baseConfig, Entries = [] }));
    using var bmp3 = SkiaSharp.SKBitmap.Decode(ms3);
    Check(bmp3.Width == 240, $"render shrink empty: width {bmp3.Width} (min width, still transparent)");
}

Console.WriteLine(failures.Count == 0 ? "ALL PASS" : $"{failures.Count} FAILURES");
return failures.Count;
