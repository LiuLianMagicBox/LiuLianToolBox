package bot

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"crypto/tls"
	"encoding/base64"
	"fmt"
	"math/big"
	"net"
	"net/mail"
	"net/smtp"
	"os"
	"strconv"
	"strings"
	"time"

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
	if m.Port == 0 {
		m.Port = 465
	}
	dial := tls.Dialer{NetDialer: &net.Dialer{Timeout: 5 * time.Second}, Config: &tls.Config{ServerName: m.Host, MinVersion: tls.VersionTLS12}}
	conn, err := dial.DialContext(ctx, "tcp", net.JoinHostPort(m.Host, strconv.Itoa(m.Port)))
	if err != nil {
		return tbError("MailUnavailable")
	}
	defer conn.Close()
	_ = conn.SetDeadline(time.Now().Add(12 * time.Second))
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
	subject := "LiuLianToolBox"
	if e.Route == "verify" {
		subject += " mailbox verification"
	}
	header := "From: " + m.From + "\r\nTo: " + e.To + "\r\nSubject: " + subject + "\r\nDate: " + time.Now().Format(time.RFC1123Z) + "\r\n"
	if e.Route == "dm" {
		header += "X-ToolBox-ID: " + e.ID + "\r\nX-ToolBox-Proof: " + e.Proof + "\r\n"
	}
	header += "MIME-Version: 1.0\r\nContent-Type: text/plain; charset=UTF-8\r\nContent-Transfer-Encoding: base64\r\n\r\n"
	encoded := base64.StdEncoding.EncodeToString([]byte(e.Body))
	var msg strings.Builder
	msg.WriteString(header)
	for len(encoded) > 0 {
		n := min(76, len(encoded))
		msg.WriteString(encoded[:n] + "\r\n")
		encoded = encoded[n:]
	}
	if _, err := fmt.Fprint(w, msg.String()); err != nil {
		return tbError("MailUnavailable")
	}
	if err := w.Close(); err != nil {
		return tbError("Uncertain")
	}
	return nil // SMTP accepted the queued message.
}

func (s *tbBridge) submitMail(ctx context.Context, lang dg.Locale, sender, owner, text string) (string, error) {
	if !tbText(text, 1000) {
		return "", tbError("InvalidInput")
	}
	cfg, err := tbSettings(s.configPath)
	if err != nil {
		return "", err
	}
	s.mu.Lock()
	p := s.data.Users[owner]
	to, err := p.mailboxDestination(cfg, owner)
	if err != nil {
		s.mu.Unlock()
		return "", err
	}
	if !s.isIdle(owner, p.Idle) {
		s.mu.Unlock()
		return "", tbError("Denied")
	}
	route := p.Mailbox.Route
	proof := tbRandom()
	id := tbRandom()[:20]
	body := "Discord " + sender + "\n\n" + text
	receipt := &tbReceipt{Owner: owner, Sender: sender, Route: route, Status: "Submitting",
		ProofHash: tbHash(proof), BodyHash: tbHash(body), At: s.now()}
	if route == "dm" {
		receipt.MailboxHash = tbHash(p.Mailbox.Email)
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
	if err = s.sendMail(ctx, cfg, tbEnvelope{route, to, id, proof, body}); err != nil {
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
	return tbT(lang, "ReceiptIssued", tbT(lang, result), id), nil
}

func (s *tbBridge) mailReceived(ctx context.Context, in tbRequest) error {
	// The relay can only complete the specific envelope it received via SMTP.
	s.mailMu.Lock()
	defer s.mailMu.Unlock()
	s.mu.Lock()
	r := s.data.Receipts[in.ID]
	if r == nil || r.Route != "dm" || in.Proof == "" || r.ProofHash != tbHash(in.Proof) || r.BodyHash != tbHash(in.Body) {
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
	if err = s.deliverDM(delivery, owner, in.Body, in.ID); err != nil {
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
