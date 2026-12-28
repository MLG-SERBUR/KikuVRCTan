using System.Diagnostics;

namespace KikitanTranslator.Overlay;

static class Program
{
    static void Main()
    {
        if (Process.GetProcessesByName("KikuVRCTan.Overlay").Length > 1)
        {
            Console.WriteLine("Another overlay is running!");

            return;
        }

        Task.Run(() =>
        {
            while (true)
                if (Process.GetProcessesByName("KikitanTranslator.Photino").Length == 0
                    && Process.GetProcessesByName("KikuVRCTan").Length == 0)
                {
                    Console.WriteLine("Kikitan is not running!");

                    Environment.Exit(0);
                }
        });

        Console.OutputEncoding = System.Text.Encoding.UTF8;
        OverlayLog.Write("Overlay process started.");

        var server = new OverlayServer();

        // Unconditional — OverlayServer watches for vrserver and
        // creates VR overlays when SteamVR opens, whenever that is.
        // The desktop overlay lives in the main app (raw Win32).
        server.StartOpenVR();

        // No window, no message loop: the feed reader and VR overlays
        // run on background threads. Park the main thread; the host
        // watcher above exits the process when the main app closes.
        Thread.Sleep(Timeout.Infinite);
    }
}
