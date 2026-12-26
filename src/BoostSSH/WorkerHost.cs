namespace BoostSSH;

/// <summary>Entry point for the packaged worker. The managed build also compiles this code for testing.</summary>
internal static class WorkerHost
{
    internal static bool IsParent(int expected) => ProcessPlatform.Current.IsParent(expected);

    public static int Main(string[] args)
    {
        if (args is not ["--worker", var pipe, var pid, var launcher]
            || !int.TryParse(pid, out int parent) || !Path.IsPathFullyQualified(launcher)) return 1;
        try
        {
            using var link = Link.Connect(pipe, parent, launcher);
            return Worker.Run(link, Paths.Root).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Paths.Log(ex);
            return 1;
        }
    }
}
