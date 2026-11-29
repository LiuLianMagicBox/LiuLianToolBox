package bot

import (
	"bufio"
	"bytes"
	"crypto/tls"
	"encoding/base64"
	"encoding/pem"
	"io"
	"mime"
	"mime/multipart"
	"net"
	"net/http/httptest"
	"net/mail"
	"net/textproto"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"testing"
)

// Exercise the production TLS validation and SMTP client against a disposable,
// authenticated MailServer fixture. The child trusts only the fixture's test CA
// in addition to its operating system's certificates.
func TestToolboxSMTPSession(t *testing.T) {
	attachments := []tbMailAttachment{
		{Filename: tbMailFilename("../報告\r\nX-Bad: value?.bin"), Data: bytes.Repeat([]byte{0, '\r', '\n', 0xff}, 30)},
		{Filename: "empty.txt", Data: []byte{}},
	}
	envelopes := []tbEnvelope{
		{Route: "email", To: "owner@example.invalid", ID: strings.Repeat("a", 20), Proof: strings.Repeat("b", 48), Body: "Discord 1\n\n留言", Attachments: attachments},
		{Route: "dm", To: "owner@example.invalid", ID: strings.Repeat("a", 20), Proof: strings.Repeat("b", 48), Body: "Discord 1\n\n留言", Attachments: attachments},
		{Route: "verify", To: "owner@liulian.dev", Body: "123456\n\nVerify your LiuLianToolBox mailbox."},
	}
	if port := os.Getenv("TOOLBOX_TEST_SMTP_PORT"); port != "" {
		var cfg tbConfig
		cfg.SMTP.Host = "127.0.0.1"
		cfg.SMTP.Port, _ = strconv.Atoi(port)
		cfg.SMTP.From = "relay@example.invalid"
		cfg.SMTP.Username = cfg.SMTP.From
		for _, envelope := range envelopes {
			if err := tbSMTP(t.Context(), cfg, envelope); err != nil {
				t.Fatal(err)
			}
		}
		return
	}
	template := httptest.NewTLSServer(nil)
	cert := template.TLS.Certificates[0]
	template.Close()
	ca := filepath.Join(t.TempDir(), "fixture.pem")
	if err := os.WriteFile(ca, pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: cert.Certificate[0]}), 0600); err != nil {
		t.Fatal(err)
	}
	listener, err := tls.Listen("tcp", "127.0.0.1:0", &tls.Config{Certificates: []tls.Certificate{cert}, MinVersion: tls.VersionTLS12})
	if err != nil {
		t.Fatal(err)
	}
	defer listener.Close()
	port := listener.Addr().(*net.TCPAddr).Port
	cmd := exec.CommandContext(t.Context(), os.Args[0], "-test.run=^TestToolboxSMTPSession$")
	cmd.Env = append(os.Environ(), "TOOLBOX_TEST_SMTP_PORT="+strconv.Itoa(port), "SSL_CERT_FILE="+ca, "LIULIAN_TOOLBOX_SMTP_PASSWORD=fixture")
	if err := cmd.Start(); err != nil {
		t.Fatal(err)
	}
	defer func() { _ = cmd.Process.Kill() }()
	for _, envelope := range envelopes {
		route := envelope.Route
		conn, err := listener.Accept()
		if err != nil {
			t.Fatal(err)
		}
		peer := textproto.NewConn(conn)
		expect := func(prefix string) string {
			t.Helper()
			v, err := peer.ReadLine()
			if err != nil || !strings.HasPrefix(v, prefix) {
				t.Fatalf("unexpected SMTP command for %s", prefix)
			}
			return v
		}
		answer := func(line string) {
			t.Helper()
			if err := peer.PrintfLine("%s", line); err != nil {
				t.Fatal(err)
			}
		}
		answer("220 fixture")
		expect("EHLO ")
		answer("250-fixture")
		answer("250-DSN")
		answer("250 AUTH PLAIN")
		expect("AUTH PLAIN ")
		answer("235 authenticated")
		from := expect("MAIL FROM:<relay@example.invalid>")
		answer("250 accepted")
		to := expect("RCPT TO:<" + envelope.To + ">")
		answer("250 accepted")
		if (route == "email") != strings.Contains(from, "ENVID=") || (route == "email") != strings.Contains(to, "NOTIFY=SUCCESS,FAILURE,DELAY") {
			t.Fatal("DSN negotiation", from, to)
		}
		if route == "verify" && (from != "MAIL FROM:<relay@example.invalid>" || to != "RCPT TO:<"+envelope.To+">") {
			t.Fatal("verification used delivery report envelope parameters", from, to)
		}
		expect("DATA")
		answer("354 enter message")
		msg, err := mail.ReadMessage(bufio.NewReader(peer.DotReader()))
		if err != nil {
			t.Fatal(err)
		}
		decode := func(r io.Reader) []byte {
			t.Helper()
			b, err := io.ReadAll(base64.NewDecoder(base64.StdEncoding, r))
			if err != nil {
				t.Fatal("invalid SMTP base64", err)
			}
			return b
		}
		if len(envelope.Attachments) == 0 {
			if string(decode(msg.Body)) != envelope.Body {
				t.Fatal("changed plain SMTP payload")
			}
		} else {
			kind, params, err := mime.ParseMediaType(msg.Header.Get("Content-Type"))
			if err != nil || kind != "multipart/mixed" {
				t.Fatal("expected multipart attachment message")
			}
			pieces := multipart.NewReader(msg.Body, params["boundary"])
			text, err := pieces.NextRawPart()
			if err != nil || text.Header.Get("Content-Type") != "text/plain; charset=UTF-8" ||
				text.Header.Get("Content-Transfer-Encoding") != "base64" || string(decode(text)) != envelope.Body {
				t.Fatal("changed multipart text")
			}
			for _, expected := range envelope.Attachments {
				part, err := pieces.NextRawPart()
				if err != nil || part.FileName() != expected.Filename || part.Header.Get("X-Bad") != "" ||
					part.Header.Get("Content-Transfer-Encoding") != "base64" || !bytes.Equal(decode(part), expected.Data) {
					t.Fatal("changed MIME attachment or unsafe filename")
				}
			}
			if _, err := pieces.NextRawPart(); err != io.EOF {
				t.Fatal("missing MIME close or unexpected extra part", err)
			}
			// Drain SMTP DATA's terminator, including any multipart epilogue.
			if _, err := io.Copy(io.Discard, msg.Body); err != nil {
				t.Fatal(err)
			}
		}
		if (route == "dm") != (msg.Header.Get("X-ToolBox-Proof") != "") {
			t.Fatal("wrong relay proof")
		}
		if route == "verify" && (msg.Header.Get("Subject") != "LiuLianToolBox mailbox verification" || msg.Header.Get("X-ToolBox-ID") != "") {
			t.Fatal("wrong verification headers")
		}
		answer("250 queued")
		peer.Close()
	}
	if err := cmd.Wait(); err != nil {
		t.Fatal(err)
	}
}
