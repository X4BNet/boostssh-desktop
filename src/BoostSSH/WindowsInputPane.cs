using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;

namespace BoostSSH;

/// <summary>Windows.UI.ViewManagement.InputPane for a desktop HWND. Windows checks current
/// hardware keyboard availability on each TryShow. It never toggles an open pane closed.</summary>
internal static class WindowsInputPane
{
    private const string ClassName = "Windows.UI.ViewManagement.InputPane";
    private static readonly Guid Interop = new("75cf2c57-9195-4931-8332-f0b409e916af");
    private static readonly Guid Pane2 = new("8a6b3f26-7090-4793-944c-c3f2cde26276");

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoInitialize(int mode);
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern void RoUninitialize();
    [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string value, int length, out nint handle);
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(nint handle);
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(nint name, in Guid iid, out nint factory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetForWindow(nint self, nint hwnd, in Guid iid, out nint pane);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Show(nint self, out byte shown);

    // inputpaneinterop.h and Windows.UI.ViewManagement.h both place the requested
    // method directly after IUnknown (three slots) and IInspectable (three slots).
    private static T Method<T>(nint instance) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), 6 * IntPtr.Size));

    // Keep the ABI calls separate from ownership of the apartment, HSTRING and COM references.
    internal class Runtime
    {
        public virtual int Initialize() => RoInitialize(0 /* RO_INIT_SINGLETHREADED */);
        public virtual int ClassId(out nint name) => WindowsCreateString(ClassName, ClassName.Length, out name);
        public virtual int Factory(nint name, out nint factory) => RoGetActivationFactory(name, in Interop, out factory);
        public virtual int ForWindow(nint factory, nint hwnd, out nint pane) =>
            Method<GetForWindow>(factory)(factory, hwnd, in Pane2, out pane);
        public virtual int Request(nint pane, out byte shown) => Method<Show>(pane)(pane, out shown);
        public virtual void Release(nint pointer) => Marshal.Release(pointer);
        public virtual void DeleteString(nint name) => WindowsDeleteString(name);
        public virtual void Uninitialize() => RoUninitialize();
    }

    private static readonly Runtime Native = new();

    internal static bool TryShow(Window window) =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) && TryShow(window.TryGetPlatformHandle(), Native);

    internal static bool TryShow(IPlatformHandle? handle, Runtime runtime)
    {
        if (handle is not { HandleDescriptor: "HWND", Handle: var hwnd } || hwnd == 0) return false;

        // Stay on the window's STA. A declined request is final, including when
        // a physical keyboard is available. Never launch a second keyboard.
        nint name = 0, factory = 0, pane = 0;
        if (runtime.Initialize() < 0) return false;
        try
        {
            return runtime.ClassId(out name) >= 0 && name != 0 &&
                runtime.Factory(name, out factory) >= 0 && factory != 0 &&
                runtime.ForWindow(factory, hwnd, out pane) >= 0 && pane != 0 &&
                runtime.Request(pane, out byte shown) >= 0 && shown != 0;
        }
        finally
        {
            if (pane != 0) runtime.Release(pane);
            if (factory != 0) runtime.Release(factory);
            if (name != 0) runtime.DeleteString(name);
            runtime.Uninitialize();
        }
    }
}
