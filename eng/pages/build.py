"""Build from the Release solution into an empty staging directory."""
import json
from pathlib import Path
import re
import shutil
import subprocess
import sys

from check_links import verify

root = Path(__file__).resolve().parents[2]
stage = Path(sys.argv[1]).resolve()
stage.mkdir(parents=True, exist_ok=False)
guides = stage / "guides"
guides.mkdir()
source = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=root, text=True).strip()
base = "https://github.com/dekrevedko/Workflow-orca"
pages = {
    "quickstart": ("First workflow", "docs/developers/README.md"),
    "examples": ("Examples", "docs/developers/examples.md"),
    "workflows": ("Business workflows", "docs/developers/real-world.md"),
    "postgres-jobs": ("Run a PostgreSQL job", "samples/OrcaCore.Examples/PostgreSql/README.md"),
    "durable": ("Durable workflows", "docs/developers/durable.md"),
    "durable-worker": ("Durable worker settings", "docs/developers/durable-worker.md"),
    "troubleshooting": ("Troubleshooting", "docs/wiki/Troubleshooting.md"),
    "verification": ("Engine verification", "docs/releases/1.0.0-rc.1/verification.md"),
    "methods": ("Reading results", "docs/wiki/Verification.md"),
    "candidate": ("Published RC1 and evidence", "docs/releases/1.0.0-rc.1/README.md"),
    "compatibility": ("Support and API freeze", "docs/releases/1.0.0-rc.1/compatibility.md"),
    "migration": ("Migration to the 1.0 line", "docs/migration-to-1.0.md"),
    "operations": ("Operations", "docs/releases/1.0.0-rc.1/operations.md"),
}
local = {file: name + ".md" for name, (_, file) in pages.items()}


def rewrite(match):
    link = match[1]
    if link.startswith(("https://", "#")):
        return match[0]
    path, sep, anchor = link.partition("#")
    target = (doc.parent / path).resolve(strict=True)
    relative = target.relative_to(root).as_posix()
    kind = "tree" if target.is_dir() else "blob"
    url = local.get(relative, f"{base}/{kind}/{source}/{relative}")
    return "](" + url + sep + anchor + ")"


def write(path, text):
    (stage / path).write_text(text, encoding="utf-8", newline="\n")


# Include the individual guides in search and link them from the business index.
# Code links still point at the exact commit used to build the site.
examples = root / "samples/OrcaCore.Examples"
for group in ("Basics", "RealWorld", "PostgreSql"):
    for readme in sorted((examples / group).glob("*/README.md")):
        local[readme.relative_to(root).as_posix()] = f"example-{group.lower()}-{readme.parent.name}.md"

for file, page in local.items():
    doc = root / file
    write(f"guides/{page}", re.sub(r"\]\(([^)]+)\)", rewrite, doc.read_text(encoding="utf-8")))
shutil.copy(root / "eng/pages/preview.md", guides)
shutil.copy(root / "eng/pages/index.md", stage)
shutil.copytree(root / "eng/pages/template", stage / "template")
write("toc.yml", """- name: Home
  href: index.md
- name: Guides
  href: guides/
  homepage: guides/quickstart.md
- name: API reference
  href: api/
  homepage: api/index.md
""")
write("guides/toc.yml", "- name: RC1 installation\n  href: preview.md\n" +
      "".join(f"- name: {title}\n  href: {name}.md\n" for name, (title, _) in pages.items()))
fixture = root / "tests/OrcaCore.DeveloperSurface.Guards"
manifest = json.loads((fixture / "Fixtures/v1-public-contract.json").read_text(encoding="utf-8"))
lib = stage / "lib"
lib.mkdir()
for package in manifest["packages"]:
    shutil.copy(fixture / "bin/Release/net10.0" / (package["id"] + ".dll"), lib)
if len(list(lib.glob("*.dll"))) != 12:
    raise RuntimeError("Expected exactly twelve release assemblies.")
# Supply the resolved third-party dependencies for reflection without documenting them.
for dependency in (fixture / "bin/Release/net10.0").glob("*.dll"):
    if not dependency.name.startswith("OrcaCore"):
        shutil.copy(dependency, lib)
config = {
    "metadata": [{"src": [{"files": ["lib/OrcaCore*.dll"]}], "dest": "api"}],
    "build": {
        "content": [{"files": ["index.md", "toc.yml", "guides/**", "api/**.yml", "api/index.md"]}],
        "output": "_site",
        "template": ["default", "modern", "template"],
        "globalMetadata": {
            "_appName": "OrcaCore", "_appTitle": "OrcaCore - .NET workflows",
            "_enableSearch": True, "_disableContribution": True,
            "_appFooter": f'<a href="{base}/tree/{source}">OrcaCore {source[:8]}</a> | Apache 2.0'
        },
    },
}
write("docfx.json", json.dumps(config, indent=2))
tool = sys.argv[2] if len(sys.argv) > 2 else "docfx"
subprocess.run([tool, "metadata", "docfx.json", "--warningsAsErrors"], cwd=stage, check=True)
write("api/index.md", """# API reference

Choose a namespace from the sidebar or search for a type. Start with
[the examples](../guides/examples.md) for workflows, typed output and DAG hosting.
These pages describe the compiled source at the revision in the footer.
The [compatibility policy](../guides/compatibility.md) distinguishes application,
provider and internal surfaces.
""")
subprocess.run([tool, "build", "docfx.json", "--warningsAsErrors"], cwd=stage, check=True)
site = stage / "_site"
for name in ["index.html", "api/index.html", "index.json", "public/main.css",
             "guides/preview.html", *(f"guides/{Path(page).stem}.html" for page in local.values())]:
    if not (site / name).is_file():
        raise RuntimeError(f"Missing {name}")
if len(list((site / "api").glob("*.html"))) < 100:
    raise RuntimeError("API extraction incomplete")
verify(site)
