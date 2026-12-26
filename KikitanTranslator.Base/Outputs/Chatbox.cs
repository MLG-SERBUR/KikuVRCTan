using System.Globalization;
using BuildSoft.VRChat.Osc;
using BuildSoft.VRChat.Osc.Chatbox;
using KikitanTranslator.Utility;
using Serilog;

namespace KikitanTranslator.Base.Outputs;

public class Chatbox : IOutput, IDisposable
{
    private readonly Action? _onManualSendCompleted;
    private readonly object _rollingLock = new();
    private readonly List<RollingSegment> _committed = [];
    private readonly List<FinalReservation> _pendingFinals = [];
    private readonly Queue<PendingPage> _pendingPages = new();
    private readonly Timer _pageTimer;
    private Preview? _preview;
    private string _lastSentText = "";
    private bool _lastSentWithNotification;
    private DateTime _pageHoldUntilUtc = DateTime.MinValue;
    private DateTime _lastActivityUtc = DateTime.MinValue;
    private int _previewVersion;
    private bool _disposed;

    private const int MaxChatboxLength = 144;
    private const int MaxChatboxLines = 9;
    private const int RetainedSegmentLimit = 32;
    private static readonly TimeSpan PageInterval = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan HistoryExpiry = TimeSpan.FromSeconds(30);

    private sealed class RollingSegment(string primary, string? original)
    {
        public string Primary { get; } = primary;
        public string? Original { get; set; } = original;
    }

    private sealed record Preview(string Recognized, string Translated);
    private sealed record PendingPage(string Primary, string? Original, bool Notification, bool HoldAfterSend);

    private sealed class FinalReservation(string recognized, int previewVersion)
    {
        public string Recognized { get; } = recognized;
        public int PreviewVersion { get; } = previewVersion;
        public bool Completed { get; set; }
        public string? Translated { get; set; }
        public bool Manual { get; set; }
    }

    // FORK: VRChat listens on UDP 9000, hardcoded on their end and not
    // configurable. The old configurable port only served to silently break
    // the chatbox, so it is fixed here.
    public Chatbox(Action? onManualSendCompleted = null)
    {
        OscConnectionSettings.SendPort = 9000;
        _onManualSendCompleted = onManualSendCompleted;
        _pageTimer = new Timer(_ => OnPageTimer(), null, Timeout.Infinite, Timeout.Infinite);
    }
    
    public void Send(string recognized, string translated, bool final)
    {
        try
        {
            if (final) AddFinal(recognized, translated);
            else UpdatePreview(recognized, translated);
        } catch (Exception e)
        {
            Log.Error($"[OSC]  Error sending OSC message! Reason: {e}");
        }
    }

    // Manual sends clear typing immediately before the message is emitted,
    // so VRChat observes the same ordering as the manual-send path expects.
    public void SendManual(string recognized, string translated)
    {
        try
        {
            SetTyping(false);
            lock (_rollingLock)
            {
                ExpireHistoryLocked();
                EnqueueFinalLocked(recognized, translated);
                if (_preview != null && PreviewMatchesFinal(_preview.Recognized, recognized))
                    _preview = null;
                AdvancePagesLocked();
            }
        }
        catch (Exception e)
        {
            Log.Error($"[OSC]  Error sending manual OSC message! Reason: {e}");
        }
        finally
        {
            _onManualSendCompleted?.Invoke();
        }
    }

    public void ManualSendFailed()
    {
        try { SetTyping(false); }
        finally { _onManualSendCompleted?.Invoke(); }
    }

    public bool BuffersInterimsWhileFinalPending => true;

    public object ReserveFinal(string recognized, bool manual)
    {
        lock (_rollingLock)
        {
            var reservation = new FinalReservation(recognized, _previewVersion)
            {
                Manual = manual
            };
            _pendingFinals.Add(reservation);
            return reservation;
        }
    }

    public void CompleteFinal(object? reservation, string recognized, string? translated, bool manual)
    {
        if (reservation is not FinalReservation pending) return;
        if (manual) SetTyping(false);

        int manualCompletions = 0;
        lock (_rollingLock)
        {
            ExpireHistoryLocked();
            pending.Translated = translated;
            pending.Manual = manual;
            pending.Completed = true;

            while (_pendingFinals.Count > 0 && _pendingFinals[0].Completed)
            {
                var ready = _pendingFinals[0];
                _pendingFinals.RemoveAt(0);
                if (ready.Translated == null) continue;

                var hasNewerPreview = _previewVersion > ready.PreviewVersion;
                EnqueueFinalLocked(ready.Recognized, ready.Translated, keepOriginal: !hasNewerPreview);
                if (!ready.Manual && !hasNewerPreview)
                    _preview = null;
                if (ready.Manual) manualCompletions++;
            }

            AdvancePagesLocked();
        }

        if (manualCompletions > 0 && _onManualSendCompleted != null)
            for (var i = 0; i < manualCompletions; i++) _onManualSendCompleted();
    }

