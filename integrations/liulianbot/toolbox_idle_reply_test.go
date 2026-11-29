package bot

import (
	"context"
	"net/http"
	"strconv"
	"strings"
	"testing"
	"time"

	dg "github.com/bwmarrin/discordgo"
)

func tbIdleReplyTestMessage(sender, channel string, at time.Time, sequence uint64) *dg.Message {
	return &dg.Message{
		ID:        strconv.FormatUint(uint64(at.UnixMilli()-1420070400000)<<22|sequence, 10),
		ChannelID: channel, Author: &dg.User{ID: sender}, Content: "a message",
	}
}

func tbIdleReplyTestReference(m *dg.Message, noticeID string) {
	m.Type = dg.MessageTypeReply
	m.MessageReference = &dg.MessageReference{MessageID: noticeID, ChannelID: m.ChannelID}
}

func TestToolboxIdleReplyWindowAndOrder(t *testing.T) {
	start := time.Date(2026, 7, 1, 0, 0, 0, 0, time.UTC)
	for _, tt := range []struct {
		name         string
		created, now time.Duration
		want         bool
	}{
		{"before notice", -time.Millisecond, time.Second, false},
		{"uncertain order in same millisecond", 0, time.Second, false},
		{"after notice", time.Millisecond, time.Second, true},
		{"future inbound", time.Second, time.Millisecond, false},
		{"last millisecond", tbIdleReplyWindow - time.Millisecond, tbIdleReplyWindow - time.Millisecond, true},
		{"exact cutoff", time.Second, tbIdleReplyWindow, false},
		{"old delayed DM", -time.Minute, tbIdleReplyWindow - time.Minute, false},
		{"after cutoff", tbIdleReplyWindow + time.Second, tbIdleReplyWindow + time.Second, false},
	} {
		t.Run(tt.name, func(t *testing.T) {
			now := start
			s := &tbBridge{now: func() time.Time { return now }}
			s.rememberIdleReply("1", "2", "notice", true, now)
			now = start.Add(tt.now)
			created := start.Add(tt.created)
			m := tbIdleReplyTestMessage("1", "channel", created, 1)
			owner, key := s.idleReplies.claim(m, created, s.now)
			if (owner == "2") != tt.want || key != "" {
				t.Fatalf("route = (%q, %q)", owner, key)
			}
		})
	}

	now := start
	s := &tbBridge{now: func() time.Time { return now }}
	s.rememberIdleReply("1", "2", "notice", true, start)
	for i := range 2 {
		now = start.Add(time.Duration(i+1) * time.Minute)
		m := tbIdleReplyTestMessage("1", "channel", now, 1)
		if owner, key := s.idleReplies.claim(m, now, s.now); owner != "2" || key != "" {
			t.Fatalf("new DM %d route = (%q, %q)", i, owner, key)
		}
		if owner, key := s.idleReplies.claim(m, now, s.now); owner != "" || key != "" {
			t.Fatalf("duplicate DM %d route = (%q, %q)", i, owner, key)
		}
	}
	// The same acknowledgement, repeated later, cannot refresh the window.
	s.rememberIdleReply("1", "2", "notice", true, now)
	now = start.Add(tbIdleReplyWindow)
	m := tbIdleReplyTestMessage("1", "channel", now, 1)
	if owner, key := s.idleReplies.claim(m, now, s.now); owner != "" || key != "" {
		t.Fatalf("expired route = (%q, %q)", owner, key)
	}
}

