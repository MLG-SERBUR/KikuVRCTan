using System.Buffers.Binary;
using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using KikitanTranslator.Capture;
using KikitanTranslator.Types.Bing;
using KikitanTranslator.Utility;
using Newtonsoft.Json;
using Serilog;
using Websocket.Client;

namespace KikitanTranslator.Recognizers;

public class Bing : IRecognizer
{
    public event OnRecognition? OnRecognitionReceived;
    public event OnRecognizerStatus? OnRecognizerStatusChanged;

    private WebsocketClient _client;
    private ICapture _capture;
    private readonly Func<bool>? _shouldSilenceAudio;
    
    private RecognizerStatus _status;

    private string _connectionId;
    private string _currentRequestId;
    private uint _streamIdCounter = 1;
    private string? _currentStreamTag;
    private string _language;
    private string? _lastInterim;

    private long _bytesSend;
    
    private readonly uint RESTART_LIMIT = 20;

    // FORK: manual restart with backoff (see DisconnectionHappened). The
    // library's own reconnect is disabled (IsReconnectionEnabled = false)
    // — it retries immediately, which fed the Nov 30 storm — so Bing owns
    // the only restart path: one restart at a time, exponential backoff,
    // and the old client disposed so its handlers can't restart again.
    private readonly object _restartLock = new();
    private bool _restarting;
    private bool _stopRequested;
    private int _reconnectAttempts;

    public Bing(ICapture capture, Func<bool>? shouldSilenceAudio = null)
    {
        _capture = capture;
        _shouldSilenceAudio = shouldSilenceAudio;
        _capture.OnDataReceived += OnAudioData;
    }

    private void Reset()
    {
        _connectionId = GenerateUUID();
        _currentRequestId = GenerateUUID();
        _streamIdCounter = 1;
        _currentStreamTag = null;
        _bytesSend = 0;
        _capture.Stop();
        
        Log.Information("[BING] Configuration has been resetted");
    }
    
