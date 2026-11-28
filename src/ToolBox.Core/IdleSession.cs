namespace LiuLian.ToolBox;

public enum IdlePhase { Active, Notice, Idle }

// Times are monotonic milliseconds; the caller samples them on the UI thread.
public sealed class IdleSession(int minutes, long now)
{
    private readonly long threshold = minutes * 60_000L;
    private long mouse = now, keyboard = now, noticeAt;
    public IdlePhase Phase { get; private set; }
    private bool keepManualIdle;
    private long ignoreInputUntil;

    public void StartManual(bool endOnInput, long time)
    {
        keepManualIdle = !endOnInput;
        ignoreInputUntil = time + 30_000;
        Phase = IdlePhase.Idle;
    }

    public void Dismiss(long time)
    {
        Phase = IdlePhase.Active;
        keepManualIdle = false;
        ignoreInputUntil = 0;
        mouse = keyboard = time;
    }

    public void Input(bool mouseMoved, long time)
    {
        if (keepManualIdle || time < ignoreInputUntil) return;
        if (Phase == IdlePhase.Idle) { Dismiss(time); return; }
        if (mouseMoved) mouse = time; else keyboard = time;
        if (Phase == IdlePhase.Notice && !Inactive(time)) Phase = IdlePhase.Active;
    }

    private long InactiveMilliseconds(long time) => time - Math.Min(mouse, keyboard);
    private bool Inactive(long time) => InactiveMilliseconds(time) >= threshold;
    // The Bot compares this heartbeat to its configured threshold, including for explicit idle.
    public long ConfirmedSeconds(long time) => Phase == IdlePhase.Idle ? Math.Max(threshold, InactiveMilliseconds(time)) / 1000 : 0;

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
