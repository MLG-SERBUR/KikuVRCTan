using System;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows.Forms;
using Microsoft.Win32;

namespace KikitanTranslator.DeskBand
{
    // Taskbar DeskBand prototype (taskbar-deskband branch).
    //
    // Windows 11 removed DeskBands; ExplorerPatcher's Windows 10
    // taskbar restores them. The band reserves real taskbar space and
    // shows the latest incoming entry from the host's kiku-feed
    // channel: original over translation when the desktop overlay's
    // show-original setting is on, translation only otherwise.
    //
    // This DLL loads into Explorer. Everything here is defensive:
    // no exceptions escape COM entry points, no work beyond a 200ms
    // poll of a memory-mapped file and text painting.

    [ComVisible(true)]
    [Guid(ClassId)]
    [ProgId("KikitanTranslator.DeskBand")]
    public sealed class KikuDeskBand : IDeskBand2, IObjectWithSite, IPersistStream, IInputObject
    {
        internal const string ClassId = "215a1535-1691-4ef3-b08e-fe86b5e5f4c1";
        private const string DeskBandCategory = "{00021492-0000-0000-C000-000000000046}";

        private readonly BandControl _control = new BandControl();
        private object? _site;

        public KikuDeskBand() => Log("ctor");

        // Prototype diagnostics: which COM calls Explorer makes, and
        // where it stops. Remove once the band is proven.
        internal static void Log(string message)
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "kiku-deskband.log"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + " " + message + Environment.NewLine);
            }
            catch { }
        }

        // IOleWindow
        public int GetWindow(out IntPtr phwnd)
        {
            Log("GetWindow");
            phwnd = _control.Handle;
            return 0; // S_OK
        }

        public int ContextSensitiveHelp(bool fEnterMode) => 0;

        // IDockingWindow
        public int ShowDW(bool fShow)
        {
            Log("ShowDW " + fShow);
            try { _control.Visible = fShow; } catch { }
            return 0;
        }

        public int CloseDW(uint dwReserved)
        {
            Log("CloseDW");
            try { _control.Dispose(); } catch { }
            return 0;
        }

        public int ResizeBorderDW(IntPtr prcBorder, IntPtr punkToolbarSite, bool fReserved) => 0;

        // IDeskBand
        public int GetBandInfo(uint dwBandID, uint dwViewMode, ref DESKBANDINFO pdbi)
        {
            Log("GetBandInfo band=" + dwBandID + " mode=" + dwViewMode + " mask=0x" + pdbi.dwMask.ToString("X"));
            const uint DBIM_MINSIZE = 0x0001, DBIM_MAXSIZE = 0x0002,
                DBIM_INTEGRAL = 0x0004, DBIM_ACTUAL = 0x0008,
                DBIM_TITLE = 0x0010, DBIM_MODEFLAGS = 0x0020;
            if ((pdbi.dwMask & DBIM_MINSIZE) != 0) pdbi.ptMinSize = new POINTL { x = 240, y = 30 };
            if ((pdbi.dwMask & DBIM_MAXSIZE) != 0) pdbi.ptMaxSize = new POINTL { x = -1, y = -1 };
            if ((pdbi.dwMask & DBIM_INTEGRAL) != 0) pdbi.ptIntegral = new POINTL { x = 1, y = 1 };
            if ((pdbi.dwMask & DBIM_ACTUAL) != 0) pdbi.ptActual = new POINTL { x = 480, y = 40 };
            if ((pdbi.dwMask & DBIM_TITLE) != 0) pdbi.wszTitle = "";
            if ((pdbi.dwMask & DBIM_MODEFLAGS) != 0) pdbi.dwModeFlags = 0; // DBIMF_NORMAL
            return 0;
        }

        // IDeskBand2: composition. ExplorerPatcher's taskbar queries
        // this right after SetSite; missing it crashed Explorer
        // (ctor + SetSite logged, then 0xc0000409, no GetBandInfo).
        private bool _compositionEnabled;

        public int CanRenderComposited(out bool pfCanRenderComposited)
        {
            Log("CanRenderComposited");
            pfCanRenderComposited = true;
            return 0;
        }

        public int SetCompositionState(bool fCompositionEnabled)
        {
            Log("SetCompositionState " + fCompositionEnabled);
            _compositionEnabled = fCompositionEnabled;
            try { _control.Invalidate(); } catch { }
            return 0;
        }

        public int GetCompositionState(out bool pfCompositionEnabled)
        {
            Log("GetCompositionState");
            pfCompositionEnabled = _compositionEnabled;
            return 0;
        }

        // IInputObject: no keyboard input, but the shell queries it.
        public int UIActivateIO(bool fActivate, ref MSG pMsg)
        {
            Log("UIActivateIO " + fActivate);
            return 0;
        }

        public int HasFocusIO() => 1; // S_FALSE

        public int TranslateAcceleratorIO(ref MSG pMsg) => 1; // S_FALSE

        // IObjectWithSite
        public void SetSite(object pUnkSite)
        {
            Log("SetSite " + (pUnkSite == null ? "null" : pUnkSite.GetType().FullName));
            if (_site != null && Marshal.IsComObject(_site))
            {
                try { Marshal.ReleaseComObject(_site); } catch { }
            }
            _site = pUnkSite;
        }

        public void GetSite(ref Guid riid, out IntPtr ppvSite)
        {
            ppvSite = IntPtr.Zero;
            if (_site == null) Marshal.ThrowExceptionForHR(unchecked((int)0x80004005)); // E_FAIL
            var unk = Marshal.GetIUnknownForObject(_site);
            try
            {
                int hr = Marshal.QueryInterface(unk, ref riid, out ppvSite);
                if (hr != 0) Marshal.ThrowExceptionForHR(hr);
            }
            finally
            {
                Marshal.Release(unk);
            }
        }

        // IPersist / IPersistStream: no persisted state.
        public int GetClassID(out Guid pClassID) { Log("GetClassID"); pClassID = new Guid(ClassId); return 0; }
        public int IsDirty() => 1; // S_FALSE
        public int Load(IStream pStm) { Log("IPersistStream.Load"); return 0; }
        public int Save(IStream pStm, bool fClearDirty) => 0;
        public int GetSizeMax(out long pcbSize) { pcbSize = 0; return 0; }

        // regasm path (elevated, machine-wide). The per-user install
        // script writes the same shape under HKCU and never calls this.
        [ComRegisterFunction]
        public static void Register(Type type)
        {
            using (var key = Registry.ClassesRoot.CreateSubKey(@"CLSID\{" + ClassId + "}"))
            {
                key.SetValue(null, "KikuVRCTan");
                using (var cat = key.CreateSubKey(@"Implemented Categories\" + DeskBandCategory)) { }
                using (var inproc = key.CreateSubKey("InprocServer32"))
                    inproc.SetValue("ThreadingModel", "Apartment");
            }
        }

        [ComUnregisterFunction]
        public static void Unregister(Type type)
        {
            try
            {
                Registry.ClassesRoot.DeleteSubKeyTree(
                    @"CLSID\{" + ClassId + @"}\Implemented Categories\" + DeskBandCategory, false);
            }
            catch { }
        }
    }

    internal sealed class BandControl : UserControl
    {
        private readonly FeedReader _reader = new FeedReader();
        private readonly Timer _timer = new Timer { Interval = 200 };
        private FeedState? _state;
        private DateTime _stateChanged = DateTime.MinValue;
        private bool _lightTheme;
        private DateTime _themeChecked = DateTime.MinValue;

        public BandControl()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            _timer.Tick += (s, e) => Poll();
            _timer.Start();
        }

        private void Poll()
        {
            try
            {
                var state = _reader.Read();
                if (state != null)
                {
                    _state = state;
                    _stateChanged = DateTime.Now;
                    Invalidate();
                }
                else if (Expired())
                {
                    Invalidate();
                }
            }
            catch { }
        }

        private bool Expired()
        {
            int sec = _state?.Config?.Desktop?.DisplayDurationSec ?? 0;
            return sec > 0 && (DateTime.Now - _stateChanged).TotalSeconds >= sec;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            try { PaintBand(e.Graphics); } catch { }
        }

        private void PaintBand(Graphics g)
        {
            if ((DateTime.Now - _themeChecked).TotalSeconds > 5)
            {
                _themeChecked = DateTime.Now;
                _lightTheme = ReadLightTheme();
            }
            var mainColor = _lightTheme ? Color.FromArgb(20, 20, 20) : Color.White;
            var dimColor = _lightTheme ? Color.FromArgb(110, 110, 110) : Color.FromArgb(170, 170, 170);

            string? original = null, main = null;
            bool live = false;
            var cfg = _state?.Config;
            if (_state != null && cfg != null && cfg.Running && !Expired())
            {
                var entry = _state.Entries?.LastOrDefault(x => x.FromDesktop);
                if (entry != null)
                {
                    live = entry.IsLive;
                    main = !string.IsNullOrWhiteSpace(entry.Translation)
                        ? entry.Translation : entry.Original;
                    if (cfg.Desktop != null && cfg.Desktop.ShowOriginal
                        && !cfg.TranscriptionOnly
                        && !string.IsNullOrWhiteSpace(entry.Original)
                        && !string.IsNullOrWhiteSpace(entry.Translation))
                        original = entry.Original;
                }
            }
            if (string.IsNullOrWhiteSpace(main)) main = "KikuVRCTan";

            float h = Math.Max(1, ClientSize.Height);
            float mainSize = Math.Max(11f, Math.Min(18f, h * 0.36f));
            float origSize = Math.Max(10f, Math.Min(14f, h * 0.28f));
            var rect = new RectangleF(6, 0, Math.Max(1, ClientSize.Width - 12), h);
            using (var mainFont = new Font("Segoe UI", mainSize, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var origFont = new Font("Segoe UI", origSize, FontStyle.Regular, GraphicsUnit.Pixel))
            using (var mainBrush = new SolidBrush(live ? dimColor : mainColor))
            using (var dimBrush = new SolidBrush(dimColor))
            using (var format = new StringFormat
            {
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap,
                LineAlignment = StringAlignment.Center,
            })
            {
                if (original == null)
                {
                    g.DrawString(main, mainFont, mainBrush, rect, format);
                }
                else
                {
                    var top = new RectangleF(rect.X, 0, rect.Width, h / 2f);
                    var bottom = new RectangleF(rect.X, h / 2f, rect.Width, h / 2f);
                    g.DrawString(original, origFont, dimBrush, top, format);
                    g.DrawString(main, mainFont, mainBrush, bottom, format);
                }
            }
        }

        private static bool ReadLightTheme()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    var value = key?.GetValue("SystemUsesLightTheme");
                    return value is int i && i != 0;
                }
            }
            catch { return false; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _timer.Dispose();
                _reader.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    [ComImport, Guid("00000114-0000-0000-C000-000000000046"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IOleWindow
    {
        [PreserveSig] int GetWindow(out IntPtr phwnd);
        [PreserveSig] int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool fEnterMode);
    }

    [ComImport, Guid("012DD920-7B26-11D0-8CA9-00C04FD918B4"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDockingWindow : IOleWindow
    {
        [PreserveSig] int ShowDW([MarshalAs(UnmanagedType.Bool)] bool fShow);
        [PreserveSig] int CloseDW(uint dwReserved);
        [PreserveSig] int ResizeBorderDW(IntPtr prcBorder, IntPtr punkToolbarSite,
            [MarshalAs(UnmanagedType.Bool)] bool fReserved);
    }

    [ComImport, Guid("EB0FE172-1A3A-11D0-89B3-00A0C90A90AC"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDeskBand : IDockingWindow
    {
        [PreserveSig] int GetBandInfo(uint dwBandID, uint dwViewMode, ref DESKBANDINFO pdbi);
    }

    [ComImport, Guid("79D16DE4-ABEE-4021-8D9D-9169B261D657"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IDeskBand2 : IDeskBand
    {
        [PreserveSig] int CanRenderComposited([MarshalAs(UnmanagedType.Bool)] out bool pfCanRenderComposited);
        [PreserveSig] int SetCompositionState([MarshalAs(UnmanagedType.Bool)] bool fCompositionEnabled);
        [PreserveSig] int GetCompositionState([MarshalAs(UnmanagedType.Bool)] out bool pfCompositionEnabled);
    }

    [ComImport, Guid("68284FAA-6A48-11D0-8C78-00C04FD918B4"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IInputObject
    {
        [PreserveSig] int UIActivateIO([MarshalAs(UnmanagedType.Bool)] bool fActivate, ref MSG pMsg);
        [PreserveSig] int HasFocusIO();
        [PreserveSig] int TranslateAcceleratorIO(ref MSG pMsg);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINTL pt;
    }

    [ComImport, Guid("FC4801A3-2BA9-11CF-A229-00AA003D7352"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IObjectWithSite
    {
        void SetSite([MarshalAs(UnmanagedType.IUnknown)] object pUnkSite);
        void GetSite(ref Guid riid, out IntPtr ppvSite);
    }

    [ComImport, Guid("0000010C-0000-0000-C000-000000000046"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IPersist
    {
        [PreserveSig] int GetClassID(out Guid pClassID);
    }

    [ComImport, Guid("00000109-0000-0000-C000-000000000046"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IPersistStream : IPersist
    {
        [PreserveSig] int IsDirty();
        [PreserveSig] int Load(IStream pStm);
        [PreserveSig] int Save(IStream pStm, [MarshalAs(UnmanagedType.Bool)] bool fClearDirty);
        [PreserveSig] int GetSizeMax(out long pcbSize);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINTL
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DESKBANDINFO
    {
        public uint dwMask;
        public POINTL ptMinSize;
        public POINTL ptMaxSize;
        public POINTL ptIntegral;
        public POINTL ptActual;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string wszTitle;
        public uint dwModeFlags;
        public uint crBkgnd;
    }
}
