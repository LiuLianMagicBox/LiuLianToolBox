package bot

import (
	"bytes"
	"encoding/json"
	"os"
	"path/filepath"
	"reflect"
	"testing"

	"github.com/LiuLianMagicBox/LiuLianBot/discord-part/internal/testdb"
)

const tbLegacyStateFixture = `{
  "Devices": {
    "a": {"ID":"a","Name":"Desk","Owner":"1","TokenHash":"old-token-hash","Peer":"b","Alarms":[{"ID":"alarm","Due":"2026-01-01T12:00:00Z"}]},
    "b": {"ID":"b","Name":"Laptop","Owner":"2","Peer":"a"}
  },
  "Users": {"1":{"DefaultDevice":"a","Idle":{"Enabled":true,"Minutes":10,"Reply":"Away"},"Mailbox":{"Enabled":true,"Route":"email","Email":"owner@liulian.dev"}}},
  "Receipts": {"mail":{"Owner":"1","Sender":"2","Route":"email","Status":"MailAccepted","At":"2026-01-01T11:00:00Z"}},
  "IdleNotices": {"1":{"2":true}}
}`

func TestToolboxMySQLMigration(t *testing.T) {
	db, _ := testdb.New(t)
	dir := t.TempDir()
	path := filepath.Join(dir, "toolbox.json")
	legacy := filepath.Join(dir, "state.json")
	writeTBConfig(t, path, tbConfig{Listen: "127.0.0.1:0", StateFile: "state.json"})
	if _, err := newTB(path, db); err == nil {
		t.Fatal("missing explicit legacy file silently initialized empty state")
	}
	writeLegacy := func(raw string) {
		t.Helper()
		if err := os.WriteFile(legacy, []byte(raw), 0600); err != nil {
			t.Fatal(err)
		}
	}
	writeLegacy(`{`)
	if _, err := newTB(path, db); err == nil {
		t.Fatal("invalid legacy file silently initialized empty state")
	}
	writeLegacy(tbLegacyStateFixture)
	var want tbData
	if err := json.Unmarshal([]byte(tbLegacyStateFixture), &want); err != nil {
		t.Fatal(err)
	}
	s, err := newTB(path, db)
	if err != nil {
		t.Fatal(err)
	}
	if !reflect.DeepEqual(s.data, want) {
		t.Fatalf("legacy state was not imported: %+v", s.data)
	}
	if err := s.change(func() { s.data.Devices["a"].Name = "Renamed" }); err != nil {
		t.Fatal(err)
	}
	if raw, err := os.ReadFile(legacy); err != nil || !bytes.Equal(raw, []byte(tbLegacyStateFixture)) {
		t.Fatalf("MySQL write touched the legacy file: %v", err)
	}
	writeLegacy(`{`)
	restart, err := newTB(path, db)
	if err != nil {
		t.Fatal(err)
	}
	want.Devices["a"].Name = "Renamed"
	if !reflect.DeepEqual(restart.data, want) {
		t.Fatalf("restart did not load the current MySQL state: %+v", restart.data)
	}
}

func TestToolboxMySQLRejectsStaleWrite(t *testing.T) {
	first := toolboxFixture(t)
	stale, err := newTB(first.configPath, first.stateDB)
	if err != nil {
		t.Fatal(err)
	}
	if err := first.change(func() { first.data.user("1").DefaultDevice = "first" }); err != nil {
		t.Fatal(err)
	}
	if err := stale.change(func() { stale.data.user("2").DefaultDevice = "stale" }); err == nil {
		t.Fatal("stale bridge overwrote newer MySQL state")
	}
	if stale.data.Users["2"] != nil {
		t.Fatal("failed MySQL change was not rolled back in memory")
	}
	restart, err := newTB(first.configPath, first.stateDB)
	if err != nil {
		t.Fatal(err)
	}
	if p := restart.data.Users["1"]; p == nil || p.DefaultDevice != "first" || restart.data.Users["2"] != nil {
		t.Fatal("newer state did not survive the stale write")
	}
}
