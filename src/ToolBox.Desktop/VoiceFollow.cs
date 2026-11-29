namespace LiuLian.ToolBox.Desktop;

internal sealed partial class MainForm
{
    private readonly DiscordVoiceRpc discordVoice = new();
    private readonly AutoVoiceFollow autoVoice;
    private Action? refreshVoiceSettings;
    private bool voicePairingChanging, voicePairingAwaitingSync;
    private int voicePairingRevision;

    private bool CanOptInToAutoFollow => state?.Peer is { SameAccount: false } &&
        state?.OwnerId is { Length: > 0 } && !voicePairingChanging && !voicePairingAwaitingSync && !autoVoice.ManualMovePending;
    private bool AutoFollowEnabled => settings.Follow && settings.AutoFollowPeerId is { } id && state?.Peer?.Id == id;

    private string? VoiceFollowStatus => !AutoFollowEnabled ? null :
        voicePairingChanging || voicePairingAwaitingSync ? "Working" :
        state?.OwnerId is not { Length: > 0 } || state?.Peer?.SameAccount == true ? "RpcLinkIdentityRequired" :
        state?.Peer?.Online != true ? "RpcPeerOffline" :
        autoVoice.Authorizing ? "RpcAuthorizing" :
        autoVoice.Busy ? "RpcJoining" :
        autoVoice.WaitingForVoice ? "RpcWaitingForVoice" :
        autoVoice.VoiceConfirmed && autoVoice.Failure is null ? "RpcVoiceConfirmed" :
        autoVoice.Failure ?? (autoVoice.LeftTarget ? "RpcManualDeparture" : autoVoice.CrossedChannels ? "RpcChannelsCrossed" :
            autoVoice.Authorized ? "RpcAuthorized" : null);

    private void UpdateVoiceFollowState()
    {
        if (closing.IsCancellationRequested) return;
        autoVoice.Observe(voicePairingChanging || voicePairingAwaitingSync ? null : state,
            settings.Follow ? settings.AutoFollowPeerId : null, Environment.TickCount64);
        _ = autoVoice.JoinPendingAsync();
    }

    private void RefreshVoiceFollowControls()
    {
        if (closing.IsCancellationRequested) return;
        if (page == "Home") UpdateVoiceGuidance();
        else if (page == "Remote") refreshVoiceSettings?.Invoke();
    }

    private void NotifyVoiceFollowFailure(string code)
    {
        if (!closing.IsCancellationRequested && (!Visible || WindowState == FormWindowState.Minimized ||
            page is not ("Home" or "Remote")))
            Notify(text[code], targetPage: "Home");
    }

    private async Task MoveVoiceWithBot()
    {
        if (autoVoice.ManualMovePending || autoVoice.Busy || autoVoice.WaitingForVoice ||
            voicePairingChanging || voicePairingAwaitingSync) return;
        if (hints.Join is not { } target || state?.Voice is not { Valid: true } current || state.Peer is not { } peer)
            throw new BotError("VoiceFallback");
        autoVoice.ManualMovePending = true;
        RefreshVoiceFollowControls();
        try { await Change("voice/join", new { target = peer.Id, source = current.ChannelId, target.GuildId, target.ChannelId }); }
        finally
        {
            autoVoice.ManualMovePending = false;
            UpdateVoiceFollowState();
            RefreshVoiceFollowControls();
        }
    }

    private async Task ChangeVoicePairing(Func<Task> request)
    {
        if (voicePairingChanging) return;
        voicePairingChanging = true;
        voicePairingAwaitingSync = true;
        InvalidateVencordShare();
        UpdateVoiceFollowState();
        RefreshVoiceFollowControls();
        try { await request(); }
        finally
        {
            // A sync started before the mutation finished cannot re-enable following.
            voicePairingRevision++;
            voicePairingChanging = false;
            if (!closing.IsCancellationRequested) await Poll();
        }
    }

    private Task Unpair(string peerId) => ChangeVoicePairing(async () =>
    {
        var api = client ?? throw new BotError("NotLinked");
        var reply = await api.Post<Reply>("pair/remove", new { target = peerId }, closing.Token);
        if (client != api || closing.IsCancellationRequested) return;
        if (settings.AutoFollowPeerId == peerId)
        {
            settings.AutoFollowPeerId = null;
            Save();
        }
        Report(reply.Code);
    });
}
