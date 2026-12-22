using BuildSoft.VRChat.Osc;
using BuildSoft.VRChat.Osc.Chatbox;
using KikitanTranslator.Utility;
using Serilog;

namespace KikitanTranslator.Base.Outputs;

public class Chatbox : IOutput
{
    // FORK: the writer name, for the debug typing log — "manual" (Send
    // box) vs "mic" (speech pipeline). The indicator is one shared bool
    // in VRChat with two independent writers; the log tags which one sent
    // each value so a stuck indicator can be traced to its writer.
    private readonly string _name;
    private readonly Action? _onManualSendCompleted;

    // FORK: VRChat listens on UDP 9000, hardcoded on their end and not
    // configurable. The old configurable port only served to silently break
    // the chatbox, so it is fixed here.
    public Chatbox(string name = "", Action? onManualSendCompleted = null)
    {
        OscConnectionSettings.SendPort = 9000;
        _name = name;
        _onManualSendCompleted = onManualSendCompleted;
    }
    
    public void Send(string recognized, string translated, bool final)
    {
        try
        {
            // Regular speech sends do not change typing. Manual sends use
            // SendManual so their False is emitted immediately before the
            // translated message.
            SendCore(recognized, translated, final);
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
            SendCore(recognized, translated, true);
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

    private static void SendCore(string recognized, string translated, bool final)
    {
        if (!final && !AppConfig.ConfigObject.SendWithoutWaitingForFinish) return;

        // FORK: notification SFX only on the final message. Interim
        // sends (Send Text Automatically) update silently instead of
        // dinging on every partial.
        if (AppConfig.ConfigObject.SpeechToTextOnly) OscChatbox.SendMessage(PrepareArabic(recognized), true, final);
        else if (AppConfig.ConfigObject.TranslationOnly) OscChatbox.SendMessage(PrepareArabic(translated), true, final);
        else OscChatbox.SendMessage(FormatMessage(recognized, translated), true, final);
        Log.Debug($"[OSC]  Chatbox send completed: final={final}, sourceChars={recognized.Length}, translationChars={translated.Length}");
    }

    // FORK: typing indicator on its own, with no message attached. Used
    // while the user is composing in the Send text box, including when the
    // engine never started (chatbox is plain OSC, no pipeline needed).
    public void SetTyping(bool typing)
    {
        try
        {
            OscChatbox.SetIsTyping(typing);
            // FORK: debug log for a stuck typing indicator — one line per
            // send, tagged with the writer, so the log shows the exact
            // interleaving of manual and speech true/false. Gated by the
            // setting (spammy during active use).
            if (AppConfig.ConfigObject.DebugTypingLogs)
                Log.Debug($"[OSC] Typing: {typing} via {_name}");
        }
        catch (Exception e)
        {
            Log.Error($"[OSC]  Error setting typing indicator! Reason: {e}");
        }
    }

    // FORK: interim typed text while composing in the Send box. No
    // notification SFX (third arg), truncated to the chatbox's
    // 144-character limit. OSC sends are auto-sent messages, which
    // VRChat's rate limiter does not count (2026.2.1: 5 manual
    // messages per 5s); the caller throttles anyway.
    public void SendTypingPreview(string text)
    {
        try
        {
            if (text.Length > 144) text = text[..144];
            OscChatbox.SendMessage(PrepareArabic(text), true, false);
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
