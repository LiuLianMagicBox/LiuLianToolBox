package bot

import (
	"context"
	"database/sql"
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"time"
)

const tbStateTimeout = 10 * time.Second

// The snapshot also marks completion of the one-time import. Inserting it in
// one statement avoids marking a partial or failed import as complete.
const tbStateTable = `CREATE TABLE IF NOT EXISTS toolbox_state (
	id TINYINT PRIMARY KEY CHECK (id = 1),
	state JSON NOT NULL,
	revision BIGINT NOT NULL CHECK (revision > 0)
) ENGINE=InnoDB`

func (s *tbBridge) loadState(legacyPath string, requireLegacy bool) error {
	if s.stateDB == nil {
		return errors.New("ToolBox requires the bot MySQL database")
	}
	ctx, cancel := context.WithTimeout(context.Background(), tbStateTimeout)
	defer cancel()
	if _, err := s.stateDB.ExecContext(ctx, tbStateTable); err != nil {
		return fmt.Errorf("initialize ToolBox state table: %w", err)
	}
	if err := s.readState(ctx); !errors.Is(err, sql.ErrNoRows) {
		return err
	}

	seed, err := tbReadLegacyState(legacyPath, requireLegacy)
	if err != nil {
		return err
	}
	// Another process may have initialized the row since our read. Its state
	// always wins, and a late initializer never overwrites it.
	if _, err := s.stateDB.ExecContext(ctx, `INSERT INTO toolbox_state (id, state, revision)
		VALUES (1, CONVERT(? USING utf8mb4), 1) ON DUPLICATE KEY UPDATE id = id`, seed); err != nil {
		return fmt.Errorf("initialize ToolBox state: %w", err)
	}
	return s.readState(ctx)
}

func tbReadLegacyState(path string, required bool) ([]byte, error) {
	if path != "" {
		state, err := os.ReadFile(path)
		if required || !errors.Is(err, os.ErrNotExist) {
			if err == nil {
				_, err = tbDecodeState(state)
			}
			if err != nil {
				return nil, fmt.Errorf("import ToolBox legacy state %q: %w", path, err)
			}
			return state, nil
		}
	}
	return []byte(`{"Devices":{},"Users":{},"Receipts":{}}`), nil
}

func tbDecodeState(raw []byte) (tbData, error) {
	var data tbData
	if err := json.Unmarshal(raw, &data); err != nil {
		return tbData{}, err
	}
	if data.Devices == nil || data.Users == nil || data.Receipts == nil {
		return tbData{}, errors.New("missing ToolBox state collections")
	}
	for _, device := range data.Devices {
		if device == nil {
			return tbData{}, errors.New("null ToolBox device")
		}
	}
	for _, user := range data.Users {
		if user == nil {
			return tbData{}, errors.New("null ToolBox user")
		}
	}
	for _, receipt := range data.Receipts {
		if receipt == nil {
			return tbData{}, errors.New("null ToolBox receipt")
		}
	}
	return data, nil
}

func (s *tbBridge) readState(ctx context.Context) error {
	var raw []byte
	var revision int64
	if err := s.stateDB.QueryRowContext(ctx, `SELECT state, revision FROM toolbox_state WHERE id = 1`).Scan(&raw, &revision); err != nil {
		return fmt.Errorf("read ToolBox state: %w", err)
	}
	data, err := tbDecodeState(raw)
	if err != nil {
		return fmt.Errorf("decode ToolBox state: %w", err)
	}
	s.data, s.stateSnapshot, s.stateRevision = data, raw, revision
	return nil
}

// All mutations run under mu and publish only after the SQL update succeeds.
func (s *tbBridge) change(fn func()) error {
	fn()
	raw, err := json.Marshal(s.data)
	if err == nil {
		err = s.writeState(raw)
	}
	if err != nil {
		var previous tbData
		if decodeErr := json.Unmarshal(s.stateSnapshot, &previous); decodeErr != nil {
			panic(decodeErr) // The checkpoint has already been decoded or encoded successfully.
		}
		s.data = previous
		return fmt.Errorf("save ToolBox state: %w", err)
	}
	s.stateSnapshot = raw
	s.stateRevision++
	return nil
}

func (s *tbBridge) writeState(raw []byte) error {
	ctx, cancel := context.WithTimeout(context.Background(), tbStateTimeout)
	defer cancel()
	// The revision guard prevents a stale process (including after an
	// ambiguous database disconnect) from overwriting a newer snapshot.
	result, err := s.stateDB.ExecContext(ctx, `UPDATE toolbox_state
		SET state = CONVERT(? USING utf8mb4), revision = revision + 1 WHERE id = 1 AND revision = ?`, raw, s.stateRevision)
	if err != nil {
		return err
	}
	updated, err := result.RowsAffected()
	if err != nil {
		return err
	}
	if updated != 1 {
		return errors.New("ToolBox state revision changed; restart the bot to reload it")
	}
	return nil
}
