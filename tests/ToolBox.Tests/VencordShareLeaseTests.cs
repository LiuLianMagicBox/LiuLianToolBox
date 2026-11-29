using System.Text.Json;
using LiuLian.ToolBox;
using Xunit;

namespace ToolBox.Tests;

public sealed class VencordShareLeaseTests : IDisposable
{
    private static readonly Channel Voice = new("100", "200");
    private static readonly Snapshot Eligible = new("presenter", "Studio", Voice,
        new("peer", "Other PC", true, false, Voice, []), "presenter", [], "", null, null, [], []) { OwnerId = "300" };
    private static readonly LocalShareSource Window = new("window:17:12345:42", "Window · Player", "window", "Player");
    private readonly string dir = Directory.CreateTempSubdirectory("toolbox-share-tests-").FullName;
    private readonly Clock clock = new();
    private string LeasePath => Path.Combine(dir, "vencord-share.json");

    private sealed class Clock : TimeProvider
    {
        private long milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => milliseconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddMilliseconds(milliseconds);
        public void Advance(long step) => milliseconds += step;
    }

    private static Settings Configure(LocalShareSource source)
    {
        var settings = new Settings();
        settings.LinkDevice(Eligible.Id, "local-secret");
        settings.Source = new(source.Id!, source.Name);
        settings.VencordAutoShare = true;
        return settings;
    }

    private JsonElement ReadLease()
    {
        using var json = JsonDocument.Parse(File.ReadAllBytes(LeasePath));
        return json.RootElement.Clone();
    }

    public void Dispose() => Directory.Delete(dir, recursive: true);

    [Fact]
    public void FreshPollsRenewAbsoluteExpiryWithoutChangingSessionForARenamedSource()
    {
        File.WriteAllText(LeasePath, "unexpired file from an interrupted process");
        var settings = Configure(Window);
        using (var writer = new VencordShareLease(LeasePath, clock))
        {
            Assert.False(File.Exists(LeasePath));
            var started = writer.Timestamp();
            clock.Advance(350);
            writer.Publish(Eligible, settings, Window, [Window], started);
            var initial = ReadLease();
            var session = initial.GetProperty("session").GetString();
            Assert.True(Guid.TryParseExact(session, "D", out _));
            Assert.Equal(5000L, initial.GetProperty("expiresAt").GetInt64());
            Assert.Equal("300", initial.GetProperty("userId").GetString());
            Assert.Equal("100", initial.GetProperty("guildId").GetString());
            Assert.Equal("200", initial.GetProperty("channelId").GetString());
            Assert.Equal("window", initial.GetProperty("kind").GetString());
            Assert.Equal(Window.Id, initial.GetProperty("sourceId").GetString());
            Assert.Equal("Player", initial.GetProperty("label").GetString());
            Assert.Equal(8, initial.EnumerateObject().Count());

            clock.Advance(650);
            started = writer.Timestamp();
            var renamed = Window with { Name = "視窗 · 播放器", Label = "播放器" };
            writer.Publish(Eligible, settings, renamed, [renamed], started);
            var renewed = ReadLease();
            Assert.Equal(session, renewed.GetProperty("session").GetString());
            Assert.Equal(6000L, renewed.GetProperty("expiresAt").GetInt64());
            Assert.Equal("播放器", renewed.GetProperty("label").GetString());
            Assert.Single(Directory.EnumerateFiles(dir));

            clock.Advance(5000);
            writer.Expire();
            Assert.False(File.Exists(LeasePath));
            writer.Publish(Eligible, settings, Window, [Window], started);
            Assert.False(File.Exists(LeasePath));
            writer.Publish(Eligible, settings, Window, [Window], writer.Timestamp());
            Assert.NotEqual(session, ReadLease().GetProperty("session").GetString());
        }
        Assert.False(File.Exists(LeasePath));
    }

