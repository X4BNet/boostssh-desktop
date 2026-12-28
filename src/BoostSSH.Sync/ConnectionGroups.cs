namespace BoostSSH.Sync;

/// <summary>Shared name matching for the personal SSH and Kubernetes group catalog.</summary>
public static class ConnectionGroupNames
{
    public static string Label(string value)
    {
        int start = 0, end = value.Length;
        while (start < end && value[start] <= ' ') start++;
        while (end > start && value[end - 1] <= ' ') end--;
        return value[start..end];
    }

    public static string Key(string value) =>
        new(Label(value).Select(c => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c).ToArray());
}
