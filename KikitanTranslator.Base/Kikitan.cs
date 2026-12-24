using System.Globalization;
using System.Threading;
using KikitanTranslator.Base.Outputs;
using KikitanTranslator.Base.Translators;
using KikitanTranslator.Recognizers;
using KikitanTranslator.Utility;
using Serilog;

namespace KikitanTranslator.Base;

public class Kikitan : IDisposable
{
    private IRecognizer _recognizer;
    private ITranslator _translator;
    private readonly ITranslator? _interimTranslator;
    private IErrorHandler _errorHandler;
    private List<IOutput> _outputs = [];

    private sealed class DelayedOutputItem(string text, bool manual)
    {
        public string Text { get; } = text;
        public bool Manual { get; } = manual;
        public Dictionary<IOutput, object?> Reservations { get; } = new();
    }

    private readonly Queue<DelayedOutputItem> _queue = new();
    private readonly object _queueLock = new();
    private readonly SemaphoreSlim _queueSignal = new(0);
    // AppEngine shares one translator across the mic and desktop pipelines.
    private static readonly SemaphoreSlim FinalTranslationLock = new(1, 1);

    private bool DelayedOutputBusy()
    {
        lock (_queueLock)
            return _queue.Count > 0;
    }

    // FORK: feed and overlay always receive interims. Chatbox accepts only
    // translation updates, except in transcription-only mode. Its presenter
    // keeps the newest preview while ordered finals wait for Google.
    private void SendInterimToOutputs(string text, string translated,
        bool translationUpdate = false)
    {
        var delayedBusy = DelayedOutputBusy();
        var delayedAllowed = translationUpdate
            || AppConfig.ConfigObject.SpeechToTextOnly;
        foreach (var output in _outputs)
        {
            if (output.IsDelayed() && !delayedAllowed) continue;
            if (output.IsDelayed() && delayedBusy && !output.BuffersInterimsWhileFinalPending) continue;
            output.Send(text, translated, false);
        }
    }

    private bool _running;
    private bool _isLoopback;
    // FORK: optional gate checked at recognition time (not send time).
    // Used as a backstop for recognition results that arrive while muted.
    private readonly Func<bool>? _shouldProcess;
    private bool _utteranceStarted;
    // FORK: true once any interim for the current utterance arrived while
    // the gate was closed. A final for muted-period audio can arrive after
    // the gate reopens (unmute) — the gate check at final time would pass
    // it — so this flag, not the current gate state, decides whether the
    // final goes out. Cleared only by an interim that passes the gate
    // (a clean utterance starting after the reopen), never by a final:
    // Groq sends an empty final at speech-end before the real transcript
    // final, and that empty final must not clear it.
    private bool _utteranceMuted;
    private readonly object _gateLock = new object();
    // FORK: set by ManualTranslate. Typed text is an explicit user action,
    // not mic input, so it bypasses the mute gate and leaves mic utterance
    // state untouched.
    private bool _manualBypass;
    // FORK: speech typing indicator callback (mic pipeline only, wired by
    // AppEngine to the Chatbox). True on mic interims, false the moment a
    // mic final arrives — before translation, so a slow translator can't
    // hold the indicator — and on a 3s interim-idle timeout if the final
    // is late (noisy room keeping the turn alive). Manual (typed) finals
    // never touch it; MainForm owns typed typing.
    private readonly Action<bool>? _onTyping;
    // FORK: speech typing idle timeout (see _onTyping). Bing only ends a
    // turn — and only then does the final clear typing — after silence, so
    // in a noisy room the turn can stay alive long after the user stopped
    // speaking. No mic interim for 3s means the user stopped; clear the
    // indicator now. The later final clears again (idempotent).
    private DateTime _lastMicInterimAt = DateTime.MinValue;
    private bool _speechTypingOn;
    private Timer? _typingIdleTimer;
    private readonly object _interimLock = new();
    private string _currentInterimText = "";
    private string _lastScheduledInterimSource = "";
    private string _lastTranslatedInterimSource = "";
    private string _lastInterimTranslation = "";
    private InterimTranslationRequest? _pendingInterimRequest;
    private long _interimGeneration;
    private long _interimRequestVersion;
    private int _interimFailureCount;
    private bool _interimFailedForUtterance;
    private bool _interimFinalized = true;
    private bool _interimWorkerRunning;

