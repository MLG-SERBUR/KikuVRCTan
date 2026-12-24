using System.Drawing;
using System.Windows.Forms;
// FORK: DirectX 11 GPU texture for the VR overlay. The file-based
// SetOverlayFromFile path reloads the texture from disk on every frame,
// which flashes on interim updates. This keeps one fixed-size texture
// and updates its pixels in place (like VRCT's OpenGL texture), so
// SteamVR keeps showing the same overlay and only the pixels change.
// The texture is created once at max size and never resized — a
// SteamVR bug makes D3D11 overlays briefly disappear when submitted
// textures alternate resolutions, so the visible region is set with
// texture bounds instead of recreating the texture.
using Valve.VR;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace KikitanTranslator.Overlay;

public sealed class D3D11OverlayTexture : IDisposable
{
    // FORK: one device for the whole overlay process, shared by the three
    // anchor instances. D3D11CreateDevice needs no window (no swap chain)
    // since we only create textures, never present.
    private static ID3D11Device? _device;
    private static ID3D11DeviceContext? _context;
    private static readonly object _deviceLock = new();
    // FORK: the immediate context is not thread-safe — the three anchor
    // loops share it, so uploads serialize on this lock.
    private static readonly object _contextLock = new();
    private static bool _deviceFailed;

    private readonly ID3D11Texture2D _texture;
    private readonly int _textureWidth;
    private readonly int _textureHeight;
    private bool _disposed;

    public bool IsValid => _texture != null && !_disposed;

    public D3D11OverlayTexture(int maxWidth, int maxHeight)
    {
        _textureWidth = maxWidth;
        _textureHeight = maxHeight;
        EnsureDevice();
        if (_device == null) throw new InvalidOperationException("D3D11 device unavailable.");
        _texture = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)maxWidth,
            Height = (uint)maxHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.R8G8B8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.Write,
            MiscFlags = ResourceOptionFlags.None,
        });
    }

    private static void EnsureDevice()
    {
        if (_device != null || _deviceFailed) return;
        lock (_deviceLock)
        {
            if (_device != null || _deviceFailed) return;
            try
            {
                D3D11.D3D11CreateDevice(
                    null,
                    DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport,
                    null,
                    out _device,
                    out _context);
            }
            catch (Exception e)
            {
                Console.WriteLine($"D3D11 device creation failed: {e.Message}");
                _deviceFailed = true;
            }
            if (_device == null) _deviceFailed = true;
        }
    }

    public static bool IsAvailable
    {
        get
        {
            EnsureDevice();
            return _device != null;
        }
    }

    /// <summary>
    /// FORK: upload RGBA pixels into the top-left of the fixed texture.
    /// rowBytes is the source row pitch (may exceed width*4). Returns
    /// the used region as (uMax, vMax) fractions for the texture bounds,
    /// so SteamVR shows only the content, not the whole texture.
    /// </summary>
    public (float UMax, float VMax) Upload(byte[] rgbaPixels, int width, int height, int rowBytes)
    {
        if (_context == null) throw new InvalidOperationException("D3D11 device unavailable.");
        if (width > _textureWidth || height > _textureHeight)
            throw new ArgumentOutOfRangeException("Content larger than the fixed texture.");
        if (rgbaPixels.Length < (height - 1) * rowBytes + width * 4)
            throw new ArgumentException("Pixel buffer too small for the given dimensions.");

        lock (_contextLock)
        {
            var mapped = _context.Map(_texture, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
            try
            {
                // FORK: both pitches can exceed width*4 (alignment), so copy
                // row by row into the top-left.
                for (int y = 0; y < height; y++)
                {
                    var dst = IntPtr.Add(mapped.DataPointer, (int)(y * mapped.RowPitch));
                    System.Runtime.InteropServices.Marshal.Copy(rgbaPixels, y * rowBytes, dst, width * 4);
                }
            }
            finally
            {
                _context.Unmap(_texture, 0);
            }
        }
        return ((float)width / _textureWidth, (float)height / _textureHeight);
    }

    /// <summary>
    /// FORK: the OpenVR texture struct for this GPU texture. The handle
    /// is the same every frame — only the pixels change.
    /// </summary>
    public Texture_t ToTextureT() => new()
    {
        handle = _texture.NativePointer,
        eType = ETextureType.DirectX,
        eColorSpace = EColorSpace.Auto,
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _texture.Dispose();
    }
}
