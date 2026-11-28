package bot

import "time"

type tbIdleStatus uint8

const (
	// After a restart, linked devices have no reports yet. That alone is not
	// evidence that the previous idle episode ended.
	tbIdleUnknown tbIdleStatus = iota
	tbIdleInactive
	tbIdleActive
)

func (s *tbBridge) idleStatus(owner string, pref tbIdle, now time.Time) tbIdleStatus {
	if !pref.Enabled || pref.Reply == "" {
		return tbIdleInactive
	}
	linked, reported, fresh := false, false, false
	threshold := int64(pref.Minutes) * 60
	for id, d := range s.data.Devices {
		if d.Owner != owner {
			continue
		}
		linked = true
		l, ok := s.live[id]
		if !ok {
			continue
		}
		reported = true
		if now.Sub(l.Seen) >= tbFresh {
			continue
		}
		if l.IdleSeconds < threshold {
			return tbIdleInactive
		}
		fresh = true
	}
	if fresh {
		return tbIdleActive
	}
	if !linked || reported {
		return tbIdleInactive
	}
	return tbIdleUnknown
}

func (s *tbBridge) idlePreference(owner string) tbIdle {
	if p := s.data.Users[owner]; p != nil {
		return p.Idle
	}
	return tbIdle{}
}

// Episode operations run under mu. Boundaries and reservations are persisted;
// ordinary idle heartbeats only update the live state.
func (s *tbBridge) endIdleEpisode(owner string) error {
	if len(s.data.IdleNotices[owner]) == 0 {
		return nil
	}
	return s.change(func() { delete(s.data.IdleNotices, owner) })
}

func (s *tbBridge) syncIdleLive(d *tbDevice, live tbLive, grant tbGrant) error {
	if len(s.data.IdleNotices[d.Owner]) == 0 {
		s.live[d.ID] = live
		return nil
	}
	pref := s.idlePreference(d.Owner)
	before := s.idleStatus(d.Owner, pref, live.Seen)
	s.live[d.ID] = live
	if !grant.Idle || before == tbIdleInactive || s.idleStatus(d.Owner, pref, live.Seen) != tbIdleActive {
		return s.endIdleEpisode(d.Owner)
	}
	return nil
}

func (s *tbBridge) setIdlePreference(owner string, pref tbIdle) error {
	old := s.idlePreference(owner)
	end := false
	if len(s.data.IdleNotices[owner]) != 0 {
		now := s.now()
		end = s.idleStatus(owner, old, now) == tbIdleInactive || s.idleStatus(owner, pref, now) == tbIdleInactive
	}
	if old == pref && !end {
		return nil
	}
	return s.change(func() {
		s.data.user(owner).Idle = pref
		if end {
			delete(s.data.IdleNotices, owner)
		}
	})
}

// reserveIdleNotice is called with mu held. Once a reservation is saved, an
// ambiguous send outcome must not allow another send in the same episode.
func (s *tbBridge) reserveIdleNotice(owner, recipient string, grant tbGrant) (reply, nonce string) {
	if owner == "" || recipient == "" || owner == recipient {
		return "", ""
	}
	pref := s.idlePreference(owner)
	if !grant.Idle {
		_ = s.endIdleEpisode(owner)
		return "", ""
	}
	switch s.idleStatus(owner, pref, s.now()) {
	case tbIdleInactive:
		_ = s.endIdleEpisode(owner)
		return "", ""
	case tbIdleUnknown:
		return "", ""
	}
	if s.data.IdleNotices[owner][recipient] {
		return "", ""
	}
	if err := s.change(func() {
		if s.data.IdleNotices == nil {
			s.data.IdleNotices = make(map[string]map[string]bool)
		}
		if s.data.IdleNotices[owner] == nil {
			s.data.IdleNotices[owner] = make(map[string]bool)
		}
		s.data.IdleNotices[owner][recipient] = true
	}); err != nil {
		return "", ""
	}
	return pref.Reply, tbRandom()[:24]
}
