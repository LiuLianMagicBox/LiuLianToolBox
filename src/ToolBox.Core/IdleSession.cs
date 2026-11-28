namespace LiuLian.ToolBox;

public enum IdlePhase { Active, Notice, Idle }

// Times are monotonic milliseconds; the caller samples them on the UI thread.
public sealed class IdleSession(int minutes, long now)
{
    private readonly long threshold = minutes * 60_000L;
    private long mouse = now, keyboard = now, noticeAt;
    public IdlePhase Phase { get; private set; }

    public void Dismiss(long time)
    {
        Phase = IdlePhase.Active;
        mouse = keyboard = time;
    }

    public void Input(bool mouseMoved, long time)
    {
        if (Phase == IdlePhase.Idle) { Dismiss(time); return; }
        if (mouseMoved) mouse = time; else keyboard = time;
        if (Phase == IdlePhase.Notice && !Inactive(time)) Phase = IdlePhase.Active;
    }

    private long InactiveMilliseconds(long time) => time - Math.Min(mouse, keyboard);
    private bool Inactive(long time) => InactiveMilliseconds(time) >= threshold;
    public long ConfirmedSeconds(long time) => Phase == IdlePhase.Idle ? InactiveMilliseconds(time) / 1000 : 0;

    public void Tick(long time)
    {
        if (Phase == IdlePhase.Active && Inactive(time))
        {
            noticeAt = time;
            Phase = IdlePhase.Notice;
        }
        else if (Phase == IdlePhase.Notice && time - noticeAt >= 60_000)
            Phase = IdlePhase.Idle;
    }
}
