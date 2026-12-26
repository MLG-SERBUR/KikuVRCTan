// FORK: local SenseVoice Small recognizer (sherpa-onnx, int8 ONNX on
// CPU). Five languages only (zh/yue/en/ja/ko); an unsupported language
// still runs with auto-detect (the UI shows an inline note). The model
// and native library are an opt-in addon pack (Addons/AddonPack.cs),
// downloaded from Settings; this recognizer never downloads anything
// and does not appear in the UI until the pack is installed.
// Utterances are VAD-segmented like GroqRecognizer; interims are
// pseudo-interims — the growing buffer re-decoded every 500 ms, cheap
// at this model's CPU speed.

using System.Runtime.InteropServices;
using KikitanTranslator.Addons;
using KikitanTranslator.Capture;
using KikitanTranslator.Utility;
using Serilog;
using SherpaOnnx;

namespace KikitanTranslator.Recognizers;

public class SenseVoiceRecognizer : IRecognizer
{
    private const int MinSamples = 3840;          // 0.24 s at 16 kHz, same floor as Groq
    private const int MaxChunkSamples = 16000 * 25; // SenseVoice segments cap ~28 s
    private const int InterimIntervalMs = 500;

    private static readonly string[] SupportedLanguages = ["zh", "yue", "en", "ja", "ko"];

    // One loaded model per language, shared by the mic and desktop
    // pipelines; streams are created per decode.
    private static readonly Dictionary<string, OfflineRecognizer> Recognizers = new();
    private static readonly SemaphoreSlim ModelLock = new(1, 1);

    static SenseVoiceRecognizer()
    {
        NativeLibrary.SetDllImportResolver(typeof(OfflineRecognizer).Assembly, (name, _, _) =>
        {
            if (!name.Contains("sherpa-onnx-c-api")) return IntPtr.Zero;
            var path = AddonPacks.SenseVoice.FilePath(
                OperatingSystem.IsWindows() ? "sherpa-onnx-c-api.dll" : "libsherpa-onnx-c-api.so");
            if (!File.Exists(path)) return IntPtr.Zero;
            // Preload onnxruntime from the base install so the pack
            // native's dependency binds to it wherever publish put it
            // (app root or runtimes/<rid>/native).
            var ortName = OperatingSystem.IsWindows() ? "onnxruntime.dll" : "libonnxruntime.so";
            var rid = OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";
            foreach (var candidate in new[]
            {
                Path.Combine(AppContext.BaseDirectory, ortName),
                Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", ortName),
            })
            {
                if (!File.Exists(candidate)) continue;
                try { NativeLibrary.Load(candidate); } catch { /* already loaded */ }
                break;
            }
            return NativeLibrary.Load(path);
        });
    }

    public event OnRecognition? OnRecognitionReceived;
    public event OnRecognizerStatus? OnRecognizerStatusChanged;

    private readonly ICapture _capture;
    private readonly Func<bool>? _shouldSilenceAudio;
    private RecognizerStatus _status = RecognizerStatus.NotStarted;
    private string _language = "";
    private OfflineRecognizer? _recognizer;

    private readonly List<float> _speechBuffer = [];
    private bool _isCollectingSpeech;
    private string _lastInterimText = "";
    private long _lastInterimAtMs;
    private int _lastInterimLength;
    private int _decodeRunning;
    private int _utteranceId;
    private readonly Queue<float[]> _finalQueue = new();
    private bool _finalWorkerRunning;

    private readonly Queue<(float[] samples, bool speech)> _frameQueue = new();
    private readonly SemaphoreSlim _processingSemaphore = new(1, 1);

    public SenseVoiceRecognizer(ICapture capture, Func<bool>? shouldSilenceAudio = null)
    {
        _capture = capture;
        _shouldSilenceAudio = shouldSilenceAudio;
        _capture.OnDataReceived += OnDataReceived;
    }

