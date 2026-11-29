package bot

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"crypto/tls"
	"encoding/base64"
	"fmt"
	"io"
	"math/big"
	"mime"
	"mime/multipart"
	"net"
	"net/mail"
	"net/smtp"
	"net/textproto"
	"os"
	"strconv"
	"strings"
	"time"
	"unicode/utf8"

	dg "github.com/bwmarrin/discordgo"
)

func tbAddress(addr string) bool {
	a, err := mail.ParseAddress(addr)
	return err == nil && a.Address == addr && !strings.ContainsAny(addr, "\r\n")
}

const (
	tbMailboxDomain       = "liulian.dev"
	tbMailboxCodeTTL      = 10 * time.Minute
	tbMailboxSendCooldown = time.Minute
	tbMailboxCodeAttempts = 5
)

// Accept bare ASCII dot-atom addresses only. The domain is case-insensitive,
// but SMTP may distinguish local parts that differ in case.
func tbMailboxAddress(raw string) string {
	if strings.ContainsAny(raw, "\r\n") {
		return ""
	}
	addr := strings.TrimSpace(raw)
	local, domain, ok := strings.Cut(addr, "@")
	if !ok || len(local) == 0 || len(local) > 64 || len(domain) != len(tbMailboxDomain) || !strings.EqualFold(domain, tbMailboxDomain) {
		return ""
	}
	if local[0] == '.' || local[len(local)-1] == '.' || strings.Contains(local, "..") {
		return ""
	}
	for i := range len(local) {
		c := local[i]
		if !(c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c >= '0' && c <= '9' || strings.IndexByte("!#$%&'*+-/=?^_`{|}~.", c) >= 0) {
			return ""
		}
	}
	if domain == tbMailboxDomain {
		return addr
	}
	return local + "@" + tbMailboxDomain
}

func (m tbMailbox) verified() bool {
	return m.Email != "" && tbMailboxAddress(m.Email) == m.Email
}

func (m tbMailbox) destination(c tbConfig) (string, error) {
	switch m.Route {
	case "email":
		return m.Email, nil
	case "dm":
		if tbAddress(c.SMTP.RelayInbox) {
			return c.SMTP.RelayInbox, nil
		}
	}
	return "", tbError("MailUnavailable")
}

func (p *tbUser) mailboxDestination(c tbConfig, owner string) (string, error) {
	grant := c.Users[owner]
	if p == nil || !grant.Idle || !grant.Mailbox || !p.Mailbox.Enabled || !p.Mailbox.verified() {
		return "", tbError("Denied")
	}
	return p.Mailbox.destination(c)
}

type tbMailboxChallenge struct {
	Email           string
	Hash            [sha256.Size]byte
	Until, NextSend time.Time
	Attempts        int
	Sending         bool
}

func (c *tbMailboxChallenge) clear() {
	c.Email = ""
	c.Hash = [sha256.Size]byte{}
}

func (s *tbBridge) verifyMailbox(ctx context.Context, owner, raw string) error {
	cfg, err := tbSettings(s.configPath)
	if err != nil {
		return err
	}
	if !cfg.Users[owner].Mailbox {
		return tbError("Denied")
	}
	email := tbMailboxAddress(raw)
	if email == "" {
		return tbError("MailAddressInvalid")
	}
	s.mu.Lock()
	now := s.now()
	if c := s.mailCodes[owner]; c != nil && (c.Sending || now.Before(c.NextSend)) {
		s.mu.Unlock()
		return tbError("MailVerificationWait")
	}
	c := &tbMailboxChallenge{Email: email, NextSend: now.Add(tbMailboxSendCooldown), Sending: true}
	s.mailCodes[owner] = c
	s.mu.Unlock()

	n, err := rand.Int(rand.Reader, big.NewInt(1000000))
	var code string
	if err == nil {
		code = fmt.Sprintf("%06d", n.Int64())
		body := code + "\n\nEnter this code in LiuLianToolBox within 10 minutes. If you did not request it, ignore this email."
		err = s.sendMail(ctx, cfg, tbEnvelope{Route: "verify", To: email, Body: body})
	}

	s.mu.Lock()
	defer s.mu.Unlock()
	c.Sending = false
	if err != nil {
		c.clear()
		return tbError("MailUnavailable")
	}
	if c.Email == "" { // Unlinked while SMTP was in flight.
		return tbError("MailVerificationRequired")
	}
	c.Hash = sha256.Sum256([]byte(code))
	c.Until = s.now().Add(tbMailboxCodeTTL)
	return nil
}