    [Theory]
    [InlineData("different-device")]
    [InlineData("invalid-account")]
    [InlineData("not-presenter")]
    [InlineData("no-peer")]
    [InlineData("peer-offline")]
    [InlineData("same-account")]
    [InlineData("no-voice")]
    [InlineData("different-guild")]
    [InlineData("different-channel")]
    [InlineData("opt-out")]
    [InlineData("different-source")]
    public void IneligiblePollRetractsAndEndsTheEpisode(string reason)
    {
        using var writer = new VencordShareLease(LeasePath, clock);
        var settings = Configure(Window);
        var started = writer.Timestamp();
        writer.Publish(Eligible, settings, Window, [Window], started);
        var session = ReadLease().GetProperty("session").GetString();
        var snapshot = reason switch
        {
            "different-device" => Eligible with { Id = "other", Presenter = "other" },
            "invalid-account" => Eligible with { OwnerId = "0300" },
            "not-presenter" => Eligible with { Presenter = Eligible.Peer!.Id },
            "no-peer" => Eligible with { Peer = null },
            "peer-offline" => Eligible with { Peer = Eligible.Peer! with { Online = false } },
            "same-account" => Eligible with { Peer = Eligible.Peer! with { SameAccount = true } },
            "no-voice" => Eligible with { Voice = null },
            "different-guild" => Eligible with { Voice = Voice with { GuildId = "101" } },
            "different-channel" => Eligible with { Voice = Voice with { ChannelId = "201" } },
            _ => Eligible
        };
        if (reason == "opt-out") settings.VencordAutoShare = false;
        if (reason == "different-source") settings.Source = new("window:17:12345:99", Window.Name);
        writer.Publish(snapshot, settings, Window, [Window], started);
        Assert.False(File.Exists(LeasePath));
        writer.Publish(Eligible, Configure(Window), Window, [Window], started);
        Assert.NotEqual(session, ReadLease().GetProperty("session").GetString());
    }

    [Theory]
    [InlineData("window")]
    [InlineData("camera")]
    public void DuplicateLiveLabelsDoNotPublish(string kind)
    {
        using var writer = new VencordShareLease(LeasePath, clock);
        var selected = new LocalShareSource(kind + ":selected", "Localized · Player", kind, "Player");
        var duplicate = selected with { Id = null, Label = "PLAYER" };
        var settings = Configure(selected);
        var started = writer.Timestamp();
        writer.Publish(Eligible, settings, selected, [selected, duplicate], started);
        Assert.False(File.Exists(LeasePath));
        writer.Publish(Eligible, settings, selected, [selected, duplicate with { Kind = "other" }], started);
        Assert.Equal("Player", ReadLease().GetProperty("label").GetString());
    }

    [Fact]
    public void ScreenNeedsAnExactHandleAndCameraCarriesItsAvailableDevicePath()
    {
        using var writer = new VencordShareLease(LeasePath, clock);
        const string gdi = @"\\.\DISPLAY7";
        var screen = new LocalShareSource("screen:" + gdi, "Localized display", "screen", gdi);
        var started = writer.Timestamp();
        writer.Publish(Eligible, Configure(screen), screen, [screen], started);
        Assert.False(File.Exists(LeasePath));
        screen = screen with { ScreenHandle = "65669" };
        writer.Publish(Eligible, Configure(screen), screen, [screen], started);
        var display = ReadLease();
        Assert.Equal("65669", display.GetProperty("screenHandle").GetString());
        Assert.Equal(gdi, display.GetProperty("label").GetString());

        var camera = new LocalShareSource("camera:@device:pnp:camera", "Localized · Camera", "camera", "Camera",
            CameraDevicePath: @"\\?\device-path");
        writer.Publish(Eligible, Configure(camera), camera, [camera], started);
        var webcam = ReadLease();
        Assert.Equal(camera.CameraDevicePath, webcam.GetProperty("cameraDevicePath").GetString());
        Assert.False(webcam.TryGetProperty("screenHandle", out _));
        Assert.NotEqual(display.GetProperty("session").GetString(), webcam.GetProperty("session").GetString());
    }

    [Fact]
    public void OptInPersistsLocallyButDoesNotSurviveRelinkingOrForgettingTheDevice()
    {
        var store = new SettingsStore(Path.Combine(dir, "settings.json"));
        Assert.False(store.Load().VencordAutoShare);
        store.Save(Configure(Window));
        var settings = store.Load();
        Assert.True(settings.VencordAutoShare);
        settings.LinkDevice("next", "new-secret");
        Assert.False(settings.VencordAutoShare);
        settings.VencordAutoShare = true;
        settings.ForgetDevice();
        Assert.False(settings.VencordAutoShare);
    }
}
