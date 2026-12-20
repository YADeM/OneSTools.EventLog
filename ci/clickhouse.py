"""Verify both real services against a disposable ClickHouse server and synthetic LGF/LGP."""
from contextlib import contextmanager
import http.client
import json
import os
from pathlib import Path
import secrets
import subprocess
import tempfile
import time

BIN = Path(__file__).resolve().parents[1] / "Build/Release/net10.0"
IMAGE = "clickhouse/clickhouse-server:25.8@sha256:0152dd511befe6a2c2ef53e930726179669b08116da78500b37c51c96ff5ee77"
HEADER = b"\xef\xbb\xbf1CV8LOG(ver 2.0)\r\n"
EVENT = "Фоновое задание.Успешное завершение"


class ClickHouse:
    def __init__(self):
        self.password = secrets.token_hex(24)

    def query(self, sql):
        conn = http.client.HTTPConnection("127.0.0.1", self.port, timeout=5)
        try:
            conn.request("POST", "/", sql.encode(), {
                "X-ClickHouse-User": "ci", "X-ClickHouse-Key": self.password})
            response = conn.getresponse()
            body = response.read().decode().rstrip("\n")
            if response.status != 200:
                raise RuntimeError(f"ClickHouse HTTP {response.status}: {body[:300]}")
            return body
        finally:
            conn.close()

    def start(self, action):
        subprocess.run(["docker", action, self.container], check=True, timeout=60, stdout=subprocess.DEVNULL)
        # Docker may assign a different ephemeral host port on restart.
        binding = subprocess.check_output(["docker", "port", self.container, "8123/tcp"], text=True).strip()
        host, port = binding.split(":")
        if host != "127.0.0.1":
            raise RuntimeError("Expected a loopback-only ClickHouse port")
        self.port = int(port)
        self.wait_ready(action)

    def wait_ready(self, action, process=None):
        deadline = time.monotonic() + 60
        while True:
            if process is not None and process.poll() is not None:
                raise RuntimeError(f"ClickHouse exited before startup: {process.returncode}")
            try:
                version = self.query("SELECT version()")
                print(f"ClickHouse {version} ready after {action}")
                return
            except (OSError, http.client.HTTPException, RuntimeError):
                if time.monotonic() >= deadline:
                    raise
                time.sleep(0.5)

    @contextmanager
    def server(self):
        self.container = subprocess.check_output([
            "docker", "create", "-p", "127.0.0.1::8123", "--ulimit", "nofile=262144:262144",
            "-e", "CLICKHOUSE_USER=ci", "-e", "CLICKHOUSE_PASSWORD", IMAGE],
            env=dict(os.environ, CLICKHOUSE_PASSWORD=self.password), text=True, timeout=300).strip()
        try:
            self.start("start")
            yield self
        finally:
            subprocess.run(["docker", "rm", "-fv", self.container], check=True, timeout=60,
                           stdout=subprocess.DEVNULL)


class Journal:
    def __init__(self, root, database):
        self.database = database
        self.folder = root / database / "1Cv8Log"
        self.folder.mkdir(parents=True)
        (self.folder / "1Cv8.lgf").write_bytes(HEADER + b'{4,"_$Job$_.Finish",1}')
        self.expected = []

    def append(self, segment, count):
        path = self.folder / f"2025030{segment}000000.lgp"
        with path.open("ab") as file:
            if not file.tell():
                file.write(HEADER + b"00000000-0000-0000-0000-000000000000\r\n")
            # Identical timestamps and overlapping offsets across files stress checkpoint selection.
            for _ in range(count):
                number = len(self.expected) + 1
                comment = f"{self.database}-событие-{number:02}"
                if self.expected and self.expected[-1][1] == path.name:
                    file.write(b",\r\n")
                file.write(('{20250301120000,N,\r\n{0,0},0,0,0,1,1,I,"' + comment +
                            '",0,\r\n{"U"},"",0,0,0,1,0,\r\n{0}\r\n}').encode())
                self.expected.append((number, path.name, file.tell(), comment, EVENT))

    def verify(self, db, phase, *, through=None):
        source = self.expected[:through]
        table = self.database + ".EventLogItems"
        totals = db.query(f"SELECT count(), count()-uniqExact(tuple(FileName, EndPosition)), "
                          f"count()-uniqExact(Id) FROM {table}")
        count, duplicates, repeated_ids = map(int, totals.split())
        print(f"{phase} {self.database}: rows={count}/{len(source)} "
              f"duplicate_positions={duplicates} duplicate_ids={repeated_ids}")
        if count != len(source) or duplicates or repeated_ids:
            raise RuntimeError(f"Wrong totals for {table}")
        rows = db.query(f"SELECT Id, FileName, EndPosition, Comment, Event FROM {table} ORDER BY Id")
        expected = "\n".join("\t".join(map(str, row)) for row in source)
        if rows != expected:
            raise RuntimeError(f"Source mismatch for {table}\nExpected:\n{expected}\nReceived:\n{rows}")

    def status(self, process, health):
        if process.poll() is not None:
            raise RuntimeError(f"Exporter exited early: {process.returncode}")
        path = health / f"stream-{self.database}.json"
        # LiveStatus atomically replaces the file. On Windows the name may be
        # briefly inaccessible during ReplaceFile, even after a successful read.
        for attempt in range(21):
            try:
                raw = path.read_bytes()
                break
            except FileNotFoundError:
                return None  # First health report is still pending.
            except PermissionError:
                if os.name != "nt" or attempt == 20:
                    raise
                time.sleep(0.05)
        state = json.loads(raw)
        if state["Pid"] != process.pid or state["Database"] != self.database:
            raise RuntimeError(f"Unexpected health record: {state}")
        return state

    def wait(self, db, process, health, *, checkpoint=False):
        deadline = time.monotonic() + 45
        state = None
        while time.monotonic() < deadline:
            state = self.status(process, health)
            if state is not None:
                if state["State"] not in ("reading", "writing", "caught-up"):
                    raise RuntimeError(f"Unexpected health record: {state}")
                if checkpoint:
                    position = state["Id"], state["FileName"], state["Offset"]
                    if position != self.expected[-1][:3] or state["State"] != "reading":
                        raise RuntimeError(f"Wrong restored checkpoint: {state}")
                    print(f"Restored {self.database} at {position}")
                    return
                if int(db.query(f"SELECT count() FROM {self.database}.EventLogItems")) >= len(self.expected):
                    return
            time.sleep(0.25)
        raise TimeoutError(f"Waiting for {self.database}, last health: {state}")


