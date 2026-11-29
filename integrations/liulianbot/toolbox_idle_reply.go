package bot

import (
	"context"
	"errors"
	"strings"
	"sync"
	"time"
	"unicode"
	"unicode/utf8"

	dg "github.com/bwmarrin/discordgo"
)

const (
	tbIdleReplyWindow = 5 * time.Minute
	// A delayed DM may still be fresh after one of its possible offers expires.
	// Retain that offer for overlap checks, not as a forwarding target.
	tbIdleReplyRetention  = 2 * tbIdleReplyWindow
	tbIdleReplyOfferLimit = 4096
	tbIdleReplySeenLimit  = 16384
)

type tbIdleReplyOffer struct {
	owner, noticeID string
	mailbox         bool
	sentAt          time.Time
	episode         tbIdleReplyEpoch
}

type tbIdleReplyEpoch struct {
	at     time.Time
	number uint64
}

type tbIdleReplyState struct {
	mu              sync.Mutex
	offers          map[string][]tbIdleReplyOffer // recipient → successful notices
	offerCount      int
	seen            map[string]time.Time        // inbound ID → expiration; never stores text or files
	ended           map[string]tbIdleReplyEpoch // owner → most recent idle episode boundary
	episode         uint64
	endedOverflow   tbIdleReplyEpoch // catch any older offer if an owner boundary did not fit
	sweepAt         time.Time
	lastTime        time.Time
	blockPlainUntil time.Time
}

// advance runs under mu. A backward clock step cannot revive pruned history.
func (r *tbIdleReplyState) advance(now time.Time) bool {
	if now.Before(r.lastTime) {
		return false
	}
	r.lastTime = now
	if !now.Before(r.sweepAt) {
		for recipient, offers := range r.offers {
			keep := offers[:0]
			for _, offer := range offers {
				if now.Sub(offer.sentAt) < tbIdleReplyRetention {
					keep = append(keep, offer)
				}
			}
			r.offerCount -= len(offers) - len(keep)
			clear(offers[len(keep):])
			if len(keep) == 0 {
				delete(r.offers, recipient)
			} else {
				r.offers[recipient] = keep
			}
		}
		for id, until := range r.seen {
			if !now.Before(until) {
				delete(r.seen, id)
			}
		}
		for owner, ended := range r.ended {
			if now.Sub(ended.at) >= tbIdleReplyRetention {
				delete(r.ended, owner)
			}
		}
		r.sweepAt = now.Add(30 * time.Second)
	}
	return true
}

// Capture this while the bridge lock still protects the idle-state check.
func (s *tbBridge) idleReplyEpoch() tbIdleReplyEpoch {
	r := &s.idleReplies
	r.mu.Lock()
	defer r.mu.Unlock()
	return tbIdleReplyEpoch{at: s.now(), number: r.episode}
}

func (s *tbBridge) invalidateIdleReplies(owner string) {
	r := &s.idleReplies
	r.mu.Lock()
	defer r.mu.Unlock()
	now := s.now()
	if !r.advance(now) {
		now = r.lastTime
	}
	r.episode++
	ended := tbIdleReplyEpoch{at: now, number: r.episode}
	if _, tracked := r.ended[owner]; !tracked && len(r.ended) == tbIdleReplyOfferLimit {
		r.endedOverflow = ended
		return
	}
	if r.ended == nil {
		r.ended = make(map[string]tbIdleReplyEpoch)
	}
	r.ended[owner] = ended
}

func (s *tbBridge) rememberIdleReply(recipient, owner, noticeID string, mailbox bool, sentAt time.Time) {
	s.rememberIdleReplyPrepared(recipient, owner, noticeID, mailbox, sentAt, tbIdleReplyEpoch{})
}

func (s *tbBridge) rememberIdleReplyPrepared(recipient, owner, noticeID string, mailbox bool, sentAt time.Time, episode tbIdleReplyEpoch) {
	if recipient == "" || owner == "" || recipient == owner || sentAt.IsZero() {
		return
	}
	r := &s.idleReplies
	r.mu.Lock()
	defer r.mu.Unlock()
	now := s.now()
	if !r.advance(now) {
		if until := r.lastTime.Add(tbIdleReplyRetention); until.After(r.blockPlainUntil) {
			r.blockPlainUntil = until
		}
		return
	}
	if now.Sub(sentAt) >= tbIdleReplyRetention {
		return
	}
	offers := r.offers[recipient]
	if noticeID != "" {
		for _, offer := range offers {
			if offer.noticeID == noticeID && offer.owner == owner {
				// A retried notice is the original Discord message, not a new window.
				return
			}
		}
	}
	if r.offerCount == tbIdleReplyOfferLimit {
		// Dropping an owner must not turn an ambiguous DM into a single-owner DM.
		if until := sentAt.Add(tbIdleReplyRetention); until.After(r.blockPlainUntil) {
			r.blockPlainUntil = until
		}
		return
	}
	if r.offers == nil {
		r.offers = make(map[string][]tbIdleReplyOffer)
	}
	offer := tbIdleReplyOffer{owner, noticeID, mailbox, sentAt, episode}
	if offer.predates(r.ended[owner]) || offer.predates(r.endedOverflow) ||
		(!episode.at.IsZero() && (now.Before(episode.at) || now.Sub(episode.at) >= tbIdleReplyWindow)) {
		offer.mailbox = false // still keep the notice as an ambiguity marker
	}
	r.offers[recipient] = append(offers, offer)
	r.offerCount++
}

