using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using Newtonsoft.Json;

namespace KikitanTranslator.Overlay;

public partial class Form1 : Form
{
    private Image img;
    private int time;
    private Bitmap _backBuffer;
    // FORK (feed-overlay): feed frames persist until replaced (no clear timer).
    private bool _feedMode;
    // FORK: the user closed (hid) the window; feed frames must not pop
    // it back open until the desktop overlay is toggled off and on again.
    private bool _hiddenByUser;
    // FORK: the window starts hidden; the first feed frame shows it.
    // (Otherwise an empty titled window sits on the desktop when the
    // desktop overlay is off or has no feed yet.)
    private bool _allowVisible;
    // FORK: the window is borderless (the layered transparency drops
    // the title bar), so it moves by dragging the frame, and the small
    // minimize/close buttons drawn into the frame are hit-tested here.
    private bool _dragging;
    private Point _dragOffset;
    private Rectangle _minButtonRect;
    private Rectangle _closeButtonRect;

    public Form1(Rectangle bounds)
    {
        InitializeComponent();
        // FORK: the desktop overlay is a borderless layered window now.
        // The title bar is gone (the layered transparency drops it), so
        // it moves by dragging the frame and has small minimize/close
        // buttons drawn into the frame. (Was a normal Sizable window
        // with a title bar; the lime TransparencyKey only keyed out one
        // exact color, so the renderer's semi-transparent background
        // came out opaque.)
        this.FormBorderStyle = FormBorderStyle.None;
        this.Text = "KikuVRCTan Overlay";
        this.TopMost = true;
        this.ShowInTaskbar = true;
        this.Bounds = bounds;
        RestorePosition();
        
        this.DoubleBuffered = true;
        this.SetStyle(
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint,
            true);
        this.UpdateStyles();

        // FORK: layered (for UpdateLayeredWindow per-pixel alpha), not
        // click-through — the window must take mouse input to be moved
        // and for the buttons.
        int initialStyle = (int)GetWindowLong(this.Handle, GWL_EXSTYLE);
        SetWindowLong(this.Handle, GWL_EXSTYLE, initialStyle | WS_EX_LAYERED);

        // FORK: topmost goes LAST, after the style change above — changing
        // extended styles can drop the window out of the topmost band, and
        // the overlay kept ending up behind other windows.
        AssertTopMost();
    }

    // FORK: (re-)assert the topmost slot. TopMost alone did not hold —
    // the overlay kept sinking behind other windows — so this runs on
    // show, on activation, and after every frame is shown.
    private void AssertTopMost()
    {
        if (!IsHandleCreated || IsDisposed) return;
        this.TopMost = true;
        SetWindowPos(this.Handle, HWND_TOPMOST, 0, 0, 0, 0,
            TOPMOST_FLAGS | SWP_NOACTIVATE);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        AssertTopMost();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        AssertTopMost();
    }

    // FORK: start hidden (see _allowVisible); Application.Run would
    // otherwise show an empty window before the first feed frame.
    protected override void SetVisibleCore(bool value)
    {
        base.SetVisibleCore(_allowVisible && value);
    }