    public void Start(string language, IErrorHandler errorHandler)
    {
        Log.Information($"[BING] Starting recognizer: capture={_capture.GetType().Name}, language={language}, status={_status}");
        ChangeRecognizerStatus(RecognizerStatus.Connecting);
        
        _language = language;
        _stopRequested = false;
        var url = $"wss://speech.platform.bing.com/speech/recognition/edge/interactive/v1?TrustedClientToken={Constants.BING_TRUSTED_TOKEN}&Sec-MS-GEC={GenerateSecMsSec()}&Sec-MS-GEC-Version={Constants.BING_MS_VERSION}&language={_language}&profanity=raw";

        var factory = new Func<ClientWebSocket>(() =>
        {
            var client = new ClientWebSocket();
            client.Options.SetRequestHeader("X-ConnectionId", _connectionId);
            return client;
        });

        WebsocketClient? previousClient = _client;
        _client = new WebsocketClient(new Uri(url), factory);
        var thisClient = _client;
        // FORK: the library reconnects immediately on a lost connection
        // (LostReconnectTimeout defaults to null), which fed the Nov 30
        // reconnect storm. Disable it — the DisconnectionHappened handler
        // below is the only restart path, with backoff. The setup in
        // ReconnectionHappened still runs on every connect, including the
        // first, regardless of this flag (verified in the library source:
        // StartClient fires the event on the initial connect).
        _client.IsReconnectionEnabled = false;
        if (previousClient != null)
        {
            // FORK: dispose the old client on a background task, never
            // inline — Start() can run from inside the old client's own
            // event callback, where disposing it would throw.
            _ = Task.Run(() =>
            {
                try { previousClient.Dispose(); }
                catch (Exception e) { Log.Warning(e, "[BING] Failed to dispose previous client"); }
            });
        }
        
        _client.ReconnectionHappened.Subscribe(async info =>
        {
            Log.Information($"[BING] Connection event: type={info.Type}, status={_status}, capture={_capture.GetType().Name}");
            if (_status == RecognizerStatus.Running) return;
            
            Reset();
            _reconnectAttempts = 0;
            Log.Information($"[BING] Connection setup started: connection={_connectionId}, request={_currentRequestId}");
            await Task.Delay(100);
            
            var configPayload = new
            {
                context = new
                {
                    audio = new
                    {
                        source = new
                        {
                            bitspersample = "16",
                            channelcount = "1",
                            model = "",
                            samplerate = _capture.GetSampleRate().ToString(),
                            type = "Stream"
                        }
                    },
                    os = new { name = "Client", platform = "Windows", version = "10" },
                    system = new { build = "Windows-x64", name = "SpeechSDK", version = "1.15.0" }
                }
            };
            
            _client.Send(CreateTextMessage("speech.config", JsonConvert.SerializeObject(configPayload), "application/json", null));
            Log.Verbose("[BING] Speech configuration has been sent");
            
            var contextPayload = new
            {
                audio = new
                {
                    streams = new Dictionary<string, object>
                    {
                        { "1", null }
                    }
                }
            };

            await Task.Delay(100);
            _client.Send(CreateTextMessage("speech.context", JsonConvert.SerializeObject(contextPayload), null, _currentRequestId));
            Log.Verbose("[BING] Speech context has been sent");
            
            await Task.Delay(100);
            _client.Send(CreateBinaryMessage("audio", $"{_streamIdCounter}", _currentRequestId, CreateWavHeader(), "audio/x-wav"));
            Log.Verbose("[BING] Wav header has been sent");

            if (!_capture.Start())
            {
                Log.Error("[BING] Unable to start capture!");
                Stop();

                return;
            }
            
            Log.Information("[BING] Bing recognizer has started");
        });
        
        _client.MessageReceived.Subscribe(message =>
        {
            var (path, json) = ParseWebsocketMessage(message.Text!);
            switch (path)
            {
                case "turn.start":
                    TurnStart? start = JsonConvert.DeserializeObject<TurnStart>(json);
                    _currentStreamTag = start?.Context.ServiceTag;
                    
                    ChangeRecognizerStatus(RecognizerStatus.Running);
                    
                    break;
                case "turn.end":
                    Log.Debug($"[BING] Turn ended: connection={_connectionId}, request={_currentRequestId}, stream={_streamIdCounter}, audioBytesSent={_bytesSend}");
                    PromoteOrphanInterim("turn end");
                    RestartTurn();
                    
                    break;
                case "speech.hypothesis":
                    using (SpeechData? data = JsonConvert.DeserializeObject<SpeechData>(json))
                    {
                        // Keep recognizer events in websocket order. Separate
                        // Task.Run calls can overtake each other, so a final
                        // may reach Kikitan after a later interim or final.
                        // Kikitan now queues final translation off this callback.
                        if (data?.Text != null)
                        {
                            _lastInterim = data.Text;
                            try { OnRecognitionReceived?.Invoke(data.Text, false); }
                            catch (Exception e) { Log.Error(e, "[BING] Recognition callback failed"); }
                        }
                    }
                    
                    break;
                case "speech.phrase":
                    using (SpeechData? data = JsonConvert.DeserializeObject<SpeechData>(json))
                    {
                        if (data?.DisplayText != null)
                        {
                            _lastInterim = null;
                            try { OnRecognitionReceived?.Invoke(data.DisplayText, true); }
                            catch (Exception e) { Log.Error(e, "[BING] Recognition callback failed"); }
                        }
                    }
                    
                    break;
            }
        });
        _client.DisconnectionHappened.Subscribe(async info =>
        {
            // FORK: only this client's own disconnect restarts it — a
            // stale (already replaced) client's event is ignored, so one
            // drop can never spawn a second restart.
            if (!ReferenceEquals(_client, thisClient)) return;
            ChangeRecognizerStatus(RecognizerStatus.NotStarted);
            // FORK: a deliberate stop never restarts.
            if (info.Type is DisconnectionType.ByUser or DisconnectionType.Exit) return;
            if (_stopRequested) return;
            PromoteOrphanInterim("disconnect");
            Log.Error("[BING] Websocket connection closed unexpectedly: {Reason}", info.Type);
            lock (_restartLock)
            {
                if (_restarting) return;
                _restarting = true;
            }
            try
            {
                // FORK: exponential backoff — on Nov 30 the server closed
                // every attempt within a second, so retrying fast just
                // hammered it. 2s, 4s, 8s, 16s, then 30s; no cap on tries,
                // the retries are slow and harmless once the storm is gone.
                var delaySeconds = Math.Min(2 << Math.Min(_reconnectAttempts, 4), 30);
                _reconnectAttempts++;
                // FORK: surfaced in the app status text (via OnError) so a
                // reconnecting mic is visible instead of silent.
                errorHandler?.OnError($"Bing disconnected — reconnect attempt {_reconnectAttempts} in {delaySeconds}s…");
                Log.Information($"[BING] Server disconnect; restart scheduled in {delaySeconds}s (attempt {_reconnectAttempts}): connection={_connectionId}, capture={_capture.GetType().Name}");
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds));
                if (_stopRequested || !ReferenceEquals(_client, thisClient)) return;
                Start(_language, errorHandler);
            }
            finally
            {
                lock (_restartLock) { _restarting = false; }
            }
        });

        _client.Start();
    }   

    public void Stop()
    {
        _stopRequested = true;
        _capture.Stop();
        _client.Stop(WebSocketCloseStatus.NormalClosure, "User request");
        ChangeRecognizerStatus(RecognizerStatus.NotStarted);
         
        Log.Information("[BING] Bing recognizer has stopped");
    }
    
    public RecognizerStatus Status() => _status;

    // Turn can end (or connection drop) with hypothesis but no phrase:
    // interim would vanish from feed and stale on overlay. Promote it
    // as final, ellipsis marking it was never finalized. A real final
    // clears _lastInterim, so normal turns never duplicate.
    private void PromoteOrphanInterim(string reason)
    {
        var interim = _lastInterim?.Trim();
        _lastInterim = null;
        if (string.IsNullOrEmpty(interim)) return;
        var promoted = interim.EndsWith('…') || interim.EndsWith("...")
            ? interim
            : interim + " …";
        Log.Information("[BING] Promoting orphan interim to final ({Reason}): chars={Chars}, text={Text}",
            reason, promoted.Length, promoted);
        try { OnRecognitionReceived?.Invoke(promoted, true); }
        catch (Exception e) { Log.Error(e, "[BING] Recognition callback failed"); }
    }

    private void OnAudioData(float[] samples, bool speech)
    {
        bool silence = _shouldSilenceAudio?.Invoke() == true;
        var byteArray = new byte[samples.Length * 2]; 

        for (int i = 0; i < samples.Length; i++)
        {
            float sample = silence ? 0 : samples[i];
            if (sample > 1.0f) sample = 1.0f;
            if (sample < -1.0f) sample = -1.0f;
                    
            short shortSample = (short)(sample * short.MaxValue);
                    
            byteArray[i * 2] = (byte)(shortSample & 0xFF);
            byteArray[i * 2 + 1] = (byte)((shortSample >> 8) & 0xFF);
        }

        _bytesSend += byteArray.Length;
        _client.Send(CreateBinaryMessage("audio", $"{_streamIdCounter}", _currentRequestId, byteArray, null));
    }

    private async void RestartTurn()
    {
        if (!_client.IsRunning) return;

        _currentRequestId = GenerateUUID();
        _streamIdCounter++;

        if (_streamIdCounter >= RESTART_LIMIT)
        {
            Log.Verbose("[BING] Stream ID counter limit has been reached. Restarting Bing recognizer...");
            
            Stop();
            Start(_language, null);

            return;
        }
        
        _capture.Pause();

        var bps = _capture.GetSampleRate() * 2;
        var secondsSent = _bytesSend / bps;
        var offset100ns = Math.Floor((decimal)(secondsSent * 10_000_000));

        var contextPayload = new
        {
            audio = new
            {
                streams = new Dictionary<string, object> 
                {
                    { "1", null }
                }
            },
            continuation = new
            {
                audio = new
                {
                    streams = new Dictionary<string, object>
                    {
                        { "1", new
                        {
                            offset = offset100ns.ToString() 
                        } }
                    }
                },
                previousServiceTag = _currentStreamTag
            }
        };
        
        _client.Send(CreateTextMessage("speech.context", JsonConvert.SerializeObject(contextPayload), "application/json", _currentRequestId));
        Log.Verbose("[BING] Sent speech context");
        
        await Task.Delay(50);
        _client.Send(CreateBinaryMessage("audio", $"{_streamIdCounter}", _currentRequestId, CreateWavHeader(), "audio/x-wav"));
        Log.Verbose("[BING] Sent wav header");
        
        await Task.Delay(25);
        _capture.Resume();
    }

    private void ChangeRecognizerStatus(RecognizerStatus status)
    {
        Log.Information($"[BING] Status changed: {_status} -> {status}, connection={_connectionId}, capture={_capture.GetType().Name}");
        _status = status;
        OnRecognizerStatusChanged?.Invoke(status);
    }
    
    private (string, string) ParseWebsocketMessage(string msg)
    {
        var path = "";
        var lines = msg.Split("\n");
        var i = 0;

        for (;i < lines.Length; i++)
        {
            if (lines[i].Contains("Path:")) path = lines[i].Replace("Path:", "").Trim();
            if (lines[i].Contains('{')) break;
        }

        var jsonObj = "";

        for (; i < lines.Length; i++)
        {
            jsonObj += lines[i] + '\n';
        }

        return (path, jsonObj);
    }
    
    private string CreateTextMessage(string path, string body, string? contentType, string? requestId)
    {
        List<string> headers = [$"X-Timestamp:{GetTimestamp()}", $"Path:{path}"];

        if (requestId != null) headers.Add($"X-RequestId:{requestId}");
        if (contentType != null) headers.Add($"Content-Type:{contentType}");

        return $"{string.Join("\r\n", headers)}\r\n\r\n{body}";
    }
    private byte[] CreateBinaryMessage(string path, string? streamId, string requestId, byte[] data, string? contentType)
    {
        var headers = new List<string>
        {
            $"X-Timestamp:{GetTimestamp()}",
            $"Path:{path}",
            $"X-RequestId:{requestId}"
        };

        if (!string.IsNullOrEmpty(contentType)) headers.Add($"Content-Type:{contentType}");
        if (!string.IsNullOrEmpty(streamId)) headers.Add($"X-StreamId:{streamId}");

        string headerStr = string.Join("\r\n", headers);
        byte[] headerBytes = Encoding.UTF8.GetBytes(headerStr);
        ushort headerLen = (ushort)headerBytes.Length;

        byte[] result = new byte[2 + headerLen + data.Length];
        
        BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(0, 2), headerLen);
            
        Buffer.BlockCopy(headerBytes, 0, result, 2, headerLen);
        Buffer.BlockCopy(data, 0, result, 2 + headerLen, data.Length);

        return result;
    }
    private byte[] CreateWavHeader()
    {
        using var ms = new MemoryStream(44);
        using var writer = new BinaryWriter(ms, Encoding.ASCII);
    
        ushort channels = 1;
        ushort bitsPerSample = 16;
        ushort blockAlign = (ushort)(bitsPerSample / 8);
        int sampleRate = (int)_capture.GetSampleRate();
        int byteRate = sampleRate * (bitsPerSample / 8);
        
        writer.Write("RIFF"u8.ToArray());
        writer.Write(0u);
        writer.Write("WAVE"u8.ToArray());

        writer.Write("fmt "u8.ToArray());
        writer.Write(16u);
        writer.Write((ushort)1);
        writer.Write(channels);            
        writer.Write(sampleRate);          
        writer.Write(byteRate);            
        writer.Write(blockAlign);          
        writer.Write(bitsPerSample);       

        writer.Write("data"u8.ToArray());
        writer.Write(0u);

        return ms.ToArray();
    }
    
    private string GenerateUUID() => Guid.NewGuid().ToString().Replace("-", "");
    private string GenerateSecMsSec()
    {
        long ticks = DateTime.UtcNow.ToFileTimeUtc();
        long rounded = ticks - (ticks % 300_000_000L);

        string data = $"{rounded}{Constants.BING_TRUSTED_TOKEN}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(data));

        return Convert.ToHexString(hash);
    }
    private string GetTimestamp() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH\\:mm\\:ssZ", CultureInfo.InvariantCulture);

    public void Dispose()
    {
        // Unsubscribe like the other recognizers: the capture outlives
        // this recognizer across config restarts, and a stale
        // subscriber keeps sending every frame to its dead client.
        _capture.OnDataReceived -= OnAudioData;
        Stop();
        _client?.Dispose();
    }
}
