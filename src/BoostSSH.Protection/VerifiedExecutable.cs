namespace BoostSSH.Protection;

/// <summary>Launch a previously verified image. The caller holds the file
/// open through Process.Start. On Linux, a pathname can be replaced while
/// open, so point at the parent's still-open descriptor instead.</summary>
public static class VerifiedExecutable
{
    public static string LaunchPath(FileStream image) => OperatingSystem.IsLinux()
        ? $"/proc/{Environment.ProcessId}/fd/{image.SafeFileHandle.DangerousGetHandle()}"
        : image.Name;
}
