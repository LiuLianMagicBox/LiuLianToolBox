using System.Diagnostics;
using System.Runtime.InteropServices;

namespace LiuLian.ToolBox.Desktop;

internal sealed partial class MainForm
{
    private ComboBox? defaultDevices, presenterChoice;
    private SwitchBox? shareSwitch;
    private MailboxDraft? mailboxDraft;
    private BotClient? mailboxRequest;
    private Action? refreshMailbox;
    private int mailboxRevision;

    private void CurrentPage()
    {
        var device = Card("DevicePreferences", Glyph.Settings);
        var name = Input(device, "PCName", settings.Name, 64);
        var (left, right) = FieldPair(device);
        var language = Combo(left, "Language");
        Choices(language, [new("ZH_TW", "繁體中文"), new("ZH_CN", "简体中文"), new("EN", "English")], settings.Language);
        var appearance = Combo(right, "Appearance");
        Choices(appearance, [new("System", text["SystemTheme"]), new("Light", text["LightTheme"]), new("Dark", text["DarkTheme"])], settings.Appearance);

        var allowed = Card("AllowedApps", Glyph.Apps);
        var empty = Note(allowed, text["NoLocalApps"]);
        var apps = new ListBox { AccessibleName = text["LocalApps"], Dock = DockStyle.Top, BorderStyle = BorderStyle.FixedSingle,
            DrawMode = DrawMode.OwnerDrawFixed, IntegralHeight = false, ItemHeight = Math.Max(D(46), Font.Height + smallFont.Height + D(9)),
            DisplayMember = nameof(LocalApp.Name), Margin = Gap(6) };
        apps.DrawItem += (_, e) =>
        {
            if (e.Index < 0 || e.Index >= apps.Items.Count) return;
            var app = (LocalApp)apps.Items[e.Index]!;
            bool selected = (e.State & DrawItemState.Selected) != 0;
            var fg = selected ? colors.AccentInk : colors.Ink;
            using var bg = new SolidBrush(selected ? colors.Soft : colors.Field);
            e.Graphics.FillRectangle(bg, e.Bounds);
            var x = e.Bounds.Left + D(10);
            var width = Math.Max(1, e.Bounds.Width - D(20));
            const TextFormatFlags flags = TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
            TextRenderer.DrawText(e.Graphics, app.Name, boldFont, new Rectangle(x, e.Bounds.Top + D(2), width, boldFont.Height + D(2)), fg, flags);
            TextRenderer.DrawText(e.Graphics, app.Path, smallFont, new Rectangle(x, e.Bounds.Top + boldFont.Height + D(4), width, smallFont.Height + D(3)), selected ? fg : colors.Muted, flags);
            if ((e.State & DrawItemState.Focus) != 0) e.DrawFocusRectangle();
        };
        AddRow(allowed, apps);
        var bar = Actions(allowed);
        ToolButton? remove = null;
        void ShowApps(string? id)
        {
            var saved = settings.Apps;
            apps.BeginUpdate(); apps.Items.Clear(); apps.Items.AddRange(saved.Cast<object>().ToArray());
            var index = saved.FindIndex(a => a.Id == id);
            apps.SelectedIndex = index >= 0 ? index : saved.Count == 0 ? -1 : 0;
            apps.Height = saved.Count == 0 ? 0 : Math.Min(3, saved.Count) * apps.ItemHeight + D(3);
            apps.Margin = saved.Count == 0 ? Padding.Empty : Gap(6);
            apps.Visible = saved.Count > 0; empty.Visible = saved.Count == 0; apps.EndUpdate();
            if (remove is not null) remove.Available = apps.SelectedIndex >= 0;
        }
        Task SaveApps(List<LocalApp> next, string? selected)
        {
            var previous = settings.Apps;
            settings.Apps = next;
            try { Save(); }
            catch { settings.Apps = previous; throw; }
            ShowApps(selected); Report("Saved");
            return Poll();
        }
        ButtonFor(bar, "AddApp", Glyph.Plus, () =>
        {
            using var dialog = new OpenFileDialog { Filter = text["AppFilter"] + "|*.exe", CheckFileExists = true };
            if (dialog.ShowDialog(this) != DialogResult.OK) return Task.CompletedTask;
            if (!Path.GetExtension(dialog.FileName).Equals(".exe", StringComparison.OrdinalIgnoreCase)) throw new BotError("InvalidInput");
            var existing = settings.Apps.Find(a => string.Equals(a.Path, dialog.FileName, StringComparison.OrdinalIgnoreCase));
            if (existing is not null) { ShowApps(existing.Id); return Task.CompletedTask; }
            if (settings.Apps.Count >= 128) throw new BotError("TooMany");
            var label = Path.GetFileNameWithoutExtension(dialog.FileName);
            var added = new LocalApp(Guid.NewGuid().ToString("N"), label[..Math.Min(100, label.Length)], dialog.FileName);
            return SaveApps([.. settings.Apps, added], added.Id);
        });
        remove = ButtonFor(bar, "Remove", Glyph.Remove, () => apps.SelectedItem is LocalApp app
            ? SaveApps(settings.Apps.FindAll(a => a.Id != app.Id), null) : Task.CompletedTask, ButtonKind.Danger);
        apps.SelectedIndexChanged += (_, _) => remove.Available = apps.SelectedIndex >= 0;
        ShowApps(null);

        var sharing = Card("Source", Glyph.Share);
        var sources = Combo(sharing, "Source", false);
        List<LocalShareSource> available = [];
        void LoadSources(string? id)
        {
            available = WindowsEnvironment.Sources(text);
            Webcams.AppendTo(available, text);
            var choices = new List<Choice> { new("", text["ChooseSource"]) };
            foreach (var candidate in available)
                if (candidate.Id is { } sourceId) choices.Add(new(sourceId, candidate.Name));
            if (settings.Source is { } saved && !available.Exists(s => s.Id == saved.Id))
                choices.Add(new(saved.Id, text.Format("UnavailableSource", saved.Name)));
            Choices(sources, choices, id);
        }
        LoadSources(settings.Source?.Id);
        ButtonFor(Actions(sharing), "Refresh", Glyph.Refresh, () => { LoadSources(Selected(sources)); return Task.CompletedTask; });
        var autoShare = Check(sharing, "VencordAutoShare", settings.VencordAutoShare);
        Note(sharing, text["VencordAutoShareHelp"]);
        ButtonFor(Actions(sharing), "VencordSetup", Glyph.Plus, PrepareVencordPlugin);
        SaveAction(async () =>
        {
            if (string.IsNullOrWhiteSpace(name.Text)) { name.Focus(); throw new BotError("InvalidInput"); }
            settings.Name = name.Text.Trim(); settings.Language = Selected(language); settings.Appearance = Selected(appearance);
            var selected = Selected(sources);
            var previousSource = settings.Source;
            var candidate = available.Find(s => s.Id == selected);
            var nextSource = candidate is { Id: { } sourceId } ? new ShareSource(sourceId, candidate.Name) :
                previousSource?.Id == selected ? previousSource : null;
            var offerVencordSetup = !settings.VencordAutoShare && autoShare.Checked;
            var shareChanged = previousSource?.Id != nextSource?.Id || settings.VencordAutoShare != autoShare.Checked;
            if (shareChanged) InvalidateVencordShare();
            settings.Source = nextSource;
            settings.VencordAutoShare = autoShare.Checked;
            try { Save(); }
            catch
            {
                settings.Source = previousSource;
                if (shareChanged) autoShare.Checked = settings.VencordAutoShare = false;
                throw;
            }
            text = new(settings.Language); colors.Select(settings.Appearance); Report("Saved"); Render(); await Poll();
            if (offerVencordSetup && !closing.IsCancellationRequested) await PrepareVencordPlugin();
        });
    }

