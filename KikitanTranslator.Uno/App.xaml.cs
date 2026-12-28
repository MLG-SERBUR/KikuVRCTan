using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Uno.Resizetizer;

namespace KikitanTranslator.Uno;

public partial class App : Application
{
    // FORK (feed-overlay): the pipeline, constructed in
    // WindowsStartup.Initialize() from the App constructor, initialized on
    // a background thread after the window shows. MainPage reads it here.
    public static AppEngine? Engine { get; set; }

    // FORK: set by MainPage. ShouldShutdownUpdateCheck says whether
    // Auto-update is Startup + Shutdown with no update queued;
    // ShutdownUpdateCheck performs the check/download.
    public static Func<bool>? ShouldShutdownUpdateCheck { get; set; }
    public static Func<Task>? ShutdownUpdateCheck { get; set; }
    private bool _shutdownCheckDone;

    /// <summary>
    /// Initializes the singleton application object. This is the first line of authored code
    /// executed, and as such is the logical equivalent of main() or WinMain().
    /// </summary>
    public App()
    {
        WindowsStartup.Initialize();
        this.InitializeComponent();
    }

    protected Window? MainWindow { get; private set; }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        MainWindow = new Window();
        // Distinct taskbar identity from overlay window; both explicit.
        if (OperatingSystem.IsWindows())
            TaskbarIdentity.Set(WinRT.Interop.WindowNative.GetWindowHandle(MainWindow),
                "MLG-SERBUR.KikuVRCTan.Main", "KikuVRCTan");
        MainWindow.Closed += (_, _) => Engine?.Dispose();
        // FORK: Startup + Shutdown auto-update: on close, if no update
        // is queued, check and download invisibly — window hides and
        // the engine closes out immediately, download finishes in the
        // background, then the process exits.
        if (MainWindow.AppWindow != null)
        {
            MainWindow.AppWindow.Closing += async (_, e) =>
            {
                if (_shutdownCheckDone || ShutdownUpdateCheck == null
                    || ShouldShutdownUpdateCheck?.Invoke() != true) return;
                e.Cancel = true;
                _shutdownCheckDone = true;
                MainWindow.AppWindow.Hide();
                Engine?.Dispose();
                try { await ShutdownUpdateCheck(); }
                catch { /* a failed check never blocks closing */ }
                MainWindow.Close();
            };
        }

        // FORK: dark title bar. The title bar is drawn by DWM, not WinUI,
        // and Windows defaults it to light; it never follows the app theme
        // on its own (confirmed: microsoft-ui-xaml #9722, and File Explorer
        // opts in the same way). UseDefaultAppMode makes it follow the
        // Windows app-mode setting, so no theme-change handler is needed.
        // Win11 only in practice; the guard covers older Windows.
        if (AppWindowTitleBar.IsCustomizationSupported())
            MainWindow.AppWindow?.TitleBar.PreferredTheme = TitleBarTheme.UseDefaultAppMode;

        // Do not repeat app initialization when the Window already has content,
        // just ensure that the window is active
        if (MainWindow.Content is not Frame rootFrame)
        {
            // Create a Frame to act as the navigation context and navigate to the first page
            rootFrame = new Frame();

            // Place the frame in the current Window
            MainWindow.Content = rootFrame;

            rootFrame.NavigationFailed += OnNavigationFailed;
        }

        if (rootFrame.Content == null)
        {
            // When the navigation stack isn't restored navigate to the first page,
            // configuring the new page by passing required information as a navigation
            // parameter
            rootFrame.Navigate(typeof(MainPage), args.Arguments);
        }

        MainWindow.SetWindowIcon();
        // FORK: title bar shows the short build SHA, like the WinForms host.
        var version = Updater.LocalVersion();
        MainWindow.Title = version.Length >= 7 ? $"KikuVRCTan ({version[..7]})" : "KikuVRCTan";
        // FORK: restore window position/size from window-state.json
        // beside the exe; first run defaults to 980x720.
        RestoreWindowState();
        // Save on close only; Restart to update saves explicitly
        // before Environment.Exit.
        if (MainWindow.AppWindow != null)
            MainWindow.AppWindow.Closing += (_, _) => SaveWindowState();
        // Ensure the current window is active
        MainWindow.Activate();

        // FORK: window first. Engine init (OSC watcher, overlay launch,
        // feed pipe) runs on a background thread; MainPage keeps Start
        // disabled until AppEngine.Initialized fires.
        _ = Task.Run(() => Engine?.Initialize());

