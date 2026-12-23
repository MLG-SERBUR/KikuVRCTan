// FORK (linux): Linux overlay process — desktop window (X11) plus
// OpenXR overlay session (WiVRn), fed by the file-backed feed MMF.
// Mirrors the Windows overlay process: single instance, exits when
// the host goes away, polls the feed every 250ms.

using System.Diagnostics;

namespace KikitanTranslator.Overlay.Linux;

internal static class Program
{
    private static void Main()
    {
        if (Process.GetProcessesByName("KikuVRCTan.Overlay").Length > 1)
        {
            Console.WriteLine("Another overlay is running!");
            return;
        }

        Console.OutputEncoding = System.Text.Encoding.UTF8;
        OverlayLog.Write("Linux overlay process started.");

        using var desktop = new DesktopWindow();
        using var vr = new OpenXrOverlay();
        var reader = new FeedPipeReader();
        var anchors = new[] { new AnchorState(), new AnchorState(), new AnchorState() };
        FeedPipeState? lastState = null;
        var nextFeedPoll = DateTime.MinValue;
        var nextHostCheck = DateTime.MinValue;

        while (true)
        {
            try
            {
                if (DateTime.Now >= nextHostCheck)
                {
                    nextHostCheck = DateTime.Now.AddSeconds(2);
                    if (Process.GetProcessesByName("KikuVRCTan").Length == 0)
                    {
                        OverlayLog.Write("Host not running; overlay exiting.");
                        return;
                    }
                }

                if (DateTime.Now >= nextFeedPoll)
                {
                    nextFeedPoll = DateTime.Now.AddMilliseconds(250);
                    var state = reader.Read();
                    if (state != null)
                    {
                        lastState = state;
                        ApplyState(state, desktop, anchors);
                    }
                }

                desktop.Tick();
                vr.Tick(anchors);
                // OpenXR WaitFrame paces the loop while a session runs;
                // without one, don't spin.
                if (!vr.SessionRunning) Thread.Sleep(16);
            }
            catch (Exception e)
            {
                // FORK: one bad tick must not kill the overlay.
                OverlayLog.Write($"Overlay loop tick failed: {e}");
                Thread.Sleep(250);
            }
        }
    }

    // FORK: route one feed frame to desktop + VR anchors, mirroring
    // OverlayServer.SendFeed on Windows (per-target isolation included).
    private static void ApplyState(FeedPipeState state, DesktopWindow desktop,
        AnchorState[] anchors)
    {
        if (!state.Config.Running)
        {
            desktop.HideDesktopOverlay();
            foreach (var anchor in anchors)
            {
                anchor.Enabled = false;
                anchor.Frame = null;
            }
            return;
        }

        try
        {
            if (state.Config.DesktopOverlay)
            {
                var frame = FeedRenderer.DrawFeedToFrame(state, state.Config.Desktop,
                    shrinkToContent: true, backgroundAlpha: 120);
                desktop.SetFeedImage(frame, state.Config.Desktop.DisplayDurationSec);
            }
            else
            {
                desktop.DisableDesktopOverlay();
            }
        }
        catch (Exception e)
        {
            OverlayLog.Write($"Desktop feed render failed: {e}");
        }

        for (int i = 0; i < 3; i++)
        {
            var anchor = anchors[i];
            anchor.Enabled = state.Config.IsEnabled(i);
            if (!anchor.Enabled)
            {
                anchor.Frame = null;
                continue;
            }
            try
            {
                var cfg = state.Config.ForAnchor(i);
                anchor.Frame = FeedRenderer.DrawFeedToFrame(state, cfg, shrinkToContent: true);
                anchor.Config = cfg;
                anchor.Position = state.Config.PositionFor(i);
                anchor.BaseAlpha = Math.Clamp(cfg.Opacity / 100f, 0.1f, 1f);
                anchor.HideAt = cfg.DisplayDurationSec > 0
                    ? DateTime.Now.AddSeconds(cfg.DisplayDurationSec)
                    : DateTime.MaxValue;
                anchor.Version++;
            }
            catch (Exception e)
            {
                OverlayLog.Write($"VR feed render failed (anchor {i}): {e}");
            }
        }
    }
}
