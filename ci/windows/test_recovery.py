"""Verify that Windows restarts both crashed services and their three exports resume."""
from contextlib import ExitStack
from http.server import ThreadingHTTPServer
import json
from pathlib import Path
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from clickhouse import Journal, service_settings
from clickhouse_crash import check_positions, crash, hold_inserts, verify_streams
from clickhouse_outage import test_link
from test_services import registered_service, unpacked
from wsl_clickhouse import wsl_clickhouse


def terminate(services, segment):
    print(f"Crashing {len(services)} Windows service(s) during INSERT, segment={segment}")
    for service in services:
        service.crash()


def exercise(db, link, streams, services):
    verify_streams(db, streams, "baseline")
    for segment in (1, 2):
        # Arm the next checkpoint check before terminating any process. The crash
        # temporarily replaces this gate while the old INSERTs are in flight.
        stages = {name: "before-send" for name in link.targets}
        with hold_inserts(link, stages, discard=False) as pending:
            stored = crash(db, link, streams, segment, terminate=terminate,
                           expected_processes=len(services))
            for service in services:
                service.wait_running()
            pending()
            check_positions(streams, stored)
        verify_streams(db, streams, "recovered")
        for journal in streams:
            journal.append(segment + 1, 1)
        verify_streams(db, streams, "live")


def main():
    with wsl_clickhouse() as db, tempfile.TemporaryDirectory(prefix="scm-logs-") as tmp:
        apps = {
            "EventLogExporter": [Journal(Path(tmp), "ci_single")],
            "EventLogExportersManager": [Journal(Path(tmp), "ci_alpha"), Journal(Path(tmp), "ci_beta")],
        }
        journals = [j for sources in apps.values() for j in sources]
        for journal in journals:
            journal.append(1, 4 if journal.database == "ci_beta" else 2)

        with test_link(db, journals, server_type=ThreadingHTTPServer) as link, ExitStack() as stack:
            services = []
            streams = {}
            for name, sources in apps.items():
                folder = stack.enter_context(unpacked(name))
                health = folder / "health"
                config, connection = service_settings(db, name, sources, "Validate", health, link.server_port)
                config["ClickHouse"] = {"ConnectionString": connection}
                (folder / "appsettings.json").write_text(json.dumps(config), encoding="utf-8")
                service = stack.enter_context(registered_service(folder / (name + ".exe"), recovery=True))
                services.append(service)
                for journal in sources:
                    streams[journal] = service, health

            exercise(db, link, streams, services)

        for journal in journals:
            journal.verify(db, "final")
    print("PASS four automatic SCM restarts, all source events exported exactly once")


if __name__ == "__main__":
    main()
