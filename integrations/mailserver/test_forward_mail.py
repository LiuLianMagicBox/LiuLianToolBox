import email.policy
import json
import ssl
from email.message import EmailMessage
import unittest
from unittest.mock import MagicMock, patch

from forward_mail import MAX_RAW_EMAIL_BYTES, envelope, forward


class RelayTests(unittest.TestCase):
    receipt = "a" * 20
    proof = "b" * 48

    def dm(self, files=(), text="Discord 1\n\n留言"):
        m = EmailMessage(policy=email.policy.SMTP)
        m["X-ToolBox-ID"] = self.receipt
        m["X-ToolBox-Proof"] = self.proof
        m.set_content(text.encode(), maintype="text", subtype="plain", cte="base64")
        m.set_param("charset", "utf-8")
        for filename, data in files:
            m.add_attachment(data, maintype="application", subtype="octet-stream", filename=filename)
        return m.as_bytes()

    def test_relay_preserves_utf8_body(self):
        route, data = envelope(self.dm())
        self.assertEqual("received", route)
        self.assertEqual({"id": self.receipt, "proof": self.proof, "body": "Discord 1\n\n留言"}, data)
        self.assertIsNone(envelope(b"Subject: Unrelated mail\r\n\r\nHello"))

    def test_relay_copies_mime_files_in_order(self):
        files = [("二進位.bin", b"\x00\r\n\xff"), ("empty.bin", b"")]
        body = "Discord 1\n\n" + "字" * 4001 + "\nhttps://cdn.discordapp.com/attachments/1/2/file"
        route, data = envelope(self.dm(files, body))
        self.assertEqual("received", route)
        self.assertEqual(body, data["body"])
        self.assertEqual([
            {"filename": "二進位.bin", "data": "AA0K/w=="},
            {"filename": "empty.bin", "data": ""},
        ], data["attachments"])

    def test_relay_rejects_malformed_or_oversize_multipart(self):
        files = [("first.bin", b"first"), ("second.bin", b"second")]
        raw = self.dm(files)
        self.assertIsNone(envelope(raw.replace(b"Zmlyc3Q=", b"%%%")))
        self.assertIsNone(envelope(raw.replace(b'filename="first.bin"', b'filename=""')))
        for limit, value in [("MAX_RAW_EMAIL_BYTES", len(raw) - 1), ("MAX_BODY_BYTES", 1),
                             ("MAX_ATTACHMENTS", 1), ("MAX_ATTACHMENT_BYTES", 5),
                             ("MAX_ATTACHMENT_TOTAL_BYTES", 10), ("MAX_FILENAME_BYTES", 1)]:
            with self.subTest(limit=limit), patch(f"forward_mail.{limit}", value):
                self.assertIsNone(envelope(raw))

    def test_dsn_correlates_the_original_envelope(self):
        report = (
            'Content-Type: multipart/report; report-type=delivery-status; boundary="report"\r\n\r\n'
            '--report\r\nContent-Type: message/delivery-status\r\n\r\n'
            f'Original-Envelope-Id: {self.receipt}.{self.proof}\r\nReporting-MTA: dns; mx.example.invalid\r\n\r\n'
            'Final-Recipient: rfc822; user@example.invalid\r\nAction: failed\r\nStatus: 5.1.1\r\n\r\n--report--\r\n'
        ).encode()
        self.assertEqual(("status", {"id": self.receipt, "proof": self.proof, "result": "EmailFailed"}), envelope(report))
        self.assertIsNone(envelope(report.replace(self.proof.encode(), b"unknown")))

    @patch.dict("os.environ", {"TOOLBOX_URL": "https://toolbox.example.invalid", "TOOLBOX_IMAP_HOST": "imap.example.invalid",
                               "TOOLBOX_IMAP_USER": "test", "TOOLBOX_IMAP_PASSWORD": "test"})
    @patch("forward_mail.urllib.request.build_opener")
    @patch("forward_mail.imaplib.IMAP4_SSL")
    def test_imap_acknowledges_only_after_bot_confirmation(self, imap, opener):
        box = imap.return_value.__enter__.return_value
        box.select.return_value = ("OK", [])
        stored = []
        def uid(operation, *args):
            if operation == "search":
                self.assertEqual((None, "UNSEEN", "SMALLER", str(MAX_RAW_EMAIL_BYTES + 1)), args)
                return "OK", [b"7"]
            if operation == "fetch":
                self.assertIn("PEEK", args[-1])
                return "OK", [(b"header", self.dm([("file.bin", b"\x00\xff")]))]
            stored.append(args)
            return "OK", []
        box.uid.side_effect = uid
        http = opener.return_value
        response = MagicMock(status=200)
        response.read.return_value = b'{"code":"Saved"}'
        http.open.return_value.__enter__.return_value = response
        self.assertEqual(0, forward())
        request = http.open.call_args.args[0]
        self.assertEqual("https://toolbox.example.invalid/v1/mail/received", request.full_url)
        self.assertEqual(self.receipt, request.get_header("X-toolbox-id"))
        self.assertEqual(self.proof, request.get_header("X-toolbox-proof"))
        self.assertEqual([{"filename": "file.bin", "data": "AP8="}], json.loads(request.data)["attachments"])
        tls = imap.call_args.kwargs["ssl_context"]
        self.assertTrue(tls.check_hostname)
        self.assertEqual(ssl.CERT_REQUIRED, tls.verify_mode)
        self.assertEqual(1, len(stored))
        http.open.side_effect = OSError("connection lost")
        with patch("sys.stderr"):
            self.assertEqual(1, forward())
        self.assertEqual(1, len(stored))


if __name__ == "__main__":
    unittest.main()
