using System.Drawing;
using System.Windows.Forms;
using System.Drawing.Imaging;
using KikitanTranslator.Overlay;


public class OverlayServer
{
    private Form1 _form;
    // FORK: one VR overlay instance per anchor (0=HMD, 1=left, 2=right),
    // created lazily when its anchor is enabled; never destroyed, just
    // hidden when disabled (the ImageLoop has no stop path).
    private readonly OpenVROverlay?[] _vrOverlays = new OpenVROverlay?[3];

    private bool _desktop;
    private bool _vr;
    private bool _readersStarted;
    private readonly object _readersLock = new();
    // FORK: SteamVR lifecycle watch. _vrserverPid is the vrserver
    // process id (0 = SteamVR closed, -1 = not checked yet). A change
    // means SteamVR closed or restarted: existing VR overlay instances
    // hold a dead OpenVR session and are torn down, then recreated
    // against the new vrserver with the last feed state re-sent.
    private int _vrserverPid = -1;
    // FORK: a pid change must hold for two consecutive ticks before it
    // tears instances down — enumeration order across multiple
    // vrserver processes (or a one-tick enumeration miss) must not
    // flap teardown/recreate every 250ms, flipping the panels over
    // the same lines while new frames never land.
    private int _pendingVrserverPid = -1;
    private FeedPipeState? _lastState;

    // FORK: StartForm and StartOpenVR can both run (desktop + VR side by side);
    // start the pipe reader only once. (The legacy upstream "kikitan-pipe"
    // reader and its Skia single-message renderer were deleted with the
    // SkiaSharp removal — the Uno host never creates that pipe.)
    private void EnsureReaders()
    {
        lock (_readersLock)
        {
            if (_readersStarted) return;
            _readersStarted = true;
            Task.Run(StartFeedReader);
        }
    }

