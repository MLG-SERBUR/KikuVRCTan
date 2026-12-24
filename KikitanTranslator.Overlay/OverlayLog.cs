using System.Drawing;
using System.Windows.Forms;
// FORK: overlay process log. The host launches this process with no
// console, so Console.WriteLine goes nowhere — a wedged overlay
// (frozen lines, flipping panels) left no evidence. Append to
// overlay.log next to the exe instead; truncated at startup past 1MB.

namespace KikitanTranslator.Overlay;

internal static class OverlayLog
{
    private static readonly object Lock = new();
    private static readonly string Path_ =
        Path.Combine(AppContext.BaseDirectory, "overlay.log");

    static OverlayLog()
    {
        try
        {
            if (File.Exists(Path_) && new FileInfo(Path_).Length > 1_000_000)
                File.Delete(Path_);
        }
        catch { /* logging must never take the overlay down */ }
    }

    public static void Write(string message)
    {
        Console.WriteLine(message);
        try
        {
            lock (Lock)
                File.AppendAllText(Path_,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}\n");
        }
        catch { /* logging must never take the overlay down */ }
    }
}
