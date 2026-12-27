using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using KikitanTranslator.Overlay;
using KikitanTranslator.Utility;

namespace KikitanTranslator.Uno;

// Desktop overlay: raw Win32 layered window, per-pixel alpha via
// UpdateLayeredWindow. WinUI surfaces ignore layered attributes
// (color-key only took on the title-bar strip), so no Uno window.
//
// Text renders through the old overlay's FeedRenderer (DirectWrite
// Arial, grayscale AA, no shadow, rounded #141414 panel) at canvas
// size — config font size, max-width wrap, shrink-to-content — then
// downscales to display size at the old Form1 scale (half the screen
// per 2000px canvas). Rendering large and shrinking is part of why
// the old text read better than GDI+ at display size with a shadow.
public sealed class DesktopOverlayWindow
{
    private const uint WM_RENDER = 0x8001;
    private const uint WM_FADE = 0x8002;
    private IntPtr _hwnd;
    private FeedPipeState? _state;
    private FeedPipeAnchorConfig _anchor = new();
    private byte _panelAlpha = 120;
    private byte _textAlpha = 255;
    private int _cornerRadius = 20; // display px
    private bool _visible;
    private bool _hiddenByUser;
    private bool _wasEnabled;
    private int _x = 100, _y = 100, _w = 720, _h = 360;
    private readonly WndProcDelegate _wndProc;
    // Display duration: whole frame hides that long after the last
    // feed change (old Form1.SetFeedImage), fading over the fadeout
    // duration before expiry (desktop fade config; old desktop hid
    // abruptly, fade was VR-only). 0 display sec = always.
    private int _displaySec;
    private int _fadeSec;
    private string _signature = "";
    private DateTime _lastChange = DateTime.Now;
    private byte[]? _cachedPixels;

    public DesktopOverlayWindow()
    {
        RestorePosition();
        _wndProc = WndProc;
        var thread = new Thread(RunWindow) { IsBackground = true, Name = "DesktopOverlay" };
        thread.Start();
        // Fade/expiry ticks reuse cached pixels; full renders stay on
        // feed changes + the 1s Refresh poll.
        _ = new Timer(_ =>
        {
            if (_visible && _displaySec > 0 && _hwnd != IntPtr.Zero)
                PostMessage(_hwnd, WM_FADE, IntPtr.Zero, IntPtr.Zero);
        }, null, 100, 100);
    }

    public void Refresh(AppEngine engine)
    {
        var cfg = AppConfig.ConfigObject;
        var enabled = engine.IsRunning && cfg.DesktopOverlayEnabled
            && !(cfg.DesktopOverlayHideWhenSteamVr && Process.GetProcessesByName("vrserver").Length > 0);
        if (!enabled) { _wasEnabled = false; SetVisible(false); return; }
        if (!_wasEnabled) { _wasEnabled = true; _hiddenByUser = false; }
        var entries = engine.Feed.GetSnapshot().Where(e => e.FromDesktop)
            .Select(e => new FeedPipeEntry
            {
                Timestamp = e.Timestamp,
                FromDesktop = true,
                Original = e.Original,
                Translation = e.Translation,
            }).ToList();
        // Live interim rides after the finals; FeedRenderer keeps it
        // extra (not counted against max-entries) and dimmed.
        if (engine.LiveDesktopEntry is { } live)
            entries.Add(new FeedPipeEntry
            {
                Timestamp = live.Timestamp,
                FromDesktop = true,
                Original = live.Original,
                Translation = live.Translation,
                IsLive = true,
            });
        if (entries.Count == 0 || _hiddenByUser) { SetVisible(false); return; }
        _displaySec = Math.Max(0, cfg.OverlayDisplayDurationSecDesktop);
        _fadeSec = Math.Max(0, cfg.OverlayFadeoutDurationSecDesktop);
        var last = entries[^1];
        var signature = $"{entries.Count}|{last.Timestamp.Ticks}|{last.Original}|{last.Translation}|{last.IsLive}";
        if (signature != _signature) { _signature = signature; _lastChange = DateTime.Now; }
        if (Expired()) { SetVisible(false); return; }
        _state = new FeedPipeState
        {
            // Overlay messages carry no timestamp (log feed still has them).
            Config = new FeedPipeConfig { TranscriptionOnly = cfg.SpeechToTextOnly, ShowTimestamps = false },
            Entries = entries,
        };
        _anchor = new FeedPipeAnchorConfig
        {
            FontSize = cfg.OverlayFontSizeDesktop,
            MaxEntries = cfg.OverlayMaxEntriesDesktop,
            ShowOriginal = cfg.OverlayShowOriginalDesktop,
            MaxWidthPx = cfg.OverlayMaxWidthPx,
        };
        _panelAlpha = (byte)(Math.Clamp(cfg.OverlayOpacityDesktop, 0, 100) * 255 / 100);
        _textAlpha = (byte)(Math.Clamp(cfg.OverlayTextPercentDesktop, 0, 100) * 255 / 100);
        _cornerRadius = Math.Clamp(cfg.OverlayCornerRadiusDesktop, 0, 40);
        SetVisible(true);
        if (_hwnd != IntPtr.Zero) PostMessage(_hwnd, WM_RENDER, IntPtr.Zero, IntPtr.Zero);
    }

