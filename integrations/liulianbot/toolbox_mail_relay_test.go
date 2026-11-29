package bot

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"reflect"
	"slices"
	"strings"
	"testing"

	dg "github.com/bwmarrin/discordgo"
)

func toolboxQueuedRelay(t *testing.T, body string, files []tbMailAttachment) (*tbBridge, tbRequest) {
	t.Helper()
	const address = "owner@liulian.dev"
	s := toolboxFixture(t)
	in := tbRequest{ID: strings.Repeat("a", 20), Proof: strings.Repeat("b", 48), Body: body, Attachments: files}
	if err := s.change(func() {
		s.data.user("2").Mailbox = tbMailbox{Enabled: true, Route: "dm", Email: address}
		s.data.Receipts[in.ID] = &tbReceipt{Owner: "2", Route: "dm", Status: "MailAccepted", At: s.now(),
			MailboxHash: tbHash(address), ProofHash: tbHash(in.Proof), BodyHash: tbHash(body), AttachmentHash: tbMailAttachmentHash(files)}
	}); err != nil {
		t.Fatal(err)
	}
	return s, in
}

func TestToolboxMailRelayAttachmentProof(t *testing.T) {
	files := []tbMailAttachment{{Filename: "彩色.bin", Data: []byte{0, 255, '\r', '\n'}}, {Filename: "empty.bin", Data: []byte{}}}
	s, in := toolboxQueuedRelay(t, "Discord 1\n\nBody", files)
	var delivered int
	s.deliverDM = func(_ context.Context, owner, body, nonce string, got []tbMailAttachment) (*dg.Message, error) {
		if owner != "2" || body != in.Body || nonce != in.ID || !reflect.DeepEqual(files, got) {
			t.Fatalf("unexpected delivery: %q %q %q %+v", owner, body, nonce, got)
		}
		delivered++
		return nil, nil
	}
	for label, tamper := range map[string]func(*tbRequest){
		"body":     func(v *tbRequest) { v.Body += "!" },
		"proof":    func(v *tbRequest) { v.Proof = strings.Repeat("c", 48) },
		"filename": func(v *tbRequest) { v.Attachments[0].Filename = "other.bin" },
		"data":     func(v *tbRequest) { v.Attachments[0].Data = []byte{0, 254, '\r', '\n'} },
		"order":    func(v *tbRequest) { slices.Reverse(v.Attachments) },
		"strip":    func(v *tbRequest) { v.Attachments = nil },
		"append":   func(v *tbRequest) { v.Attachments = append(v.Attachments, tbMailAttachment{Filename: "added.bin"}) },
	} {
		t.Run(label, func(t *testing.T) {
			altered := in
			altered.Attachments = slices.Clone(in.Attachments)
			tamper(&altered)
			if err := s.mailReceived(t.Context(), altered); err != tbError("Denied") {
				t.Fatalf("substitution was not denied: %v", err)
			}
		})
	}
	for range 2 {
		if err := s.mailReceived(t.Context(), in); err != nil {
			t.Fatal(err)
		}
	}
	altered := in
	altered.Attachments = nil
	if err := s.mailReceived(t.Context(), altered); err != tbError("Denied") || delivered != 1 || s.data.Receipts[in.ID].Status != "DmDelivered" {
		t.Fatalf("replay protection failed: %v, deliveries=%d", err, delivered)
	}
}

func TestToolboxMailRelayRequestLimits(t *testing.T) {
	files := []tbMailAttachment{{Filename: "64k.bin", Data: bytes.Repeat([]byte{0xff}, 64<<10)}}
	s, in := toolboxQueuedRelay(t, "Discord 1\n\nBody", files)
	sensitive := func(route, id, proof string, payload []byte) int {
		r := httptest.NewRequest(http.MethodPost, "/v1/"+route, bytes.NewReader(payload))
		if id != "" || proof != "" {
			r.Header.Set("X-ToolBox-ID", id)
			r.Header.Set("X-ToolBox-Proof", proof)
		}
		w := httptest.NewRecorder()
		s.serve(w, r)
		return w.Code
	}
	var delivered int
	s.deliverDM = func(_ context.Context, owner, body, nonce string, got []tbMailAttachment) (*dg.Message, error) {
		if owner != "2" || body != in.Body || nonce != in.ID || !reflect.DeepEqual(files, got) {
			t.Fatal("HTTP callback did not deliver original file")
		}
		delivered++
		return nil, nil
	}
	raw, err := json.Marshal(in)
	if err != nil {
		t.Fatal(err)
	}
	if code := sensitive("mail/received", in.ID, strings.Repeat("c", 48), []byte("!")); code != 403 {
		t.Fatalf("unauthorized body parsed: %d", code)
	}
	s.mailRequestMu.Lock()
	code := sensitive("mail/received", in.ID, in.Proof, []byte("!"))
	s.mailRequestMu.Unlock()
	if code != 429 {
		t.Fatalf("concurrent large decode not rejected: %d", code)
	}
	for _, route := range []string{"mail/status", "sync"} {
		if code := sensitive(route, in.ID, in.Proof, raw); code != 400 {
			t.Fatalf("enlarged limit for %s: %d", route, code)
		}
	}
	if code := sensitive("mail/received", "", "", raw); code != 400 {
		t.Fatalf("enlarged unauthenticated body accepted: %d", code)
	}
	overLimit := httptest.NewRequest(http.MethodPost, "/v1/mail/received", bytes.NewReader(raw))
	overLimit.Header.Set("X-ToolBox-ID", in.ID)
	overLimit.Header.Set("X-ToolBox-Proof", in.Proof)
	overLimit.ContentLength = (22 << 20) + 1
	w := httptest.NewRecorder()
	s.serve(w, overLimit)
	if w.Code != 400 {
		t.Fatalf("configured relay request cap not enforced: %d", w.Code)
	}
	mismatch := bytes.Replace(raw, []byte(in.ID), []byte(strings.Repeat("c", 20)), 1)
	if code := sensitive("mail/received", in.ID, in.Proof, mismatch); code != 403 {
		t.Fatalf("mismatched header and payload accepted: %d", code)
	}
	if code := sensitive("mail/received", in.ID, in.Proof, raw); code != 200 || delivered != 1 {
		t.Fatalf("valid large relay status=%d deliveries=%d", code, delivered)
	}
}

