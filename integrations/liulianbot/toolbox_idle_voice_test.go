package bot

import (
	"context"
	"net/http"
	"strings"
	"testing"
	"time"

	dg "github.com/bwmarrin/discordgo"
)

func tbIdleVoiceFixtureOwner(s *tbBridge, owner, reply string, idleSeconds int64) {
	s.data.user(owner).Idle = tbIdle{Enabled: true, Minutes: 1, Reply: reply}
	s.data.Devices[owner] = &tbDevice{ID: owner, Owner: owner}
	s.live[owner] = tbLive{Seen: s.now(), IdleSeconds: idleSeconds}
}

func tbIdleVoiceFixtureInterruptIdle(s *tbBridge, owner string) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.endIdleEpisode(owner)
}

func tbIdleVoiceCacheUpdate(t *testing.T, b *Bot, user, channel string, member *dg.Member, muted bool) *dg.VoiceStateUpdate {
	t.Helper()
	event := &dg.VoiceStateUpdate{VoiceState: &dg.VoiceState{
		GuildID: "10", ChannelID: channel, UserID: user, Member: member, SelfMute: muted,
	}}
	if err := b.S.State.OnInterface(b.S, event); err != nil {
		t.Fatal(err)
	}
	return event
}

func TestToolboxIdleVoiceSelectsHumanEntrantsInTheExactChannel(t *testing.T) {
	for _, tc := range []struct {
		name, user, before, after           string
		payload, previousPayload, bot       bool
		muted, stale, disconnected, stopped bool
		mailbox, verified, interrupted      bool
		want                                bool
	}{
		{name: "new member", user: "9", after: "21", payload: true, want: true},
		{name: "verified mailbox", user: "9", after: "21", payload: true, mailbox: true, verified: true, want: true},
		{name: "new idle episode before send acknowledgment", user: "9", after: "21", payload: true, mailbox: true, verified: true, interrupted: true, want: true},
		{name: "unverified mailbox", user: "9", after: "21", payload: true, mailbox: true, want: true},
		{name: "move with cached member", user: "6", before: "22", after: "21", want: true},
		{name: "move with previous member", user: "9", before: "22", after: "21", previousPayload: true, want: true},
		{name: "mute only", user: "6", before: "21", after: "21", muted: true},
		{name: "leave", user: "6", before: "21"},
		{name: "different channel", user: "6", after: "23"},
		{name: "idle owner cannot notify self", user: "1", before: "22", after: "21"},
		{name: "payload bot", user: "9", after: "21", payload: true, bot: true},
		{name: "cached bot", user: "8", after: "21"},
		{name: "own bot", user: "900", after: "21"},
		{name: "unknown member", user: "9", after: "21"},
		{name: "entrant has already moved", user: "6", after: "21", stale: true},
		{name: "disconnected gateway", user: "6", after: "21", disconnected: true},
		{name: "stopped worker context", user: "6", after: "21", stopped: true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			s := toolboxFixture(t)
			cfg, err := tbSettings(s.configPath)
			if err != nil {
				t.Fatal(err)
			}
			cfg.Users["4"] = tbGrant{Idle: true}
			cfg.Users["5"] = tbGrant{Idle: true}
			if tc.mailbox {
				cfg.Users["1"] = tbGrant{Idle: true, Mailbox: true}
			}
			writeTBConfig(t, s.configPath, cfg)
			tbIdleVoiceFixtureOwner(s, "1", "Busy", 120)
			if tc.mailbox {
				mailbox := tbMailbox{Enabled: true, Route: "email"}
				if tc.verified {
					mailbox.Email = "owner@liulian.dev"
				}
				s.data.Users["1"].Mailbox = mailbox
			}
			tbIdleVoiceFixtureOwner(s, "2", "Different channel", 120)
			tbIdleVoiceFixtureOwner(s, "3", "Grant denied", 120)
			tbIdleVoiceFixtureOwner(s, "4", "Active", 0)
			tbIdleVoiceFixtureOwner(s, "5", "Different guild", 120)

			b, _ := setupBot(t, nil)
			defer b.cancel()
			b.toolbox = s
			b.S.DataReady = !tc.disconnected
			g := addGuild(t, b)
			g.PreferredLocale = "en-US"
			g.Channels[1].Name = "Studio"
			g.Channels = append(g.Channels, &dg.Channel{ID: "22", GuildID: g.ID, Name: "Studio", Type: dg.ChannelTypeGuildVoice},
				&dg.Channel{ID: "23", GuildID: g.ID, Name: "Other", Type: dg.ChannelTypeGuildVoice})
			g.Members = append(g.Members, &dg.Member{GuildID: g.ID, User: &dg.User{ID: "8", Bot: true}})
			g.VoiceStates = []*dg.VoiceState{
				{GuildID: "10", ChannelID: "21", UserID: "1"},
				{GuildID: "10", ChannelID: "22", UserID: "2"},
				{GuildID: "10", ChannelID: "21", UserID: "3"},
				{GuildID: "10", ChannelID: "21", UserID: "4"},
			}
			if err := b.S.State.GuildAdd(g); err != nil {
				t.Fatal(err)
			}
			// The channel ID is intentionally the same in both fixtures: the guild ID must match too.
			if err := b.S.State.GuildAdd(&dg.Guild{ID: "11", VoiceStates: []*dg.VoiceState{{GuildID: "11", ChannelID: "21", UserID: "5"}}}); err != nil {
				t.Fatal(err)
			}

			var deliveries int
			sentAt := s.now().Add(-time.Second)
			s.deliverDM = func(ctx context.Context, recipient, body, nonce string, attachments []tbMailAttachment) (*dg.Message, error) {
				deliveries++
				wantBody := "<@1>:\nBusy"
				if tc.verified {
					wantBody += "\n" + tbT(dg.EnglishUS, "MailVoiceReplyOffer", "<@1>")
				}
				if recipient != tc.user || body != wantBody || nonce == "" || len(attachments) != 0 {
					t.Errorf("unexpected DM: recipient %q, body %q, nonce %q, %d attachments", recipient, body, nonce, len(attachments))
				}
				if deadline, ok := ctx.Deadline(); !ok || time.Until(deadline) > 10*time.Second {
					t.Error("Discord delivery is not time-bounded")
				}
				if !s.mu.TryLock() {
					t.Error("DM delivery called with the bridge locked")
				} else {
					s.mu.Unlock()
				}
				if tc.interrupted {
					if err := tbIdleVoiceFixtureInterruptIdle(s, "1"); err != nil {
						t.Error(err)
						return nil, err
					}
				}
				return &dg.Message{ID: "800", Timestamp: sentAt}, nil
			}
			if tc.before != "" {
				var previous *dg.Member
				if tc.previousPayload {
					previous = &dg.Member{User: &dg.User{ID: tc.user}}
				}
				tbIdleVoiceCacheUpdate(t, b, tc.user, tc.before, previous, false)
			}
			var member *dg.Member
			if tc.payload {
				member = &dg.Member{User: &dg.User{ID: tc.user, Bot: tc.bot}}
			}
			event := tbIdleVoiceCacheUpdate(t, b, tc.user, tc.after, member, tc.muted)
			if tc.stale {
				tbIdleVoiceCacheUpdate(t, b, tc.user, "22", nil, false)
			}
			if tc.stopped {
				b.cancel()
			}
			b.toolboxVoiceStateUpdate(b.S, event)
			b.wg.Wait()
			if tc.want && deliveries != 1 || !tc.want && deliveries != 0 {
				t.Errorf("got %d DMs; want one: %t", deliveries, tc.want)
			}
			offers := s.idleReplies.offers[tc.user]
			if tc.want {
				if len(offers) != 1 || offers[0].owner != "1" || offers[0].noticeID != "800" ||
					offers[0].mailbox != (tc.verified && !tc.interrupted) || !offers[0].sentAt.Equal(sentAt) {
					t.Fatalf("unexpected idle reply records: %+v", offers)
				}
			} else if len(offers) != 0 {
				t.Fatalf("unexpected idle reply records: %+v", offers)
			}
		})
	}
}

