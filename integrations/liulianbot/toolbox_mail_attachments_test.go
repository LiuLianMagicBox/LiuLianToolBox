package bot

import (
	"bytes"
	"context"
	"errors"
	"io"
	"net/http"
	"strings"
	"testing"
	"unicode/utf8"

	dg "github.com/bwmarrin/discordgo"
)

const tbTestAttachmentURL = "https://cdn.discordapp.com/attachments/100/200/example.bin?ex=1&is=2&hm=3"

func TestToolboxDiscordAttachmentPolicy(t *testing.T) {
	for _, raw := range []string{
		tbTestAttachmentURL, "https://media.discordapp.net/attachments/100/200/%E6%96%87%E4%BB%B6.png",
	} {
		if !tbDiscordAttachmentURL(raw) {
			t.Fatal("rejected Discord attachment CDN link")
		}
	}
	for _, raw := range []string{
		"http://cdn.discordapp.com/attachments/100/200/file", "https://127.0.0.1/attachments/100/200/file",
		"https://cdn.discordapp.com.evil.invalid/attachments/100/200/file", "https://x@cdn.discordapp.com/attachments/100/200/file",
		"https://cdn.discordapp.com:443/attachments/100/200/file", "https://cdn.discordapp.com/assets/100/200/file",
		"https://cdn.discordapp.com/attachments/100/200/%2e%2E", "https://cdn.discordapp.com/attachments/100/200/x%2fy",
		"https://cdn.discordapp.com/attachments/100/200/file?hm=x#fragment", tbTestAttachmentURL + strings.Repeat("x", 2048),
	} {
		if tbDiscordAttachmentURL(raw) {
			t.Fatal("accepted an invalid attachment endpoint")
		}
	}
	filename := tbMailFilename(" ../資料\n\x00\\x:?.txt. ")
	if filename != "_資料___x__.txt" || tbMailFilename(filename) != filename || tbMailFilename(" .. ") != "attachment" {
		t.Fatal("unexpected filename sanitation")
	}
	filename = tbMailFilename(strings.Repeat("資", 100))
	if !utf8.ValidString(filename) || len(filename) > tbMaxMailFilenameBytes {
		t.Fatal("unsafe filename truncation")
	}

	file := func(size int) *dg.MessageAttachment {
		return &dg.MessageAttachment{Filename: "example.bin", URL: tbTestAttachmentURL, Size: size}
	}
	for _, tc := range []struct {
		name      string
		files     []*dg.MessageAttachment
		oversized bool
		err       error
	}{
		{"exact boundaries", []*dg.MessageAttachment{file(10 << 20), file(6 << 20)}, false, nil},
		{"oversize file", []*dg.MessageAttachment{file((10 << 20) + 1)}, true, nil},
		{"oversize batch", []*dg.MessageAttachment{file(9 << 20), file(8 << 20)}, true, nil},
		{"excess count", make([]*dg.MessageAttachment, 11), false, tbError("MailAttachmentLimit")},
		{"invalid despite oversize", []*dg.MessageAttachment{file(11 << 20), nil}, false, tbError("MailAttachmentUnavailable")},
		{"negative size", []*dg.MessageAttachment{file(-1)}, false, tbError("MailAttachmentUnavailable")},
	} {
		t.Run(tc.name, func(t *testing.T) {
			files, oversized, err := tbPlanDiscordAttachments(tc.files)
			if err != tc.err || oversized != tc.oversized || (err != nil && files != nil) {
				t.Fatal("unexpected forwarding policy", oversized, err)
			}
		})
	}
}

type tbAttachmentRoundTripper func(*http.Request) (*http.Response, error)

func (f tbAttachmentRoundTripper) RoundTrip(r *http.Request) (*http.Response, error) { return f(r) }

