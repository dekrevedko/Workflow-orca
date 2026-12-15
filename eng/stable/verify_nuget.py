"""Verify the repository-signed NuGet.org copies against the approved original entries."""
import argparse
import json
from pathlib import Path
import subprocess
from zipfile import ZipFile


def compare(original, signed):
    with ZipFile(original) as before, ZipFile(signed) as after:
        names = before.namelist()
        if (len(names) != len(set(names)) or ".signature.p7s" in names or
                sorted(after.namelist()) != sorted(names + [".signature.p7s"])):
            raise ValueError(f"Unexpected package contents in {signed}")
        for name in names:
            if before.read(name) != after.read(name):
                raise ValueError(f"Changed {name} in {signed}")


def verify(feed, cache, version):
    files = sorted(feed.glob("*.nupkg"))
    if len(files) != 12:
        raise ValueError("Expected twelve release packages")
    for original in files:
        package_id = original.name.removesuffix(f".{version}.nupkg").lower()
        package = cache / package_id / version.lower()
        metadata = json.loads((package / ".nupkg.metadata").read_bytes())
        if metadata["source"].lower().rstrip("/") != "https://api.nuget.org/v3/index.json":
            raise ValueError("Unexpected package source for " + package_id)
        signed = package / original.name.lower()
        compare(original, signed)
        subprocess.run(["dotnet", "nuget", "verify", str(signed), "--all"], check=True)
    print("All twelve signatures and original package entries verified.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("feed", type=Path)
    parser.add_argument("cache", type=Path)
    parser.add_argument("version")
    args = parser.parse_args()
    verify(args.feed, args.cache, args.version)
