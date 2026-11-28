using Xunit;

namespace LiuLian.ToolBox.Tests;

public sealed class IdleSessionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OneQuietDeviceStartsNoticeAndEitherInputCanEndIdle(bool mouse)
    {
        var session = new IdleSession(2, 0);
        session.Input(mouse, 119_999);
        session.Tick(119_999);
        Assert.Equal(IdlePhase.Active, session.Phase);
        session.Tick(120_000);
        Assert.Equal(IdlePhase.Notice, session.Phase);
        session.Input(mouse, 179_999);
        session.Tick(179_999);
        Assert.Equal(IdlePhase.Notice, session.Phase);
        Assert.Equal(0, session.ConfirmedSeconds(179_999));
        session.Tick(180_000);
        Assert.Equal(IdlePhase.Idle, session.Phase);
        Assert.Equal(180, session.ConfirmedSeconds(180_000));
        session.Input(mouse, 180_001);
        session.Tick(180_002);
        Assert.Equal(IdlePhase.Active, session.Phase);
        Assert.Equal(0, session.ConfirmedSeconds(180_002));
    }

    [Theory]
    [InlineData(119_999)]
    [InlineData(120_000)]
    public void DismissingNoticeRestartsFullInactivityWindow(long clicked)
    {
        var session = new IdleSession(1, 0);
        session.Tick(60_000);
        session.Tick(clicked);
        session.Dismiss(clicked);
        session.Tick(clicked + 59_999);
        Assert.Equal(IdlePhase.Active, session.Phase);
        session.Tick(clicked + 60_000);
        Assert.Equal(IdlePhase.Notice, session.Phase);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ManualIdleReportsImmediatelyAndRespectsExitPreference(bool endOnInput, bool fromNotice)
    {
        var session = new IdleSession(5, 0);
        long now = fromNotice ? 300_000 : 1;
        session.Tick(now);
        session.StartManual(endOnInput, now);
        Assert.Equal(IdlePhase.Idle, session.Phase);
        Assert.True(session.ConfirmedSeconds(now) >= 300);
        session.Input(false, now + 1);
        session.Input(true, now + 29_999);
        Assert.Equal(IdlePhase.Idle, session.Phase);
        Assert.True(session.ConfirmedSeconds(now + 29_999) >= 300);
        session.Input(false, now + 30_000);
        Assert.Equal(endOnInput ? IdlePhase.Active : IdlePhase.Idle, session.Phase);
        session.Dismiss(now + 30_001);
        Assert.Equal(0, session.ConfirmedSeconds(now + 30_001));
        session.Tick(now + 330_001);
        session.Tick(now + 390_001);
        session.Input(true, now + 390_002);
        Assert.Equal(IdlePhase.Active, session.Phase);
    }

    [Fact]
    public void BothInputsActiveDuringGraceCancelPendingIdle()
    {
        var session = new IdleSession(1, 0);
        session.Tick(60_000);
        session.Input(true, 100_000);
        Assert.Equal(IdlePhase.Notice, session.Phase);
        session.Input(false, 110_000);
        session.Tick(120_000);
        Assert.Equal(IdlePhase.Active, session.Phase);
    }
}