    private sealed record InterimTranslationRequest(
        long Generation,
        long Version,
        string StableSource,
        string SourceLanguage,
        string TargetLanguage);

    public event OnRecognizerStatus? OnRecognizerStatusChanged;

    public Kikitan(IRecognizer recognizer, ITranslator translator, IErrorHandler errorHandler, bool loopback, Func<bool>? shouldProcess = null, Action<bool>? onTyping = null, ITranslator? interimTranslator = null)
    {
        _recognizer = recognizer;
        _translator = translator;
        _interimTranslator = interimTranslator;
        _errorHandler = errorHandler;
        _shouldProcess = shouldProcess;
        _onTyping = onTyping;

        recognizer.OnRecognitionReceived += OnRecognition;
        recognizer.OnRecognizerStatusChanged += OnRecognizerStatus;
        
        _isLoopback = loopback;
        
        Log.Information($"[KKTN] Kikitan is starting up: desktop={_isLoopback}, recognizer={_recognizer.GetType().Name}, translator={_translator.GetType().Name}");
    }

    public void AddOutput(IOutput output) => _outputs.Add(output);

    public void Start()
    {
        // FORK: transcription-only has no target language — the To
        // dropdown shows "Transcription only" and TargetLanguage is
        // whatever it was before (default "ja"), so the loopback
        // recognizer would transcribe as that stale language. In that
        // mode transcribe in the From language instead, like the mic.
        var language = _isLoopback && !AppConfig.ConfigObject.SpeechToTextOnly
            ? AppConfig.ConfigObject.TargetLanguage
            : AppConfig.ConfigObject.SourceLanguage;
        _recognizer.Start(language, _errorHandler);
        _running = true;
        Log.Information($"[KKTN] Recognizer start result: desktop={_isLoopback}, status={_recognizer.Status()}");

        _typingIdleTimer?.Dispose();
        _typingIdleTimer = new Timer(_ => CheckSpeechTypingIdle(), null, 500, 500);

        _ = Task.Run(QueueWorker);
    }

    public void Stop()
    {
        _recognizer.Stop();
        _running = false;
        _queueSignal.Release();
        CompleteInterimTranslation();
        StopSpeechTyping();
        Log.Information("[KKTN] Kikitan has stopped");
    }

    private void OnRecognition(string text, bool final)
    {
        if (final) Log.Debug($"[KKTN] Final recognition received: desktop={_isLoopback}, chars={text.Length}, running={_running}");
        // The recognizers receive silence while muted, so let an utterance
        // that began before mute reach its own final. Results for an
        // utterance that began while muted remain gated, including finals
        // that arrive after unmuting.
        bool gateOpen = _shouldProcess == null || _shouldProcess();
        bool isManual = false;
        bool drop = false;
        lock (_gateLock)
        {
            if (!final)
            {
                if (gateOpen)
                {
                    _utteranceMuted = false;
                    _utteranceStarted = true;
                }
                else if (!_utteranceStarted)
                {
                    _utteranceMuted = true;
                    Log.Debug($"[KKTN] Recognition dropped by gate: desktop={_isLoopback}, final={final}");
                    drop = true;
                }
            }
            else
            {
                isManual = _manualBypass;
                _manualBypass = false;
                if (!isManual)
                {
                    if (_utteranceMuted)
                    {
                        Log.Debug($"[KKTN] Final dropped: utterance was muted: desktop={_isLoopback}");
                        drop = true;
                    }
                    else if (!_utteranceStarted && !gateOpen)
                    {
                        Log.Debug($"[KKTN] Recognition dropped by gate: desktop={_isLoopback}, final={final}");
                        drop = true;
                    }
                    else
                    {
                        _utteranceStarted = false;
                        _utteranceMuted = !gateOpen;
                    }
                }
            }
        }
        if (!final)
        {
            if (drop) return;
        }
        else if (drop) return;
        if (!final)
        {
            // FORK: mic interims mean the user is speaking — show the typing
            // indicator. Desktop (incoming) interims never drive it, and
            // gate-dropped interims return above without reaching here.
            if (!_isLoopback)
            {
                _onTyping?.Invoke(true);
                _lastMicInterimAt = DateTime.UtcNow;
                _speechTypingOn = true;
            }
            if (AppConfig.ConfigObject.Recognizer == 2)
            {
                SendInterimToOutputs(text.Split("|")[0], text.Split("|")[1], translationUpdate: true);
            }
            else if (_interimTranslator != null && !AppConfig.ConfigObject.SpeechToTextOnly)
            {
                SendInterim(text);
            }
            else
            {
                SendInterimToOutputs(text, "");
            }
            return;
        }

        ProcessFinal(text, isManual);
    }

