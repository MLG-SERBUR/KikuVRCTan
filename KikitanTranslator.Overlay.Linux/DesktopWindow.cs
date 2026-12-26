// FORK (linux): desktop overlay window on X11 (XWayland under KDE
// Plasma). Borderless 32-bit ARGB window, always-on-top via
// _NET_WM_STATE_ABOVE, draggable by the frame, drawn minimize/close
// buttons hit-tested here — the Form1 behavior on Windows, raw Xlib
// instead of WinForms/layered windows. Pixels are premultiplied BGRA
// pushed with XPutImage; the compositor blends per-pixel alpha.

using System.Runtime.InteropServices;
using Newtonsoft.Json;

namespace KikitanTranslator.Overlay.Linux;

internal sealed class DesktopWindow : IDisposable
{
    private const string LibX11 = "libX11.so.6";

    private IntPtr _display;
    private IntPtr _window;
    private IntPtr _gc;
    private int _screen;
    private IntPtr _visual;
    private int _depth;
    private int _screenWidth;
    private int _screenHeight;

    private FeedFrame? _frame;
    private int _x, _y, _width = 640, _height = 360;
    private bool _visible;
    private bool _hiddenByUser;
    private bool _allowVisible;
    private bool _dragging;
    private int _dragOffsetX, _dragOffsetY;
    private (int X, int Y, int Size) _minButton, _closeButton;
    private DateTime _hideAt = DateTime.MaxValue;
    private FeedFrame? _timedFrame;

    public bool Available => _display != IntPtr.Zero;

    public DesktopWindow()
    {
        try { Open(); }
        catch (Exception e)
        {
            OverlayLog.Write($"Desktop overlay window unavailable: {e.Message}");
            _display = IntPtr.Zero;
        }
    }

    private void Open()
    {
        _display = XOpenDisplay(null);
        if (_display == IntPtr.Zero)
            throw new InvalidOperationException("XOpenDisplay failed (no DISPLAY?)");
        _screen = XDefaultScreen(_display);
        _screenWidth = XDisplayWidth(_display, _screen);
        _screenHeight = XDisplayHeight(_display, _screen);
        var root = XRootWindow(_display, _screen);

        // 32-bit ARGB visual for per-pixel alpha; fall back to default
        // visual (opaque) if the server has none.
        IntPtr visual = XDefaultVisual(_display, _screen);
        int depth = XDefaultDepth(_display, _screen);
        if (XMatchVisualInfo(_display, _screen, 32, 4 /*TrueColor*/, out var vinfo) != 0)
        {
            visual = vinfo.Visual;
            depth = 32;
        }
        _visual = visual;
        _depth = depth;
        var colormap = XCreateColormap(_display, root, visual, 0 /*AllocNone*/);

        _x = (_screenWidth - _width) / 2;
        _y = (_screenHeight - _height) / 2;
        RestorePosition();

        var attrs = new XSetWindowAttributes
        {
            BackgroundPixel = 0,
            BorderPixel = 0,
            Colormap = colormap,
            EventMask = ButtonPressMask | ButtonReleaseMask | PointerMotionMask | ExposureMask,
        };
        _window = XCreateWindow(_display, root, _x, _y, (uint)_width, (uint)_height, 0,
            depth, InputOutput, visual,
            CWBackPixel | CWBorderPixel | CWColormap | CWEventMask, ref attrs);
        _gc = XCreateGC(_display, _window, 0, IntPtr.Zero);

        XStoreName(_display, _window, "KikuVRCTan Overlay");
        SetAtomProperty("_NET_WM_WINDOW_TYPE", "_NET_WM_WINDOW_TYPE_UTILITY");
        // Borderless: _MOTIF_WM_HINTS with decorations = 0.
        var hints = new long[] { 2 /*MWM_HINTS_DECORATIONS*/, 0, 0, 0, 0 };
        var motif = XInternAtom(_display, "_MOTIF_WM_HINTS", false);
        XChangeProperty(_display, _window, motif, motif, 32, PropModeReplace, hints, 5);
        AssertAbove();
        XFlush(_display);
    }

    private void SetAtomProperty(string property, string value)
    {
        var prop = XInternAtom(_display, property, false);
        var val = XInternAtom(_display, value, false);
        XChangeProperty(_display, _window, prop, XA_ATOM, 32, PropModeReplace, new[] { val }, 1);
    }

