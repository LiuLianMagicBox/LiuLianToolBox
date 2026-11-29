using System.Media;
using System.Security.Cryptography;
using System.Text.Json;

namespace LiuLian.ToolBox.Desktop;

internal sealed partial class MainForm : Form
{
    private readonly SettingsStore store;
    private readonly Font desktopFont;
    private readonly Icon appIcon = new(typeof(MainForm), "Assets.ToolBox.ico");
    private readonly Settings settings;
    private readonly VencordShareLease shareLease;
    private readonly DeviceActions actions;
    private readonly VoiceGuide guide = new();
    private readonly CancellationTokenSource closing = new();
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    private readonly NotifyIcon tray = new() { Text = "LiuLianToolBox" };
    private readonly ContextMenuStrip trayMenu = new();
    private Catalog text;
    private BotClient? client;
    private Snapshot? state;
    private Guidance hints = new(null, null, false, false);
    private readonly ShareSourceRefresh shareSourceRefresh = new();
    private int shareRevision, shareChanges;
    private string page = "Home", lastKey = "NoActions", connectionKey = "NotLinked";
    private object?[] lastArgs = [];
    private string[] alarmAcks = [];
    private bool polling;
    private bool exiting, backgroundHintShown;
    private string? balloonPage;
    private DateTime nextPoll;
    private IdleSession? idleSession;
    private IdleInputMonitor? idleInput;
    private IdleNotice? idleNotice;
    private int idleMinutes;

    public MainForm(SettingsStore store, Settings settings, VencordShareLease shareLease, EventWaitHandle openWindow)
    {
        this.store = store; this.settings = settings;
        this.shareLease = shareLease;
        text = new(settings.Language);
        actions = new(settings, Save, DeviceActions.OpenProgram);
        autoVoice = new(discordVoice.AuthorizeAsync, discordVoice.JoinAsync);
        autoVoice.Changed += RefreshVoiceFollowControls;
        autoVoice.Failed += NotifyVoiceFollowFailure;
        Text = "LiuLianToolBox";
        AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi;
        Font = desktopFont = DesktopFont(settings.Language);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = appIcon;
        tray.Icon = Icon;
        var open = trayMenu.Items.Add(text["TrayOpen"], null, (_, _) => OpenWindow());
        var info = trayMenu.Items.Add(text["Info"], null, (_, _) => OpenUpdatePage());
        var exit = trayMenu.Items.Add(text["TrayExit"], null, (_, _) => { exiting = true; Close(); });
        trayMenu.Opening += (_, _) =>
        {
            open.Text = text["TrayOpen"];
            info.Text = availableUpdate is { } update ? text.Format("UpdateTrayAvailable", update.Tag) : text["Info"];
            exit.Text = text["TrayExit"];
        };
        tray.ContextMenuStrip = trayMenu;
        tray.DoubleClick += (_, _) => OpenWindow();
        tray.BalloonTipClicked += (_, _) =>
        {
            if (balloonPage is { } target) Navigate(target);
            OpenWindow();
        };
        tray.Visible = true;
        if (settings.ProtectedToken.Length > 0)
        {
            try
            {
                client = new(WindowsEnvironment.Unprotect(settings.ProtectedToken));
                connectionKey = "BotUnavailable";
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or BotError) { connectionKey = "Unauthorized"; }
        }
        timer.Tick += async (_, _) =>
        {
            if (openWindow.WaitOne(0)) OpenWindow();
            await Tick();
        };
        timer.Tick += async (_, _) =>
        {
            if (!updateBusy && Environment.TickCount64 >= nextUpdateCheck) await CheckForUpdate(automatic: true);
        };
    }

    private static Font DesktopFont(string language)
    {
        var preferred = language == "ZH_CN" ? "Microsoft YaHei UI" : "Microsoft JhengHei UI";
        foreach (var name in new[] { preferred, "Noto Sans CJK TC", "WenQuanYi Zen Hei" })
        {
            try
            {
                using var family = new FontFamily(name);
                if (family.IsStyleAvailable(FontStyle.Regular)) return new Font(family, 10.5f);
            }
            catch (ArgumentException) { }
        }
        return new Font((SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont).FontFamily, 10.5f);
    }

    public void Start(bool background)
    {
        // A hidden window still needs a handle for session shutdown and tray Exit.
        _ = Handle;
        var work = Screen.FromControl(this).WorkingArea;
        MinimumSize = new Size(Math.Min(D(650), work.Width), Math.Min(D(450), work.Height));
        ClientSize = new Size(D(1060), D(696));
        Size = new Size(Math.Min(Width, work.Width), Math.Min(Height, work.Height));
        CenterToScreen();
        BuildShell();
        if (!background) Show();
        timer.Start();
    }