    private bool Expired() =>
        _displaySec > 0 && (DateTime.Now - _lastChange).TotalSeconds >= _displaySec;

    private byte AlphaFactor()
    {
        if (_displaySec <= 0 || _fadeSec <= 0) return 255;
        double remaining = _displaySec - (DateTime.Now - _lastChange).TotalSeconds;
        if (remaining >= _fadeSec) return 255;
        return (byte)Math.Clamp(255 * remaining / _fadeSec, 0, 255);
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
        _hwnd = CreateWindowEx(0x80000 | 0x8 | 0x40000, className, "KikuVRCTan Overlay", // LAYERED|TOPMOST|APPWINDOW: own taskbar button, close from there
            0x80000000, _x, _y, _w, _h, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero); // POPUP
        SetOverlayAppId(_hwnd);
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
            case 0x0020: // WM_SETCURSOR
                SetCursor(LoadCursor(IntPtr.Zero, (IntPtr)32512)); // IDC_ARROW
                return (IntPtr)1;
            case WM_RENDER:
                Render();
                return IntPtr.Zero;
            case WM_FADE:
                if (Expired()) { _visible = false; ShowWindow(hwnd, 0); }
                else if (_visible && _cachedPixels != null) ApplyPixels(_cachedPixels);
                return IntPtr.Zero;
            case 0x0201: // WM_LBUTTONDOWN
                var mx = (short)(lParam.ToInt64() & 0xFFFF);
                var my = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                if (mx > _w - 16 && my < 16) { _hiddenByUser = true; SetVisible(false); Render(); return IntPtr.Zero; }
                ReleaseCapture(); SendMessage(hwnd, 0x00A1, (IntPtr)2, IntPtr.Zero); // drag by caption
                return IntPtr.Zero;
            case 0x0010: // WM_CLOSE (taskbar): hide until next enable cycle
                _hiddenByUser = true; SetVisible(false); Render();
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
        if (!_visible || _state == null) return;
        // Old Form1 display scale: half the screen per 2000px canvas,
        // capped so a wider-than-screen frame fits the screen.
        int screenW = Math.Max(640, GetSystemMetrics(0)); // SM_CXSCREEN
        double baseScale = screenW / 2.0 / FeedRenderer.MaxCanvasWidth;
        FeedFrame frame;
        try { frame = FeedRenderer.DrawFeedToFrame(_state, _anchor, shrinkToContent: true, backgroundAlpha: _panelAlpha, textAlpha: _textAlpha, cornerRadius: (float)(_cornerRadius / baseScale)); }
        catch { return; } // absurd sizes etc: keep last frame
        double scale = Math.Min(baseScale, (double)screenW / frame.Width);
        int newW = Math.Max(1, (int)Math.Round(frame.Width * scale));
        int newH = Math.Max(1, (int)Math.Round(frame.Height * scale));
        _y += _h - newH; // bottom edge stays put, grows upward
        _w = newW; _h = newH;
        var pixels = DownscalePremultiplied(frame, _w, _h);
        DrawCloseGlyph(pixels, _w, _h);
        _cachedPixels = pixels;
        ApplyPixels(pixels);
    }