    // FORK: always-on-top. Set the state property for the WM and send
    // the client message KWin honors at runtime; re-asserted on show
    // and on every frame, like AssertTopMost on Windows.
    private void AssertAbove()
    {
        if (!Available) return;
        var state = XInternAtom(_display, "_NET_WM_STATE", false);
        var above = XInternAtom(_display, "_NET_WM_STATE_ABOVE", false);
        XChangeProperty(_display, _window, state, XA_ATOM, 32, PropModeReplace, new[] { above }, 1);
        var ev = new XClientMessageEvent
        {
            Type = ClientMessage,
            Window = _window,
            MessageType = state,
            Format = 32,
            Data0 = 1, // _NET_WM_STATE_ADD
            Data1 = above,
        };
        XSendEvent(_display, XRootWindow(_display, _screen), false,
            SubstructureRedirectMask | SubstructureNotifyMask, ref ev);
    }

    // FORK: drawn size, same scale as Form1: half the screen per
    // default 2000px canvas, constant on-screen text size.
    private const int ButtonSize = 26, ButtonGap = 6, ButtonMargin = 8;
    private const int ControlWidth = ButtonMargin * 2 + ButtonSize * 2 + ButtonGap;

    private (int W, int H) DrawnSize()
    {
        if (_frame == null) return (0, 0);
        double scale = Math.Min((double)_screenWidth / 2 / FeedRenderer.MaxCanvasWidth,
            (double)(_screenWidth - ControlWidth) / _frame.Width);
        return (ControlWidth + Math.Max(1, (int)Math.Round(_frame.Width * scale)),
                Math.Max(1, (int)Math.Round(_frame.Height * scale)));
    }

    public void SetFeedImage(FeedFrame frame, int displayDurationSec)
    {
        if (!Available) return;
        _frame = frame;
        _allowVisible = true;
        _hideAt = displayDurationSec > 0
            ? DateTime.Now.AddSeconds(displayDurationSec)
            : DateTime.MaxValue;
        _timedFrame = frame;
        if (!_visible && !_hiddenByUser) Show();
        FitToImage();
        AssertAbove();
        Redraw();
    }

    // FORK: engine stopped — hide, forget nothing (user close stays).
    public void HideDesktopOverlay()
    {
        _allowVisible = false;
        _frame = null;
        Hide();
    }

    // FORK: desktop overlay setting off — hide and forget user close.
    public void DisableDesktopOverlay()
    {
        _allowVisible = false;
        _hiddenByUser = false;
        _frame = null;
        Hide();
    }

    private void Show()
    {
        if (!Available || !_allowVisible) return;
        XMapRaised(_display, _window);
        _visible = true;
        AssertAbove();
        XFlush(_display);
    }

    private void Hide()
    {
        if (!Available || !_visible) { _visible = false; return; }
        XUnmapWindow(_display, _window);
        _visible = false;
        XFlush(_display);
    }

    // FORK: window hugs content, bottom edge fixed (feed grows up).
    private void FitToImage()
    {
        var (w, h) = DrawnSize();
        if (w == 0 || (w == _width && h == _height)) return;
        int bottom = _y + _height;
        _width = w;
        _height = h;
        _y = bottom - h;
        XMoveResizeWindow(_display, _window, _x, _y, (uint)w, (uint)h);
    }

