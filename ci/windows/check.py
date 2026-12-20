"""Build the original projects and run the offline regression suites on .NET 10."""
import argparse
import json
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[2]
PROJECTS = ("OneSTools.EventLog", "OneSTools.EventLog.Exporter.Core",
            "OneSTools.EventLog.Exporter", "OneSTools.EventLog.Exporter.Manager")
SUITES = ("CheckpointPolicy", "LiveRecovery", "Rotation", "Records", "Cluster", "Integration")


def build(project):
    subprocess.run(["dotnet", "build", project, "-c", "Release", "--disable-build-servers",
                    "-m:1", "-nr:false", "-p:UseSharedCompilation=false",
                    "-p:GeneratePackageOnBuild=false"], cwd=ROOT, check=True)


def check_service_targets():
    for name in ("EventLogExporter", "EventLogExportersManager"):
        path = ROOT / "Build" / "Release" / "net10.0" / (name + ".runtimeconfig.json")
        runtime = json.loads(path.read_bytes())["runtimeOptions"]
        if runtime["tfm"] != "net10.0":
            raise RuntimeError(f"Unexpected target for {name}: {runtime['tfm']}")
        print(f"Verified {name}: {runtime['tfm']}", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--package", action="store_true", help="also publish and verify both Windows ZIPs")
    args = parser.parse_args()
    for project in PROJECTS:
        build(project)
    check_service_targets()
    for name in SUITES:
        project = Path("tests") / name
        build(project)
        print("Running", name, flush=True)
        subprocess.run(["dotnet", project / "bin" / "Release" / "net10.0" / (name + ".dll")],
                       cwd=ROOT, timeout=120, check=True)
    print("Passed:", ", ".join(SUITES), flush=True)
    if args.package:
        subprocess.run([sys.executable, "ci/windows/package.py"], cwd=ROOT, check=True)


if __name__ == "__main__":
    main()
