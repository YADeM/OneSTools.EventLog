"""Package the two Windows services from the fork without copying local configs."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import socket
import struct
import subprocess
import tempfile
import time
import zipfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
OUT = ROOT / "artifacts"
PROJECT = "OneSTools.EventLog.Exporter"
SERVICES = {PROJECT: "EventLogExporter", PROJECT + ".Manager": "EventLogExportersManager"}
SDK = "10.0.405"
VERSION = "2.0.0"


def git(*args):
    return subprocess.check_output(["git", *args], cwd=ROOT, text=True).strip()


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def stage_sources(target):
    # Only tracked code and project files. Leave appsettings and build output behind.
    files = git("ls-files", "OneSTools.EventLog*/*.cs", "OneSTools.EventLog*/*.csproj")
    for name in files.splitlines():
        dest = target / name
        dest.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(ROOT / name, dest)
    for project in SERVICES:
        path = target / project / (project + ".csproj")
        old = b"<TargetFramework>net5.0</TargetFramework>"
        src = path.read_bytes()
        if src.count(old) != 1:
            raise RuntimeError("Review the Windows target for " + project)
        path.write_bytes(src.replace(old, old.replace(b"net5.0", b"net10.0")))
    shutil.copyfile(HERE / "Package.targets", target / "Directory.Build.targets")


def example(manager):
    exporter = dict(StorageType=1, CheckpointMode="Require", LoadArchive=False, HealthFolder="health",
                    TimeZone="Europe/Moscow", WritingMaxDegreeOfParallelism=1,
                    ReadingTimeout=1, Portion=10000, CollectedFactor=3)
    conn = "Host=clickhouse.example.invalid;Protocol=https;Port=8443;Username=eventlog_writer;"
    config = {"Exporter": exporter, "ClickHouse": {}}
    if manager:
        config["Manager"] = {"ClstFolders": [
            {"Folder": r"C:\Example\reg_1541",
             "Templates": [{"Mask": "^Demo$", "Template": "demo_el"}]}
        ]}
    else:
        exporter["LogFolder"] = r"C:\Example\1Cv8Log"
        conn += "Database=demo_el;"
    config["ClickHouse"]["ConnectionString"] = conn
    return config


def smoke_windows(folder, name, manager):
    # Run an unpacked copy against a loopback listener. No credentials or real data.
    for shell in ("powershell.exe", "pwsh.exe"):
        subprocess.run([shell, "-NoProfile", "-NonInteractive",
                        "-File", str(folder / "Service.ps1"), "-Mode", "Integrity"], check=True)
    cluster = folder / "test-cluster"
    uid = "00000000-0000-0000-0000-000000000001"
    log = cluster / uid / "1Cv8Log"
    log.mkdir(parents=True)
    (log / "1Cv8.lgf").write_text("1CV8LOG(ver 2.0)\r\n", encoding="utf-8-sig")
    (cluster / "1CV8Clst.lst").write_text('{0,0,{1,{' + uid + ',0,0,0,0,"Demo"}}}', encoding="utf-8")
    config = example(manager)
    if manager:
        config["Manager"]["ClstFolders"][0]["Folder"] = str(cluster)
    else:
        config["Exporter"]["LogFolder"] = str(log)
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        listener.listen(1)
        listener.settimeout(25)
        conn = "Host=127.0.0.1;Protocol=http;Port=%d;Username=default;" % listener.getsockname()[1]
        config["ClickHouse"]["ConnectionString"] = conn if manager else conn + "Database=demo_el;"
        (folder / "appsettings.json").write_text(json.dumps(config), encoding="utf-8")
        env = {k: v for k, v in os.environ.items()
               if k.upper().split("__")[0] not in ("CLICKHOUSE", "EXPORTER", "MANAGER")}
        env["NO_PROXY"] = env["no_proxy"] = "127.0.0.1,localhost"
        process = subprocess.Popen([str(folder / (name + ".exe"))], cwd=folder, env=env)
        try:
            client, _ = listener.accept()
            with client:
                client.settimeout(10)
                data = client.recv(256)
                if not data.startswith((b"GET ", b"POST ")):
                    raise RuntimeError("Expected HTTP from " + name)
                client.sendall(b"HTTP/1.1 503 Service Unavailable\r\nConnection: close\r\nContent-Length: 0\r\n\r\n")
            status = folder / "health" / "stream-demo_el.json"
            end = time.monotonic() + 15
            while time.monotonic() < end:
                if status.exists():
                    record = json.loads(status.read_bytes())
                    if record["Pid"] == process.pid and record["State"].startswith("checkpoint-"):
                        break
                time.sleep(0.1)
            else:
                raise RuntimeError("Missing connection failure report for " + name)
            client, _ = listener.accept()
            with client:
                client.settimeout(10)
                if not client.recv(256).startswith((b"GET ", b"POST ")):
                    raise RuntimeError("Expected a second HTTP request from " + name)
            print("PASS Windows startup, HTTP 503, health report and automatic reconnect:", name)
        finally:
            if process.poll() is None:
                process.terminate()
            process.wait(timeout=10)


def add_licenses(folder, runtime):
    packages = Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget/packages"))
    dotnet = packages / "microsoft.netcore.app.runtime.win-x64" / runtime
    folder.mkdir()
    for path, name in [
        (ROOT / "LICENSE", "OneSTools.EventLog.txt"),
        (dotnet / "LICENSE.TXT", "dotnet.txt"),
        (dotnet / "THIRD-PARTY-NOTICES.TXT", "THIRD-PARTY-NOTICES.TXT"),
        (packages / "onestools.bracketsfile/2.1.9/LICENSE.md", "OneSTools.BracketsFile.md"),
        (packages / "newtonsoft.json/13.0.4/LICENSE.md", "Newtonsoft.Json.md"),
        (packages / "nest/7.10.1/license.txt", "NEST.txt"),
        (packages / "elasticsearch.net/7.10.1/license.txt", "Elasticsearch.Net.txt"),
        (HERE / "ClickHouse.Client.txt", "ClickHouse.Client.txt"),
    ]:
        shutil.copyfile(path, folder / name)


def package(stage, project, name, sha, build):
    dest = stage / name
    subprocess.run(["dotnet", "publish", project, "-c", "Release", "-r", "win-x64",
                    "--self-contained", "true", "-o", str(dest), "-p:GeneratePackageOnBuild=false",
                    "--disable-build-servers", "-m:1", "-nr:false",
                    "-p:DebugType=none", "-p:DebugSymbols=false", "-p:UseSharedCompilation=false",
                    "-p:SourceRevisionId=" + sha, "-p:ContinuousIntegrationBuild=true"],
                   cwd=stage, check=True)
    manager = project.endswith(".Manager")
    runtime = json.loads((dest / (name + ".runtimeconfig.json")).read_bytes())["runtimeOptions"]
    version = runtime["includedFrameworks"][0]["version"]
    if runtime["tfm"] != "net10.0" or not version.startswith("10.0."):
        raise RuntimeError("Unexpected runtime")
    deps = json.loads((dest / (name + ".deps.json")).read_bytes())
    projects = {key for key, entry in deps["libraries"].items() if entry["type"] == "project"}
    expected = {project + "/" + VERSION for project in (name, "OneSTools.EventLog", PROJECT + ".Core")}
    if projects != expected:
        raise RuntimeError("Unexpected project versions in " + name + ": " + str(sorted(projects)))
    exe = (dest / (name + ".exe")).read_bytes()
    if exe[:2] != b"MZ" or exe[struct.unpack_from("<I", exe, 60)[0]:][:6] != b"PE\0\0\x64\x86":
        raise RuntimeError("Expected x64 Windows PE")
    if not (dest / "coreclr.dll").is_file() or not (dest / "OneSTools.EventLog.Exporter.Core.dll").is_file():
        raise RuntimeError("Missing runtime or exporter core")
    for file in dest.rglob("*"):
        if file.is_file() and file.suffix.lower() not in (".dll", ".exe") and file.name not in (
                name + ".deps.json", name + ".runtimeconfig.json"):
            raise RuntimeError("Unexpected file in distribution: " + file.name)
    add_licenses(dest / "licenses", version)
    shutil.copyfile(HERE / "README.md", dest / "README.md")
    shutil.copyfile(HERE / "Service.ps1", dest / "Service.ps1")
    (dest / "appsettings.example.json").write_text(
        json.dumps(example(manager), indent=2) + "\n", encoding="utf-8")
    info = dict(application=name, version=VERSION, self_contained=True,
                repository="YADeM/OneSTools.EventLog", source=sha,
                build=build, sdk=SDK, runtime=version, platform="win-x64",
                actions_run=os.environ.get("GITHUB_RUN_ID"))
    (dest / "BUILD.json").write_text(json.dumps(info, indent=2) + "\n", encoding="utf-8")
    files = sorted(path for path in dest.rglob("*") if path.is_file())
    manifest = "".join(digest(p) + "  " + p.relative_to(dest).as_posix() + "\n" for p in files)
    (dest / "SHA256SUMS.txt").write_bytes(manifest.encode("utf-8"))
    archive = OUT / (name + "-win-x64-" + VERSION + "-" + sha[:7] + ".zip")
    with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as z:
        for path in files + [dest / "SHA256SUMS.txt"]:
            z.write(path, path.relative_to(dest).as_posix())
    with zipfile.ZipFile(archive) as z:
        test = stage / ("verify-" + name)
        if z.read("SHA256SUMS.txt") != manifest.encode("utf-8") or "\r" in manifest:
            raise RuntimeError("Invalid checksum manifest")
        z.extractall(test)
        for file in files:
            if digest(test / file.relative_to(dest)) != digest(file):
                raise RuntimeError("Checksum mismatch for " + file.name)
        if os.name == "nt":
            smoke_windows(test, name, manager)
    print("Verified", archive.name, "runtime", version, len(files), "files")
    return digest(archive) + "  " + archive.name + "\n"


def main():
    if subprocess.check_output(["dotnet", "--version"], text=True).strip() != SDK:
        raise RuntimeError("Use .NET SDK " + SDK)
    paths = ["OneSTools.EventLog*", "tests"]
    if git("status", "--porcelain", "--", *paths, "ci/windows", ".github/workflows/fork-windows.yml", "LICENSE"):
        raise RuntimeError("Build from a clean source tree")
    sha = git("log", "-1", "--format=%H", "--", *paths)
    if not sha:
        raise RuntimeError("Fetch the source history before packaging")
    OUT.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="el-win-") as directory:
        stage = Path(directory)
        (stage / "global.json").write_text(json.dumps({"sdk": {"version": SDK, "rollForward": "disable"}}))
        stage_sources(stage)
        hashes = [package(stage, p, n, sha, git("rev-parse", "HEAD")) for p, n in SERVICES.items()]
    (OUT / "SHA256SUMS.txt").write_bytes("".join(hashes).encode("utf-8"))
    print("".join(hashes))


if __name__ == "__main__":
    main()
