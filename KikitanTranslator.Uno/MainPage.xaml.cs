// FORK (feed-overlay): native Uno UI. Replaces the WinForms host.
// All settings bind to the shared AppConfig (same config.json as upstream).
// Unlike WinForms, the UI scale and UI language apply live without a
// layout rebuild: the scale is a root ScaleTransform, the language is
// re-applied by ApplyUiLanguage.

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using KikitanTranslator.Addons;
using KikitanTranslator.Capture;
using KikitanTranslator.Utility;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Serilog;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace KikitanTranslator.Uno;

public sealed class LeftWrapPanel : Panel
{
    public static readonly DependencyProperty ItemSpacingProperty = DependencyProperty.Register(
        nameof(ItemSpacing), typeof(double), typeof(LeftWrapPanel), new PropertyMetadata(0d));
    public static readonly DependencyProperty LineSpacingProperty = DependencyProperty.Register(
        nameof(LineSpacing), typeof(double), typeof(LeftWrapPanel), new PropertyMetadata(0d));

    public double ItemSpacing
    {
        get => (double)GetValue(ItemSpacingProperty);
        set => SetValue(ItemSpacingProperty, value);
    }

    public double LineSpacing
    {
        get => (double)GetValue(LineSpacingProperty);
        set => SetValue(LineSpacingProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var lineWidth = 0d;
        var lineHeight = 0d;
        var desiredWidth = 0d;
        var desiredHeight = 0d;

        foreach (var child in Children)
        {
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var childSize = child.DesiredSize;
            var nextWidth = lineWidth == 0 ? childSize.Width : lineWidth + ItemSpacing + childSize.Width;
            if (lineWidth > 0 && nextWidth > availableSize.Width)
            {
                desiredWidth = Math.Max(desiredWidth, lineWidth);
                desiredHeight += lineHeight + LineSpacing;
                lineWidth = 0;
                lineHeight = 0;
                nextWidth = childSize.Width;
            }

            lineWidth = nextWidth;
            lineHeight = Math.Max(lineHeight, childSize.Height);
        }

        desiredWidth = Math.Max(desiredWidth, lineWidth);
        desiredHeight += lineHeight;
        return new Size(Math.Min(desiredWidth, availableSize.Width), desiredHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = 0d;
        var y = 0d;
        var lineHeight = 0d;

        foreach (var child in Children)
        {
            var childSize = child.DesiredSize;
            var nextX = x == 0 ? childSize.Width : x + ItemSpacing + childSize.Width;
            if (x > 0 && nextX > finalSize.Width)
            {
                y += lineHeight + LineSpacing;
                x = 0;
                lineHeight = 0;
                nextX = childSize.Width;
            }

            child.Arrange(new Rect(x, y, childSize.Width, childSize.Height));
            x = nextX;
            lineHeight = Math.Max(lineHeight, childSize.Height);
        }

        return finalSize;
    }
}

// FORK: one feed entry as the virtualized list sees it. Transcription and
// translation are separate lines (like VRCT); the header carries the
// timestamp + speaker (You / Incoming). The transcription line is always
// shown when an entry has both a translation and an original.
// IsLive marks the provisional in-progress
// utterance (interim transcription); it renders dimmed with a trailing
// "…" until its final replaces it.
public sealed class FeedItemView : INotifyPropertyChanged
{
    public required FeedEntry Entry { get; set; }
    private string _transcription = "";
    public required string Transcription
    {
        get => _transcription;
        set { if (_transcription != value) { _transcription = value; OnPropertyChanged(); } }
    }
    private string _mainText = "";
    public required string MainText
    {
        get => _mainText;
        set { if (_mainText != value) { _mainText = value; OnPropertyChanged(); } }
    }
    public required Brush Accent { get; init; }
    public required Brush TextBrush { get; init; }
    private Visibility _transcriptionVisibility;
    public required Visibility TranscriptionVisibility
    {
        get => _transcriptionVisibility;
        set { if (_transcriptionVisibility != value) { _transcriptionVisibility = value; OnPropertyChanged(); } }
    }
    public required bool IsLive { get; init; }
    public double Opacity => IsLive ? 0.6 : 1;

    // FORK: message selection ("Select messages"). IsSelected is the
    // checkbox state; SelectionMode shows the checkboxes (live interim
    // entries never get one — they are not copyable). The checkbox column
    // collapses to zero width when hidden, so the feed looks unchanged
    // outside selection mode.
    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
    }

    private bool _selectionMode;
    public bool SelectionMode
    {
        get => _selectionMode;
        set
        {
            if (_selectionMode != value)
            {
                _selectionMode = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(CheckBoxVisibility));
            }
        }
    }

    public Visibility CheckBoxVisibility => SelectionMode && !IsLive ? Visibility.Visible : Visibility.Collapsed;

    // Main text size bound per item: ListViewItem container resets
    // inherited FontSize, so template inheritance shrank the feed.
    private double _mainFontSize;
    public double MainFontSize
    {
        get => _mainFontSize;
        set { if (_mainFontSize != value) { _mainFontSize = value; OnPropertyChanged(); } }
    }

