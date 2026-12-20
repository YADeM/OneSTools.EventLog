"""Run an isolated ClickHouse server next to the native Windows services in CI."""
from contextlib import contextmanager
import gzip
import hashlib
import io
import os
from pathlib import Path
import shutil
import subprocess
import tarfile
import tempfile
import uuid

from clickhouse import ClickHouse

VERSION = "25.8.33.6"
# The official "common-static" binary still requires the glibc ELF loader.
ROOTFS = ("https://raw.githubusercontent.com/debuerreotype/docker-debian-artifacts/"
          "487d9833dca11a746bb161bf9c7d7277a17c41b3/bookworm/slim/oci/blobs/rootfs.tar.gz")
ROOTFS_SHA256 = "4f533ded413922a274cb1da49863b31e97ccade8007d1238b7644a7534bc3200"
SERVER = f"https://packages.clickhouse.com/tgz/lts/clickhouse-common-static-{VERSION}-amd64.tgz"
SERVER_SHA512 = ("dcbf1046526a95f20fb5e176d03e975fe1f00ec30d803cbb61f6878a15bbda54"
                 "259dc028951fd3815f81862b15e6e221c98d323591fddb9c8bca521e057db602")


def download(url, path, digest, expected):
    subprocess.run(["curl.exe", "--fail", "--silent", "--show-error", "--location",
                    "--retry", "2", "--max-time", "180", "--output", path, url], check=True)
    with path.open("rb") as source:
        for chunk in iter(lambda: source.read(1024 * 1024), b""):
            digest.update(chunk)
    if digest.hexdigest() != expected:
        raise RuntimeError(f"Checksum mismatch: {path.name}")


def config(db):
    password_hash = hashlib.sha256(db.password.encode()).hexdigest()
    return f"""<clickhouse>
    <logger><level>warning</level><console>true</console></logger>
    <path>/var/lib/ci-eventlog/</path>
    <listen_host>127.0.0.1</listen_host><http_port>{db.port}</http_port>
    <timezone>UTC</timezone><background_schedule_pool_size>16</background_schedule_pool_size>
    <profiles><default/></profiles>
    <users><ci><password_sha256_hex>{password_hash}</password_sha256_hex>
      <networks><ip>127.0.0.1</ip></networks><profile>default</profile><quota>default</quota>
    </ci></users>
    <quotas><default/></quotas>
</clickhouse>""".encode()


def build_rootfs(folder, db):
    # Import one filesystem without relying on a preinstalled distro or a package manager.
    root = folder / "wsl.tar"
    with gzip.open(folder / "rootfs.tgz", "rb") as source, root.open("wb") as target:
        shutil.copyfileobj(source, target)
    with tarfile.open(root, "a") as out, tarfile.open(folder / "server.tgz", "r:gz") as package:
        binary = package.getmember(f"clickhouse-common-static-{VERSION}/usr/bin/clickhouse")
        with package.extractfile(binary) as data:
            binary.name = "usr/bin/clickhouse"
            out.addfile(binary, data)
        settings = config(db)
        item = tarfile.TarInfo("etc/ci.xml")
        item.mode = 0o600
        item.size = len(settings)
        out.addfile(item, io.BytesIO(settings))
    return root


@contextmanager
def wsl_clickhouse():
    if os.name != "nt" or os.environ.get("GITHUB_ACTIONS") != "true":
        raise RuntimeError("Expected a disposable GitHub Windows runner")
    db = ClickHouse()
    db.port = 8123
    distro = "EventLogCI-" + uuid.uuid4().hex
    with tempfile.TemporaryDirectory(prefix="ch-", dir=Path.home()) as tmp:
        folder = Path(tmp)
        download(ROOTFS, folder / "rootfs.tgz", hashlib.sha256(), ROOTFS_SHA256)
        download(SERVER, folder / "server.tgz", hashlib.sha512(), SERVER_SHA512)
        root = build_rootfs(folder, db)
        (folder / "distro").mkdir()
        subprocess.run(["wsl.exe", "--import", distro, folder / "distro", root, "--version", "2"],
                       check=True, timeout=180)
        try:
            process = subprocess.Popen(
                ["wsl.exe", "--distribution", distro, "--user", "root", "--cd", "/",
                 "--exec", "/usr/bin/clickhouse", "server", "--config-file=/etc/ci.xml"],
                stdin=subprocess.DEVNULL)
            try:
                db.wait_ready("WSL startup", process)
                if db.query("SELECT version()") != VERSION:
                    raise RuntimeError("Unexpected ClickHouse version")
                yield db
            finally:
                try:
                    subprocess.run(["wsl.exe", "--terminate", distro], timeout=30, check=True)
                    process.wait(timeout=30)
                finally:
                    if process.poll() is None:
                        process.kill()
                        process.wait(timeout=10)
        finally:
            subprocess.run(["wsl.exe", "--unregister", distro], timeout=60, check=True)
            print("Removed temporary ClickHouse distro")
