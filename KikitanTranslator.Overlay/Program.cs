using System.Drawing;
using System.Windows.Forms;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace KikitanTranslator.Overlay;

static class Program
{
    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
    
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
    
    [STAThread]
    public static void Run()
    {
        if (Process.GetProcessesByName("KikuVRCTan.Overlay").Length > 1)
        {
            Console.WriteLine("Another overlay is running!");
            
            return;
        }
        
        Task.Run(() =>
        {
            while (true)
                // FORK (feed-overlay): also stay alive under the Uno host.
                // (Was WinForms before the Uno migration; the host exe is
                // KikuVRCTan.exe.)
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

        // FORK: unconditional — OverlayServer watches for vrserver and
        // creates VR overlays when SteamVR opens, whenever that is.
        server.StartOpenVR();
        
        RECT rect;
        if (Screen.PrimaryScreen != null)
        {
            // FORK: the desktop overlay is a normal window now, not
            // fullscreen: 1280x720 centered on the primary monitor.
            const int w = 1280, h = 720;
            var screen = Screen.PrimaryScreen.Bounds;
            Rectangle bounds = new((screen.Width - w) / 2, (screen.Height - h) / 2, w, h);
            System.Windows.Forms.Application.EnableVisualStyles();
            System.Windows.Forms.Application.SetCompatibleTextRenderingDefault(false);

            var form = new Form1(bounds);
            server.StartForm(form);
            
            System.Windows.Forms.Application.Run(form);
        }
    }
}