func TestToolboxDiscordAttachmentCopies(t *testing.T) {
	data := "\x00\xff\r\n"
	files := []tbDiscordAttachment{{filename: "example.bin", link: tbTestAttachmentURL, size: len(data)}}
	for _, tc := range []struct {
		name       string
		status     int
		length     int64
		body       string
		location   string
		encoding   string
		failSecond bool
	}{
		{name: "binary copy", status: 200, length: 4, body: data},
		{name: "streamed copy", status: 200, length: -1, body: data},
		{name: "download status", status: 403, length: 4, body: data},
		{name: "oversize content length", status: 200, length: 1 << 30},
		{name: "streamed overflow", status: 200, length: -1, body: data + "x"},
		{name: "truncated body", status: 200, length: 4, body: data[:3]},
		{name: "invalid encoding", status: 200, length: 4, encoding: "gzip", body: data},
		{name: "external redirect", status: 307, length: 4, location: "https://169.254.169.254/", body: data},
		{name: "same host redirect", status: 302, length: 4, location: tbTestAttachmentURL + "&other=1", body: data},
		{name: "partial batch failure", status: 200, length: 4, body: data, failSecond: true},
	} {
		t.Run(tc.name, func(t *testing.T) {
			sources := files
			if tc.failSecond {
				sources = append(sources, files[0])
			}
			requests := 0
			client := *tbDiscordAttachmentClient
			client.Transport = tbAttachmentRoundTripper(func(req *http.Request) (*http.Response, error) {
				requests++
				if req.Method != http.MethodGet || req.URL.String() != tbTestAttachmentURL || req.Header.Get("Accept-Encoding") != "identity" {
					t.Fatal("request differed from validated source")
				}
				if tc.failSecond && requests == 2 {
					return nil, errors.New("test transport failed")
				}
				header := make(http.Header)
				if tc.location != "" {
					header.Set("Location", tc.location)
				}
				if tc.encoding != "" {
					header.Set("Content-Encoding", tc.encoding)
				}
				return &http.Response{StatusCode: tc.status, Header: header, ContentLength: tc.length, Body: io.NopCloser(strings.NewReader(tc.body))}, nil
			})
			got, err := tbCopyDiscordAttachments(t.Context(), &client, sources)
			if requests != len(sources) {
				t.Fatal("unexpected extra attachment download")
			}
			if tc.name == "binary copy" || tc.name == "streamed copy" {
				if err != nil || len(got) != 1 || got[0].Filename != files[0].filename || string(got[0].Data) != data {
					t.Fatal("did not copy the exact bytes", err)
				}
			} else if err != tbError("MailAttachmentUnavailable") || got != nil {
				t.Fatal("unsafe or partial attachment copy", err)
			}
		})
	}
	t.Run("cancellation", func(t *testing.T) {
		ctx, cancel := context.WithCancel(t.Context())
		defer cancel()
		client := &http.Client{Transport: tbAttachmentRoundTripper(func(req *http.Request) (*http.Response, error) {
			cancel()
			return nil, req.Context().Err()
		})}
		if got, err := tbCopyDiscordAttachments(ctx, client, files); err != tbError("MailAttachmentUnavailable") || got != nil {
			t.Fatal("canceled request did not fail closed", err)
		}
	})
}

