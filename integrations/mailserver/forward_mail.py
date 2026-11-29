#!/usr/bin/env python3
"""Run periodically for the dedicated ToolBox relay mailbox."""
import base64
import email
import email.policy
import imaplib
import json
import os
import re
import ssl
import sys
import urllib.parse
import urllib.request


MAX_RAW_EMAIL_BYTES = 24 << 20  # MIME base64 plus transfer line wrapping and headers.
MAX_BODY_BYTES = 40 << 10
MAX_ATTACHMENT_BYTES = 10 << 20
MAX_ATTACHMENT_TOTAL_BYTES = 16 << 20
MAX_ATTACHMENTS = 10
MAX_FILENAME_BYTES = 120


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def dm_content(msg):
    mixed = msg.get_content_type() == "multipart/mixed"
    parts = iter(msg.iter_parts()) if mixed else iter(())
    body = next(parts, None) if mixed else msg
    if msg.defects or body is None or body.get_content_type() != "text/plain":
        return None
    text = body.get_content()
    if body.defects or len(text.encode("utf-8")) > MAX_BODY_BYTES:
        return None
    result = {"body": text}
    if not mixed:
        return result
    files = []
    total = 0
    for part in parts:
        if (len(files) >= MAX_ATTACHMENTS or part.is_multipart()
                or part.get_content_disposition() != "attachment"
                or str(part["Content-Transfer-Encoding"]).strip().lower() != "base64"):
            return None
        filename = part.get_filename()
        if not filename or len(filename.encode("utf-8")) > MAX_FILENAME_BYTES:
            return None
        data = part.get_payload(decode=True)
        if data is None or part.defects or len(data) > MAX_ATTACHMENT_BYTES:
            return None
        total += len(data)
        if total > MAX_ATTACHMENT_TOTAL_BYTES:
            return None
        files.append({"filename": filename, "data": base64.b64encode(data).decode("ascii")})
    if not files:
        return None
    result["attachments"] = files
    return result


def envelope(raw):
    if len(raw) > MAX_RAW_EMAIL_BYTES:
        return None
    try:
        msg = email.message_from_bytes(raw, policy=email.policy.default)
    except (ValueError, RecursionError):
        return None
    if msg.get_content_type() == "multipart/report":
        part = next((p for p in msg.walk() if p.get_content_type() == "message/delivery-status"), None)
        if part is None:
            return None
        fields = part.get_payload()
        if not isinstance(fields, list) or len(fields) < 2:
            return None
        origin = str(fields[0].get("Original-Envelope-Id", ""))
        match = re.fullmatch(r"([a-f0-9]{20})\.([a-f0-9]{48})", origin)
        action = str(fields[1].get("Action", "")).strip().lower()
        status = {"delivered": "EmailDelivered", "failed": "EmailFailed", "delayed": "EmailDelayed"}.get(action)
        if match and status:
            return "status", {"id": match[1], "proof": match[2], "result": status}
        return None
    receipt = str(msg.get("X-ToolBox-ID", ""))
    proof = str(msg.get("X-ToolBox-Proof", ""))
    if not re.fullmatch("[a-f0-9]{20}", receipt) or not re.fullmatch("[a-f0-9]{48}", proof):
        return None
    try:
        content = dm_content(msg)
    except (LookupError, ValueError):
        return None
    if content is None:
        return None
    return "received", {"id": receipt, "proof": proof, **content}


def forward():
    endpoint = os.environ["TOOLBOX_URL"].rstrip("/") + "/v1/mail/"
    url = urllib.parse.urlparse(endpoint)
    if url.scheme != "https" or not url.hostname or url.username or url.password:
        raise ValueError("TOOLBOX_URL requires HTTPS")
    opener = urllib.request.build_opener(NoRedirect())
    failed = False
    with imaplib.IMAP4_SSL(os.environ["TOOLBOX_IMAP_HOST"], ssl_context=ssl.create_default_context(), timeout=15) as box:
        box.login(os.environ["TOOLBOX_IMAP_USER"], os.environ["TOOLBOX_IMAP_PASSWORD"])
        if box.select("INBOX")[0] != "OK":
            raise OSError("Cannot select INBOX")
        status, data = box.uid("search", None, "UNSEEN", "SMALLER", str(MAX_RAW_EMAIL_BYTES + 1))
        if status != "OK":
            raise OSError("Cannot search the relay mailbox")
        for uid in data[0].split():
            status, rows = box.uid("fetch", uid, "(BODY.PEEK[])")
            if status != "OK":
                failed = True
                continue
            raw = next((row[1] for row in rows if isinstance(row, tuple)), None)
            if not raw:
                continue
            item = envelope(raw)
            if not item:
                continue
            route, payload = item
            headers = {"Content-Type": "application/json"}
            if route == "received":
                headers.update({"X-ToolBox-ID": payload["id"], "X-ToolBox-Proof": payload["proof"]})
            request = urllib.request.Request(endpoint + route, json.dumps(payload, ensure_ascii=False).encode(), headers)
            try:
                with opener.open(request, timeout=25) as response:
                    if response.status != 200 or json.load(response).get("code") != "Saved":
                        failed = True
                        continue
            except (OSError, ValueError) as exc:
                # Do not expose the envelope, credentials or message in logs.
                print("Delivery requires attention", payload["id"], type(exc).__name__, file=sys.stderr)
                failed = True
                continue
            if box.uid("store", uid, "+FLAGS.SILENT", r"(\Seen)")[0] != "OK":
                failed = True
    return int(failed)


if __name__ == "__main__":
    sys.exit(forward())
