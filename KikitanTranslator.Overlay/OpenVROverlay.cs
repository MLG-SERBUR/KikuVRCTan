using System.Drawing;
using System.Windows.Forms;
using Valve.VR;
using Application = OVRSharp.Application;

namespace KikitanTranslator.Overlay;

public class OpenVROverlay : Application
{
    private OVRSharp.Overlay overlay;

    private float overlayDistance = -1.5f;
    private float verticalOffset = -0.55f;

    // FORK (feed-overlay): 0=HMD, 1=left hand, 2=right hand. Fixed per
    // instance — one instance per enabled anchor. Feed display state.
    private readonly int _anchor;
    private readonly object _feedLock = new();
    private FeedFrame? _pendingFeedFrame;
    private FeedPipeAnchorConfig? _pendingFeedConfig;
    private (double X, double Y, double Z) _pendingFeedPosition;
    private bool _feedActive;
    // FORK (feed-overlay): VRCT-like display duration + fadeout.
    private FeedPipeAnchorConfig? _feedConfig;
    private (double X, double Y, double Z) _feedPosition;
    private DateTime _feedHideAt = DateTime.MaxValue;
    private float _baseAlpha = 0.85f;
    // FORK: GPU texture path (D3D11). One fixed-size texture per anchor,
    // updated in place — never resized, never reloaded from a file.
    private D3D11OverlayTexture? _gpuTexture;
    private int _gpuTextureWidth;
    private int _gpuTextureHeight;
    // FORK: set when SteamVR closes/restarts — the loop exits and the
    // instance is discarded; OverlayServer creates a fresh one against
    // the new vrserver.
    private volatile bool _stopped;

    // FORK: one instance per anchor (0=HMD, 1=left, 2=right); each gets
    // its own overlay key, so several anchors can show at once.
    public OpenVROverlay(int anchor = 0) : base(ApplicationType.Overlay)
    {
        _anchor = Math.Clamp(anchor, 0, 2);
        Console.WriteLine("Starting overlay...");

        var (key, name) = _anchor switch
        {
            1 => ("kikitan-overlay-left", "Kikitan Overlay (Left)"),
            2 => ("kikitan-overlay-right", "Kikitan Overlay (Right)"),
            _ => ("kikitan-overlay-hmd", "Kikitan Overlay (HMD)"),
        };
        overlay = new OVRSharp.Overlay(key, name);

        overlay.WidthInMeters = 0.8f;
        overlay.Alpha = 0.8f;
        overlay.SetFlag(VROverlayFlags.IsPremultiplied, false);
        overlay.SetFlag(VROverlayFlags.SendVRSmoothScrollEvents, false);

    }

    /// <summary>
    /// FORK (feed-overlay): queue a freshly rendered feed frame. Displayed
    /// persistently (no auto-hide); replaces any previous feed frame.
    /// </summary>
    public void ShowFeed(FeedFrame frame, FeedPipeAnchorConfig anchor, (double X, double Y, double Z) position)
    {
        lock (_feedLock)
        {
            _pendingFeedFrame = frame;
            _pendingFeedConfig = anchor;
            _pendingFeedPosition = position;
        }
    }

    /// <summary>
    /// FORK (feed-overlay): hide this anchor's overlay (its anchor was
    /// disabled). The loop keeps running; a later ShowFeed re-shows it.
    /// </summary>
    public void HideFeed()
    {
        lock (_feedLock)
        {
            _pendingFeedFrame = null;
            _pendingFeedConfig = null;
            _pendingFeedPosition = default;
        }
        _feedActive = false;
        overlay.Hide();
    }