    private void RemotePage()
    {
        var pair = Card("Pairing", Glyph.Pair);
        if (state is null)
        {
            Note(pair, text[connectionKey]);
            var action = settings.ProtectedToken.Length == 0 ? "Link" : "FixConnection";
            ButtonFor(Actions(pair), action, Glyph.Arrow, () => { Navigate("Bot"); return Task.CompletedTask; }, ButtonKind.Primary);
        }
        else if (state.Peer is null)
        {
            Note(pair, text["PairHelp"]);
            var (receive, issue) = FieldPair(pair);
            var code = Input(receive, "PairCode", "", 64);
            var accept = ButtonFor(Actions(receive), "Pair", Glyph.Link, () => Change("pair/accept", new { code = code.Text.Trim() }), ButtonKind.Primary);
            accept.Available = false;
            code.TextChanged += (_, _) => accept.Available = !string.IsNullOrWhiteSpace(code.Text);
            var generated = Input(issue, "LocalPairCode", "", 64);
            generated.ReadOnly = true;
            var bar = Actions(issue);
            ButtonFor(bar, "CreateInvite", Glyph.Plus, async () =>
            {
                var invite = await client!.Post<Invite>("pair/invite", new { }, closing.Token);
                if (!generated.IsDisposed) { generated.Text = invite.Code; generated.SelectAll(); generated.Focus(); }
            });
            var copy = ButtonFor(bar, "CopyCode", Glyph.Copy, () =>
            {
                try { Clipboard.SetText(generated.Text); Report("Copied"); }
                catch (ExternalException) { throw new BotError("CopyFailed"); }
                return Task.CompletedTask;
            });
            copy.Available = false;
            generated.TextChanged += (_, _) => copy.Available = generated.Text.Length > 0;
        }
        else
        {
            var peer = state.Peer;
            Note(pair, peer.Name, false); Note(pair, text.Format("DeviceID", peer.Id));
            ButtonFor(Actions(pair), "Unpair", Glyph.Unlink, () => Unpair(peer.Id), ButtonKind.Danger);
        }

        var voice = Card("VoiceFollow", Glyph.Sound);
        var follow = Check(voice, "Follow", settings.Follow);
        var automatic = Check(voice, "AutoFollowOptIn", AutoFollowEnabled);
        Note(voice, text["AutoFollowHelp"]);
        var status = Note(voice, "");
        var buttons = Actions(voice);
        var authorize = ButtonFor(buttons, "AuthorizeDiscord", Glyph.Link, autoVoice.AuthorizeAsync);
        var retry = ButtonFor(buttons, "RetryAutoFollow", Glyph.Refresh, autoVoice.RetryAsync);
        bool updating = false;
        void ShowFollow()
        {
            updating = true;
            follow.Checked = settings.Follow;
            automatic.Checked = AutoFollowEnabled;
            automatic.Enabled = settings.Follow && (CanOptInToAutoFollow || AutoFollowEnabled);
            updating = false;
            var key = VoiceFollowStatus;
            if (key is null && settings.Follow && !CanOptInToAutoFollow && !voicePairingAwaitingSync && !autoVoice.ManualMovePending)
                key = state?.Peer is { SameAccount: false } ? "RpcLinkIdentityRequired" : "RpcPairRequired";
            status.Text = key is null ? "" : text[key];
            status.Visible = key is not null;
            authorize.Visible = AutoFollowEnabled && !autoVoice.Authorized;
            authorize.Available = autoVoice.CanAuthorize;
            retry.Visible = autoVoice.CanRetry;
        }
        void SaveFollow(bool enabled, string? optedPeer)
        {
            var oldConsent = settings.AutoFollowPeerId;
            settings.Follow = enabled;
            settings.AutoFollowPeerId = optedPeer;
            if (optedPeer is null) UpdateVoiceFollowState();
            try { Save(); Report("Saved"); }
            catch (Exception ex) when (Recoverable(ex))
            {
                // A failed write must not grant new movement consent or keep it active after opt-out.
                if (optedPeer is not null) settings.AutoFollowPeerId = oldConsent;
                Report(Error(ex));
            }
            UpdateVoiceFollowState();
            UpdateGuidance();
            RefreshVoiceFollowControls();
        }
        follow.CheckedChanged += (_, _) =>
        {
            if (!updating) SaveFollow(follow.Checked, follow.Checked ? settings.AutoFollowPeerId : null);
        };
        automatic.CheckedChanged += (_, _) =>
        {
            if (updating) return;
            if (automatic.Checked && (!CanOptInToAutoFollow || !settings.Follow)) { ShowFollow(); return; }
            SaveFollow(settings.Follow, automatic.Checked ? state?.Peer?.Id : null);
        };
        refreshVoiceSettings = ShowFollow;
        ShowFollow();
        if (state?.Peer is not { } paired) return;
        var sharing = Card("ScreenSharing", Glyph.Share);
        var share = shareSwitch = Check(sharing, "ShareEnabled", state.Presenter != "");
        var presenter = presenterChoice = Combo(sharing, "Presenter");
        Choices(presenter, [new(state.Id, settings.Name), new(paired.Id, paired.Name)], state.Presenter);
        presenter.Enabled = share.Checked;
        share.CheckedChanged += (_, _) => presenter.Enabled = share.Checked;
        ButtonFor(Actions(sharing), "Save", Glyph.Check, () => Change("pair/share", new { id = paired.Id, target = share.Checked ? Selected(presenter) : "" }), ButtonKind.Primary);
    }

