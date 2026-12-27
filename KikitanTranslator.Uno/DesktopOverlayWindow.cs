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
// WinUI has no transparent window; accent-policy transparent gradient
// plus DWM frame extension makes the surface invisible.
public sealed class DesktopOverlayWindow : Window
{
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Colors.White) };
    private readonly TextBlock _textShadow = new() { TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Colors.Black), Margin = new Thickness(2, 2, 0, 0) };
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
            Background = new SolidColorBrush(Colors.Transparent),
        };
        grid.Children.Add(closeButton);
        Grid.SetRow(_textShadow, 1);
        grid.Children.Add(_textShadow);
        Grid.SetRow(_text, 1);
        grid.Children.Add(_text);
        var panel = new Border { Child = grid, Padding = new Thickness(12), Background = new SolidColorBrush(Colors.Transparent) };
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
        var hwnd = WindowNative.GetWindowHandle(this);
        var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        DwmExtendFrameIntoClientArea(hwnd, ref margins);
        var accent = new AccentPolicy { AccentState = 2, GradientColor = 0 }; // ACCENT_ENABLE_TRANSPARENTGRADIENT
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
    private struct Margins { public int Left; public int Right; public int Top; public int Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy { public int AccentState; public int AccentFlags; public int GradientColor; public int AnimationId; }
    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData { public int Attribute; public IntPtr Data; public int SizeOfData; }
    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);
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
        MakeTransparent();
        AppWindow.Show();
    }
}
