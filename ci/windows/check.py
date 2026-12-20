"""Build the original projects and run the offline regression suites on .NET 10."""
import argparse
from pathlib import Path
import subprocess
import sys

ROOT = Path(__file__).resolve().parents[2]
PROJECTS = ("OneSTools.EventLog", "OneSTools.EventLog.Exporter.Core",
            "OneSTools.EventLog.Exporter", "OneSTools.EventLog.Exporter.Manager")
SUITES = ("CheckpointPolicy", "LiveRecovery", "Rotation", "Records", "Cluster", "Integration")


def build(project, *options):
    subprocess.run(["dotnet", "build", project, "-c", "Release", "--disable-build-servers",
                    "-m:1", "-nr:false", "-p:UseSharedCompilation=false",
                    "-p:GeneratePackageOnBuild=false", *options], cwd=ROOT, check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--package", action="store_true", help="also publish and verify both Windows ZIPs")
    args = parser.parse_args()
    for project in PROJECTS:
        build(project)
    for name in SUITES:
        project = Path("tests") / name
        build(project, "-p:TestFramework=net10.0")
        print("Running", name, flush=True)
        subprocess.run(["dotnet", project / "bin" / "Release" / "net10.0" / (name + ".dll")],
                       cwd=ROOT, timeout=120, check=True)
    print("Passed:", ", ".join(SUITES), flush=True)
    if args.package:
        subprocess.run([sys.executable, "ci/windows/package.py"], cwd=ROOT, check=True)


if __name__ == "__main__":
    main()
