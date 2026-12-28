using System.Diagnostics;

namespace KikitanTranslator.Overlay;

// VR overlay entry, run as second process of the main exe
// (KikuVRCTan.exe --overlay --parent-pid N) so it shares the main
// app's self-contained runtime. No separate overlay exe: the
// framework-dependent overlay borrowing the flat runtime via
// DOTNET_ROOT never worked (framework lookup wants shared/ layout).
internal static class OverlayProgram
{
    // Held for process lifetime; second --overlay launch exits.
    private static Mutex? _mutex;

    public static void Run(string[] args)
    {
        _mutex = new Mutex(true, "KikuVRCTan-overlay", out bool createdNew);
        if (!createdNew) return;

        int parentPid = 0;
        for (int i = 0; i + 1 < args.Length; i++)
            if (args[i] == "--parent-pid") int.TryParse(args[i + 1], out parentPid);

        if (parentPid > 0)
        {
            Task.Run(() =>
            {
                try
                {
                    using var parent = Process.GetProcessById(parentPid);
                    parent.WaitForExit();
                }
                catch { /* parent already gone */ }
                Environment.Exit(0);
            });
        }

        Console.OutputEncoding = System.Text.Encoding.UTF8;
        OverlayLog.Write("Overlay process started.");

        var server = new OverlayServer();
        server.StartOpenVR();
        Thread.Sleep(Timeout.Infinite);
    }
}