    private void UpdatePresenter(Snapshot? old, Snapshot? next)
    {
        if (shareSwitch is null || presenterChoice is null || next?.Peer is not { } peer || old is null) return;
        bool edited = shareSwitch.Checked != (old.Presenter != "") || (shareSwitch.Checked && Selected(presenterChoice) != old.Presenter);
        if (!edited && old.Presenter != next.Presenter) shareSwitch.Checked = next.Presenter != "";
        var selected = edited ? Selected(presenterChoice) : next.Presenter;
        Choices(presenterChoice, [new(next.Id, settings.Name), new(peer.Id, peer.Name)], selected);
    }

    private void BotPage()
    {
        var bot = Card("BotConnection", Glyph.Bot);
        if (settings.ProtectedToken.Length == 0)
        {
            Note(bot, text["LinkHelp"]);
            var code = Input(bot, "LinkCode", "", 64); code.UseSystemPasswordChar = true;
            var link = ButtonFor(Actions(bot), "Link", Glyph.Link, async () =>
            {
                using var candidate = new BotClient();
                var credentials = await candidate.Post<Credentials>("link", new { code = code.Text.Trim(), settings.Name }, closing.Token);
                settings.LinkDevice(credentials.Id, WindowsEnvironment.Protect(credentials.Token));
                try { Save(); }
                catch { settings.ForgetDevice(); throw; }
                client = new(credentials.Token); connectionKey = "BotUnavailable";
                Report("Saved"); Render(); await Poll();
            }, ButtonKind.Primary);
            link.Available = false;
            code.TextChanged += (_, _) => link.Available = !string.IsNullOrWhiteSpace(code.Text);
            return;
        }
        Note(bot, BotClient.ServiceUrl, false); Note(bot, text.Format("DeviceID", settings.DeviceId));
        if (state is null) Note(bot, text[connectionKey]);
        var bar = Actions(bot);
        ButtonFor(bar, "Unlink", Glyph.Unlink, () => ChangeVoicePairing(async () =>
        {
            if (client is null) throw new BotError("Unauthorized");
            await client.Post<Reply>("unlink", new { }, closing.Token); Forget();
        }), ButtonKind.Danger);
        if (state is null)
        {
            ButtonFor(bar, "Forget", Glyph.Remove, () => { Forget(); return Task.CompletedTask; }, ButtonKind.Danger);
            return;
        }
        var alarm = Card("DefaultPC", Glyph.Bell);
        var devices = defaultDevices = Combo(alarm, "DefaultPC", false); UpdateDefaultDevice(null, state);
        ButtonFor(Actions(alarm), "Save", Glyph.Check, () => Change("default", new { target = Selected(devices) }), ButtonKind.Primary);
        var channel = Card("PrivateChannels", Glyph.Sound);
        var channels = Combo(channel, "PrivateChannels", false);
        var (left, right) = FieldPair(channel);
        var name = Input(left, "ChannelName", "", 100); var limit = Number(right, "UserLimit", 0, 99, 0);
        var buttons = Actions(channel);
        PrivateChannel[] owned = [];
        var save = ButtonFor(buttons, "Save", Glyph.Check, () =>
        {
            var ch = owned.FirstOrDefault(c => c.ChannelId == Selected(channels)) ?? throw new BotError("InvalidInput");
            return Change("channel", new { ch.GuildId, ch.ChannelId, name = name.Text.Trim(), limit = (int)limit.Value });
        }, ButtonKind.Primary);
        void SetChannel()
        {
            var ch = owned.FirstOrDefault(c => c.ChannelId == Selected(channels));
            name.Enabled = limit.Enabled = ch is not null; save.Available = ch is not null;
            name.Text = ch?.Name ?? ""; limit.Value = ch?.Limit ?? 0;
        }
        channels.SelectedIndexChanged += (_, _) => SetChannel(); SetChannel();
        ButtonFor(buttons, "LoadChannels", Glyph.Refresh, async () =>
        {
            var loaded = await client!.Post<PrivateChannel[]>("channels", new { }, closing.Token);
            if (channels.IsDisposed) return;
            owned = loaded;
            Choices(channels, owned.Select(c => new Choice(c.ChannelId, c.Name + " · " + c.ChannelId)), Selected(channels));
            SetChannel();
            if (owned.Length == 0) Report("NoChannels");
        });
    }

