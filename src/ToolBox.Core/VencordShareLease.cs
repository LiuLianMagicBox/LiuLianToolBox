using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiuLian.ToolBox;

internal sealed record LocalShareSource(string? Id, string Name, string Kind, string? Label, string? ScreenHandle = null,
    string? CameraDevicePath = null);

internal sealed class VencordShareLease : IDisposable
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string path, temporaryPath;
    private readonly TimeProvider time;
    private bool mayHaveLease = true;
    private Episode? episode;
    private string session = "";
    private long lastSync;

    private readonly record struct Episode(string DeviceId, string PeerId, string UserId, string GuildId, string ChannelId,
        string Kind, string SourceId, string? ScreenHandle, string? CameraDevicePath);
    private readonly record struct Lease(string Session, long ExpiresAt, string UserId, string GuildId, string ChannelId,
        string Kind, string SourceId, string Label,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ScreenHandle,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CameraDevicePath);

    public VencordShareLease(string path, TimeProvider? time = null)
    {
        this.path = path;
        this.time = time ?? TimeProvider.System;
        temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Retract();
    }

    public long Timestamp() => time.GetTimestamp();

    public void Expire()
    {
        if (episode is null || time.GetElapsedTime(lastSync) >= Lifetime) Retract();
    }

    public void Publish(Snapshot snapshot, Settings settings, LocalShareSource? selected,
        IReadOnlyList<LocalShareSource>? candidates, long syncStarted)
    {
        Expire();
        var remaining = Lifetime - time.GetElapsedTime(syncStarted);
        if (remaining <= TimeSpan.Zero || !settings.VencordAutoShare || string.IsNullOrEmpty(snapshot.Id) ||
            snapshot.Id != settings.DeviceId || snapshot.Presenter != snapshot.Id || !Channel.IsSnowflake(snapshot.OwnerId) ||
            snapshot.Peer is not { Id.Length: > 0, Online: true, SameAccount: false, Voice.Valid: true } peer ||
            snapshot.Voice is not { Valid: true } voice || !voice.SamePlace(peer.Voice) ||
            selected is not { Id: { Length: > 0 } sourceId, Label: { Length: > 0 } label } ||
            sourceId != settings.Source?.Id || string.IsNullOrWhiteSpace(label) ||
            selected.Kind is not ("camera" or "window" or "screen") ||
            (selected.Kind == "screen" ? selected.ScreenHandle is null : !UniqueName(candidates, selected.Kind, sourceId, label)))
        {
            Retract();
            return;
        }

        var next = new Episode(snapshot.Id, peer.Id, snapshot.OwnerId!, voice.GuildId, voice.ChannelId,
            selected.Kind, sourceId, selected.ScreenHandle, selected.CameraDevicePath);
        if (episode != next) session = Guid.NewGuid().ToString("D");
        var value = new Lease(session, (time.GetUtcNow() + remaining).ToUnixTimeMilliseconds(), next.UserId,
            next.GuildId, next.ChannelId, next.Kind, next.SourceId, label, selected.ScreenHandle, selected.CameraDevicePath);
        try
        {
            if (episode is null) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var file = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(file, value, Json);
            File.Move(temporaryPath, path, overwrite: true);
            mayHaveLease = true;
            episode = next;
            lastSync = syncStarted;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Delete(temporaryPath);
            Retract();
        }
    }

    private static bool UniqueName(IReadOnlyList<LocalShareSource>? candidates, string kind, string selectedId, string label)
    {
        if (candidates is null) return false;
        var found = false;
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (candidate.Kind != kind || !string.Equals(candidate.Label, label, StringComparison.OrdinalIgnoreCase)) continue;
            if (found || candidate.Id != selectedId) return false;
            found = true;
        }
        return found;
    }

    public void Retract()
    {
        episode = null;
        if (mayHaveLease && Delete(path)) mayHaveLease = false;
    }

    private static bool Delete(string file)
    {
        try { File.Delete(file); return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public void Dispose() => Retract();
}
