"""Exercise the unpacked EXEs through the Windows Service Control Manager on CI."""
from contextlib import contextmanager
import json
import os
from pathlib import Path
import subprocess
import tempfile
import uuid
import zipfile

from package import OUT, SERVICES, check_startup


@contextmanager
def windows_service(exe):
    service = "EventLogCI-" + uuid.uuid4().hex

    def pwsh(script):
        return subprocess.check_output(
            ["pwsh.exe", "-NoProfile", "-NonInteractive", "-Command",
             "$ErrorActionPreference = 'Stop'\n" + script],
            env=dict(os.environ, CI_SERVICE_NAME=service, CI_SERVICE_EXE=str(exe)),
            text=True, timeout=60).strip()

    # Only remove a service we successfully created. Never reuse an installed service.
    pwsh("""
        $binary = '"' + $env:CI_SERVICE_EXE + '"'
        New-Service -Name $env:CI_SERVICE_NAME -StartupType Manual -BinaryPathName $binary | Out-Null
    """)
    try:
        pid = int(pwsh("""
            Start-Service -Name $env:CI_SERVICE_NAME -WarningAction SilentlyContinue
            $svc = Get-CimInstance Win32_Service -Filter "Name='$env:CI_SERVICE_NAME'"
            if ($svc.State -ne 'Running' -or $svc.ProcessId -le 0) { throw 'Service failed to start' }
            $svc.ProcessId
        """))
        print(f"SCM running: {exe.name}, PID {pid}", flush=True)
        yield pid
    finally:
        state = pwsh("""
            $svc = Get-Service -Name $env:CI_SERVICE_NAME
            try {
                $svc.Status.ToString()
                if ($svc.Status -ne 'Stopped') {
                    $svc.Stop()
                    $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(40))
                }
            } finally {
                $svc.Dispose()
                Remove-Service -Name $env:CI_SERVICE_NAME
            }
        """)
    if state != "Running":
        raise RuntimeError(f"{exe.name} exited before the stop request: {state}")
    print(f"PASS SCM start, reconnect, stop and removal: {exe.name}", flush=True)


def main():
    if os.name != "nt" or os.environ.get("GITHUB_ACTIONS") != "true":
        raise RuntimeError("Run only on the disposable Windows runner in GitHub Actions")
    for project, name in SERVICES.items():
        archive, = OUT.glob(name + "-win-x64-*.zip")
        with tempfile.TemporaryDirectory(prefix="el-service-") as directory:
            with zipfile.ZipFile(archive) as package:
                info = json.loads(package.read("BUILD.json"))
                if info["application"] != name or info["build"] != os.environ["GITHUB_SHA"]:
                    raise RuntimeError("Unexpected build for " + name)
                package.extractall(directory)
            check_startup(Path(directory), name, project.endswith(".Manager"), windows_service)


if __name__ == "__main__":
    main()
