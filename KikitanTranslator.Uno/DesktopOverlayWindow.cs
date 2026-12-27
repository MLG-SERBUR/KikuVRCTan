using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using KikitanTranslator.Utility;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;

namespace KikitanTranslator.Uno;

// Desktop overlay hosted by the main app (trial): two backdrop modes.
// Acrylic = DesktopAcrylicController Thin, zero tint/luminosity.
// Layered = Win32 interop transparent composition, panel alpha only.
public sealed class DesktopOverlayWindow : Window
{
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Colors.White) };
    private readonly TextBlock _textShadow = new() { TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Colors.Black), Margin = new Thickness(2, 2, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Border _panel;
    private readonly TransparentAcrylicBackdrop _acrylicBackdrop = new();
    private int _mode; // 0 acrylic, 1 layered panel, 2 captions (text only)
    private bool _accentSet;
    private bool _hiddenByUser;
    private bool _destroying;
    public event Action<int>? ModeChangeRequested;
    private bool _wasEnabled;

    public DesktopOverlayWindow(int mode = 2)
    {
        _mode = mode;
        Title = "KikuVRCTan Overlay";
        var modeButton = new Button { Content = new[] { "Acrylic", "Layered", "Captions" }[_mode], Padding = new Thickness(6, 0, 6, 0) };
        // Fresh window per mode: switching backdrop/accent on one window
        // leaves the old surface behind (layered stayed opaque).
        modeButton.Click += (_, _) => ModeChangeRequested?.Invoke((_mode + 1) % 3);
        var closeButton = new Button { Content = "✕", Padding = new Thickness(6, 0, 6, 0) };
        closeButton.Click += (_, _) => { _hiddenByUser = true; AppWindow.Hide(); };
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 4 };
        bar.Children.Add(modeButton);
        bar.Children.Add(closeButton);
        var grid = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition() } };
        grid.Children.Add(bar);
        Grid.SetRow(_textShadow, 1);
        grid.Children.Add(_textShadow);
        Grid.SetRow(_text, 1);
        grid.Children.Add(_text);
        _panel = new Border { Child = grid, Padding = new Thickness(12), CornerRadius = new CornerRadius(8) };
        Content = _panel;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(_panel);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = true;
            presenter.IsMaximizable = false;
            presenter.SetBorderAndTitleBar(false, false);
        }
        AppWindow.Resize(new SizeInt32(720, 360));
        RestorePosition();
        AppWindow.Changed += (_, _) => SavePosition();
        AppWindow.Closing += (_, e) => { if (_destroying) return; e.Cancel = true; _hiddenByUser = true; AppWindow.Hide(); };
        Activated += (_, _) => _acrylicBackdrop.KeepActive();
        ApplyBackdrop();
    }

    public void Destroy() { SavePosition(); _destroying = true; Close(); }

    private void ApplyBackdrop()
    {
        var opacity = Math.Clamp(AppConfig.ConfigObject.OverlayOpacityDesktop, 0, 100) / 100.0;
        _textShadow.Visibility = _mode == 2 ? Visibility.Visible : Visibility.Collapsed;
        if (_mode > 0)
        {
            SystemBackdrop = null;
            _panel.Background = _mode == 2
                ? new SolidColorBrush(Colors.Transparent)
                : new SolidColorBrush(Windows.UI.Color.FromArgb((byte)(opacity * 255), 0, 0, 0));
            SetAccentPolicy(2); // ACCENT_ENABLE_TRANSPARENTGRADIENT
            _accentSet = true;
        }
        else
        {
            if (_accentSet) { SetAccentPolicy(0); _accentSet = false; } // ACCENT_DISABLED
            _panel.Background = new SolidColorBrush(Colors.Transparent);
            if (SystemBackdrop != _acrylicBackdrop)
                SystemBackdrop = _acrylicBackdrop;
        }
    }

    // Win32 interop: transparent-gradient accent policy makes the WinUI
    // window surface transparent so only the semi-transparent panel shows.
    private void SetAccentPolicy(int accentState)
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var accent = new AccentPolicy { AccentState = accentState };
        var size = Marshal.SizeOf<AccentPolicy>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, ptr, false);
            var data = new WindowCompositionAttributeData { Attribute = 19, Data = ptr, SizeOfData = size }; // WCA_ACCENT_POLICY
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally { Marshal.FreeHGlobal(ptr); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy { public int AccentState; public int AccentFlags; public int GradientColor; public int AnimationId; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData { public int Attribute; public IntPtr Data; public int SizeOfData; }
    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    private static string PositionPath => Path.Combine(AppContext.BaseDirectory, "desktop-overlay-window.json");
    private void RestorePosition()
    {
        try
        {
            var p = File.ReadAllText(PositionPath).Split(',');
            if (p.Length == 4 && int.TryParse(p[0], out var x) && int.TryParse(p[1], out var y)
                && int.TryParse(p[2], out var w) && int.TryParse(p[3], out var h))
            {
                AppWindow.Move(new PointInt32(x, y));
                AppWindow.Resize(new SizeInt32(Math.Max(200, w), Math.Max(80, h)));
            }
        }
        catch { }
    }
    private void SavePosition()
    {
        try { File.WriteAllText(PositionPath, $"{AppWindow.Position.X},{AppWindow.Position.Y},{AppWindow.Size.Width},{AppWindow.Size.Height}"); }
        catch { }
    }

    // Called on UI thread (timer + feed events marshalled by App).
    public void Refresh(AppEngine engine)
    {
        var cfg = AppConfig.ConfigObject;
        var enabled = engine.IsRunning && cfg.DesktopOverlayEnabled
            && !(cfg.DesktopOverlayHideWhenSteamVr && Process.GetProcessesByName("vrserver").Length > 0);
        if (!enabled) { _wasEnabled = false; AppWindow.Hide(); return; }
        if (!_wasEnabled) { _wasEnabled = true; _hiddenByUser = false; }
        var entries = engine.Feed.GetSnapshot().Where(e => e.FromDesktop)
            .TakeLast(Math.Max(1, cfg.OverlayMaxEntriesDesktop)).ToArray();
        if (entries.Length == 0 || _hiddenByUser) { AppWindow.Hide(); return; }
        _text.FontSize = _textShadow.FontSize = Math.Max(12, cfg.OverlayFontSizeDesktop / 2.0);
        _text.Text = _textShadow.Text = string.Join("\n", entries.Select(e => e.DisplayText(false, cfg.OverlayShowOriginalDesktop)));
        ApplyBackdrop();
        _acrylicBackdrop.KeepActive();
        AppWindow.Show();
    }

    // Built-in DesktopAcrylicBackdrop exposes no opacity controls, so drive
    // DesktopAcrylicController directly: Thin variant, zero tint, zero
    // luminosity. Blur remains; tint/luminosity layers do not.
    private sealed class TransparentAcrylicBackdrop : SystemBackdrop
    {
        private DesktopAcrylicController? _controller;
        private SystemBackdropConfiguration? _configuration;

        // Acrylic falls back to an opaque color when the window is
        // inactive; an overlay is almost always inactive, so pin the
        // configuration active. Refresh calls this every second in case
        // the framework flips it on activation changes.
        public void KeepActive()
        {
            if (_configuration != null && !_configuration.IsInputActive)
                _configuration.IsInputActive = true;
        }

        protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
        {
            base.OnTargetConnected(connectedTarget, xamlRoot);
            if (!DesktopAcrylicController.IsSupported())
                return;
            _controller = new DesktopAcrylicController
            {
                Kind = DesktopAcrylicKind.Thin,
                TintColor = Colors.Transparent,
                TintOpacity = 0f,
                LuminosityOpacity = 0f,
                FallbackColor = Colors.Transparent,
            };
            _controller.AddSystemBackdropTarget(connectedTarget);
            _configuration = GetDefaultSystemBackdropConfiguration(connectedTarget, xamlRoot);
            _configuration.IsInputActive = true;
            _controller.SetSystemBackdropConfiguration(_configuration);
        }

        protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
        {
            _controller?.RemoveAllSystemBackdropTargets();
            _controller?.Dispose();
            _controller = null;
            base.OnTargetDisconnected(disconnectedTarget);
        }
    }
}