        // Desktop overlay hosted in-process (trial): poll once a second
        // for running/enabled/SteamVR state; feed events refresh sooner.
        _desktopOverlay = new DesktopOverlayWindow();
        var timer = MainWindow.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) => { if (Engine != null) _desktopOverlay.Refresh(Engine); };
        timer.Start();
        if (Engine != null)
        {
            Engine.Feed.EntryAdded += _ => MainWindow.DispatcherQueue.TryEnqueue(
                () => { if (Engine != null) _desktopOverlay.Refresh(Engine); });
            // Live (interim) incoming speech refreshes immediately, not
            // on the 1s poll.
            Engine.LiveFeedUpdated += u =>
            {
                if (u.FromDesktop)
                    MainWindow.DispatcherQueue.TryEnqueue(
                        () => { if (Engine != null) _desktopOverlay.Refresh(Engine); });
            };
        }
    }

    private DesktopOverlayWindow? _desktopOverlay;


    // FORK: window position/size persistence, beside the exe like
    // config.json (no AppData).
    private static string WindowStatePath =>
        Path.Combine(AppContext.BaseDirectory, "window-state.json");

    private void RestoreWindowState()
    {
        try
        {
            var parts = File.ReadAllText(WindowStatePath).Split(',');
            if (parts.Length == 4
                && int.TryParse(parts[0], out var x) && int.TryParse(parts[1], out var y)
                && int.TryParse(parts[2], out var w) && int.TryParse(parts[3], out var h)
                && w >= 400 && h >= 300)
            {
                MainWindow?.AppWindow?.MoveAndResize(
                    new Windows.Graphics.RectInt32(x, y, w, h));
                return;
            }
        }
        catch { /* missing/corrupt state: default size below */ }
        MainWindow?.AppWindow?.Resize(new Windows.Graphics.SizeInt32(980, 720));
    }

    internal void SaveWindowState()
    {
        try
        {
            var appWindow = MainWindow?.AppWindow;
            if (appWindow == null) return;
            File.WriteAllText(WindowStatePath,
                $"{appWindow.Position.X},{appWindow.Position.Y}," +
                $"{appWindow.Size.Width},{appWindow.Size.Height}");
        }
        catch { /* state save must never break closing */ }
    }

    /// <summary>
    /// Invoked when Navigation to a certain page fails
    /// </summary>
    /// <param name="sender">The Frame which failed navigation</param>
    /// <param name="e">Details about the navigation failure</param>
    void OnNavigationFailed(object sender, NavigationFailedEventArgs e)
    {
        throw new InvalidOperationException($"Failed to load {e.SourcePageType.FullName}: {e.Exception}");
    }

    /// <summary>
    /// Configures global Uno Platform logging
    /// </summary>
    public static void InitializeLogging()
    {
#if DEBUG
        // Logging is disabled by default for release builds, as it incurs a significant
        // initialization cost from Microsoft.Extensions.Logging setup. If startup performance
        // is a concern for your application, keep this disabled. If you're running on the web or
        // desktop targets, you can use URL or command line parameters to enable it.
        //
        // For more performance documentation: https://platform.uno/docs/articles/Uno-UI-Performance.html

        var factory = LoggerFactory.Create(builder =>
        {
#if __WASM__
            builder.AddProvider(new global::Uno.Extensions.Logging.WebAssembly.WebAssemblyConsoleLoggerProvider());
#elif __IOS__
            builder.AddProvider(new global::Uno.Extensions.Logging.OSLogLoggerProvider());

            // Log to the Visual Studio Debug console
            builder.AddConsole();
#else
            builder.AddConsole();
#endif

            // Exclude logs below this level
            builder.SetMinimumLevel(LogLevel.Information);

            // Default filters for Uno Platform namespaces
            builder.AddFilter("Uno", LogLevel.Warning);
            builder.AddFilter("Windows", LogLevel.Warning);
            builder.AddFilter("Microsoft", LogLevel.Warning);

            // Generic Xaml events
            // builder.AddFilter("Microsoft.UI.Xaml", LogLevel.Debug );
            // builder.AddFilter("Microsoft.UI.Xaml.VisualStateGroup", LogLevel.Debug );
            // builder.AddFilter("Microsoft.UI.Xaml.StateTriggerBase", LogLevel.Debug );
            // builder.AddFilter("Microsoft.UI.Xaml.UIElement", LogLevel.Debug );
            // builder.AddFilter("Microsoft.UI.Xaml.FrameworkElement", LogLevel.Trace );

            // Layouter specific messages
            // builder.AddFilter("Microsoft.UI.Xaml.Controls", LogLevel.Debug );
            // builder.AddFilter("Microsoft.UI.Xaml.Controls.Layouter", LogLevel.Debug );
            // builder.AddFilter("Microsoft.UI.Xaml.Controls.Panel", LogLevel.Debug );

            // builder.AddFilter("Windows.Storage", LogLevel.Debug );

            // Binding related messages
            // builder.AddFilter("Microsoft.UI.Xaml.Data", LogLevel.Debug );
            // builder.AddFilter("Microsoft.UI.Xaml.Data", LogLevel.Debug );

            // Binder memory references tracking
            // builder.AddFilter("Uno.UI.DataBinding.BinderReferenceHolder", LogLevel.Debug );

            // DevServer and HotReload related
            // builder.AddFilter("Uno.UI.RemoteControl", LogLevel.Information);

            // Debug JS interop
            // builder.AddFilter("Uno.Foundation.WebAssemblyRuntime", LogLevel.Debug );
        });

        global::Uno.Extensions.LogExtensionPoint.AmbientLoggerFactory = factory;

#if HAS_UNO
        global::Uno.UI.Adapter.Microsoft.Extensions.Logging.LoggingAdapter.Initialize();
#endif
#endif
    }
}