    private void UpdateDefaultDevice(Snapshot? previous, Snapshot? next)
    {
        if (defaultDevices is null || next is null) return;
        if (previous is not null && previous.Devices.SequenceEqual(next.Devices) && previous.DefaultDevice == next.DefaultDevice) return;
        var selected = previous is not null && Selected(defaultDevices) != previous.DefaultDevice ? Selected(defaultDevices) : next.DefaultDevice;
        Choices(defaultDevices, new[] { new Choice("", text["None"]) }.Concat(next.Devices.Select(d => new Choice(d.Id, d.Name + " · " + d.Id))), selected);
    }

    private void Forget()
    {
        client?.Dispose(); client = null; alarmAcks = []; settings.ForgetDevice();
        ResetMailbox();
        connectionKey = "NotLinked";
        SetState(null); Save(); Report("Saved"); Render();
    }

    private void IdlePage()
    {
        var idle = state!.Idle!;
        var card = Card("AutoReply", Glyph.Moon);
        var enabled = Check(card, "IdleEnabled", idle.Enabled);
        var minutes = Number(card, "IdleMinutes", 1, 1440, idle.Minutes);
        var reply = Input(card, "ReplyText", idle.Reply, 1000); reply.Multiline = true; reply.Height = D(88);
        var manual = Card("ManualIdle", Glyph.Moon);
        var onInput = Check(manual, "EndManualIdleOnInput", settings.EndManualIdleOnInput);
        onInput.CheckedChanged += (_, _) =>
        {
            settings.EndManualIdleOnInput = onInput.Checked;
            try { Save(); }
            catch (Exception ex) when (Recoverable(ex)) { Report(Error(ex)); }
        };
        manualIdleButton = ButtonFor(Actions(manual), "StartManualIdle", Glyph.Moon, () =>
        {
            if (idleSession is { } session && session.Phase != IdlePhase.Idle)
            {
                session.StartManual(settings.EndManualIdleOnInput, Environment.TickCount64);
                UpdateIdleNotice();
            }
            return Task.CompletedTask;
        });
        UpdateManualIdleButton();
        SaveAction(() => Change("idle", new { enabled = enabled.Checked, minutes = (int)minutes.Value, reply = reply.Text }));
    }

