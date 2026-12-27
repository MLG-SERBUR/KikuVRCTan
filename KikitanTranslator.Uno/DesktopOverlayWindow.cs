using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using KikitanTranslator.Utility;

namespace KikitanTranslator.Uno;

// Desktop overlay: raw Win32 layered window, per-pixel alpha via
// UpdateLayeredWindow. WinUI surfaces ignore layered attributes
// (color-key only took on the title-bar strip), so no Uno window.
public sealed class DesktopOverlayWindow
{
    private const uint WM_RENDER = 0x8001;
    private IntPtr _hwnd;
    private string[] _entries = [];
    private float _fontSize = 32;
    private byte _panelAlpha = 160;
    private bool _visible;
    private bool _hiddenByUser;
    private bool _wasEnabled;
    private int _x = 100, _y = 100, _w = 720, _h = 360;
    private bool _resizing;
    private int _resizeStartX, _resizeStartW;
    private readonly WndProcDelegate _wndProc;

    public DesktopOverlayWindow()
    {
        RestorePosition();
        _wndProc = WndProc;
        var thread = new Thread(RunWindow) { IsBackground = true, Name = "DesktopOverlay" };
        thread.Start();
    }

    public void Refresh(AppEngine engine)
    {
        var cfg = AppConfig.ConfigObject;
        var enabled = engine.IsRunning && cfg.DesktopOverlayEnabled
            && !(cfg.DesktopOverlayHideWhenSteamVr && Process.GetProcessesByName("vrserver").Length > 0);
        if (!enabled) { _wasEnabled = false; SetVisible(false); return; }
        if (!_wasEnabled) { _wasEnabled = true; _hiddenByUser = false; }
        var entries = engine.Feed.GetSnapshot().Where(e => e.FromDesktop)
            .TakeLast(Math.Max(1, cfg.OverlayMaxEntriesDesktop)).ToList();
        // Live interim (transcription-only included: Original carries
        // it, Translation empty) rides after the finals.
        if (engine.LiveDesktopEntry is { } live) entries.Add(live);
        if (entries.Count == 0 || _hiddenByUser) { SetVisible(false); return; }
        _fontSize = Math.Max(12, cfg.OverlayFontSizeDesktop / 2f);
        _panelAlpha = (byte)(Math.Clamp(cfg.OverlayOpacityDesktop, 0, 100) * 255 / 100);
        _entries = entries.Select(e => e.DisplayText(false, cfg.OverlayShowOriginalDesktop)).ToArray();
        SetVisible(true);
        if (_hwnd != IntPtr.Zero) PostMessage(_hwnd, WM_RENDER, IntPtr.Zero, IntPtr.Zero);
    }

    private void SetVisible(bool visible)
    {
        if (_visible == visible) return;
        _visible = visible;
        if (_hwnd != IntPtr.Zero) PostMessage(_hwnd, WM_RENDER, IntPtr.Zero, IntPtr.Zero);
    }