// setMailbox is called with mu held. A code is consumed only after persistence.
func (s *tbBridge) setMailbox(cfg tbConfig, owner string, in tbRequest) error {
	if !cfg.Users[owner].Mailbox {
		return tbError("Denied")
	}
	if in.Route != "dm" && in.Route != "email" {
		return tbError("InvalidInput")
	}
	var email string
	if strings.TrimSpace(in.Email) != "" || strings.ContainsAny(in.Email, "\r\n") {
		email = tbMailboxAddress(in.Email)
		if email == "" {
			return tbError("MailAddressInvalid")
		}
	}
	if in.Enabled && email == "" {
		return tbError("MailVerificationRequired")
	}
	c := s.mailCodes[owner]
	p := s.data.Users[owner]
	newEmail := email != "" && (p == nil || p.Mailbox.Email != email)
	if newEmail {
		if c == nil || c.Email != email || c.Sending || !s.now().Before(c.Until) {
			return tbError("MailVerificationRequired")
		}
		hash := sha256.Sum256([]byte(strings.TrimSpace(in.Code)))
		if subtle.ConstantTimeCompare(c.Hash[:], hash[:]) != 1 {
			c.Attempts++
			if c.Attempts >= tbMailboxCodeAttempts {
				c.clear()
			}
			return tbError("MailVerificationRequired")
		}
	}
	m := tbMailbox{Enabled: in.Enabled, Route: in.Route, Email: email}
	if in.Enabled {
		if _, err := m.destination(cfg); err != nil {
			return err
		}
	}
	if err := s.change(func() { s.data.user(owner).Mailbox = m }); err != nil {
		return err
	}
	if c != nil && (newEmail || email == "") {
		c.clear()
	}
	return nil
}

type tbEnvelope struct {
	Route, To, ID, Proof, Body string
	Attachments                []tbMailAttachment
}

// net/smtp exposes its text protocol connection for extensions such as RFC 3461.
func tbSMTPCommand(client *smtp.Client, command string, args ...any) error {
	id, err := client.Text.Cmd(command, args...)
	if err != nil {
		return err
	}
	client.Text.StartResponse(id)
	defer client.Text.EndResponse(id)
	_, _, err = client.Text.ReadResponse(250)
	return err
}

func tbSMTP(ctx context.Context, c tbConfig, e tbEnvelope) error {
	m := c.SMTP
	password := os.Getenv("LIULIAN_TOOLBOX_SMTP_PASSWORD")
	if !tbAddress(m.From) || !tbAddress(e.To) || m.Host == "" || m.Username == "" || password == "" {
		return tbError("MailUnavailable")
	}
	if strings.ContainsAny(e.ID, "\r\n") || strings.ContainsAny(e.Proof, "\r\n") {
		return tbError("MailUnavailable")
	}
	if m.Port == 0 {
		m.Port = 465
	}
	dial := tls.Dialer{NetDialer: &net.Dialer{Timeout: 5 * time.Second}, Config: &tls.Config{ServerName: m.Host, MinVersion: tls.VersionTLS12}}
	conn, err := dial.DialContext(ctx, "tcp", net.JoinHostPort(m.Host, strconv.Itoa(m.Port)))
	if err != nil {
		return tbError("MailUnavailable")
	}
	defer conn.Close()
	deadline := time.Now().Add(12 * time.Second)
	if d, ok := ctx.Deadline(); ok && d.Before(deadline) {
		deadline = d
	}
	if conn.SetDeadline(deadline) != nil {
		return tbError("MailUnavailable")
	}
	stop := context.AfterFunc(ctx, func() { conn.Close() })
	defer stop()
	client, err := smtp.NewClient(conn, m.Host)
	if err != nil {
		return tbError("MailUnavailable")
	}
	defer client.Close()
	if client.Auth(smtp.PlainAuth("", m.Username, password, m.Host)) != nil {
		return tbError("MailUnavailable")
	}
	if dsn, _ := client.Extension("DSN"); dsn && e.Route == "email" {
		err = tbSMTPCommand(client, "MAIL FROM:<%s> RET=HDRS ENVID=%s.%s", m.From, e.ID, e.Proof)
		if err == nil {
			err = tbSMTPCommand(client, "RCPT TO:<%s> NOTIFY=SUCCESS,FAILURE,DELAY", e.To)
		}
	} else {
		err = client.Mail(m.From)
		if err == nil {
			err = client.Rcpt(e.To)
		}
	}
	if err != nil {
		return tbError("MailUnavailable")
	}
	w, err := client.Data()
	if err != nil {
		return tbError("MailUnavailable")
	}
	if tbSMTPWriteData(w, m.From, e) != nil || ctx.Err() != nil {
		// Do not close the DATA writer: closing would submit a partial message.
		return tbError("MailUnavailable")
	}
	if err := w.Close(); err != nil {
		return tbError("Uncertain")
	}
	return nil // SMTP accepted the queued message.
}

