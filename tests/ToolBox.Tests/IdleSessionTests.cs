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