func TestToolboxIdleVoiceFailedDeliveryStillReservesTheEpisode(t *testing.T) {
	s := toolboxFixture(t)
	cfg, err := tbSettings(s.configPath)
	if err != nil {
		t.Fatal(err)
	}
	cfg.Users["1"] = tbGrant{Idle: true, Mailbox: true}
	writeTBConfig(t, s.configPath, cfg)
	t.Setenv("LIULIAN_TOOLBOX_CONFIG", s.configPath)
	b, f := setupBot(t, s.stateDB)
	defer b.cancel()
	s = b.toolbox
	const reply = "Away @everyone <@6>"
	tbIdleVoiceFixtureOwner(s, "1", reply, 120)
	s.data.Users["1"].Mailbox = tbMailbox{Enabled: true, Route: "email", Email: "owner@liulian.dev"}
	addGuild(t, b)
	b.S.DataReady = true
	tbIdleVoiceCacheUpdate(t, b, "1", "21", nil, false)
	f.answer = func(c call) (int, string) {
		if strings.HasSuffix(c.path, "/users/@me/channels") {
			if c.data["recipient_id"] == "5" {
				return http.StatusOK, `{"id":"701"}`
			}
			return http.StatusOK, `{"id":"700"}`
		}
		if strings.HasSuffix(c.path, "/channels/701/messages") {
			return http.StatusOK, `{"id":"801"}`
		}
		return http.StatusForbidden, `{"message":"Cannot send messages to this user","code":50007}`
	}

	join := func(recipient string) *dg.VoiceStateUpdate {
		event := tbIdleVoiceCacheUpdate(t, b, recipient, "21", nil, false)
		b.toolboxVoiceStateUpdate(b.S, event)
		b.wg.Wait()
		return event
	}
	attempted := func(recipient, channel string) string {
		t.Helper()
		calls := f.take()
		if len(calls) != 2 || calls[0].data["recipient_id"] != recipient || !strings.HasSuffix(calls[1].path, "/channels/"+channel+"/messages") {
			t.Fatalf("expected one Discord DM attempt to %s: %#v", recipient, calls)
		}
		msg := calls[1].data
		if msg["content"] != "<@1>:\n"+reply+"\n"+tbT(dg.ChineseTW, "MailVoiceReplyOffer", "<@1>") || msg["enforce_nonce"] != true {
			t.Fatalf("unexpected DM payload: %#v", msg)
		}
		allowed, _ := msg["allowed_mentions"].(map[string]any)
		parse, ok := allowed["parse"].([]any)
		if !ok || len(parse) != 0 {
			t.Fatalf("DM can ping: %#v", allowed)
		}
		nonce, _ := msg["nonce"].(string)
		if nonce == "" || len(nonce) > 25 {
			t.Fatalf("invalid Discord nonce: %q", nonce)
		}
		return nonce
	}
	event := join("6")
	first := attempted("6", "700")
	if len(s.idleReplies.offers["6"]) != 0 {
		t.Fatal("failed DM opened a reply window")
	}
	b.toolboxVoiceStateUpdate(b.S, event)
	b.wg.Wait()
	tbIdleVoiceCacheUpdate(t, b, "6", "", nil, false)
	join("6")
	if calls := f.take(); len(calls) != 0 {
		t.Fatalf("failed delivery was attempted again in the same idle episode: %#v", calls)
	}
	join("5")
	if attempted("5", "701") == first {
		t.Fatal("different recipients share a Discord nonce")
	}
	if offers := s.idleReplies.offers["5"]; len(offers) != 1 || offers[0].noticeID != "801" || !offers[0].mailbox {
		t.Fatalf("successful Discord DM did not open a reply window: %+v", offers)
	}
}
