// FORK (linux): incoming capture on Linux via PipeWire, the
// counterpart of Loopback's WASAPI process/device loopback. Capture
// itself is a pw-record subprocess streaming raw s16le 16 kHz mono
// to stdout; node discovery parses pw-dump JSON. Source mapping
// mirrors the Windows config values: empty = VRChat app stream,
// "process:<name>" = that app's stream node, Default Output
// sentinel = monitor of the default sink, anything else = monitor
// of the sink with that description (the dropdown stores
// descriptions, like Windows FriendlyNames).

using System.Diagnostics;
using KikitanTranslator.Utility;
using Newtonsoft.Json.Linq;
using Serilog;

namespace KikitanTranslator.Capture;

public class PipeWireLoopback : ICapture
{
    private const int SampleRate = 16000;
    private const int VadFrameSamples = 480;
    private const int OutputFrameSamples = VadFrameSamples * 2;

    private readonly string _sileroModelPath;
    private readonly object _lifecycleLock = new();
    private Process? _process;
    private Thread? _thread;
    private volatile bool _paused;
    private volatile bool _stopping;

    public event OnData? OnDataReceived;

    public PipeWireLoopback(string sileroModelPath) => _sileroModelPath = sileroModelPath;
    public uint GetSampleRate() => SampleRate;

    // ---- node discovery (pw-dump) ----

    private sealed record PwNode(string Name, string Description, string MediaClass, string AppName);