func tbIdleReplyFresh(created, now time.Time) bool {
	return !now.Before(created) && now.Sub(created) < tbIdleReplyWindow
}

func (r *tbIdleReplyState) pending(recipient, id string, created, now time.Time) bool {
	r.mu.Lock()
	defer r.mu.Unlock()
	_, seen := r.seen[id]
	return !seen && len(r.offers[recipient]) != 0 && tbIdleReplyFresh(created, now)
}

func (o tbIdleReplyOffer) predates(end tbIdleReplyEpoch) bool {
	if o.episode.at.IsZero() {
		return !o.sentAt.After(end.at)
	}
	return o.episode.number < end.number
}

func (r *tbIdleReplyState) eligible(o tbIdleReplyOffer, created, now time.Time) bool {
	// Two events in the same snowflake millisecond cannot establish their order.
	return o.mailbox && !o.predates(r.ended[o.owner]) && !o.predates(r.endedOverflow) &&
		created.After(o.sentAt) && tbIdleReplyFresh(o.sentAt, now)
}

func (r *tbIdleReplyState) selectOwner(m *dg.Message, created, now time.Time) (owner, response string) {
	offers := r.offers[m.Author.ID]
	if len(offers) == 0 {
		return "", ""
	}
	ref := m.MessageReference
	if m.Type == dg.MessageTypeReply || (ref != nil && ref.Type != dg.MessageReferenceTypeForward) {
		if m.Type != dg.MessageTypeReply || ref == nil || ref.Type != dg.MessageReferenceTypeDefault ||
			ref.MessageID == "" || ref.ChannelID != m.ChannelID || ref.GuildID != "" {
			return "", "MailReplyInactive"
		}
		var match *tbIdleReplyOffer
		for i := range offers {
			if offers[i].noticeID == ref.MessageID {
				if match != nil {
					return "", "MailReplyInactive"
				}
				match = &offers[i]
			}
		}
		if match == nil || !r.eligible(*match, created, now) {
			return "", "MailReplyInactive"
		}
		return match.owner, ""
	}

	// Count any owner the DM could have been intended for when it was sent,
	// or any owner active now. Ended or mailbox-disabled notices block guessing too.
	var possible string
	for _, offer := range offers {
		if !tbIdleReplyFresh(offer.sentAt, created) && now.Sub(offer.sentAt) >= tbIdleReplyWindow {
			continue
		}
		if possible != "" && possible != offer.owner {
			return "", "MailReplyChoose"
		}
		possible = offer.owner
		if r.eligible(offer, created, now) {
			owner = offer.owner
		}
	}
	if owner != "" && now.Before(r.blockPlainUntil) {
		return "", "MailReplyChoose"
	}
	return owner, ""
}

func (r *tbIdleReplyState) claim(m *dg.Message, created time.Time, now func() time.Time) (owner, response string) {
	plain := tbIdleReplyContent(m)
	r.mu.Lock()
	defer r.mu.Unlock()
	at := now()
	if !r.advance(at) || !tbIdleReplyFresh(created, at) {
		return "", ""
	}
	if _, duplicate := r.seen[m.ID]; duplicate || len(r.seen) == tbIdleReplySeenLimit {
		return "", ""
	}
	owner, response = r.selectOwner(m, created, at)
	if owner == "" && response == "" {
		return "", ""
	}
	if r.seen == nil {
		r.seen = make(map[string]time.Time)
	}
	// Claim before any external side effect, even if sending a receipt fails.
	r.seen[m.ID] = created.Add(tbIdleReplyWindow)
	if !plain {
		return "", "MailReplyTextOnly"
	}
	return owner, response
}

