using System;
using System.Runtime.InteropServices;

namespace KikitanTranslator.Uno;

// Per-window AppUserModelID so taskbar groups main and overlay
// separately. Microsoft sample: each separate ID = separate taskbar
// button; windows without ID group under main process. Both windows
// get explicit distinct IDs.
internal static class TaskbarIdentity
{
    public static void Set(IntPtr hwnd, string id, string displayName, string? relaunchArg = null)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero) return;
        try
        {
            var iid = new Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"); // IPropertyStore
            if (SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) != 0 || store == IntPtr.Zero) return;
            try
            {
                var vtable = Marshal.ReadIntPtr(store);
                var setValue = Marshal.GetDelegateForFunctionPointer<SetValueDelegate>(Marshal.ReadIntPtr(vtable, 6 * IntPtr.Size));
                var commit = Marshal.GetDelegateForFunctionPointer<CommitDelegate>(Marshal.ReadIntPtr(vtable, 7 * IntPtr.Size));
                var fmt = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5E3");
                void SetStr(uint pid, string text)
                {
                    var k = new PropertyKey { FmtId = fmt, Pid = pid };
                    var v = new PropVariant { Vt = 31, Ptr = Marshal.StringToCoTaskMemUni(text) };
                    try { setValue(store, ref k, ref v); } finally { PropVariantClear(ref v); }
                }
                var exe = Environment.ProcessPath ?? "";
                SetStr(5, id);
                if (exe.Length > 0)
                {
                    SetStr(2, relaunchArg == null ? $"\"{exe}\"" : $"\"{exe}\" {relaunchArg}");
                    SetStr(3, exe + ",0");
                }
                SetStr(4, displayName);
                commit(store);
            }
            finally { Marshal.Release(store); }
        }
        catch { /* grouping cosmetic */ }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid FmtId; public uint Pid; }
    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public IntPtr Ptr;
    }
    private delegate int SetValueDelegate(IntPtr store, ref PropertyKey key, ref PropVariant value);
    private delegate int CommitDelegate(IntPtr store);
    [DllImport("shell32.dll")] private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, out IntPtr store);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);
}
