"""Exercise the unpacked EXEs through the Windows Service Control Manager on CI."""
from contextlib import contextmanager
import json
import os
import re
from pathlib import Path
import subprocess
import tempfile
import uuid
import zipfile

from package import OUT, SERVICES, check_startup


class WindowsService:
    def __init__(self, exe, name=None):
        self.exe = exe.resolve()
        self.name = name or "EventLogCI-" + uuid.uuid4().hex
        self.pid = 0

    def pwsh(self, script):
        return subprocess.check_output(
            ["pwsh.exe", "-NoProfile", "-NonInteractive", "-Command",
             "$ErrorActionPreference = 'Stop'\n" + script],
            env=dict(os.environ, CI_SERVICE_NAME=self.name, CI_SERVICE_EXE=str(self.exe),
                     CI_SERVICE_PID=str(self.pid)), text=True, timeout=75).strip()

    def poll(self):
        # Journal.status also checks that the health record belongs to this same PID.
        status = subprocess.check_output(["sc.exe", "queryex", self.name], timeout=10)
        match = re.search(rb"\bPID\s*:\s*(\d+)", status)
        if not match or int(match[1]) != self.pid:
            raise RuntimeError(f"SCM no longer reports PID {self.pid} for {self.name}")
        return None

    def crash(self):
        self.pwsh("""
            $svc = Get-CimInstance Win32_Service -Filter "Name='$env:CI_SERVICE_NAME'"
            if ($svc.State -ne 'Running' -or $svc.ProcessId -ne [int]$env:CI_SERVICE_PID) {
                throw 'Refusing to terminate an unexpected process'
            }
            $child = Get-Process -Id $svc.ProcessId
            if ($child.Path -ne $env:CI_SERVICE_EXE) { throw 'Unexpected executable' }
            $child.Kill()
            if (!$child.WaitForExit(10000)) { throw 'Service process did not exit' }
        """)
        print(f"Forced exit: {self.exe.name} PID={self.pid}", flush=True)

    def wait_running(self):
        old = self.pid
        self.pid = int(self.pwsh("""
            $deadline = [DateTime]::UtcNow.AddSeconds(55)
            do {
                $svc = Get-CimInstance Win32_Service -Filter "Name='$env:CI_SERVICE_NAME'"
                if ($svc.State -eq 'Running' -and $svc.ProcessId -gt 0 -and
                    $svc.ProcessId -ne [int]$env:CI_SERVICE_PID) {
                    $child = Get-CimInstance Win32_Process -Filter "ProcessId=$($svc.ProcessId)"
                    if ($child.ExecutablePath -ne $env:CI_SERVICE_EXE -or
                        $child.ParentProcessId -ne (Get-Process -Name services).Id) {
                        throw 'Expected the packaged executable launched by services.exe'
                    }
                    $svc.ProcessId
                    return
                }
                Start-Sleep -Milliseconds 250
            } while ([DateTime]::UtcNow -lt $deadline)
            throw 'SCM did not start a new process'
        """))
        if old:
            print(f"SCM restarted {self.exe.name}: PID={old} -> {self.pid}", flush=True)
        else:
            print(f"SCM running: {self.exe.name}, PID {self.pid}", flush=True)


@contextmanager
def registered_service(exe, *, recovery=False):
    if os.name != "nt" or os.environ.get("GITHUB_ACTIONS") != "true":
        raise RuntimeError("Run only on the disposable Windows runner in GitHub Actions")
    service = WindowsService(exe)
    # Only remove a service we successfully created. Never reuse an installed service.
    service.pwsh("""
        $binary = '"' + $env:CI_SERVICE_EXE + '"'
        New-Service -Name $env:CI_SERVICE_NAME -StartupType Manual -BinaryPathName $binary | Out-Null
    """)
    try:
        if recovery:
            subprocess.run(["sc.exe", "failure", service.name, "reset=", "86400",
                            "actions=", "restart/10000/restart/10000"], check=True, timeout=15)
        # This is the only explicit start. All crash recovery belongs to SCM.
        service.pwsh("Start-Service -Name $env:CI_SERVICE_NAME -WarningAction SilentlyContinue")
        service.wait_running()
        yield service
        service.poll()
    finally:
        state = service.pwsh("""
            $svc = Get-Service -Name $env:CI_SERVICE_NAME
            try {
                Set-Service -Name $env:CI_SERVICE_NAME -StartupType Disabled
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


@contextmanager
def windows_service(exe):
    with registered_service(exe) as service:
        yield service.pid


@contextmanager
def unpacked(name, *, archives=OUT, build=None):
    archive, = archives.glob(name + "-win-x64-*.zip")
    with tempfile.TemporaryDirectory(prefix="el-service-") as directory:
        with zipfile.ZipFile(archive) as package:
            info = json.loads(package.read("BUILD.json"))
            if info["application"] != name or info["build"] != (build or os.environ["GITHUB_SHA"]):
                raise RuntimeError("Unexpected build for " + name)
            package.extractall(directory)
        yield Path(directory).resolve()


def main():
    if os.name != "nt" or os.environ.get("GITHUB_ACTIONS") != "true":
        raise RuntimeError("Run only on the disposable Windows runner in GitHub Actions")
    for project, name in SERVICES.items():
        with unpacked(name) as folder:
            check_startup(folder, name, project.endswith(".Manager"), windows_service)


if __name__ == "__main__":
    main()