    // Rolling history expires after a silence gap: without this,
    // speech after a pause appends to stale finals and resends them.
    private void ExpireHistoryLocked()
    {
        var now = DateTime.UtcNow;
        if (now - _lastActivityUtc > HistoryExpiry &&
            (_committed.Count > 0 || _preview != null || _pendingPages.Count > 0 || _lastSentText.Length > 0))
        {
            _committed.Clear();
            _preview = null;
            _pendingPages.Clear();
            _pageHoldUntilUtc = DateTime.MinValue;
            _lastSentText = "";
            _lastSentWithNotification = false;
        }
        _lastActivityUtc = now;
    }

    private void AddFinal(string recognized, string translated)
    {
        lock (_rollingLock)
        {
            ExpireHistoryLocked();
            EnqueueFinalLocked(recognized, translated);
            if (_preview != null && PreviewMatchesFinal(_preview.Recognized, recognized))
                _preview = null;
            AdvancePagesLocked();
        }
    }

    private void UpdatePreview(string recognized, string translated)
    {
        if (!AppConfig.ConfigObject.SendWithoutWaitingForFinish) return;

        lock (_rollingLock)
        {
            ExpireHistoryLocked();
            if (!AppConfig.ConfigObject.SpeechToTextOnly)
                foreach (var segment in _committed) segment.Original = null;

            _previewVersion++;
            _preview = new Preview(recognized, translated);
            var now = DateTime.UtcNow;
            if (_pendingFinals.Count == 0 && _pendingPages.Count == 0 && now >= _pageHoldUntilUtc)
                SendRollingLocked(false, includePreview: true);
            else
                SchedulePageTimerLocked(now);
        }
    }

    private void EnqueueFinalLocked(string recognized, string translated, bool keepOriginal = true)
    {
        var config = AppConfig.ConfigObject;
        string primary;
        string? original = null;
        if (config.SpeechToTextOnly)
        {
            primary = recognized;
        }
        else if (config.TranslationOnly)
        {
            primary = translated;
        }
        else if (translated.Length == 0 || recognized.Length == 0)
        {
            primary = translated.Length == 0 ? recognized : translated;
        }
        else
        {
            primary = translated;
            original = keepOriginal ? recognized : null;
        }

        var pages = SplitPages(primary);
        if (pages.Count == 0) return;

        if (pages.Count == 1)
        {
            _pendingPages.Enqueue(new PendingPage(pages[0], original, Notification: true, HoldAfterSend: false));
            return;
        }

        for (var i = 0; i < pages.Count; i++)
            _pendingPages.Enqueue(new PendingPage(pages[i], null, Notification: i == 0, HoldAfterSend: true));
    }

    private void AppendSegmentLocked(string primary, string? original)
    {
        foreach (var segment in _committed) segment.Original = null;
        _committed.Add(new RollingSegment(primary, original));
        if (_committed.Count > RetainedSegmentLimit)
            _committed.RemoveRange(0, _committed.Count - RetainedSegmentLimit);
    }

    private void AdvancePagesLocked()
    {
        var now = DateTime.UtcNow;
        var batchedNotification = false;
        var batchedAny = false;

        while (_pendingPages.Count > 0 && now >= _pageHoldUntilUtc)
        {
            var page = _pendingPages.Dequeue();
            AppendSegmentLocked(page.Primary, page.Original);
            batchedAny = true;
            batchedNotification |= page.Notification;

            if (page.HoldAfterSend)
            {
                SendRollingLocked(batchedNotification, includePreview: false);
                batchedAny = false;
                batchedNotification = false;
                _pageHoldUntilUtc = now + PageInterval;
                break;
            }
        }

        var canShowPreview = _pendingPages.Count == 0 && _pendingFinals.Count == 0 && now >= _pageHoldUntilUtc;
        if (batchedAny)
            SendRollingLocked(batchedNotification, includePreview: canShowPreview);
        else if (canShowPreview && _preview != null)
            SendRollingLocked(false, includePreview: true);

        SchedulePageTimerLocked(now);
    }

    // Blank send clears VRChat chatbox, matching native behavior.
    // In-flight finals still complete after.
    public void Clear()
    {
        try
        {
            lock (_rollingLock)
            {
                if (_disposed) return;
                _committed.Clear();
                _preview = null;
                _previewVersion++;
                _pendingPages.Clear();
                _pageHoldUntilUtc = DateTime.MinValue;
                _lastSentText = "";
                _lastSentWithNotification = false;
                _lastActivityUtc = DateTime.UtcNow;
                _pageTimer.Change(Timeout.Infinite, Timeout.Infinite);
                OscChatbox.SendMessage("", true, false);
            }
            SetTyping(false);
        }
        catch (Exception e)
        {
            Log.Error($"[OSC]  Error clearing chatbox! Reason: {e}");
        }
    }

