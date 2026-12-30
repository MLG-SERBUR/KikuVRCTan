// FORK (feed-overlay): pipeline orchestration for the native Uno host.
// Mirrors KikitanTranslator.Photino.Manager (upstream) without the web UI:
// same recognizers/translators/capture, plus the translation feed and the
// overlay feed pipe. Base is untouched; the feed is attached as a plain
// IOutput via Custom.

using System.Diagnostics;
using KikitanTranslator.Base;
using KikitanTranslator.Base.Outputs;
using KikitanTranslator.Base.Recognizers;
using KikitanTranslator.Base.Translators;
using KikitanTranslator.Addons;
using KikitanTranslator.Capture;
using KikitanTranslator.Recognizers;
using KikitanTranslator.Utility;
using Serilog;
using SoundFlow.Backends.MiniAudio;
using SoundFlow.Backends.MiniAudio.Enums;
using SoundFlow.Structs;

namespace KikitanTranslator.Uno;

public sealed class AppEngine : IDisposable
{
    public TranslationFeed Feed { get; } = new();

    // FORK: live (interim) transcription and optional translation for the
    // app log. Kikitan calls outputs with final=false for interims
    // (Bing/Gemini; Groq has none), so the mic/desktop feed outputs surface
    // the in-progress utterance here; its final clears it. The desktop live
    // entry also reaches the overlay separately from TranslationFeed.
    // Entry null = that side's utterance finished.
    public sealed record LiveFeedUpdate(bool FromDesktop, FeedEntry? Entry, bool SecondDesktop = false);
    public event Action<LiveFeedUpdate>? LiveFeedUpdated;

    public event Action<string>? StatusChanged;
    public event Action<bool>? MuteChanged;
    public event Action? ManualSendCompleted;

    // FORK: engine init runs on a background thread after the window is
    // up (window first, Start disabled until ready). These fire on that
    // thread; subscribers marshal to the UI thread themselves, like the
    // other engine events.
    public bool IsInitialized { get; private set; }
    public event Action? Initialized;
    public event Action<string>? InitializationFailed;

    private Kikitan? _microphoneKikitan;
    private Kikitan? _desktopKikitan;
    private Kikitan? _secondDesktopKikitan;
    // FORK: the current desktop (incoming) interim, for the overlay's
    // realtime transcription. Null when no utterance is in progress.
    // The mic interim is not tracked here — the overlay is incoming-only.
    private FeedEntry? _liveDesktopEntry;
    private FeedEntry? _liveSecondDesktopEntry;
    public FeedEntry[] LiveDesktopEntries =>
        new[] { _liveDesktopEntry, _liveSecondDesktopEntry }
            .Where(e => e != null).Cast<FeedEntry>().ToArray();
    // FORK: last forwarded recognizer status per pipeline, for the dedupe
    // in ForwardRecognizerStatus.
    private RecognizerStatus _lastMicStatus = RecognizerStatus.NotStarted;
    private RecognizerStatus _lastDesktopStatus = RecognizerStatus.NotStarted;
    private ITranslator? _translator;
    private Microphone? _mic;
    private Loopback? _loopback;
    private Loopback? _secondLoopback;
    private FeedPipeWriter? _feedWriter;
    private OscWatcher? _oscWatcher;
    private Process? _overlayProcess;
    private Process? _overlayKillIntentional;
    private Chatbox? _manualChatbox;
    private Chatbox? _micChatbox;

    private bool _running;
    private bool _isMuted;
    private readonly object _lifecycleLock = new();
    private volatile bool _disposed;
    // FORK: snapshot of the engine-relevant config at last Start, so a
    // config change can tell whether it needs an engine restart or is
    // overlay/UI-only (see OnConfigUpdated).
    private string? _engineConfigSnapshot;
    private System.Threading.Timer? _restartDebounce;
    private System.Threading.Timer? _memoryTimer;

    public bool IsRunning => _running;
    public bool IsMuted => _isMuted;

    public DeviceInfo[] GetMicrophones()
    {
        // FORK: no audio backend at all makes MiniAudioEngine throw;
        // the dropdown gets an empty list instead of the app dying in
        // MainPage's ctor.
        try
        {
            using var engine = new MiniAudioEngine(backendPriority: Microphone.BackendPriority);
            engine.UpdateAudioDevicesInfo();
            return engine.CaptureDevices;
        }
        catch (Exception e)
        {
            Log.Warning(e, "[FORK] No audio backend; microphone list empty");
            return [];
        }
    }

