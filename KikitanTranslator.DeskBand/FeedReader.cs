using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace KikitanTranslator.DeskBand
{
    // Minimal reader for the host's kiku-feed memory-mapped channel.
    // Mirrors FeedPipe.cs / FeedPipeWriter.cs JSON, only the fields the
    // taskbar strip shows. No Newtonsoft: this DLL loads into Explorer,
    // keep its dependency surface at zero beyond .NET Framework itself.
    [DataContract]
    internal sealed class FeedState
    {
        [DataMember(Name = "counter")] public int Counter { get; set; }
        [DataMember(Name = "config")] public FeedConfig Config { get; set; } = new FeedConfig();
        [DataMember(Name = "entries")] public List<FeedEntry> Entries { get; set; } = new List<FeedEntry>();
    }

    [DataContract]
    internal sealed class FeedConfig
    {
        [DataMember(Name = "running")] public bool Running { get; set; }
        [DataMember(Name = "transcriptionOnly")] public bool TranscriptionOnly { get; set; }
        [DataMember(Name = "desktop")] public FeedAnchorConfig Desktop { get; set; } = new FeedAnchorConfig();
    }

    [DataContract]
    internal sealed class FeedAnchorConfig
    {
        [DataMember(Name = "showOriginal")] public bool ShowOriginal { get; set; } = true;
        [DataMember(Name = "displayDurationSec")] public int DisplayDurationSec { get; set; }
    }

    [DataContract]
    internal sealed class FeedEntry
    {
        [DataMember(Name = "desktop")] public bool FromDesktop { get; set; }
        [DataMember(Name = "original")] public string Original { get; set; } = "";
        [DataMember(Name = "translation")] public string Translation { get; set; } = "";
        [DataMember(Name = "live")] public bool IsLive { get; set; }
    }

    internal sealed class FeedReader : IDisposable
    {
        private const string PipeName = "kiku-feed";
        private MemoryMappedFile? _mmf;
        private MemoryMappedViewAccessor? _accessor;
        private int _lastCounter = -1;
        private bool _disposed;

        // New state, or null when unchanged / host not running.
        public FeedState? Read()
        {
            if (_disposed) return null;
            if (_accessor == null)
            {
                try
                {
                    _mmf = MemoryMappedFile.OpenExisting(PipeName);
                    _accessor = _mmf.CreateViewAccessor();
                }
                catch
                {
                    return null;
                }
            }

            try
            {
                // Sequence lock, same protocol as FeedPipeReader: header
                // [seq][len][bytes], seq odd while the writer publishes.
                int seq = _accessor.ReadInt32(0);
                if ((seq & 1) != 0) return null;
                int len = _accessor.ReadInt32(4);
                if (len == 0) return null;
                if (len < 0 || len > 60000) { Reset(); return null; }

                var bytes = new byte[len];
                _accessor.ReadArray(8, bytes, 0, len);
                System.Threading.Thread.MemoryBarrier();
                if (_accessor.ReadInt32(0) != seq) return null;

                var serializer = new DataContractJsonSerializer(typeof(FeedState));
                using (var stream = new MemoryStream(bytes))
                {
                    var state = (FeedState)serializer.ReadObject(stream);
                    if (state == null || state.Counter == _lastCounter) return null;
                    _lastCounter = state.Counter;
                    return state;
                }
            }
            catch
            {
                Reset();
                return null;
            }
        }

        private void Reset()
        {
            if (_accessor != null) _accessor.Dispose();
            if (_mmf != null) _mmf.Dispose();
            _accessor = null;
            _mmf = null;
            _lastCounter = -1;
        }

        public void Dispose()
        {
            _disposed = true;
            Reset();
        }
    }
}