def service_settings(db, application, journals, mode, health, port):
    settings = dict(StorageType=1, CheckpointMode=mode, LoadArchive=False, HealthFolder=str(health),
                    TimeZone="UTC", ReadingTimeout=1, Portion=2)
    config = {"Exporter": settings}
    connection = f"Host=127.0.0.1;Protocol=http;Port={port or db.port};Username=ci;Password={db.password};"
    if application == "EventLogExporter":
        settings["LogFolder"] = str(journals[0].folder)
        connection += f"Database={journals[0].database};"
    else:
        root = journals[0].folder.parents[1]
        entries = "".join(',{' + j.database + ',0,0,0,0,"' + j.database + '"}' for j in journals)
        (root / "1CV8Clst.lst").write_text("{0,0,{" + str(len(journals)) + entries + "}}")
        config["Manager"] = {"ClstFolders": [
            {"Folder": str(root), "Templates": [{"Mask": "^ci_", "Template": "[IBNAME]"}]}]}
    return config, connection


@contextmanager
def exporter(db, application, journals, mode, *, port=None, expected_exit=None):
    with tempfile.TemporaryDirectory(prefix="exporter-") as directory:
        work = Path(directory)
        health = work / "health"
        config, connection = service_settings(db, application, journals, mode, health, port)
        (work / "appsettings.json").write_text(json.dumps(config))
        env = {key: os.environ[key] for key in ("PATH", "DOTNET_ROOT", "LANG") if key in os.environ}
        env.update(HOME=directory, ClickHouse__ConnectionString=connection, Logging__LogLevel__Default="Warning")
        process = subprocess.Popen(["dotnet", BIN / (application + ".dll")], cwd=work, env=env)
        print(f"Started {application} PID={process.pid} mode={mode}")
        try:
            yield process, health
            # Normally the service must still be running. A crash test must reap its own child.
            if process.poll() != expected_exit:
                raise RuntimeError(f"{application}: expected exit {expected_exit}, got {process.returncode}")
        finally:
            if process.poll() is None:
                process.terminate()
            try:
                process.wait(timeout=20)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()
                raise
        if process.returncode != (expected_exit or 0):
            raise RuntimeError(f"{application} exited with {process.returncode}")


def run(db, application, journals, phase):
    mode = {"initial": "Validate", "restart": "Require", "live": "Require"}[phase]
    with exporter(db, application, journals, mode) as (process, health):
        if phase == "live":
            for journal in journals:
                journal.wait(db, process, health, checkpoint=True)
                journal.verify(db, "unchanged")
            for journal in journals:
                journal.append(3, 1)
        for journal in journals:
            journal.wait(db, process, health)
    # Query after shutdown so an extra INSERT cannot race a passing count.
    for journal in journals:
        journal.verify(db, phase)


def main():
    with ClickHouse().server() as db, tempfile.TemporaryDirectory(prefix="journals-") as tmp:
        root = Path(tmp)
        services = {
            "EventLogExporter": [Journal(root, "ci_single")],
            "EventLogExportersManager": [Journal(root, "ci_alpha"), Journal(root, "ci_beta")],
        }
        for application, journals in services.items():
            for index, journal in enumerate(journals):
                journal.append(1, 4 + index)
                journal.append(2, 2)
            run(db, application, journals, "initial")
            for journal in journals:
                journal.append(2, 2)
                journal.append(3, 2)
            run(db, application, journals, "restart")

        db.start("restart")
        for application, journals in services.items():
            for journal in journals:
                journal.verify(db, "persisted")
            run(db, application, journals, "live")
    print("PASS ClickHouse export, application and database restarts, live append and exact source rows")


if __name__ == "__main__":
    main()
