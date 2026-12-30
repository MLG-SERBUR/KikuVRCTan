using System.ComponentModel;
using System.Runtime.CompilerServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Serilog;

namespace KikitanTranslator.Utility;

public class ConfigObject : INotifyPropertyChanged
{
    [JsonProperty("quickstart_viewed")] private bool _quickstartViewed;

    [JsonIgnore]
    public bool QuickstartViewed
    {
        get => _quickstartViewed;
        set
        {
            if (_quickstartViewed != value)
            {
                _quickstartViewed = value;
                OnPropertyChanged();
            }
        }
    }
    
    [JsonProperty("language")] private string _language = "en";

    [JsonIgnore]
    public string Language
    {
        get => _language;
        set
        {
            if (_language != value)
            {
                _language = value;
                OnPropertyChanged();
            }
        }
    }
    [JsonProperty("last_version")] private string _lastVersion = "en";

    [JsonIgnore]
    public string LastVersion
    {
        get => _lastVersion;
        set
        {
            if (_lastVersion != value)
            {
                _lastVersion = value;
                OnPropertyChanged();
            }
        }
    }
    
    [JsonProperty("source_language")] private string _sourceLanguage = "en";

    [JsonIgnore]
    public string SourceLanguage
    {
        get => _sourceLanguage;
        set
        {
            if (_sourceLanguage != value)
            {
                _sourceLanguage = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("target_language")] private string _targetLanguage = "ja";

    // FORK: transcription-only is a target language now, not a toggle.
    // Picking it sets SpeechToTextOnly (see the TargetCombo handler);
    // TargetLanguage itself always stays a real language, so the
    // recognizers never see this code.
    public const string TranscriptionOnlyTarget = "transcription";

    [JsonIgnore]
    public string TargetLanguage
    {
        get => _targetLanguage;
        set
        {
            if (_targetLanguage != value)
            {
                _targetLanguage = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("light_mode")] private bool _lightMode = false;

    [JsonIgnore]
    public bool LightMode
    {
        get => _lightMode;
        set
        {
            if (_lightMode != value)
            {
                _lightMode = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("speech_to_text_only")] private bool _speechToTextOnly = false;

    [JsonIgnore]
    public bool SpeechToTextOnly
    {
        get => _speechToTextOnly;
        set
        {
            if (_speechToTextOnly != value)
            {
                _speechToTextOnly = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("microphone")] private string _microphone = string.Empty;

    [JsonIgnore]
    public string Microphone
    {
        get => _microphone;
        set
        {
            if (_microphone != value)
            {
                _microphone = value;
                OnPropertyChanged();
            }
        }
    }

    // FORK: incoming (desktop/loopback) audio source. Empty = VRChat
    // process loopback; "process:<name>" = that process; the Default
    // Output sentinel = system default render device; otherwise the
    // FriendlyName of a render device to loopback-capture.
    [JsonProperty("desktop_audio_device")] private string _desktopAudioDevice = string.Empty;

    [JsonIgnore]
    public string DesktopAudioDevice
    {
        get => _desktopAudioDevice;
        set
        {
            if (_desktopAudioDevice != value)
            {
                _desktopAudioDevice = value;
                OnPropertyChanged();
            }
        }
    }

    // Second incoming mode: enable switch separate from app setting,
    // preserved while disabled. Enabled overrides voice settings:
    // mic skipped, second transcription-only.
    [JsonProperty("second_incoming_enabled")] private bool _secondIncomingEnabled;

    [JsonIgnore]
    public bool SecondIncomingEnabled
    {
        get => _secondIncomingEnabled;
        set { if (_secondIncomingEnabled != value) { _secondIncomingEnabled = value; OnPropertyChanged(); } }
    }

    // Second incoming app: "process:<name>" = that process.
    [JsonProperty("second_desktop_audio_device")] private string _secondDesktopAudioDevice = string.Empty;

    [JsonIgnore]
    public string SecondDesktopAudioDevice
    {
        get => _secondDesktopAudioDevice;
        set
        {
            if (_secondDesktopAudioDevice != value)
            {
                _secondDesktopAudioDevice = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("second_source_color")] private string _secondSourceColor = "#FFA726";
    [JsonIgnore] public string SecondSourceColor { get=>_secondSourceColor; set{ if(_secondSourceColor!=value){_secondSourceColor=value;OnPropertyChanged();} } }
    [JsonProperty("overlay_interim_ellipsis")] private bool _overlayInterimEllipsis;
    [JsonIgnore] public bool OverlayInterimEllipsis { get=>_overlayInterimEllipsis; set{ if(_overlayInterimEllipsis!=value){_overlayInterimEllipsis=value;OnPropertyChanged();} } }
    // Desktop overlay CC style: per-line tight background boxes
    // instead of one panel. Desktop only; VR unchanged.
    [JsonProperty("desktop_overlay_cc_style")] private bool _desktopOverlayCcStyle;
    [JsonIgnore] public bool DesktopOverlayCcStyle { get=>_desktopOverlayCcStyle; set{ if(_desktopOverlayCcStyle!=value){_desktopOverlayCcStyle=value;OnPropertyChanged();} } }

    [JsonProperty("translation_only")] private bool _translationOnly = false;

    [JsonIgnore]
    public bool TranslationOnly
    {
        get => _translationOnly;
        set
        {
            if (_translationOnly != value)
            {
                _translationOnly = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("disable_when_muted")] private bool _disableWhenMuted = true; // FORK: default on

    [JsonIgnore]
    public bool DisableWhenMuted
    {
        get => _disableWhenMuted;
        set
        {
            if (_disableWhenMuted != value)
            {
                _disableWhenMuted = value;
                OnPropertyChanged();
            }
        }
    }

    // FORK: auto-update behavior: 0 Disabled, 1 Notify only,
    // 2 Startup, 3 Startup + Shutdown (default). Manual Check for
    // updates always downloads.
    [JsonProperty("auto_update_mode")] private int _autoUpdateMode = 3;

    [JsonIgnore]
    public int AutoUpdateMode
    {
        get => _autoUpdateMode;
        set
        {
            if (_autoUpdateMode != value)
            {
                _autoUpdateMode = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("use_dev_builds")] private bool _useDevBuilds;

    [JsonIgnore]
    public bool UseDevBuilds
    {
        get => _useDevBuilds;
        set { if (_useDevBuilds != value) { _useDevBuilds = value; OnPropertyChanged(); } }
    }

    [JsonProperty("dev_overlay_seed")] private bool _devOverlaySeed = true;

    [JsonIgnore]
    public bool DevOverlaySeed
    {
        get => _devOverlaySeed;
        set { if (_devOverlaySeed != value) { _devOverlaySeed = value; OnPropertyChanged(); } }
    }

    [JsonProperty("chatbox_wait_per_char_ms")] private int _chatboxWaitPerCharMs = 30;

    [JsonIgnore]
    public int ChatboxWaitPerCharMs
    {
        get => _chatboxWaitPerCharMs;
        set
        {
            if (_chatboxWaitPerCharMs != value)
            {
                _chatboxWaitPerCharMs = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("osc_port")] private int _oscPort = 9000;

    [JsonIgnore]
    public int OscPort
    {
        get => _oscPort;
        set
        {
            if (_oscPort != value)
            {
                _oscPort = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("send_to_chatbox")] private bool _sendToChatbox = true;

    [JsonIgnore]
    public bool SendToChatbox
    {
        get => _sendToChatbox;
        set
        {
            if (_sendToChatbox != value)
            {
                _sendToChatbox = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("send_user_data")] private bool _sendUserData = false;

    [JsonIgnore]
    public bool SendUserData
    {
        get => _sendUserData;
        set
        {
            if (_sendUserData != value)
            {
                _sendUserData = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("recognizer")] private int _recognizer = 0;

    [JsonIgnore]
    public int Recognizer
    {
        get => _recognizer;
        set
        {
            if (_recognizer != value)
            {
                _recognizer = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("translator")] private int _translator = 0;

    [JsonIgnore]
    public int Translator
    {
        get => _translator;
        set
        {
            if (_translator != value)
            {
                _translator = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("interim_translator")] private int _interimTranslator;

    [JsonIgnore]
    public int InterimTranslator
    {
        get => _interimTranslator;
        set
        {
            if (_interimTranslator != value)
            {
                _interimTranslator = value;
                OnPropertyChanged();
            }
        }
    }

    // FORK: Bergamot pair models download on first use unless the user
    // turns this off in Local addons; then the pair must be downloaded
    // manually there and selecting Bergamot warns until it is.
    [JsonProperty("bergamot_auto_download")] private bool _bergamotAutoDownload = true;

    [JsonIgnore]
    public bool BergamotAutoDownload
    {
        get => _bergamotAutoDownload;
        set
        {
            if (_bergamotAutoDownload != value)
            {
                _bergamotAutoDownload = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("cloudflare_account_id")] private string _cloudflareAccountId = "";

    [JsonIgnore]
    public string CloudflareAccountId
    {
        get => _cloudflareAccountId;
        set
        {
            if (_cloudflareAccountId != value)
            {
                _cloudflareAccountId = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("cloudflare_api_token")] private string _cloudflareApiToken = "";

    [JsonIgnore]
    public string CloudflareApiToken
    {
        get => _cloudflareApiToken;
        set
        {
            if (_cloudflareApiToken != value)
            {
                _cloudflareApiToken = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("desktop_translation")] private bool _desktopTranslation = true;

    [JsonIgnore]
    public bool DesktopTranslation
    {
        get => _desktopTranslation;
        set
        {
            if (_desktopTranslation != value)
            {
                _desktopTranslation = value;
                OnPropertyChanged();
            }
        }
    }
    
    // FORK: "Send Text Automatically" (VRChat's name): interim speech
    // and interim typed text go to the chatbox live. Default on;
    // saved config still wins for existing installs.
    [JsonProperty("send_without_waiting_for_finish")] private bool _sendWithoutWaitingForFinish = true;

    [JsonIgnore]
    public bool SendWithoutWaitingForFinish
    {
        get => _sendWithoutWaitingForFinish;
        set
        {
            if (_sendWithoutWaitingForFinish != value)
            {
                _sendWithoutWaitingForFinish = value;
                OnPropertyChanged();
            }
        }
    }
    
    [JsonProperty("groq_api_key")] private string _groqApiKey = "";

    [JsonIgnore]
    public string GroqApiKey
    {
        get => _groqApiKey;
        set
        {
            if (_groqApiKey != value)
            {
                _groqApiKey = value;
                OnPropertyChanged();
            }
        }
    }
    
    [JsonProperty("gemini_api_key")] private string _geminiApiKey = "";

    [JsonIgnore]
    public string GeminiApiKey
    {
        get => _geminiApiKey;
        set
        {
            if (_geminiApiKey != value)
            {
                _geminiApiKey = value;
                OnPropertyChanged();
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // FORK (feed-overlay): overlay/feed settings. Additive only; unknown to
    // upstream builds, which ignore extra JSON members on load.
    // FORK: per-anchor (was a single shared overlay_max_entries).
    [JsonProperty("overlay_max_entries_desktop")] private int _overlayMaxEntriesDesktop = 5;

    [JsonIgnore]
    public int OverlayMaxEntriesDesktop
    {
        get => _overlayMaxEntriesDesktop;
        set
        {
            if (_overlayMaxEntriesDesktop != value)
            {
                _overlayMaxEntriesDesktop = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_max_entries_hmd")] private int _overlayMaxEntriesHmd = 5;

    [JsonIgnore]
    public int OverlayMaxEntriesHmd
    {
        get => _overlayMaxEntriesHmd;
        set
        {
            if (_overlayMaxEntriesHmd != value)
            {
                _overlayMaxEntriesHmd = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_max_entries_left")] private int _overlayMaxEntriesLeft = 5;

    [JsonIgnore]
    public int OverlayMaxEntriesLeft
    {
        get => _overlayMaxEntriesLeft;
        set
        {
            if (_overlayMaxEntriesLeft != value)
            {
                _overlayMaxEntriesLeft = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_max_entries_right")] private int _overlayMaxEntriesRight = 5;

    [JsonIgnore]
    public int OverlayMaxEntriesRight
    {
        get => _overlayMaxEntriesRight;
        set
        {
            if (_overlayMaxEntriesRight != value)
            {
                _overlayMaxEntriesRight = value;
                OnPropertyChanged();
            }
        }
    }

    // FORK: per-anchor (was a single shared overlay_font_size).
    [JsonProperty("overlay_font_size_desktop")] private int _overlayFontSizeDesktop = 36;

    [JsonIgnore]
    public int OverlayFontSizeDesktop
    {
        get => _overlayFontSizeDesktop;
        set
        {
            if (_overlayFontSizeDesktop != value)
            {
                _overlayFontSizeDesktop = value;
                OnPropertyChanged();
            }
        }
    }

    // FORK: desktop overlay max width in canvas pixels — the width the
    // text wraps at. Default 1500.
    [JsonProperty("overlay_max_width_px")] private int _overlayMaxWidthPx = 1500;

    [JsonIgnore]
    public int OverlayMaxWidthPx
    {
        get => _overlayMaxWidthPx;
        set
        {
            if (_overlayMaxWidthPx != value)
            {
                _overlayMaxWidthPx = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_font_size_hmd")] private int _overlayFontSizeHmd = 36;

    [JsonIgnore]
    public int OverlayFontSizeHmd
    {
        get => _overlayFontSizeHmd;
        set
        {
            if (_overlayFontSizeHmd != value)
            {
                _overlayFontSizeHmd = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_font_size_left")] private int _overlayFontSizeLeft = 24;

    [JsonIgnore]
    public int OverlayFontSizeLeft
    {
        get => _overlayFontSizeLeft;
        set
        {
            if (_overlayFontSizeLeft != value)
            {
                _overlayFontSizeLeft = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_font_size_right")] private int _overlayFontSizeRight = 24;

    [JsonIgnore]
    public int OverlayFontSizeRight
    {
        get => _overlayFontSizeRight;
        set
        {
            if (_overlayFontSizeRight != value)
            {
                _overlayFontSizeRight = value;
                OnPropertyChanged();
            }
        }
    }

    // FORK: per-anchor (was a single shared overlay_opacity).
    [JsonProperty("overlay_opacity_desktop")] private int _overlayOpacityDesktop = 60;

    [JsonIgnore]
    public int OverlayOpacityDesktop
    {
        get => _overlayOpacityDesktop;
        set
        {
            if (_overlayOpacityDesktop != value)
            {
                _overlayOpacityDesktop = value;
                OnPropertyChanged();
            }
        }
    }

    // Live (interim) desktop text opacity %; 60 = old hardcoded dim,
    // 100 = no dimming.
    [JsonProperty("overlay_text_percent_desktop")] private int _overlayTextPercentDesktop = 100;

    [JsonIgnore]
    public int OverlayTextPercentDesktop
    {
        get => _overlayTextPercentDesktop;
        set
        {
            if (_overlayTextPercentDesktop != value)
            {
                _overlayTextPercentDesktop = value;
                OnPropertyChanged();
            }
        }
    }

    // Desktop overlay corner radius, display px (0 = square).
    [JsonProperty("overlay_corner_radius_desktop")] private int _overlayCornerRadiusDesktop = 7;

    [JsonIgnore]
    public int OverlayCornerRadiusDesktop
    {
        get => _overlayCornerRadiusDesktop;
        set
        {
            if (_overlayCornerRadiusDesktop != value)
            {
                _overlayCornerRadiusDesktop = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_opacity_hmd")] private int _overlayOpacityHmd = 85;

    [JsonIgnore]
    public int OverlayOpacityHmd
    {
        get => _overlayOpacityHmd;
        set
        {
            if (_overlayOpacityHmd != value)
            {
                _overlayOpacityHmd = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_opacity_left")] private int _overlayOpacityLeft = 100;

    [JsonIgnore]
    public int OverlayOpacityLeft
    {
        get => _overlayOpacityLeft;
        set
        {
            if (_overlayOpacityLeft != value)
            {
                _overlayOpacityLeft = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_opacity_right")] private int _overlayOpacityRight = 100;

    [JsonIgnore]
    public int OverlayOpacityRight
    {
        get => _overlayOpacityRight;
        set
        {
            if (_overlayOpacityRight != value)
            {
                _overlayOpacityRight = value;
                OnPropertyChanged();
            }
        }
    }

    // FORK: one VR overlay per anchor, each independently enabled
    // (0 = HMD, 1 = left hand/controller, 2 = right hand/controller).
    // Replaces the single shared overlay_anchor.
    [JsonProperty("overlay_hmd_enabled")] private bool _overlayHmdEnabled = true;

    [JsonIgnore]
    public bool OverlayHmdEnabled
    {
        get => _overlayHmdEnabled;
        set
        {
            if (_overlayHmdEnabled != value)
            {
                _overlayHmdEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_left_enabled")] private bool _overlayLeftEnabled = false;

    [JsonIgnore]
    public bool OverlayLeftEnabled
    {
        get => _overlayLeftEnabled;
        set
        {
            if (_overlayLeftEnabled != value)
            {
                _overlayLeftEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_right_enabled")] private bool _overlayRightEnabled = false;

    [JsonIgnore]
    public bool OverlayRightEnabled
    {
        get => _overlayRightEnabled;
        set
        {
            if (_overlayRightEnabled != value)
            {
                _overlayRightEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    // FORK: per-anchor (was a single shared overlay_width_cm).
    [JsonProperty("overlay_width_cm_desktop")] private int _overlayWidthCmDesktop = 90;

    [JsonIgnore]
    public int OverlayWidthCmDesktop
    {
        get => _overlayWidthCmDesktop;
        set
        {
            if (_overlayWidthCmDesktop != value)
            {
                _overlayWidthCmDesktop = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_width_cm_hmd")] private int _overlayWidthCmHmd = 100;

    [JsonIgnore]
    public int OverlayWidthCmHmd
    {
        get => _overlayWidthCmHmd;
        set
        {
            if (_overlayWidthCmHmd != value)
            {
                _overlayWidthCmHmd = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_width_cm_left")] private int _overlayWidthCmLeft = 50;

    [JsonIgnore]
    public int OverlayWidthCmLeft
    {
        get => _overlayWidthCmLeft;
        set
        {
            if (_overlayWidthCmLeft != value)
            {
                _overlayWidthCmLeft = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_width_cm_right")] private int _overlayWidthCmRight = 25;

    [JsonIgnore]
    public int OverlayWidthCmRight
    {
        get => _overlayWidthCmRight;
        set
        {
            if (_overlayWidthCmRight != value)
            {
                _overlayWidthCmRight = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("desktop_overlay_enabled")] private bool _desktopOverlayEnabled = true;

    [JsonIgnore]
    public bool DesktopOverlayEnabled
    {
        get => _desktopOverlayEnabled;
        set
        {
            if (_desktopOverlayEnabled != value)
            {
                _desktopOverlayEnabled = value;
                OnPropertyChanged();
            }
        }
    }

    // FORK: hide the desktop overlay while SteamVR is running — the VR
    // overlays cover it then, so the desktop window is redundant.
    // Default true (upstream kikitan behaves this way too).
    [JsonProperty("desktop_overlay_hide_when_steamvr")] private bool _desktopOverlayHideWhenSteamVr = true;

    [JsonIgnore]
    public bool DesktopOverlayHideWhenSteamVr
    {
        get => _desktopOverlayHideWhenSteamVr;
        set
        {
            if (_desktopOverlayHideWhenSteamVr != value)
            {
                _desktopOverlayHideWhenSteamVr = value;
                OnPropertyChanged();
            }
        }
    }

    // Seconds each overlay stays visible after the last update; 0 = always show.
    // FORK: per-anchor (was a single shared overlay_display_duration_sec).
    [JsonProperty("overlay_display_duration_sec_desktop")] private int _overlayDisplayDurationSecDesktop = 30;

    [JsonIgnore]
    public int OverlayDisplayDurationSecDesktop
    {
        get => _overlayDisplayDurationSecDesktop;
        set
        {
            if (_overlayDisplayDurationSecDesktop != value)
            {
                _overlayDisplayDurationSecDesktop = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_display_duration_sec_hmd")] private int _overlayDisplayDurationSecHmd = 30;

    [JsonIgnore]
    public int OverlayDisplayDurationSecHmd
    {
        get => _overlayDisplayDurationSecHmd;
        set
        {
            if (_overlayDisplayDurationSecHmd != value)
            {
                _overlayDisplayDurationSecHmd = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_display_duration_sec_left")] private int _overlayDisplayDurationSecLeft = 30;

    [JsonIgnore]
    public int OverlayDisplayDurationSecLeft
    {
        get => _overlayDisplayDurationSecLeft;
        set
        {
            if (_overlayDisplayDurationSecLeft != value)
            {
                _overlayDisplayDurationSecLeft = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_display_duration_sec_right")] private int _overlayDisplayDurationSecRight = 30;

    [JsonIgnore]
    public int OverlayDisplayDurationSecRight
    {
        get => _overlayDisplayDurationSecRight;
        set
        {
            if (_overlayDisplayDurationSecRight != value)
            {
                _overlayDisplayDurationSecRight = value;
                OnPropertyChanged();
            }
        }
    }

    // VR overlay fade-out length in seconds once the display duration elapses
    // (the desktop anchor ignores it).
    // FORK: per-anchor (was a single shared overlay_fadeout_duration_sec).
    [JsonProperty("overlay_fadeout_duration_sec_desktop")] private int _overlayFadeoutDurationSecDesktop = 2;

    [JsonIgnore]
    public int OverlayFadeoutDurationSecDesktop
    {
        get => _overlayFadeoutDurationSecDesktop;
        set
        {
            if (_overlayFadeoutDurationSecDesktop != value)
            {
                _overlayFadeoutDurationSecDesktop = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_fadeout_duration_sec_hmd")] private int _overlayFadeoutDurationSecHmd = 2;

    [JsonIgnore]
    public int OverlayFadeoutDurationSecHmd
    {
        get => _overlayFadeoutDurationSecHmd;
        set
        {
            if (_overlayFadeoutDurationSecHmd != value)
            {
                _overlayFadeoutDurationSecHmd = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_fadeout_duration_sec_left")] private int _overlayFadeoutDurationSecLeft = 2;

    [JsonIgnore]
    public int OverlayFadeoutDurationSecLeft
    {
        get => _overlayFadeoutDurationSecLeft;
        set
        {
            if (_overlayFadeoutDurationSecLeft != value)
            {
                _overlayFadeoutDurationSecLeft = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_fadeout_duration_sec_right")] private int _overlayFadeoutDurationSecRight = 2;

    [JsonIgnore]
    public int OverlayFadeoutDurationSecRight
    {
        get => _overlayFadeoutDurationSecRight;
        set
        {
            if (_overlayFadeoutDurationSecRight != value)
            {
                _overlayFadeoutDurationSecRight = value;
                OnPropertyChanged();
            }
        }
    }

    // Position offset in meters, applied on top of the anchor preset —
    // one per anchor now (was a single shared overlay_pos_x).
    [JsonProperty("overlay_pos_x_hmd")] private double _overlayPosXHmd = 0;

    [JsonIgnore]
    public double OverlayPosXHmd
    {
        get => _overlayPosXHmd;
        set
        {
            if (_overlayPosXHmd != value)
            {
                _overlayPosXHmd = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_pos_x_left")] private double _overlayPosXLeft = 0;

    [JsonIgnore]
    public double OverlayPosXLeft
    {
        get => _overlayPosXLeft;
        set
        {
            if (_overlayPosXLeft != value)
            {
                _overlayPosXLeft = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_pos_x_right")] private double _overlayPosXRight = 0;

    [JsonIgnore]
    public double OverlayPosXRight
    {
        get => _overlayPosXRight;
        set
        {
            if (_overlayPosXRight != value)
            {
                _overlayPosXRight = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_pos_y_hmd")] private double _overlayPosYHmd = 0;

    [JsonIgnore]
    public double OverlayPosYHmd
    {
        get => _overlayPosYHmd;
        set
        {
            if (_overlayPosYHmd != value)
            {
                _overlayPosYHmd = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_pos_y_left")] private double _overlayPosYLeft = 0;

    [JsonIgnore]
    public double OverlayPosYLeft
    {
        get => _overlayPosYLeft;
        set
        {
            if (_overlayPosYLeft != value)
            {
                _overlayPosYLeft = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_pos_y_right")] private double _overlayPosYRight = 0;

    [JsonIgnore]
    public double OverlayPosYRight
    {
        get => _overlayPosYRight;
        set
        {
            if (_overlayPosYRight != value)
            {
                _overlayPosYRight = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_pos_z_hmd")] private double _overlayPosZHmd = 0;

    [JsonIgnore]
    public double OverlayPosZHmd
    {
        get => _overlayPosZHmd;
        set
        {
            if (_overlayPosZHmd != value)
            {
                _overlayPosZHmd = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_pos_z_left")] private double _overlayPosZLeft = 0;

    [JsonIgnore]
    public double OverlayPosZLeft
    {
        get => _overlayPosZLeft;
        set
        {
            if (_overlayPosZLeft != value)
            {
                _overlayPosZLeft = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_pos_z_right")] private double _overlayPosZRight = 0;

    [JsonIgnore]
    public double OverlayPosZRight
    {
        get => _overlayPosZRight;
        set
        {
            if (_overlayPosZRight != value)
            {
                _overlayPosZRight = value;
                OnPropertyChanged();
            }
        }
    }

    // FORK: per-anchor (was a single shared overlay_show_original).
    [JsonProperty("overlay_show_original_desktop")] private bool _overlayShowOriginalDesktop = false;

    [JsonIgnore]
    public bool OverlayShowOriginalDesktop
    {
        get => _overlayShowOriginalDesktop;
        set
        {
            if (_overlayShowOriginalDesktop != value)
            {
                _overlayShowOriginalDesktop = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_show_original_hmd")] private bool _overlayShowOriginalHmd = false;

    [JsonIgnore]
    public bool OverlayShowOriginalHmd
    {
        get => _overlayShowOriginalHmd;
        set
        {
            if (_overlayShowOriginalHmd != value)
            {
                _overlayShowOriginalHmd = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_show_original_left")] private bool _overlayShowOriginalLeft = false;

    [JsonIgnore]
    public bool OverlayShowOriginalLeft
    {
        get => _overlayShowOriginalLeft;
        set
        {
            if (_overlayShowOriginalLeft != value)
            {
                _overlayShowOriginalLeft = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("overlay_show_original_right")] private bool _overlayShowOriginalRight = true;

    [JsonIgnore]
    public bool OverlayShowOriginalRight
    {
        get => _overlayShowOriginalRight;
        set
        {
            if (_overlayShowOriginalRight != value)
            {
                _overlayShowOriginalRight = value;
                OnPropertyChanged();
            }
        }
    }

    // FORK: run the microphone pipeline at all ("Translate my speech").
    // Default true. When false, Start() skips the mic pipeline entirely so
    // only incoming (desktop) speech is transcribed/translated.
    [JsonProperty("mic_translation")] private bool _micTranslation = true;

    [JsonIgnore]
    public bool MicTranslation
    {
        get => _micTranslation;
        set
        {
            if (_micTranslation != value)
            {
                _micTranslation = value;
                OnPropertyChanged();
            }
        }
    }
    // FORK: log text size in the app window. Default 16.
    [JsonProperty("log_font_size")] private int _logFontSize = 16;

    [JsonIgnore]
    public int LogFontSize
    {
        get => _logFontSize;
        set
        {
            if (_logFontSize != value)
            {
                _logFontSize = value;
                OnPropertyChanged();
            }
        }
    }
    // FORK: original-text (subtext) size as percent of log font. Default 65.
    [JsonProperty("log_subtext_percent")] private int _logSubtextPercent = 65;

    [JsonIgnore]
    public int LogSubtextPercent
    {
        get => _logSubtextPercent;
        set
        {
            if (_logSubtextPercent != value)
            {
                _logSubtextPercent = value;
                OnPropertyChanged();
            }
        }
    }
    // FORK: how many entries the app log keeps (engine feed + log view).
    // Default 200, the previous engine cap.
    [JsonProperty("log_max_entries")] private int _logMaxEntries = 200;

    [JsonIgnore]
    public int LogMaxEntries
    {
        get => _logMaxEntries;
        set
        {
            if (_logMaxEntries != value)
            {
                _logMaxEntries = value;
                OnPropertyChanged();
            }
        }
    }

    // FORK: "Copy all" / "Advanced copy" feed options. The advanced dialog
    // edits these and saves them; "Copy all" uses them as-is. Defaults:
    // timestamps plus the message text, oldest first (top to bottom).
    [JsonProperty("copy_include_timestamps")] private bool _copyIncludeTimestamps = true;

    [JsonIgnore]
    public bool CopyIncludeTimestamps
    {
        get => _copyIncludeTimestamps;
        set
        {
            if (_copyIncludeTimestamps != value)
            {
                _copyIncludeTimestamps = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("copy_include_speaker")] private bool _copyIncludeSpeaker = false;

    [JsonIgnore]
    public bool CopyIncludeSpeaker
    {
        get => _copyIncludeSpeaker;
        set
        {
            if (_copyIncludeSpeaker != value)
            {
                _copyIncludeSpeaker = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("copy_include_transcription")] private bool _copyIncludeTranscription = false;

    [JsonIgnore]
    public bool CopyIncludeTranscription
    {
        get => _copyIncludeTranscription;
        set
        {
            if (_copyIncludeTranscription != value)
            {
                _copyIncludeTranscription = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("copy_include_translation")] private bool _copyIncludeTranslation = true;

    [JsonIgnore]
    public bool CopyIncludeTranslation
    {
        get => _copyIncludeTranslation;
        set
        {
            if (_copyIncludeTranslation != value)
            {
                _copyIncludeTranslation = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonProperty("copy_newest_first")] private bool _copyNewestFirst = false;

    [JsonIgnore]
    public bool CopyNewestFirst
    {
        get => _copyNewestFirst;
        set
        {
            if (_copyNewestFirst != value)
            {
                _copyNewestFirst = value;
                OnPropertyChanged();
            }
        }
    }

    // FORK: Uno UI scale percent for touch/VR use. 100 = current size.
    // Applied live by MainPage; no restart needed.
    [JsonProperty("ui_scale")] private int _uiScale = 100;

    [JsonIgnore]
    public int UiScale
    {
        get => _uiScale;
        set
        {
            var clamped = Math.Clamp(value, 80, 250);
            if (_uiScale != clamped)
            {
                _uiScale = clamped;
                OnPropertyChanged();
            }
        }
    }
    // FORK: Uno UI language code (en/ko/ja/zh/ar/es). "" means never
    // chosen — MainPage follows the Windows display language instead.
    [JsonProperty("ui_language")] private string _uiLanguage = "";

    [JsonIgnore]
    public string UiLanguage
    {
        get => _uiLanguage;
        set
        {
            if (_uiLanguage != value)
            {
                _uiLanguage = value;
                OnPropertyChanged();
            }
        }
    }
    // END FORK

    protected void OnPropertyChanged([CallerMemberName] string propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

public delegate void OnConfigUpdate();

public static class AppConfig
{
    public static ConfigObject ConfigObject;
    public static event OnConfigUpdate? OnUpdate;
    private static string _currentConfigPath;

    // FORK: when true, app data (config.json, logs) lives next to the executable
    // instead of %APPDATA%. The Uno host sets this; upstream hosts keep default.
    public static bool UseExecutableDirectory { get; set; }

    public static string GetLegacyAppFolder()
    {
        string basePath = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(basePath, "Kikitan Translator");
    }

    public static string GetAppFolder()
    {
        if (UseExecutableDirectory)
            return AppContext.BaseDirectory;

        string basePath = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string appFolder = Path.Combine(basePath, "Kikitan Translator");
        Directory.CreateDirectory(appFolder);

        return appFolder;
    }

    public static void Load()
    {
        // FORK: first run next to the exe — migrate config from the legacy location.
        if (UseExecutableDirectory)
        {
            var newPath = Path.Join(GetAppFolder(), "config.json");
            var legacyPath = Path.Join(GetLegacyAppFolder(), "config.json");
            if (!File.Exists(newPath) && File.Exists(legacyPath))
            {
                try
                {
                    File.Copy(legacyPath, newPath);
                    Log.Information("[FORK] Migrated config from {Legacy}", legacyPath);
                }
                catch (Exception e)
                {
                    Log.Warning(e, "[FORK] Config migration failed");
                }
            }
        }

        Load(Path.Join(GetAppFolder(), "config.json"));
    }

    public static void Load(string configPath)
    {
        if (!Path.Exists(configPath))
        {
            Log.Warning("[CFG]  Specified path is nonexistent (perhaps first launch?). Using the default configuration");

            ConfigObject = new ConfigObject();
            ConfigObject.PropertyChanged += OnConfigPropertyChanged;
            _currentConfigPath = configPath;
            
            SaveConfig();

            return;
        }

        try
        {
            var text = File.ReadAllText(configPath);
            ConfigObject? cfg = JsonConvert.DeserializeObject<ConfigObject>(text);
            if (cfg == null)
            {
                Log.Error("[CFG]  Deserialization result returned null!");

                return;
            }

            ConfigObject = cfg;
            // FORK: migrate the single shared anchor/position to per-anchor
            // settings (runs before PropertyChanged is attached, so it
            // does not trigger a save; the next save persists it).
            MigrateOverlayAnchors(cfg, text);
            MigrateOverlaySharedSettings(cfg, text);
            ConfigObject.PropertyChanged += OnConfigPropertyChanged;
            _currentConfigPath = configPath;
            
            Log.Information($"[CFG]  Loaded from {configPath}");
        }
        catch (Exception e)
        {
            Log.Error($"[CFG]  Error occured while trying to load the config file!: {e}");

            return;
        }
    }

    // FORK: one-time migration from the single shared anchor/position
    // (overlay_anchor, overlay_pos_x/y/z) to per-anchor settings. Only
    // runs when the file has the old keys but not the new ones: the old
    // anchor becomes the one enabled anchor, and the old position is
    // copied to all three anchors so nothing moves.
    private static void MigrateOverlayAnchors(ConfigObject cfg, string text)
    {
        try
        {
            var raw = JObject.Parse(text);
            if (raw["overlay_hmd_enabled"] != null || raw["overlay_anchor"] == null) return;

            var anchor = Math.Clamp((int?)raw["overlay_anchor"] ?? 0, 0, 2);
            var px = (double?)raw["overlay_pos_x"] ?? 0;
            var py = (double?)raw["overlay_pos_y"] ?? 0;
            var pz = (double?)raw["overlay_pos_z"] ?? 0;

            cfg.OverlayHmdEnabled = anchor == 0;
            cfg.OverlayLeftEnabled = anchor == 1;
            cfg.OverlayRightEnabled = anchor == 2;
            cfg.OverlayPosXHmd = cfg.OverlayPosXLeft = cfg.OverlayPosXRight = px;
            cfg.OverlayPosYHmd = cfg.OverlayPosYLeft = cfg.OverlayPosYRight = py;
            cfg.OverlayPosZHmd = cfg.OverlayPosZLeft = cfg.OverlayPosZRight = pz;

            Log.Information("[FORK] Migrated overlay anchor {Anchor} to per-anchor settings", anchor);
        }
        catch (Exception e)
        {
            Log.Warning(e, "[FORK] Overlay anchor migration failed; keeping defaults");
        }
    }

    // FORK: per-anchor render/display settings. Copies the old shared
    // values to all four anchors on first load; the shared keys are then
    // ignored and drop from the file on the next save.
    private static void MigrateOverlaySharedSettings(ConfigObject cfg, string text)
    {
        try
        {
            var raw = JObject.Parse(text);
            if (raw["overlay_font_size_desktop"] != null || raw["overlay_font_size"] == null) return;

            cfg.OverlayMaxEntriesDesktop = cfg.OverlayMaxEntriesHmd = cfg.OverlayMaxEntriesLeft = cfg.OverlayMaxEntriesRight = (int?)raw["overlay_max_entries"] ?? 6;
            cfg.OverlayFontSizeDesktop = cfg.OverlayFontSizeHmd = cfg.OverlayFontSizeLeft = cfg.OverlayFontSizeRight = (int?)raw["overlay_font_size"] ?? 64;
            cfg.OverlayOpacityDesktop = cfg.OverlayOpacityHmd = cfg.OverlayOpacityLeft = cfg.OverlayOpacityRight = (int?)raw["overlay_opacity"] ?? 85;
            cfg.OverlayWidthCmDesktop = cfg.OverlayWidthCmHmd = cfg.OverlayWidthCmLeft = cfg.OverlayWidthCmRight = (int?)raw["overlay_width_cm"] ?? 90;
            cfg.OverlayDisplayDurationSecDesktop = cfg.OverlayDisplayDurationSecHmd = cfg.OverlayDisplayDurationSecLeft = cfg.OverlayDisplayDurationSecRight = (int?)raw["overlay_display_duration_sec"] ?? 30;
            cfg.OverlayFadeoutDurationSecDesktop = cfg.OverlayFadeoutDurationSecHmd = cfg.OverlayFadeoutDurationSecLeft = cfg.OverlayFadeoutDurationSecRight = (int?)raw["overlay_fadeout_duration_sec"] ?? 2;
            cfg.OverlayShowOriginalDesktop = cfg.OverlayShowOriginalHmd = cfg.OverlayShowOriginalLeft = cfg.OverlayShowOriginalRight = (bool?)raw["overlay_show_original"] ?? false;

            Log.Information("[FORK] Migrated shared overlay settings to per-anchor settings");
        }
        catch (Exception e)
        {
            Log.Warning(e, "[FORK] Overlay shared-settings migration failed; keeping defaults");
        }
    }
    
    // FORK: copy every default value onto the live ConfigObject
    // (references held elsewhere stay valid), save once, notify once.
    // Reflection so new settings reset automatically. Credentials are
    // kept — re-entering API keys is the painful part of a reset, and
    // resetting settings is not a credential wipe. Add new credential
    // properties here.
    private static readonly HashSet<string> CredentialProperties =
        ["GroqApiKey", "GeminiApiKey", "CloudflareAccountId", "CloudflareApiToken"];

    public static void ResetToDefaults()
    {
        var defaults = new ConfigObject();
        ConfigObject.PropertyChanged -= OnConfigPropertyChanged;
        try
        {
            foreach (var prop in typeof(ConfigObject).GetProperties(
                         System.Reflection.BindingFlags.Public |
                         System.Reflection.BindingFlags.Instance))
            {
                if (prop.CanRead && prop.CanWrite && !CredentialProperties.Contains(prop.Name))
                    prop.SetValue(ConfigObject, prop.GetValue(defaults));
            }
        }
        finally
        {
            ConfigObject.PropertyChanged += OnConfigPropertyChanged;
        }
        SaveConfig();
        OnUpdate?.Invoke();
        Log.Information("[CFG] Reset to default settings");
    }

    public static void SaveConfig() {
        File.WriteAllText(_currentConfigPath, JsonConvert.SerializeObject(ConfigObject, Formatting.Indented));
        
        Log.Verbose($"[CFG]  Saved to {_currentConfigPath}");
    }

    private static void OnConfigPropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        SaveConfig();
        
        OnUpdate?.Invoke();   
    }
}
