namespace LiuLian.ToolBox.Desktop;

// Owned by the UI thread. Invalidating a target never releases a running worker's slot.
internal sealed class ShareSourceRefresh(TimeProvider? time = null)
{
    private static readonly TimeSpan ManualRefreshInterval = TimeSpan.FromSeconds(5);
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private Target? current;
    private long? completedAt;
    private int generation;
    private bool scanning;

    internal LocalShareSource? Source { get; private set; }
    internal bool HasResult => completedAt.HasValue;

    internal readonly record struct Target(BotClient Client, string DeviceId, string? OwnerId, string PeerId,
        string GuildId, string ChannelId, string SourceId, string Language, bool Automatic);
    internal readonly record struct Scan(Target Target, int Generation, long SyncStarted);

    internal static Peer? SharingPeer(Snapshot? snapshot) =>
        snapshot?.Peer is { Online: true, SameAccount: false, Voice: { Valid: true } voice } peer &&
        snapshot.Presenter == snapshot.Id && voice.SamePlace(snapshot.Voice) ? peer : null;

    internal static Target? FindTarget(BotClient? client, Snapshot? snapshot, Settings settings)
    {
        if (client is null || snapshot is null || string.IsNullOrEmpty(snapshot.Id) || snapshot.Id != settings.DeviceId ||
            SharingPeer(snapshot) is not { Voice: { } voice } peer || settings.Source is not { Id.Length: > 0 } source)
            return null;
        return new(client, snapshot.Id, snapshot.OwnerId, peer.Id, voice.GuildId, voice.ChannelId, source.Id,
            settings.Language, settings.VencordAutoShare && Channel.IsSnowflake(snapshot.OwnerId) && !string.IsNullOrEmpty(peer.Id));
    }

    // Unrelated changes (such as alarms or channel display names) do not invalidate an otherwise identical target.
    internal bool SetTarget(Target? next)
    {
        if (current == next) return false;
        current = next;
        generation++;
        completedAt = null;
        Source = null;
        return true;
    }

    internal bool TryBegin(long syncStarted, out Scan scan)
    {
        if (!scanning && current is { } target &&
            (target.Automatic || completedAt is not { } last || clock.GetElapsedTime(last) >= ManualRefreshInterval))
        {
            scanning = true;
            scan = new(target, generation, syncStarted);
            return true;
        }
        scan = default;
        return false;
    }

    internal bool Complete(Scan scan, Target? actual, LocalShareSource? source)
    {
        scanning = false;
        if (scan.Generation != generation || scan.Target != actual) return false;
        Source = source;
        completedAt = clock.GetTimestamp();
        return true;
    }
}
