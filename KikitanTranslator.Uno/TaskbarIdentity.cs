using System;
using System.IO;
using System.Runtime.InteropServices;

namespace KikitanTranslator.Uno;

// AppUserModelID so taskbar groups main and overlay separately:
// process-level ID for main (set before any window), per-window
// override for overlay. Microsoft's documented separation pattern
// for windows within one process.
internal static class TaskbarIdentity
{
    public static void SetProcess(string id)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { Log(id, $"SetCurrentProcessExplicitAppUserModelID hr=0x{SetCurrentProcessExplicitAppUserModelID(id):X8}"); }
        catch (Exception ex) { Log(id, $"exception {ex.GetType().Name}: {ex.Message}"); }
    }

    public static void Set(IntPtr hwnd, string id, string displayName, string? relaunchArg = null)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero) return;
        try
        {
            var iid = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"); // IPropertyStore
            var hr = SHGetPropertyStoreForWindow(hwnd, ref iid, out var store);
            Log(id, $"SHGetPropertyStoreForWindow hwnd=0x{hwnd:X} hr=0x{hr:X8} store=0x{store:X}");
            if (hr != 0 || store == IntPtr.Zero) return;
            try
            {
                // IPropertyStore vtable: IUnknown 0-2, GetCount 3,
                // GetAt 4, GetValue 5, SetValue 6, Commit 7.
                var vtable = Marshal.ReadIntPtr(store);
                var getValue = Marshal.GetDelegateForFunctionPointer<GetValueDelegate>(Marshal.ReadIntPtr(vtable, 5 * IntPtr.Size));
                var setValue = Marshal.GetDelegateForFunctionPointer<SetValueDelegate>(Marshal.ReadIntPtr(vtable, 6 * IntPtr.Size));
                var commit = Marshal.GetDelegateForFunctionPointer<CommitDelegate>(Marshal.ReadIntPtr(vtable, 7 * IntPtr.Size));
                var fmt = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5E3");
                void SetStr(uint pid, string text)
                {
                    var k = new PropertyKey { FmtId = fmt, Pid = pid };
                    var v = new PropVariant { Vt = 31, Ptr = Marshal.StringToCoTaskMemUni(text) };
                    try { Log(id, $"SetValue pid={pid} hr=0x{setValue(store, ref k, ref v):X8}"); }
                    finally { PropVariantClear(ref v); }
                }
                var exe = Environment.ProcessPath ?? "";
                SetStr(5, id);
                if (exe.Length > 0)
                {
                    SetStr(2, relaunchArg == null ? $"\"{exe}\"" : $"\"{exe}\" {relaunchArg}");
                    SetStr(3, exe + ",0");
                }
                SetStr(4, displayName);
                Log(id, $"Commit hr=0x{commit(store):X8}");
                // Read back: SetValue success alone doesn't prove the
                // stored ID is what Explorer sees.
                var k5 = new PropertyKey { FmtId = fmt, Pid = 5 };
                var v5 = new PropVariant();
                var hrGet = getValue(store, ref k5, out v5);
                var stored = v5.Vt == 31 && v5.Ptr != IntPtr.Zero
                    ? Marshal.PtrToStringUni(v5.Ptr) : null;
                Log(id, $"GetValue pid=5 hr=0x{hrGet:X8} vt={v5.Vt} stored=\"{stored}\"");
                PropVariantClear(ref v5);
            }
            finally { Marshal.Release(store); }
        }
        catch (Exception ex) { Log(id, $"exception {ex.GetType().Name}: {ex.Message}"); }
    }

    private static void Log(string id, string line)
    {
        try
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath) ?? ".";
            File.AppendAllText(Path.Combine(dir, "taskbar-identity.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{id}] {line}{Environment.NewLine}");
        }
        catch { /* diagnostic only */ }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid FmtId; public uint Pid; }
    // Full PROPVARIANT: vt + 3 reserved ushorts, then 16-byte union
    // on x64. A truncated 16-byte struct lets SetValue/PropVariantClear
    // read/write past the value.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public IntPtr Ptr;
    }
    private delegate int GetValueDelegate(IntPtr store, ref PropertyKey key, out PropVariant value);
    private delegate int SetValueDelegate(IntPtr store, ref PropertyKey key, ref PropVariant value);
    private delegate int CommitDelegate(IntPtr store);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
    [DllImport("shell32.dll")] private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, out IntPtr store);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);
}