    private void OpenWindow()
    {
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Show();
        Activate();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel || exiting || e.CloseReason != CloseReason.UserClosing) return;
        e.Cancel = true;
        Hide();
        if (!backgroundHintShown)
        {
            backgroundHintShown = true;
            Notify(text["BackgroundHint"]);
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        timer.Stop(); timer.Dispose(); closing.Cancel(); client?.Dispose();
        shareLease.Retract();
        autoVoice.Observe(null, null, Environment.TickCount64);
        discordVoice.Dispose();
        ConfigureIdle(null);
        releases.Dispose();
        tray.Visible = false; tray.Dispose(); trayMenu.Dispose(); closing.Dispose();
        base.OnFormClosed(e);
    }

    private void Save() => store.Save(settings);
    private void Report(string key, params object?[] args)
    {
        lastKey = key; lastArgs = args; lastAt = DateTimeOffset.Now;
        feedbackPage = page;
        UpdateFeedback();
    }

    private async Task Tick()
    {
        if (closing.IsCancellationRequested) return;
        try
        {
            shareLease.Expire();
            if (idleSession is { } session)
            {
                var previous = session.Phase;
                session.Tick(Environment.TickCount64);
                if (session.Phase != previous) UpdateIdleNotice();
            }
            foreach (var alarm in actions.TakeDue(DateTimeOffset.UtcNow))
            {
                Report("AlarmRing", settings.Name, alarm.Due.ToLocalTime().ToString("g"));
                SystemSounds.Exclamation.Play(); Notify(text.Format(lastKey, lastArgs));
            }
            if (!polling && client is not null && DateTime.UtcNow >= nextPoll) await Poll();
        }
        catch (Exception ex) when (Recoverable(ex)) { if (!IsDisposed) Report(Error(ex)); }
    }

    private async Task Poll()
    {
        var api = client;
        if (polling || api is null) return;
        polling = true;
        var mailboxAtStart = mailboxRevision;
        var voicePairingAtStart = voicePairingRevision;
        var shareAtStart = shareRevision;
        var syncStarted = shareLease.Timestamp();
        try
        {
            using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
            heartbeat.CancelAfter(TimeSpan.FromSeconds(7));
            var snapshot = await api.Post<Snapshot>("sync", new { settings.Name,
                apps = settings.Apps.Select(a => new AppEntry(a.Id, a.Name)).ToArray(),
                idleSeconds = idleSession?.ConfirmedSeconds(Environment.TickCount64) ?? 0, acks = alarmAcks }, heartbeat.Token);
            if (client != api || closing.IsCancellationRequested || voicePairingAtStart != voicePairingRevision) return;
            if (snapshot.Id != settings.DeviceId) throw new BotError("Unauthorized");
            connectionKey = "Online";
            // A heartbeat already in flight when a mailbox save completed may carry the old settings.
            if (mailboxAtStart != mailboxRevision && snapshot.Mailbox is not null && mailboxDraft is { } mail)
                snapshot = snapshot with { Mailbox = mail.Confirmed };
            if (!voicePairingChanging) voicePairingAwaitingSync = false;
            var forgetAutoFollow = !voicePairingChanging && settings.AutoFollowPeerId is { } optedPeer && snapshot.Peer?.Id != optedPeer;
            if (forgetAutoFollow) settings.AutoFollowPeerId = null;
            SetState(snapshot, !voicePairingChanging && shareChanges == 0 && shareAtStart == shareRevision ? syncStarted : null);
            if (forgetAutoFollow)
            {
                try { Save(); }
                catch (Exception ex) when (Recoverable(ex)) { Report(Error(ex)); }
            }
            alarmAcks = actions.AcceptAlarms(snapshot.Alarms);
            actions.ForgetAcknowledgedAlarms(alarmAcks);
            foreach (var job in snapshot.Launches)
            {
                var result = actions.Receive(snapshot, job, DateTimeOffset.UtcNow);
                Report(result);
                await api.Post<Reply>("result", new { job.Id, result }, closing.Token);
            }
        }
        catch (Exception ex) when (Recoverable(ex))
        {
            if (client == api && !closing.IsCancellationRequested)
            {
                connectionKey = Error(ex);
                if (connectionKey == "Unauthorized") { client = null; api.Dispose(); ResetMailbox(); }
                SetState(null);
            }
        }
        finally { nextPoll = DateTime.UtcNow.AddSeconds(1); polling = false; }
    }

