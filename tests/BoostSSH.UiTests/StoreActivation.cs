using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// Deliberately activate the registered AppUserModelID. Starting an EXE directly
// or injecting BOOSTSSH_DATA_DIR would skip package identity and profile checks.
internal sealed class StoreActivation
{
    private readonly string id, package, executable;
    internal string Root { get; }

    internal StoreActivation(string executable, string id, string package)
    {
        this.executable = executable;
        this.id = id;
        this.package = package;
        string[] fields = package.Split('_');
        if (fields.Length != 5 || !id.StartsWith($"{fields[0]}_{fields[4]}!", StringComparison.Ordinal) ||
            !string.Equals(Path.GetFileName(executable), "BoostSSH.exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected the installed BoostSSH package.");
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Root = Path.Combine(local, "Packages", id.Split('!')[0], "LocalState", "BoostSSH");
        if (!Environment.UserInteractive || Directory.Exists(Root) || Directory.Exists(Path.Combine(local, "BoostSSH")) ||
            Enum.GetValues<EnvironmentVariableTarget>().Any(target => !string.IsNullOrEmpty(
                Environment.GetEnvironmentVariable("BOOSTSSH_DATA_DIR", target))))
            throw new InvalidOperationException("Use a fresh, interactive, disposable account without any BoostSSH profiles.");
    }

    internal Process Start()
    {
        var process = Process.GetProcessById(Activate());
        var fullName = new char[256];
        uint length = (uint)fullName.Length;
        if (GetPackageFullName(process.SafeHandle, ref length, fullName) != 0 ||
            new string(fullName, 0, (int)length - 1) != package ||
            !string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase))
        {
            process.Dispose();
            throw new InvalidOperationException("Activation returned an unexpected process.");
        }
        return process;
    }

    internal int Activate()
    {
        var manager = (IApplicationActivationManager)Activator.CreateInstance(
            Type.GetTypeFromCLSID(new Guid("45ba127d-10a8-46ea-8ab7-56ea9078943c"), true)!)!;
        try { return manager.ActivateApplication(id, null, 0); }
        finally { Marshal.ReleaseComObject(manager); }
    }

    [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string id,
            [MarshalAs(UnmanagedType.LPWStr)] string? arguments, uint options);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackageFullName(SafeProcessHandle process, ref uint length, [Out] char[] name);
}