func TestToolboxIdleReplyAmbiguityAndExactReference(t *testing.T) {
	start := time.Date(2026, 7, 1, 0, 0, 0, 0, time.UTC)
	now := start
	s := &tbBridge{now: func() time.Time { return now }}
	s.rememberIdleReply("1", "2", "first", true, start)
	now = start.Add(time.Minute)
	s.rememberIdleReply("1", "2", "second", true, now)
	s.rememberIdleReply("other", "2", "third", true, now)
	now = start.Add(2 * time.Minute)
	var seq uint64
	check := func(sender, reference, owner, key string, created time.Time) {
		t.Helper()
		seq++
		m := tbIdleReplyTestMessage(sender, "channel", created, seq)
		if reference != "" {
			tbIdleReplyTestReference(m, reference)
		}
		if gotOwner, gotKey := s.idleReplies.claim(m, created, s.now); gotOwner != owner || gotKey != key {
			t.Fatalf("sender %s reference %s: route = (%q, %q), want (%q, %q)", sender, reference, gotOwner, gotKey, owner, key)
		}
	}
	check("1", "", "2", "", now)
	check("1", "first", "2", "", now)
	check("1", "second", "2", "", now)
	check("1", "third", "", "MailReplyInactive", now)
	check("1", "second", "", "MailReplyInactive", start.Add(time.Second))
	check("unknown", "first", "", "", now)

	s.rememberIdleReply("1", "3", "disabled", false, now)
	now = start.Add(3 * time.Minute)
	check("1", "", "", "MailReplyChoose", now)
	check("1", "first", "2", "", now)
	check("1", "disabled", "", "MailReplyInactive", now)
	s.rememberIdleReply("1", "4", "", true, now) // contact response without a message ID
	now = start.Add(4 * time.Minute)
	check("1", "", "", "MailReplyChoose", now)
	check("1", "second", "2", "", now)

	now = start.Add(5 * time.Minute)
	check("1", "first", "", "MailReplyInactive", now)
	check("1", "second", "2", "", now)
	now = start.Add(6*time.Minute + time.Second)
	// The earlier owner was possible at composition time, but is now expired.
	// Expiration must not redirect that delayed plain DM to the newer owner.
	check("1", "", "", "MailReplyChoose", start.Add(4*time.Minute))
	now = start.Add(7*time.Minute + time.Second)
	check("1", "", "4", "", now)
}

func TestToolboxIdleReplyRetentionFailsClosed(t *testing.T) {
	now := time.Date(2026, 7, 1, 0, 0, 0, 0, time.UTC)
	s := &tbBridge{now: func() time.Time { return now }}
	for n := range tbIdleReplyOfferLimit {
		s.rememberIdleReply(strconv.Itoa(n+10), "2", "notice", true, now)
	}
	// There is no space to retain the new ambiguous owner, so plain routing
	// must fail closed while explicit matching still reaches the known ID.
	s.rememberIdleReply("10", "3", "overflow", true, now)
	if s.idleReplies.offerCount != tbIdleReplyOfferLimit {
		t.Fatal("offer retention exceeded its cap")
	}
	now = now.Add(time.Second)
	m := tbIdleReplyTestMessage("10", "channel", now, 1)
	if owner, key := s.idleReplies.claim(m, now, s.now); owner != "" || key != "MailReplyChoose" {
		t.Fatalf("plain overflow route = (%q, %q)", owner, key)
	}
	m = tbIdleReplyTestMessage("10", "channel", now, 2)
	tbIdleReplyTestReference(m, "notice")
	if owner, key := s.idleReplies.claim(m, now, s.now); owner != "2" || key != "" {
		t.Fatalf("explicit overflow route = (%q, %q)", owner, key)
	}
	now = now.Add(tbIdleReplyRetention)
	s.rememberIdleReply("10", "3", "new", true, now)
	if s.idleReplies.offerCount != 1 || len(s.idleReplies.seen) != 0 {
		t.Fatal("expired reply metadata was not removed")
	}
}

