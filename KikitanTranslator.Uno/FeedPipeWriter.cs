// FORK (feed-overlay): named-pipe (MMF) writer for the overlay feed.
// A second channel alongside upstream's "kikitan-pipe"; JSON payload so the
// schema can grow without breaking the struct layout. Mirrored by
// FeedPipe.cs in KikitanTranslator.Overlay (keep the JSON shape in sync).
// FORK (linux): named MMFs are Windows-only, so Linux uses a file-backed
// MMF at $XDG_RUNTIME_DIR/kiku-feed.mmf (temp fallback), same format.

using System.IO.MemoryMappedFiles;
using System.Text;
using Newtonsoft.Json;

namespace KikitanTranslator.Uno;

public sealed class FeedPipeEntryDto
{
    [JsonProperty("ts")] public DateTime Timestamp { get; set; }
    [JsonProperty("desktop")] public bool FromDesktop { get; set; }
    [JsonProperty("original")] public string Original { get; set; } = "";
    [JsonProperty("translation")] public string Translation { get; set; } = "";
    // FORK: live (interim) transcription with an optional translation — a
    // provisional entry, rendered dimmed by the overlay like the host feed's
    // live entry. Not counted against max-entries; the writer appends at
    // most one (desktop only).
    [JsonProperty("live")] public bool IsLive { get; set; }
}

// FORK: per-anchor render/display settings (was 7 shared fields).
// The desktop anchor ignores widthCm/opacity/fadeoutDurationSec —
// its window is screen-sized and hides without fading.
public sealed class FeedPipeAnchorConfigDto
{
    [JsonProperty("fontSize")] public int FontSize { get; set; } = 64;
    [JsonProperty("maxEntries")] public int MaxEntries { get; set; } = 6;
    [JsonProperty("widthCm")] public int WidthCm { get; set; } = 90;
    [JsonProperty("opacity")] public int Opacity { get; set; } = 85;
    [JsonProperty("displayDurationSec")] public int DisplayDurationSec { get; set; }
    [JsonProperty("fadeoutDurationSec")] public int FadeoutDurationSec { get; set; } = 2;
    [JsonProperty("showOriginal")] public bool ShowOriginal { get; set; } = true;
    // FORK: max canvas width in px — the width the text wraps at.
    [JsonProperty("maxWidthPx")] public int MaxWidthPx { get; set; } = 2000;
}

public sealed class FeedPipeConfigDto
{
    [JsonProperty("showTimestamps")] public bool ShowTimestamps { get; set; } = true;
    [JsonProperty("desktopOverlay")] public bool DesktopOverlay { get; set; } = true;
    // FORK: transcription-only mode. The live transcription is the
    // content (there is no translation), so it shows on the overlay
    // regardless of the show-original switch.
    [JsonProperty("transcriptionOnly")] public bool TranscriptionOnly { get; set; }
    // FORK: the engine is running. The overlay only shows while this is
    // true — a stopped engine pushes a false frame (on Stop) that hides
    // everything, so a typed message or a settings tweak can't pop the
    // overlay open while stopped.
    [JsonProperty("running")] public bool Running { get; set; } = true;
    // FORK: one VR overlay per anchor, each independently enabled, each
    // with its own position (was a single shared anchor + posX/Y/Z).
    [JsonProperty("hmdEnabled")] public bool HmdEnabled { get; set; } = true;
    [JsonProperty("leftEnabled")] public bool LeftEnabled { get; set; } = false;
    [JsonProperty("rightEnabled")] public bool RightEnabled { get; set; } = false;
    [JsonProperty("desktop")] public FeedPipeAnchorConfigDto Desktop { get; set; } = new();
    [JsonProperty("hmd")] public FeedPipeAnchorConfigDto Hmd { get; set; } = new();
    [JsonProperty("left")] public FeedPipeAnchorConfigDto Left { get; set; } = new();
    [JsonProperty("right")] public FeedPipeAnchorConfigDto Right { get; set; } = new();
    [JsonProperty("posXHmd")] public double PosXHmd { get; set; }
    [JsonProperty("posYHmd")] public double PosYHmd { get; set; }
    [JsonProperty("posZHmd")] public double PosZHmd { get; set; }
    [JsonProperty("posXLeft")] public double PosXLeft { get; set; }
    [JsonProperty("posYLeft")] public double PosYLeft { get; set; }
    [JsonProperty("posZLeft")] public double PosZLeft { get; set; }
    [JsonProperty("posXRight")] public double PosXRight { get; set; }
    [JsonProperty("posYRight")] public double PosYRight { get; set; }
    [JsonProperty("posZRight")] public double PosZRight { get; set; }
}

