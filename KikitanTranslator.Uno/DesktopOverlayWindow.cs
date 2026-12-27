using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using KikitanTranslator.Utility;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;

namespace KikitanTranslator.Uno;

// Desktop overlay hosted by the main app: closed captions, text only.
// WinUI has no transparent window; color-key layered window keys
// out the white surface, leaving caption text.
public sealed class DesktopOverlayWindow : Window
{
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Colors.Black) };
    private bool _hiddenByUser;
    private bool _wasEnabled;

    public DesktopOverlayWindow()
    {
        Title = "KikuVRCTan Overlay";
        var closeButton = new Button { Content = "✕", Padding = new Thickness(6, 0, 6, 0), HorizontalAlignment = HorizontalAlignment.Right };
        closeButton.Click += (_, _) => { _hiddenByUser = true; AppWindow.Hide(); };
        var grid = new Grid
        {
            RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition() },
            Background = new SolidColorBrush(Colors.White),
        };
        grid.Children.Add(closeButton);
        Grid.SetRow(_text, 1);
        grid.Children.Add(_text);
        var panel = new Border { Child = grid, Padding = new Thickness(12), Background = new SolidColorBrush(Colors.White) };
        Content = panel;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(panel);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = true;
            presenter.IsMaximizable = false;
            presenter.SetBorderAndTitleBar(false, false);
        }
        AppWindow.Resize(new SizeInt32(720, 360));
        RestorePosition();
        AppWindow.Changed += (_, _) => SavePosition();
        AppWindow.Closing += (_, e) => { e.Cancel = true; _hiddenByUser = true; AppWindow.Hide(); };
        MakeTransparent();
    }

    private void MakeTransparent()
    {
        // Color-key layered window: white surface keyed out, black
        // caption text remains. Accent-policy transparency does not
        // take on WinUI surfaces (stayed opaque white).
        var hwnd = WindowNative.GetWindowHandle(this);
        var exStyle = GetWindowLongPtr(hwnd, -20); // GWL_EXSTYLE
        SetWindowLongPtr(hwnd, -20, exStyle | 0x80000); // WS_EX_LAYERED
        SetLayeredWindowAttributes(hwnd, 0xFFFFFF, 0, 1); // LWA_COLORKEY, white
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);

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
        _text.FontSize = Math.Max(12, cfg.OverlayFontSizeDesktop / 2.0);
        _text.Text = string.Join("\n", entries.Select(e => e.DisplayText(false, cfg.OverlayShowOriginalDesktop)));
        MakeTransparent();
        AppWindow.Show();
    }
}
