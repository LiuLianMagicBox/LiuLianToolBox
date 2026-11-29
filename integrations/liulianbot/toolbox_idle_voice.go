package bot

import (
	"context"
	"time"

	dg "github.com/bwmarrin/discordgo"
)

type tbIdleVoiceNotice struct {
	owner, reply, nonce string
	mailbox             bool
	epoch               tbIdleReplyEpoch
}

func (b *Bot) toolboxVoiceStateUpdate(_ *dg.Session, event *dg.VoiceStateUpdate) {
	if event == nil || event.VoiceState == nil || event.GuildID == "" || event.ChannelID == "" || event.UserID == "" {
		return
	}
	// Discordgo updates its cache and fills BeforeUpdate before invoking handlers.
	if event.BeforeUpdate != nil && event.BeforeUpdate.ChannelID == event.ChannelID {
		return
	}
	guild, channel, recipient := event.GuildID, event.ChannelID, event.UserID
	member := event.Member
	if (member == nil || member.User == nil) && event.BeforeUpdate != nil {
		member = event.BeforeUpdate.Member
	}
	memberKnown := member != nil && member.User != nil
	if memberKnown && (member.User.ID != recipient || member.User.Bot) {
		return
	}
	// This session dispatches handlers synchronously. Keep config, disk and REST work off the gateway.
	b.work(func() {
		if b.ctx.Err() != nil {
			return
		}
		for _, notice := range b.reserveToolboxIdleVoice(guild, channel, recipient, memberKnown) {
			if b.ctx.Err() != nil {
				return
			}
			ctx, cancel := context.WithTimeout(b.ctx, 10*time.Second)
			// deliverDM suppresses all allowed mentions, including these owner links.
			msg, err := b.toolbox.deliverDM(ctx, recipient, "<@"+notice.owner+">:\n"+notice.reply, notice.nonce, nil)
			if err == nil {
				b.toolbox.rememberIdleDelivery(recipient, notice.owner, notice.mailbox, msg, notice.epoch, false)
			}
			cancel()
			report("ToolBox idle voice DM", err)
		}
	})
}

func (b *Bot) reserveToolboxIdleVoice(guild, channel, recipient string, memberKnown bool) []tbIdleVoiceNotice {
	s := b.toolbox
	s.mu.Lock()
	defer s.mu.Unlock()
	peers, lang := b.toolboxIdleVoicePeers(guild, channel, recipient, memberKnown)
	if len(peers) == 0 {
		return nil
	}
	c, err := tbSettings(s.configPath)
	if err != nil {
		report("ToolBox idle voice config", err)
		return nil
	}
	reserved := peers[:0]
	for _, peer := range peers {
		peer.reply, peer.nonce = s.reserveIdleNotice(peer.owner, recipient, c.Users[peer.owner])
		if peer.reply != "" {
			peer.epoch = s.idleReplyEpoch()
			if _, err := s.data.Users[peer.owner].mailboxDestination(c, peer.owner); err == nil {
				peer.mailbox = true
				peer.reply += "\n" + tbT(lang, "MailVoiceReplyOffer", "<@"+peer.owner+">")
			}
			reserved = append(reserved, peer)
		}
	}
	return reserved
}

// toolboxIdleVoicePeers takes a fresh snapshot under the bridge lock, before reserving notices.
func (b *Bot) toolboxIdleVoicePeers(guild, channel, recipient string, memberKnown bool) ([]tbIdleVoiceNotice, dg.Locale) {
	b.S.RLock()
	ready := b.S.StateEnabled && b.S.DataReady
	b.S.RUnlock()
	st := b.S.State
	if !ready || st == nil {
		return nil, ""
	}
	st.RLock()
	defer st.RUnlock()
	if !st.TrackVoice || (st.User != nil && st.User.ID == recipient) {
		return nil, ""
	}
	for _, g := range st.Guilds {
		if g == nil || g.ID != guild || g.Unavailable {
			continue
		}
		if !memberKnown {
			// Voice payloads can omit Member. Trust only a known human in the guild cache.
			for _, m := range g.Members {
				if m != nil && m.User != nil && m.User.ID == recipient {
					memberKnown = !m.User.Bot
					break
				}
			}
			if !memberKnown {
				return nil, ""
			}
		}
		var peers []tbIdleVoiceNotice
		present := false
		for _, voice := range g.VoiceStates {
			if voice == nil || voice.ChannelID != channel {
				continue
			}
			if voice.UserID == recipient {
				present = true
			} else if b.toolbox.data.Users[voice.UserID] != nil {
				peers = append(peers, tbIdleVoiceNotice{owner: voice.UserID})
			}
		}
		if present {
			return peers, dg.Locale(g.PreferredLocale)
		}
		return nil, ""
	}
	return nil, ""
}
