namespace BoostSSH;

/// <summary>Shared by SSH and Kubernetes on this desktop. Kept outside the synced vault.</summary>
internal sealed class RecentConnectionEmoji(Profiles store)
{
    private const string Key = "recent-connection-emoji";
    private const int Limit = 12;

    internal string[] Get() => (store.Get<string[]>(Key) ?? [])
        .Where(e => !string.IsNullOrEmpty(e) && ConnectionIcon.ValidEmoji(e))
        .DistinctBy(e => e.Replace("\ufe0f", "")).Take(Limit).ToArray();

    internal void Record(string emoji)
    {
        if (emoji.Length == 0 || !ConnectionIcon.ValidEmoji(emoji)) return;
        var recent = Get().Prepend(emoji).DistinctBy(e => e.Replace("\ufe0f", "")).Take(Limit).ToArray();
        store.Set(Key, recent);
    }
}
