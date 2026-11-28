using LiuLian.ToolBox;
using Xunit;

namespace ToolBox.Tests;

public class AutoVoiceFollowTests
{
    private const string Owner = "1001", PeerId = "paired";
    private static readonly Channel First = new("10", "20"), Second = new("10", "21"), Third = new("11", "22");

    private static Snapshot Sync(Channel? local, Channel? peer) => new Snapshot("pc", "PC", local,
        new(PeerId, "Peer", true, false, peer, []), "", [], "", null, null, [], []) { OwnerId = Owner };

    [Fact]
    public async Task OnlyTheOptedInOnlinePeerAndLinkedOwnerCanTriggerFollowing()
    {
        var calls = new List<string>();
        var follow = new AutoVoiceFollow((_, _) => Task.CompletedTask,
            (owner, _, _, _) => { calls.Add(owner); return Task.CompletedTask; });
        var sync = Sync(null, First);
        var inputs = new[]
        {
            (sync, (string?)null),
            (sync, "different-peer"),
            (sync with { OwnerId = null }, PeerId),
            (sync with { Peer = sync.Peer! with { Online = false } }, PeerId),
            (sync with { Peer = sync.Peer! with { SameAccount = true } }, PeerId),
            (Sync(null, new("10", "not-a-channel")), PeerId)
        };
        foreach (var (snapshot, consent) in inputs)
        {
            follow.Observe(snapshot, consent, 0);
            await follow.JoinPendingAsync();
        }
        Assert.Empty(calls);
        follow.Observe(sync, PeerId, 0);
        await follow.JoinPendingAsync();
        Assert.Equal(Owner, Assert.Single(calls));
    }

    [Fact]
    public async Task JoinsDisconnectedAndMovesConnectedOncePerTargetUntilPeerLeaves()
    {
        var calls = new List<(Channel, bool)>();
        var follow = new AutoVoiceFollow((_, _) => Task.CompletedTask,
            (_, target, allowMove, _) => { calls.Add((target, allowMove)); return Task.CompletedTask; });
        follow.Observe(Sync(null, First), PeerId, 0);
        await follow.JoinPendingAsync();
        follow.Observe(Sync(null, First with { ChannelName = "Renamed" }), PeerId, 1000);
        await follow.JoinPendingAsync();
        follow.Observe(Sync(First, Second), PeerId, 2000);
        await follow.JoinPendingAsync();
        follow.Observe(Sync(First, null), PeerId, 3000);
        await follow.JoinPendingAsync();
        follow.Observe(Sync(First, Second), PeerId, 4000);
        await follow.JoinPendingAsync();
        Assert.Equal(new[] { (First, false), (Second, true), (Second, true) }, calls);
    }

    [Fact]
    public async Task ManualDepartureDoesNotTriggerAnotherJoinToTheSameChannel()
    {
        var calls = new List<Channel>();
        var follow = new AutoVoiceFollow((_, _) => Task.CompletedTask,
            (_, target, _, _) => { calls.Add(target); return Task.CompletedTask; });
        follow.Observe(Sync(First, First), PeerId, 0);
        await follow.JoinPendingAsync();
        follow.Observe(Sync(null, First), PeerId, 1000);
        await follow.JoinPendingAsync();
        follow.Observe(Sync(Third, First), PeerId, 2000);
        await follow.JoinPendingAsync();
        Assert.True(follow.LeftTarget);
        Assert.True(follow.CanRetry);
        Assert.Empty(calls);
        follow.Observe(Sync(Third, Second), PeerId, 3000);
        await follow.JoinPendingAsync();
        Assert.False(follow.LeftTarget);
        Assert.Equal(Second, Assert.Single(calls));
    }

    [Fact]
    public async Task SimultaneousChannelSwapDoesNotStartASecondSwap()
    {
        var calls = new List<Channel>();
        var follow = new AutoVoiceFollow((_, _) => Task.CompletedTask,
            (_, target, _, _) => { calls.Add(target); return Task.CompletedTask; });
        follow.Observe(Sync(First, Second), PeerId, 0);
        await follow.JoinPendingAsync();
        follow.Observe(Sync(Second, First), PeerId, 1000);
        await follow.JoinPendingAsync();
        Assert.Equal(Second, Assert.Single(calls));
        Assert.True(follow.CrossedChannels);
        Assert.True(follow.CanRetry);
        follow.Observe(Sync(Second, Third), PeerId, 2000);
        await follow.JoinPendingAsync();
        Assert.Equal(new[] { Second, Third }, calls);
    }

    [Fact]
    public async Task DrainsCanceledJoinAndDispatchesOnlyLatestTarget()
    {
        var firstMayFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<(Channel, CancellationToken)>();
        var follow = new AutoVoiceFollow((_, _) => Task.CompletedTask,
            (_, target, _, token) =>
            {
                calls.Add((target, token));
                return target == First ? firstMayFinish.Task : Task.CompletedTask;
            });
        follow.Observe(Sync(null, First), PeerId, 0);
        var inFlight = follow.JoinPendingAsync();
        follow.Observe(Sync(null, Second), PeerId, 1000);
        follow.Observe(Sync(null, Third), PeerId, 2000);
        await follow.JoinPendingAsync();
        Assert.True(Assert.Single(calls).Item2.IsCancellationRequested);
        Assert.True(follow.Busy);
        firstMayFinish.SetException(new BotError("RpcJoinFailed"));
        await inFlight;
        Assert.Equal(new[] { First, Third }, calls.Select(c => c.Item1));
        Assert.Null(follow.Failure);
    }

