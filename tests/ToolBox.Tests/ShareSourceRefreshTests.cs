using LiuLian.ToolBox;
using LiuLian.ToolBox.Desktop;
using Xunit;

namespace ToolBox.Tests;

public sealed class ShareSourceRefreshTests
{
    private static readonly Channel Voice = new("100", "200");
    private static readonly Snapshot Eligible = new("presenter", "Studio", Voice,
        new("peer", "Other PC", true, false, Voice, []), "presenter", [], "", null, null, [], []) { OwnerId = "300" };
    private static readonly LocalShareSource Window = new("window:17:12345:42", "Window · Player", "window", "Player");

    private sealed class Clock : TimeProvider
    {
        public override long TimestampFrequency => 1000;
        public long Milliseconds { get; set; }
        public override long GetTimestamp() => Milliseconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(Milliseconds);
    }

    private static Settings Configure(bool automatic = true)
    {
        var settings = new Settings();
        settings.LinkDevice(Eligible.Id, "test-token");
        settings.Source = new(Window.Id!, Window.Name);
        settings.VencordAutoShare = automatic;
        return settings;
    }

    [Fact]
    public void InvalidationDoesNotReleaseTheWorkerOrAllowItsResultAfterTheTargetReturns()
    {
        using var client = new BotClient();
        var settings = Configure();
        var refresh = new ShareSourceRefresh();
        var target = ShareSourceRefresh.FindTarget(client, Eligible, settings);
        Assert.True(refresh.SetTarget(target));
        Assert.True(refresh.TryBegin(0, out var scan));
        Assert.True(refresh.SetTarget(null));
        Assert.True(refresh.SetTarget(target));
        Assert.False(refresh.TryBegin(1, out _));
        Assert.False(refresh.Complete(scan, target, Window));
        Assert.False(refresh.HasResult);
        Assert.True(refresh.TryBegin(2, out _));
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("relinked")]
    [InlineData("source-changed")]
    [InlineData("opted-out")]
    [InlineData("presenter-changed")]
    [InlineData("peer-changed")]
    [InlineData("account-changed")]
    [InlineData("voice-changed")]
    [InlineData("no-snapshot")]
    public void CompletionRechecksTheCurrentConnectionSettingsAndShareTarget(string change)
    {
        using var client = new BotClient();
        using var newClient = new BotClient();
        var settings = Configure();
        var refresh = new ShareSourceRefresh();
        refresh.SetTarget(ShareSourceRefresh.FindTarget(client, Eligible, settings));
        Assert.True(refresh.TryBegin(0, out var scan));
        if (change == "source-changed") settings.Source = new("window:17:12345:43", Window.Name);
        if (change == "opted-out") settings.VencordAutoShare = false;
        var voice = Voice with { ChannelId = "201" };
        var snapshot = change switch
        {
            "presenter-changed" => Eligible with { Presenter = Eligible.Peer!.Id },
            "peer-changed" => Eligible with { Peer = Eligible.Peer! with { Id = "different-peer" } },
            "account-changed" => Eligible with { OwnerId = "301" },
            "voice-changed" => Eligible with { Voice = voice, Peer = Eligible.Peer! with { Voice = voice } },
            "no-snapshot" => null,
            _ => Eligible
        };
        var actual = ShareSourceRefresh.FindTarget(change == "closed" ? null : change == "relinked" ? newClient : client,
            snapshot, settings);
        Assert.False(refresh.Complete(scan, actual, Window));
        Assert.Null(refresh.Source);
    }

    [Fact]
    public void MatchingHeartbeatDoesNotQueueAnotherScanOrExtendTheRunningScansLeaseDeadline()
    {
        using var client = new BotClient();
        var settings = Configure();
        var clock = new Clock();
        var refresh = new ShareSourceRefresh(clock);
        var dir = Directory.CreateTempSubdirectory("toolbox-refresh-tests-");
        try
        {
            var path = Path.Combine(dir.FullName, "vencord-share.json");
            using var lease = new VencordShareLease(path, clock);
            refresh.SetTarget(ShareSourceRefresh.FindTarget(client, Eligible, settings));
            Assert.True(refresh.TryBegin(lease.Timestamp(), out var scan));
            clock.Milliseconds = 4500;
            var newer = Eligible with { Voice = Voice with { ChannelName = "Renamed" } };
            var actual = ShareSourceRefresh.FindTarget(client, newer, settings);
            Assert.False(refresh.SetTarget(actual));
            Assert.False(refresh.TryBegin(lease.Timestamp(), out _));
            clock.Milliseconds = 5000;
            Assert.True(refresh.Complete(scan, actual, Window));
            lease.Publish(newer, settings, refresh.Source, [Window], scan.SyncStarted);
            Assert.False(File.Exists(path));
            Assert.True(refresh.TryBegin(lease.Timestamp(), out var fresh));
            Assert.True(refresh.Complete(fresh, actual, Window));
            lease.Publish(newer, settings, refresh.Source, [Window], fresh.SyncStarted);
            Assert.True(File.Exists(path));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void ManualGuidanceReusesAMissingSourceResultUntilTheRefreshIntervalOrTargetChange()
    {
        using var client = new BotClient();
        var settings = Configure(automatic: false);
        var clock = new Clock();
        var refresh = new ShareSourceRefresh(clock);
        var target = ShareSourceRefresh.FindTarget(client, Eligible, settings);
        refresh.SetTarget(target);
        Assert.False(refresh.HasResult);
        Assert.True(refresh.TryBegin(0, out var scan));
        Assert.True(refresh.Complete(scan, target, null));
        Assert.True(refresh.HasResult);
        clock.Milliseconds = 4999;
        Assert.False(refresh.TryBegin(clock.GetTimestamp(), out _));
        clock.Milliseconds = 5000;
        Assert.True(refresh.TryBegin(clock.GetTimestamp(), out var retry));
        Assert.True(refresh.Complete(retry, target, Window));
        Assert.Same(Window, refresh.Source);
        Assert.False(refresh.TryBegin(clock.GetTimestamp(), out _));
        settings.Source = new("screen:other", "Other");
        Assert.True(refresh.SetTarget(ShareSourceRefresh.FindTarget(client, Eligible, settings)));
        Assert.Null(refresh.Source);
        Assert.True(refresh.TryBegin(clock.GetTimestamp(), out _));
    }
}