    // FORK (feed-overlay): polls the "kiku-feed" pipe for the translation
    // feed + overlay config, and routes rendered frames to both outputs.
    private async Task StartFeedReader()
    {
        var reader = new FeedPipeReader();
        var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));

        while (await timer.WaitForNextTickAsync())
        {
          try
          {
            CheckSteamVr();
            var state = reader.Read();
            if (state is not null) SendFeed(state);
            else if (_vr && _vrserverPid != 0 && _lastState is { Config.Running: true } last
                     && Enumerable.Range(0, 3).Any(a => last.Config.IsEnabled(a) && _vrOverlays[a] == null))
            {
                // FORK: SteamVR is up but an enabled anchor has no
                // instance (just reopened, or creation failed while it
                // was still starting) — re-send the last feed to create
                // it and show the current entries.
                SendFeed(last);
            }
          }
          catch (Exception e)
          {
              // FORK: a render/route failure (absurd font size, bitmap
              // allocation) logs and the loop keeps polling — it must
              // not kill the overlay until process restart.
              OverlayLog.Write($"Feed tick failed: {e}");
          }
        }
    }

    public void StartForm(Form1 form)
    {
        EnsureReaders();

        _form = form;
        _desktop = true;
    }

    public void StartOpenVR()
    {
        EnsureReaders();

        // FORK: always on, even when SteamVR is closed at launch — the
        // vrserver watch creates instances when SteamVR appears.
        // Instances are created lazily per enabled anchor on the first
        // feed frame; don't block the main thread.
        _vr = true;
    }

    // FORK: detect SteamVR close/restart by vrserver pid. On change,
    // tear the VR instances down (dead session); the feed loop
    // recreates them when a vrserver is present again.
    private void CheckSteamVr()
    {
        if (!_vr) return;
        int pid = 0;
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("vrserver"))
        {
            // FORK: lowest pid, deterministically — enumeration order
            // is not stable when more than one vrserver exists.
            if (pid == 0 || p.Id < pid) pid = p.Id;
            p.Dispose();
        }
        if (pid == _vrserverPid) { _pendingVrserverPid = -1; return; }
        bool first = _vrserverPid == -1;
        if (!first && pid != _pendingVrserverPid)
        {
            _pendingVrserverPid = pid;
            return; // one tick is not proof; confirm on the next
        }
        _pendingVrserverPid = -1;
        _vrserverPid = pid;
        if (first) return;
        OverlayLog.Write(pid == 0
            ? "SteamVR closed — VR overlays torn down."
            : "SteamVR (re)started — VR overlays will be recreated.");
        for (int anchor = 0; anchor < 3; anchor++)
        {
            _vrOverlays[anchor]?.Shutdown();
            _vrOverlays[anchor] = null;
        }
    }

    private static OpenVROverlay CreateVrOverlay(int anchor)
    {
        var vr = new OpenVROverlay(anchor);
        // FORK (feed-overlay): don't block the feed-reader thread; the
        // desktop form can now run alongside the VR overlays.
        Task.Run(() => vr.ImageLoop());
        return vr;
    }

    // FORK: desktop frame pixels (straight RGBA) into a GDI+ bitmap
    // (premultiplied BGRA) for Form1. Replaces the old PNG round-trip.
    private static Bitmap BitmapFromFrame(FeedFrame frame)
    {
        var bmp = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppPArgb);
        var data = bmp.LockBits(
            new Rectangle(0, 0, frame.Width, frame.Height),
            ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        try
        {
            var row = new byte[frame.Width * 4];
            for (int y = 0; y < frame.Height; y++)
            {
                int src = y * frame.Width * 4;
                for (int x = 0; x < frame.Width; x++)
                {
                    int s = src + x * 4, d = x * 4;
                    byte r = frame.Pixels[s], g = frame.Pixels[s + 1],
                         b = frame.Pixels[s + 2], a = frame.Pixels[s + 3];
                    if (a == 255)
                    {
                        row[d] = b; row[d + 1] = g; row[d + 2] = r; row[d + 3] = 255;
                    }
                    else
                    {
                        row[d] = (byte)(b * a / 255);
                        row[d + 1] = (byte)(g * a / 255);
                        row[d + 2] = (byte)(r * a / 255);
                        row[d + 3] = a;
                    }
                }
                System.Runtime.InteropServices.Marshal.Copy(
                    row, 0, IntPtr.Add(data.Scan0, y * data.Stride), row.Length);
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
    }

    // FORK (feed-overlay): routes rendered feed frames (see FeedRenderer) to the
    // desktop form / VR overlay. Each target renders its own frame from its
    // own settings (font / max entries / show-original differ per anchor),
    // so a frame is rendered once per enabled target, not once total.

    private void SendFeed(FeedPipeState state)
    {
        _lastState = state;
        // FORK: the engine is stopped — hide everything and render
        // nothing. The host pushes this frame on Stop, and while stopped,
        // so a typed message or a settings tweak can't pop an overlay open.
        if (!state.Config.Running)
        {
            if (_desktop && _form != null) _form.HideDesktopOverlay();
            if (_vr)
                foreach (var vr in _vrOverlays) vr?.HideFeed();
            Console.WriteLine("Engine stopped — overlays hidden.");
            return;
        }
        if (_desktop && _form != null)
        {
            // FORK: per-target isolation — a desktop render failure
            // must not starve the VR anchors of every later frame
            // (and vice versa below). One throw used to abort the
            // whole SendFeed, freezing every panel on stale lines
            // while the host feed kept updating.
            try
            {
                if (state.Config.DesktopOverlay)
                {
                    // FORK: the desktop frame shrinks to content (see
                    // FeedRenderer) — short text gets a narrow window — and
                    // its background is translucent (120) so the overlay is
                    // see-through while the text stays opaque.
                    var frame = FeedRenderer.DrawFeedToFrame(state, state.Config.Desktop, shrinkToContent: true, backgroundAlpha: 120);
                    _form.SetFeedImage(BitmapFromFrame(frame), state.Config.Desktop.DisplayDurationSec);
                }
                else
                {
                    _form.DisableDesktopOverlay();
                }
            }
            catch (Exception e)
            {
                OverlayLog.Write($"Desktop feed render failed: {e}");
            }
        }
        // FORK: one VR overlay per enabled anchor. Instances are created
        // lazily and hidden (never destroyed) when their anchor is off.
        // FORK: no vrserver, no VR routing — instances are created when
        // SteamVR appears (see CheckSteamVr), desktop is unaffected.
        if (_vr && _vrserverPid != 0)
        {
            for (int anchor = 0; anchor < 3; anchor++)
            {
                // FORK: per-anchor isolation, same reason as desktop.
                try
                {
                    if (state.Config.IsEnabled(anchor))
                    {
                        if (_vrOverlays[anchor] == null)
                        {
                            try { _vrOverlays[anchor] = CreateVrOverlay(anchor); }
                            catch (Exception e)
                            {
                                // SteamVR still starting; the feed loop
                                // retries while the anchor has no instance.
                                OverlayLog.Write($"VR overlay creation failed (anchor {anchor}): {e}");
                                continue;
                            }
                        }
                        var cfg = state.Config.ForAnchor(anchor);
                        // FORK: shrink to content like the desktop overlay,
                        // so the frame doesn't take up space it doesn't need.
                        // OpenVROverlay scales the physical width with the
                        // texture, so the text size stays the same.
                        // FORK: render to a frame for the GPU texture path
                        // (D3D11, updated in place) with a file fallback.
                        var frame = FeedRenderer.DrawFeedToFrame(state, cfg, shrinkToContent: true);
                        _vrOverlays[anchor]!.ShowFeed(frame, cfg, state.Config.PositionFor(anchor));
                    }
                    else
                    {
                        _vrOverlays[anchor]?.HideFeed();
                    }
                }
                catch (Exception e)
                {
                    OverlayLog.Write($"VR feed render failed (anchor {anchor}): {e}");
                }
            }
        }

        Console.WriteLine("Feed frame received!");
    }



}