    public void Dispose()
    {
        lock (_rollingLock)
        {
            _disposed = true;
            _pendingPages.Clear();
            _preview = null;
            _pageTimer.Dispose();
        }
    }

    private void SchedulePageTimerLocked(DateTime now)
    {
        if (_disposed) return;
        var needsFlush = _pendingPages.Count > 0 ||
                         (_pendingFinals.Count == 0 && _preview != null);
        var remaining = _pageHoldUntilUtc - now;
        if (!needsFlush || remaining <= TimeSpan.Zero)
        {
            _pageTimer.Change(Timeout.Infinite, Timeout.Infinite);
            return;
        }

        var delayMs = Math.Max(1, (int)Math.Ceiling(remaining.TotalMilliseconds));
        _pageTimer.Change(delayMs, Timeout.Infinite);
    }

    private void OnPageTimer()
    {
        try
        {
            lock (_rollingLock)
            {
                if (!_disposed) AdvancePagesLocked();
            }
        }
        catch (Exception e)
        {
            Log.Error($"[OSC]  Error advancing paged chatbox message! Reason: {e}");
        }
    }

    private void SendRollingLocked(bool notification, bool includePreview)
    {
        if (_disposed) return;
        var text = BuildRollingTextLocked(includePreview);
        if (text.Length == 0) return;
        if (text == _lastSentText && (!notification || _lastSentWithNotification)) return;

        try
        {
            OscChatbox.SendMessage(text, true, notification);
            _lastSentText = text;
            _lastSentWithNotification = notification;
            Log.Debug($"[OSC]  Rolling chatbox update sent: notification={notification}, chars={text.Length}, finals={_committed.Count}, pendingPages={_pendingPages.Count}");
        }
        catch (Exception e)
        {
            Log.Error($"[OSC]  Error sending OSC message! Reason: {e}");
        }
    }

    private string BuildRollingTextLocked(bool includePreview)
    {
        var config = AppConfig.ConfigObject;
        string? previewPart = null;
        if (includePreview && _preview != null)
        {
            previewPart = config.SpeechToTextOnly
                ? PrepareArabic(_preview.Recognized)
                : config.TranslationOnly
                    ? PrepareArabic(_preview.Translated)
                    : FormatMessage(_preview.Recognized, _preview.Translated);
            if (previewPart.Length == 0)
            {
                previewPart = null;
            }
            else if (!FitsWindow(previewPart))
            {
                if (!config.SpeechToTextOnly && !config.TranslationOnly &&
                    _preview.Translated.Length > 0 && _preview.Recognized.Length > 0)
                    previewPart = PrepareArabic(_preview.Translated);
                if (!FitsWindow(previewPart))
                    return KeepLastWithinLimits(previewPart);
            }
        }

        var parts = new List<string>(_committed.Count + 1);
        for (var i = 0; i < _committed.Count; i++)
        {
            var segment = _committed[i];
            var formatted = segment.Original == null
                ? PrepareArabic(segment.Primary)
                : FormatMessage(segment.Original, segment.Primary);
            if (segment.Original != null && i == _committed.Count - 1 && previewPart == null && !FitsWindow(formatted))
                formatted = PrepareArabic(segment.Primary);
            if (formatted.Length > 0) parts.Add(formatted);
        }

        if (previewPart != null) parts.Add(previewPart);

        var text = string.Join(" ", parts);
        return KeepLastWithinLimits(text);
    }

    private static List<string> SplitPages(string text)
    {
        var pages = new List<string>();
        var remaining = text.Trim();
        while (remaining.Length > 0)
        {
            if (FitsWindow(PrepareArabic(remaining)))
            {
                pages.Add(remaining);
                break;
            }

            var starts = StringInfo.ParseCombiningCharacters(remaining);
            var end = 0;
            for (var i = 0; i < starts.Length; i++)
            {
                var nextEnd = i + 1 < starts.Length ? starts[i + 1] : remaining.Length;
                var candidate = remaining[..nextEnd];
                if (i > 0 && (!FitsWindow(candidate) || !FitsWindow(PrepareArabic(candidate))))
                    break;
                end = nextEnd;
            }

            if (end <= 0) end = starts.Length > 1 ? starts[1] : remaining.Length;

            var split = end;
            var minBreak = end / 3;
            for (var i = end - 1; i >= minBreak && i > 0; i--)
            {
                if (char.IsWhiteSpace(remaining[i]))
                {
                    split = i;
                    break;
                }
            }

            var page = remaining[..split].Trim();
            if (page.Length > 0) pages.Add(page);
            remaining = remaining[split..].TrimStart();
        }

        return pages;
    }