func TestToolboxIdleMailAttachmentSubmission(t *testing.T) {
	s := toolboxFixture(t)
	_, token := tbDeviceFor(t, s, "2", "B")
	if _, err := tbCall(s, "sync", token, tbRequest{Name: "B", IdleSeconds: 601}); err != nil {
		t.Fatal(err)
	}
	p := s.data.user("2")
	p.Idle = tbIdle{Enabled: true, Minutes: 10, Reply: "Back later"}
	p.Mailbox = tbMailbox{Enabled: true, Route: "dm", Email: "owner@liulian.dev"}
	var received tbEnvelope
	var sendErr error
	var sends int
	s.sendMail = func(_ context.Context, _ tbConfig, e tbEnvelope) error {
		received = e
		sends++
		return sendErr
	}
	lang := dg.EnglishUS
	file := tbMailAttachment{Filename: "example.bin", Data: []byte{0, 255, 13, 10}}
	load := func(context.Context) ([]tbMailAttachment, error) { return []tbMailAttachment{file}, nil }
	for route, to := range map[string]string{"email": p.Mailbox.Email, "dm": "relay@example.invalid"} {
		p.Mailbox.Route = route
		const body = "Discord 1\n\n"
		if _, err := s.submitMailboxMail(t.Context(), lang, "1", "2", body, false, load); err != nil {
			t.Fatal(err)
		}
		if received.Body != body || received.Route != route || received.To != to || len(received.Attachments) != 1 ||
			received.Attachments[0].Filename != file.Filename || !bytes.Equal(received.Attachments[0].Data, file.Data) {
			t.Fatal("SMTP did not receive file bytes for", route)
		}
		if r := s.data.Receipts[received.ID]; r == nil || r.Status != "MailAccepted" || r.ProofHash != tbHash(received.Proof) ||
			r.BodyHash != tbHash(received.Body) || r.AttachmentHash == "" || r.AttachmentHash != tbMailAttachmentHash(received.Attachments) {
			t.Fatal("receipt does not bind accepted envelope and actual content")
		}
	}

	text := strings.Repeat("😀", 4000)
	if _, err := s.submitIdleMail(t.Context(), lang, "1", "2", text, nil); err != nil || received.Body != "Discord 1\n\n"+text {
		t.Fatal("lost Nitro text", err)
	}
	if _, err := s.submitMail(t.Context(), lang, "1", "2", text); err != tbError("InvalidInput") {
		t.Fatal("slash message limit changed", err)
	}
	for _, invalid := range []string{"", text + "x"} {
		if _, err := s.submitIdleMail(t.Context(), lang, "1", "2", invalid, nil); err != tbError("InvalidInput") {
			t.Fatal("accepted invalid DM content", err)
		}
	}
	attachments := []*dg.MessageAttachment{
		{Filename: "big.bin", URL: tbTestAttachmentURL, Size: 10 << 20},
		{Filename: "second.bin", URL: tbTestAttachmentURL + "&v=2", Size: 7 << 20},
	}
	prefix := tbT(lang, "MailAttachmentLinks") + "\n"
	for _, result := range []error{nil, tbError("Uncertain"), tbError("MailUnavailable")} {
		sendErr = result
		msg, err := s.submitIdleMail(t.Context(), lang, "1", "2", "", attachments)
		if err != nil || strings.HasPrefix(msg, prefix) != (result != tbError("MailUnavailable")) {
			t.Fatal("incorrect link fallback receipt", err)
		}
		if len(received.Attachments) != 0 || received.Body != "Discord 1\n\n\n\n"+tbT(lang, "MailAttachmentLinksBody")+
			"\n\nbig.bin\n"+attachments[0].URL+"\n\nsecond.bin\n"+attachments[1].URL {
			t.Fatal("declared oversize did not forward all names and links")
		}
	}

	sendErr = nil
	longURL := tbTestAttachmentURL + strings.Repeat("x", tbMaxMailAttachmentURLBytes-len(tbTestAttachmentURL))
	maxLinks := make([]*dg.MessageAttachment, tbMaxMailAttachments)
	for i := range maxLinks {
		maxLinks[i] = &dg.MessageAttachment{Filename: strings.Repeat("資", 40), URL: longURL, Size: 2 << 20}
	}
	if _, err := s.submitIdleMail(t.Context(), lang, "1", "2", text, maxLinks); err != nil ||
		!strings.HasPrefix(received.Body, "Discord 1\n\n"+text+"\n\n") || strings.Count(received.Body, longURL) != tbMaxMailAttachments {
		t.Fatal("oversize fallback lost Nitro text or attachment links", err)
	}

	before := sends
	attachments[1].URL = "https://invalid.example/attachments/100/200/file"
	if _, err := s.submitIdleMail(t.Context(), lang, "1", "2", text, attachments); err != tbError("MailAttachmentUnavailable") {
		t.Fatal("did not reject invalid URL on oversize mail", err)
	}
	if _, err := s.submitMailboxMail(t.Context(), lang, "1", "2", text, false, func(context.Context) ([]tbMailAttachment, error) {
		return nil, tbError("MailAttachmentUnavailable")
	}); err != tbError("MailAttachmentUnavailable") {
		t.Fatal("download failure did not surface", err)
	}
	if _, err := s.submitMailboxMail(t.Context(), lang, "1", "2", text, false, func(ctx context.Context) ([]tbMailAttachment, error) {
		p.Mailbox.Email = "other@liulian.dev"
		return load(ctx)
	}); err != tbError("Denied") {
		t.Fatal("sent after mailbox changed in flight", err)
	}
	t.Run("canceled while waiting for download slot", func(t *testing.T) {
		for range cap(tbMailAttachmentSlots) {
			tbMailAttachmentSlots <- struct{}{}
		}
		defer func() {
			for range cap(tbMailAttachmentSlots) {
				<-tbMailAttachmentSlots
			}
		}()
		ctx, cancel := context.WithCancel(t.Context())
		cancel()
		_, err := s.submitMailboxMail(ctx, lang, "1", "2", text, false, func(context.Context) ([]tbMailAttachment, error) {
			t.Fatal("download began after cancellation")
			return nil, nil
		})
		if err != tbError("MailAttachmentUnavailable") {
			t.Fatal("canceled queue wait did not fail closed", err)
		}
	})
	if sends != before {
		t.Fatal("invalid or partial attachment was submitted")
	}
}