    // FORK: resizing re-renders the back buffer at the new size.
    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (IsHandleCreated && !IsDisposed) RebuildBackBuffer();
    }

    // FORK: closing just hides the window (the VR overlay lives in the
    // same process, so the process must stay up). No message goes to the
    // host — the setting stays on; feed frames will not re-show it until
    // the desktop overlay is toggled off and on again.
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            _hiddenByUser = true;
            Hide();
            Console.WriteLine("Desktop overlay closed (hidden).");
        }
        base.OnFormClosing(e);
    }
    
    // FORK: the drawn size of the current frame. The frame is
    // content-width now (FeedRenderer shrinks the desktop PNG to the
    // longest line), so draw it at a fixed scale — half the screen per
    // default 2000px of canvas — instead of forcing half-screen wide.
    // The scale is constant, so the on-screen text size never changes
    // when the max width changes: a wider canvas makes a wider window
    // (up to full screen) instead of shrinking the text. Short text gets
    // a narrow window. The scale also caps a wider-than-screen image
    // (legacy 4000px frames) to the screen width.
    private Size DrawnSize()
    {
        if (img == null) return Size.Empty;
        int screenW = Screen.PrimaryScreen?.Bounds.Width ?? 1920;
        double scale = Math.Min((double)screenW / 2 / FeedRenderer.MaxCanvasWidth, (double)screenW / img.Width);
        int w = Math.Max(1, (int)Math.Round(img.Width * scale));
        int h = Math.Max(1, (int)Math.Round(img.Height * scale));
        return new Size(w, h);
    }

    // FORK: the window is layered (UpdateLayeredWindow), so there is no
    // OnPaint — the back buffer IS the window surface. (The old
    // OnPaint drew the buffer with DrawImageUnscaled, which flattened
    // the alpha through the lime TransparencyKey.)
    private void RebuildBackBuffer()
    {
        var newBuffer = new Bitmap(Math.Max(1, this.ClientSize.Width), Math.Max(1, this.ClientSize.Height), PixelFormat.Format32bppPArgb);

        using (var g = Graphics.FromImage(newBuffer))
        {
            g.Clear(Color.Transparent);

            if (img != null)
            {
                // FORK: draw 1:1 at the screen-derived size, centered. The
                // window is fitted to this size (FitWindowToImage), so
                // there is no empty border; when the window is bigger
                // (maximized, or dragged larger) the frame stays centered
                // at full size instead of shrinking to fit the window.
                var size = DrawnSize();
                int x = Math.Max(0, (this.ClientSize.Width - size.Width) / 2);
                int y = Math.Max(0, (this.ClientSize.Height - size.Height) / 2);
                g.DrawImage(img, x, y, size.Width, size.Height);

                // FORK: small minimize/close buttons, top-right (the
                // title bar is gone). Drawn into the frame so they float
                // over it; hit-tested in OnMouseDown.
                const int btnSize = 26;
                const int btnGap = 6;
                const int btnMargin = 8;
                _closeButtonRect = new Rectangle(newBuffer.Width - btnMargin - btnSize, btnMargin, btnSize, btnSize);
                _minButtonRect = new Rectangle(_closeButtonRect.Left - btnGap - btnSize, btnMargin, btnSize, btnSize);
                DrawOverlayButton(g, _minButtonRect, minimize: true);
                DrawOverlayButton(g, _closeButtonRect, minimize: false);
            }
            else
            {
                _minButtonRect = _closeButtonRect = Rectangle.Empty;
            }
        }

        var old = Interlocked.Exchange(ref _backBuffer, newBuffer);
        old?.Dispose();

        ApplyLayered();
    }

    // FORK: one small round button — semi-transparent dark disc, white
    // glyph (a line for minimize, an X for close), drawn with lines so
    // no font is needed.
    private static void DrawOverlayButton(Graphics g, Rectangle rect, bool minimize)
    {
        using var fill = new SolidBrush(Color.FromArgb(160, 0x14, 0x14, 0x14));
        g.FillEllipse(fill, rect);
        using var pen = new Pen(Color.White, 2f);
        int cx = rect.Left + rect.Width / 2;
        int cy = rect.Top + rect.Height / 2;
        if (minimize)
        {
            g.DrawLine(pen, cx - 6, cy, cx + 6, cy);
        }
        else
        {
            g.DrawLine(pen, cx - 5, cy - 5, cx + 5, cy + 5);
            g.DrawLine(pen, cx + 5, cy - 5, cx - 5, cy + 5);
        }
    }

    // FORK: push the back buffer as the window surface (per-pixel
    // alpha). This is what makes the overlay actually transparent: the
    // old lime TransparencyKey only keyed out one exact color, so the
    // renderer's semi-transparent background came out opaque.
    // UpdateLayeredWindow blends the bitmap's alpha channel with
    // whatever is behind the window.
    private void ApplyLayered()
    {
        if (_backBuffer == null || !IsHandleCreated || IsDisposed) return;
        if (WindowState == FormWindowState.Minimized) return;
        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return;
        var memDc = CreateCompatibleDC(screenDc);
        if (memDc == IntPtr.Zero) { ReleaseDC(IntPtr.Zero, screenDc); return; }
        var hBitmap = _backBuffer.GetHbitmap(Color.FromArgb(0));
        var oldBitmap = SelectObject(memDc, hBitmap);
        try
        {
            var location = new Point(Location.X, Location.Y);
            var size = new Size(_backBuffer.Width, _backBuffer.Height);
            var srcPoint = new Point(0, 0);
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = AC_SRC_ALPHA };
            UpdateLayeredWindow(Handle, screenDc, ref location, ref size, memDc, ref srcPoint, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            SelectObject(memDc, oldBitmap);
            DeleteObject(hBitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    // FORK: the window is borderless, so it moves by dragging the frame
    // itself, and the drawn minimize/close buttons are hit-tested here.
    // (Fully transparent pixels don't take mouse input on a layered
    // window, so the grab area is the translucent frame and the text.)
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        if (_closeButtonRect.Contains(e.Location))
        {
            // FORK: the drawn close button — same as closing with the X:
            // hide, remember it, feed frames won't re-show it until the
            // desktop overlay is toggled off and on again.
            _hiddenByUser = true;
            Hide();
            Console.WriteLine("Desktop overlay closed (hidden).");
            return;
        }
        if (_minButtonRect.Contains(e.Location))
        {
            WindowState = FormWindowState.Minimized;
            return;
        }
        _dragging = true;
        _dragOffset = e.Location;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_dragging) return;
        // FORK: Cursor.Position is screen coords; the offset is where
        // the grab started inside the window.
        Location = new Point(Cursor.Position.X - _dragOffset.X, Cursor.Position.Y - _dragOffset.Y);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_dragging) SavePosition();
        _dragging = false;
    }

    // FORK: the desktop overlay position is remembered across runs in
    // overlay-position.json beside the host exe (the parent of the
    // overlay/ subfolder, next to config.json — no AppData). Stored
    // bottom-anchored (Left + Bottom): FitWindowToImage keeps the
    // bottom edge fixed as the feed grows, so that is the stable
    // anchor. Best-effort: any failure keeps the centered default.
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
            File.WriteAllText(PositionFilePath,
                JsonConvert.SerializeObject(new PositionState { Left = Left, Bottom = Bottom }));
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
            // Saved anchor off every screen (monitor unplugged,
            // resolution changed): keep the centered default.
            if (!Screen.AllScreens.Any(s => s.Bounds.Contains(saved.Left, saved.Bottom)))
                return;
            Left = saved.Left;
            Top = saved.Bottom - Height;
        }
        catch { /* corrupt file: keep the centered default */ }
    }

    // FORK: fit the window to the drawn overlay — the frame hugs the
    // content, no empty transparent border. The bottom edge stays put
    // (position preserved), so the feed grows upward as entries arrive,
    // like the old bottom-anchored fullscreen overlay. Skipped while
    // maximized or minimized; the next frame re-fits after restore.
    private void FitWindowToImage()
    {
        if (img == null || WindowState != FormWindowState.Normal) return;
        var target = DrawnSize();
        if (target.IsEmpty || ClientSize == target) return;
        var bottom = this.Top + this.Height;
        ClientSize = target;
        this.Top = bottom - this.Height;
    }

    public void SetImage(Image newImg, int timeLeft)
    {
        _feedMode = false;
        var old = Interlocked.Exchange(ref img, newImg);
        old?.Dispose();

        this.time = timeLeft;

        Invoke(() =>
        {
            FitWindowToImage();
            RebuildBackBuffer();
        });

        Task.Run(() =>
        {
            Image captured = this.img;
            Console.WriteLine($"Waiting {timeLeft}ms...");
            Thread.Sleep(timeLeft);
            if (this.img != captured || _feedMode) return;

            var cleared = Interlocked.Exchange(ref img, null);
            cleared?.Dispose();

            Invoke(RebuildBackBuffer);
            Console.WriteLine("Image cleared.");
        });
    }

    // FORK (feed-overlay): persistent feed frame (desktop overlay).
    // displayDurationSec > 0 hides the frame that long after it is shown.
    public void SetFeedImage(Image newImg, int displayDurationSec = 0)
    {
        _feedMode = true;
        var old = Interlocked.Exchange(ref img, newImg);
        old?.Dispose();

        // FORK: show the window on the first frame, unless the user
        // closed (hid) it — then the frame just updates invisibly.
        Invoke(() =>
        {
            _allowVisible = true;
            if (!Visible && !_hiddenByUser) Show();
            AssertTopMost();
            FitWindowToImage();
            RebuildBackBuffer();
        });

        if (displayDurationSec > 0)
        {
            var captured = newImg;
            Task.Run(() =>
            {
                Thread.Sleep(displayDurationSec * 1000);
                try
                {
                    if (_feedMode && ReferenceEquals(this.img, captured) && !IsDisposed)
                        ClearImage();
                }
                catch (ObjectDisposedException) { }
            });
        }
    }

    // FORK (feed-overlay)
    public void ClearImage()
    {
        _feedMode = false;
        var cleared = Interlocked.Exchange(ref img, null);
        cleared?.Dispose();

        Invoke(RebuildBackBuffer);
    }

    // FORK: hide the window without forgetting a user close (the engine
    // stopped — it comes back on the next frame after Start, unless the
    // user closed it). Unlike DisableDesktopOverlay, which is for the
    // desktop overlay setting being turned off.
    public void HideDesktopOverlay()
    {
        // Called from the feed-reader thread; marshal to the UI thread.
        Invoke(() =>
        {
            _allowVisible = false;
            Hide();
            ClearImage();
        });
    }

    // FORK: the host turned the desktop overlay off. Hide the window and
    // forget a user close, so turning it back on re-shows it. (The
    // duration-expiry path uses ClearImage instead, which leaves the
    // closed state alone.)
    public void DisableDesktopOverlay()
    {
        // Called from the feed-reader thread; marshal to the UI thread.
        Invoke(() =>
        {
            _allowVisible = false;
            _hiddenByUser = false;
            Hide();
            ClearImage();
        });
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_LAYERED = 0x80000;

    // FORK: per-pixel-alpha layered window (UpdateLayeredWindow).
    private const int ULW_ALPHA = 0x2;
    private const byte AC_SRC_ALPHA = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref Point pptDst, ref Size psize, IntPtr hdcSrc, ref Point pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    private const UInt32 SWP_NOSIZE = 0x0001;
    private const UInt32 SWP_NOMOVE = 0x0002;
    private const UInt32 SWP_NOACTIVATE = 0x0010;
    private const UInt32 TOPMOST_FLAGS = SWP_NOMOVE | SWP_NOSIZE;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
}