public sealed class FeedPipeStateDto
{
    [JsonProperty("v")] public int Version { get; set; } = 1;
    [JsonProperty("counter")] public int Counter { get; set; }
    [JsonProperty("config")] public FeedPipeConfigDto Config { get; set; } = new();
    [JsonProperty("entries")] public List<FeedPipeEntryDto> Entries { get; set; } = [];
}

public sealed class FeedPipeWriter : IDisposable
{
    private const string PipeName = "kiku-feed";
    private const int Capacity = 65536;

    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _accessor;
    private int _counter;
    // FORK: Write is called from the entry-added handler, the interim
    // callback, the config-debounce timer, and Start/Stop — concurrent
    // writes interleaved their bytes in the mapping, and the overlay
    // reader polling mid-write could splice old and new JSON into a
    // frame that still parsed: panels oscillating between two feeds,
    // lines jumping up and down, never progressing. Serialize writes
    // here, and publish under a sequence lock (odd = writing, even =
    // stable) the reader validates — header is [seq][len][bytes].
    private readonly object _writeLock = new();
    private bool _disposed;
    private int _seq;

    // FORK (linux): shared with the reader in FeedPipe.cs — keep in sync.
    internal static string LinuxFeedPath =>
        Path.Combine(
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } dir
                ? dir
                : Path.GetTempPath(),
            "kiku-feed.mmf");

    public FeedPipeWriter()
    {
        if (OperatingSystem.IsWindows())
        {
            _mmf = MemoryMappedFile.CreateNew(PipeName, Capacity);
        }
        else
        {
            // FileMode.Create truncates the same inode on host restart,
            // so a running overlay's mapping stays valid across it.
            var stream = new FileStream(LinuxFeedPath, FileMode.Create,
                FileAccess.ReadWrite, FileShare.ReadWrite);
            _mmf = MemoryMappedFile.CreateFromFile(stream, null, Capacity,
                MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
        }
        _accessor = _mmf.CreateViewAccessor();
    }

    // FORK: liveEntry is the current desktop interim (null when none).
    // It rides along after the finalized entries, marked live, so the
    // overlay shows realtime text dimmed like the host feed.
    // It is extra — it does not count against the caller's entry cap.
    public void Write(FeedEntry[] entries, FeedPipeConfigDto config, FeedEntry? liveEntry = null)
    {
        var dtos = entries.Select(e => new FeedPipeEntryDto
        {
            Timestamp = e.Timestamp,
            FromDesktop = e.FromDesktop,
            Original = e.Original,
            Translation = e.Translation,
        }).ToList();
        if (liveEntry != null)
        {
            dtos.Add(new FeedPipeEntryDto
            {
                Timestamp = liveEntry.Timestamp,
                FromDesktop = liveEntry.FromDesktop,
                Original = liveEntry.Original,
                Translation = liveEntry.Translation,
                IsLive = true,
            });
        }

        var state = new FeedPipeStateDto
        {
            Counter = Interlocked.Increment(ref _counter),
            Config = config,
            Entries = dtos,
        };

        var json = JsonConvert.SerializeObject(state);
        var bytes = Encoding.UTF8.GetBytes(json);
        if (bytes.Length + 8 > Capacity) return; // drop oversized frame, keep pipe valid

        lock (_writeLock)
        {
            if (_disposed) return; // a final recognition callback raced shutdown
            _accessor.Write(0, ++_seq); // odd: write in progress
            Thread.MemoryBarrier();
            _accessor.Write(4, bytes.Length);
            _accessor.WriteArray(8, bytes, 0, bytes.Length);
            Thread.MemoryBarrier();
            _accessor.Write(0, ++_seq); // even: stable frame
        }
    }

    public void Dispose()
    {
        lock (_writeLock)
        {
            if (_disposed) return;
            _disposed = true;
            _accessor.Dispose();
            _mmf.Dispose();
        }
    }
}