    public void Start(string language, IErrorHandler errorHandler)
    {
        if (_status == RecognizerStatus.Running || _status == RecognizerStatus.Connecting) return;

        var code = language.Trim().ToLowerInvariant().Split('-', '_')[0];
        if (SupportedLanguages.Contains(code))
        {
            _language = code;
        }
        else
        {
            // Not built for this language, but let the user try: run
            // auto-detect. The UI note under the dropdown is the warning.
            _language = "";
            Log.Warning("[SENSEVOICE] Language {Language} is not supported (zh/yue/en/ja/ko); using auto-detect", language);
        }

        SetStatus(RecognizerStatus.Connecting);
        _ = StartAsync(errorHandler);
    }

    private async Task StartAsync(IErrorHandler errorHandler)
    {
        try
        {
            _recognizer = await GetRecognizerAsync(_language);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[SENSEVOICE] Model setup failed");
            errorHandler.OnError(AddonPacks.SenseVoice.IsInstalled
                ? "SenseVoice model failed to load"
                : "SenseVoice addon is not installed");
            SetStatus(RecognizerStatus.NotStarted);
            return;
        }

        if (_status != RecognizerStatus.Connecting) return; // stopped while loading

        _speechBuffer.Clear();
        _isCollectingSpeech = false;
        if (!_capture.Start())
        {
            Log.Error("[SENSEVOICE] Unable to start capture!");
            SetStatus(RecognizerStatus.NotStarted);
            return;
        }

        SetStatus(RecognizerStatus.Running);
        Log.Information("[SENSEVOICE] Started SenseVoice recognizer: capture={Capture}, language={Language}",
            _capture.GetType().Name, _language == "" ? "auto" : _language);
    }

    public void Stop()
    {
        if (_status == RecognizerStatus.NotStarted) return;

        _capture.Stop();

        if (_isCollectingSpeech && _speechBuffer.Count > 0)
        {
            DecodeFinal(_speechBuffer.ToArray());
            _speechBuffer.Clear();
            _isCollectingSpeech = false;
        }

        SetStatus(RecognizerStatus.NotStarted);
        Log.Information("[SENSEVOICE] Stopped SenseVoice recognizer");
    }

    public RecognizerStatus Status() => _status;

    public void Dispose() => _capture.OnDataReceived -= OnDataReceived;

    private void SetStatus(RecognizerStatus status)
    {
        _status = status;
        OnRecognizerStatusChanged?.Invoke(status);
    }

    private void OnDataReceived(float[] samples, bool speech)
    {
        if (_status != RecognizerStatus.Running) return;
        if (_shouldSilenceAudio?.Invoke() == true)
        {
            // Same mute handling as GroqRecognizer: silent frames keep
            // the utterance boundary natural. Never modify the shared array.
            samples = new float[samples.Length];
        }
        lock (_frameQueue) _frameQueue.Enqueue((samples, speech));
        _ = DrainQueueAsync();
    }

    private async Task DrainQueueAsync()
    {
        if (!await _processingSemaphore.WaitAsync(0)) return;

        try
        {
            while (true)
            {
                (float[] samples, bool speech) frame;
                lock (_frameQueue)
                {
                    if (_frameQueue.Count == 0) break;
                    frame = _frameQueue.Dequeue();
                }
                ProcessFrame(frame.samples, frame.speech);
            }
        }
        finally
        {
            _processingSemaphore.Release();
        }
    }

    private void ProcessFrame(float[] samples, bool speech)
    {
        if (speech)
        {
            if (!_isCollectingSpeech)
            {
                _isCollectingSpeech = true;
                _utteranceId++;
                _speechBuffer.Clear();
                _lastInterimText = "";
                _lastInterimLength = 0;
                _lastInterimAtMs = Environment.TickCount64;
                OnRecognitionReceived?.Invoke("", false);
            }

            _speechBuffer.AddRange(samples);

            if (_speechBuffer.Count >= MaxChunkSamples)
            {
                // Long monologue: finalize this chunk, keep collecting.
                var chunk = _speechBuffer.ToArray();
                _speechBuffer.Clear();
                _lastInterimText = "";
                _lastInterimLength = 0;
                DecodeFinal(chunk);
                return;
            }

            MaybeDecodeInterim();
        }
        else if (_isCollectingSpeech)
        {
            var audio = _speechBuffer.ToArray();
            _speechBuffer.Clear();
            _isCollectingSpeech = false;
            _utteranceId++;
            OnRecognitionReceived?.Invoke("", true);

            if (audio.Length < MinSamples)
            {
                Log.Debug("[SENSEVOICE] Speech discarded: samples={Samples}, capture={Capture}",
                    audio.Length, _capture.GetType().Name);
                return;
            }
            DecodeFinal(audio);
        }
    }