    private void UpdateOverlayTransforms()
    {
        var system = OpenVR.System;
        if (system == null)
        {
            Console.WriteLine("OpenVR system not initialized.");
            return;
        }

        // FORK (feed-overlay): anchor presets. Hand anchors fall back to HMD
        // when the controller isn't tracked.
        uint device = OpenVR.k_unTrackedDeviceIndex_Hmd;
        float x = 0f, y = verticalOffset, z = overlayDistance;
        // FORK: hand preset matches VRCT's default large-log placement
        // (getLeftHandBaseMatrix/getRightHandBaseMatrix): panel tilted
        // on the wrist/forearm, not upright in front of the controller.
        // VRCT translation is (x_pos*z_pos, y_pos*z_pos, -z_pos) with
        // x_pos ±0.3, y_pos 0.1, z_pos -0.31; rotation is Euler
        // (-65, ±165, ±115) degrees, R = Rz*Ry*Rx.
        float rotX = 0f, rotY = 0f, rotZ = 0f;

        if (_anchor == 1 || _anchor == 2)
        {
            var role = _anchor == 1 ? ETrackedControllerRole.LeftHand : ETrackedControllerRole.RightHand;
            uint hand = system.GetTrackedDeviceIndexForControllerRole(role);
            if (hand != OpenVR.k_unTrackedDeviceIndexInvalid)
            {
                device = hand;
                float side = _anchor == 1 ? 1f : -1f;
                x = -0.093f * side;
                y = -0.031f;
                z = 0.31f;
                rotX = -65f;
                rotY = 165f * side;
                rotZ = 115f * side;
            }
        }

        if (device == OpenVR.k_unTrackedDeviceIndex_Hmd)
            x = system.GetEyeToHeadTransform(EVREye.Eye_Left).m3;

        // FORK (feed-overlay): this instance's own position offset,
        // relative to its anchor.
        if (_feedConfig != null)
        {
            var (px, py, pz) = _feedPosition;
            x += (float)px;
            y += (float)py;
            z += (float)pz;
        }

        // FORK: R = Rz*Ry*Rx, VRCT's euler_to_rotation_matrix order.
        double phi = rotX * Math.PI / 180, theta = rotY * Math.PI / 180, psi = rotZ * Math.PI / 180;
        double cx = Math.Cos(phi), sx = Math.Sin(phi);
        double cy = Math.Cos(theta), sy = Math.Sin(theta);
        double cz = Math.Cos(psi), sz = Math.Sin(psi);
        HmdMatrix34_t overlayTransform = new HmdMatrix34_t
        {
            m0 = (float)(cz * cy), m1 = (float)(cz * sy * sx - sz * cx), m2 = (float)(cz * sy * cx + sz * sx), m3 = x,
            m4 = (float)(sz * cy), m5 = (float)(sz * sy * sx + cz * cx), m6 = (float)(sz * sy * cx - cz * sx), m7 = y,
            m8 = (float)(-sy), m9 = (float)(cy * sx), m10 = (float)(cy * cx), m11 = z
        };

        var err = OpenVR.Overlay.SetOverlayTransformTrackedDeviceRelative(
            overlay.Handle, device, ref overlayTransform);

        if (err != EVROverlayError.None)
        {
            Console.WriteLine($"Overlay transform error: {err}");
        }
    }

    /// <summary>
    /// FORK: upload the frame to the fixed D3D11 texture and hand SteamVR
    /// the same texture handle. Returns false when D3D11 is unavailable so
    /// the caller falls back to the file path.
    /// </summary>
    private bool TryShowGpuTexture(FeedFrame frame)
    {
        // FORK: the texture is fixed at this anchor's max width setting.
        // Height starts at 1500 and only grows (next power of two) when
        // a taller frame arrives — big fonts, many entries. Grow-only,
        // never per-frame resize, so it doesn't hit the SteamVR
        // alternating-resolution bug. A max-width settings change also
        // recreates it once, keeping the height. Frames taller than
        // D3D11's 16384 texture limit use the file fallback.
        if (frame.Height > 16384) return false;
        int maxWidth = Math.Clamp(_feedConfig?.MaxWidthPx ?? 2000, 400, 4000);
        int neededHeight = Math.Max(1500, _gpuTextureHeight);
        while (neededHeight < frame.Height)
            neededHeight *= 2;
        // FORK: build the replacement texture first and dispose the old
        // one only after SteamVR holds the new handle. Disposing first
        // left SteamVR sampling a dead texture across a max-width
        // change — panels flipping over stale lines until the overlay
        // process restarted.
        D3D11OverlayTexture? replacement = null;
        if (_gpuTexture == null || !_gpuTexture.IsValid
            || _gpuTextureWidth != maxWidth || _gpuTextureHeight < frame.Height)
        {
            if (D3D11OverlayTexture.IsAvailable)
            {
                try
                {
                    replacement = new D3D11OverlayTexture(maxWidth, neededHeight);
                }
                catch (Exception e)
                {
                    OverlayLog.Write($"GPU texture creation failed (anchor {_anchor}): {e}");
                }
            }
            if (replacement == null && (_gpuTexture == null || !_gpuTexture.IsValid))
                return false;
        }
        var target = replacement ?? _gpuTexture!;
        try
        {
            var (uMax, vMax) = target.Upload(frame.Pixels, frame.Width, frame.Height, frame.Width * 4);
            // FORK: show only the used region of the fixed texture, so
            // the aspect ratio matches the content (shrink-to-content).
            // DirectX textures are top-down, so the content sits at v 0.
            overlay.TextureBounds = new Valve.VR.VRTextureBounds_t
            {
                uMin = 0f,
                vMin = 0f,
                uMax = uMax,
                vMax = vMax,
            };
            overlay.SetTexture(target.ToTextureT());
            if (replacement != null)
            {
                _gpuTexture?.Dispose();
                _gpuTexture = replacement;
                _gpuTextureWidth = maxWidth;
                _gpuTextureHeight = neededHeight;
                OverlayLog.Write($"GPU texture recreated (anchor {_anchor}): {maxWidth}x{neededHeight}");
            }
            return true;
        }
        catch (Exception e)
        {
            replacement?.Dispose();
            OverlayLog.Write($"GPU texture upload failed (anchor {_anchor}): {e}");
            return false;
        }
    }