    private void ProcessFinal(string text, bool manual = false)
    {
        // FORK: the user stopped speaking the moment the final arrives, so
        // clear the typing indicator before the ordered worker translates it.
        ClearSpeechTyping(manual);
        var interimTranslation = !manual && text.Length > 0
            ? CompleteInterimTranslation(text)
            : "";
        // FORK: manual text is plain typed text, not a Gemini recognizer
        // "input|output" pair, so it always goes through the translator even
        // when the Gemini recognizer is selected (which otherwise forwards
        // its own already-translated output and would split-crash on "|").
        if (!manual && AppConfig.ConfigObject.Recognizer == 2)
        {
            foreach (var output in _outputs)
            {
                output.Send(text.Split("|")[0], text.Split("|")[1], true);
            }

            return;
        }

        // FORK: this pre-translation update goes to non-delayed outputs
        // only. Sending it to the chatbox showed the original alone as
        // if it were the final, seconds before the queued translated
        // final replaced it (or interims clobbered it first).
        foreach (var output in _outputs.Where(v => !v.IsDelayed()))
        {
            output.Send(text, interimTranslation, false);
        }

        if (text.Length == 0) return;

        var item = new DelayedOutputItem(text, manual);
        lock (_queueLock)
        {
            foreach (var output in _outputs.Where(v => v.IsDelayed()))
                item.Reservations.Add(output, output.ReserveFinal(text, manual));
            _queue.Enqueue(item);
            Log.Debug($"[KKTN] Final queued for ordered translation: desktop={_isLoopback}, depth={_queue.Count}, chars={text.Length}");
        }
        _queueSignal.Release();
    }

    private void NotifyManualSendFailed()
    {
        foreach (var output in _outputs) output.ManualSendFailed();
    }

    private void SendInterim(string text)
    {
        bool startWorker = false;
        lock (_interimLock)
        {
            if (_interimFinalized)
            {
                _interimGeneration++;
                _interimFinalized = false;
                _currentInterimText = "";
                _lastScheduledInterimSource = "";
                _lastTranslatedInterimSource = "";
                _lastInterimTranslation = "";
                _interimFailureCount = 0;
                _interimFailedForUtterance = false;
            }

            var previous = _currentInterimText;
            _currentInterimText = text;
            if (_lastTranslatedInterimSource.Length > 0 &&
                !text.StartsWith(_lastTranslatedInterimSource, StringComparison.Ordinal))
            {
                _lastTranslatedInterimSource = "";
                _lastInterimTranslation = "";
            }

            var stableSource = GetStableInterimSource(previous, text);
            if (!_interimFailedForUtterance && ShouldScheduleInterim(stableSource, _lastScheduledInterimSource))
            {
                _lastScheduledInterimSource = stableSource;
                var config = AppConfig.ConfigObject;
                var source = _isLoopback ? config.TargetLanguage : config.SourceLanguage;
                var target = _isLoopback ? config.SourceLanguage : config.TargetLanguage;
                _pendingInterimRequest = new InterimTranslationRequest(
                    _interimGeneration,
                    ++_interimRequestVersion,
                    stableSource,
                    source,
                    target);

                if (!_interimWorkerRunning)
                {
                    _interimWorkerRunning = true;
                    startWorker = true;
                }
            }

            if (startWorker)
                _ = Task.Run(ProcessInterimTranslationQueueAsync);

            SendInterimToOutputs(text, _lastInterimTranslation);
        }
    }

    private async Task ProcessInterimTranslationQueueAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(800)).ConfigureAwait(false);

                InterimTranslationRequest request;
                lock (_interimLock)
                {
                    if (_interimFinalized || _pendingInterimRequest == null)
                    {
                        _interimWorkerRunning = false;
                        return;
                    }

                    request = _pendingInterimRequest;
                    _pendingInterimRequest = null;
                }

                string? translated;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    translated = _interimTranslator!.Translate(
                        request.StableSource,
                        request.SourceLanguage,
                        request.TargetLanguage);
                }
                catch (Exception e)
                {
                    Log.Warning(e, "[KKTN] Interim translation failed: desktop={Desktop}", _isLoopback);
                    RecordInterimFailure(request);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(translated))
                {
                    RecordInterimFailure(request);
                    continue;
                }

                lock (_interimLock)
                {
                    if (_interimFinalized ||
                        request.Generation != _interimGeneration ||
                        request.Version != _interimRequestVersion)
                        continue;

                    _lastInterimTranslation = translated;
                    _lastTranslatedInterimSource = request.StableSource;
                    _interimFailureCount = 0;
                    Log.Debug("[KKTN] Interim translation completed: desktop={Desktop}, elapsedMs={ElapsedMs}, sourceChars={SourceChars}, translationChars={TranslationChars}",
                        _isLoopback, timer.ElapsedMilliseconds, request.StableSource.Length, translated.Length);
                    SendInterimToOutputs(_currentInterimText, translated, translationUpdate: true);
                }
            }
        }
        catch (Exception e)
        {
            Log.Warning(e, "[KKTN] Interim translation worker stopped unexpectedly: desktop={Desktop}", _isLoopback);
            bool restartWorker = false;
            lock (_interimLock)
            {
                _interimWorkerRunning = false;
                if (!_interimFinalized && _pendingInterimRequest != null)
                {
                    _interimWorkerRunning = true;
                    restartWorker = true;
                }
            }

            if (restartWorker) _ = Task.Run(ProcessInterimTranslationQueueAsync);
        }
    }

    private void RecordInterimFailure(InterimTranslationRequest request)
    {
        lock (_interimLock)
        {
            if (_interimFinalized || request.Generation != _interimGeneration) return;

            _interimFailureCount++;
            if (_interimFailureCount < 3) return;

            _interimFailedForUtterance = true;
            _pendingInterimRequest = null;
            _interimRequestVersion++;
            Log.Warning("[KKTN] Interim translation disabled for this utterance after 3 failures: desktop={Desktop}", _isLoopback);
        }
    }

    private string CompleteInterimTranslation(string finalText = "")
    {
        lock (_interimLock)
        {
            var lastTranslation = finalText.Length > 0 &&
                                  _lastTranslatedInterimSource.Length > 0 &&
                                  finalText.StartsWith(_lastTranslatedInterimSource, StringComparison.Ordinal)
                ? _lastInterimTranslation
                : "";
            _interimGeneration++;
            _interimRequestVersion++;
            _interimFinalized = true;
            _currentInterimText = "";
            _lastScheduledInterimSource = "";
            _lastTranslatedInterimSource = "";
            _lastInterimTranslation = "";
            _pendingInterimRequest = null;
            _interimFailureCount = 0;
            _interimFailedForUtterance = false;
            return lastTranslation;
        }
    }

    private static bool ShouldScheduleInterim(string stableSource, string lastScheduledSource)
    {
        if (string.IsNullOrWhiteSpace(stableSource) || stableSource == lastScheduledSource) return false;
        if (lastScheduledSource.Length == 0) return stableSource.Length >= 4 || EndsWithClausePunctuation(stableSource);
        if (lastScheduledSource.StartsWith(stableSource, StringComparison.Ordinal)) return false;
        if (stableSource.StartsWith(lastScheduledSource, StringComparison.Ordinal))
            return stableSource.Length - lastScheduledSource.Length >= 3 || EndsWithClausePunctuation(stableSource);
        return true;
    }

    private static string GetStableInterimSource(string previous, string current)
    {
        if (string.IsNullOrWhiteSpace(current)) return "";

        for (var i = current.Length - 2; i >= 0; i--)
        {
            if (IsClausePunctuation(current[i]) && !string.IsNullOrWhiteSpace(current[(i + 1)..]))
                return current[..(i + 1)].Trim();
        }

        var commonLength = 0;
        while (commonLength < previous.Length && commonLength < current.Length && previous[commonLength] == current[commonLength])
            commonLength++;

        var stable = current[..commonLength].TrimEnd();
        if (stable.Length == 0) return "";

        var lastWhitespace = stable.LastIndexOfAny([' ', '\t', '\r', '\n']);
        if (lastWhitespace >= 0) return stable[..lastWhitespace].TrimEnd();

        var textElements = StringInfo.ParseCombiningCharacters(stable);
        return textElements.Length > 2 ? stable[..textElements[^2]].TrimEnd() : "";
    }

    private static bool EndsWithClausePunctuation(string text)
        => text.Length > 0 && IsClausePunctuation(text[^1]);

    private static bool IsClausePunctuation(char value)
        => value is '.' or '!' or '?' or ';' or '。' or '！' or '？' or '；';

    // FORK: mic finals clear the speech typing indicator up front, before
    // translation — a slow translator must not hold it — and the idle
    // timeout covers finals that never arrive. Manual (typed) finals never
    // touch it; MainForm owns typed typing.
    private void ClearSpeechTyping(bool manual)
    {
        if (manual || _isLoopback) return;
        _speechTypingOn = false;
        _onTyping?.Invoke(false);
    }

    // FORK: speech typing idle timeout (see _lastMicInterimAt). No mic
    // interim for 3s means the user stopped speaking, even if Bing has
    // not ended the turn yet — clear the indicator now instead of waiting
    // for the final. Runs on a thread-pool timer; the later final clears
    // again, so a stale fire is harmless.
    private void CheckSpeechTypingIdle()
    {
        if (!_speechTypingOn || _onTyping == null) return;
        if (DateTime.UtcNow - _lastMicInterimAt > TimeSpan.FromSeconds(3))
        {
            _speechTypingOn = false;
            _onTyping(false);
        }
    }

    // FORK: engine stop/dispose must not leave the indicator on — the
    // final that would have cleared it never arrives.
    private void StopSpeechTyping()
    {
        _typingIdleTimer?.Dispose();
        _typingIdleTimer = null;
        if (_speechTypingOn)
        {
            _speechTypingOn = false;
            _onTyping?.Invoke(false);
        }
    }

    private void OnRecognizerStatus(RecognizerStatus status) => OnRecognizerStatusChanged?.Invoke(status);

    private async Task QueueWorker()
    {
        try
        {
            while (_running)
            {
                await _queueSignal.WaitAsync().ConfigureAwait(false);
                if (!_running) break;

                DelayedOutputItem? item;
                lock (_queueLock)
                    item = _queue.Count > 0 ? _queue.Peek() : null;
                if (item == null) continue;

                string? translated = null;
                Exception? translationError = null;
                var translationTimer = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    if (AppConfig.ConfigObject.SpeechToTextOnly)
                    {
                        Log.Debug($"[KKTN] Translation skipped (transcription only): desktop={_isLoopback}, chars={item.Text.Length}");
                        translated = "";
                    }
                    else
                    {
                        await FinalTranslationLock.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            Log.Debug($"[KKTN] Translation started: desktop={_isLoopback}, translator={_translator.GetType().Name}, chars={item.Text.Length}");
                            translated = _isLoopback
                                ? _translator.Translate(item.Text, AppConfig.ConfigObject.TargetLanguage, AppConfig.ConfigObject.SourceLanguage)
                                : _translator.Translate(item.Text, AppConfig.ConfigObject.SourceLanguage, AppConfig.ConfigObject.TargetLanguage);
                        }
                        finally
                        {
                            FinalTranslationLock.Release();
                        }
                    }
                }
                catch (Exception e)
                {
                    translationError = e;
                }

                Log.Debug($"[KKTN] Translation completed: desktop={_isLoopback}, elapsedMs={translationTimer.ElapsedMilliseconds}, resultChars={translated?.Length}, hasResult={translated != null}");
                if (translationError != null || translated == null)
                {
                    if (translationError != null)
                    {
                        Log.Error(translationError, $"[KKTN] Translation failed: desktop={_isLoopback}");
                        try { _errorHandler.OnError($"Error while translating: {translationError.Message}"); }
                        catch (Exception e) { Log.Warning(e, "[KKTN] Error handler failed"); }
                    }
                    else
                    {
                        Log.Warning($"[KKTN] No translation result; final output skipped: desktop={_isLoopback}");
                    }

                    foreach (var output in _outputs.Where(v => v.IsDelayed()))
                    {
                        try { output.CompleteFinal(item.Reservations.GetValueOrDefault(output), item.Text, null, item.Manual); }
                        catch (Exception e) { Log.Error(e, "[KKTN] Delayed output reservation failed to close"); }
                    }
                    if (item.Manual) NotifyManualSendFailed();
                }
                else
                {
                    foreach (var output in _outputs)
                    {
                        try
                        {
                            if (output.IsDelayed())
                                output.CompleteFinal(item.Reservations.GetValueOrDefault(output), item.Text, translated, item.Manual);
                            else if (item.Manual)
                                output.SendManual(item.Text, translated);
                            else
                                output.Send(item.Text, translated, true);
                        }
                        catch (Exception e)
                        {
                            Log.Error(e, $"[KKTN] Final output failed: desktop={_isLoopback}, delayed={output.IsDelayed()}");
                            if (item.Manual) output.ManualSendFailed();
                        }
                    }
                }

                lock (_queueLock)
                {
                    if (_queue.Count > 0 && ReferenceEquals(_queue.Peek(), item)) _queue.Dequeue();
                    Log.Debug($"[KKTN] Ordered final processed: desktop={_isLoopback}, remaining={_queue.Count}");
                }
            }
        }
        finally
        {
            List<DelayedOutputItem> abandoned;
            lock (_queueLock)
            {
                abandoned = _queue.ToList();
                _queue.Clear();
            }

            foreach (var item in abandoned)
            {
                foreach (var output in _outputs.Where(v => v.IsDelayed()))
                {
                    try { output.CompleteFinal(item.Reservations.GetValueOrDefault(output), item.Text, null, item.Manual); }
                    catch (Exception e) { Log.Error(e, "[KKTN] Abandoned final reservation failed to close"); }
                }
                if (item.Manual) NotifyManualSendFailed();
            }
        }
    }

    public void ManualTranslate(string text)
    {
        _manualBypass = true;
        OnRecognition(text, true);
    }

    public void Dispose()
    {
        _running = false;
        _queueSignal.Release();
        CompleteInterimTranslation();
        StopSpeechTyping();
        _recognizer.Dispose();
        _translator.Dispose();
        _interimTranslator?.Dispose();
    }
}