func TestToolboxMailRelayLegacyText(t *testing.T) {
	s, in := toolboxQueuedRelay(t, "Discord 1\n\nQueued before attachment support", nil)
	var delivered int
	s.deliverDM = func(_ context.Context, owner, body, nonce string, got []tbMailAttachment) (*dg.Message, error) {
		if owner != "2" || body != in.Body || nonce != in.ID || len(got) != 0 {
			t.Fatal("legacy body or destination changed")
		}
		delivered++
		return nil, nil
	}
	altered := in
	altered.Attachments = []tbMailAttachment{{Filename: "injected.txt", Data: []byte("forged")}}
	if err := s.mailReceived(t.Context(), altered); err != tbError("Denied") {
		t.Fatalf("legacy proof accepted new file: %v", err)
	}
	raw, err := json.Marshal(in)
	if err != nil {
		t.Fatal(err)
	}
	r := httptest.NewRequest(http.MethodPost, "/v1/mail/received", bytes.NewReader(raw))
	w := httptest.NewRecorder()
	s.serve(w, r)
	if w.Code != 200 || delivered != 1 {
		t.Fatalf("legacy callback status=%d deliveries=%d", w.Code, delivered)
	}
}

func TestToolboxMailRelayLongBody(t *testing.T) {
	body := "Discord 1\n\n" + strings.Repeat("😀", 2500) + "\nhttps://cdn.discordapp.com/attachments/1/2/test\n "
	for _, count := range []int{1, tbMaxMailAttachments} {
		t.Run(fmt.Sprint(count), func(t *testing.T) {
			files := make([]tbMailAttachment, count)
			for i := range files {
				files[i] = tbMailAttachment{Filename: fmt.Sprintf("%d.bin", i), Data: []byte{byte(i)}}
			}
			s, in := toolboxQueuedRelay(t, body, files)
			var calls int
			s.deliverDM = func(_ context.Context, owner, caption, nonce string, payload []tbMailAttachment) (*dg.Message, error) {
				calls++
				if owner != "2" {
					t.Fatal(owner)
				}
				if calls == 2 {
					if caption != "" || nonce == in.ID || len(nonce) > 25 || !reflect.DeepEqual(files, payload) {
						t.Fatal("original files missing from continuation")
					}
					return nil, tbError("Uncertain")
				}
				if caption != "Discord 1" || nonce != in.ID || len(payload) == 0 {
					t.Fatal("missing caption, nonce or exact body file")
				}
				txt := payload[len(payload)-1]
				if txt.Filename != "message.txt" || string(txt.Data) != body {
					t.Fatal("long text changed")
				}
				original := payload[:len(payload)-1]
				if count == tbMaxMailAttachments && len(original) != 0 || count != tbMaxMailAttachments && !reflect.DeepEqual(original, files) {
					t.Fatal("original attachments missing or exceed Discord limit")
				}
				return nil, nil
			}
			err := s.mailReceived(t.Context(), in)
			status := s.data.Receipts[in.ID].Status
			if count == tbMaxMailAttachments {
				if err != tbError("Uncertain") || status != "DeliveryReview" || calls != 2 {
					t.Fatalf("partial send was not kept for review: err=%v status=%s calls=%d", err, status, calls)
				}
				if err = s.mailReceived(t.Context(), in); err != tbError("Uncertain") || calls != 2 {
					t.Fatalf("partial send replayed: err=%v calls=%d", err, calls)
				}
			} else if err != nil || status != "DmDelivered" || calls != 1 {
				t.Fatalf("long text delivery failed: err=%v status=%s calls=%d", err, status, calls)
			}
		})
	}
}
