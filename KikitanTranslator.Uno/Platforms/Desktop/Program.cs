// FORK (feed-overlay): Linux entry point for the Uno Skia Desktop head
// (net10.0-desktop, X11; KDE Wayland runs it via XWayland). The Windows
// head generates its own entry point; this file only compiles into the
// desktop head (Uno single-project Platforms/ convention).

using Uno.UI.Hosting;

namespace KikitanTranslator.Uno;

internal static class Program
{
    [STAThread]
    public static async Task Main(string[] args)
    {
        var host = UnoPlatformHostBuilder.Create()
            .App(() => new App())
            .UseX11(x11 =>
            {
                // NVIDIA's Linux driver can abort during Uno's Vulkan/GL
                // teardown. The separate OpenXR overlay still uses Vulkan.
                if (File.Exists("/proc/driver/nvidia/version"))
                    x11.ForceRenderingBackend(X11RenderingBackend.Software);
            })
            .Build();

        await host.RunAsync();
    }
}