    private void ApplyPixels(byte[] pixels)
    {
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
        Marshal.Copy(pixels, 0, bits, pixels.Length);
        var size = new SIZE { cx = _w, cy = _h };
        var src = new POINT { x = 0, y = 0 };
        var dst = new POINT { x = _x, y = _y };
        var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = AlphaFactor(), AlphaFormat = 1 };
        UpdateLayeredWindow(_hwnd, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2); // ULW_ALPHA
        SelectObject(memDc, old);
        DeleteObject(dib);
        DeleteDC(memDc);
        ReleaseDC(IntPtr.Zero, screenDc);
    }

    // Bilinear downscale of straight RGBA into premultiplied BGRA
    // (UpdateLayeredWindow's format). Premultiply before averaging so
    // transparent pixels don't bleed their RGB into edges.
    private static byte[] DownscalePremultiplied(FeedFrame frame, int w, int h)
    {
        var dst = new byte[w * h * 4];
        double sx = (double)frame.Width / w, sy = (double)frame.Height / h;
        for (int y = 0; y < h; y++)
        {
            double fy = Math.Clamp((y + 0.5) * sy - 0.5, 0, frame.Height - 1);
            int y0 = (int)fy, y1 = Math.Min(y0 + 1, frame.Height - 1);
            double ty = fy - y0;
            for (int x = 0; x < w; x++)
            {
                double fx = Math.Clamp((x + 0.5) * sx - 0.5, 0, frame.Width - 1);
                int x0 = (int)fx, x1 = Math.Min(x0 + 1, frame.Width - 1);
                double tx = fx - x0;
                double b = 0, g = 0, r = 0, a = 0;
                for (int j = 0; j < 2; j++)
                for (int i = 0; i < 2; i++)
                {
                    double weight = (i == 0 ? 1 - tx : tx) * (j == 0 ? 1 - ty : ty);
                    if (weight == 0) continue;
                    int s = ((j == 0 ? y0 : y1) * frame.Width + (i == 0 ? x0 : x1)) * 4;
                    double alpha = frame.Pixels[s + 3] / 255.0;
                    r += frame.Pixels[s] * alpha * weight;
                    g += frame.Pixels[s + 1] * alpha * weight;
                    b += frame.Pixels[s + 2] * alpha * weight;
                    a += frame.Pixels[s + 3] * weight;
                }
                int d = (y * w + x) * 4;
                dst[d] = (byte)Math.Round(b);
                dst[d + 1] = (byte)Math.Round(g);
                dst[d + 2] = (byte)Math.Round(r);
                dst[d + 3] = (byte)Math.Round(a);
            }
        }
        return dst;
    }

    // Small X glyph only (no disc), very corner; 16px hit region.
    private static void DrawCloseGlyph(byte[] px, int w, int h)
    {
        for (int i = 0; i < 8; i++)
        {
            foreach (var (x, y) in new[] { (w - 11 + i, 3 + i), (w - 4 - i, 3 + i) })
            {
                if (x < 0 || x >= w || y < 0 || y >= h) continue;
                int d = (y * w + x) * 4;
                px[d] = px[d + 1] = px[d + 2] = px[d + 3] = 255;
            }
        }
    }

    // Distinct AppUserModelID on this HWND only, so the taskbar does
    // not group the overlay under the main window. Per-window
    // System.AppUserModel.ID via SHGetPropertyStoreForWindow;
    // process-wide SetCurrentProcessExplicitAppUserModelID would
    // regroup the main window too.
    private static void SetOverlayAppId(IntPtr hwnd)
    {
        try
        {
            var iid = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"); // IPropertyStore
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) != 0 || store == IntPtr.Zero) return;
            try
            {
                var vtable = Marshal.ReadIntPtr(store);
                // IPropertyStore: IUnknown(3) GetCount GetAt GetValue SetValue Commit
                var setValue = Marshal.GetDelegateForFunctionPointer<SetValueDelegate>(Marshal.ReadIntPtr(vtable, 6 * IntPtr.Size));
                var commit = Marshal.GetDelegateForFunctionPointer<CommitDelegate>(Marshal.ReadIntPtr(vtable, 7 * IntPtr.Size));
                var key = new PropertyKey { FmtId = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5E3"), Pid = 5 }; // PKEY_AppUserModel_ID
                var value = new PropVariant { Vt = 31, Ptr = Marshal.StringToCoTaskMemUni("MLG-SERBUR.KikuVRCTan.Overlay") }; // VT_LPWSTR
                try { setValue(store, ref key, ref value); commit(store); }
                finally { PropVariantClear(ref value); }
            }
            finally { Marshal.Release(store); }
        }
        catch { /* grouping cosmetic; never break overlay */ }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid FmtId; public uint Pid; }
    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public IntPtr Ptr;
    }
    private delegate int SetValueDelegate(IntPtr store, ref PropertyKey key, ref PropVariant value);
    private delegate int CommitDelegate(IntPtr store);
    [DllImport("shell32.dll")] private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, out IntPtr store);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);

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
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);
    [DllImport("user32.dll")] private static extern IntPtr SetCursor(IntPtr cursor);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr dstDc, ref POINT dst, ref SIZE size, IntPtr srcDc, ref POINT src, uint colorKey, ref BLENDFUNCTION blend, uint flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
}