func tbSMTPWriteData(w io.Writer, from string, e tbEnvelope) error {
	subject := "LiuLianToolBox"
	if e.Route == "verify" {
		subject += " mailbox verification"
	}
	header := "From: " + from + "\r\nTo: " + e.To + "\r\nSubject: " + subject + "\r\nDate: " + time.Now().Format(time.RFC1123Z) + "\r\n"
	if e.Route == "dm" {
		header += "X-ToolBox-ID: " + e.ID + "\r\nX-ToolBox-Proof: " + e.Proof + "\r\n"
	}
	header += "MIME-Version: 1.0\r\n"
	if len(e.Attachments) == 0 {
		if _, err := io.WriteString(w, header+"Content-Type: text/plain; charset=UTF-8\r\nContent-Transfer-Encoding: base64\r\n\r\n"); err != nil {
			return err
		}
		return tbMailBase64(w, []byte(e.Body))
	}

	mw := multipart.NewWriter(w)
	if _, err := io.WriteString(w, header+"Content-Type: multipart/mixed; boundary="+mw.Boundary()+"\r\n\r\n"); err != nil {
		return err
	}
	text, err := mw.CreatePart(textproto.MIMEHeader{
		"Content-Type":              {"text/plain; charset=UTF-8"},
		"Content-Transfer-Encoding": {"base64"},
	})
	if err != nil {
		return err
	}
	if err := tbMailBase64(text, []byte(e.Body)); err != nil {
		return err
	}
	for _, attachment := range e.Attachments {
		part, err := mw.CreatePart(textproto.MIMEHeader{
			"Content-Type":              {"application/octet-stream"},
			"Content-Transfer-Encoding": {"base64"},
			"Content-Disposition": {mime.FormatMediaType("attachment", map[string]string{
				"filename": attachment.Filename,
			})},
		})
		if err != nil {
			return err
		}
		if err := tbMailBase64(part, attachment.Data); err != nil {
			return err
		}
	}
	return mw.Close()
}

// Encode directly to the SMTP writer, wrapping at the MIME limit of 76 columns.
func tbMailBase64(w io.Writer, data []byte) error {
	var line [78]byte
	for len(data) != 0 {
		n := min(57, len(data))
		width := base64.StdEncoding.EncodedLen(n)
		base64.StdEncoding.Encode(line[:width], data[:n])
		line[width], line[width+1] = '\r', '\n'
		if _, err := w.Write(line[:width+2]); err != nil {
			return err
		}
		data = data[n:]
	}
	return nil
}

func (s *tbBridge) submitMail(ctx context.Context, lang dg.Locale, sender, owner, text string) (string, error) {
	if !tbText(text, 1000) {
		return "", tbError("InvalidInput")
	}
	return s.submitMailboxMail(ctx, lang, sender, owner, "Discord "+sender+"\n\n"+text, false, nil)
}

