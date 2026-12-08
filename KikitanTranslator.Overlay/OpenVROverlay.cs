using Valve.VR;
using Application = OVRSharp.Application;

namespace KikitanTranslator.Overlay;

public class ImageData
{
    public MemoryStream image;
    public int time;
}

public class OpenVROverlay : Application
{
    private OVRSharp.Overlay overlay;
    private List<ImageData> images;

    private float overlayDistance = -1.5f;
    private float verticalOffset = -0.55f;

    // FORK (feed-overlay): 0=HMD, 1=left hand, 2=right hand. Fixed per
    // instance — one instance per enabled anchor. Feed display state.
    private readonly int _anchor;
    private readonly object _feedLock = new();
    private SkiaSharp.SKBitmap? _pendingFeedBitmap;
    private FeedPipeAnchorConfig? _pendingFeedConfig;
    private (double X, double Y, double Z) _pendingFeedPosition;
    private DateTime _legacyHideAt = DateTime.MinValue;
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

        images = new List<ImageData>();
    }

    /// <summary>
    /// FORK (feed-overlay): queue a freshly rendered feed frame. Displayed
    /// persistently (no auto-hide); replaces any previous feed frame.
    /// Takes ownership of the bitmap.
    /// </summary>
    public void ShowFeed(SkiaSharp.SKBitmap bitmap, FeedPipeAnchorConfig anchor, (double X, double Y, double Z) position)
    {
        lock (_feedLock)
        {
            _pendingFeedBitmap?.Dispose();
            _pendingFeedBitmap = bitmap;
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
            _pendingFeedBitmap?.Dispose();
            _pendingFeedBitmap = null;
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

        if (_anchor == 1 || _anchor == 2)
        {
            var role = _anchor == 1 ? ETrackedControllerRole.LeftHand : ETrackedControllerRole.RightHand;
            uint hand = system.GetTrackedDeviceIndexForControllerRole(role);
            if (hand != OpenVR.k_unTrackedDeviceIndexInvalid)
            {
                device = hand;
                x = 0f;
                y = 0.14f;
                z = -0.24f;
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

        HmdMatrix34_t overlayTransform = new HmdMatrix34_t
        {
            m0 = 1, m1 = 0, m2 = 0, m3 = x,
            m4 = 0, m5 = 1, m6 = 0, m7 = y,
            m8 = 0, m9 = 0, m10 = 1, m11 = z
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
    private bool TryShowGpuTexture(SkiaSharp.SKBitmap bitmap)
    {
        // FORK: the texture is fixed at this anchor's max width setting
        // (height stays the max canvas height, 1500). If the user changes
        // the max width, the texture is recreated once — a settings change,
        // not a per-frame resize, so it doesn't hit the SteamVR
        // alternating-resolution bug.
        int maxWidth = Math.Clamp(_feedConfig?.MaxWidthPx ?? 2000, 400, 4000);
        if (_gpuTexture == null || !_gpuTexture.IsValid || _gpuTextureWidth != maxWidth)
        {
            _gpuTexture?.Dispose();
            _gpuTexture = null;
            _gpuTextureWidth = 0;
            if (D3D11OverlayTexture.IsAvailable)
            {
                try
                {
                    _gpuTexture = new D3D11OverlayTexture(maxWidth, 1500);
                    _gpuTextureWidth = maxWidth;
                }
                catch (Exception e)
                {
                    Console.WriteLine($"GPU texture creation failed: {e.Message}");
                    _gpuTexture = null;
                }
            }
        }
        if (_gpuTexture == null || !_gpuTexture.IsValid) return false;
        try
        {
            var pixels = bitmap.GetPixelSpan().ToArray();
            var (uMax, vMax) = _gpuTexture.Upload(pixels, bitmap.Width, bitmap.Height, bitmap.RowBytes);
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
            overlay.SetTexture(_gpuTexture.ToTextureT());
            return true;
        }
        catch (Exception e)
        {
            Console.WriteLine($"GPU texture upload failed: {e.Message}");
            return false;
        }
    }

    public void AddToQueue(MemoryStream data, int time)
    {
        images.Add(new ImageData { image = data, time = time });
    }

    public void ImageLoop()
    {
        // FORK (feed-overlay): restructured loop. Transforms update every tick
        // (required for hand tracking); feed frames display persistently; the
        // legacy single-message path keeps its timed show/hide via deadlines.
        // FORK: one temp file per anchor — the three instances used to share
        // one path and overwrite each other's texture mid-read.
        string fileName = Path.Combine(Path.GetTempPath(), $"kikitan_overlay_{_anchor}.png");

        while (true)
        {
            UpdateOverlayTransforms();

            SkiaSharp.SKBitmap? feed = null;
            FeedPipeAnchorConfig? feedConfig = null;
            (double X, double Y, double Z) feedPosition = default;
            lock (_feedLock)
            {
                feed = _pendingFeedBitmap;
                _pendingFeedBitmap = null;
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
                        using (var image = SkiaSharp.SKImage.FromBitmap(feed))
                        using (var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100))
                        using (var fs = new FileStream(fileName, FileMode.Create, FileAccess.Write))
                            data.SaveTo(fs);
                        overlay.SetTextureFromFile(fileName);
                    }
                    _feedActive = true;
                    _legacyHideAt = DateTime.MinValue;
                }
                catch (Exception e)
                {
                    Console.WriteLine($"Feed display failed: {e.Message}");
                }
                finally
                {
                    feed.Dispose();
                }
            }
            else if (!_feedActive && images.Count > 0)
            {
                try
                {
                    using (Image image = Image.FromStream(images[0].image))
                        image.Save(fileName);

                    overlay.WidthInMeters = 0.8f;
                    overlay.Alpha = 0.8f;
                    overlay.Show();
                    overlay.SetTextureFromFile(fileName);
                    _legacyHideAt = DateTime.Now.AddMilliseconds(images[0].time);
                }
                catch (Exception e)
                {
                    Console.WriteLine($"Legacy overlay display failed: {e.Message}");
                }

                images.RemoveAt(0);
            }

            if (!_feedActive && _legacyHideAt != DateTime.MinValue
                && DateTime.Now >= _legacyHideAt && images.Count == 0)
            {
                Console.WriteLine("Hiding overlay...");
                overlay.Hide();
                _legacyHideAt = DateTime.MinValue;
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

            Thread.Sleep(16);
        }
    }
}