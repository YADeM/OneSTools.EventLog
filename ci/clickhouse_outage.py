"""Drop real INSERTs or their replies on a private link to the test ClickHouse."""
from contextlib import contextmanager, ExitStack
import gzip
import http.client
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
import tempfile
import threading
import time
from urllib.parse import parse_qs, urlsplit

from clickhouse import ClickHouse, Journal, exporter


class LinkHandler(BaseHTTPRequestHandler):
    # One request per connection. Returning without a response closes the socket.
    timeout = 10

    def log_message(self, *args):
        pass  # Never log connection parameters.

    def body(self):
        if self.headers.get("Transfer-Encoding") != "chunked":
            return self.rfile.read(int(self.headers["Content-Length"]))
        data = bytearray()
        while True:
            size = int(self.rfile.readline(), 16)
            data.extend(self.rfile.read(size))
            if self.rfile.read(2) != b"\r\n":
                raise ValueError("Invalid chunk terminator")
            if size == 0:
                return bytes(data)

    def do_POST(self):
        data = self.body()
        database = parse_qs(urlsplit(self.path).query).get("database", [""])[0]
        link = self.server
        if link.intercept and (database in link.dropped or link.dropped == link.targets):
            link.refused += 1
            return
        # ClickHouse.Client sends the SQL and binary batch together, often with gzip and a BOM.
        payload = gzip.decompress(data) if data.startswith(b"\x1f\x8b") else data
        insert = payload.removeprefix(b"\xef\xbb\xbf").lstrip().upper().startswith(b"INSERT INTO ")
        intercept = link.intercept if insert and database in link.targets else None
        if intercept and intercept(database, "before-send"):
            return

        conn = http.client.HTTPConnection("127.0.0.1", link.upstream, timeout=10)
        try:
            headers = {k: v for k, v in self.headers.items()
                       if k.lower() not in ("connection", "host", "content-length", "transfer-encoding")}
            conn.request("POST", self.path, data, headers)
            reply = conn.getresponse()
            result = reply.read()
            if intercept and reply.status == 200 and intercept(database, "lost-reply"):
                return
            self.send_response(reply.status)
            # The proxy serves one request per socket. Do not let the client pool a closing socket.
            self.send_header("Connection", "close")
            for key, value in reply.getheaders():
                if key.lower() in ("content-type", "content-encoding"):
                    self.send_header(key, value)
            self.send_header("Content-Length", str(len(result)))
            self.end_headers()
            self.wfile.write(result)
        finally:
            conn.close()


@contextmanager
def test_link(db, journals, *, server_type=HTTPServer):
    # Only the exporters go through this port. Verification queries always go directly to db.
    with server_type(("127.0.0.1", 0), LinkHandler) as link:
        link.upstream = db.port
        link.targets = {journal.database for journal in journals}
        link.intercept = None
        link.dropped = set()
        link.refused = 0
        thread = threading.Thread(target=link.serve_forever)
        thread.start()
        try:
            yield link
        finally:
            link.shutdown()
            thread.join()


def wait_state(streams, prefix, confirmed):
    deadline = time.monotonic() + 40
    pending = dict(streams)
    while pending and time.monotonic() < deadline:
        for journal, (process, health) in list(pending.items()):
            state = journal.status(process, health)
            if not state or not state["State"].startswith(prefix):
                continue
            number = state["Id"]
            if prefix == "writing":
                if number <= confirmed[journal]:
                    continue
            elif number != confirmed[journal]:
                raise RuntimeError(f"Unconfirmed batch advanced the checkpoint: {state}")
            if (state["FileName"], state["Offset"]) != journal.expected[number - 1][1:3]:
                raise RuntimeError(f"Wrong source position: {state}")
            print(f"{journal.database} PID={process.pid} {state['State']} confirmed={number}")
            del pending[journal]
        if pending:
            time.sleep(0.1)
    if pending:
        raise TimeoutError(f"Missing {prefix} for {[j.database for j in pending]}")


def interrupt(db, link, streams, fault, segment):
    def drop(database, stage):
        if fault != stage:
            return False
        link.dropped.add(database)
        return True

    confirmed = {journal: len(journal.expected) for journal in streams}
    print(f"Interrupting INSERT: {fault}. Write and checkpoint errors are expected until reconnect.")
    link.dropped.clear()
    link.refused = 0
    link.intercept = drop
    for journal in streams:
        journal.append(segment, 1)
    wait_state(streams, "insert-", confirmed)
    if link.dropped != link.targets:
        raise RuntimeError(f"Did not intercept all INSERTs: {link.dropped}")

    # While the link stays down, grow the current log and rotate to a new segment.
    for journal in streams:
        journal.append(segment, 2)
        journal.append(segment + 1, 2)
    wait_state(streams, "checkpoint-", confirmed)
    if link.refused < len(streams):
        raise RuntimeError(f"Missing retry requests during {fault}: {link.refused}")
    for journal in streams:
        stored = confirmed[journal] + (1 if fault == "lost-reply" else 0)
        journal.verify(db, fault + " offline", through=stored)

    print(f"Restoring link after {fault}, blocked requests={link.refused}")
    link.intercept = None
    wait_state(streams, "writing", confirmed)
    for journal, owner in streams.items():
        journal.wait(db, *owner)
        journal.verify(db, fault + " recovered")
        journal.append(segment + 1, 1)
    for journal, owner in streams.items():
        journal.wait(db, *owner)
        journal.verify(db, fault + " live")


def main():
    with ClickHouse().server() as db, tempfile.TemporaryDirectory(prefix="outage-") as tmp:
        single, alpha, beta = [Journal(Path(tmp), name) for name in ("ci_single", "ci_alpha", "ci_beta")]
        journals = [single, alpha, beta]
        for journal in journals:
            journal.append(1, 4 if journal is beta else 2)
        with test_link(db, journals) as link, ExitStack() as stack:
            streams = {}
            for app, sources in (("EventLogExporter", [single]), ("EventLogExportersManager", [alpha, beta])):
                owner = stack.enter_context(exporter(db, app, sources, "Validate", port=link.server_port))
                for journal in sources:
                    streams[journal] = owner
            for journal, owner in streams.items():
                journal.wait(db, *owner)
                journal.verify(db, "baseline")
            interrupt(db, link, streams, "before-send", 1)
            interrupt(db, link, streams, "lost-reply", 2)
        for journal in journals:
            journal.verify(db, "final")
    print("PASS both services recovered without restart, missing rows or duplicates")


if __name__ == "__main__":
    main()