    private void ConfigureIdle(IdleSettings? config)
    {
        var minutes = config is { Enabled: true } ? config.Minutes : 0;
        if (idleMinutes == minutes) return;
        idleMinutes = minutes;
        idleSession = null;
        UpdateIdleNotice();
        if (minutes <= 0)
        {
            idleInput?.Dispose();
            idleInput = null;
            return;
        }
        try
        {
            idleInput ??= new IdleInputMonitor(OnIdleInput);
            idleSession = new IdleSession(minutes, Environment.TickCount64);
            UpdateManualIdleButton();
        }
        catch (System.ComponentModel.Win32Exception) { Report("IdleMonitorFailed"); }
    }

    private void OnIdleInput(bool mouseMoved)
    {
        if (idleSession is not { } session) return;
        var previous = session.Phase;
        session.Input(mouseMoved, Environment.TickCount64);
        if (previous != session.Phase) UpdateIdleNotice();
    }

    private ToolButton? manualIdleButton;

    private void UpdateManualIdleButton()
    {
        if (manualIdleButton is { IsDisposed: false } button)
            button.Available = idleSession is { Phase: not IdlePhase.Idle };
    }

    private void UpdateIdleNotice()
    {
        UpdateManualIdleButton();
        switch (idleSession?.Phase)
        {
            case IdlePhase.Notice:
            case IdlePhase.Idle:
                if (idleNotice is not null)
                {
                    if (idleSession.Phase == IdlePhase.Idle) idleNotice.Confirm(text);
                    break;
                }
                var notice = new IdleNotice(text, Font, appIcon);
                if (idleSession.Phase == IdlePhase.Idle) notice.Confirm(text);
                idleNotice = notice;
                notice.FormClosed += (_, _) =>
                {
                    idleNotice = null;
                    idleSession?.Dismiss(Environment.TickCount64);
                    UpdateManualIdleButton();
                };
                notice.Show();
                break;
            case null:
            case IdlePhase.Active:
                idleNotice?.Close();
                break;
        }
    }

    private void InvalidateVencordShare()
    {
        shareRevision++;
        shareSourceRefresh.SetTarget(null);
        shareLease.Retract();
    }

    private void SetState(Snapshot? next, long? shareSyncStarted = null)
    {
        var old = state;
        state = next;
        var target = shareSyncStarted.HasValue ? ShareSourceRefresh.FindTarget(client, next, settings) : null;
        if (shareSourceRefresh.SetTarget(target) || target is not { Automatic: true }) shareLease.Retract();
        UpdateVoiceFollowState();
        if (next?.Mailbox is { } mail) UpdateMailbox(mail);
        ConfigureIdle(next?.Idle);
        UpdateGuidance();
        if (shareSyncStarted is { } started && shareSourceRefresh.TryBegin(started, out var scan))
            _ = RefreshShareSource(scan, text);
        var newMenu = Catalog.Menu(next).ToArray();
        if (!newMenu.Contains(page)) { page = "Home"; Render(); return; }
        if (!Catalog.Menu(old).SequenceEqual(newMenu)) BuildNavigation();
        UpdateSidebar();
        switch (page)
        {
            case "Home": UpdateHome(); break;
            case "Remote" when (old is null) != (next is null) || old?.Peer?.Id != next?.Peer?.Id:
            case "Bot" when (old is null) != (next is null):
                Render(); break;
            case "Remote": UpdatePresenter(old, next); refreshVoiceSettings?.Invoke(); break;
            case "Bot": UpdateDefaultDevice(old, next); break;
        }
    }

    private async Task RefreshShareSource(ShareSourceRefresh.Scan scan, Catalog catalog)
    {
        (LocalShareSource? Selected, List<LocalShareSource>? Candidates) result = default;
        try
        {
            result = await Task.Run(() => DiscoverShareSource(scan.Target, catalog));
        }
        catch (Exception ex) when (Recoverable(ex) || ex is System.Runtime.InteropServices.ExternalException)
        {
            // An unavailable source or failed enumeration cannot prove a safe unattended share.
        }

        var actual = closing.IsCancellationRequested || voicePairingChanging || voicePairingAwaitingSync || shareChanges != 0
            ? null : ShareSourceRefresh.FindTarget(client, state, settings);
        if (!shareSourceRefresh.Complete(scan, actual, result.Selected)) return;

        // Even if a matching heartbeat arrived during enumeration, use the one that authorized this scan.
        // Publish also rejects a scan whose original heartbeat has already expired.
        if (scan.Target.Automatic && state is { } snapshot)
            shareLease.Publish(snapshot, settings, result.Selected, result.Candidates, scan.SyncStarted);
        UpdateGuidance();
        if (page == "Home") UpdateVoiceGuidance();
    }