    /// <summary>
    /// FORK: tear down for a SteamVR close/restart. Stops the loop,
    /// destroys the overlay, shuts the OpenVR session down. Every step
    /// is best-effort — the session is usually already dead.
    /// </summary>
    public void Shutdown()
    {
        _stopped = true;
        try { overlay.Destroy(); } catch { }
        try { _gpuTexture?.Dispose(); } catch { }
        _gpuTexture = null;
        try { base.Shutdown(); } catch { }
    }

    public void ImageLoop()
    {
        // FORK (feed-overlay): restructured loop. Transforms update every tick
        // (required for hand tracking); feed frames display persistently.
        // (The legacy single-message path was deleted with SkiaSharp.)
        // FORK: one temp file per anchor — the three instances used to share
        // one path and overwrite each other's texture mid-read.
        string fileName = Path.Combine(Path.GetTempPath(), $"kikitan_overlay_{_anchor}.png");

        while (!_stopped)
        {
          // FORK: the loop must never die on a tick exception (transform,
          // hide, alpha against a hiccuping SteamVR) — a dead loop
          // freezes that anchor on stale lines until process restart,
          // with nothing in any log.
          try
          {
            UpdateOverlayTransforms();

            FeedFrame? feed = null;
            FeedPipeAnchorConfig? feedConfig = null;
            (double X, double Y, double Z) feedPosition = default;
            lock (_feedLock)
            {
                feed = _pendingFeedFrame;
                _pendingFeedFrame = null;
                feedConfig = _pendingFeedConfig;
                _pendingFeedConfig = null;
                feedPosition = _pendingFeedPosition;
                _pendingFeedPosition = default;
            }

            if (feed != null)
            {
                try
                {
                    int imgWidth = feed.Width;
                    int imgHeight = feed.Height;

                    if (feedConfig != null)
                    {
                        // FORK: shrink the physical width with the
                        // content (the texture is shrunk to content, so
                        // the fraction is how much of the max width the
                        // text actually uses). The text size stays the
                        // same because the width scales with the texture,
                        // and the overlay stops taking up space it
                        // doesn't need.
                        float frac = feedConfig.MaxWidthPx > 0
                            ? Math.Clamp((float)imgWidth / feedConfig.MaxWidthPx, 0f, 1f)
                            : 1f;
                        overlay.WidthInMeters = Math.Clamp(feedConfig.WidthCm / 100f * frac, 0.2f, 3f);
                        _baseAlpha = Math.Clamp(feedConfig.Opacity / 100f, 0.1f, 1f);
                        _feedConfig = feedConfig;
                        _feedPosition = feedPosition;
                        // FORK (feed-overlay): VRCT-like display duration (0 = always).
                        _feedHideAt = feedConfig.DisplayDurationSec > 0
                            ? DateTime.Now.AddSeconds(feedConfig.DisplayDurationSec)
                            : DateTime.MaxValue;
                    }

                    overlay.Alpha = _baseAlpha;
                    overlay.Show();
                    if (!TryShowGpuTexture(feed))
                    {
                        // FORK: D3D11 unavailable — fall back to the
                        // file path (reloads from disk, may flash).
                        File.WriteAllBytes(fileName, FeedRenderer.EncodePng(feed));
                        overlay.SetTextureFromFile(fileName);
                    }
                    _feedActive = true;
                }
                catch (Exception e)
                {
                    OverlayLog.Write($"Feed display failed (anchor {_anchor}): {e}");
                }
            }
            // FORK (feed-overlay): VRCT-like fadeout once the display duration elapses.
            if (_feedActive)
            {
                var now = DateTime.Now;
                if (now >= _feedHideAt)
                {
                    overlay.Hide();
                    _feedActive = false;
                }
                else if (_feedConfig is { FadeoutDurationSec: > 0 } && _feedHideAt != DateTime.MaxValue)
                {
                    var fadeStart = _feedHideAt.AddSeconds(-_feedConfig.FadeoutDurationSec);
                    if (now >= fadeStart)
                    {
                        double t = (now - fadeStart).TotalSeconds / _feedConfig.FadeoutDurationSec;
                        overlay.Alpha = _baseAlpha * (float)Math.Max(0, 1 - t);
                    }
                }
            }

          }
          catch (Exception e)
          {
              OverlayLog.Write($"Overlay loop tick failed (anchor {_anchor}): {e}");
          }

            Thread.Sleep(16);
        }
    }
}