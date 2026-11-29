package bot

import (
	"context"
	"io"
	"net"
	"net/http"
	"net/url"
	"strings"
	"time"
	"unicode"
	"unicode/utf8"

	dg "github.com/bwmarrin/discordgo"
)

const (
	tbMaxMailAttachments          = 10
	tbMaxMailAttachmentBytes      = 10 << 20
	tbMaxMailAttachmentTotalBytes = 16 << 20
	tbMaxMailAttachmentURLBytes   = 2048
	tbMaxMailFilenameBytes        = 120
	tbMailAttachmentTimeout       = 45 * time.Second
)

// Limit aggregate live download memory across concurrent inbound DMs.
var tbMailAttachmentSlots = make(chan struct{}, 2)

var tbDiscordAttachmentClient = &http.Client{
	Transport: &http.Transport{
		DialContext:            (&net.Dialer{Timeout: 5 * time.Second}).DialContext,
		ForceAttemptHTTP2:      true,
		TLSHandshakeTimeout:    5 * time.Second,
		ResponseHeaderTimeout:  10 * time.Second,
		MaxResponseHeaderBytes: 64 << 10,
		IdleConnTimeout:        30 * time.Second,
		DisableCompression:     true,
	},
	CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
}

type tbMailAttachment struct {
	Filename string `json:"filename"`
	Data     []byte `json:"data"`
}

type tbDiscordAttachment struct {
	filename string
	link     string
	size     int
}

func tbMailFilename(raw string) string {
	var name strings.Builder
	for _, r := range raw {
		if r == utf8.RuneError || !unicode.IsPrint(r) || strings.ContainsRune(`/\<>:"|?*`, r) {
			r = '_'
		}
		if name.Len()+utf8.RuneLen(r) > tbMaxMailFilenameBytes {
			break
		}
		name.WriteRune(r)
	}
	if filename := strings.Trim(name.String(), " ."); filename != "" {
		return filename
	}
	return "attachment"
}

func tbDiscordAttachmentURL(raw string) bool {
	if len(raw) > tbMaxMailAttachmentURLBytes {
		return false
	}
	for i := range len(raw) {
		b := raw[i]
		if b <= ' ' || b >= 0x7f || strings.ContainsRune(`<>"\#`, rune(b)) {
			return false
		}
	}
	u, err := url.Parse(raw)
	if err != nil || u.Scheme != "https" || u.User != nil || (u.Host != "cdn.discordapp.com" && u.Host != "media.discordapp.net") {
		return false
	}
	path := strings.SplitN(u.EscapedPath(), "/", 5)
	if len(path) != 5 || path[1] != "attachments" || !tbDiscordAttachmentID(path[2]) || !tbDiscordAttachmentID(path[3]) {
		return false
	}
	name, err := url.PathUnescape(path[4])
	return err == nil && name != "" && name != "." && name != ".." && !strings.ContainsAny(name, "/\\\x00\r\n")
}

func tbDiscordAttachmentID(id string) bool {
	if id == "" || len(id) > 20 {
		return false
	}
	for i := range len(id) {
		if id[i] < '0' || id[i] > '9' {
			return false
		}
	}
	return true
}

func tbPlanDiscordAttachments(in []*dg.MessageAttachment) ([]tbDiscordAttachment, bool, error) {
	if len(in) > tbMaxMailAttachments {
		return nil, false, tbError("MailAttachmentLimit")
	}
	if len(in) == 0 {
		return nil, false, nil
	}
	files := make([]tbDiscordAttachment, 0, len(in))
	total := 0
	oversized := false
	for _, a := range in {
		if a == nil || a.Filename == "" || a.Size < 0 || !tbDiscordAttachmentURL(a.URL) {
			return nil, false, tbError("MailAttachmentUnavailable")
		}
		files = append(files, tbDiscordAttachment{filename: tbMailFilename(a.Filename), link: a.URL, size: a.Size})
		if a.Size > tbMaxMailAttachmentBytes || a.Size > tbMaxMailAttachmentTotalBytes-total {
			oversized = true
		} else {
			total += a.Size
		}
	}
	return files, oversized, nil
}

// Metadata was validated as an entire batch before this function is called.
// Read exactly Discord's advertised size (even when HTTP uses chunked framing).
// A mismatch is a failed copy, not a reason to silently fall back to links.
func tbCopyDiscordAttachments(ctx context.Context, client *http.Client, sources []tbDiscordAttachment) ([]tbMailAttachment, error) {
	files := make([]tbMailAttachment, 0, len(sources))
	for _, source := range sources {
		req, err := http.NewRequestWithContext(ctx, http.MethodGet, source.link, nil)
		if err != nil {
			return nil, tbError("MailAttachmentUnavailable")
		}
		req.Header.Set("Accept-Encoding", "identity")
		resp, err := client.Do(req)
		if err != nil {
			return nil, tbError("MailAttachmentUnavailable")
		}
		data, err := tbReadDiscordAttachment(resp, source.size)
		resp.Body.Close()
		if err != nil || ctx.Err() != nil {
			return nil, tbError("MailAttachmentUnavailable")
		}
		files = append(files, tbMailAttachment{Filename: source.filename, Data: data})
	}
	return files, nil
}

func tbReadDiscordAttachment(resp *http.Response, size int) ([]byte, error) {
	if resp.StatusCode != http.StatusOK || resp.Header.Get("Content-Encoding") != "" || (resp.ContentLength >= 0 && resp.ContentLength != int64(size)) {
		return nil, tbError("MailAttachmentUnavailable")
	}
	data := make([]byte, size)
	if _, err := io.ReadFull(resp.Body, data); err != nil {
		return nil, err
	}
	var extra [1]byte
	if _, err := io.ReadFull(resp.Body, extra[:]); err != io.EOF {
		return nil, tbError("MailAttachmentUnavailable")
	}
	return data, nil
}