    private void MaybeDecodeInterim()
    {
        var now = Environment.TickCount64;
        if (now - _lastInterimAtMs < InterimIntervalMs) return;
        if (_speechBuffer.Count - _lastInterimLength < 8000) return; // <0.5 s of new audio
        if (Interlocked.CompareExchange(ref _decodeRunning, 1, 0) != 0) return;

        _lastInterimAtMs = now;
        _lastInterimLength = _speechBuffer.Count;
        var snapshot = _speechBuffer.ToArray();
        var generation = _lastInterimText;
        var utteranceId = _utteranceId;

        _ = Task.Run(() =>
        {
            try
            {
                var text = Decode(snapshot);
                if (!string.IsNullOrWhiteSpace(text) && text != generation && _isCollectingSpeech && utteranceId == _utteranceId)
                {
                    _lastInterimText = text;
                    OnRecognitionReceived?.Invoke(text, false);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[SENSEVOICE] Interim decode failed");
            }
            finally
            {
                Interlocked.Exchange(ref _decodeRunning, 0);
            }
        });
    }

    private void DecodeFinal(float[] audio)
    {
        lock (_finalQueue)
        {
            _finalQueue.Enqueue(audio);
            if (_finalWorkerRunning) return;
            _finalWorkerRunning = true;
        }
        _ = Task.Run(DrainFinals);
    }

    // Sequential: final 2 cannot overtake final 1.
    private void DrainFinals()
    {
        while (true)
        {
            float[] audio;
            lock (_finalQueue)
            {
                if (_finalQueue.Count == 0)
                {
                    _finalWorkerRunning = false;
                    return;
                }
                audio = _finalQueue.Dequeue();
            }
            var timer = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var text = Decode(audio);
                Log.Debug("[SENSEVOICE] Final decode: samples={Samples}, chars={Chars}, elapsedMs={ElapsedMs}, capture={Capture}",
                    audio.Length, text?.Length, timer.ElapsedMilliseconds, _capture.GetType().Name);
                if (!string.IsNullOrWhiteSpace(text))
                    OnRecognitionReceived?.Invoke(text, true);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[SENSEVOICE] Final decode failed");
            }
        }
    }

    private string? Decode(float[] samples)
    {
        if (_recognizer == null) return null;
        using var stream = _recognizer.CreateStream();
        stream.AcceptWaveform((int)_capture.GetSampleRate(), samples);
        _recognizer.Decode(stream);
        return stream.Result.Text?.Trim();
    }

    private static async Task<OfflineRecognizer> GetRecognizerAsync(string language)
    {
        await ModelLock.WaitAsync();
        try
        {
            if (Recognizers.TryGetValue(language, out var existing)) return existing;

            var pack = AddonPacks.SenseVoice;
            if (!pack.IsInstalled)
                throw new InvalidOperationException("SenseVoice addon pack is not installed");

            var config = new OfflineRecognizerConfig();
            config.ModelConfig.SenseVoice.Model = pack.FilePath("model.int8.onnx");
            config.ModelConfig.SenseVoice.Language = language;
            config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
            config.ModelConfig.Tokens = pack.FilePath("tokens.txt");
            config.ModelConfig.NumThreads = 4;
            config.ModelConfig.Provider = "cpu";

            var recognizer = new OfflineRecognizer(config);
            Recognizers[language] = recognizer;
            return recognizer;
        }
        finally
        {
            ModelLock.Release();
        }
    }
}
