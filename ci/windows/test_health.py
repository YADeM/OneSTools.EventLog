"""Compare the pinned and current managers under a Windows health-file sharing violation."""
from contextlib import contextmanager, ExitStack
from http.server import ThreadingHTTPServer
import json
from pathlib import Path
import re
import subprocess
import tempfile
import time

from test_services import unpacked
from clickhouse import Journal, service_settings
from clickhouse_crash import check_positions, hold_inserts
from clickhouse_outage import test_link

APP = "EventLogExportersManager"


@contextmanager
def manager(folder, log):
    with log.open("wb") as output:
        process = subprocess.Popen([str(folder / (APP + ".exe"))], cwd=folder,
                                   stdout=output, stderr=subprocess.STDOUT)
        try:
            yield process
        finally:
            if process.poll() is None:
                process.kill()
            process.wait(timeout=10)


def await_contention(process, log, *, control):
    marker = (b"Cannot write health file for ci_pid" if control else
              f"health file retry PID={process.pid} state=reading attempt=1".encode())
    deadline = time.monotonic() + 20
    while process.poll() is None and time.monotonic() < deadline:
        output = log.read_bytes()
        if control and marker in output:
            return
        error = re.search(re.escape(marker) + rb" \w+ (HRESULT=0x[0-9A-F]{8})", output)
        if error:
            print("Windows health contention:", error[1].decode())
            return
        time.sleep(0.01)
    raise RuntimeError("Did not observe the first blocked publication")


def verify_health_replacement(db, archives, previous):
    with tempfile.TemporaryDirectory(prefix="pid-") as tmp, \
            unpacked(APP, archives=archives, build=previous) as old, unpacked(APP) as new:
        root = Path(tmp)
        health, log = root / "health", root / "console.log"
        path = health / "stream-ci_pid.json"
        journal = Journal(root, "ci_pid")
        journal.append(1, 7)
        journal.append(2, 3)
        with test_link(db, [journal], server_type=ThreadingHTTPServer) as link:
            config, connection = service_settings(db, APP, [journal], "Validate", health, link.server_port)
            config["ClickHouse"] = {"ConnectionString": connection}
            config["Exporter"]["Portion"] = 7
            for folder in (old, new):
                (folder / "appsettings.json").write_text(json.dumps(config), encoding="utf-8")
            with manager(old, log) as seed:
                journal.wait(db, seed, health)
                journal.verify(db, "PID baseline")
                stale = journal.status(seed, health)
                if stale["Id"] != 7:
                    raise RuntimeError(f"Expected a lagging health snapshot: {stale}")

            journal.append(2, 2)
            for folder in (old, new):
                control = folder == old
                with ExitStack() as children:
                    with hold_inserts(link, {journal.database: "before-send"}, discard=control) as pending:
                        # Windows open() omits FILE_SHARE_DELETE. Release only after
                        # the first real failure, before waiting for the first INSERT.
                        with path.open("rb"):
                            process = children.enter_context(manager(folder, log))
                            await_contention(process, log, control=control)
                        pending()
                        if control:
                            if json.loads(path.read_bytes()) != stale or process.pid == seed.pid:
                                raise RuntimeError("Pinned manager did not reproduce the stale PID")
                            print(f"PASS reproduced stale PID={seed.pid} Id=7, running PID={process.pid}")
                            children.close()
                            continue
                        check_positions({journal: (process, health)}, {journal: 10})
                    journal.wait(db, process, health)
            journal.verify(db, "PID recovered")
            print("PASS current manager published its PID and checkpoint before INSERT")
