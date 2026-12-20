"""Kill both child processes with INSERTs in flight and check strict recovery."""
from contextlib import contextmanager, ExitStack
from http.server import ThreadingHTTPServer
from pathlib import Path
import signal
import tempfile
import threading
import time

from clickhouse import ClickHouse, Journal, exporter
from clickhouse_outage import test_link


@contextmanager
def hold_inserts(link, stages, *, discard):
    """Keep the sockets open until the test kills the children or allows a retry through."""
    arrived = {name: threading.Event() for name in stages}
    release = threading.Event()

    def intercept(database, stage):
        if stages[database] != stage:
            return False
        arrived[database].set()
        release.wait()
        return discard

    def wait():
        deadline = time.monotonic() + 30
        for name, event in arrived.items():
            if not event.wait(max(0, deadline - time.monotonic())):
                raise TimeoutError(f"Missing INSERT for {name} at {stages[name]}")

    previous = link.intercept
    link.intercept = intercept
    try:
        yield wait
    finally:
        link.intercept = previous
        release.set()


def kill_children(processes, segment):
    # Only the Popen children created by this run.
    for process in processes:
        process.kill()
    for process in processes:
        if process.wait(timeout=10) != -signal.SIGKILL:
            raise RuntimeError(f"Unexpected exit for PID {process.pid}: {process.returncode}")
        print(f"SIGKILL confirmed: PID={process.pid} segment={segment}")


def crash(db, link, streams, segment, *, terminate=kill_children, expected_processes=2):
    # The manager has one committed and one uncommitted stream. Swap them on the second kill.
    committed = {"ci_beta"} if segment == 1 else {"ci_single", "ci_alpha"}
    stages = {name: "lost-reply" if name in committed else "before-send" for name in link.targets}
    stored = {j: len(j.expected) + int(j.database in committed) for j in streams}
    with hold_inserts(link, stages, discard=True) as wait:
        for journal in streams:
            journal.append(segment, 1)
        wait()
        for journal, owner in streams.items():
            state = journal.status(*owner)
            if (not state or state["State"] not in ("reading", "writing", "caught-up")
                    or state["Id"] >= len(journal.expected)):
                raise RuntimeError(f"INSERT no longer pending: {state}")
            journal.verify(db, "held " + stages[journal.database], through=stored[journal])

        processes = {process for process, _ in streams.values()}
        if len(processes) != expected_processes:
            raise RuntimeError(f"Expected {expected_processes} exporter process(es)")
        terminate(processes, segment)

    for journal in streams:
        journal.verify(db, "after kill", through=stored[journal])
        journal.append(segment, 2)
        journal.append(segment + 1, 2)
    return stored


def check_positions(streams, stored):
    for journal, owner in streams.items():
        state = journal.status(*owner)
        if not state or state["State"] != "reading":
            raise RuntimeError(f"Unexpected startup status: {state}")
        if stored:
            position = state["Id"], state["FileName"], state["Offset"]
            if position != journal.expected[stored[journal] - 1][:3]:
                raise RuntimeError(f"Wrong restored checkpoint: {state}")
            print(f"Restored {journal.database} PID={state['Pid']} at {position}")


@contextmanager
def running_services(db, link, services, stored, pids, *, expect_crash):
    streams = {}
    with ExitStack() as stack:
        # Pause the first write to inspect the initial health record before it gets overwritten.
        stages = {name: "before-send" for name in link.targets}
        with hold_inserts(link, stages, discard=False) as wait:
            for app, sources in services.items():
                owner = stack.enter_context(exporter(
                    db, app, sources, "Require" if stored else "Validate", port=link.server_port,
                    expected_exit=-signal.SIGKILL if expect_crash else None))
                process, _ = owner
                if process.pid in pids:
                    raise RuntimeError(f"Reused PID {process.pid}")
                pids.add(process.pid)
                for journal in sources:
                    streams[journal] = owner
            wait()
            check_positions(streams, stored)
        yield streams


def verify_streams(db, streams, phase):
    for journal, owner in streams.items():
        journal.wait(db, *owner)
        journal.verify(db, phase)


def main():
    with ClickHouse().server() as db, tempfile.TemporaryDirectory(prefix="crash-") as tmp:
        services = {
            "EventLogExporter": [Journal(Path(tmp), "ci_single")],
            "EventLogExportersManager": [Journal(Path(tmp), "ci_alpha"), Journal(Path(tmp), "ci_beta")],
        }
        journals = [j for sources in services.values() for j in sources]
        for journal in journals:
            journal.append(1, 4 if journal.database == "ci_beta" else 2)

        pids = set()
        stored = {}
        with test_link(db, journals, server_type=ThreadingHTTPServer) as link:
            for segment in (1, 2, 3):
                expect_crash = segment < 3
                with running_services(db, link, services, stored, pids, expect_crash=expect_crash) as streams:
                    verify_streams(db, streams, "recovered" if stored else "baseline")
                    if stored:
                        for journal in journals:
                            journal.append(segment, 1)
                        verify_streams(db, streams, "live")
                    if expect_crash:
                        stored = crash(db, link, streams, segment)

        for journal in journals:
            journal.verify(db, "final")
    print("PASS four SIGKILL exits, strict restart of both services, no missing or duplicate events")


if __name__ == "__main__":
    main()
