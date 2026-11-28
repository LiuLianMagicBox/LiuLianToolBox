namespace LiuLian.ToolBox;

// Driven by snapshots and user actions on the desktop UI thread. An operation keeps
// the slot even after cancellation, so a newer target cannot race its teardown.
internal sealed class AutoVoiceFollow(Func<string, CancellationToken, Task> authorize,
    Func<string, Channel, bool, CancellationToken, Task> join)
{
    private (string Peer, string Owner)? account;
    private Channel? target, local;
    private CancellationTokenSource? operation;
    private bool tried, visited, together, crossed;
    private string? authFailure, joinFailure;
    private long observedAt;
    private long? confirmBy;

    internal event Action? Changed;
    internal event Action<string>? Failed;
    internal bool Busy => operation is not null;
    internal bool Authorizing { get; private set; }
    internal bool Authorized { get; private set; }
    internal bool ManualMovePending { get; set; }
    internal bool WaitingForVoice => confirmBy.HasValue;
    internal bool VoiceConfirmed => tried && together;
    internal bool LeftTarget => visited && !together;
    internal bool CrossedChannels => crossed;
    internal string? Failure => authFailure ?? joinFailure;
    internal bool AuthorizationBlocked => authFailure is not null;
    internal bool CanAuthorize => account is not null && !Busy && !WaitingForVoice && !ManualMovePending;
    internal bool CanRetry => account is not null && target is not null && !together && !Busy && !ManualMovePending &&
        authFailure is null && (joinFailure is not null || LeftTarget || crossed);

    internal void Observe(Snapshot? snapshot, string? optedPeer, long now)
    {
        var peer = snapshot?.Peer;
        (string Peer, string Owner)? current = peer is { Online: true, SameAccount: false } &&
            peer.Id == optedPeer && snapshot?.OwnerId is { Length: > 0 } owner ? (peer.Id, owner) : null;
        var destination = current is not null && peer?.Voice is { Valid: true } channel ? channel : null;
        bool accountChanged = current != account;
        bool targetChanged = target is null ? destination is not null : !target.SamePlace(destination);
        var localVoice = snapshot?.Voice is { Valid: true } voice ? voice : null;
        // If both sides simultaneously followed into each other's old channels, do not swap back.
        var swapped = !accountChanged && targetChanged && tried && target?.SamePlace(localVoice) == true &&
            local?.SamePlace(destination) == true;
        if (accountChanged) { authFailure = null; Authorized = false; }
        if (accountChanged || targetChanged)
        {
            tried = visited = false;
            crossed = swapped;
            joinFailure = null;
            confirmBy = null;
        }
        account = current;
        target = destination;
        observedAt = now;
        local = localVoice;
        together = target?.SamePlace(local) == true;
        if (together)
        {
            visited = true;
            crossed = false;
            joinFailure = null;
            confirmBy = null;
        }
        else if (confirmBy is { } deadline && now >= deadline)
        {
            confirmBy = null;
            Fail("RpcVoiceUnconfirmed", false);
        }
        if (accountChanged || (!Authorizing && (targetChanged || together))) operation?.Cancel();
    }

    internal async Task JoinPendingAsync()
    {
        while (!Busy && !ManualMovePending && !tried && !visited && !crossed && authFailure is null &&
            account is { } current && target is { } destination)
        {
            tried = true;
            await RunAsync(current.Owner, destination, local is not null);
        }
    }

    internal async Task AuthorizeAsync()
    {
        if (!CanAuthorize || account is not { } current) return;
        await RunAsync(current.Owner, null, false);
        await JoinPendingAsync();
    }

    internal Task RetryAsync()
    {
        if (!CanRetry) return Task.CompletedTask;
        tried = visited = crossed = false;
        joinFailure = null;
        return JoinPendingAsync();
    }

    private async Task RunAsync(string owner, Channel? destination, bool allowMove)
    {
        using var request = new CancellationTokenSource();
        operation = request;
        Authorizing = destination is null;
        Changed?.Invoke();
        try
        {
            if (destination is null)
            {
                await authorize(owner, request.Token);
                if (request.IsCancellationRequested) return;
                authFailure = joinFailure = null;
                Authorized = true;
                tried = false;
                confirmBy = null;
            }
            else
            {
                await join(owner, destination, allowMove, request.Token);
                if (!request.IsCancellationRequested) { Authorized = true; confirmBy = observedAt + 12_000; }
            }
        }
        catch (BotError ex)
        {
            if (!request.IsCancellationRequested) Fail(ex.Code, Authorizing);
        }
        catch (OperationCanceledException)
        {
            if (!request.IsCancellationRequested)
                Fail(Authorizing ? "RpcAuthorizationRequired" : "RpcJoinFailed", Authorizing);
        }
        finally
        {
            operation = null;
            Authorizing = false;
            Changed?.Invoke();
        }
    }

    private void Fail(string code, bool authorization)
    {
        if (authorization || code is "RpcAuthorizationRequired" or "RpcAccountMismatch" or
            "RpcExchangeFailed" or "RpcInvalidClient" or "RpcInvalidGrant" or "RpcSessionRejected")
        {
            Authorized = false;
            authFailure = code;
        }
        else joinFailure = code;
        Failed?.Invoke(code);
    }
}
