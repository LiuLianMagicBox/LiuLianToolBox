package bot

import (
	"testing"
	"time"
)

func tbEpisodeFixture(t *testing.T) (*tbBridge, string, *time.Time) {
	t.Helper()
	s := toolboxFixture(t)
	now := time.Unix(1000, 0)
	s.now = func() time.Time { return now }
	_, token := tbDeviceFor(t, s, "1", "Desk")
	tbEpisodeCall(t, s, token, "idle", tbRequest{Enabled: true, Minutes: 10, Reply: "Back later"})
	tbEpisodeCall(t, s, token, "sync", tbRequest{Name: "Desk", IdleSeconds: 660})
	return s, token, &now
}

func tbEpisodeCall(t *testing.T, s *tbBridge, token, route string, in tbRequest) {
	t.Helper()
	if _, err := tbCall(s, route, token, in); err != nil {
		t.Fatalf("%s: %v", route, err)
	}
}

func tbEpisodeNotice(t *testing.T, s *tbBridge, recipient, want string, authorized bool) string {
	t.Helper()
	s.mu.Lock()
	defer s.mu.Unlock()
	reply, nonce := s.reserveIdleNotice("1", recipient, tbGrant{Idle: authorized})
	if reply != want || (want == "" && nonce != "") || (want != "" && (nonce == "" || len(nonce) > 25)) {
		t.Fatalf("recipient %s: unexpected idle reply or nonce", recipient)
	}
	return nonce
}

func tbEpisodeRestart(t *testing.T, s *tbBridge, now *time.Time) *tbBridge {
	t.Helper()
	restart, err := newTB(s.configPath, s.stateDB)
	if err != nil {
		t.Fatal(err)
	}
	restart.now = func() time.Time { return *now }
	restart.voices = s.voices
	return restart
}

func TestToolboxIdleEpisodeRestart(t *testing.T) {
	s, token, now := tbEpisodeFixture(t)
	first := tbEpisodeNotice(t, s, "2", "Back later", true)
	tbEpisodeNotice(t, s, "2", "", true)
	tbEpisodeNotice(t, s, "1", "", true)

	// Even a long restart gap cannot prove that the devices stopped being idle.
	*now = now.Add(time.Minute)
	s = tbEpisodeRestart(t, s, now)
	tbEpisodeNotice(t, s, "2", "", true)
	tbEpisodeCall(t, s, token, "sync", tbRequest{Name: "Desk", IdleSeconds: 720})
	tbEpisodeNotice(t, s, "2", "", true)
	if second := tbEpisodeNotice(t, s, "3", "Back later", true); second == first {
		t.Fatal("different reservations used the same nonce")
	}

	// An observed active heartbeat is a durable boundary, even if we restart
	// before receiving another idle heartbeat.
	tbEpisodeCall(t, s, token, "sync", tbRequest{Name: "Desk", IdleSeconds: 0})
	tbEpisodeNotice(t, s, "2", "", true)
	s = tbEpisodeRestart(t, s, now)
	tbEpisodeCall(t, s, token, "sync", tbRequest{Name: "Desk", IdleSeconds: 660})
	if next := tbEpisodeNotice(t, s, "2", "Back later", true); next == first {
		t.Fatal("new episode reused an old nonce")
	}
}

func TestToolboxIdleEpisodeFreshnessAndUnlink(t *testing.T) {
	s, token, now := tbEpisodeFixture(t)
	_, laptop := tbDeviceFor(t, s, "1", "Laptop")
	*now = now.Add(time.Second)
	tbEpisodeCall(t, s, laptop, "sync", tbRequest{Name: "Laptop", IdleSeconds: 661})
	tbEpisodeNotice(t, s, "2", "Back later", true)

	// The laptop bridges the desk's first expiry; the owner remains idle.
	*now = now.Add(tbFresh - time.Second)
	tbEpisodeCall(t, s, token, "sync", tbRequest{Name: "Desk", IdleSeconds: 675})
	tbEpisodeNotice(t, s, "2", "", true)
	tbEpisodeCall(t, s, laptop, "unlink", tbRequest{})
	tbEpisodeNotice(t, s, "2", "", true)

	// A gap with no fresh device ends the episode, even without a voice event.
	*now = now.Add(tbFresh)
	tbEpisodeCall(t, s, token, "sync", tbRequest{Name: "Desk", IdleSeconds: 690})
	tbEpisodeNotice(t, s, "2", "Back later", true)

	tbEpisodeCall(t, s, token, "unlink", tbRequest{})
	s = tbEpisodeRestart(t, s, now)
	_, token = tbDeviceFor(t, s, "1", "Desk")
	tbEpisodeCall(t, s, token, "sync", tbRequest{Name: "Desk", IdleSeconds: 690})
	tbEpisodeNotice(t, s, "2", "Back later", true)
}

