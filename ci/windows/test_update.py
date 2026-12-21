"""Upgrade a running installation from a pinned, independently built fork revision."""
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from http.server import ThreadingHTTPServer
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading
import time

from package import ROOT, digest
from test_install import installed
from test_health import verify_health_replacement, verify_registry_recovery
from test_services import unpacked
from clickhouse import Journal, service_settings
from clickhouse_crash import verify_streams
from clickhouse_outage import test_link
from wsl_clickhouse import wsl_clickhouse

PREVIOUS = "d61e5a4f945fef0c3247e69b23ff0f985cffbe0a"


@contextmanager
def previous_build():
    with tempfile.TemporaryDirectory(prefix="old-") as tmp:
        clone = Path(tmp) / "fork"
        # The runner's checkout and temporary directory can be on different Windows volumes.
        subprocess.run(["git", "clone", "--quiet", "--no-hardlinks", "--no-checkout",
                        str(ROOT), str(clone)], check=True)
        subprocess.run(["git", "checkout", "--quiet", "--detach", PREVIOUS], cwd=clone, check=True)
        shutil.copyfile(ROOT / "global.json", clone / "global.json")
        subprocess.run([sys.executable, "ci/windows/package.py"], cwd=clone, check=True, timeout=360)
        yield clone / "artifacts"


def marker(folder):
    return (folder / "fork.install").read_text(encoding="ascii").strip()


def check_package(folder, source, settings):
    manifest = (source / "SHA256SUMS.txt").read_bytes()
    info = json.loads((source / "BUILD.json").read_bytes())
    if (marker(folder) != info["build"] or (folder / "SHA256SUMS.txt").read_bytes() != manifest):
        raise RuntimeError("Wrong deployment marker or manifest")
    for line in manifest.decode().splitlines():
        expected, name = line.split("  ", 1)
        if digest(folder / name) != expected:
            raise RuntimeError(f"Incorrect deployed file: {name}")
    for name, value in settings.items():
        if (folder / name).read_bytes() != value:
            raise RuntimeError(f"Configuration changed: {name}")
    print(f"Verified package {info['build']} and byte-identical settings in {folder.name}")


def update(folder, shell, journals):
    return subprocess.run([shell, "-NoProfile", "-NonInteractive", "-Command",
                           "$ErrorActionPreference = 'Stop'\n"
                           ".\\Service.ps1 -Mode Update -Databases ($env:CI_DATABASES -split ',')"],
                          cwd=folder, env=dict(os.environ, CI_DATABASES=",".join(j.database for j in journals)),
                          timeout=400, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, errors="replace")


def check_result(result, expected, *, failure):
    if (result.returncode != 0) != failure or expected not in result.stdout:
        raise RuntimeError(f"Unexpected Update result ({result.returncode}):\n{result.stdout[-2200:]}")
    for line in result.stdout.splitlines():
        if line.startswith(("Verified update backup:", "Confirmed build ", "Previous build restored",
                            "Update succeeded:", "WARNING: Update failed.")):
            print(line)


def transition(db, link, service, streams, old, new, shell, settings, *, fail):
    current = os.environ["GITHUB_SHA"]
    target = service.exe.parent
    journals = list(streams)
    blocked = journals[-1].database
    refused = threading.Event()
    backups = set(target.parent.glob("OneSTools-Backup-*"))

    def interrupt(database, stage):
        # Only the new process loses INSERTs, and only for one database.
        if fail and database == blocked and stage == "before-send" and marker(target) == current:
            refused.set()
            return True
        return False

    link.intercept = interrupt
    try:
        with ThreadPoolExecutor(max_workers=1) as pool:
            attempt = pool.submit(update, new, shell, journals)
            deadline = time.monotonic() + 120
            while not attempt.done() and time.monotonic() < deadline:
                try:
                    if marker(target) == current:
                        # Generate more work only once the old process has stopped.
                        for journal in journals:
                            journal.append(2 if fail else 3, 3)
                        break
                except FileNotFoundError:
                    pass  # The two directory renames are in progress.
                time.sleep(0.1)
            else:
                raise RuntimeError("No build switch observed: " + attempt.result().stdout[-1800:])
            result = attempt.result()
    finally:
        link.intercept = None

    expected = "Previous build restored and verified: " + PREVIOUS if fail else "Update succeeded:"
    check_result(result, expected, failure=fail)
    if fail and not refused.is_set():
        raise RuntimeError("Rollback was not triggered by the expected write failure")
    service.wait_running()
    backup, = set(target.parent.glob("OneSTools-Backup-*")) - backups
    meta = json.loads((backup / "service.json").read_text(encoding="utf-8-sig"))
    if meta["Name"] != service.name or meta["PathName"] != f'"{service.exe}"':
        raise RuntimeError("Incorrect service backup")
    check_package(backup / "installed", old, settings)
    check_package(target, old if fail else new, settings)
    if fail:
        check_package(backup / "failed", new, settings)
    verify_streams(db, streams, "restored" if fail else "upgraded")
    for journal in journals:
        journal.append(2 if fail else 3, 1)
    verify_streams(db, streams, "live")
    print(f"PASS {service.exe.name} {'automatic rollback' if fail else 'update'} PID={service.pid}")


def main():
    if (os.name != "nt" or os.environ.get("GITHUB_ACTIONS") != "true"
            or os.environ.get("RUNNER_ENVIRONMENT") != "github-hosted"):
        raise RuntimeError("Expected disposable hosted Windows runner")
    with previous_build() as archives, wsl_clickhouse() as db, tempfile.TemporaryDirectory() as tmp:
        verify_health_replacement(db, archives, PREVIOUS)
        verify_registry_recovery(db)
        for app, shell, names in [
            ("EventLogExporter", "powershell.exe", ["ci_single"]),
            ("EventLogExportersManager", "pwsh.exe", ["ci_alpha", "ci_beta"]),
        ]:
            journals = [Journal(Path(tmp), name) for name in names]
            for journal in journals:
                journal.append(1, 4)
            with unpacked(app, archives=archives, build=PREVIOUS) as old, unpacked(app) as new, \
                    test_link(db, journals, server_type=ThreadingHTTPServer) as link:
                config, connection = service_settings(db, app, journals, "Validate", "health", link.server_port)
                config["ClickHouse"] = {"ConnectionString": connection}
                (old / "appsettings.json").write_text(json.dumps(config), encoding="utf-8")
                # The candidate's own settings must never replace the server's settings.
                (new / "appsettings.json").write_text("{}", encoding="utf-8")
                with installed(old, app, shell, journals, upgrade=new) as (service, health):
                    streams = {journal: (service, health) for journal in journals}
                    verify_streams(db, streams, "baseline")
                    settings = {"appsettings.json": (old / "appsettings.json").read_bytes(),
                                "appsettings.Production.json": b'{ "LocalSetting": "preserve" }\r\n'}
                    (health.parent / "appsettings.Production.json").write_bytes(settings["appsettings.Production.json"])
                    readme = new / "README.md"
                    original = readme.read_bytes()
                    try:
                        readme.write_bytes(b"damaged")
                        check_result(update(new, shell, journals), "Checksum mismatch", failure=True)
                        service.poll()
                        print("PASS damaged package rejected before service stop:", app)
                    finally:
                        readme.write_bytes(original)
                    for fail in (True, False):
                        transition(db, link, service, streams, old, new, shell, settings, fail=fail)
            for journal in journals:
                journal.verify(db, "final")
    print("PASS both upgrades and both automatic rollbacks, exact ClickHouse contents")


if __name__ == "__main__":
    main()