func (s *tbBridge) submitIdleMail(ctx context.Context, lang dg.Locale, sender, owner, text string, in []*dg.MessageAttachment) (string, error) {
	ctx, cancel := context.WithTimeout(ctx, tbMailAttachmentTimeout)
	defer cancel()
	if !utf8.ValidString(text) || utf8.RuneCountInString(text) > 4000 || (text == "" && len(in) == 0) {
		return "", tbError("InvalidInput")
	}
	sources, links, err := tbPlanDiscordAttachments(in)
	if err != nil {
		return "", err
	}
	body := "Discord " + sender + "\n\n" + text
	if links {
		var msg strings.Builder
		msg.WriteString(body)
		msg.WriteString("\n\n")
		msg.WriteString(tbT(lang, "MailAttachmentLinksBody"))
		for _, file := range sources {
			msg.WriteString("\n\n")
			msg.WriteString(file.filename)
			msg.WriteByte('\n')
			msg.WriteString(file.link)
		}
		body = msg.String()
	}
	if len(body) > tbMaxMailBodyBytes {
		return "", tbError("InvalidInput")
	}
	var load func(context.Context) ([]tbMailAttachment, error)
	if len(sources) != 0 && !links {
		load = func(ctx context.Context) ([]tbMailAttachment, error) {
			return tbCopyDiscordAttachments(ctx, tbDiscordAttachmentClient, sources)
		}
	}
	return s.submitMailboxMail(ctx, lang, sender, owner, body, links, load)
}

type tbMailTarget struct {
	mailbox tbMailbox
	to      string
}

// idleMailTarget is called with mu held.
func (s *tbBridge) idleMailTarget(cfg tbConfig, owner string) (tbMailTarget, error) {
	p := s.data.Users[owner]
	to, err := p.mailboxDestination(cfg, owner)
	if err != nil {
		return tbMailTarget{}, err
	}
	if !s.isIdle(owner, p.Idle) {
		return tbMailTarget{}, tbError("Denied")
	}
	return tbMailTarget{mailbox: p.Mailbox, to: to}, nil
}

func (s *tbBridge) submitMailboxMail(ctx context.Context, lang dg.Locale, sender, owner, body string, links bool, load func(context.Context) ([]tbMailAttachment, error)) (string, error) {
	cfg, err := tbSettings(s.configPath)
	if err != nil {
		return "", err
	}
	var attachments []tbMailAttachment
	var expected tbMailTarget
	if load != nil {
		s.mu.Lock()
		expected, err = s.idleMailTarget(cfg, owner)
		s.mu.Unlock()
		if err != nil {
			return "", err
		}
		select {
		case tbMailAttachmentSlots <- struct{}{}:
			defer func() { <-tbMailAttachmentSlots }()
		case <-ctx.Done():
			return "", tbError("MailAttachmentUnavailable")
		}
		if ctx.Err() != nil {
			return "", tbError("MailAttachmentUnavailable")
		}
		cfg, err = tbSettings(s.configPath)
		if err != nil {
			return "", err
		}
		s.mu.Lock()
		current, err := s.idleMailTarget(cfg, owner)
		s.mu.Unlock()
		if err != nil {
			return "", err
		}
		if current != expected {
			return "", tbError("Denied")
		}
		attachments, err = load(ctx)
		if err != nil {
			return "", err
		}
		if ctx.Err() != nil {
			return "", tbError("MailAttachmentUnavailable")
		}
		cfg, err = tbSettings(s.configPath)
		if err != nil {
			return "", err
		}
		return s.queueMailboxMail(ctx, cfg, lang, sender, owner, body, links, attachments, &expected)
	}
	return s.queueMailboxMail(ctx, cfg, lang, sender, owner, body, links, nil, nil)
}

