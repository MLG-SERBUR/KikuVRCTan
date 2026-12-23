// FORK (feed-overlay): feed channel reader. Mirrors FeedPipeWriter.cs in
// KikitanTranslator.Uno (keep the JSON shape in sync). JSON over MMF so
// the schema can grow without breaking native struct layouts.
// FORK (linux): named MMFs are Windows-only; Linux reads the file-backed
// MMF at $XDG_RUNTIME_DIR/kiku-feed.mmf (temp fallback), same format.
// This file is link-compiled into KikitanTranslator.Overlay.Linux.

using System.IO.MemoryMappedFiles;
using System.Text;
using Newtonsoft.Json;

namespace KikitanTranslator.Overlay;

public sealed class FeedPipeEntry
{
    [JsonProperty("ts")] public DateTime Timestamp { get; set; }
    [JsonProperty("desktop")] public bool FromDesktop { get; set; }
    [JsonProperty("original")] public string Original { get; set; } = "";
    [JsonProperty("translation")] public string Translation { get; set; } = "";
    // FORK: live (interim) transcription — provisional, rendered dimmed.
    // Mirrors FeedPipeEntryDto in the host writer; keep in sync.
    [JsonProperty("live")] public bool IsLive { get; set; }
}

// FORK: per-anchor render/display settings (was 7 shared fields).
// The desktop anchor ignores widthCm/opacity/fadeoutDurationSec —
// its window is screen-sized and hides without fading.
public sealed class FeedPipeAnchorConfig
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

public sealed class FeedPipeConfig
{
    [JsonProperty("showTimestamps")] public bool ShowTimestamps { get; set; } = true;
    [JsonProperty("desktopOverlay")] public bool DesktopOverlay { get; set; } = true;
    // FORK: transcription-only mode (mirrors FeedPipeWriter.cs). The live
    // transcription is the content, so it shows regardless of show-original.
    [JsonProperty("transcriptionOnly")] public bool TranscriptionOnly { get; set; }
    // FORK: the engine is running (mirrors FeedPipeWriter.cs). False hides
    // everything — the host pushes a false frame on Stop.
    [JsonProperty("running")] public bool Running { get; set; } = true;
    // FORK: one VR overlay per anchor, each independently enabled, each
    // with its own position (was a single shared anchor + posX/Y/Z).
    [JsonProperty("hmdEnabled")] public bool HmdEnabled { get; set; } = true;
    [JsonProperty("leftEnabled")] public bool LeftEnabled { get; set; } = false;
    [JsonProperty("rightEnabled")] public bool RightEnabled { get; set; } = false;
    [JsonProperty("desktop")] public FeedPipeAnchorConfig Desktop { get; set; } = new();
    [JsonProperty("hmd")] public FeedPipeAnchorConfig Hmd { get; set; } = new();
    [JsonProperty("left")] public FeedPipeAnchorConfig Left { get; set; } = new();
    [JsonProperty("right")] public FeedPipeAnchorConfig Right { get; set; } = new();
    [JsonProperty("posXHmd")] public double PosXHmd { get; set; }
    [JsonProperty("posYHmd")] public double PosYHmd { get; set; }
    [JsonProperty("posZHmd")] public double PosZHmd { get; set; }
    [JsonProperty("posXLeft")] public double PosXLeft { get; set; }
    [JsonProperty("posYLeft")] public double PosYLeft { get; set; }
    [JsonProperty("posZLeft")] public double PosZLeft { get; set; }
    [JsonProperty("posXRight")] public double PosXRight { get; set; }
    [JsonProperty("posYRight")] public double PosYRight { get; set; }
    [JsonProperty("posZRight")] public double PosZRight { get; set; }

    /// <summary>FORK: this anchor's enabled flag and position offset.</summary>
    public bool IsEnabled(int anchor) => anchor switch
    {
        1 => LeftEnabled,
        2 => RightEnabled,
        _ => HmdEnabled,
    };

    public (double X, double Y, double Z) PositionFor(int anchor) => anchor switch
    {
        1 => (PosXLeft, PosYLeft, PosZLeft),
        2 => (PosXRight, PosYRight, PosZRight),
        _ => (PosXHmd, PosYHmd, PosZHmd),
    };

    /// <summary>FORK: this anchor's render/display settings (0=HMD, 1=left, 2=right).</summary>
    public FeedPipeAnchorConfig ForAnchor(int anchor) => anchor switch
    {
        1 => Left,
        2 => Right,
        _ => Hmd,
    };
}

public sealed class FeedPipeState
{
    [JsonProperty("v")] public int Version { get; set; }
    [JsonProperty("counter")] public int Counter { get; set; }
    [JsonProperty("config")] public FeedPipeConfig Config { get; set; } = new();
    [JsonProperty("entries")] public List<FeedPipeEntry> Entries { get; set; } = [];
}

public sealed class FeedPipeReader : IDisposable
{
    private const string PipeName = "kiku-feed";

    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private int _lastCounter = -1;
    private bool _disposed;

    private bool EnsureOpen()
    {
        if (_accessor != null) return true;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                _mmf = MemoryMappedFile.OpenExisting(PipeName);
            }
            else
            {
                var path = Path.Combine(
                    Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } dir
                        ? dir
                        : Path.GetTempPath(),
                    "kiku-feed.mmf");
                // Not created yet, or the writer is mid-create: retry
                // next poll instead of mapping a short file.
                if (!File.Exists(path) || new FileInfo(path).Length < 65536)
                    return false;
                var stream = new FileStream(path, FileMode.Open,
                    FileAccess.ReadWrite, FileShare.ReadWrite);
                _mmf = MemoryMappedFile.CreateFromFile(stream, null, 0,
                    MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
            }
            _accessor = _mmf.CreateViewAccessor();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void Reset()
    {
        _accessor?.Dispose();
        _mmf?.Dispose();
        _accessor = null;
        _mmf = null;
        _lastCounter = -1;
    }

    /// <summary>Returns the new state, or null when unchanged / unavailable.</summary>
    public FeedPipeState? Read()
    {
        if (_disposed) return null;
        if (!EnsureOpen()) return null;

        try
        {
            // FORK: sequence lock — header is [seq][len][bytes], seq odd
            // while the writer publishes. A read that overlaps a write
            // used to splice old and new JSON into a frame that still
            // parsed, so panels oscillated between two feeds instead of
            // progressing. Validate seq is even and unchanged across
            // the read; a torn read just retries on the next poll.
            int seq = _accessor!.ReadInt32(0);
            if ((seq & 1) != 0) return null;
            int len = _accessor.ReadInt32(4);
            if (len == 0) return null; // no frame published yet
            // FORK: a garbage length means the mapping is torn or the
            // writer restarted under us. Reopen instead of returning
            // null forever — that wedged the overlay on stale lines
            // while the host feed kept updating.
            if (len < 0 || len > 60000) { Reset(); return null; }

            var bytes = new byte[len];
            _accessor.ReadArray(8, bytes, 0, len);
            Thread.MemoryBarrier();
            if (_accessor.ReadInt32(0) != seq) return null;
            var state = JsonConvert.DeserializeObject<FeedPipeState>(Encoding.UTF8.GetString(bytes));
            if (state == null || state.Counter == _lastCounter) return null;

            _lastCounter = state.Counter;
            return state;
        }
        catch
        {
            // Writer restarted (or torn down); reopen on next poll.
            Reset();
            return null;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Reset();
    }
}