    // FORK: render (playback) devices for the incoming loopback source
    // dropdown. Names are NAudio FriendlyNames, matching what the
    // Loopback capture resolves.
    public string[] GetPlaybackDevices() => Loopback.GetRenderDevices();

    // FORK: FriendlyName of the system default mic, for the Mic
    // dropdown's "Default (<name>)" entry and the Mic label.
    public string GetDefaultMicrophoneName() => Loopback.GetDefaultCaptureDeviceName();

    // FORK: FriendlyName of the system default output device, for the
    // incoming dropdown's "Default Output (<name>)" entry.
    public string GetDefaultOutputDeviceName() => Loopback.GetDefaultRenderDeviceName();

    public void Initialize()
    {
        try
        {
            lock (_lifecycleLock)
            {
                if (_disposed) return;
                InitializeCore();
            }
            IsInitialized = true;
            Initialized?.Invoke();
        }
        catch (Exception e)
        {
            Log.Error(e, "[FORK] Engine initialization failed");
            InitializationFailed?.Invoke(e.Message);
        }
    }

    private void InitializeCore()
    {
        LogMemorySnapshot();
        _memoryTimer = new System.Threading.Timer(_ => LogMemorySnapshot(),
            null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

        var silero = Path.Combine(AppContext.BaseDirectory, "silero_vad.onnx");
        var errorHandler = new WinErrorHandler(msg => StatusChanged?.Invoke(msg));

        _mic = new Microphone(silero, errorHandler);
        _loopback = new Loopback(silero);
        _secondLoopback = new Loopback(silero,
            () => AppConfig.ConfigObject.SecondDesktopAudioDevice);

        _oscWatcher = new OscWatcher();
        _oscWatcher.MuteStatusChanged += muted =>
        {
            _isMuted = muted;
            MuteChanged?.Invoke(muted);
        };
        _oscWatcher.Start();

        // FORK: only incoming entries wake the overlay. Own-mic entries used
        // to trigger a pipe write (and overlay.Show()) with nothing new in it.
        Feed.EntryAdded += e => { if (e.FromDesktop) PushFeedToOverlay(); };
        AppConfig.OnUpdate += OnConfigUpdated;
        SyncLogCap();

        try
        {
            _feedWriter = new FeedPipeWriter();
            PushFeedToOverlay();
        }
        catch (Exception e)
        {
            Log.Warning(e, "[FORK] Overlay feed pipe unavailable; overlay will not receive the feed");
        }

        WatchMicrophone();
    }

    // FORK: launched from Start, not init — no idle overlay process
    // before the first Start, and Start relaunches it if it died.
    // Stop kills it (restart exempt); desktop position persists on
    // disk, hidden-by-user resets.
    private void LaunchOverlay()
    {
        if (_overlayProcess is { HasExited: false }) return;

        // Same exe, second process: shares the self-contained
        // runtime, keeps crash isolation. The old separate
        // framework-dependent overlay exe borrowing the flat runtime
        // via DOTNET_ROOT died at launch (shared/ layout required).
        try
        {
            var startInfo = new ProcessStartInfo(Environment.ProcessPath!)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("--overlay");
            startInfo.ArgumentList.Add("--parent-pid");
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString());
            _overlayProcess = Process.Start(startInfo);
            var proc = _overlayProcess!;
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                    Log.Warning("[FORK] Overlay stderr: {Line}", e.Data);
            };
            proc.BeginErrorReadLine();
            // Exit check: a dead-on-launch overlay was silent before.
            _ = Task.Run(async () =>
            {
                await proc.WaitForExitAsync();
                if (ReferenceEquals(_overlayKillIntentional, proc))
                    Log.Information("[FORK] Overlay process exited (intentional), code {Code}", proc.ExitCode);
                else
                    Log.Warning("[FORK] Overlay process exited, code {Code}", proc.ExitCode);
                if (ReferenceEquals(_overlayProcess, proc)) _overlayProcess = null;
                proc.Dispose();
            });
            Log.Information("[FORK] Overlay process launched");
        }
        catch (Exception e)
        {
            Log.Warning(e, "[FORK] Failed to launch overlay process");
        }
    }

    private void WatchMicrophone()
    {
        Task.Run(async () =>
        {
            while (!_disposed)
            {
                await Task.Delay(5000);
                if (_disposed) break;

                try
                {
                    var configured = AppConfig.ConfigObject.Microphone;
                    if (configured.Length == 0) continue;

                    using var engine = new MiniAudioEngine(backendPriority: Microphone.BackendPriority);
                    engine.UpdateAudioDevicesInfo();
                    if (engine.CaptureDevices.Any(d => d.Name == configured)) continue;

                    var devices = engine.CaptureDevices.ToList();
                    if (devices.Count == 0) continue;

                    var fallback = devices.FirstOrDefault(d => d.IsDefault);
                    if (fallback.Name == null) fallback = devices[0];

                    Log.Warning("[FORK] Configured mic gone; falling back to {Mic}", fallback.Name);
                    AppConfig.ConfigObject.Microphone = fallback.Name;
                }
                catch (Exception e)
                {
                    Log.Debug(e, "[FORK] Mic watch tick failed");
                }
            }
        });
    }

    // FORK: the log cap follows the Max log entries setting immediately
    // (no debounce — it is just an int); the overlay push below still
    // debounces. Called at startup and on every config change.
    private void SyncLogCap() =>
        Feed.MaxEntries = Math.Clamp(AppConfig.ConfigObject.LogMaxEntries, 10, 1000);

    private void OnConfigUpdated()
    {
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            SyncLogCap();
            // Debounce: a trackbar drag fires many updates; restart once it settles.
            _restartDebounce?.Dispose();
            _restartDebounce = new System.Threading.Timer(_ => ApplyConfigChanges(), null, 600, Timeout.Infinite);
        }
    }

    private void ApplyConfigChanges()
    {
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            PushFeedToOverlay(); // overlay settings apply from the push alone
            // FORK: restart only when an engine-relevant setting changed.
            // Overlay/UI/log tweaks used to restart the whole engine too:
            // Stop hid the overlay, Start re-showed the same feed, and
            // speech during the recognizer reconnect never landed — a few
            // tweaks in a row flipped the overlay back and forth over the
            // same lines with nothing new arriving.
            if (_running && EngineConfigSnapshot() != _engineConfigSnapshot)
                RestartIfRunning();
        }
    }

    // FORK: every config value except the overlay/UI/log/copy ones the
    // engine never reads at Start. Compared as one string; a difference
    // means a recognizer/translator/capture setting changed.
    private static string EngineConfigSnapshot()
    {
        var cfg = AppConfig.ConfigObject;
        var parts = new List<string>();
        foreach (var prop in typeof(ConfigObject).GetProperties())
        {
            var name = prop.Name;
            if (name.StartsWith("Overlay") || name.StartsWith("DesktopOverlay")
                || name.StartsWith("Log") || name.StartsWith("Copy")
                || name.StartsWith("Ui") || name is "Language" or "LightMode"
                or "QuickstartViewed" or "LastVersion" or "BergamotAutoDownload"
                or "AutoUpdateMode" or "SecondSourceColor")
                continue;
            parts.Add(name + "=" + Convert.ToString(
                prop.GetValue(cfg), System.Globalization.CultureInfo.InvariantCulture));
        }
        return string.Join(";", parts);
    }

    // FORK: VR texture pixels per centimeter of panel width. The VR
    // texture width is panel width times this, so panel width plus font
    // size dictate wrapping with no separate width setting.
    private const int VrTexturePxPerCm = 11;

    private static FeedPipeAnchorConfigDto AnchorConfig(int fontSize, int maxEntries, int widthCm, int opacity, int displaySec, int fadeoutSec, bool showOriginal, int maxWidthPx = 2000) => new()
    {
        FontSize = fontSize,
        MaxEntries = maxEntries,
        WidthCm = widthCm,
        Opacity = opacity,
        DisplayDurationSec = displaySec,
        FadeoutDurationSec = fadeoutSec,
        ShowOriginal = showOriginal,
        MaxWidthPx = maxWidthPx,
    };

    private FeedPipeConfigDto CurrentOverlayConfig()
    {
        var cfg = AppConfig.ConfigObject;
        return new()
        {
            HmdEnabled = cfg.OverlayHmdEnabled,
            LeftEnabled = cfg.OverlayLeftEnabled,
            RightEnabled = cfg.OverlayRightEnabled,
            // FORK: overlay messages carry no timestamp (log feed still has them).
            ShowTimestamps = false,
            // FORK: the desktop overlay stays closed while SteamVR is
            // running (when the setting is on) — the VR overlays cover it.
            // Checked fresh on every push, so starting/stopping SteamVR
            // mid-session takes effect on the next feed frame.
            // Desktop overlay is hosted by the main app now; the overlay
            // process only renders the VR anchors.
            DesktopOverlay = false,
            Running = _running,
            TranscriptionOnly = cfg.SpeechToTextOnly, SecondSourceColor = cfg.SecondSourceColor, InterimEllipsis = cfg.OverlayInterimEllipsis,
            Desktop = AnchorConfig(cfg.OverlayFontSizeDesktop, cfg.OverlayMaxEntriesDesktop, cfg.OverlayWidthCmDesktop, cfg.OverlayOpacityDesktop, cfg.OverlayDisplayDurationSecDesktop, cfg.OverlayFadeoutDurationSecDesktop, cfg.OverlayShowOriginalDesktop, cfg.OverlayMaxWidthPx),
            // FORK: VR texture width is derived from the panel width, not
            // a setting — panel width plus font size dictate wrapping.
            // 11 px/cm keeps the HMD feel (90cm -> ~1000px, font 36 ->
            // ~3.3cm tall text).
            Hmd = AnchorConfig(cfg.OverlayFontSizeHmd, cfg.OverlayMaxEntriesHmd, cfg.OverlayWidthCmHmd, cfg.OverlayOpacityHmd, cfg.OverlayDisplayDurationSecHmd, cfg.OverlayFadeoutDurationSecHmd, cfg.OverlayShowOriginalHmd, cfg.OverlayWidthCmHmd * VrTexturePxPerCm),
            Left = AnchorConfig(cfg.OverlayFontSizeLeft, cfg.OverlayMaxEntriesLeft, cfg.OverlayWidthCmLeft, cfg.OverlayOpacityLeft, cfg.OverlayDisplayDurationSecLeft, cfg.OverlayFadeoutDurationSecLeft, cfg.OverlayShowOriginalLeft, cfg.OverlayWidthCmLeft * VrTexturePxPerCm),
            Right = AnchorConfig(cfg.OverlayFontSizeRight, cfg.OverlayMaxEntriesRight, cfg.OverlayWidthCmRight, cfg.OverlayOpacityRight, cfg.OverlayDisplayDurationSecRight, cfg.OverlayFadeoutDurationSecRight, cfg.OverlayShowOriginalRight, cfg.OverlayWidthCmRight * VrTexturePxPerCm),
            PosXHmd = cfg.OverlayPosXHmd,
            PosYHmd = cfg.OverlayPosYHmd,
            PosZHmd = cfg.OverlayPosZHmd,
            PosXLeft = cfg.OverlayPosXLeft,
            PosYLeft = cfg.OverlayPosYLeft,
            PosZLeft = cfg.OverlayPosZLeft,
            PosXRight = cfg.OverlayPosXRight,
            PosYRight = cfg.OverlayPosYRight,
            PosZRight = cfg.OverlayPosZRight,
        };
    }

    // FORK: SteamVR is up when its server process runs (same check the
    // overlay process uses to decide whether to start OpenVR).
    private static bool IsSteamVrActive()
        => Process.GetProcessesByName("vrserver").Length > 0;

    private void PushFeedToOverlay()
    {
        try
        {
            var cfg = AppConfig.ConfigObject;
            // FORK: the pipe carries enough entries for the anchor with the
            // largest max-entries; each renderer takes its own share.
            var cap = Math.Max(1, new[] { cfg.OverlayMaxEntriesDesktop, cfg.OverlayMaxEntriesHmd, cfg.OverlayMaxEntriesLeft, cfg.OverlayMaxEntriesRight }.Max());
            var entries = Feed.GetSnapshot()
                // FORK: overlay is incoming-only; own mic translations never shown here.
                .Where(e => e.FromDesktop)
                .TakeLast(cap)
                .ToArray();
            _feedWriter?.Write(entries, CurrentOverlayConfig(), LiveDesktopEntries);
        }
        catch (Exception e)
        {
            Log.Debug(e, "[FORK] Feed pipe write failed");
        }
    }

    public void Start()
    {
        if (_disposed) return;
        if (_running) { RestartIfRunning(); return; }
        if (_mic == null || _loopback == null) return;

        var cfg = AppConfig.ConfigObject;
        Log.Information("[FORK] Start: recognizer={R} translator={T} interimTranslator={I} mic={M} desktop={D} chatbox={C}",
            cfg.Recognizer, cfg.Translator, cfg.InterimTranslator, cfg.MicTranslation, cfg.DesktopTranslation, cfg.SendToChatbox);

        _translator = CreateTranslator();
        if (_translator == null) return;

        var hasCloudflareCredentials =
            !string.IsNullOrWhiteSpace(cfg.CloudflareAccountId) &&
            !string.IsNullOrWhiteSpace(cfg.CloudflareApiToken);
        if (cfg.InterimTranslator == 1 && cfg.Recognizer is 0 or 3 && !hasCloudflareCredentials)
            Log.Warning("[FORK] Cloudflare interim translation is selected, but its account ID or API token is missing");
        else if (cfg.InterimTranslator != 0 && cfg.Recognizer == 1)
            Log.Information("[FORK] Interim translation is idle because the Groq recognizer emits finals only");
        else if (cfg.InterimTranslator != 0 && cfg.Recognizer == 2)
            Log.Information("[FORK] Interim translation is idle because the Gemini recognizer supplies its own translations");

        // FORK: Bergamot models download on first use; start that at
        // engine start so the first utterance is not the trigger.
        BergamotTranslator.AutoDownload = cfg.BergamotAutoDownload;
        if (cfg.Translator == 2 || cfg.InterimTranslator == 2)
            BergamotTranslator.Prewarm(cfg.SourceLanguage, cfg.TargetLanguage);

        // FORK: SenseVoice exists only when its addon pack is installed;
        // a config pointing at it without the pack falls back to Bing.
        IRecognizer CreateRecognizer(ICapture capture, Func<bool>? silenceAudio) => cfg.Recognizer switch
        {
            1 => new GroqRecognizer(capture, silenceAudio),
            2 => new Gemini(capture, silenceAudio),
            3 when AddonPacks.SenseVoice.IsInstalled => new SenseVoiceRecognizer(capture, silenceAudio),
            3 => LogSenseVoiceMissing(capture, silenceAudio),
            _ => new Bing(capture, silenceAudio),
        };

        IRecognizer LogSenseVoiceMissing(ICapture capture, Func<bool>? silenceAudio)
        {
            Log.Warning("[FORK] SenseVoice selected but addon pack not installed; using Bing");
            return new Bing(capture, silenceAudio);
        }

        ITranslator? CreateInterimTranslatorForPipeline() => cfg.Recognizer is 0 or 3
            ? cfg.InterimTranslator switch
            {
                1 when hasCloudflareCredentials =>
                    new CloudflareTranslator(cfg.CloudflareAccountId, cfg.CloudflareApiToken),
                2 => new BergamotTranslator(),
                _ => null,
            }
            : null;

        LaunchOverlay();

        var errorHandler = new WinErrorHandler(msg => StatusChanged?.Invoke(msg));

        // Second incoming app on = duo incoming, mic pipeline skipped.
        var secondDesktop = cfg.SecondIncomingEnabled
            && cfg.SecondDesktopAudioDevice.Length > 0
            && _secondLoopback != null;
        if (cfg.MicTranslation && !secondDesktop)
        {
            Func<bool> silenceMicAudio = () => AppConfig.ConfigObject.DisableWhenMuted && _isMuted;
            IRecognizer rMic = CreateRecognizer(_mic, silenceMicAudio);

            // FORK: speech typing indicator — mic interims drive it via this
            // callback; desktop (incoming) speech and typed text never do.
            _micChatbox = cfg.SendToChatbox ? new Chatbox(() => ManualSendCompleted?.Invoke()) : null;
            var chatbox = _micChatbox;
            _microphoneKikitan = new Kikitan(rMic, _translator, errorHandler, false,
                // FORK: when "disable when muted" is on, drop mic input at recognition
                // time (no transcription/translation). In-flight items already queued
                // still send, so muting mid-utterance doesn't kill them.
                () => !(cfg.DisableWhenMuted && _isMuted),
                chatbox == null ? null : typing => chatbox.SetTyping(typing),
                interimTranslator: CreateInterimTranslatorForPipeline());
            // FORK: surface connect/disconnect in the status text (see
            // ForwardRecognizerStatus).
            _microphoneKikitan.OnRecognizerStatusChanged += status => ForwardRecognizerStatus(false, status);
            // FORK: own mic is always in the feed now (no toggle). The
            // interim branch feeds the live log entry; the final clears
            // it and lands as a normal entry.
            _microphoneKikitan.AddOutput(new Custom((r, t, f) =>
            {
                if (f)
                {
                    LiveFeedUpdated?.Invoke(new LiveFeedUpdate(false, null));
                    Feed.Add(false, r, t);
                }
                else
                {
                    LiveFeedUpdated?.Invoke(new LiveFeedUpdate(false,
                        new FeedEntry { Timestamp = DateTime.Now, FromDesktop = false, Original = r, Translation = t }));
                }
            }, false));

            if (chatbox != null)
            {
                // FORK: no mute check here; muting is enforced at recognition time so
                // in-flight translations still complete.
                _microphoneKikitan.AddOutput(new Custom(
                    (r, t, f) => chatbox.Send(r, t, f),
                    true,
                    (r, t) => chatbox.SendManual(r, t),
                    chatbox.ManualSendFailed,
                    onReserveFinal: chatbox.ReserveFinal,
                    onCompleteFinal: chatbox.CompleteFinal));
            }

            if (cfg.SendUserData) _microphoneKikitan.AddOutput(new OSC("/microphone"));

            _microphoneKikitan.Start();
        }

        Kikitan StartDesktopPipeline(Loopback loopback, bool second)
        {
            var source = second
                ? cfg.SecondDesktopAudioDevice.StartsWith(Loopback.ProcessPrefix)
                    ? cfg.SecondDesktopAudioDevice[Loopback.ProcessPrefix.Length..]
                    : cfg.SecondDesktopAudioDevice
                : "";
            IRecognizer rDesktop = CreateRecognizer(loopback, null);
            var kikitan = new Kikitan(rDesktop, _translator, errorHandler, true,
                interimTranslator: second ? null : CreateInterimTranslatorForPipeline(),
                transcriptionOnly: second);
            kikitan.OnRecognizerStatusChanged += status => ForwardRecognizerStatus(true, status);
            // Same live/final split as the mic side. Each incoming
            // source keeps its own live entry for feed and overlay.
            kikitan.AddOutput(new Custom((r, t, f) =>
            {
                if (f)
                {
                    if (second) _liveSecondDesktopEntry = null;
                    else _liveDesktopEntry = null;
                    LiveFeedUpdated?.Invoke(new LiveFeedUpdate(true, null, second));
                    Feed.Add(true, r, t, source);
                }
                else
                {
                    var entry = new FeedEntry { Timestamp = DateTime.Now, FromDesktop = true, Original = r, Translation = t, Source = source };
                    if (second) _liveSecondDesktopEntry = entry;
                    else _liveDesktopEntry = entry;
                    LiveFeedUpdated?.Invoke(new LiveFeedUpdate(true, entry, second));
                    PushFeedToOverlay();
                }
            }, false));
            if (cfg.SendUserData) kikitan.AddOutput(new OSC("/desktop"));
            kikitan.Start();
            return kikitan;
        }

        if (cfg.DesktopTranslation)
            _desktopKikitan = StartDesktopPipeline(_loopback, second: false);
        if (secondDesktop)
            _secondDesktopKikitan = StartDesktopPipeline(_secondLoopback!, second: true);

        _running = true;
        StatusChanged?.Invoke("Running");
        // FORK: baseline for OnConfigUpdated's restart check. Taken at
        // the end of Start so config writes during Start itself (mic
        // fallback persisting the device it picked) don't read as a
        // change needing another restart.
        _engineConfigSnapshot = EngineConfigSnapshot();
        // FORK: a restart (config change) stops then starts — re-show the
        // overlay with the feed so far, so a settings tweak doesn't leave
        // it hidden until the next message. Nothing to show on a fresh
        // start with an empty feed, so don't push an empty window.
        if (Feed.GetSnapshot().Length > 0) PushFeedToOverlay();
    }

    // FORK: recognizer connect/disconnect was invisible in the status text
    // (nothing subscribed to OnRecognizerStatusChanged) — a reconnecting
    // mic just showed "Running". Forward it, deduped per pipeline, so a
    // disconnect/reconnect shows in the thingy. Running fires on every
    // turn start, so without the dedupe it would spam the status text.
    private void ForwardRecognizerStatus(bool desktop, RecognizerStatus status)
    {
        if (desktop)
        {
            if (status == _lastDesktopStatus) return;
            _lastDesktopStatus = status;
        }
        else
        {
            if (status == _lastMicStatus) return;
            _lastMicStatus = status;
        }
        StatusChanged?.Invoke(status switch
        {
            RecognizerStatus.Connecting => desktop ? "Desktop connecting…" : "Mic connecting…",
            RecognizerStatus.Running => "Running",
            _ => desktop ? "Desktop disconnected" : "Mic disconnected",
        });
    }

    // FORK: typed text to send. With the mic pipeline running it goes
    // through Kikitan (same translator, chatbox, feed, and OSC outputs as
    // speech), bypassing the mute gate, so it works while muted. Without
    // it — engine stopped, or "Translate my speech" off — it goes
    // standalone on a background thread and dispatches to the same outputs
    // directly, so no Start is needed to send text. With "Translate my
    // speech" off the text goes out verbatim (no translation); otherwise
    // it is translated. Returns false only on blank text; standalone runs
    // async, so true means accepted, not yet sent.
    public bool ManualTranslate(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        if (_microphoneKikitan != null && AppConfig.ConfigObject.MicTranslation)
        {
            _microphoneKikitan.ManualTranslate(text);
            return true;
        }
        _ = Task.Run(() => ManualTranslateStandalone(text));
        return true;
    }

    private void ManualTranslateStandalone(string text)
    {
        var cfg = AppConfig.ConfigObject;
        // FORK: "translate my speech" off = the Send box is a plain
        // chatbox: typed text goes out verbatim, with no translation and
        // no "(original)" suffix. Same outputs as a translated send (feed,
        // OSC user data, chatbox), with an empty translation like the
        // transcription-only path.
        if (!cfg.MicTranslation)
        {
            Feed.Add(false, text, "");
            if (cfg.SendUserData) new OSC("/microphone").Send(text, "", true);
            if (cfg.SendToChatbox) ManualChatbox.SendManualVerbatim(text);
            return;
        }
        string? translated;
        if (cfg.SpeechToTextOnly)
        {
            translated = "";
        }
        else
        {
            using var translator = CreateTranslator();
            if (translator == null)
            {
                StatusChanged?.Invoke("Translator unavailable: check API key");
                if (cfg.SendToChatbox) ManualChatbox.ManualSendFailed();
                return;
            }
            try
            {
                // Mic direction: own text, source -> target.
                translated = translator.Translate(text, cfg.SourceLanguage, cfg.TargetLanguage);
            }
            catch (Exception e)
            {
                Log.Error(e, "[FORK] Manual translation failed");
                StatusChanged?.Invoke("Translation failed");
                if (cfg.SendToChatbox) ManualChatbox.ManualSendFailed();
                return;
            }
        }
        if (translated == null)
        {
            Log.Warning("[FORK] Manual translation returned no result");
            StatusChanged?.Invoke("Translation failed");
            if (cfg.SendToChatbox) ManualChatbox.ManualSendFailed();
            return;
        }

        // Same outputs as the mic pipeline: feed (always on now), OSC
        // user data, chatbox (which also clears the typing indicator).
        Feed.Add(false, text, translated);
        if (cfg.SendUserData) new OSC("/microphone").Send(text, translated, true);
        if (cfg.SendToChatbox) ManualChatbox.SendManual(text, translated);
    }

    // FORK: one chatbox for the manual path (send + typing indicator),
    // created on demand so neither needs the engine started.
    private Chatbox ManualChatbox => _manualChatbox ??= new Chatbox(() => ManualSendCompleted?.Invoke());

    // FORK: typing indicator for the Send text box. Plain OSC, so it works
    // without Start. Gated on SendToChatbox: no chatbox, no indicator.
    public void SetTyping(bool typing)
    {
        if (!AppConfig.ConfigObject.SendToChatbox) return;
        (_micChatbox ?? ManualChatbox).SetTyping(typing);
    }

    // FORK: interim typed text to the chatbox while composing, under
    // the same Send Text Automatically option as speech interims.
    // Plain OSC like the typing indicator; works without Start.
    public void ClearChatbox()
    {
        if (!AppConfig.ConfigObject.SendToChatbox) return;
        (_micChatbox ?? ManualChatbox).Clear();
    }

    public void SendTypingPreview(string text)
    {
        var cfg = AppConfig.ConfigObject;
        if (!cfg.SendToChatbox || !cfg.SendWithoutWaitingForFinish) return;
        (_micChatbox ?? ManualChatbox).SendTypingPreview(text);
    }

    // FORK: killOverlay is false only for RestartIfRunning — a settings
    // change while running must not relaunch the overlay process. A
    // user Stop (and Dispose) kills it: Start launches it, Stop ends
    // it. Desktop position persists on disk; hidden-by-user resets.
    public void Stop(bool killOverlay = true)
    {
        _microphoneKikitan?.Dispose();
        _microphoneKikitan = null;
        _micChatbox?.Dispose();
        _micChatbox = null;
        _desktopKikitan?.Dispose();
        _desktopKikitan = null;
        _secondDesktopKikitan?.Dispose();
        _secondDesktopKikitan = null;
        _liveDesktopEntry = null;
        _liveSecondDesktopEntry = null;
        _running = false;
        StatusChanged?.Invoke("Stopped");
        // FORK: the overlay is only active while started — push the
        // stopped frame so the overlay hides now, instead of leaving
        // the last frame up. (Moot when killing it below; needed on
        // the restart path, where the process stays alive.)
        PushFeedToOverlay();
        if (killOverlay) KillOverlay();
    }

    private void KillOverlay()
    {
        try
        {
            if (_overlayProcess is { HasExited: false })
            {
                _overlayKillIntentional = _overlayProcess;
                _overlayProcess.Kill();
                // Wait for actual exit: the overlay's single-instance
                // check would reject the next launch if the old process
                // is still tearing down on a quick Stop→Start.
                _overlayProcess.WaitForExit(2000);
            }
        }
        catch { /* already gone */ }
        _overlayProcess = null;
    }

    public void RestartIfRunning()
    {
        if (!_running) return;
        Stop(killOverlay: false);
        Start();
    }

    private static ITranslator? CreateTranslator()
    {
        var cfg = AppConfig.ConfigObject;
        if (cfg.Translator == 1)
        {
            if (string.IsNullOrEmpty(cfg.GroqApiKey))
            {
                Log.Error("[FORK] Groq API key missing");
                return null;
            }
            return new GroqTranslator();
        }
        // FORK: Translator == 2 is Bergamot (local). It was the Gemini
        // stub before 2026-12-20, removed from the UI then, so a saved
        // 2 from that era now means Bergamot.
        if (cfg.Translator == 2) return new BergamotTranslator();
        return new GoogleTranslate();
    }

    public void Dispose()
    {
        // Closing (shutdown update check) and Closed can both run.
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            _disposed = true;
            AppConfig.OnUpdate -= OnConfigUpdated;
            _memoryTimer?.Dispose();
            _restartDebounce?.Dispose();
            Stop();
            _manualChatbox?.Dispose();
            _manualChatbox = null;
            Interlocked.Exchange(ref _feedWriter, null)?.Dispose();
            _oscWatcher?.Dispose();
        }
    }

    private static void LogMemorySnapshot()
    {
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var gcBytes = GC.GetTotalMemory(false);
        var workingSetBytes = process.WorkingSet64;
        var privateBytes = process.PrivateMemorySize64;
        Log.Information(
            "[MEMORY] GC.GetTotalMemory(false)={GcBytes} bytes ({GcMiB:F1} MiB); Process.WorkingSet64={WorkingSetBytes} bytes ({WorkingSetMiB:F1} MiB); Process.PrivateMemorySize64={PrivateBytes} bytes ({PrivateMiB:F1} MiB)",
            gcBytes, gcBytes / 1048576d,
            workingSetBytes, workingSetBytes / 1048576d,
            privateBytes, privateBytes / 1048576d);
    }

    private sealed class WinErrorHandler(Action<string> onError) : IErrorHandler
    {
        public void OnError(string message)
        {
            Log.Error("[FORK] {Msg}", message);
            onError(message);
        }
    }
}