    // FORK: the original text renders smaller than the translation (0.65x
    // the log font size), so the translation is the primary line. Settable
    // (not init) so ApplyLogFont can re-size existing entries when the
    // log font size changes.
    private double _transcriptionFontSize;
    public double TranscriptionFontSize
    {
        get => _transcriptionFontSize;
        set { if (_transcriptionFontSize != value) { _transcriptionFontSize = value; OnPropertyChanged(); } }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed partial class MainPage : Page
{
    // FORK: feed accents — incoming (desktop) blue like the overlay,
    // own mic green.
    private static readonly SolidColorBrush IncomingAccent =
        new(Windows.UI.Color.FromArgb(0xFF, 0x4C, 0xC2, 0xFF));
    private static readonly SolidColorBrush OwnAccent =
        new(Windows.UI.Color.FromArgb(0xFF, 0x6F, 0xCF, 0x97));

    private readonly AppEngine _engine;
    private readonly ConfigObject _cfg;
    private readonly ObservableCollection<FeedItemView> _feedItems = new();
    // FORK: message selection ("Select messages"); see SetSelectionMode.
    private bool _selectionMode;
    // FORK: shift-click range anchor — the last message checked or
    // unchecked without Shift. Held by reference, not index, so a new
    // message landing mid-selection cannot shift the range.
    private FeedItemView? _selectionAnchor;
    // FORK: the provisional live entries (one per side); see UpdateLiveFeedItem.
    private FeedItemView? _liveMicItem;
    private FeedItemView? _liveDesktopItem;
    private FeedItemView? _liveSecondDesktopItem;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _devFeedTimer;
    // FORK: manual (typed) typing indicator state. The idle clear runs on
    // a thread-pool timer. Sends hold typing during translation and clear
    // it immediately before the message reaches VRChat.
    private DateTime _lastManualKeystroke = DateTime.MinValue;
    private bool _manualTypingOn;
    private bool _manualSendPending;
    private bool _clearingManualBoxForSend;
    // FORK: interim typed-text chatbox preview. TextChanged records the
    // latest text; the 500ms typing timer sends it if it changed since
    // the last preview, capping previews at 2/s while typing.
    private string _pendingTypingPreview = "";
    private string _sentTypingPreview = "";
    private readonly System.Threading.Timer _manualTypingTimer;
    private readonly Updater _updater = new();
    private bool _updateDownloaded;
    private readonly List<(ToggleButton Button, string Code)> _targetQuickButtons = [];
    private readonly List<ComboBox> _sourceCombos = [];
    private string _uiLang = "en";
    private string _lastStatus = "Stopped";
    private string _lastUpdateStatus = "";
    private double _uiFactor = 1;
    private double _settingsWidth = 360;
    private double _lastExpandedSettingsWidth = 360;
    private bool _feedCollapsed = false;
    private bool _menuCollapsed = false;
    // FORK: the divider button is both a drag handle and a tap target.
    private bool _collapsePressed = false;
    private bool _collapseDragging = false;
    private bool _collapseStartedCollapsed = false;
    private double _collapseStartX;
    private double _collapseStartWidth;
    private bool _loading = true;
    private bool _startupDeferred = true;
    // FORK: Start/Stop in flight on a background thread; the button is
    // disabled and shows _startStopBusyLabel until it lands.
    private bool _startStopBusy;
    private string _startStopBusyLabel = "";
    private MenuFlyout? _langMenu;

    private record LangOption(string Code, string Name);

    public MainPage()
    {
        _engine = App.Engine ?? throw new InvalidOperationException("AppEngine not initialized");
        _cfg = AppConfig.ConfigObject;
        this.InitializeComponent();
        UpdateSettingsContentWidth();
        _engine.ManualSendCompleted += OnManualSendCompleted;

        _manualTypingTimer = new System.Threading.Timer(_ => CheckManualTypingClear(), null, 500, 500);
        FeedList.ItemsSource = _feedItems;
        SettingsPane.SizeChanged += (_, _) => UpdateSettingsContentWidth();
        ViewportGrid.SizeChanged += (_, _) =>
        {
            UpdateRootSize();
        };
        this.Unloaded += (_, _) =>
        {
            _manualTypingTimer.Dispose();
            _engine.ManualSendCompleted -= OnManualSendCompleted;
            StopTypingIndicator();
        };

        _uiLang = UiLanguage.Resolve(_cfg.UiLanguage);
        _targetQuickButtons.Add((QuickKo, "ko"));
        _targetQuickButtons.Add((QuickJa, "ja"));
        _targetQuickButtons.Add((QuickZh, "zh"));
        _targetQuickButtons.Add((QuickAr, "ar"));
        _targetQuickButtons.Add((QuickEs, "es"));
        _targetQuickButtons.Add((QuickRu, "ru"));
        _targetQuickButtons.Add((QuickTranscription, ConfigObject.TranscriptionOnlyTarget));
        _sourceCombos.Add(FromComboMain);
        _sourceCombos.Add(FromComboSettings);

        ApplyUiScale();
        UpdateRootSize();
        WireControls();
        ApplyUiLanguage();
        LoadFromConfig();
        ApplyLogFont();
        RepopulateFeed();
        WireEngine();
        _loading = false;
        // Deferred past first frame: device enumeration (MiniAudio +
        // WASAPI), addon disk scan, language menu flags, legacy model
        // migration. None block first paint or Start.
        DispatcherQueue.TryEnqueue(() =>
        {
            _startupDeferred = false;
            AddonPacks.MigrateLegacySenseVoiceModel();
            BuildLangMenu();
            RefreshMics();
            RefreshDesktopAudio();
            RefreshAddonUi();
        });
    }

    private string T(string key) => UiLanguage.T(_uiLang, key);

    // FORK: status lines from the engine/updater arrive in English; show
    // the translated form for the known ones, pass the rest through (error
    // text stays English — it is diagnostic, not UI).
    private string TranslateStatus(string msg) =>
        msg.StartsWith("Downloading update... ")
            ? T("Downloading update...") + msg["Downloading update...".Length..]
            : msg switch
    {
        "Stopped" or "Running" or "Starting…" or "Translator unavailable: check API key"
            or "Translation failed" or "Downloading update..." or "Update downloaded" or "Update available"
            or "You're up to date" or "Update check failed" or "Checking for updates..."
            or "Mic connecting…" or "Mic disconnected"
            or "Desktop connecting…" or "Desktop disconnected"
            or "SenseVoice addon is not installed"
            or "SenseVoice model failed to load"
            or "Downloading Bergamot models…" or "Bergamot models ready"
            or "Bergamot model download failed" => T(msg),
        _ => msg,
    };

    // Metro hero button top of Main: green ▶ Start, red ■ Stop,
    // gray while busy/loading. Status text below it is the state.
    private void RefreshStartStopButton()
    {
        var (label, color) = _startStopBusy
            ? (T(_startStopBusyLabel), Windows.UI.Color.FromArgb(255, 128, 128, 128))
            : !_engine.IsInitialized
                ? ("Loading...", Windows.UI.Color.FromArgb(255, 128, 128, 128))
                : _engine.IsRunning
                    ? ($"■ {T("Stop")}", Windows.UI.Color.FromArgb(255, 207, 34, 46))
                    : ($"▶ {T("Start")}", Windows.UI.Color.FromArgb(255, 46, 160, 67));
        StartStopButton.Content = label;
        StartStopButton.Foreground = new SolidColorBrush(color);
        StartStopButton.BorderBrush = new SolidColorBrush(color);
    }

    // Live-state indicator under the hero button: state only, never a
    // button (the hero button is the action). Recognizer connecting or
    // disconnected while running reads as reconnecting; other messages
    // (errors, translator notes) pass through with a warning glyph.
    private void SetStatusIndicator(string msg)
    {
        var (glyph, label, color) = msg switch
        {
            "Running" => ("●", T("Running"), Windows.UI.Color.FromArgb(255, 46, 160, 67)),
            "Stopped" => ("○", T("Stopped"), Windows.UI.Color.FromArgb(255, 128, 128, 128)),
            "Starting…" or "Stopping…" => ("◌", T(msg), Windows.UI.Color.FromArgb(255, 128, 128, 128)),
            "Mic connecting…" or "Desktop connecting…"
                or "Mic disconnected" or "Desktop disconnected"
                => ("⚠", T("Reconnecting"), Windows.UI.Color.FromArgb(255, 210, 153, 34)),
            _ => ("⚠", TranslateStatus(msg), Windows.UI.Color.FromArgb(255, 210, 153, 34)),
        };
        StatusText.Text = $"{glyph} {label}";
        StatusText.Foreground = new SolidColorBrush(color);
        ToolTipService.SetToolTip(StatusText, TranslateStatus(msg));
    }

    private bool _recognizerComboFocused;

    // FORK: inline SenseVoice language note under the recognizer
    // dropdown. Visible only while the dropdown is focused, SenseVoice
    // is selected, and the source or target language is outside
    // zh/yue/en/ja/ko.
    private void UpdateSenseVoiceNote()
    {
        static bool Supported(string code) =>
            code.Split('-', '_')[0] is "zh" or "yue" or "en" or "ja" or "ko";
        var show = _recognizerComboFocused
            && _cfg.Recognizer == 3
            && (!Supported(_cfg.SourceLanguage) || !Supported(_cfg.TargetLanguage));
        SenseVoiceNote.Text = T("SenseVoice supports Chinese, Cantonese, English, Japanese, and Korean. Other languages use auto-detect and may transcribe poorly.");
        SenseVoiceNote.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    // FORK: unconfigured-engine warnings under the engine dropdowns.
    // Shown whenever the selected engine needs an API key that is not
    // set; the link expands the API keys section and focuses the box.
    private void UpdateEngineKeyWarnings()
    {
        void Show(StackPanel row, TextBlock text, HyperlinkButton link, string? message,
            string? linkText = "Open API key settings")
        {
            row.Visibility = message == null ? Visibility.Collapsed : Visibility.Visible;
            if (message == null) return;
            text.Text = T(message);
            link.Content = linkText == null ? null : T(linkText);
            link.Visibility = linkText == null ? Visibility.Collapsed : Visibility.Visible;
        }

        var bergamotUnsupported = !BergamotTranslator.IsSupported(
            _cfg.SourceLanguage, _cfg.TargetLanguage);
        // FORK: auto-download off + pair missing = warn, link to addons.
        var bergamotNotDownloaded = !bergamotUnsupported && !_cfg.BergamotAutoDownload
            && (!BergamotTranslator.EngineInstalled
                || !BergamotTranslator.IsPairDownloaded(_cfg.SourceLanguage, _cfg.TargetLanguage));

        Show(RecognizerKeyWarning, RecognizerKeyWarningText, RecognizerKeyWarningLink,
            _cfg.Recognizer == 1 && string.IsNullOrWhiteSpace(_cfg.GroqApiKey)
                ? "Groq API key is not configured in settings."
            : _cfg.Recognizer == 2 && string.IsNullOrWhiteSpace(_cfg.GeminiApiKey)
                ? "Gemini API key is not configured in settings."
            : null);
        Show(TranslatorKeyWarning, TranslatorKeyWarningText, TranslatorKeyWarningLink,
            _cfg.Translator == 1 && string.IsNullOrWhiteSpace(_cfg.GroqApiKey)
                ? "Groq API key is not configured in settings."
            : _cfg.Translator == 2 && bergamotUnsupported
                ? "Bergamot does not support this language pair."
            : _cfg.Translator == 2 && bergamotNotDownloaded
                ? "Bergamot model for this language pair is not downloaded."
            : null,
            linkText: _cfg.Translator == 2 ? "Open addon settings" : "Open API key settings");
        Show(InterimTranslatorKeyWarning, InterimTranslatorKeyWarningText, InterimTranslatorKeyWarningLink,
            _cfg.InterimTranslator == 1
                && (string.IsNullOrWhiteSpace(_cfg.CloudflareAccountId)
                    || string.IsNullOrWhiteSpace(_cfg.CloudflareApiToken))
                ? "Cloudflare account ID/API token is not configured in settings."
            : _cfg.InterimTranslator == 2 && bergamotUnsupported
                ? "Bergamot does not support this language pair."
            : _cfg.InterimTranslator == 2 && bergamotNotDownloaded
                ? "Bergamot model for this language pair is not downloaded."
            : null,
            linkText: _cfg.InterimTranslator == 2 ? "Open addon settings" : "Open API key settings");
        RefreshBergamotAddonUi();
    }

    private void OpenApiKeySettings(TextBox box)
    {
        ApiKeysExpander.IsExpanded = true;
        box.StartBringIntoView();
        box.Focus(FocusState.Programmatic);
    }

    private void RecognizerKeyWarningLink_Click(object sender, RoutedEventArgs e)
        => OpenApiKeySettings(_cfg.Recognizer == 2 ? GeminiKeyBox : GroqKeyBox);

    private void TranslatorKeyWarningLink_Click(object sender, RoutedEventArgs e)
    {
        if (_cfg.Translator == 2) OpenAddonSettings();
        else OpenApiKeySettings(GroqKeyBox);
    }

    private void OpenAddonSettings()
    {
        ViewPivot.SelectedItem = SettingsPivotItem;
        AddonsExpander.IsExpanded = true;
        AddonTranslatorsExpander.IsExpanded = true;
        BergamotAddonLabel.StartBringIntoView();
    }

    private void InterimTranslatorKeyWarningLink_Click(object sender, RoutedEventArgs e)
    {
        if (_cfg.InterimTranslator == 2) OpenAddonSettings();
        else OpenApiKeySettings(string.IsNullOrWhiteSpace(_cfg.CloudflareAccountId)
            ? CloudflareAccountBox : CloudflareTokenBox);
    }

    // FORK: get-key link-out icon beside each API key field. Click
    // opens the provider page; right-click offers open/copy. Tooltip
    // says what it gets plus the URL.
    private readonly List<(Button Link, string Url)> _keyLinks = [];

    private void WireKeyLink(Button link, string url)
    {
        link.Click += async (_, _) => await Launcher.LaunchUriAsync(new Uri(url));
        _keyLinks.Add((link, url));
        RefreshKeyLinkFlyouts();
    }

    // Rebuilt on UI-language switch so the menu text follows.
    private void RefreshKeyLinkFlyouts()
    {
        foreach (var (link, url) in _keyLinks)
        {
            var flyout = new MenuFlyout();
            var open = new MenuFlyoutItem { Text = T("Open link") };
            open.Click += async (_, _) => await Launcher.LaunchUriAsync(new Uri(url));
            var copy = new MenuFlyoutItem { Text = T("Copy link") };
            copy.Click += (_, _) => SetClipboardText(url);
            flyout.Items.Add(open);
            flyout.Items.Add(copy);
            link.ContextFlyout = flyout;
        }
    }


    private void ApplyUiScale()
    {
        _uiFactor = Math.Clamp(_cfg.UiScale, 80, 250) / 100.0;
        AppScale.ScaleX = _uiFactor;
        AppScale.ScaleY = _uiFactor;
        UpdateRootSize();
    }

    // FORK: the scaled grid is sized to the window divided by the scale, so
    // the scaled content exactly fills the window.
    private void UpdateRootSize()
    {
        if (ViewportGrid.ActualWidth <= 0 || ViewportGrid.ActualHeight <= 0) return;
        RootGrid.Width = ViewportGrid.ActualWidth / _uiFactor;
        RootGrid.Height = ViewportGrid.ActualHeight / _uiFactor;
        if (!_feedCollapsed && !_menuCollapsed)
            SettingsColumn.Width = new GridLength(EffectiveSettingsWidth());
        UpdateSplitterAlignment();
    }

    private void UpdateSettingsContentWidth()
    {
        // FORK: cap from the column width, not SettingsPane.ActualWidth.
        // A transient ActualWidth read (popup-triggered layout pass)
        // used to stick as a too-small MaxWidth, centering the pivot in
        // the pane with margins on both sides. Collapsed feed: the
        // column is star-sized, cap at the full content width.
        var paneWidth = _feedCollapsed
            ? Math.Max(0, RootGrid.Width - SplitterColumn.Width.Value)
            : EffectiveSettingsWidth();
        if (paneWidth <= 0) return;
        // FORK: Width + Left alignment, not MaxWidth: Stretch with a
        // MaxWidth below the column width centers the pivot, which
        // is the left margin seen when a transient layout pass
        // (dropdown popup) shrank the cap.
        ViewPivot.HorizontalAlignment = HorizontalAlignment.Left;
        ViewPivot.Width = paneWidth;
        // FORK: ManualBox no longer lives in the pane (it moved to the
        // top of the feed), so it is not capped by the pane width.
    }

    private void SplitterThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        // Dragging the strip re-opens a hidden pane. Keep its width at
        // the last expanded size for this gesture so the scaled root does not
        // reflow while the pointer is captured.
        if (_feedCollapsed) { SetFeedCollapsed(false); return; }
        if (_menuCollapsed) { SetMenuCollapsed(false); return; }
        ApplyDividerDrag(EffectiveSettingsWidth() + e.HorizontalChange);
    }

    // FORK: dragging the divider all the way right hides the feed;
    // all the way left hides the menu. Either hidden state is the
    // button's re-show target.
    private void ApplyDividerDrag(double targetWidth)
    {
        if (targetWidth >= GetMaxSettingsWidth() - 1) { SetFeedCollapsed(true); return; }
        if (targetWidth <= 40) { SetMenuCollapsed(true); return; }
        _settingsWidth = Math.Clamp(targetWidth, GetMinSettingsWidth(), GetMaxSettingsWidth());
        RememberExpandedWidth();
        SettingsColumn.Width = new GridLength(_settingsWidth);
        UpdateSettingsContentWidth();
        UpdateSplitterAlignment();
    }

    // FORK: the divider button hides the FEED (the log), not the settings —
    // tap it and the settings take the whole window, tap again and the log
    // comes back. It is also the drag handle: pressing and moving it
    // resizes the settings column exactly like the strip does, so the
    // button never blocks dragging. A tap is a press+release with almost
    // no movement; a drag re-opens a hidden feed first, then resizes.
    private void CollapseButton_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        ((UIElement)sender).CapturePointer(e.Pointer);
        _collapsePressed = true;
        _collapseDragging = false;
        _collapseStartedCollapsed = _feedCollapsed || _menuCollapsed;
        _collapseStartX = e.GetCurrentPoint(RootGrid).Position.X;
        _collapseStartWidth = EffectiveSettingsWidth();
    }

    private void CollapseButton_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_collapsePressed) return;
        var dx = e.GetCurrentPoint(RootGrid).Position.X - _collapseStartX;
        if (!_collapseDragging && Math.Abs(dx) < 4) return;
        if (!_collapseDragging)
        {
            _collapseDragging = true;
            if (_feedCollapsed) SetFeedCollapsed(false);
            if (_menuCollapsed) SetMenuCollapsed(false);
        }
        // A drag from the collapsed edge is a restore gesture. Resizing in
        // the same gesture shifts the scaled content and can clip its left
        // edge, so leave the saved pane width alone.
        if (_collapseStartedCollapsed) return;
        ApplyDividerDrag(_collapseStartWidth + dx);
    }

    private void CollapseButton_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        ((UIElement)sender).ReleasePointerCapture(e.Pointer);
        if (_collapsePressed && !_collapseDragging)
        {
            // Tap toggles the menu; feed hides by dragging right.
            if (_feedCollapsed) SetFeedCollapsed(false);
            else SetMenuCollapsed(!_menuCollapsed);
        }
        _collapsePressed = false;
        _collapseDragging = false;
    }

    private void CollapseButton_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        ((UIElement)sender).ReleasePointerCapture(e.Pointer);
        _collapsePressed = false;
        _collapseDragging = false;
    }

    private void SetFeedCollapsed(bool collapsed)
    {
        if (collapsed)
            RememberExpandedWidth();
        else
            _settingsWidth = _lastExpandedSettingsWidth;

        _feedCollapsed = collapsed;
        FeedList.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        FeedColumn.Width = collapsed ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        // Move the divider to the window edge when hiding the feed. The view
        // content keeps its splitter-sized maximum width so controls do not
        // stretch or clip across the expanded column.
        SettingsColumn.Width = collapsed
            ? new GridLength(1, GridUnitType.Star)
            : new GridLength(EffectiveSettingsWidth());
        CollapseGlyph.Text = "‹";
        UpdateSettingsContentWidth();
        UpdateSplitterAlignment();
    }

    private void SetMenuCollapsed(bool collapsed)
    {
        if (collapsed)
            RememberExpandedWidth();
        else
            _settingsWidth = _lastExpandedSettingsWidth;

        _menuCollapsed = collapsed;
        SettingsPane.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        SettingsColumn.Width = collapsed
            ? new GridLength(0)
            : new GridLength(EffectiveSettingsWidth());
        CollapseGlyph.Text = collapsed ? "›" : "‹";
        UpdateSettingsContentWidth();
        UpdateSplitterAlignment();
    }

    private double GetMaxSettingsWidth() => Math.Max(0, RootGrid.Width - SplitterColumn.Width.Value);

    // FORK: the column's actual width: user intent clamped to the
    // window. _settingsWidth itself is never overwritten by clamping.
    private double EffectiveSettingsWidth() =>
        Math.Clamp(_settingsWidth, GetMinSettingsWidth(), GetMaxSettingsWidth());

    private double GetMinSettingsWidth() => Math.Min(200, GetMaxSettingsWidth());

    private void RememberExpandedWidth()
    {
        if (_settingsWidth < GetMaxSettingsWidth() - 1)
            _lastExpandedSettingsWidth = _settingsWidth;
    }

    private void UpdateSplitterAlignment()
    {
        var atRightEdge = !_feedCollapsed && EffectiveSettingsWidth() >= GetMaxSettingsWidth() - 1;
        var alignment = _menuCollapsed ? HorizontalAlignment.Left
            : _feedCollapsed || atRightEdge ? HorizontalAlignment.Right
            : HorizontalAlignment.Center;
        CollapseButton.HorizontalAlignment = alignment;
        SplitterLine.HorizontalAlignment = alignment;
    }

    // FORK: Main/Settings view switch in the same window — a WinUI Pivot
    // (the Windows Phone metro pivot) owns the switch; each PivotItem holds
    // its ScrollViewer, so no code reacts to the switch. Main holds the
    // working controls (Control, Send text, Languages, Advanced); the
    // Settings view holds Voice, VRChat, Overlay, API keys, Display.

    // FORK: UI-language switcher — a button showing the current language
    // (bundled flag image + native name) with a menu of all seven.
    private void BuildLangMenu()
    {
        _langMenu = new MenuFlyout();
        foreach (var (code, name) in UiLanguage.Supported)
        {
            var item = new MenuFlyoutItem { Text = name };
            var flag = FlagImages.Get(code);
            if (flag != null) item.Icon = new ImageIcon { Source = flag };
            item.Click += (_, _) =>
            {
                if (_cfg.UiLanguage == code) return;
                _cfg.UiLanguage = code;
                _uiLang = code;
                ApplyUiLanguage();
                RepopulateFeed();
            };
            _langMenu.Items.Add(item);
        }
    }

    private void LangButton_Click(object sender, RoutedEventArgs e) => _langMenu?.ShowAt(LangButton);

    private void ApplyUiLanguage()
    {
        RefreshTranslatorItems();

        MainPivotItem.Header = T("Main");
        OverlayPivotItem.Header = T("Overlay");
        SettingsPivotItem.Header = T("Settings");
        AddonsHeader.Text = T("Addons");
        DisplayGroupHeader.Text = T("Display");
        AddonRecognizersHeader.Text = T("Recognizers");
        AddonTranslatorsHeader.Text = T("Translators");
        SenseVoiceAddonLabel.Text = T("SenseVoice (local recognizer)");
        BergamotAddonLabel.Text = T("Bergamot (local translator)");
        BergamotAutoDownloadBox.Content = T("Download pairs automatically");
        BergamotDownloadButton.Content = T("Download current pair");
        RefreshAddonUi();
        VoiceGroupHeader.Text = T("Voice");
        VrChatGroupHeader.Text = T("VRChat");
        ApiKeysGroupHeader.Text = T("API keys");
        DesktopSectionHeader.Text = T("Desktop");
        LeftSectionHeader.Text = T("Left hand");
        RightSectionHeader.Text = T("Right hand");

        RefreshStartStopButton();
        ClearFeedButton.Content = T("Clear feed");
        CheckUpdatesButton.Content = T("Check for updates");
        MaintenanceGroupHeader.Text = T("Maintenance");
        AutoUpdateLabel.Text = T("Auto-update:");
        AutoUpdateCombo.ItemsSource = new List<LangOption>
            { new("3", T("Startup + Shutdown")), new("2", T("Startup")),
              new("1", T("Notify only")), new("0", T("Disabled")) };
        SelectByCode(AutoUpdateCombo, _cfg.AutoUpdateMode.ToString());
        ResetSettingsButton.Content = T("Reset to default settings");
        SendButton.Content = T("Send");
        ManualBox.PlaceholderText = T("Send message...");
        CopyAllMenuItem.Text = T("Copy all");
        AdvancedCopyMenuItem.Text = T("Advanced copy...");
        SelectMessagesMenuItem.Text = T("Select messages");
        CopySelectedButton.Content = T("Copy");
        AdvancedCopySelectedButton.Content = T("Advanced copy...");
        CancelSelectionButton.Content = T("Cancel");
        ToolTipService.SetToolTip(UpdateButton, T(_updateDownloaded ? "Restart to update" : "Download update"));
        SetStatusIndicator(_lastStatus);
        if (_lastUpdateStatus.Length > 0)
            UpdateStatusText.Text = TranslateStatus(_lastUpdateStatus);
        MutedText.Text = _engine.IsMuted ? T("MUTED") : "";
        LangName.Text = UiLanguage.NativeName(_uiLang);
        LangFlag.Source = FlagImages.Get(_uiLang);

        FromMainLabel.Text = T("From:");
        FromVoiceLabel.Text = T("From:");
        ToLabel.Text = T("To:");
        RecognizerLabel.Text = T("Recognizer:");
        UpdateSenseVoiceNote();
        TranslatorLabel.Text = T("Final translator:");
        InterimTranslatorLabel.Text = T("Interim translator:");
        MicLabel.Text = T("Mic:");
        DesktopAudioLabel.Text = T("Incoming:");
        SecondIncomingModeLabel.Text = T("Second incoming mode");
        FirstIncomingLabel.Text = T("First incoming app:");
        FirstAppBox.PlaceholderText = T("App name");
        FirstAppPickButton.Content = T("Pick...");
        SecondIncomingLabel.Text = T("Second incoming app:");
        SecondAppBox.PlaceholderText = T("App name");
        SecondAppPickButton.Content = T("Pick...");
        SecondSourceColorLabel.Text = T("Second source color:");
        InterimEllipsisLabel.Text = T("Interim ellipsis instead of dimming");
        DesktopOverlayCcStyleLabel.Text = T("CC style (tight line boxes)");
        SecondIncomingNote.Text = T("Overrides voice settings while on: mic off, second app transcription only.");
        CustomAppBox.PlaceholderText = T("Process name, e.g. Discord");
        LogSizeLabel.Text = T("Log font size:");
        LogSubtextLabel.Text = T("Subtext size %:");
        LogEntriesLabel.Text = T("Max log entries:");
        UiSizeLabel.Text = T("UI size %:");
        GroqLabel.Text = T("Groq:");
        GeminiLabel.Text = T("Gemini:");
        CloudflareAccountLabel.Text = T("Cloudflare account ID:");
        CloudflareTokenLabel.Text = T("Cloudflare Workers AI API Token:");
        ToolTipService.SetToolTip(GroqKeyLink, $"{T("Get a Groq API key")} — https://console.groq.com/keys");
        ToolTipService.SetToolTip(GeminiKeyLink, $"{T("Get a Gemini API key")} — https://aistudio.google.com/apikey");
        ToolTipService.SetToolTip(CloudflareAccountLink, $"{T("Find your Cloudflare account ID")} — https://dash.cloudflare.com/?to=/:account/ai/workers-ai/api-quick-start");
        ToolTipService.SetToolTip(CloudflareTokenLink, $"{T("Get a Cloudflare API token")} — https://dash.cloudflare.com/profile/api-tokens");
        RefreshKeyLinkFlyouts();
        UpdateEngineKeyWarnings();
        MaxEntriesDesktopLabel.Text = T("Max lines:");
        MaxEntriesHmdLabel.Text = T("Max lines:");
        MaxEntriesLeftLabel.Text = T("Max lines:");
        MaxEntriesRightLabel.Text = T("Max lines:");
        OverlayFontSizeDesktopLabel.Text = T("Font size:");
        OverlayFontSizeHmdLabel.Text = T("Font size:");
        OverlayFontSizeLeftLabel.Text = T("Font size:");
        OverlayFontSizeRightLabel.Text = T("Font size:");
        MaxWidthDesktopLabel.Text = T("Max width (px):");
        WidthCmHmdLabel.Text = T("Width (cm):");
        WidthCmLeftLabel.Text = T("Width (cm):");
        WidthCmRightLabel.Text = T("Width (cm):");
        OpacityDesktopLabel.Text = T("Opacity");
        LiveDimDesktopLabel.Text = T("Brightness");
        CornerRadiusDesktopLabel.Text = T("Rounded Corners");
        OpacityHmdLabel.Text = T("Opacity %:");
        OpacityLeftLabel.Text = T("Opacity %:");
        OpacityRightLabel.Text = T("Opacity %:");
        DisplaySecDesktopLabel.Text = T("Display sec (0=always):");
        DisplaySecHmdLabel.Text = T("Display sec (0=always):");
        DisplaySecLeftLabel.Text = T("Display sec (0=always):");
        DisplaySecRightLabel.Text = T("Display sec (0=always):");
        FadeoutSecHmdLabel.Text = T("Fadeout sec:");
        FadeoutSecLeftLabel.Text = T("Fadeout sec:");
        FadeoutSecRightLabel.Text = T("Fadeout sec:");
        PosXHmdLabel.Text = T("Pos X (m):");
        PosYHmdLabel.Text = T("Pos Y (m):");
        PosZHmdLabel.Text = T("Pos Z (m):");
        PosXLeftLabel.Text = T("Pos X (m):");
        PosYLeftLabel.Text = T("Pos Y (m):");
        PosZLeftLabel.Text = T("Pos Z (m):");
        PosXRightLabel.Text = T("Pos X (m):");
        PosYRightLabel.Text = T("Pos Y (m):");
        PosZRightLabel.Text = T("Pos Z (m):");

        SendToChatboxBox.Content = T("Send to chatbox");
        TranslateMySpeechLabel.Text = T("Translate my speech");
        TranslateIncomingLabel.Text = T("Translate incoming speech");
        TranslationOnlyBox.Content = T("Translation only (no original)");
        SendWithoutWaitingBox.Content = T("Send Text Automatically");
        DisableWhenMutedBox.Content = T("Disable when muted");
        SendUserDataBox.Content = T("Send user data (OSC)");
        DesktopOverlayLabel.Text = T("Desktop overlay");
        DesktopOverlayHideWhenSteamVrLabel.Text = T("Hide when SteamVR is active");
        HmdEnabledLabel.Text = T("Enabled");
        LeftEnabledLabel.Text = T("Enabled");
        RightEnabledLabel.Text = T("Enabled");
        ShowOriginalDesktopLabel.Text = T("Show original transcription");
        ShowOriginalHmdLabel.Text = T("Show original transcription");
        ShowOriginalLeftLabel.Text = T("Show original transcription");
        ShowOriginalRightLabel.Text = T("Show original transcription");
    }

    private void WireControls()
    {
        var sources = Languages.Source.Select(l => new LangOption(l.Code, l.Name)).ToList();
        var targets = Languages.Target.Select(l => new LangOption(l.Code, l.Name)).ToList();
        FromComboMain.ItemsSource = sources;
        FromComboSettings.ItemsSource = sources;
        TargetCombo.ItemsSource = targets;
        RefreshRecognizerItems();
        RefreshTranslatorItems();

        foreach (var cb in _sourceCombos)
        {
            cb.SelectionChanged += (_, _) =>
            {
                if (!_loading && cb.SelectedItem is LangOption o)
                {
                    _cfg.SourceLanguage = o.Code;
                    UpdateSenseVoiceNote();
                    UpdateEngineKeyWarnings();
                    // FORK: the From dropdown exists twice (Main + Settings);
                    // keep the other one on the same language.
                    foreach (var other in _sourceCombos)
                        if (other != cb) SelectByCode(other, o.Code);
                }
            };
        }
        TargetCombo.SelectionChanged += (_, _) =>
        {
            // FORK: transcription-only is a target choice, not a language:
            // picking it flips the SpeechToTextOnly flag and leaves the
            // real target language alone (the recognizers always need a
            // real language). Picking a language clears the flag.
            if (!_loading && TargetCombo.SelectedItem is LangOption o)
            {
                if (o.Code == ConfigObject.TranscriptionOnlyTarget) _cfg.SpeechToTextOnly = true;
                else { _cfg.TargetLanguage = o.Code; _cfg.SpeechToTextOnly = false; }
                UpdateSenseVoiceNote();
                UpdateEngineKeyWarnings();
            }
            RefreshTargetQuickButtons();
        };
        RecognizerCombo.SelectionChanged += (_, _) =>
        {
            if (!_loading && RecognizerCombo.SelectedItem is LangOption o)
            {
                _cfg.Recognizer = int.Parse(o.Code);
                UpdateSenseVoiceNote();
                UpdateEngineKeyWarnings();
            }
        };
        // FORK: the SenseVoice language note shows only while the
        // recognizer dropdown is focused. WinUI keeps focus on the
        // ComboBox after a selection, so the note appears right when
        // SenseVoice is picked and hides when focus moves on (click
        // elsewhere, pivot switch). No dismissal state is stored.
        RecognizerCombo.GotFocus += (_, _) => { _recognizerComboFocused = true; UpdateSenseVoiceNote(); };
        RecognizerCombo.LostFocus += (_, _) => { _recognizerComboFocused = false; UpdateSenseVoiceNote(); };
        TranslatorCombo.SelectionChanged += (_, _) =>
        {
            if (!_loading && TranslatorCombo.SelectedItem is LangOption o)
            {
                _cfg.Translator = int.Parse(o.Code);
                UpdateEngineKeyWarnings();
            }
        };
        InterimTranslatorCombo.SelectionChanged += (_, _) =>
        {
            if (!_loading && InterimTranslatorCombo.SelectedItem is LangOption o)
            {
                _cfg.InterimTranslator = int.Parse(o.Code);
                UpdateEngineKeyWarnings();
            }
        };
        // FORK: device lists refresh when the dropdown opens — no
        // Refresh button. RefreshMics/RefreshDesktopAudio preserve the
        // configured selection and guard SelectionChanged via _loading.
        // FORK: opening the mic dropdown shifted the whole settings
        // pane right, leaving a left margin, reverting on close; other
        // dropdowns do not do it. The mic combo is the one whose
        // selected text ("Default (Microphone (...))") is wider than
        // the pane, so a bring-into-view request from the combo or its
        // popup makes the pane ScrollViewer offset horizontally
        // despite horizontal scrolling being disabled. The first guard
        // refused only ComboBoxItem targets and did not stop it, so
        // refuse any request whose target is a ComboBox or inside one,
        // and pin the offset. Label/textbox bring-into-view (API key
        // and addon links) still works.
        // FORK: pane content spans the available width. A StackPanel
        // inside a ScrollViewer otherwise sizes to its widest child's
        // desired width (the longest dropdown text), centering with a
        // left margin and resizing when a dropdown opens. Pin each
        // root panel to the viewport width.
        foreach (var (pane, content) in new[]
                 { (MainScroll, MainContent), (OverlayScroll, OverlayContent),
                   (SettingsScroll, SettingsContent) })
        {
            void PinWidth()
            {
                if (pane.ViewportWidth > 0) content.Width = pane.ViewportWidth;
            }
            pane.SizeChanged += (_, _) => PinWidth();
            pane.ViewChanged += (_, _) => PinWidth();
            PinWidth();
        }
        foreach (var pane in new[] { MainScroll, OverlayScroll, SettingsScroll })
        {
            pane.BringIntoViewRequested += (_, e) =>
            {
                for (DependencyObject? el = e.TargetElement; el != null;
                     el = VisualTreeHelper.GetParent(el))
                {
                    if (el is ComboBox or ComboBoxItem) { e.Handled = true; break; }
                }
            };
            pane.ViewChanged += (_, _) =>
            {
                if (pane.HorizontalOffset != 0)
                    pane.ChangeView(0, null, null, true);
            };
        }
        MicCombo.DropDownOpened += (_, _) => RefreshMics();
        DesktopAudioCombo.DropDownOpened += (_, _) => RefreshDesktopAudio();
        MicCombo.SelectionChanged += (_, _) =>
        {
            if (_loading || MicCombo.SelectedItem is not string name) return;
            // FORK: the first item is the Default entry; picking it means
            // follow the system default (empty config), not a fixed device.
            _cfg.Microphone = name == _defaultMicItem ? "" : name;
        };
        DesktopAudioCombo.SelectionChanged += async (_, _) =>
        {
            if (DesktopAudioCombo.SelectedItem is not string name) return;
            CustomAppBox.Visibility = name == _customAppItem
                ? Visibility.Visible : Visibility.Collapsed;
            if (_loading) return;
            // FORK: "VRChat Only" is the default (process loopback);
            // "Discord Only" and "Custom app..." loopback that process
            // by name; "Default Output (...)" follows the system
            // default output; a device name selects that render device.
            _cfg.DesktopAudioDevice = name switch
            {
                var n when n == _vrchatOnlyItem => "",
                var n when n == _discordOnlyItem => Loopback.ProcessPrefix + "Discord",
                var n when n == _customAppItem => Loopback.ProcessPrefix + CustomAppBox.Text.Trim(),
                var n when n == _defaultOutputItem => Loopback.DefaultOutputSentinel,
                _ => name,
            };
            if (name == _customAppItem) await PickCustomAppAsync();
        };
        // FORK: commit the custom process name on focus loss / Enter,
        // not per keystroke — each config change restarts the engine.
        CustomAppBox.LostFocus += (_, _) => CommitCustomApp();
        CustomAppBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) CommitCustomApp();
        };
        SecondIncomingEnabledBox.Toggled += (_, _) =>
        {
            if (_loading) return;
            _cfg.SecondIncomingEnabled = SecondIncomingEnabledBox.IsOn;
            UpdateSecondIncomingUi();
        };
        FirstAppBox.LostFocus += (_, _) => CommitFirstApp();
        FirstAppBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) CommitFirstApp();
        };
        SecondAppBox.LostFocus += (_, _) => CommitSecondApp();
        SecondAppBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) CommitSecondApp();
        };

        WireCheck(BergamotAutoDownloadBox, v =>
        {
            _cfg.BergamotAutoDownload = v;
            BergamotTranslator.AutoDownload = v;
            if (v && (_cfg.Translator == 2 || _cfg.InterimTranslator == 2))
                BergamotTranslator.Prewarm(_cfg.SourceLanguage, _cfg.TargetLanguage);
            UpdateEngineKeyWarnings();
            RefreshBergamotAddonUi();
        });
        WireCheck(SendToChatboxBox, v => _cfg.SendToChatbox = v);
        WireCheck(TranslateMySpeechBox, v => _cfg.MicTranslation = v);
        WireCheck(TranslateIncomingBox, v => _cfg.DesktopTranslation = v);
        WireCheck(TranslationOnlyBox, v => _cfg.TranslationOnly = v);
        WireCheck(SendWithoutWaitingBox, v => _cfg.SendWithoutWaitingForFinish = v);
        WireCheck(DisableWhenMutedBox, v => _cfg.DisableWhenMuted = v);
        AutoUpdateCombo.SelectionChanged += (_, _) =>
        {
            if (!_loading && AutoUpdateCombo.SelectedItem is LangOption o)
                _cfg.AutoUpdateMode = int.Parse(o.Code);
        };
        WireCheck(SendUserDataBox, v => _cfg.SendUserData = v);
        UseDevBuildsBox.Checked += async (_, _) =>
        {
            if (_loading || _cfg.UseDevBuilds) return;
            var dialog = new ContentDialog
            {
                Title = T("Enroll in dev builds"),
                Content = T("Dev builds are untested and may be unstable or broken. Enroll anyway?"),
                PrimaryButtonText = T("Enroll"),
                CloseButtonText = T("Cancel"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = this.XamlRoot,
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                _cfg.UseDevBuilds = true;
            else
                UseDevBuildsBox.IsChecked = false;
        };
        UseDevBuildsBox.Unchecked += (_, _) => { if (!_loading) _cfg.UseDevBuilds = false; };
        WireCheck(DevOverlaySeedBox, v => _cfg.DevOverlaySeed = v);
        if (Updater.IsDevBuild) DevOverlaySeedBox.Visibility = Visibility.Visible;
        WireCheck(DesktopOverlayBox, v => _cfg.DesktopOverlayEnabled = v);
        WireCheck(DesktopOverlayCcStyleBox, v => _cfg.DesktopOverlayCcStyle = v);
        WireCheck(DesktopOverlayHideWhenSteamVrBox, v => _cfg.DesktopOverlayHideWhenSteamVr = v);
        WireCheck(HmdEnabledBox, v => _cfg.OverlayHmdEnabled = v);
        WireCheck(LeftEnabledBox, v => _cfg.OverlayLeftEnabled = v);
        WireCheck(RightEnabledBox, v => _cfg.OverlayRightEnabled = v);
        WireCheck(InterimEllipsisBox, v => _cfg.OverlayInterimEllipsis = v);
        SecondSourceColorBox.LostFocus += (_, _) => CommitSecondSourceColor();
        SecondSourceColorBox.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) { CommitSecondSourceColor(); e.Handled = true; } };
        WireCheck(ShowOriginalDesktopBox, v => _cfg.OverlayShowOriginalDesktop = v);
        WireCheck(ShowOriginalHmdBox, v => _cfg.OverlayShowOriginalHmd = v);
        WireCheck(ShowOriginalLeftBox, v => _cfg.OverlayShowOriginalLeft = v);
        WireCheck(ShowOriginalRightBox, v => _cfg.OverlayShowOriginalRight = v);
        WireNum(LogSizeBox, v => { _cfg.LogFontSize = v; ApplyLogFont(); });
        WireNum(LogSubtextBox, v => { _cfg.LogSubtextPercent = v; ApplyLogFont(); });
        WireNum(LogEntriesBox, v => _cfg.LogMaxEntries = v);
        WireNum(UiScaleBox, v =>
        {
            if (_cfg.UiScale == v) return;
            _cfg.UiScale = v;
            ApplyUiScale();
        });
        WireNum(MaxEntriesDesktopBox, v => _cfg.OverlayMaxEntriesDesktop = v);
        WireNum(OverlayFontSizeDesktopBox, v => _cfg.OverlayFontSizeDesktop = v);
        WireNum(MaxWidthDesktopBox, v => _cfg.OverlayMaxWidthPx = v);
        WireNum(DisplaySecDesktopBox, v => _cfg.OverlayDisplayDurationSecDesktop = v);
        WireNum(MaxEntriesHmdBox, v => _cfg.OverlayMaxEntriesHmd = v);
        WireNum(OverlayFontSizeHmdBox, v => _cfg.OverlayFontSizeHmd = v);
        WireNum(WidthCmHmdBox, v => _cfg.OverlayWidthCmHmd = v);
        WireNum(DisplaySecHmdBox, v => _cfg.OverlayDisplayDurationSecHmd = v);
        WireNum(FadeoutSecHmdBox, v => _cfg.OverlayFadeoutDurationSecHmd = v);
        WireNum(MaxEntriesLeftBox, v => _cfg.OverlayMaxEntriesLeft = v);
        WireNum(OverlayFontSizeLeftBox, v => _cfg.OverlayFontSizeLeft = v);
        WireNum(WidthCmLeftBox, v => _cfg.OverlayWidthCmLeft = v);
        WireNum(DisplaySecLeftBox, v => _cfg.OverlayDisplayDurationSecLeft = v);
        WireNum(FadeoutSecLeftBox, v => _cfg.OverlayFadeoutDurationSecLeft = v);
        WireNum(MaxEntriesRightBox, v => _cfg.OverlayMaxEntriesRight = v);
        WireNum(OverlayFontSizeRightBox, v => _cfg.OverlayFontSizeRight = v);
        WireNum(WidthCmRightBox, v => _cfg.OverlayWidthCmRight = v);
        WireNum(DisplaySecRightBox, v => _cfg.OverlayDisplayDurationSecRight = v);
        WireNum(FadeoutSecRightBox, v => _cfg.OverlayFadeoutDurationSecRight = v);
        WireDbl(PosXHmdBox, v => _cfg.OverlayPosXHmd = v);
        WireDbl(PosYHmdBox, v => _cfg.OverlayPosYHmd = v);
        WireDbl(PosZHmdBox, v => _cfg.OverlayPosZHmd = v);
        WireDbl(PosXLeftBox, v => _cfg.OverlayPosXLeft = v);
        WireDbl(PosYLeftBox, v => _cfg.OverlayPosYLeft = v);
        WireDbl(PosZLeftBox, v => _cfg.OverlayPosZLeft = v);
        WireDbl(PosXRightBox, v => _cfg.OverlayPosXRight = v);
        WireDbl(PosYRightBox, v => _cfg.OverlayPosYRight = v);
        WireDbl(PosZRightBox, v => _cfg.OverlayPosZRight = v);

        WireKey(GroqKeyBox, v => _cfg.GroqApiKey = v);
        WireKey(GeminiKeyBox, v => _cfg.GeminiApiKey = v);
        WireKeyOnCommit(CloudflareAccountBox, v => _cfg.CloudflareAccountId = v);
        WireKeyOnCommit(CloudflareTokenBox, v => _cfg.CloudflareApiToken = v);
        WireKeyLink(GroqKeyLink, "https://console.groq.com/keys");
        WireKeyLink(GeminiKeyLink, "https://aistudio.google.com/apikey");
        // FORK: Cloudflare account ID link goes to the Workers AI
        // REST API quick-start page (shows the account ID). Token
        // link is a template URL prefilled with only Workers AI
        // Read, the one permission the /ai/run endpoint needs;
        // key "ai" verified live 2026-12-22 (workers_ai,
        // workers-ai and "Workers AI" all silently drop). The
        // quick-start page's own token button also adds Edit.
        WireKeyLink(CloudflareAccountLink, "https://dash.cloudflare.com/?to=/:account/ai/workers-ai/api-quick-start");
        WireKeyLink(CloudflareTokenLink, "https://dash.cloudflare.com/profile/api-tokens?permissionGroupKeys=%5B%7B%22key%22%3A%22ai%22%2C%22type%22%3A%22read%22%7D%5D&accountId=%2A&zoneId=all&name=KikuVRCTan");

        WireOpacity(OpacityDesktopSlider, OpacityDesktopValueLabel, v => _cfg.OverlayOpacityDesktop = v);
        WireOpacity(LiveDimDesktopSlider, LiveDimDesktopValueLabel, v => _cfg.OverlayTextPercentDesktop = v);
        WireOpacity(CornerRadiusDesktopSlider, CornerRadiusDesktopValueLabel, v => _cfg.OverlayCornerRadiusDesktop = v, suffix: "");
        WireOpacity(OpacityHmdSlider, OpacityHmdValueLabel, v => _cfg.OverlayOpacityHmd = v);
        WireOpacity(OpacityLeftSlider, OpacityLeftValueLabel, v => _cfg.OverlayOpacityLeft = v);
        WireOpacity(OpacityRightSlider, OpacityRightValueLabel, v => _cfg.OverlayOpacityRight = v);
    }

    // FORK: one opacity slider per VR anchor; the desktop anchor has none.
    private void WireOpacity(Slider slider, TextBlock label, Action<int> set, string suffix = "%")
    {
        slider.ValueChanged += (_, args) =>
        {
            if (_loading) return;
            var v = (int)Math.Round(args.NewValue);
            set(v);
            label.Text = v + suffix;
        };
    }

    private void WireCheck(CheckBox box, Action<bool> set)
    {
        box.Checked += (_, _) => { if (!_loading) set(true); };
        box.Unchecked += (_, _) => { if (!_loading) set(false); };
    }

    // FORK: ToggleSwitch version, for the Advanced toggles in Main.
    private void WireCheck(ToggleSwitch sw, Action<bool> set)
    {
        sw.Toggled += (_, _) => { if (!_loading) set(sw.IsOn); };
    }

    private void WireNum(NumberBox box, Action<int> set)
    {
        box.ValueChanged += (_, args) => { if (!_loading) set((int)Math.Round(args.NewValue)); };
    }

    private void WireDbl(NumberBox box, Action<double> set)
    {
        box.ValueChanged += (_, args) => { if (!_loading) set(args.NewValue); };
    }

    private void WireKey(TextBox box, Action<string> set)
    {
        box.TextChanged += (_, _) =>
        {
            if (_loading) return;
            set(box.Text);
            UpdateEngineKeyWarnings();
        };
    }

    private void WireKeyOnCommit(TextBox box, Action<string> set)
    {
        void Commit()
        {
            if (_loading) return;
            set(box.Text.Trim());
            UpdateEngineKeyWarnings();
        }

        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            Commit();
            args.Handled = true;
        };
    }

    private void LoadFromConfig()
    {
        _loading = true;
        try
        {
            SelectByCode(FromComboMain, _cfg.SourceLanguage);
            SelectByCode(FromComboSettings, _cfg.SourceLanguage);
            SelectByCode(TargetCombo, _cfg.SpeechToTextOnly ? ConfigObject.TranscriptionOnlyTarget : _cfg.TargetLanguage);
            SelectByCode(RecognizerCombo, _cfg.Recognizer.ToString());
            SelectByCode(TranslatorCombo, _cfg.Translator.ToString());
            SelectByCode(InterimTranslatorCombo, _cfg.InterimTranslator.ToString());

            BergamotAutoDownloadBox.IsChecked = _cfg.BergamotAutoDownload;
            SendToChatboxBox.IsChecked = _cfg.SendToChatbox;
            TranslateMySpeechBox.IsOn = _cfg.MicTranslation;
            SecondIncomingEnabledBox.IsOn = _cfg.SecondIncomingEnabled;
            FirstAppBox.Text = _cfg.DesktopAudioDevice.StartsWith(Loopback.ProcessPrefix)
                ? _cfg.DesktopAudioDevice[Loopback.ProcessPrefix.Length..]
                : _cfg.DesktopAudioDevice.Length == 0 ? "VRChat" : "";
            SecondSourceColorBox.Text = _cfg.SecondSourceColor;
            UpdateSecondSourceColorPreview();
            InterimEllipsisBox.IsOn = _cfg.OverlayInterimEllipsis;
            SecondAppBox.Text = _cfg.SecondDesktopAudioDevice.StartsWith(Loopback.ProcessPrefix)
                ? _cfg.SecondDesktopAudioDevice[Loopback.ProcessPrefix.Length..] : "";
            UpdateSecondIncomingUi();
            TranslateIncomingBox.IsOn = _cfg.DesktopTranslation;
            TranslationOnlyBox.IsChecked = _cfg.TranslationOnly;
            SendWithoutWaitingBox.IsChecked = _cfg.SendWithoutWaitingForFinish;
            DisableWhenMutedBox.IsChecked = _cfg.DisableWhenMuted;
            SelectByCode(AutoUpdateCombo, _cfg.AutoUpdateMode.ToString());
            SendUserDataBox.IsChecked = _cfg.SendUserData;
            UseDevBuildsBox.IsChecked = _cfg.UseDevBuilds;
            DevOverlaySeedBox.IsChecked = _cfg.DevOverlaySeed;
            DesktopOverlayBox.IsOn = _cfg.DesktopOverlayEnabled;
            DesktopOverlayCcStyleBox.IsOn = _cfg.DesktopOverlayCcStyle;
            DesktopOverlayHideWhenSteamVrBox.IsOn = _cfg.DesktopOverlayHideWhenSteamVr;
            HmdEnabledBox.IsOn = _cfg.OverlayHmdEnabled;
            LeftEnabledBox.IsOn = _cfg.OverlayLeftEnabled;
            RightEnabledBox.IsOn = _cfg.OverlayRightEnabled;
            ShowOriginalDesktopBox.IsOn = _cfg.OverlayShowOriginalDesktop;
            ShowOriginalHmdBox.IsOn = _cfg.OverlayShowOriginalHmd;
            ShowOriginalLeftBox.IsOn = _cfg.OverlayShowOriginalLeft;
            ShowOriginalRightBox.IsOn = _cfg.OverlayShowOriginalRight;

            LogSizeBox.Value = Math.Clamp(_cfg.LogFontSize, 8, 24);
            LogSubtextBox.Value = Math.Clamp(_cfg.LogSubtextPercent, 30, 100);
            LogEntriesBox.Value = Math.Clamp(_cfg.LogMaxEntries, 10, 1000);
            UiScaleBox.Value = Math.Clamp(_cfg.UiScale, 80, 250);
            MaxEntriesDesktopBox.Value = Math.Clamp(_cfg.OverlayMaxEntriesDesktop, 1, 12);
            OverlayFontSizeDesktopBox.Value = Math.Max(1, _cfg.OverlayFontSizeDesktop);
            MaxWidthDesktopBox.Value = Math.Clamp(_cfg.OverlayMaxWidthPx, 400, 4000);
            DisplaySecDesktopBox.Value = Math.Clamp(_cfg.OverlayDisplayDurationSecDesktop, 0, 3600);
            MaxEntriesHmdBox.Value = Math.Clamp(_cfg.OverlayMaxEntriesHmd, 1, 12);
            OverlayFontSizeHmdBox.Value = Math.Max(1, _cfg.OverlayFontSizeHmd);
            WidthCmHmdBox.Value = Math.Clamp(_cfg.OverlayWidthCmHmd, 40, 200);
            DisplaySecHmdBox.Value = Math.Clamp(_cfg.OverlayDisplayDurationSecHmd, 0, 3600);
            FadeoutSecHmdBox.Value = Math.Clamp(_cfg.OverlayFadeoutDurationSecHmd, 0, 30);
            MaxEntriesLeftBox.Value = Math.Clamp(_cfg.OverlayMaxEntriesLeft, 1, 12);
            OverlayFontSizeLeftBox.Value = Math.Max(1, _cfg.OverlayFontSizeLeft);
            WidthCmLeftBox.Value = Math.Clamp(_cfg.OverlayWidthCmLeft, 20, 200);
            DisplaySecLeftBox.Value = Math.Clamp(_cfg.OverlayDisplayDurationSecLeft, 0, 3600);
            FadeoutSecLeftBox.Value = Math.Clamp(_cfg.OverlayFadeoutDurationSecLeft, 0, 30);
            MaxEntriesRightBox.Value = Math.Clamp(_cfg.OverlayMaxEntriesRight, 1, 12);
            OverlayFontSizeRightBox.Value = Math.Max(1, _cfg.OverlayFontSizeRight);
            WidthCmRightBox.Value = Math.Clamp(_cfg.OverlayWidthCmRight, 20, 200);
            DisplaySecRightBox.Value = Math.Clamp(_cfg.OverlayDisplayDurationSecRight, 0, 3600);
            FadeoutSecRightBox.Value = Math.Clamp(_cfg.OverlayFadeoutDurationSecRight, 0, 30);
            PosXHmdBox.Value = Math.Clamp(_cfg.OverlayPosXHmd, -2, 2);
            PosYHmdBox.Value = Math.Clamp(_cfg.OverlayPosYHmd, -2, 2);
            PosZHmdBox.Value = Math.Clamp(_cfg.OverlayPosZHmd, -2, 2);
            PosXLeftBox.Value = Math.Clamp(_cfg.OverlayPosXLeft, -2, 2);
            PosYLeftBox.Value = Math.Clamp(_cfg.OverlayPosYLeft, -2, 2);
            PosZLeftBox.Value = Math.Clamp(_cfg.OverlayPosZLeft, -2, 2);
            PosXRightBox.Value = Math.Clamp(_cfg.OverlayPosXRight, -2, 2);
            PosYRightBox.Value = Math.Clamp(_cfg.OverlayPosYRight, -2, 2);
            PosZRightBox.Value = Math.Clamp(_cfg.OverlayPosZRight, -2, 2);
            GroqKeyBox.Text = _cfg.GroqApiKey;
            GeminiKeyBox.Text = _cfg.GeminiApiKey;
            CloudflareAccountBox.Text = _cfg.CloudflareAccountId;
            CloudflareTokenBox.Text = _cfg.CloudflareApiToken;
            OpacityDesktopSlider.Value = Math.Clamp(_cfg.OverlayOpacityDesktop, 0, 100);
            OpacityDesktopValueLabel.Text = ((int)OpacityDesktopSlider.Value) + "%";
            LiveDimDesktopSlider.Value = Math.Clamp(_cfg.OverlayTextPercentDesktop, 0, 100);
            LiveDimDesktopValueLabel.Text = ((int)LiveDimDesktopSlider.Value) + "%";
            CornerRadiusDesktopSlider.Value = Math.Clamp(_cfg.OverlayCornerRadiusDesktop, 0, 40);
            CornerRadiusDesktopValueLabel.Text = ((int)CornerRadiusDesktopSlider.Value).ToString();
            OpacityHmdSlider.Value = Math.Clamp(_cfg.OverlayOpacityHmd, 10, 100);
            OpacityHmdValueLabel.Text = ((int)OpacityHmdSlider.Value) + "%";
            OpacityLeftSlider.Value = Math.Clamp(_cfg.OverlayOpacityLeft, 10, 100);
            OpacityLeftValueLabel.Text = ((int)OpacityLeftSlider.Value) + "%";
            OpacityRightSlider.Value = Math.Clamp(_cfg.OverlayOpacityRight, 10, 100);
            OpacityRightValueLabel.Text = ((int)OpacityRightSlider.Value) + "%";

            if (!_startupDeferred)
            {
                RefreshMics();
                RefreshDesktopAudio();
            }
            RefreshTargetQuickButtons();
            UpdateSenseVoiceNote();
            UpdateEngineKeyWarnings();
            if (!_startupDeferred) RefreshAddonUi();
        }
        finally { _loading = false; }
    }

    private static void SelectByCode(ComboBox cb, string code)
    {
        for (var i = 0; i < cb.Items.Count; i++)
            if (cb.Items[i] is LangOption o && o.Code == code) { cb.SelectedIndex = i; return; }
        cb.SelectedIndex = 0;
    }

    // FORK: the quick buttons are ToggleButtons; the one matching the
    // current target is checked, which renders it in the accent color,
    // pressed in — the platform's "selected" look. The selected target
    // is the transcription-only choice while the flag is on, else the
    // real target language.
    private void RefreshTargetQuickButtons()
    {
        var selected = _cfg.SpeechToTextOnly ? ConfigObject.TranscriptionOnlyTarget : _cfg.TargetLanguage;
        foreach (var (button, code) in _targetQuickButtons)
            button.IsChecked = code == selected;
    }

    private void RefreshMics()
    {
        _loading = true;
        try
        {
            var mics = _engine.GetMicrophones();
            // FORK: the default device is offered as "Default (<name>)"
            // instead of MiniAudio's "Primary Sound Capture Driver".
            // That legacy alias is dropped from the list; the Default
            // entry represents it.
            _defaultMicName = _engine.GetDefaultMicrophoneName();
            _defaultMicItem = $"{T("Default")} ({_defaultMicName})";
            var items = new List<string> { _defaultMicItem };
            items.AddRange(mics.Select(m => m.Name)
                .Where(n => n != "Primary Sound Capture Driver" && n != _defaultMicName));
            MicCombo.ItemsSource = items;
            var idx = _cfg.Microphone.Length > 0
                ? MicCombo.Items.IndexOf(_cfg.Microphone)
                : 0;
            MicCombo.SelectedIndex = idx >= 0 ? idx : 0;
        }
        finally { _loading = false; }
    }

    // FORK: the Mic label is plain "Mic:" — the dropdown's Default
    // entry already shows the default device, so the label does not
    // repeat it.
    private string _defaultMicName = "";
    private string _defaultMicItem = "";

    // FORK: incoming audio source. "VRChat Only" is the actual default
    // (process loopback) and first; "Discord Only" / "Custom app..."
    // loopback a process by name; "Default Output (<name>)" follows
    // the system default output; the rest are fixed render devices.
    private string _vrchatOnlyItem = "";
    private string _discordOnlyItem = "";
    private string _customAppItem = "";
    private string _defaultOutputItem = "";

    private async Task PickCustomAppAsync() =>
        await PickAppAsync(app => { CustomAppBox.Text = app; CommitCustomApp(); });

    private async void FirstAppPickButton_Click(object sender, RoutedEventArgs e) =>
        await PickAppAsync(app => { FirstAppBox.Text = app; CommitFirstApp(); });

    private void CommitFirstApp()
    {
        if (_loading) return;
        var name = FirstAppBox.Text.Trim();
        if (name.Length == 0) return;
        _cfg.DesktopAudioDevice = name.Equals("VRChat", StringComparison.OrdinalIgnoreCase)
            ? "" : Loopback.ProcessPrefix + name;
        RefreshDesktopAudio();
    }

    private async void SecondAppPickButton_Click(object sender, RoutedEventArgs e) =>
        await PickAppAsync(app => { SecondAppBox.Text = app; CommitSecondApp(); });

    private SolidColorBrush SecondSourceBrush() =>
        new(ParseHexColor(_cfg.SecondSourceColor));
    // Bound Foreground must never be null (renders transparent);
    // first/mic entries use the theme's primary text brush.
    private Brush DefaultTextBrush() =>
        Application.Current.Resources.TryGetValue("TextFillColorPrimaryBrush", out var brush)
            && brush is Brush themeBrush
            ? themeBrush
            : new SolidColorBrush(ActualTheme == ElementTheme.Dark
                ? Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)
                : Windows.UI.Color.FromArgb(0xFF, 0x00, 0x00, 0x00));
    private static Windows.UI.Color ParseHexColor(string s)
    {
        s = s.Trim().TrimStart('#');
        return s.Length == 6 && uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var v)
            ? Windows.UI.Color.FromArgb(0xFF, (byte)(v >> 16), (byte)(v >> 8), (byte)v)
            : Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xA7, 0x26);
    }
    private void UpdateSecondSourceColorPreview() =>
        SecondSourceColorPreview.Background = SecondSourceBrush();
    private void CommitSecondSourceColor()
    {
        if (_loading) return;
        var s = SecondSourceColorBox.Text.Trim();
        if (!s.StartsWith('#')) s = "#" + s;
        _cfg.SecondSourceColor = s.ToUpperInvariant();
        SecondSourceColorBox.Text = _cfg.SecondSourceColor;
        UpdateSecondSourceColorPreview();
        RepopulateFeed();
    }

    private void CommitSecondApp()
    {
        if (_loading) return;
        var name = SecondAppBox.Text.Trim();
        _cfg.SecondDesktopAudioDevice = name.Length == 0
            ? "" : Loopback.ProcessPrefix + name;
        UpdateSecondIncomingUi();
    }

    // Second incoming on: mic toggle disabled and shown off.
    // MicTranslation config untouched, restored when second turns off.
    private void UpdateSecondIncomingUi()
    {
        var secondOn = _cfg.SecondIncomingEnabled
            && _cfg.SecondDesktopAudioDevice.Length > 0;
        TranslateMySpeechBox.IsEnabled = !secondOn;
        var wasLoading = _loading;
        _loading = true;
        TranslateMySpeechBox.IsOn = _cfg.MicTranslation && !secondOn;
        _loading = wasLoading;
    }

    private async Task PickAppAsync(Action<string> onPick)
    {
        var apps = System.Diagnostics.Process.GetProcesses()
            .Where(p => p.MainWindowHandle != IntPtr.Zero)
            .Select(p => p.ProcessName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var list = new ListView { ItemsSource = apps, SelectionMode = ListViewSelectionMode.Single, MaxHeight = 360 };
        var dialog = new ContentDialog
        {
            Title = T("Custom app..."),
            Content = list,
            PrimaryButtonText = T("Select"),
            CloseButtonText = T("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = this.XamlRoot,
        };
        list.DoubleTapped += (_, _) => dialog.Hide();
        if (await dialog.ShowAsync() == ContentDialogResult.Primary
            && list.SelectedItem is string app)
            onPick(app);
    }

    private void CommitCustomApp()
    {
        if (!_loading && DesktopAudioCombo.SelectedItem as string == _customAppItem)
            _cfg.DesktopAudioDevice = Loopback.ProcessPrefix + CustomAppBox.Text.Trim();
    }

    private void RefreshDesktopAudio()
    {
        _loading = true;
        try
        {
            _vrchatOnlyItem = T("VRChat Only");
            _discordOnlyItem = T("Discord Only");
            _customAppItem = T("Custom app...");
            var defaultOutputName = _engine.GetDefaultOutputDeviceName();
            _defaultOutputItem = $"{T("Default Output")} ({defaultOutputName})";
            var items = new List<string>
                { _vrchatOnlyItem, _discordOnlyItem, _customAppItem, _defaultOutputItem };
            items.AddRange(_engine.GetPlaybackDevices()
                .Where(n => n != defaultOutputName));
            DesktopAudioCombo.ItemsSource = items;
            var cfg = _cfg.DesktopAudioDevice;
            int idx;
            if (cfg.Length == 0) idx = 0;
            else if (cfg == Loopback.ProcessPrefix + "Discord") idx = 1;
            else if (cfg.StartsWith(Loopback.ProcessPrefix))
            {
                idx = 2;
                CustomAppBox.Text = cfg[Loopback.ProcessPrefix.Length..];
            }
            else if (cfg == Loopback.DefaultOutputSentinel) idx = 3;
            else idx = DesktopAudioCombo.Items.IndexOf(cfg);
            DesktopAudioCombo.SelectedIndex = idx >= 0 ? idx : 0;
            FirstAppBox.Text = cfg.StartsWith(Loopback.ProcessPrefix)
                ? cfg[Loopback.ProcessPrefix.Length..]
                : cfg.Length == 0 ? "VRChat" : "";
            CustomAppBox.Visibility = idx == 2
                ? Visibility.Visible : Visibility.Collapsed;
        }
        finally { _loading = false; }
    }

    private void ApplyLogFont()
    {
        // FORK: feed font size on ListView; template TextBlocks
        // inherit it, except timestamp header (own smaller size).
        FeedList.FontSize = LogFont();
        var transcriptionSize = TranscriptionFontSize();
        foreach (var item in _feedItems)
        {
            item.MainFontSize = LogFont();
            item.TranscriptionFontSize = transcriptionSize;
        }
    }

    private double LogFont() => Math.Clamp(_cfg.LogFontSize, 8, 24);

    // FORK: the original text is the secondary line, sized as a
    // configurable percent of the log font (default 65%).
    private double TranscriptionFontSize() =>
        Math.Round(LogFont() * Math.Clamp(_cfg.LogSubtextPercent, 30, 100) / 100.0, 1);

    // FORK: chronological feed, newest at bottom. ListView
    // ItemsStackPanel KeepLastItemInView + VerticalAlignment Bottom
    // (XAML) anchors; manual pin/stick and ScrollViewer anchor ratio
    // both lost follow. Do not re-add.
    private void RepopulateFeed()
    {
        _feedItems.Clear();
        _liveMicItem = _liveDesktopItem = _liveSecondDesktopItem = null;
        foreach (var e in _engine.Feed.GetSnapshot().TakeLast(LogCap()))
            _feedItems.Add(ToView(e));
        if (_feedItems.Count > 0)
            DispatcherQueue.TryEnqueue(() =>
                FeedList.ScrollIntoView(_feedItems[^1]));
    }

    // FORK: the log cap is a setting (Max log entries); the engine feed
    // and this view both follow it.
    private int LogCap() => Math.Clamp(_cfg.LogMaxEntries, 10, 1000);

    private void TrimFeedItems()
    {
        // Chronological: oldest at front. Never trim live items (they
        // sit at the end, excess comes off the front).
        var excess = _feedItems.Count - LogCap();
        for (var i = 0; i < excess; i++) _feedItems.RemoveAt(0);
    }

    private FeedItemView ToView(FeedEntry e, bool live = false)
    {
        var hasTranslation = e.Translation.Length > 0;
        // Live translation mode: transcription stays subtext even
        // before interim translation arrives, main line reserved.
        var showSubtext = e.Original.Length > 0 && e.Source.Length == 0
            && (hasTranslation || (live && !_cfg.SpeechToTextOnly));
        // FORK: timestamp inline with subtext (or main text when no
        // subtext); direction by accent color only, no header line.
        var stamp = $"[{e.Timestamp:HH:mm:ss}] " + (e.Source.Length > 0 ? $"[{e.Source}] " : "");
        var liveSuffix = live ? " …" : "";
        return new FeedItemView
        {
            Entry = e,
            Transcription = showSubtext
                ? stamp + FeedEntry.Bidi(e.Original) + liveSuffix
                : FeedEntry.Bidi(e.Original),
            MainText = showSubtext
                ? (hasTranslation ? FeedEntry.Bidi(e.Translation) : "…")
                : stamp + FeedEntry.Bidi(e.Original) + liveSuffix,
            Accent = e.Source.Length > 0 ? SecondSourceBrush() : e.FromDesktop ? IncomingAccent : OwnAccent,
            TextBrush = e.Source.Length > 0 ? SecondSourceBrush() : DefaultTextBrush(),
            TranscriptionVisibility = showSubtext
                ? Visibility.Visible : Visibility.Collapsed,
            IsLive = live,
            MainFontSize = LogFont(),
            TranscriptionFontSize = TranscriptionFontSize(),
            SelectionMode = _selectionMode,
        };
    }

    private void AddFeedEntry(FeedEntry entry)
    {
        _feedItems.Add(ToView(entry));
        TrimFeedItems();
    }

    // FORK: live (interim) transcription — one provisional entry per
    // side, dimmed with a trailing "…" while the utterance is in
    // progress; its final clears it and lands as a normal entry.
    private void UpdateLiveFeedItem(AppEngine.LiveFeedUpdate update)
    {
        var slot = update.SecondDesktop ? _liveSecondDesktopItem
            : update.FromDesktop ? _liveDesktopItem : _liveMicItem;
        if (update.Entry == null)
        {
            if (slot != null) _feedItems.Remove(slot);
            slot = null;
        }
        else
        {
            var view = ToView(update.Entry, live: true);
            if (slot == null)
            {
                _feedItems.Add(view);
                TrimFeedItems();
                slot = view;
            }
            else if (_feedItems.Contains(slot))
            {
                // Mutate in place: replacing the item recreates the
                // ListView container every interim, flickering text.
                slot.Entry = view.Entry;
                slot.Transcription = view.Transcription;
                slot.MainText = view.MainText;
                slot.TranscriptionVisibility = view.TranscriptionVisibility;
            }
            else
            {
                _feedItems.Add(view);
                slot = view;
            }
            }
        if (update.SecondDesktop) _liveSecondDesktopItem = slot;
        else if (update.FromDesktop) _liveDesktopItem = slot;
        else _liveMicItem = slot;
    }

    private void WireEngine()
    {
        // FORK: window first — the engine initializes on a background
        // thread after launch. Start stays disabled (status: Starting…)
        // until it is ready; an init failure leaves Start disabled and
        // puts the error in the status line instead of dying pre-window.
        StartStopButton.IsEnabled = _engine.IsInitialized;
        RefreshStartStopButton();
        if (!_engine.IsInitialized)
        {
            _lastStatus = "Starting…";
            SetStatusIndicator(_lastStatus);
        }
        _engine.Initialized += () => DispatcherQueue.TryEnqueue(() =>
        {
            StartStopButton.IsEnabled = true;
            RefreshStartStopButton();
            if (_lastStatus == "Starting…")
            {
                _lastStatus = "Stopped";
                SetStatusIndicator(_lastStatus);
            }
        });
        _engine.InitializationFailed += msg => DispatcherQueue.TryEnqueue(() =>
        {
            _lastStatus = msg;
            SetStatusIndicator(msg);
        });
        _engine.StatusChanged += msg => DispatcherQueue.TryEnqueue(() =>
        {
            _lastStatus = msg;
            SetStatusIndicator(msg);
            if (!_startStopBusy && _engine.IsInitialized)
                RefreshStartStopButton();
        });
        BergamotTranslator.StatusChanged += msg => DispatcherQueue.TryEnqueue(() =>
        {
            _lastStatus = msg;
            SetStatusIndicator(msg);
            RefreshTranslatorItems();
            RefreshAddonUi();
        });
        // FORK: show a mute state pulled at startup even if it arrived
        // before this page wired up (the gate in AppEngine already has it).
        MutedText.Text = _engine.IsMuted ? T("MUTED") : "";
        _engine.MuteChanged += muted => DispatcherQueue.TryEnqueue(() =>
            MutedText.Text = muted ? T("MUTED") : "");
        _engine.Feed.EntryAdded += entry => DispatcherQueue.TryEnqueue(() => AddFeedEntry(entry));
        _engine.LiveFeedUpdated += update => DispatcherQueue.TryEnqueue(() => UpdateLiveFeedItem(update));

        _updater.StatusChanged += msg => DispatcherQueue.TryEnqueue(() =>
            ShowUpdateStatus(msg));
        _updater.UpdateReady += () => DispatcherQueue.TryEnqueue(() =>
        {
            _updateDownloaded = true;
            UpdateButtonIcon.Glyph = "\uE896";
            ToolTipService.SetToolTip(UpdateButton, T("Restart to update"));
            UpdateButton.Visibility = Visibility.Visible;
            if (Updater.IsDevBuild) _updater.ApplyAndRestart();
        });
        _updater.UpdateAvailable += () => DispatcherQueue.TryEnqueue(() =>
        {
            _updateDownloaded = false;
            UpdateButtonIcon.Glyph = "\uE896";
            ToolTipService.SetToolTip(UpdateButton, T("Download update"));
            UpdateButton.Visibility = Visibility.Visible;
            ShowUpdateStatus("Update available");
        });
        // FORK: startup behavior per Auto-update setting; the manual
        // button always checks and downloads. Startup + Shutdown also
        // checks on close when no update is already queued.
        if (Updater.IsDevBuild)
        {
            UpdateButtonIcon.Glyph = "\uE72C";
            ToolTipService.SetToolTip(UpdateButton, T("Check for updates"));
            UpdateButton.Visibility = Visibility.Visible;
        }
        if (_cfg.AutoUpdateMode != 0)
            _ = Task.Run(() => _updater.CheckAsync(download: _cfg.AutoUpdateMode >= 2));
        App.ShouldShutdownUpdateCheck = () =>
            _cfg.AutoUpdateMode == 3 && !_updateDownloaded;
        App.ShutdownUpdateCheck = async () => await _updater.CheckAsync();
        if (Updater.IsDevBuild)
        {
            if (_cfg.DevOverlaySeed)
            {
                _engine.Feed.Add(true, "Dev build overlay test seed.", "Dev build overlay test seed.");
                // Dev feed-scroll test: continuous numbered entries.
                var n = 0;
                // Field, not local: local timer gets GC'd, entries stop.
                _devFeedTimer = DispatcherQueue.CreateTimer();
                _devFeedTimer.Interval = TimeSpan.FromSeconds(2);
                _devFeedTimer.Tick += (_, _) =>
                {
                    n++;
                    var text = $"[{n}] " + DevTestText(n);
                    _engine.Feed.Add(true, text, text);
                };
                _devFeedTimer.Start();
            }
            if (_engine.IsInitialized)
                _ = Task.Run(() => { try { _engine.Start(); } catch { } });
            else
                _engine.Initialized += () => _ = Task.Run(() => { try { _engine.Start(); } catch { } });
        }
    }

    // Dev-only: predictable waves — 6 short entries, then 6 long,
    // repeat — so overlay width shrink/grow is easy to watch.
    // Sequential pool picks, no randomness.
    private static string DevTestText(int n)
    {
        string[] shorts =
        [
            "Okay.", "Yeah.", "Hmm.", "Got it.", "No way.", "Oh nice.",
            "Sounds good.", "Wait, really?", "Let me check.", "Makes sense.",
            "True.", "Exactly.",
        ];
        string[] longs =
        [
            "I was not expecting the overlay to resize like that, but it actually makes the text much easier to follow.",
            "If the text wraps onto a second line, the panel should grow taller instead of clipping anything at the edges.",
            "Sometimes a short reply says everything, and sometimes you need a whole paragraph to explain why the first attempt failed and what changed afterward.",
            "The meeting moved to Thursday, so we have two extra days to finish the prototype and test it properly before anyone else sees it.",
            "Honestly the hardest part was figuring out which setting controlled the dimming, because the slider was not changing anything I could see.",
            "The quick brown fox jumps over the lazy dog near the riverbank while the sun goes down behind the hills.",
        ];
        var wave = (n - 1) / 6 % 2; // 0 = short wave, 1 = long wave
        var pool = wave == 0 ? shorts : longs;
        return pool[(n - 1) % pool.Length];
    }

    // FORK: Start/Stop block (recognizer connect, capture activation,
    // overlay kill wait) — run off the UI thread with the button
    // disabled and relabeled Starting…/Stopping…, so a second click
    // can't queue behind the freeze and immediately undo the first.
    private async void StartStopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_startStopBusy) return;
        _startStopBusy = true;
        var starting = !_engine.IsRunning;
        _startStopBusyLabel = starting ? "Starting…" : "Stopping…";
        StartStopButton.IsEnabled = false;
        RefreshStartStopButton();
        SetStatusIndicator(_startStopBusyLabel);
        try
        {
            await Task.Run(() => { if (starting) _engine.Start(); else _engine.Stop(); });
        }
        finally
        {
            _startStopBusy = false;
            StartStopButton.IsEnabled = true;
            RefreshStartStopButton();
            SetStatusIndicator(_engine.IsRunning ? "Running" : "Stopped");
        }
    }

    // FORK: reset every setting to defaults behind a confirm dialog.
    // API keys are kept. UI reloads from the reset config; the engine
    // restarts via the usual config-update path.
    private async void ResetSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ContentDialog
        {
            Title = T("Reset to default settings"),
            Content = T("Reset all settings to defaults? API keys are kept. This cannot be undone."),
            PrimaryButtonText = T("Reset"),
            CloseButtonText = T("Cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        AppConfig.ResetToDefaults();
        _uiLang = UiLanguage.Resolve(_cfg.UiLanguage);
        ApplyUiScale();
        ApplyUiLanguage();
        LoadFromConfig();
        ApplyLogFont();
        RepopulateFeed();
    }

    // FORK: SenseVoice appears in the recognizer dropdown only while
    // its addon pack is installed. Rebuilt on install/remove; selection
    // follows the config code, falling back to Bing when absent.
    private void RefreshRecognizerItems()
    {
        var items = new List<LangOption>
            { new("0", "Bing (default)"), new("1", "Groq"), new("2", "Gemini") };
        if (AddonPacks.SenseVoice.IsInstalled)
            items.Add(new("3", "SenseVoice (local)"));
        var wasLoading = _loading;
        _loading = true;
        try
        {
            RecognizerCombo.ItemsSource = items;
            SelectByCode(RecognizerCombo, _cfg.Recognizer.ToString());
        }
        finally { _loading = wasLoading; }
        UpdateSenseVoiceNote();
    }

    // FORK: Bergamot appears in the translator dropdowns only while its
    // engine addon is downloaded, same as SenseVoice in the recognizer
    // dropdown. Rebuilt on download/remove; selection follows the config
    // code, falling back to Google/Off when absent. (Gemini translator
    // is a stub, so it is not offered at all.)
    private void RefreshTranslatorItems()
    {
        var finals = new List<LangOption> { new("0", "Google"), new("1", "Groq") };
        var interims = new List<LangOption>
            { new("0", T("Off")), new("1", "Cloudflare AI (m2m100)") };
        if (BergamotTranslator.EngineInstalled)
        {
            finals.Add(new("2", "Bergamot (local)"));
            interims.Add(new("2", "Bergamot (local)"));
        }
        var wasLoading = _loading;
        _loading = true;
        try
        {
            TranslatorCombo.ItemsSource = finals;
            SelectByCode(TranslatorCombo, _cfg.Translator.ToString());
            InterimTranslatorCombo.ItemsSource = interims;
            SelectByCode(InterimTranslatorCombo, _cfg.InterimTranslator.ToString());
        }
        finally { _loading = wasLoading; }
    }

    private bool _addonBusy;

    private void RefreshAddonUi()
    {
        RefreshBergamotAddonUi();
        if (_addonBusy) return;
        var pack = AddonPacks.SenseVoice;
        SenseVoiceAddonProgress.Visibility = Visibility.Collapsed;
        SenseVoiceAddonButton.IsEnabled = true;
        if (pack.IsInstalled)
        {
            SenseVoiceAddonStatus.Text = T("Installed");
            SenseVoiceAddonButton.Content = T("Remove");
        }
        else
        {
            SenseVoiceAddonStatus.Text =
                $"{T("Not installed")} · {pack.TotalDownloadBytes / 1_000_000} MB {T("download")}";
            SenseVoiceAddonButton.Content = T("Download");
        }
    }

    // FORK: Bergamot pairs download on first use (only the pairs the
    // configured languages need), so this row only reports what is on
    // disk and offers Remove; there is no Download button.
    private void RefreshBergamotAddonUi()
    {
        BergamotDownloadButton.Visibility =
            BergamotTranslator.IsSupported(_cfg.SourceLanguage, _cfg.TargetLanguage)
            && (!BergamotTranslator.EngineInstalled
                || !BergamotTranslator.IsPairDownloaded(_cfg.SourceLanguage, _cfg.TargetLanguage))
                ? Visibility.Visible : Visibility.Collapsed;
        var pairs = BergamotTranslator.InstalledPairs();
        if (pairs.Count == 0)
        {
            BergamotAddonStatus.Text = T("Not installed");
            BergamotAddonButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            BergamotAddonStatus.Text =
                $"{T("Installed")}: {string.Join(", ", pairs)} · {BergamotTranslator.InstalledBytes() / 1_000_000} MB";
            BergamotAddonButton.Content = T("Remove");
            BergamotAddonButton.Visibility = Visibility.Visible;
        }
    }

    private void BergamotAddonButton_Click(object sender, RoutedEventArgs e)
    {
        BergamotTranslator.RemoveAll();
        if (_cfg.Translator == 2) _cfg.Translator = 0;
        if (_cfg.InterimTranslator == 2) _cfg.InterimTranslator = 0;
        RefreshTranslatorItems();
        RefreshBergamotAddonUi();
        UpdateEngineKeyWarnings();
    }

    private async void BergamotDownloadButton_Click(object sender, RoutedEventArgs e)
    {
        BergamotDownloadButton.IsEnabled = false;
        try
        {
            await BergamotTranslator.DownloadPairAsync(_cfg.SourceLanguage, _cfg.TargetLanguage);
        }
        finally
        {
            BergamotDownloadButton.IsEnabled = true;
            RefreshTranslatorItems();
            RefreshBergamotAddonUi();
            UpdateEngineKeyWarnings();
        }
    }

    private async void SenseVoiceAddonButton_Click(object sender, RoutedEventArgs e)
    {
        var pack = AddonPacks.SenseVoice;
        if (_addonBusy) return;
        if (pack.IsInstalled)
        {
            pack.Remove();
            if (_cfg.Recognizer == 3) _cfg.Recognizer = 0;
            RefreshRecognizerItems();
            RefreshAddonUi();
            return;
        }

        _addonBusy = true;
        SenseVoiceAddonButton.IsEnabled = false;
        SenseVoiceAddonProgress.Visibility = Visibility.Visible;
        SenseVoiceAddonProgress.Value = 0;
        SenseVoiceAddonStatus.Text = T("Downloading…");
        try
        {
            var progress = new Progress<double>(p =>
            {
                SenseVoiceAddonProgress.Value = p;
                SenseVoiceAddonStatus.Text = $"{T("Downloading…")} {p:P0}";
            });
            await pack.InstallAsync(progress);
            RefreshRecognizerItems();
        }
        catch (Exception ex)
        {
            SenseVoiceAddonStatus.Text = $"{T("Download failed")}: {ex.Message}";
        }
        finally
        {
            _addonBusy = false;
            if (pack.IsInstalled) RefreshAddonUi();
            else
            {
                SenseVoiceAddonProgress.Visibility = Visibility.Collapsed;
                SenseVoiceAddonButton.IsEnabled = true;
            }
        }
    }

    private void ClearFeedButton_Click(object sender, RoutedEventArgs e)
    {
        SetSelectionMode(false);
        _engine.Feed.Clear();
        _feedItems.Clear();
    }

    private async void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        // FORK: Notify mode shows this button before anything is
        // downloaded; first click downloads, then it becomes
        // Restart to update via the UpdateReady event.
        if (_updateDownloaded)
        {
            (Application.Current as App)?.SaveWindowState();
            _updater.ApplyAndRestart();
            return;
        }
        UpdateButton.IsEnabled = false;
        ShowUpdateStatus("Checking for updates...");
        var result = await _updater.CheckAsync();
        UpdateButton.IsEnabled = true;
        if (result == Updater.UpdateCheckResult.UpToDate)
            ShowUpdateStatus("You're up to date");
        else if (result == Updater.UpdateCheckResult.Failed)
            ShowUpdateStatus("Update check failed");
    }

    // FORK: manual update check — the startup check stays silent when up
    // to date, but a button press wants an answer. The button lives in
    // Settings but the status text lives on Main, so switch to Main first
    // — the result is visible where the status is, and the check's
    // progress ("Downloading update...") shows live. Disabled while the
    // check runs; an update found shows the "Restart to update" button
    // and the "Update downloaded" status via the updater's events, so
    // only the other two outcomes need a status line here.
    // FORK: update status has its own line under the engine status,
    // so download progress never interrupts other status updates.
    private void ShowUpdateStatus(string msg)
    {
        _lastUpdateStatus = msg;
        UpdateStatusText.Text = TranslateStatus(msg);
        UpdateStatusText.TextDecorations = msg == "Update available"
            ? Windows.UI.Text.TextDecorations.Underline
            : Windows.UI.Text.TextDecorations.None;
        UpdateStatusText.Visibility = Visibility.Visible;
    }

    private void UpdateStatusText_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        if (_lastUpdateStatus != "Update available") return;
        ViewPivot.SelectedItem = SettingsPivotItem;
        MaintenanceExpander.IsExpanded = true;
        CheckUpdatesButton.StartBringIntoView();
        CheckUpdatesButton.Focus(FocusState.Programmatic);
    }

    private async void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        ViewPivot.SelectedItem = MainPivotItem;
        CheckUpdatesButton.IsEnabled = false;
        // FORK: show progress immediately — the version check takes a
        // while, and without this the status sits on "Stopped" until the
        // result lands.
        ShowUpdateStatus("Checking for updates...");
        var result = await _updater.CheckAsync();
        CheckUpdatesButton.IsEnabled = true;
        if (result == Updater.UpdateCheckResult.UpToDate)
            ShowUpdateStatus("You're up to date");
        else if (result == Updater.UpdateCheckResult.Failed)
            ShowUpdateStatus("Update check failed");
    }

    private void SendButton_Click(object sender, RoutedEventArgs e) => SendManualText();

    // FORK: feed copy. "Copy all" copies the whole feed with the saved
    // options; the feed shows newest first, the copy is oldest first by
    // default (top to bottom). Live interim entries are not in the engine
    // feed, so they never land in a copy.
    private void CopyAllMenuItem_Click(object sender, RoutedEventArgs e) => CopyFeedToClipboard();

    private void CopyFeedToClipboard()
        => SetClipboardText(BuildCopyText(_engine.Feed.GetSnapshot().TakeLast(LogCap())));

    private static void SetClipboardText(string text)
    {
        if (text.Length == 0) return;
        var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        package.SetText(text);
        Clipboard.SetContent(package);
    }

    // FORK: message selection ("Select messages"). The bar's Copy copies
    // the checked entries (live interims excluded) with the saved options,
    // then leaves selection mode.
    private void SelectMessagesMenuItem_Click(object sender, RoutedEventArgs e) => SetSelectionMode(true);

    private void SetSelectionMode(bool on)
    {
        _selectionMode = on;
        _selectionAnchor = null;
        foreach (var item in _feedItems)
        {
            item.SelectionMode = on;
            item.IsSelected = false;
        }
        SelectionBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    // FORK: shift-click range select, Gmail style. A plain click sets the
    // anchor; a shift-click applies the clicked box's new state to every
    // message between the anchor and the clicked one. The anchor stays put
    // on shift-click, so the range can be adjusted. Live interims are
    // skipped (they have no checkbox and are never copied).
    private void FeedCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.DataContext is not FeedItemView item) return;
        var index = _feedItems.IndexOf(item);
        if (index < 0) return;
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(CoreVirtualKeyStates.Down);
        var anchorIndex = _selectionAnchor != null ? _feedItems.IndexOf(_selectionAnchor) : -1;
        if (shift && anchorIndex >= 0 && anchorIndex != index)
        {
            var state = item.IsSelected;
            var lo = Math.Min(anchorIndex, index);
            var hi = Math.Max(anchorIndex, index);
            for (var i = lo; i <= hi; i++)
                if (!_feedItems[i].IsLive) _feedItems[i].IsSelected = state;
        }
        else
        {
            _selectionAnchor = item;
        }
    }

    private void CopySelectedButton_Click(object sender, RoutedEventArgs e)
    {
        CopySelectedToClipboard();
        SetSelectionMode(false);
    }

    private void CopySelectedToClipboard()
    {
        var selected = _feedItems.Where(i => i.IsSelected && !i.IsLive).Select(i => i.Entry).Reverse();
        SetClipboardText(BuildCopyText(selected));
    }

    private void CancelSelectionButton_Click(object sender, RoutedEventArgs e) => SetSelectionMode(false);

    private async void AdvancedCopySelectedButton_Click(object sender, RoutedEventArgs e) => await ShowAdvancedCopyDialog(selectedOnly: true);

    // `chronological` is oldest first; the order option flips it.
    private string BuildCopyText(IEnumerable<FeedEntry> chronological)
    {
        var entries = _cfg.CopyNewestFirst ? chronological.Reverse() : chronological;
        var blocks = new List<string>();
        foreach (var e in entries)
        {
            var lines = new List<string>();
            var headerParts = new List<string>();
            if (_cfg.CopyIncludeTimestamps) headerParts.Add($"[{e.Timestamp:HH:mm:ss}]");
            if (_cfg.CopyIncludeSpeaker) headerParts.Add(e.FromDesktop ? T("FeedIncoming") : T("FeedYou"));
            if (headerParts.Count > 0) lines.Add(string.Join(" ", headerParts));
            var hasTranslation = e.Translation.Length > 0;
            if (_cfg.CopyIncludeTranscription && hasTranslation && e.Original.Length > 0)
                lines.Add(FeedEntry.Bidi(e.Original));
            if (_cfg.CopyIncludeTranslation)
                lines.Add(FeedEntry.Bidi(hasTranslation ? e.Translation : e.Original));
            if (lines.Count > 0) blocks.Add(string.Join("\n", lines));
        }
        return string.Join("\n\n", blocks);
    }

    // FORK: "Advanced copy" edits the copy options, saves them for "Copy
    // all", and copies with them — all entries, or just the checked ones
    // when called from the selection bar.
    private async void AdvancedCopyMenuItem_Click(object sender, RoutedEventArgs e) => await ShowAdvancedCopyDialog(selectedOnly: false);

    private async Task ShowAdvancedCopyDialog(bool selectedOnly)
    {
        var timestampsBox = new CheckBox { Content = T("Include timestamps"), IsChecked = _cfg.CopyIncludeTimestamps };
        var speakerBox = new CheckBox { Content = T("Include speaker"), IsChecked = _cfg.CopyIncludeSpeaker };
        var transcriptionBox = new CheckBox { Content = T("Include original transcription"), IsChecked = _cfg.CopyIncludeTranscription };
        var translationBox = new CheckBox { Content = T("Include translation"), IsChecked = _cfg.CopyIncludeTranslation };
        var oldestRadio = new RadioButton { Content = T("Oldest first"), IsChecked = !_cfg.CopyNewestFirst, GroupName = "CopyOrder" };
        var newestRadio = new RadioButton { Content = T("Newest first"), IsChecked = _cfg.CopyNewestFirst, GroupName = "CopyOrder" };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(timestampsBox);
        panel.Children.Add(speakerBox);
        panel.Children.Add(transcriptionBox);
        panel.Children.Add(translationBox);
        panel.Children.Add(oldestRadio);
        panel.Children.Add(newestRadio);
        var dialog = new ContentDialog
        {
            Title = T("Advanced copy"),
            Content = panel,
            PrimaryButtonText = T("Copy"),
            CloseButtonText = T("Cancel"),
            XamlRoot = this.XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        _cfg.CopyIncludeTimestamps = timestampsBox.IsChecked == true;
        _cfg.CopyIncludeSpeaker = speakerBox.IsChecked == true;
        _cfg.CopyIncludeTranscription = transcriptionBox.IsChecked == true;
        _cfg.CopyIncludeTranslation = translationBox.IsChecked == true;
        _cfg.CopyNewestFirst = newestRadio.IsChecked == true;
        if (selectedOnly)
        {
            CopySelectedToClipboard();
            SetSelectionMode(false);
        }
        else
        {
            CopyFeedToClipboard();
        }
    }

    private void QuickButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton b && b.Tag is string code)
        {
            SelectByCode(TargetCombo, code);
            RefreshTargetQuickButtons();
        }
    }

    // Scrolling a pane must never change a dropdown the cursor happens
    // to pass over — the wheel only counts for the dropdown while its
    // list is open. Closed, forward the wheel to the containing
    // ScrollViewer so the pane still scrolls. (Touch scrolling was
    // flipping languages/recognizers; Handled alone blocked scrolling.)
    private void ComboBox_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not ComboBox cb || cb.IsDropDownOpen) return;
        e.Handled = true;
        var properties = e.GetCurrentPoint(cb).Properties;
        if (properties.IsHorizontalMouseWheel || properties.MouseWheelDelta == 0) return;
        for (DependencyObject? el = VisualTreeHelper.GetParent(cb); el != null;
             el = VisualTreeHelper.GetParent(el))
        {
            if (el is ScrollViewer pane)
            {
                pane.ChangeView(null, pane.VerticalOffset - properties.MouseWheelDelta, null, true);
                break;
            }
        }
    }

    private void ManualBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            SendManualText();
            return;
        }
        // FORK: typing indicator fires on character keystrokes only.
        if (IsTypingKey(e)) OnManualBoxTyped();
    }

    // FORK: TextChanged only clears when the box becomes empty
    // (backspace / cut / Clear). Backspace, Delete, arrows, Enter
    // and other non-character keys never send the indicator.
    private void ManualBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ManualBox.Text.Length == 0 && !_clearingManualBoxForSend) StopTypingIndicator();
        // FORK: queue the interim preview (empty text sends nothing;
        // the final send replaces the preview in the chatbox).
        _pendingTypingPreview = ManualBox.Text.Trim();
        if (_pendingTypingPreview.Length == 0) _sentTypingPreview = "";
    }

    private void SendManualText()
    {
        var text = ManualBox.Text.Trim();
        if (text.Length == 0)
        {
            StopTypingIndicator();
            _pendingTypingPreview = "";
            _sentTypingPreview = "";
            if (ManualBox.Text.Length > 0)
            {
                _clearingManualBoxForSend = true;
                ManualBox.Text = "";
                _clearingManualBoxForSend = false;
            }
            _engine.ClearChatbox();
            ManualBox.Focus(FocusState.Programmatic);
            return;
        }
        // Keep typing enabled while translation is in flight. The manual
        // chatbox path sends False immediately before its message.
        _manualSendPending = _cfg.SendToChatbox;
        if (_manualSendPending) ManualBox.IsEnabled = false;
        else StopTypingIndicator();
        if (!_engine.ManualTranslate(text))
        {
            _manualSendPending = false;
            ManualBox.IsEnabled = true;
            ManualBox.Focus(FocusState.Programmatic);
            StopTypingIndicator();
            return;
        }
        _clearingManualBoxForSend = true;
        ManualBox.Text = "";
        _clearingManualBoxForSend = false;
        ManualBox.Focus(FocusState.Programmatic);
    }

    private void OnManualSendCompleted()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _manualSendPending = false;
            _manualTypingOn = false;
            ManualBox.IsEnabled = true;
            // FORK: disabling the box during the send dropped focus;
            // take it back so the next message types straight in.
            ManualBox.Focus(FocusState.Programmatic);
        });
    }

    // FORK: typing indicator while composing in the Send box. True on
    // character keystrokes only (see IsTypingKey); the idle check clears
    // it 5s after the last keystroke, so VRChat never shows a stuck
    // indicator. Works without Start (plain OSC).
    // True goes out only on the false-to-true transition (once when
    // typing starts), not on every keystroke: one True per keystroke is
    // a burst of ~50 packets for a long message, and VRChat's OSC rate
    // limit can drop the False that follows it, leaving the indicator
    // stuck. The indicator is already on once True has gone out, so
    // repeats add nothing. (Dec 4 log: both stuck sends had ~50 True
    // packets, translation ~0.3s, message landed with the clear.)
    private void OnManualBoxTyped()
    {
        if (!_manualTypingOn)
        {
            _engine.SetTyping(true);
        }
        _manualTypingOn = true;
        _lastManualKeystroke = DateTime.UtcNow;
    }

    private static bool IsTypingKey(KeyRoutedEventArgs e)
    {
        // FORK: only keys that insert a character count as typing. Backspace,
        // Delete, arrows, Enter, Tab, function keys and the like never send
        // the indicator. Ctrl+V pastes text in, so it counts.
        if (IsKeyDown(VirtualKey.Menu)) return false;
        if (IsKeyDown(VirtualKey.Control)) return e.Key == VirtualKey.V;
        var k = e.Key;
        if (k is >= VirtualKey.A and <= VirtualKey.Z) return true;
        if (k is >= VirtualKey.Number0 and <= VirtualKey.Number9) return true;
        if (k is >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9) return true;
        return k is VirtualKey.Space or VirtualKey.Multiply or VirtualKey.Add
            or VirtualKey.Subtract or VirtualKey.Decimal or VirtualKey.Divide
            || IsOemKey(k);
    }

    // FORK: Uno's VirtualKey enum has no OEM (punctuation) members, so
    // match them by Win32 VK code — the same values as WinForms Keys.Oem1
    // (0xBA), Oem2 (0xBF), Oem3 (0xC0), Oem4 (0xDB), Oem5 (0xDC),
    // Oem6 (0xDD), Oem7 (0xDE), Oem8 (0xDF), Oem102 (0xE2).
    private static bool IsOemKey(VirtualKey k)
    {
        var v = (int)k;
        return v is 0xBA or 0xBF or 0xC0 or 0xDB or 0xDC or 0xDD or 0xDE or 0xDF or 0xE2;
    }

    // FORK: modifier state from the current thread; false on any failure
    // (the indicator just doesn't fire — never crash the keystroke).
    private static bool IsKeyDown(VirtualKey key)
    {
        try
        {
            var state = InputKeyboardSource.GetKeyStateForCurrentThread(key);
            return (state & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
        }
        catch { return false; }
    }

    // FORK: idle check for the typed indicator, on the thread-pool timer.
    // A pending send holds typing until its translated message is emitted.
    private void CheckManualTypingClear()
    {
        // FORK: flush the interim typed-text preview at most twice a
        // second, latest text only. Skipped while a send is in flight
        // so a preview never lands after the final message.
        if (!_manualSendPending && _pendingTypingPreview.Length > 0
            && _pendingTypingPreview != _sentTypingPreview)
        {
            _sentTypingPreview = _pendingTypingPreview;
            _engine.SendTypingPreview(_sentTypingPreview);
        }
        if (_manualSendPending) return;
        var now = DateTime.UtcNow;
        if (_manualTypingOn && now - _lastManualKeystroke > TimeSpan.FromSeconds(5))
        {
            ClearManualTyping();
        }
    }

    // FORK: one clear of the typed indicator. Called from the idle check
    // and when the box empties; sends clear alongside their chatbox message.
    private void ClearManualTyping()
    {
        _manualTypingOn = false;
        _engine.SetTyping(false);
    }

    private void StopTypingIndicator() => ClearManualTyping();
}