func TestToolboxIdleReplyAcrossEpisodes(t *testing.T) {
	for _, boundary := range []string{"activity", "preference", "unlink"} {
		t.Run(boundary, func(t *testing.T) {
			s := toolboxFixture(t)
			now := time.Date(2026, 7, 1, 0, 0, 0, 0, time.UTC)
			s.now = func() time.Time { return now }
			d, token := tbDeviceFor(t, s, "2", "Desk")
			pref := tbRequest{Enabled: true, Minutes: 10, Reply: "Back later"}
			tbEpisodeCall(t, s, token, "idle", pref)
			idle := tbRequest{Name: "Desk", IdleSeconds: 660}
			tbEpisodeCall(t, s, token, "sync", idle)
			oldEpisode := s.idleReplyEpoch()
			s.rememberIdleReplyPrepared("1", "2", "contact-only", true, now, oldEpisode)
			now = now.Add(time.Second)
			switch boundary {
			case "activity":
				tbEpisodeCall(t, s, token, "sync", tbRequest{Name: "Desk", IdleSeconds: 0})
			case "preference":
				disabled := pref
				disabled.Enabled = false
				tbEpisodeCall(t, s, token, "idle", disabled)
			case "unlink":
				s.mu.Lock()
				err := s.revoke(d)
				s.mu.Unlock()
				if err != nil {
					t.Fatal(err)
				}
				_, token = tbDeviceFor(t, s, "2", "Desk")
			}
			now = now.Add(time.Second)
			tbEpisodeCall(t, s, token, "idle", pref)
			tbEpisodeCall(t, s, token, "sync", idle)
			if !s.isIdle("2", s.idlePreference("2")) {
				t.Fatal("owner did not enter the next idle episode")
			}
			s.rememberIdleReply("1", "3", "another-owner", true, now)
			now = now.Add(time.Second)
			for i, tt := range []struct{ ref, owner, key string }{
				{"contact-only", "", "MailReplyInactive"},
				{"another-owner", "3", ""},
				{"", "", "MailReplyChoose"},
			} {
				m := tbIdleReplyTestMessage("1", "channel", now, uint64(i)+1)
				if tt.ref != "" {
					tbIdleReplyTestReference(m, tt.ref)
				}
				if owner, key := s.idleReplies.claim(m, now, s.now); owner != tt.owner || key != tt.key {
					t.Fatalf("%q route = (%q, %q), want (%q, %q)", tt.ref, owner, key, tt.owner, tt.key)
				}
			}
			// Late delivery from the previous episode has a recent Discord
			// timestamp but must not revive the earlier contact.
			s.rememberIdleReplyPrepared("1", "2", "late-contact", true, now, oldEpisode)
			s.rememberIdleReplyPrepared("1", "2", "fresh-contact", true, now, s.idleReplyEpoch())
			now = now.Add(time.Second)
			m := tbIdleReplyTestMessage("1", "channel", now, 1)
			tbIdleReplyTestReference(m, "late-contact")
			if owner, key := s.idleReplies.claim(m, now, s.now); owner != "" || key != "MailReplyInactive" {
				t.Fatalf("late contact route = (%q, %q)", owner, key)
			}
			m = tbIdleReplyTestMessage("1", "channel", now, 2)
			tbIdleReplyTestReference(m, "fresh-contact")
			if owner, key := s.idleReplies.claim(m, now, s.now); owner != "2" || key != "" {
				t.Fatalf("fresh contact route = (%q, %q)", owner, key)
			}
		})
	}
}

func TestToolboxIdleReplyAttachmentIntake(t *testing.T) {
	file := &dg.MessageAttachment{Filename: "data.txt", ContentType: "text/plain"}
	voice := &dg.MessageAttachment{Filename: "voice-message.ogg", ContentType: "audio/ogg"}
	for _, tt := range []struct {
		name string
		m    dg.Message
		want bool
	}{
		{"attachment only", dg.Message{Attachments: []*dg.MessageAttachment{file}}, true},
		{"native voice attachment", dg.Message{Attachments: []*dg.MessageAttachment{voice}, Flags: dg.MessageFlagsIsVoiceMessage}, true},
		{"native voice missing audio", dg.Message{Attachments: []*dg.MessageAttachment{file}, Flags: dg.MessageFlagsIsVoiceMessage}, false},
		{"unattributed embed", dg.Message{Content: "text", Embeds: []*dg.MessageEmbed{{Title: "unsupported"}}}, false},
		{"forwarded message with file", dg.Message{
			Attachments:      []*dg.MessageAttachment{file},
			MessageReference: &dg.MessageReference{Type: dg.MessageReferenceTypeForward},
		}, false},
	} {
		t.Run(tt.name, func(t *testing.T) {
			if got := tbIdleReplyContent(&tt.m); got != tt.want {
				t.Fatalf("supported = %v, want %v", got, tt.want)
			}
		})
	}
}

