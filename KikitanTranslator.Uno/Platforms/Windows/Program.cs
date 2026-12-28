using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace KikitanTranslator.Uno;

// Custom Main (DISABLE_XAML_GENERATED_MAIN) so --overlay branches
// before Uno/WinUI and the single-instance mutex: same exe, second
// process, VR overlay only, sharing the self-contained runtime.
internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Contains("--overlay"))
        {
            KikitanTranslator.Overlay.OverlayProgram.Run(args);
            return;
        }

        global::WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(
                DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            var app = new App();
        });
    }
}