func TestToolboxIdleEpisodePreferenceAndGrant(t *testing.T) {
	s, token, _ := tbEpisodeFixture(t)
	tbEpisodeNotice(t, s, "2", "Back later", true)
	tbEpisodeCall(t, s, token, "idle", tbRequest{Enabled: true, Minutes: 11, Reply: "Still away"})
	tbEpisodeNotice(t, s, "2", "", true)
	tbEpisodeNotice(t, s, "3", "Still away", true)

	tbEpisodeCall(t, s, token, "idle", tbRequest{Enabled: true, Minutes: 12, Reply: "Still away"})
	tbEpisodeNotice(t, s, "2", "", true)
	tbEpisodeCall(t, s, token, "idle", tbRequest{Enabled: true, Minutes: 11, Reply: "Still away"})
	tbEpisodeNotice(t, s, "2", "Still away", true)
	tbEpisodeCall(t, s, token, "idle", tbRequest{Minutes: 11, Reply: "Still away"})
	tbEpisodeNotice(t, s, "2", "", true)
	tbEpisodeCall(t, s, token, "idle", tbRequest{Enabled: true, Minutes: 11, Reply: "Still away"})
	tbEpisodeNotice(t, s, "2", "Still away", true)

	config, err := tbSettings(s.configPath)
	if err != nil {
		t.Fatal(err)
	}
	delete(config.Users, "1")
	writeTBConfig(t, s.configPath, config)
	tbEpisodeCall(t, s, token, "sync", tbRequest{Name: "Desk", IdleSeconds: 660})
	config.Users["1"] = tbGrant{Idle: true}
	writeTBConfig(t, s.configPath, config)
	tbEpisodeNotice(t, s, "2", "Still away", true)

	tbEpisodeNotice(t, s, "2", "", false)
	tbEpisodeNotice(t, s, "2", "Still away", true)
}

func TestToolboxIdleEpisodePersistenceFailure(t *testing.T) {
	s, token, now := tbEpisodeFixture(t)
	view, err := tbCall(s, "sync", token, tbRequest{Name: "Desk", IdleSeconds: 660})
	if err != nil {
		t.Fatal(err)
	}
	id := view.(tbSnapshot).ID
	device, err := s.alarm("1", id, now.Add(time.Hour))
	if err != nil {
		t.Fatal(err)
	}
	alarm := device.Alarms[0].ID
	tbEpisodeNotice(t, s, "2", "Back later", true)
	if _, err := s.stateDB.ExecContext(t.Context(), "RENAME TABLE toolbox_state TO toolbox_state_blocked"); err != nil {
		t.Fatal(err)
	}

	// With storage unavailable, a steady idle sync still needs no database access.
	tbEpisodeCall(t, s, token, "sync", tbRequest{Name: "Desk", IdleSeconds: 660})
	tbEpisodeNotice(t, s, "2", "", true)
	tbEpisodeNotice(t, s, "3", "", true)

	*now = now.Add(time.Second)
	update := tbRequest{Name: "Renamed", Acks: []string{alarm}, Apps: []tbApp{{"new", "New app"}}}
	if _, err := tbCall(s, "sync", token, update); err == nil {
		t.Fatal("changed sync succeeded without storage")
	}
	if d := s.data.Devices[id]; d.Name != "Desk" || len(d.Alarms) != 1 || d.Alarms[0].ID != alarm {
		t.Fatal("failed sync changed the name or acknowledged the alarm")
	}
	if live := s.live[id]; !live.Seen.Equal(now.Add(-time.Second)) || live.IdleSeconds != 660 || len(live.Apps) != 0 {
		t.Fatal("failed sync published the new heartbeat")
	}
	if !s.data.IdleNotices["1"]["2"] {
		t.Fatal("failed sync ended the idle episode")
	}

	if _, err := s.stateDB.ExecContext(t.Context(), "RENAME TABLE toolbox_state_blocked TO toolbox_state"); err != nil {
		t.Fatal(err)
	}
	tbEpisodeNotice(t, s, "2", "", true)
	tbEpisodeNotice(t, s, "3", "Back later", true)

	revision := func() int64 {
		t.Helper()
		var n int64
		if err := s.stateDB.QueryRowContext(t.Context(), "SELECT revision FROM toolbox_state WHERE id=1").Scan(&n); err != nil {
			t.Fatal(err)
		}
		return n
	}
	before := revision()
	tbEpisodeCall(t, s, token, "sync", update)
	if got := revision(); got != before+1 {
		t.Fatalf("combined sync used %d database writes, want 1", got-before)
	}
	if d := s.data.Devices[id]; d.Name != "Renamed" || len(d.Alarms) != 0 || len(s.data.IdleNotices["1"]) != 0 {
		t.Fatal("successful sync did not apply all changes")
	}
}