    private static bool FitsWindow(string text)
    {
        if (text.Length > MaxChatboxLength) return false;
        return CountLines(text) <= MaxChatboxLines;
    }

    private static int CountLines(string text)
    {
        var lines = 1;
        foreach (var ch in text)
            if (ch == '\n') lines++;
        return lines;
    }

    private static string KeepLastWithinLimits(string text)
    {
        var starts = StringInfo.ParseCombiningCharacters(text);
        var startIndex = 0;
        while (startIndex < starts.Length && text.Length - starts[startIndex] > MaxChatboxLength)
            startIndex++;

        if (startIndex > 0) text = startIndex < starts.Length ? text[starts[startIndex]..] : "";
        var lines = text.Split('\n');
        if (lines.Length > MaxChatboxLines) text = string.Join('\n', lines[^MaxChatboxLines..]);
        return startIndex > 0 ? text.TrimStart() : text;
    }

    private static bool PreviewMatchesFinal(string preview, string final)
    {
        preview = string.Join(' ', preview.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        final = string.Join(' ', final.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return preview.Length > 0 && final.Length > 0 &&
               (preview.StartsWith(final, StringComparison.Ordinal) ||
                final.StartsWith(preview, StringComparison.Ordinal));
    }

    // FORK: typing indicator on its own, with no message attached. Used
    // while the user is composing in the Send text box, including when the
    // engine never started (chatbox is plain OSC, no pipeline needed).
    public void SetTyping(bool typing)
    {
        try
        {
            OscChatbox.SetIsTyping(typing);
        }
        catch (Exception e)
        {
            Log.Error($"[OSC]  Error setting typing indicator! Reason: {e}");
        }
    }

    // Interim typed text while composing in the Send box. No
    // notification SFX. OSC rate-limit exemption is undocumented;
    // caller throttles. Deferred while a final/page hold is active
    // so drafts never clobber rolling speech pages.
    public void SendTypingPreview(string text)
    {
        try
        {
            lock (_rollingLock)
            {
                if (_disposed || _pendingFinals.Count > 0 || _pendingPages.Count > 0
                    || DateTime.UtcNow < _pageHoldUntilUtc)
                    return;
                var formatted = KeepLastWithinLimits(PrepareArabic(text));
                OscChatbox.SendMessage(formatted, true, false);
                _lastSentText = formatted;
                _lastSentWithNotification = false;
            }
        }
        catch (Exception e)
        {
            Log.Error($"[OSC]  Error sending typing preview! Reason: {e}");
        }
    }

    // FORK: verbatim send — the message goes out exactly as given, with no
    // translation and no "(original)" suffix. Used for typed text when
    // "translate my speech" is off: the Send box is a plain chatbox then.
    public void SendVerbatim(string text)
    {
        try
        {
            OscChatbox.SendMessage(PrepareArabic(text), true);
            Log.Debug($"[OSC]  Chatbox verbatim send completed: chars={text.Length}");
        }
        catch (Exception e)
        {
            Log.Error($"[OSC]  Error sending OSC message! Reason: {e}");
        }
    }

    public void SendManualVerbatim(string text)
    {
        try
        {
            SetTyping(false);
            OscChatbox.SendMessage(PrepareArabic(text), true);
            Log.Debug($"[OSC]  Chatbox verbatim send completed: chars={text.Length}");
        }
        catch (Exception e)
        {
            Log.Error($"[OSC]  Error sending OSC message! Reason: {e}");
        }
        finally
        {
            _onManualSendCompleted?.Invoke();
        }
    }

    // FORK: in the chatbox, inline parentheses around RTL text break the bidi
    // ordering. When either side is RTL, put the transcription on its own
    // line instead, no parentheses.
    private static string FormatMessage(string recognized, string translated)
    {
        // FORK: interims often have no translation yet (and finals can
        // have an empty one); show whichever side exists instead of
        // " (text)" with an empty front.
        if (translated.Length == 0) return PrepareArabic(recognized);
        if (recognized.Length == 0) return PrepareArabic(translated);
        bool rtl = IsRtl(recognized) || IsRtl(translated);
        recognized = PrepareArabic(recognized);
        translated = PrepareArabic(translated);
        return rtl
            ? $"{translated}\n{recognized}"
            : $"{translated} ({recognized})";
    }

    private static string PrepareArabic(string text)
        => ArabicRt.Arabic.ContainsArabic(text) ? ArabicRt.Arabic.Fix(text) : text;

    private static bool IsRtl(string text) => text.Any(c => c is >= '\u0590' and <= '\u08FF');

    public bool IsDelayed() => true;
}