    private static (LocalShareSource?, List<LocalShareSource>) DiscoverShareSource(ShareSourceRefresh.Target target, Catalog catalog)
    {
        var sourceId = target.SourceId;
        List<LocalShareSource> candidates;
        if (sourceId.StartsWith("camera:", StringComparison.Ordinal))
        {
            candidates = [];
            Webcams.AppendTo(candidates, catalog, target.Automatic ? sourceId : null);
        }
        else
            candidates = WindowsEnvironment.Sources(catalog,
                sourceId.StartsWith("screen:", StringComparison.Ordinal) ? "screen" : "window", sourceId, target.Automatic);
        return (candidates.Find(x => x.Id == sourceId), candidates);
    }

    private void UpdateGuidance()
    {
        var source = settings.Source;
        // Until the first lookup finishes, don't tell an eligible presenter to reselect an untested source.
        var awaitingSource = !shareSourceRefresh.HasResult && source is not null && ShareSourceRefresh.SharingPeer(state) is not null;
        hints = guide.Update(awaitingSource ? null : state, settings.Follow, source, shareSourceRefresh.Source is not null);
        if (hints.NotifyJoin && !AutoFollowEnabled) Notify(text.Format("JoinHint", LocationText(hints.Join)), targetPage: "Home");
        if (hints.NotifyShare) Notify(ShareText(), targetPage: "Home");
    }

    private string LocationText(Channel? channel) => channel is { Valid: true }
        ? text.Format("VoiceLocation", channel.GuildName ?? channel.GuildId, channel.ChannelName ?? channel.ChannelId) : text["NotInVoice"];
    private string ShareText() => hints.Share == "GoLive" ? text.Format("GoLive", shareSourceRefresh.Source?.Name ?? settings.Source?.Name) : text["Reselect"];
    private void Notify(string message, string? targetPage = null)
    {
        balloonPage = targetPage;
        tray.ShowBalloonTip(5000, "LiuLianToolBox", message, ToolTipIcon.Info);
    }

    private static bool Recoverable(Exception ex) => ex is BotError or HttpRequestException or IOException or
        UnauthorizedAccessException or OperationCanceledException or JsonException or CryptographicException or
        System.ComponentModel.Win32Exception or ObjectDisposedException;
    private static string Error(Exception ex) => ex switch
    {
        BotError err => err.Code,
        IOException or UnauthorizedAccessException or CryptographicException => "SettingsError",
        System.ComponentModel.Win32Exception => "LaunchFailed",
        _ => "BotUnavailable"
    };

    private async Task Do(ToolButton sender, Func<Task> run)
    {
        sender.Busy = true;
        try { await run(); }
        catch (Exception ex) when (Recoverable(ex))
        {
            if (!closing.IsCancellationRequested) Report(Error(ex));
            if (ex is BotError { Code: "Denied" or "Unauthorized" } && client is not null) await Poll();
        }
        finally { if (!sender.IsDisposed) sender.Busy = false; }
    }

    private async Task Change(string route, object body)
    {
        if (client is null) throw new BotError("NotLinked");
        var changesShare = route is "pair/share" or "voice/join";
        if (changesShare)
        {
            shareChanges++;
            InvalidateVencordShare();
        }
        Reply reply;
        try { reply = await client.Post<Reply>(route, body, closing.Token); }
        catch (Exception ex) when (route == "launch" && ex is HttpRequestException or OperationCanceledException)
        { throw new BotError("Uncertain"); }
        finally
        {
            if (changesShare)
            {
                shareChanges--;
                shareRevision++;
            }
        }
        Report(reply.Code);
        await Poll();
    }

    private sealed record Choice(string Id, string Label) { public override string ToString() => Label; }
    private static void Choices(ComboBox box, IEnumerable<Choice> choices, string? selected = null)
    {
        var items = choices.ToArray();
        if (!box.Items.Cast<Choice>().SequenceEqual(items))
        {
            box.BeginUpdate(); box.Items.Clear(); box.Items.AddRange(items); box.EndUpdate();
        }
        var index = Array.FindIndex(items, i => i.Id == selected);
        box.SelectedIndex = index >= 0 ? index : items.Length == 0 ? -1 : 0;
    }
    private static string Selected(ComboBox box) => (box.SelectedItem as Choice)?.Id ?? "";
}