    // FORK: scale the frame (bilinear) to window size, premultiply,
    // draw minimize/close discs, push as one XImage.
    private void Redraw()
    {
        if (!Available || !_visible || _frame == null) return;
        int w = _width, h = _height;
        // Keep the window controls outside the caption, even on a full line.
        int contentWidth = w - ControlWidth;
        var pixels = new byte[w * h * 4];
        var src = _frame.Pixels;
        int sw = _frame.Width, sh = _frame.Height;
        for (int y = 0; y < h; y++)
        {
            float sy = (y + 0.5f) * sh / h - 0.5f;
            int y0 = Math.Clamp((int)Math.Floor(sy), 0, sh - 1);
            int y1 = Math.Min(y0 + 1, sh - 1);
            float fy = Math.Clamp(sy - y0, 0, 1);
            for (int x = 0; x < contentWidth; x++)
            {
                float sx = (x + 0.5f) * sw / contentWidth - 0.5f;
                int x0 = Math.Clamp((int)Math.Floor(sx), 0, sw - 1);
                int x1 = Math.Min(x0 + 1, sw - 1);
                float fx = Math.Clamp(sx - x0, 0, 1);
                int d = (y * w + x) * 4;
                for (int c = 0; c < 4; c++)
                {
                    float top = src[(y0 * sw + x0) * 4 + c] * (1 - fx) + src[(y0 * sw + x1) * 4 + c] * fx;
                    float bot = src[(y1 * sw + x0) * 4 + c] * (1 - fx) + src[(y1 * sw + x1) * 4 + c] * fx;
                    pixels[d + c] = (byte)Math.Clamp(top * (1 - fy) + bot * fy, 0, 255);
                }
                // Straight RGBA -> premultiplied BGRA for the ARGB visual.
                byte a = pixels[d + 3];
                byte r = pixels[d], g = pixels[d + 1], b = pixels[d + 2];
                pixels[d] = (byte)(b * a / 255);
                pixels[d + 1] = (byte)(g * a / 255);
                pixels[d + 2] = (byte)(r * a / 255);
            }
        }
        DrawButtons(pixels, w, h);

        var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            var image = XCreateImage(_display, _visual, (uint)_depth,
                ZPixmap, 0, handle.AddrOfPinnedObject(), (uint)w, (uint)h, 32, w * 4);
            if (image != IntPtr.Zero)
            {
                XPutImage(_display, _window, _gc, image, 0, 0, 0, 0, (uint)w, (uint)h);
                // XDestroyImage would free the pinned buffer; detach it.
                Marshal.WriteIntPtr(image, XImageDataOffset, IntPtr.Zero);
                XDestroyImage(image);
            }
        }
        finally { handle.Free(); }
        XFlush(_display);
    }

    // XImage.data offset (x86_64 libX11): width,height,xoffset,format,
    // then data pointer. 4 ints = 16 bytes.
    private const int XImageDataOffset = 16;

    private void DrawButtons(byte[] pixels, int w, int h)
    {
        _closeButton = (w - ButtonMargin - ButtonSize, ButtonMargin, ButtonSize);
        _minButton = (_closeButton.X - ButtonGap - ButtonSize, ButtonMargin, ButtonSize);
        DrawButton(pixels, w, h, _minButton, minimize: true);
        DrawButton(pixels, w, h, _closeButton, minimize: false);
    }

    private static void DrawButton(byte[] pixels, int w, int h,
        (int X, int Y, int Size) rect, bool minimize)
    {
        int cx = rect.X + rect.Size / 2, cy = rect.Y + rect.Size / 2;
        int radius = rect.Size / 2;
        for (int y = rect.Y; y < rect.Y + rect.Size && y < h; y++)
        {
            if (y < 0) continue;
            for (int x = rect.X; x < rect.X + rect.Size && x < w; x++)
            {
                if (x < 0) continue;
                int dx = x - cx, dy = y - cy;
                if (dx * dx + dy * dy > radius * radius) continue;
                int d = (y * w + x) * 4;
                bool glyph = minimize
                    ? dy == 0 && Math.Abs(dx) <= 6
                    : Math.Abs(Math.Abs(dx) - Math.Abs(dy)) <= 1 && Math.Abs(dx) <= 5;
                if (glyph)
                {
                    pixels[d] = pixels[d + 1] = pixels[d + 2] = 255;
                    pixels[d + 3] = 255;
                }
                else
                {
                    // Semi-transparent dark disc, premultiplied.
                    pixels[d] = pixels[d + 1] = pixels[d + 2] = (byte)(0x14 * 160 / 255);
                    pixels[d + 3] = 160;
                }
            }
        }
    }

    // FORK: pump X events + display-duration expiry. Called from the
    // main loop; never blocks.
    public void Tick()
    {
        if (!Available) return;
        if (_frame != null && ReferenceEquals(_frame, _timedFrame)
            && DateTime.Now >= _hideAt)
        {
            _frame = null;
            _hideAt = DateTime.MaxValue;
            Hide();
        }
        while (XPending(_display) > 0)
        {
            XNextEvent(_display, out var ev);
            switch (ev.Type)
            {
                case ButtonPress when ev.Button == 1:
                    if (InButton(_closeButton, ev.X, ev.Y))
                    {
                        _hiddenByUser = true;
                        Hide();
                    }
                    else if (InButton(_minButton, ev.X, ev.Y))
                    {
                        XIconifyWindow(_display, _window, _screen);
                        _visible = false;
                    }
                    else
                    {
                        _dragging = true;
                        _dragOffsetX = ev.X;
                        _dragOffsetY = ev.Y;
                    }
                    break;
                case MotionNotify when _dragging:
                    _x = ev.XRoot - _dragOffsetX;
                    _y = ev.YRoot - _dragOffsetY;
                    XMoveWindow(_display, _window, _x, _y);
                    break;
                case ButtonRelease when ev.Button == 1 && _dragging:
                    _dragging = false;
                    SavePosition();
                    break;
                case Expose:
                    Redraw();
                    break;
            }
        }
        XFlush(_display);
    }

    private static bool InButton((int X, int Y, int Size) b, int x, int y) =>
        x >= b.X && x < b.X + b.Size && y >= b.Y && y < b.Y + b.Size;

    // FORK: position persisted bottom-anchored in overlay-position.json
    // beside the host exe (parent of overlay/), same file as Windows.
    private static string PositionFilePath =>
        Path.Combine(
            Directory.GetParent(AppContext.BaseDirectory.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName
            ?? AppContext.BaseDirectory,
            "overlay-position.json");

    private sealed class PositionState
    {
        public int Left { get; set; }
        public int Bottom { get; set; }
    }

    private void SavePosition()
    {
        try
        {
            File.WriteAllText(PositionFilePath, JsonConvert.SerializeObject(
                new PositionState { Left = _x, Bottom = _y + _height }));
        }
        catch { /* best-effort */ }
    }

    private void RestorePosition()
    {
        try
        {
            if (!File.Exists(PositionFilePath)) return;
            var saved = JsonConvert.DeserializeObject<PositionState>(
                File.ReadAllText(PositionFilePath));
            if (saved == null) return;
            if (saved.Left < 0 || saved.Left >= _screenWidth
                || saved.Bottom < 0 || saved.Bottom > _screenHeight)
                return;
            _x = saved.Left;
            _y = saved.Bottom - _height;
        }
        catch { /* corrupt file: keep the centered default */ }
    }

    public void Dispose()
    {
        if (_display == IntPtr.Zero) return;
        XDestroyWindow(_display, _window);
        XCloseDisplay(_display);
        _display = IntPtr.Zero;
    }

    // ---- Xlib interop ----
    private const int ButtonPress = 4, ButtonRelease = 5, MotionNotify = 6,
        Expose = 12, ClientMessage = 33;
    private const long ButtonPressMask = 1L << 2, ButtonReleaseMask = 1L << 3,
        PointerMotionMask = 1L << 6, ExposureMask = 1L << 15,
        SubstructureNotifyMask = 1L << 19, SubstructureRedirectMask = 1L << 20;
    private const uint InputOutput = 1, ZPixmap = 2;
    private const long CWBackPixel = 1L << 1, CWBorderPixel = 1L << 3,
        CWColormap = 1L << 13, CWEventMask = 1L << 11;
    private const int PropModeReplace = 0;
    private static readonly IntPtr XA_ATOM = new(4);

    [StructLayout(LayoutKind.Sequential)]
    private struct XVisualInfo
    {
        public IntPtr Visual;
        public IntPtr VisualId;
        public int Screen;
        public int Depth;
        public int Class;
        public IntPtr RedMask, GreenMask, BlueMask;
        public int ColormapSize;
        public int BitsPerRgb;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XSetWindowAttributes
    {
        public IntPtr BackgroundPixmap;
        public IntPtr BackgroundPixel;
        public IntPtr BorderPixmap;
        public IntPtr BorderPixel;
        public int BitGravity;
        public int WinGravity;
        public int BackingStore;
        public IntPtr BackingPlanes;
        public IntPtr BackingPixel;
        public int SaveUnder;
        public long EventMask;
        public long DoNotPropagateMask;
        public int OverrideRedirect;
        public IntPtr Colormap;
        public IntPtr Cursor;
    }

    // XButtonEvent/XMotionEvent/XExposeEvent share the prefix read here.
    [StructLayout(LayoutKind.Sequential)]
    private struct XEvent
    {
        public int Type;
        public IntPtr Serial;
        public int SendEvent;
        public IntPtr Display;
        public IntPtr Window;
        public IntPtr Root;
        public IntPtr Subwindow;
        public IntPtr Time;
        public int X, Y;
        public int XRoot, YRoot;
        public uint State;
        public uint Button;
        public int SameScreen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 20)]
        public long[] Pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XClientMessageEvent
    {
        public int Type;
        public IntPtr Serial;
        public int SendEvent;
        public IntPtr Display;
        public IntPtr Window;
        public IntPtr MessageType;
        public int Format;
        public IntPtr Data0;
        public IntPtr Data1;
        public IntPtr Data2;
        public IntPtr Data3;
        public IntPtr Data4;
    }

    [DllImport(LibX11)] private static extern IntPtr XOpenDisplay(string? name);
    [DllImport(LibX11)] private static extern int XCloseDisplay(IntPtr display);
    [DllImport(LibX11)] private static extern int XDefaultScreen(IntPtr display);
    [DllImport(LibX11)] private static extern int XDisplayWidth(IntPtr display, int screen);
    [DllImport(LibX11)] private static extern int XDisplayHeight(IntPtr display, int screen);
    [DllImport(LibX11)] private static extern IntPtr XRootWindow(IntPtr display, int screen);
    [DllImport(LibX11)] private static extern IntPtr XDefaultVisual(IntPtr display, int screen);
    [DllImport(LibX11)] private static extern int XDefaultDepth(IntPtr display, int screen);
    [DllImport(LibX11)] private static extern int XMatchVisualInfo(IntPtr display, int screen,
        int depth, int klass, out XVisualInfo vinfo);
    [DllImport(LibX11)] private static extern IntPtr XCreateColormap(IntPtr display,
        IntPtr window, IntPtr visual, int alloc);
    [DllImport(LibX11)] private static extern IntPtr XCreateWindow(IntPtr display, IntPtr parent,
        int x, int y, uint width, uint height, uint borderWidth, int depth, uint klass,
        IntPtr visual, long valuemask, ref XSetWindowAttributes attributes);
    [DllImport(LibX11)] private static extern IntPtr XCreateGC(IntPtr display, IntPtr drawable,
        long valuemask, IntPtr values);
    [DllImport(LibX11)] private static extern int XStoreName(IntPtr display, IntPtr window, string name);
    [DllImport(LibX11)] private static extern IntPtr XInternAtom(IntPtr display, string name, bool onlyIfExists);
    [DllImport(LibX11)] private static extern int XChangeProperty(IntPtr display, IntPtr window,
        IntPtr property, IntPtr type, int format, int mode, long[] data, int count);
    [DllImport(LibX11)] private static extern int XChangeProperty(IntPtr display, IntPtr window,
        IntPtr property, IntPtr type, int format, int mode, IntPtr[] data, int count);
    [DllImport(LibX11)] private static extern int XSendEvent(IntPtr display, IntPtr window,
        bool propagate, long eventMask, ref XClientMessageEvent ev);
    [DllImport(LibX11)] private static extern int XMapRaised(IntPtr display, IntPtr window);
    [DllImport(LibX11)] private static extern int XUnmapWindow(IntPtr display, IntPtr window);
    [DllImport(LibX11)] private static extern int XIconifyWindow(IntPtr display, IntPtr window, int screen);
    [DllImport(LibX11)] private static extern int XMoveWindow(IntPtr display, IntPtr window, int x, int y);
    [DllImport(LibX11)] private static extern int XMoveResizeWindow(IntPtr display, IntPtr window,
        int x, int y, uint width, uint height);
    [DllImport(LibX11)] private static extern int XDestroyWindow(IntPtr display, IntPtr window);
    [DllImport(LibX11)] private static extern int XPending(IntPtr display);
    [DllImport(LibX11)] private static extern int XNextEvent(IntPtr display, out XEvent ev);
    [DllImport(LibX11)] private static extern IntPtr XCreateImage(IntPtr display, IntPtr visual,
        uint depth, uint format, int offset, IntPtr data, uint width, uint height,
        int bitmapPad, int bytesPerLine);
    [DllImport(LibX11)] private static extern int XPutImage(IntPtr display, IntPtr drawable,
        IntPtr gc, IntPtr image, int srcX, int srcY, int dstX, int dstY, uint width, uint height);
    [DllImport(LibX11)] private static extern int XDestroyImage(IntPtr image);
    [DllImport(LibX11)] private static extern int XFlush(IntPtr display);
}