    [Fact]
    public async Task ManualBotMoveBlocksDiscordCommandsUntilItFinishes()
    {
        var calls = new List<Channel>();
        var authorizationCount = 0;
        var follow = new AutoVoiceFollow((_, _) => { authorizationCount++; return Task.CompletedTask; },
            (_, target, _, _) => { calls.Add(target); return Task.CompletedTask; }) { ManualMovePending = true };
        follow.Observe(Sync(null, First), PeerId, 0);
        await follow.JoinPendingAsync();
        await follow.AuthorizeAsync();
        Assert.Empty(calls);
        Assert.Equal(0, authorizationCount);
        follow.Observe(Sync(null, Second), PeerId, 1000);
        follow.ManualMovePending = false;
        await follow.JoinPendingAsync();
        Assert.Equal(Second, Assert.Single(calls));
    }

    [Theory]
    [InlineData("offline")]
    [InlineData("new-peer")]
    [InlineData("disabled")]
    [InlineData("unlinked")]
    public async Task ScopeResetCancelsAuthorizationAndRequiresFreshSyncBeforeJoining(string reset)
    {
        var authorizeMayFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<Channel>();
        CancellationToken authorizeToken = default;
        var follow = new AutoVoiceFollow((_, token) => { authorizeToken = token; return authorizeMayFinish.Task; },
            (_, target, _, _) => { calls.Add(target); return Task.CompletedTask; });
        var sync = Sync(null, First);
        follow.Observe(sync, PeerId, 0);
        var inFlight = follow.AuthorizeAsync();
        follow.Observe(reset switch
        {
            "offline" => sync with { Peer = sync.Peer! with { Online = false } },
            "new-peer" => sync with { Peer = sync.Peer! with { Id = "new-peer" } },
            "unlinked" => null,
            _ => sync
        }, reset == "disabled" ? null : PeerId, 1000);
        Assert.True(authorizeToken.IsCancellationRequested);
        Assert.False(follow.CanAuthorize);
        await follow.JoinPendingAsync();
        authorizeMayFinish.SetResult();
        await inFlight;
        Assert.Empty(calls);
        follow.Observe(Sync(null, Second), PeerId, 2000);
        await follow.JoinPendingAsync();
        Assert.Equal(Second, Assert.Single(calls));
    }

    [Theory]
    [InlineData("RpcAuthorizationRequired")]
    [InlineData("RpcAccountMismatch")]
    [InlineData("RpcExchangeFailed")]
    [InlineData("RpcInvalidGrant")]
    [InlineData("RpcInvalidClient")]
    [InlineData("RpcSessionRejected")]
    public async Task AuthorizationFailureWaitsForExplicitActionAndUsesCurrentTarget(string code)
    {
        var authorizeMayFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<Channel>();
        var authorizationCount = 0;
        var follow = new AutoVoiceFollow((_, _) => { authorizationCount++; return authorizeMayFinish.Task; },
            (_, target, _, _) =>
            {
                calls.Add(target);
                return target == First ? Task.FromException(new BotError(code)) : Task.CompletedTask;
            });
        follow.Observe(Sync(null, First), PeerId, 0);
        await follow.JoinPendingAsync();
        Assert.Equal(code, follow.Failure);
        Assert.False(follow.CanRetry);
        follow.Observe(Sync(null, Second), PeerId, 1000);
        await follow.JoinPendingAsync();
        Assert.Equal(First, Assert.Single(calls));
        Assert.Equal(0, authorizationCount);
        var inFlight = follow.AuthorizeAsync();
        follow.Observe(Sync(null, Third), PeerId, 2000);
        authorizeMayFinish.SetResult();
        await inFlight;
        Assert.Equal(1, authorizationCount);
        Assert.Equal(new[] { First, Third }, calls);
        Assert.True(follow.Authorized);
    }

    [Fact]
    public async Task RpcAcknowledgmentDoesNotConfirmVoiceAndManualRetryWaitsForSync()
    {
        int attempts = 0;
        var follow = new AutoVoiceFollow((_, _) => Task.CompletedTask,
            (_, _, _, _) => { attempts++; return Task.CompletedTask; });
        follow.Observe(Sync(null, First), PeerId, 0);
        await follow.JoinPendingAsync();
        Assert.True(follow.WaitingForVoice);
        Assert.False(follow.VoiceConfirmed);
        Assert.False(follow.CanRetry);
        follow.Observe(Sync(null, First), PeerId, 12_000);
        await follow.JoinPendingAsync();
        Assert.Equal("RpcVoiceUnconfirmed", follow.Failure);
        Assert.True(follow.CanRetry);
        Assert.Equal(1, attempts);
        await follow.RetryAsync();
        Assert.Equal(2, attempts);
        follow.Observe(Sync(First, First), PeerId, 13_000);
        Assert.False(follow.WaitingForVoice);
        Assert.True(follow.VoiceConfirmed);
        Assert.Null(follow.Failure);
        follow.Observe(Sync(null, First), PeerId, 14_000);
        await follow.JoinPendingAsync();
        Assert.Equal(2, attempts);
    }
}