    private void MailPage()
    {
        var draft = mailboxDraft!;
        var card = Card("MailInbox", Glyph.Mail);
        Note(card, text["MailHelp"]);
        ButtonFor(Actions(card), "MailPortal", Glyph.Arrow, () =>
        {
            Process.Start(new ProcessStartInfo("https://mail.ttvliulian.com/") { UseShellExecute = true })?.Dispose();
            return Task.CompletedTask;
        });
        var verified = Note(card, "");
        var email = Input(card, "MailAddress", draft.Value.Email, 254);
        var verify = ButtonFor(Actions(card), "MailRequestCode", Glyph.Mail, () => RunMailboxRequest(async api =>
        {
            var reply = await api.VerifyMailbox(draft.Address, closing.Token);
            if (client != api || closing.IsCancellationRequested) return;
            if (reply.Code != "MailCodeSent") throw new BotError(reply.Code ?? "BotUnavailable");
            draft.Code = "";
            Report("MailCodeSent");
        }));
        var code = Input(card, "MailVerificationCode", draft.Code, 6);
        var enabled = Check(card, "MailEnabled", draft.Value.Enabled);
        var route = Combo(card, "Route");
        Choices(route, [new("dm", text["DM"]), new("email", text["Email"])], draft.Value.Route);
        var save = ButtonFor(header, "Save", Glyph.Check, () => RunMailboxRequest(async api =>
        {
            var value = draft.Value;
            var address = draft.Address;
            var request = address == value.Email ? value : value with { Email = address };
            var reply = await api.SaveMailbox(request, draft.NeedsCode ? draft.Code.Trim() : "", closing.Token);
            if (client != api || closing.IsCancellationRequested) return;
            if (reply.Code != "Saved") throw new BotError(reply.Code ?? "BotUnavailable");

            mailboxRevision++;
            draft.Commit(request);
            if (state?.Mailbox is not null) state = state with { Mailbox = request };
            Report("Saved");
            nextPoll = DateTime.UtcNow;
        }), ButtonKind.Primary);

        var updating = false;
        void UpdateButtons()
        {
            var ready = mailboxRequest is null;
            email.Enabled = enabled.Enabled = route.Enabled = ready;
            code.Enabled = verify.Available = ready && draft.NeedsCode;
            save.Available = ready && draft.CanSave;
        }
        void Refresh()
        {
            updating = true;
            enabled.Checked = draft.Value.Enabled;
            route.SelectedIndex = draft.Value.Route == "email" ? 1 : 0;
            if (email.Text != draft.Value.Email) email.Text = draft.Value.Email;
            if (code.Text != draft.Code) code.Text = draft.Code;
            verified.Text = string.IsNullOrEmpty(draft.Confirmed.Email) ? text["NoEmail"] :
                text.Format("MailVerifiedAddress", draft.Confirmed.Email);
            updating = false;
            UpdateButtons();
        }
        void Edit(object? sender, EventArgs e)
        {
            if (updating) return;
            draft.Edit(new(enabled.Checked, Selected(route), email.Text));
            if (code.Text != draft.Code) code.Text = draft.Code;
            UpdateButtons();
        }
        enabled.CheckedChanged += Edit;
        route.SelectedIndexChanged += Edit;
        email.TextChanged += Edit;
        code.TextChanged += (_, _) =>
        {
            if (updating) return;
            draft.Code = code.Text;
            UpdateButtons();
        };
        refreshMailbox = Refresh;
        Refresh();
    }

    private void UpdateMailbox(MailSettings mail)
    {
        if (mailboxDraft?.Confirmed == mail) return;
        if (mailboxDraft is { } draft) draft.Sync(mail);
        else mailboxDraft = new(mail);
        refreshMailbox?.Invoke();
    }

    private void ResetMailbox()
    {
        mailboxDraft = null;
        mailboxRequest = null;
    }

    private async Task RunMailboxRequest(Func<BotClient, Task> request)
    {
        var api = client ?? throw new BotError("NotLinked");
        mailboxRequest = api;
        refreshMailbox?.Invoke();
        try { await request(api); }
        catch (Exception ex) when (client != api && Recoverable(ex)) { }
        finally
        {
            if (mailboxRequest == api)
            {
                mailboxRequest = null;
                refreshMailbox?.Invoke();
            }
        }
    }
}