func TestToolboxIdleReplyDeliveryAndPrivacy(t *testing.T) {
	b, discord := setupBot(t, nil)
	t.Cleanup(func() { b.cancel(); b.wg.Wait() })
	s := toolboxFixture(t)
	b.toolbox = s
	now := time.Date(2026, 7, 1, 0, 0, 0, 0, time.UTC)
	s.now = func() time.Time { return now }
	_, token := tbDeviceFor(t, s, "2", "Desk")
	tbEpisodeCall(t, s, token, "idle", tbRequest{Enabled: true, Minutes: 10, Reply: "Back later"})
	tbEpisodeCall(t, s, token, "sync", tbRequest{Name: "Desk", IdleSeconds: 660})
	s.data.Users["2"].Mailbox = tbMailbox{Enabled: true, Route: "email", Email: "owner@liulian.dev"}
	mail := make(chan tbEnvelope, 12)
	s.sendMail = func(_ context.Context, _ tbConfig, env tbEnvelope) error {
		mail <- env
		if strings.HasSuffix(env.Body, "failed SMTP") {
			return tbError("MailUnavailable")
		}
		return nil
	}
	for _, ch := range []*dg.Channel{
		{ID: "20", Type: dg.ChannelTypeDM, Recipients: []*dg.User{{ID: "1"}}},
		{ID: "21", Type: dg.ChannelTypeGroupDM, Recipients: []*dg.User{{ID: "1"}, {ID: "10"}}},
		{ID: "22", Type: dg.ChannelTypeDM, Recipients: []*dg.User{{ID: "10"}}},
	} {
		if err := b.S.State.ChannelAdd(ch); err != nil {
			t.Fatal(err)
		}
	}
	const notice = "80"
	s.rememberIdleReplyPrepared("1", "2", notice, true, now, s.idleReplyEpoch())
	s.rememberIdleReply("2", "2", "81", true, now) // owner's own messages are not offers
	s.rememberIdleReply("900", "2", "82", true, now)
	now = now.Add(time.Second)
	var seq uint64
	makeMessage := func() *dg.Message {
		seq++
		m := tbIdleReplyTestMessage("1", "20", now, seq)
		m.Author.Locale = string(dg.ChineseCN)
		return m
	}
	send := func(m *dg.Message) { b.toolboxMailboxReply(nil, &dg.MessageCreate{Message: m}) }
	assertReceipt := func(m *dg.Message, want string) {
		t.Helper()
		calls := discord.take()
		if len(calls) != 1 || calls[0].method != http.MethodPost || !strings.HasSuffix(calls[0].path, "/channels/20/messages") {
			t.Fatalf("expected one private response: %+v", calls)
		}
		data := calls[0].data
		mentions, _ := data["allowed_mentions"].(map[string]any)
		allowed, ok := mentions["parse"].([]any)
		ref, _ := data["message_reference"].(map[string]any)
		if data["content"] != want || !ok || len(allowed) != 0 || mentions["replied_user"] != false || ref["message_id"] != m.ID {
			t.Fatalf("response content or privacy changed: %+v", data)
		}
	}
	for _, tt := range []struct {
		name string
		edit func(*dg.Message)
	}{
		{"guild", func(m *dg.Message) { m.GuildID = "10" }},
		{"group DM", func(m *dg.Message) { m.ChannelID = "21" }},
		{"different recipient channel", func(m *dg.Message) { m.ChannelID = "22" }},
		{"owner", func(m *dg.Message) { m.Author.ID = "2" }},
		{"bot self", func(m *dg.Message) { m.Author.ID = "900" }},
		{"bot user", func(m *dg.Message) { m.Author.Bot = true }},
		{"system user", func(m *dg.Message) { m.Author.System = true }},
		{"webhook", func(m *dg.Message) { m.WebhookID = "80" }},
		{"system message", func(m *dg.Message) { m.Type = dg.MessageTypeCall }},
		{"bot prefix", func(m *dg.Message) { m.Content = "!!help" }},
		{"slash command", func(m *dg.Message) { m.Content = " /toolbox contact" }},
		{"invalid ID", func(m *dg.Message) { m.ID = "not a snowflake" }},
		{"old gateway event", func(m *dg.Message) { m.ID = tbIdleReplyTestMessage("1", "20", now.Add(-time.Hour), 1).ID }},
	} {
		t.Run(tt.name, func(t *testing.T) {
			m := makeMessage()
			tt.edit(m)
			send(m)
			b.wg.Wait()
			if len(mail) != 0 || len(discord.take()) != 0 {
				t.Fatal("ineligible message caused an external side effect")
			}
		})
	}
	m := makeMessage()
	m.Content = "  " + strings.Repeat("保存", 850) + "\n<@123> https://example.invalid  "
	m.TTS = true
	m.Embeds = []*dg.MessageEmbed{{URL: "https://example.invalid", Title: "preview metadata"}}
	for range 4 {
		send(m)
	}
	b.wg.Wait()
	if len(mail) != 1 {
		t.Fatalf("duplicate gateway events created %d SMTP submissions", len(mail))
	}
	env := <-mail
	if env.Route != "email" || env.To != "owner@liulian.dev" || env.Body != "Discord 1\n\n"+m.Content {
		t.Fatal("mail route or exact content did not match the original DM")
	}
	if r := s.data.Receipts[env.ID]; r == nil || r.Owner != "2" || r.Sender != "1" || r.Status != "MailAccepted" {
		t.Fatalf("missing accepted mailbox receipt: %+v", r)
	}
	lang := dg.ChineseCN
	assertReceipt(m, tbT(lang, "ReceiptIssued", tbT(lang, "MailAccepted"), env.ID))

	m = makeMessage()
	m.Content = "failed SMTP"
	send(m)
	b.wg.Wait()
	if len(mail) != 1 {
		t.Fatal("a distinct DM was not submitted immediately")
	}
	env = <-mail
	assertReceipt(m, tbT(lang, "ReceiptIssued", tbT(lang, "MailUnavailable"), env.ID))

	for _, tt := range []struct {
		key  string
		edit func(*dg.Message)
	}{
		{"MailReplyInactive", func(m *dg.Message) { tbIdleReplyTestReference(m, "unrelated") }},
		{"MailReplyInactive", func(m *dg.Message) {
			tbIdleReplyTestReference(m, notice)
			m.MessageReference.GuildID = "10"
		}},
		{"MailReplyTextOnly", func(m *dg.Message) {
			m.MessageReference = &dg.MessageReference{Type: dg.MessageReferenceTypeForward, MessageID: "private"}
		}},
		{"MailReplyTextOnly", func(m *dg.Message) { m.Poll = &dg.Poll{} }},
		{"MailReplyTextOnly", func(m *dg.Message) { m.Content = "has\x00control" }},
	} {
		m := makeMessage()
		tt.edit(m)
		send(m)
		b.wg.Wait()
		if len(mail) != 0 {
			t.Fatal("unsupported or explicitly unrelated content was forwarded")
		}
		assertReceipt(m, tbT(lang, tt.key))
	}
	// Existing submission still checks that the verified mailbox is enabled.
	s.data.Users["2"].Mailbox.Enabled = false
	m = makeMessage()
	tbIdleReplyTestReference(m, notice)
	send(m)
	b.wg.Wait()
	if len(mail) != 0 {
		t.Fatal("mail was forwarded after mailbox was disabled")
	}
	assertReceipt(m, tbT(lang, "Denied"))

	s.rememberIdleReply("1", "3", "other-owner", false, now)
	m = makeMessage()
	send(m)
	b.wg.Wait()
	if len(mail) != 0 {
		t.Fatal("ambiguous DM was forwarded")
	}
	assertReceipt(m, tbT(lang, "MailReplyChoose"))
}
