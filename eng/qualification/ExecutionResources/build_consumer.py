"""Build one packaged resource example in a fresh consumer directory."""

import argparse
from hashlib import sha256
import json
import os
from pathlib import Path
import shutil
import subprocess
from xml.sax.saxutils import quoteattr


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]


def destination(feed, out, version):
    feed = feed.resolve(strict=True)
    out = out.resolve()
    if out.is_relative_to(ROOT) or not (feed / f"OrcaCore.{version}.nupkg").is_file():
        raise ValueError("Supply a local OrcaCore package feed and a fresh external output path")
    out.mkdir(parents=True, exist_ok=False)
    return feed, out


def build(project, feed, out, version):
    config = out / "NuGet.Config"
    config.write_text(f"""<configuration>
  <packageSources>
    <clear />
    <add key="candidate" value={quoteattr(str(feed))} />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="candidate"><package pattern="OrcaCore*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
""", encoding="utf-8")
    # Keep the fresh cache outside the project so SDK globs never include package files.
    cache = out.with_name(out.name + "-packages")
    cache.mkdir(exist_ok=False)
    env = {**os.environ, "NUGET_PACKAGES": str(cache)}
    subprocess.run(["dotnet", "build", project + ".csproj", "-c", "Release",
                    f"-p:RestoreConfigFile={config}", f"-p:OrcaPackageVersion={version}"],
                   cwd=out, env=env, check=True)
    assets = json.loads((out / "obj/project.assets.json").read_text(encoding="utf-8-sig"))
    hashes = {}
    for key, item in assets["libraries"].items():
        name, resolved = key.split("/")
        if name.startswith("OrcaCore"):
            package = f"{name}.{version}.nupkg"
            digest = sha256((feed / package).read_bytes()).hexdigest()
            if resolved != version or sha256((cache / item["path"] / package.lower()).read_bytes()).hexdigest() != digest:
                raise RuntimeError(f"Unexpected package for {key}")
            hashes[package] = digest
    if not hashes:
        raise RuntimeError("No OrcaCore packages restored")
    (out / "packages.json").write_text(json.dumps(hashes, sort_keys=True, indent=2) + "\n", encoding="utf-8")
    return env


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    projects = {p.stem: p for p in HERE.glob("*/*.csproj")}
    parser.add_argument("project", choices=sorted(projects))
    parser.add_argument("feed", type=Path)
    parser.add_argument("output", type=Path, help="New directory outside the checkout")
    parser.add_argument("--version", default="0.0.0-phase0")
    options = parser.parse_args()
    feed, out = destination(options.feed, options.output, options.version)
    source = projects[options.project]
    for file in [source, *source.parent.glob("*.cs")]:
        shutil.copyfile(file, out / file.name)
    build(source.stem, feed, out, options.version)
    print(f'Run dotnet "{out / "bin/Release/net10.0" / (source.stem + ".dll")}"')


if __name__ == "__main__":
    main()