    private static JArray Dump()
    {
        try
        {
            var psi = new ProcessStartInfo("pw-dump")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(psi);
            if (p == null) return [];
            var json = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(5000))
            {
                p.Kill();
                return [];
            }
            return JArray.Parse(json);
        }
        catch (Exception e)
        {
            Log.Debug(e, "[PWLOOP] pw-dump failed");
            return [];
        }
    }

    private static IEnumerable<PwNode> Nodes(JArray dump)
    {
        foreach (var obj in dump)
        {
            var props = obj["info"]?["props"];
            if (props == null) continue;
            var mediaClass = props["media.class"]?.ToString() ?? "";
            if (mediaClass.Length == 0) continue;
            yield return new PwNode(
                props["node.name"]?.ToString() ?? "",
                props["node.description"]?.ToString() ?? props["node.name"]?.ToString() ?? "",
                mediaClass,
                props["application.name"]?.ToString() ?? "");
        }
    }

    // Default sink/source node.name from the "default" metadata.
    private static string? DefaultNodeName(JArray dump, string key)
    {
        foreach (var obj in dump)
        {
            if (obj["type"]?.ToString() != "PipeWire:Interface:Metadata") continue;
            if (obj["props"]?["metadata.name"]?.ToString() != "default") continue;
            foreach (var entry in obj["metadata"] as JArray ?? [])
            {
                if (entry["key"]?.ToString() == key)
                    return entry["value"]?["name"]?.ToString();
            }
        }
        return null;
    }

    public static string[] GetRenderDevices()
        => Nodes(Dump())
            .Where(n => n.MediaClass == "Audio/Sink")
            .Select(n => n.Description)
            .Distinct()
            .ToArray();

    public static string GetDefaultRenderDeviceName()
    {
        var dump = Dump();
        var name = DefaultNodeName(dump, "default.audio.sink");
        return Nodes(dump).FirstOrDefault(n => n.Name == name)?.Description ?? "";
    }

    public static string GetDefaultCaptureDeviceName()
    {
        var dump = Dump();
        var name = DefaultNodeName(dump, "default.audio.source");
        return Nodes(dump).FirstOrDefault(n => n.Name == name)?.Description ?? "";
    }

    // ---- capture ----

    public bool Start()
    {
        lock (_lifecycleLock)
        {
            if (_process is { HasExited: false }) return true;

            var deviceName = AppConfig.ConfigObject.DesktopAudioDevice;
            string? processName = null;
            if (deviceName.Length == 0)
                processName = "VRChat";
            else if (deviceName.StartsWith(Loopback.ProcessPrefix))
                processName = deviceName[Loopback.ProcessPrefix.Length..].Trim();
            if (processName != null && processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                processName = processName[..^4].TrimEnd();

            var dump = Dump();
            var nodes = Nodes(dump).ToList();
            string? target;
            bool captureSink;
            if (processName != null)
            {
                if (processName.Length == 0)
                {
                    Log.Warning("[PWLOOP] Custom app process name is empty");
                    return false;
                }
                // App playback stream node. VRChat under Proton and
                // native Discord both name the stream after the app;
                // match application.name first, then node.name.
                var node = nodes.FirstOrDefault(n =>
                        n.MediaClass == "Stream/Output/Audio" &&
                        n.AppName.Contains(processName, StringComparison.OrdinalIgnoreCase))
                    ?? nodes.FirstOrDefault(n =>
                        n.MediaClass == "Stream/Output/Audio" &&
                        n.Name.Contains(processName, StringComparison.OrdinalIgnoreCase));
                if (node == null)
                {
                    Log.Warning("[PWLOOP] No PipeWire playback stream for {ProcessName}; is it running and unmuted?", processName);
                    return false;
                }
                target = node.Name;
                captureSink = false;
            }
            else
            {
                var sink = deviceName == Loopback.DefaultOutputSentinel
                    ? nodes.FirstOrDefault(n => n.Name == DefaultNodeName(dump, "default.audio.sink"))
                    : nodes.FirstOrDefault(n =>
                        n.MediaClass == "Audio/Sink" && n.Description == deviceName);
                if (sink == null)
                {
                    Log.Warning("[PWLOOP] Output device not found: {DeviceName}", deviceName);
                    return false;
                }
                target = sink.Name;
                captureSink = true;
            }

            var psi = new ProcessStartInfo("pw-record")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var arg in new[]
            {
                "--raw", "--rate", SampleRate.ToString(), "--channels", "1",
                "--format", "s16", "--target", target,
                "-P", captureSink
                    ? "{ stream.capture.sink=true node.name=kikuvrctan-incoming }"
                    : "{ node.name=kikuvrctan-incoming }",
                "-",
            }) psi.ArgumentList.Add(arg);

            try
            {
                _process = Process.Start(psi);
            }
            catch (Exception e)
            {
                Log.Error(e, "[PWLOOP] pw-record failed to start (pipewire tools installed?)");
                return false;
            }
            if (_process == null) return false;

            _stopping = false;
            _paused = false;
            var process = _process;
            _thread = new Thread(() => ReadLoop(process))
            {
                IsBackground = true,
                Name = "PipeWire incoming capture",
            };
            _thread.Start();
            Log.Information("[PWLOOP] Capturing {Target} (captureSink={CaptureSink})", target, captureSink);
            return true;
        }
    }

    private void ReadLoop(Process process)
    {
        try
        {
            using var vad = new SileroVad(_sileroModelPath);
            var stream = process.StandardOutput.BaseStream;
            var bytes = new byte[OutputFrameSamples * 2];
            var frame = new float[OutputFrameSamples];
            var filled = 0;
            while (!_stopping)
            {
                var read = stream.Read(bytes, filled, bytes.Length - filled);
                if (read <= 0) break;
                filled += read;
                if (filled < bytes.Length) continue;
                filled = 0;
                if (_paused)
                {
                    vad.ResetState();
                    continue;
                }
                for (var i = 0; i < OutputFrameSamples; i++)
                    frame[i] = BitConverter.ToInt16(bytes, i * 2) / 32768f;
                var speech = vad.SpeechDetection(frame.AsSpan(0, VadFrameSamples))
                    || vad.SpeechDetection(frame.AsSpan(VadFrameSamples, VadFrameSamples));
                try
                {
                    OnDataReceived?.Invoke(frame, speech);
                }
                catch (Exception e)
                {
                    Log.Error(e, "[PWLOOP] Audio subscriber failed");
                }
                frame = new float[OutputFrameSamples];
            }
        }
        catch (Exception e) when (!_stopping)
        {
            Log.Error(e, "[PWLOOP] Capture read failed");
        }
        finally
        {
            var stderr = "";
            try { stderr = process.StandardError.ReadToEnd().Trim(); } catch { /* gone */ }
            if (stderr.Length > 0 && !_stopping)
                Log.Warning("[PWLOOP] pw-record: {Stderr}", stderr);
            Log.Information("[PWLOOP] Capture has stopped");
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            _stopping = true;
            try { _process?.Kill(); } catch { /* already gone */ }
            _process = null;
        }
    }

    public void Pause() => _paused = true;
    public void Resume() => _paused = false;
}
