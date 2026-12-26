using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using KikitanTranslator.Capture;
using KikitanTranslator.Utility;
using Serilog;

namespace KikitanTranslator.Recognizers;

public class GroqRecognizer : IRecognizer
{
    private const int BitsPerSample = 16;
    private const int Channels = 1;

    public event OnRecognition? OnRecognitionReceived;
    public event OnRecognizerStatus? OnRecognizerStatusChanged;

    private readonly ICapture _capture;
    private readonly Func<bool>? _shouldSilenceAudio;
    private readonly HttpClient _httpClient = new();

    private RecognizerStatus _status = RecognizerStatus.NotStarted;

    private readonly List<float> _speechBuffer = [];
    private bool _isCollectingSpeech;

    private readonly Queue<(float[] samples, bool speech)> _frameQueue = new();
    private readonly SemaphoreSlim _processingSemaphore = new(1, 1);
    private readonly Queue<Task<string?>> _finalQueue = new();
    private bool _finalWorkerRunning;

    private string _language;

    public GroqRecognizer(ICapture capture, Func<bool>? shouldSilenceAudio = null)
    {
        _capture = capture;
        _shouldSilenceAudio = shouldSilenceAudio;
        _capture.OnDataReceived += OnDataReceived;
    }

    public void Start(string language, IErrorHandler errorHandler)
    {
        Log.Information($"[GROQ] Start requested: capture={_capture.GetType().Name}, language={language}, status={_status}");
        if (string.IsNullOrEmpty(AppConfig.ConfigObject.GroqApiKey))
        {
            Log.Error("[GROQ] No API key is configured!");
            errorHandler.OnError("GROQ_NO_API_KEY");

            return;
        }
        
        var client = new HttpClient();
        client.DefaultRequestHeaders.Add("Authorization", $"Bearer {AppConfig.ConfigObject.GroqApiKey}");
        var request = new HttpRequestMessage(HttpMethod.Post, "https://api.groq.com/openai/v1/audio/transcriptions");

        if (client.Send(request).StatusCode == HttpStatusCode.Unauthorized)
        {
            Log.Error("[GROQ] Invalid Groq API key!");
            errorHandler.OnError("GROQ_INVALID_API_KEY");

            return;
        }
        
        if (_status == RecognizerStatus.Running) return;
        _status = RecognizerStatus.Connecting;
        
        _speechBuffer.Clear();
        _isCollectingSpeech = false;
        if (!_capture.Start())
        {
            Log.Error("[GROQ] Unable to start capture!");
            Stop();

            return;
        }

        _language = language;

        SetStatus(RecognizerStatus.Running);
        Log.Information("[GROQ] Started Groq recognizer");
    }

    public void Stop()
    {
        if (_status == RecognizerStatus.NotStarted) return;

        _capture.Stop();

        if (_isCollectingSpeech && _speechBuffer.Count > 0)
        {
            TranscribeAsync(_speechBuffer.ToArray(), _capture.GetSampleRate());
            _speechBuffer.Clear();
            _isCollectingSpeech = false;
        }

        SetStatus(RecognizerStatus.NotStarted);
        Log.Information("[GROQ] Stopped Groq recognizer");
    }

    public RecognizerStatus Status() => _status;