func (s *tbBridge) queueMailboxMail(ctx context.Context, cfg tbConfig, lang dg.Locale, sender, owner, body string, links bool, attachments []tbMailAttachment, expected *tbMailTarget) (string, error) {
	attachmentHash := tbMailAttachmentHash(attachments)
	s.mu.Lock()
	target, err := s.idleMailTarget(cfg, owner)
	if err != nil {
		s.mu.Unlock()
		return "", err
	}
	if expected != nil && target != *expected {
		s.mu.Unlock()
		return "", tbError("Denied")
	}
	route := target.mailbox.Route
	proof := tbRandom()
	id := tbRandom()[:20]
	receipt := &tbReceipt{Owner: owner, Sender: sender, Route: route, Status: "Submitting",
		ProofHash: tbHash(proof), BodyHash: tbHash(body), AttachmentHash: attachmentHash, At: s.now()}
	if route == "dm" {
		receipt.MailboxHash = tbHash(target.mailbox.Email)
	}
	err = s.change(func() {
		for key, r := range s.data.Receipts {
			if r.At.Before(s.now().AddDate(0, 0, -30)) {
				delete(s.data.Receipts, key)
			}
		}
		s.data.Receipts[id] = receipt
	})
	s.mu.Unlock()
	if err != nil {
		return "", err
	}
	result := "MailAccepted"
	if err = s.sendMail(ctx, cfg, tbEnvelope{Route: route, To: target.to, ID: id, Proof: proof, Body: body, Attachments: attachments}); err != nil {
		result = "MailUnavailable"
		if err == tbError("Uncertain") {
			result = "Uncertain"
		}
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	rec := s.data.Receipts[id]
	if rec.Status == "Submitting" {
		if e := s.change(func() { rec.Status = result }); e != nil {
			return "", e
		}
	} else {
		result = rec.Status
	}
	msg := tbT(lang, "ReceiptIssued", tbT(lang, result), id)
	if links {
		switch result {
		case "MailAccepted", "DmDelivered", "EmailDelivered", "EmailFailed", "EmailDelayed", "DeliveryReview", "Uncertain":
			msg = tbT(lang, "MailAttachmentLinks") + "\n" + msg
		}
	}
	return msg, nil
}

func (s *tbBridge) mailReceived(ctx context.Context, in tbRequest) error {
	// The relay can only complete the specific envelope it received via SMTP.
	if len(in.Body) > tbMaxMailBodyBytes || !tbValidMailAttachments(in.Attachments) {
		return tbError("InvalidInput")
	}
	bodyHash, attachmentHash := tbHash(in.Body), tbMailAttachmentHash(in.Attachments)
	s.mailMu.Lock()
	defer s.mailMu.Unlock()
	s.mu.Lock()
	r := s.data.Receipts[in.ID]
	if !tbMailRelayProof(r, in.Proof) || r.BodyHash != bodyHash || r.AttachmentHash != attachmentHash {
		s.mu.Unlock()
		return tbError("Denied")
	}
	if r.Status == "DmDelivered" {
		s.mu.Unlock()
		return nil
	}
	if r.Status == "DeliveryReview" {
		s.mu.Unlock()
		return tbError("Uncertain")
	}
	c, err := tbSettings(s.configPath)
	if err != nil {
		s.mu.Unlock()
		return err
	}
	p := s.data.Users[r.Owner]
	if _, err := p.mailboxDestination(c, r.Owner); err != nil || p.Mailbox.Route != "dm" || r.MailboxHash != tbHash(p.Mailbox.Email) {
		err := s.change(func() { r.Status = "Denied" })
		s.mu.Unlock()
		if err != nil {
			return err
		}
		return tbError("Denied")
	}
	if r.Status == "Denied" {
		s.mu.Unlock()
		return tbError("Denied")
	}
	owner := r.Owner
	// A crash between Discord accepting a DM and persisting its receipt needs review.
	err = s.change(func() { r.Status = "DeliveryReview" })
	s.mu.Unlock()
	if err != nil {
		return err
	}
	delivery, cancel := context.WithTimeout(ctx, 10*time.Second)
	defer cancel()
	if err = s.deliverMailDM(delivery, owner, in); err != nil {
		return tbError("Uncertain")
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.change(func() { s.data.Receipts[in.ID].Status = "DmDelivered" })
}

// Delivery reports arrive in the envelope sender's inbox. Bind them to the
// original SMTP transaction before accepting a terminal or delayed status.
func (s *tbBridge) mailStatus(in tbRequest) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	r := s.data.Receipts[in.ID]
	if r == nil || r.Route != "email" || in.Proof == "" || r.ProofHash != tbHash(in.Proof) {
		return tbError("Denied")
	}
	switch in.Result {
	case "EmailDelivered", "EmailFailed", "EmailDelayed":
	default:
		return tbError("InvalidInput")
	}
	if r.Status == "EmailDelivered" || r.Status == "EmailFailed" || r.Status == in.Result {
		return nil
	}
	return s.change(func() { r.Status = in.Result })
}