func tbIdleReplyContent(m *dg.Message) bool {
	if m.EditedTimestamp != nil || m.Activity != nil || m.Application != nil || m.Thread != nil || m.Poll != nil ||
		len(m.Components)+len(m.StickerItems)+len(m.MessageSnapshots) != 0 ||
		m.Flags&^(dg.MessageFlagsSuppressEmbeds|dg.MessageFlagsSuppressNotifications|dg.MessageFlagsIsVoiceMessage) != 0 ||
		(m.MessageReference != nil && m.MessageReference.Type == dg.MessageReferenceTypeForward) {
		return false
	}
	if m.Flags&dg.MessageFlagsIsVoiceMessage != 0 &&
		(len(m.Attachments) != 1 || m.Attachments[0] == nil || !strings.HasPrefix(m.Attachments[0].ContentType, "audio/")) {
		return false
	}
	// Discord generates link previews from ordinary text. Send that text
	// unchanged without copying the generated metadata.
	if len(m.Embeds) != 0 && !strings.Contains(m.Content, "://") && !strings.Contains(m.Content, "www.") {
		return false
	}
	if len(m.Attachments) == 0 && strings.TrimSpace(m.Content) == "" {
		return false
	}
	if !utf8.ValidString(m.Content) {
		return false
	}
	for _, c := range m.Content {
		if unicode.IsControl(c) && c != '\r' && c != '\n' && c != '\t' {
			return false
		}
	}
	return true
}

func (b *Bot) toolboxMailboxReply(_ *dg.Session, event *dg.MessageCreate) {
	if b.toolbox == nil || event == nil || event.Message == nil {
		return
	}
	m := event.Message
	if m.Author == nil || m.Author.ID == "" || m.Author.Bot || m.Author.System || m.WebhookID != "" ||
		m.GuildID != "" || m.Member != nil || m.ChannelID == "" || m.Interaction != nil || m.InteractionMetadata != nil ||
		(m.Type != dg.MessageTypeDefault && m.Type != dg.MessageTypeReply) || m.Author.ID == b.self() {
		return
	}
	// Use the creation time encoded in the canonical Discord ID; arrival time
	// alone would allow an old gateway event to match a new mailbox offer.
	if m.ID == "" || m.ID[0] < '1' || m.ID[0] > '9' {
		return
	}
	created, err := dg.SnowflakeTimestamp(m.ID)
	if err != nil {
		return
	}
	s := b.toolbox
	if !s.idleReplies.pending(m.Author.ID, m.ID, created, s.now()) {
		return
	}
	message := *m // the gateway's cache can update the original message in place
	b.work(func() {
		m := &message
		if b.ctx.Err() != nil {
			return
		}
		cfg, err := b.cfg.Current()
		if err != nil {
			report("ToolBox mailbox reply configuration", err)
			return // could be a prefix command; do not route on unknown configuration
		}
		text := strings.TrimSpace(m.Content)
		if strings.HasPrefix(m.Content, cfg.Prefix) || strings.HasPrefix(text, cfg.Prefix) || strings.HasPrefix(text, "/") ||
			!b.toolboxMailboxDM(m.ChannelID, m.Author.ID) || b.ctx.Err() != nil {
			return
		}
		owner, key := s.idleReplies.claim(m, created, s.now)
		if owner == "" && key == "" {
			return
		}
		locale := m.Author.Locale
		if locale == "" {
			locale = cfg.DefaultLanguage
		}
		lang := dg.Locale(strings.ReplaceAll(locale, "_", "-"))
		var reply string
		if owner == "" {
			reply = tbT(lang, key)
		} else {
			reply, err = s.submitIdleMail(b.ctx, lang, m.Author.ID, owner, m.Content, m.Attachments)
			if err != nil {
				var localized tbError
				if errors.As(err, &localized) {
					reply = tbT(lang, string(localized))
				} else {
					report("ToolBox mailbox reply", err)
					reply = tbT(lang, "Failed")
				}
			}
		}
		ctx, cancel := context.WithTimeout(b.ctx, 10*time.Second)
		defer cancel()
		_, err = b.S.ChannelMessageSendComplex(m.ChannelID, &dg.MessageSend{
			Content: reply, Reference: m.SoftReference(),
			AllowedMentions: &dg.MessageAllowedMentions{Parse: []dg.AllowedMentionType{}},
		}, dg.WithContext(ctx))
		report("ToolBox mailbox reply receipt", err)
	})
}

func (b *Bot) toolboxMailboxDM(channel, sender string) bool {
	state := b.S.State
	if ch, err := state.Channel(channel); err == nil {
		state.RLock()
		private := ch.Type == dg.ChannelTypeDM && ch.GuildID == ""
		known := len(ch.Recipients) != 0
		match := tbIdleReplyDMRecipient(ch, sender)
		state.RUnlock()
		if !private || known {
			return private && match
		}
	}
	ctx, cancel := context.WithTimeout(b.ctx, 10*time.Second)
	defer cancel()
	ch, err := b.S.Channel(channel, dg.WithContext(ctx))
	return err == nil && ch != nil && ch.ID == channel && ch.Type == dg.ChannelTypeDM && ch.GuildID == "" && tbIdleReplyDMRecipient(ch, sender)
}

func tbIdleReplyDMRecipient(ch *dg.Channel, sender string) bool {
	return len(ch.Recipients) == 1 && ch.Recipients[0] != nil && ch.Recipients[0].ID == sender
}