    private void OnDataReceived(float[] samples, bool speech)
    {
        if (_shouldSilenceAudio?.Invoke() == true)
        {
            // Keep streaming silent frames through the active utterance so
            // the batch recognizer finalizes at the natural speech boundary.
            // Never modify capture's shared array.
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
                _speechBuffer.Clear();
                
                OnRecognitionReceived?.Invoke("", false);
            }
            
            _speechBuffer.AddRange(samples);
        }
        else if (_isCollectingSpeech)
        {
            var audio = _speechBuffer.ToArray();
            _speechBuffer.Clear();
            _isCollectingSpeech = false;
            OnRecognitionReceived?.Invoke("", true);

            if (audio.Length < 3840)
            {
                Log.Debug($"[GROQ] Speech discarded: samples={audio.Length}, minimumSamples=3840, capture={_capture.GetType().Name}");
                return;
            }
            // Requests run concurrent; emission drains FIFO so a
            // short later utterance cannot overtake a long earlier one.
            lock (_finalQueue)
            {
                _finalQueue.Enqueue(TranscribeAsync(audio, _capture.GetSampleRate()));
                if (!_finalWorkerRunning)
                {
                    _finalWorkerRunning = true;
                    _ = DrainFinalsAsync();
                }
            }
        }
    }

    private async Task DrainFinalsAsync()
    {
        while (true)
        {
            Task<string?> next;
            lock (_finalQueue)
            {
                if (_finalQueue.Count == 0)
                {
                    _finalWorkerRunning = false;
                    return;
                }
                next = _finalQueue.Dequeue();
            }
            // FORK: a throwing subscriber (or faulted transcription)
            // must not kill the drain task with _finalWorkerRunning
            // still true; later finals would queue forever.
            try
            {
                var transcript = await next;
                if (!string.IsNullOrWhiteSpace(transcript))
                    OnRecognitionReceived?.Invoke(transcript, true);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[GROQ] Failed to process final transcript");
            }
        }
    }

    private async Task<string?> TranscribeAsync(float[] samples, uint sampleRate)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var requestTimer = System.Diagnostics.Stopwatch.StartNew();
        Log.Debug($"[GROQ] Transcription started: request={requestId}, samples={samples.Length}, sampleRate={sampleRate}, capture={_capture.GetType().Name}");
        var apiKey = AppConfig.ConfigObject.GroqApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            Log.Error("[GROQ] No API key configured");
            return null;
        }

        try
        {
            var fileContent = new ByteArrayContent(EncodeWav(samples, sampleRate));
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            
            using var content = new MultipartFormDataContent
            {
                { fileContent, "file", "audio.wav" },
                { new StringContent("whisper-large-v3"), "model" },
                { new StringContent("0"), "temperature" },
                { new StringContent("verbose_json"), "response_format" },
                { new StringContent(_language), "language" },
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.groq.com/openai/v1/audio/transcriptions");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            request.Content = content;

            var response = await _httpClient.SendAsync(request);
            Log.Debug($"[GROQ] Transcription response: request={requestId}, status={(int)response.StatusCode}, elapsedMs={requestTimer.ElapsedMilliseconds}");

            if (!response.IsSuccessStatusCode)
            {
                Log.Error($"[GROQ] Whisper API error {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
                return null;
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var transcript = doc.RootElement.TryGetProperty("text", out var textProp) ? textProp.GetString()?.Trim() : null;

            Log.Debug($"[GROQ] Transcription parsed: request={requestId}, chars={transcript?.Length}, elapsedMs={requestTimer.ElapsedMilliseconds}");
            return transcript;
        }
        catch (Exception ex)
        {
            Log.Error(ex, $"[GROQ] Transcription failed: request={requestId}, elapsedMs={requestTimer.ElapsedMilliseconds}");
            return null;
        }
    }

    private static byte[] EncodeWav(float[] samples, uint sampleRate)
    {
        int dataBytes = samples.Length * (BitsPerSample / 8);
        uint byteRate = sampleRate * Channels * (BitsPerSample / 8);

        using var ms = new MemoryStream(44 + dataBytes);
        using var writer = new BinaryWriter(ms);

        writer.Write("RIFF"u8);
        writer.Write(36 + dataBytes);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((ushort)1);
        writer.Write((ushort)Channels);
        writer.Write(sampleRate);
        writer.Write(byteRate);
        writer.Write((ushort)(Channels * (BitsPerSample / 8)));
        writer.Write((ushort)BitsPerSample);
        writer.Write("data"u8);
        writer.Write(dataBytes);

        foreach (var sample in samples)
        {
            var clamped = Math.Max(-1f, Math.Min(1f, sample));
            writer.Write((short)(clamped < 0 ? clamped * 0x8000 : clamped * 0x7FFF));
        }

        return ms.ToArray();
    }

    private void SetStatus(RecognizerStatus status)
    {
        _status = status;
        OnRecognizerStatusChanged?.Invoke(status);
    }

    public void Dispose()
    {
        Stop();
        _capture.OnDataReceived -= OnDataReceived;
        _httpClient.Dispose();
        _processingSemaphore.Dispose();
        GC.SuppressFinalize(this);
    }
}
