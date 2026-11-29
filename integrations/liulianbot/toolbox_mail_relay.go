package bot

import (
	"bytes"
	"context"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/binary"
	"encoding/hex"
	"strings"

	dg "github.com/bwmarrin/discordgo"
)

const (
	tbMaxMailBodyBytes         = 40 << 10
	tbMaxMailRelayRequestBytes = 22 << 20 // 16 MiB decoded files, plus base64 and JSON framing.
)

func tbMailRelayProof(r *tbReceipt, proof string) bool {
	return r != nil && r.Route == "dm" && len(proof) == 48 && subtle.ConstantTimeCompare([]byte(r.ProofHash), []byte(tbHash(proof))) == 1
}

func (s *tbBridge) authorizeMailRelay(id, proof string) bool {
	if len(id) != 20 {
		return false
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	return tbMailRelayProof(s.data.Receipts[id], proof)
}

func tbValidMailAttachments(files []tbMailAttachment) bool {
	if len(files) > tbMaxMailAttachments {
		return false
	}
	total := 0
	for _, file := range files {
		if len(file.Data) > tbMaxMailAttachmentBytes || len(file.Filename) > tbMaxMailFilenameBytes ||
			file.Filename == "" || tbMailFilename(file.Filename) != file.Filename {
			return false
		}
		total += len(file.Data)
		if total > tbMaxMailAttachmentTotalBytes {
			return false
		}
	}
	return true
}

func tbMailAttachmentHash(files []tbMailAttachment) string {
	if len(files) == 0 {
		return "" // Pre-attachment receipts remain valid for text-only relays.
	}
	h := sha256.New()
	var size [8]byte
	writeSize := func(n int) {
		binary.BigEndian.PutUint64(size[:], uint64(n))
		h.Write(size[:])
	}
	writeSize(len(files))
	for _, file := range files {
		writeSize(len(file.Filename))
		h.Write([]byte(file.Filename))
		writeSize(len(file.Data))
		h.Write(file.Data)
	}
	var digest [sha256.Size]byte
	return hex.EncodeToString(h.Sum(digest[:0]))
}

func tbMailDiscordFiles(files []tbMailAttachment) []*dg.File {
	if len(files) == 0 {
		return nil
	}
	out := make([]*dg.File, len(files))
	parts := make([]struct {
		file   dg.File
		reader bytes.Reader
	}, len(files))
	for i, file := range files {
		p := &parts[i]
		p.reader.Reset(file.Data)
		p.file = dg.File{Name: file.Filename, ContentType: "application/octet-stream", Reader: &p.reader}
		out[i] = &p.file
	}
	return out
}

func tbDiscordMailBodyFits(body string) bool {
	units := 0
	for _, r := range body {
		units++
		if r > 0xffff {
			units++
		}
		if units > 2000 {
			return false
		}
	}
	return true
}

func (s *tbBridge) deliverMailDM(ctx context.Context, owner string, in tbRequest) error {
	if tbDiscordMailBodyFits(in.Body) {
		_, err := s.deliverDM(ctx, owner, in.Body, in.ID, in.Attachments)
		return err
	}
	// Keep the body byte-for-byte, including fallback links and whitespace.
	caption, _, _ := strings.Cut(in.Body, "\n")
	if !tbDiscordMailBodyFits(caption) {
		caption = "Discord"
	}
	textFile := tbMailAttachment{Filename: "message.txt", Data: []byte(in.Body)}
	if len(in.Attachments) < tbMaxMailAttachments {
		_, err := s.deliverDM(ctx, owner, caption, in.ID, append(in.Attachments, textFile))
		return err
	}
	if _, err := s.deliverDM(ctx, owner, caption, in.ID, []tbMailAttachment{textFile}); err != nil {
		return err
	}
	// The caller keeps DeliveryReview on any error, including a partial send.
	_, err := s.deliverDM(ctx, owner, "", in.ID+"-f", in.Attachments)
	return err
}