    private void RunWindow()
    {
        var className = "KikuDesktopOverlay";
        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = GetModuleHandle(null),
            lpszClassName = className,
            hCursor = LoadCursor(IntPtr.Zero, (IntPtr)32512), // IDC_ARROW; null class cursor showed busy
        };
        RegisterClassEx(ref wc);
        _hwnd = CreateWindowEx(0x80000 | 0x8 | 0x80, className, "KikuVRCTan Overlay", // LAYERED|TOPMOST|TOOLWINDOW
            0x80000000, _x, _y, _w, _h, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero); // POPUP
        Render();
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case 0x0020: // WM_SETCURSOR: size cursor on right edge
                GetCursorPos(out var cp);
                SetCursor(LoadCursor(IntPtr.Zero, (IntPtr)(cp.x - _x >= _w - 8 ? 32644 : 32512))); // IDC_SIZEWE / IDC_ARROW
                return (IntPtr)1;
            case WM_RENDER:
                Render();
                return IntPtr.Zero;
            case 0x0201: // WM_LBUTTONDOWN
                var mx = (short)(lParam.ToInt64() & 0xFFFF);
                var my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                if (mx > _w - 40 && my < 36) { _hiddenByUser = true; SetVisible(false); Render(); }
                else if (mx >= _w - 8)
                {
                    _resizing = true; _resizeStartX = mx; _resizeStartW = _w;
                    SetCapture(hwnd);
                }
                else { ReleaseCapture(); SendMessage(hwnd, 0x00A1, (IntPtr)2, IntPtr.Zero); } // drag by caption
                return IntPtr.Zero;
            case 0x0200: // WM_MOUSEMOVE
                if (_resizing)
                {
                    var mx2 = (short)(lParam.ToInt64() & 0xFFFF);
                    _w = Math.Clamp(_resizeStartW + mx2 - _resizeStartX, 240, 4000);
                    Render();
                }
                return IntPtr.Zero;
            case 0x0202: // WM_LBUTTONUP
                if (_resizing) { _resizing = false; ReleaseCapture(); SavePosition(); }
                return IntPtr.Zero;
            case 0x0003: // WM_MOVE
                _x = (short)(lParam.ToInt64() & 0xFFFF);
                _y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                SavePosition();
                return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void Render()
    {
        if (_hwnd == IntPtr.Zero) return;
        ShowWindow(_hwnd, _visible ? 4 : 0); // SW_SHOWNOACTIVATE / SW_HIDE
        if (!_visible) return;
        FitHeight();
        var screenDc = GetDC(IntPtr.Zero);
        var memDc = CreateCompatibleDC(screenDc);
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = _w, biHeight = -_h, biPlanes = 1, biBitCount = 32, biCompression = 0,
            }
        };
        var dib = CreateDIBSection(memDc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
        var old = SelectObject(memDc, dib);
        DrawText(memDc);
        var size = new SIZE { cx = _w, cy = _h };
        var src = new POINT { x = 0, y = 0 };
        var dst = new POINT { x = _x, y = _y };
        var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
        UpdateLayeredWindow(_hwnd, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2); // ULW_ALPHA
        SelectObject(memDc, old);
        DeleteObject(dib);
        DeleteDC(memDc);
        ReleaseDC(IntPtr.Zero, screenDc);
    }

    // Old overlay (FeedRenderer): Arial, line height 1.42x font,
    // entry gap 0.5x, separator lines, incoming #9ECBFF, panel hugs
    // content. GDI+ AntiAliasGridFit is the closest to its DirectWrite
    // grayscale AA (plain AntiAlias looked rough).
    private float LineHeight => _fontSize * 1.42f;
    private float EntryGap => _fontSize * 0.5f;
    private const int Pad = 16;

    private void FitHeight()
    {
        var dc = GetDC(IntPtr.Zero);
        var startup = new GdiplusStartupInput { GdiplusVersion = 1 };
        GdiplusStartup(out var token, ref startup, IntPtr.Zero);
        try
        {
            GdipCreateFromHDC(dc, out var g);
            GdipCreateFontFamilyFromName("Arial", IntPtr.Zero, out var family);
            GdipCreateFont(family, _fontSize, 0, 2, out var font);
            float h = Pad * 2;
            foreach (var e in _entries)
            {
                var layout = new RectF { X = 0, Y = 0, Width = _w - Pad * 2, Height = 10000 };
                GdipMeasureString(g, e, -1, font, ref layout, IntPtr.Zero, out var m, out _, out var lines);
                h += Math.Max(lines, 1) * LineHeight + EntryGap;
            }
            if (_entries.Length > 0) h -= EntryGap;
            GdipDeleteFont(font); GdipDeleteFontFamily(family); GdipDeleteGraphics(g);
            var newH = Math.Max(48, (int)Math.Ceiling(h));
            _y += _h - newH; // bottom edge stays put, grows upward
            _h = newH;
        }
        finally { GdiplusShutdown(token); ReleaseDC(IntPtr.Zero, dc); }
    }

    private void DrawText(IntPtr hdc)
    {
        var startup = new GdiplusStartupInput { GdiplusVersion = 1 };
        GdiplusStartup(out var token, ref startup, IntPtr.Zero);
        try
        {
            GdipCreateFromHDC(hdc, out var g);
            GdipSetTextRenderingHint(g, 3); // AntiAliasGridFit
            GdipGraphicsClear(g, 0);
            GdipCreateSolidFill((uint)(_panelAlpha << 24), out var panelBrush);
            GdipFillRectangleI(g, panelBrush, 0, 0, _w, _h);
            GdipDeleteBrush(panelBrush);
            GdipCreateFontFamilyFromName("Arial", IntPtr.Zero, out var family);
            GdipCreateFont(family, _fontSize, 0, 2, out var font); // unit pixel
            GdipCreateSolidFill(0xFF9ECBFF, out var textBrush);
            GdipCreateSolidFill(0xB4000000, out var shadow);
            GdipCreateSolidFill(0xFF3A3A3A, out var sepBrush);
            float y = Pad;
            for (var i = 0; i < _entries.Length; i++)
            {
                if (i > 0)
                {
                    GdipFillRectangleI(g, sepBrush, Pad, (int)(y - EntryGap / 2), _w - Pad * 2, 1);
                }
                var layout = new RectF { X = Pad, Y = y, Width = _w - Pad * 2, Height = _h - y };
                GdipMeasureString(g, _entries[i], -1, font, ref layout, IntPtr.Zero, out _, out _, out var lines);
                var shadowRect = new RectF { X = Pad + 1, Y = y + 1, Width = _w - Pad * 2, Height = _h - y };
                GdipDrawString(g, _entries[i], -1, font, ref shadowRect, IntPtr.Zero, shadow);
                GdipDrawString(g, _entries[i], -1, font, ref layout, IntPtr.Zero, textBrush);
                y += Math.Max(lines, 1) * LineHeight + EntryGap;
            }
            GdipDeleteBrush(sepBrush);
            GdipDeleteBrush(shadow);
            // Close glyph, small, top-right over panel.
            GdipCreateFont(family, 14, 0, 2, out var closeFont);
            GdipCreateSolidFill(0xFFFFFFFF, out var white);
            var closeRect = new RectF { X = _w - 30, Y = 4, Width = 24, Height = 24 };
            GdipDrawString(g, "\u2715", -1, closeFont, ref closeRect, IntPtr.Zero, white);
            GdipDeleteBrush(white);
            GdipDeleteFont(closeFont);
            GdipDeleteBrush(textBrush);
            GdipDeleteFont(font);
            GdipDeleteFontFamily(family);
            GdipDeleteGraphics(g);
        }
        finally { GdiplusShutdown(token); }
    }

    private static string PositionPath => Path.Combine(AppContext.BaseDirectory, "desktop-overlay-window.json");
    private void RestorePosition()
    {
        try
        {
            var p = File.ReadAllText(PositionPath).Split(',');
            if (p.Length == 4 && int.TryParse(p[0], out var x) && int.TryParse(p[1], out var y)
                && int.TryParse(p[2], out var w) && int.TryParse(p[3], out var h))
            { _x = x; _y = y; _w = Math.Max(200, w); _h = Math.Max(80, h); }
        }
        catch { }
    }
    private void SavePosition()
    {
        try { File.WriteAllText(PositionPath, $"{_x},{_y},{_w},{_h}"); } catch { }
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public int cbSize; public uint style; public IntPtr lpfnWndProc;
        public int cbClsExtra; public int cbWndExtra; public IntPtr hInstance;
        public IntPtr hIcon; public IntPtr hCursor; public IntPtr hbrBackground;
        public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int ptX; public int ptY; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER { public int biSize; public int biWidth; public int biHeight; public short biPlanes; public short biBitCount; public int biCompression; public int biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter; public int biClrUsed; public int biClrImportant; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors; }
    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx; public int cy; }
    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION { public byte BlendOp; public byte BlendFlags; public byte SourceConstantAlpha; public byte AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)]
    private struct RectF { public float X; public float Y; public float Width; public float Height; }
    [StructLayout(LayoutKind.Sequential)]
    private struct GdiplusStartupInput { public uint GdiplusVersion; public IntPtr DebugEventCallback; public int SuppressBackgroundThread; public int SuppressExternalCodecs; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT point);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);
    [DllImport("user32.dll")] private static extern IntPtr SetCursor(IntPtr cursor);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dstDc, ref POINT dst, ref SIZE size, IntPtr srcDc, ref POINT src, uint colorKey, ref BLENDFUNCTION blend, uint flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdiplus.dll")] private static extern int GdiplusStartup(out IntPtr token, ref GdiplusStartupInput input, IntPtr output);
    [DllImport("gdiplus.dll")] private static extern void GdiplusShutdown(IntPtr token);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateFromHDC(IntPtr hdc, out IntPtr graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteGraphics(IntPtr graphics);
    [DllImport("gdiplus.dll")] private static extern int GdipGraphicsClear(IntPtr graphics, uint color);
    [DllImport("gdiplus.dll")] private static extern int GdipSetTextRenderingHint(IntPtr graphics, int hint);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateSolidFill(uint color, out IntPtr brush);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteBrush(IntPtr brush);
    [DllImport("gdiplus.dll")] private static extern int GdipFillRectangleI(IntPtr graphics, IntPtr brush, int x, int y, int w, int h);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipCreateFontFamilyFromName(string name, IntPtr collection, out IntPtr family);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteFontFamily(IntPtr family);
    [DllImport("gdiplus.dll")] private static extern int GdipCreateFont(IntPtr family, float size, int style, int unit, out IntPtr font);
    [DllImport("gdiplus.dll")] private static extern int GdipDeleteFont(IntPtr font);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipDrawString(IntPtr graphics, string text, int length, IntPtr font, ref RectF rect, IntPtr format, IntPtr brush);
    [DllImport("gdiplus.dll", CharSet = CharSet.Unicode)] private static extern int GdipMeasureString(IntPtr graphics, string text, int length, IntPtr font, ref RectF layoutRect, IntPtr format, out RectF boundingBox, out int codepointsFitted, out int linesFilled);
}
