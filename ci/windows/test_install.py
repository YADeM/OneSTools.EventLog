"""Install each ZIP with its own Service.ps1 and exercise the resulting SCM policy."""
from contextlib import contextmanager
from http.server import ThreadingHTTPServer
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import time

from test_recovery import exercise
from test_services import WindowsService, unpacked
from clickhouse import Journal, service_settings
from clickhouse_outage import test_link
from wsl_clickhouse import wsl_clickhouse


SERVICE = "EventLogExporter"


def require_removed():
    deadline = time.monotonic() + 15
    while True:
        result = subprocess.run(["sc.exe", "query", SERVICE], stdout=subprocess.DEVNULL, timeout=5)
        if result.returncode == 1060:  # ERROR_SERVICE_DOES_NOT_EXIST
            return
        if result.returncode not in (0, 1072) or time.monotonic() >= deadline:
            raise RuntimeError(f"Expected {SERVICE} to be absent, sc.exe returned {result.returncode}")
        time.sleep(0.25)


@contextmanager
def installed(folder, app, shell, journals, *, upgrade=None):
    if (os.name != "nt" or os.environ.get("GITHUB_ACTIONS") != "true"
            or os.environ.get("RUNNER_ENVIRONMENT") != "github-hosted"):
        raise RuntimeError("Only install on a disposable GitHub-hosted Windows runner")
    target = Path(os.environ["ProgramFiles"]) / "OneSTools-EventLogExporter"
    if os.path.lexists(target):
        raise RuntimeError("Installation directory already exists")
    require_removed()
    service = WindowsService(target / (app + ".exe"), name=SERVICE)

    def invoke(mode):
        package = folder
        if mode != "Install" and upgrade and (target / "fork.install").read_text(
                encoding="ascii").strip() == os.environ["GITHUB_SHA"]:
            package = upgrade
        print(f"Service.ps1 {mode}: {app} via {shell}", flush=True)
        args = " -Databases ($env:CI_DATABASES -split ',')" if mode == "Verify" else ""
        subprocess.run([shell, "-NoProfile", "-NonInteractive", "-Command",
                        "$ErrorActionPreference = 'Stop'\n.\\Service.ps1 -Mode " + mode + args],
                       cwd=package, check=True, timeout=180,
                       env=dict(os.environ, CI_DATABASES=",".join(j.database for j in journals)))

    # No sc.exe failure or Start-Service here. The packaged installer owns both.
    invoke("Install")
    try:
        service.wait_running()
        yield service, target / "health"
        service.poll()
        invoke("Verify")
        service.poll()
    finally:
        invoke("Rollback")
        require_removed()
        # Rollback intentionally retains the files. Only clean this job's own installation.
        expected = {os.environ["GITHUB_SHA"]}
        if upgrade:
            expected.add(json.loads((folder / "BUILD.json").read_bytes())["build"])
        if (target.resolve() != target or
                (target / "fork.install").read_text(encoding="ascii").strip() not in expected
                or (target / "appsettings.json").read_bytes() != (folder / "appsettings.json").read_bytes()):
            raise RuntimeError("Expected this build's retained installation and unchanged settings")
        shutil.rmtree(target)
    print(f"PASS package Install, Verify and Rollback: {app}")


def main():
    # The two packages deliberately share one service name and one protected directory.
    with wsl_clickhouse() as db, tempfile.TemporaryDirectory(prefix="install-logs-") as tmp:
        for app, shell, databases in [
            ("EventLogExporter", "powershell.exe", ["ci_single"]),
            ("EventLogExportersManager", "pwsh.exe", ["ci_alpha", "ci_beta"]),
        ]:
            journals = [Journal(Path(tmp), name) for name in databases]
            for journal in journals:
                journal.append(1, 4 if journal.database == "ci_beta" else 2)
            with unpacked(app) as folder, test_link(db, journals, server_type=ThreadingHTTPServer) as link:
                config, connection = service_settings(db, app, journals, "Validate", "health", link.server_port)
                config["ClickHouse"] = {"ConnectionString": connection}
                (folder / "appsettings.json").write_text(json.dumps(config), encoding="utf-8")
                with installed(folder, app, shell, journals) as (service, health):
                    streams = {journal: (service, health) for journal in journals}
                    exercise(db, link, streams, [service])
            for journal in journals:
                journal.verify(db, "final")
    print("PASS both installed packages, four SCM restarts, all source events exported exactly once")


if __name__ == "__main__":
    main()
