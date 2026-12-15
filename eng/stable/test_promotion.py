import json
from pathlib import Path
import tempfile
import unittest
from zipfile import ZipFile

import promote
import verify_nuget


class PromotionTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)
        self.build = dict(source="a"*40, tree="b"*40, archiveSha256="c"*64, run=42, artifact=52)
        self.run = dict(id=42, repository={"full_name": promote.REPO}, path=promote.WORKFLOW,
                        event="workflow_dispatch", head_branch="master", head_sha="a"*40,
                        status="completed", conclusion="success", run_attempt=1)
        self.artifact = dict(id=52, name="orcacore-packages", expired=False, digest="sha256:" + "c"*64,
                             workflow_run=dict(id=42, head_sha="a"*40))
        names = ["ci / build + unit tests", "ci / container + integration tests", "ci / pack + clean consumer",
                 "One exact candidate feed", "Six native cells bind the same source and packages"]
        names.extend(f"Native {host} {flavor}" for host in ("windows-2025", "ubuntu-24.04")
                     for flavor in ("jit", "trimmed", "aot"))
        self.jobs = dict(total_count=len(names), jobs=[dict(name=n, status="completed", conclusion="success")
                                                       for n in names])

    def test_only_original_successful_master_qualification(self):
        promote.check_origin(self.build, self.run, self.artifact, self.jobs)
        for field, value in dict(head_branch="topic", head_sha="b"*40, run_attempt=2, path="other",
                                 event="push", conclusion="failure", id=41).items():
            with self.subTest(field=field), self.assertRaises(ValueError):
                promote.check_origin(self.build, {**self.run, field: value}, self.artifact, self.jobs)
        for field, value in dict(expired=True, name="other", id=51, digest="sha256:"+"d"*64,
                                 workflow_run={"id": 41}).items():
            with self.subTest(field=field), self.assertRaises(ValueError):
                promote.check_origin(self.build, self.run, {**self.artifact, field: value}, self.jobs)

    def test_each_ci_and_native_cell_is_required(self):
        for job in self.jobs["jobs"]:
            job["conclusion"] = "skipped"
            with self.subTest(job=job["name"]), self.assertRaises(ValueError):
                promote.check_origin(self.build, self.run, self.artifact, self.jobs)
            job["conclusion"] = "success"

    def test_approval_pins_review_notes_build_and_manifest(self):
        (self.root / "build.json").write_text(json.dumps(self.build))
        for name in ("independent-review.md", "release-notes.md", "SHA256SUMS"):
            (self.root / name).write_text(name)
        hashes = {f.name: promote.sha(f) for f in self.root.iterdir()}
        decision = self.root / "promotion.json"
        decision.write_text(json.dumps(dict(version="1.0.0", decision="approved", sha256=hashes)))
        digest = promote.sha(decision)
        self.assertEqual(self.build, promote.approval(self.root, digest))
        with self.assertRaises(ValueError):
            promote.approval(self.root, "0"*64)
        for name in hashes:
            path = self.root / name
            original = path.read_bytes()
            path.write_bytes(original + b" ")
            with self.subTest(name=name), self.assertRaises(ValueError):
                promote.approval(self.root, digest)
            path.write_bytes(original)
        decision.write_text(decision.read_text().replace("approved", "pending"))
        with self.assertRaises(ValueError):
            promote.approval(self.root, promote.sha(decision))

    def test_no_replacement_manifest_or_tag(self):
        packages = self.root / "packages"
        packages.mkdir()
        for folder in (packages, self.root):
            (folder / "SHA256SUMS").write_bytes(b"manifest")
        promote.check_feed(self.root, packages, self.build, self.build["source"])
        with self.assertRaises(ValueError):
            promote.check_feed(self.root, packages, self.build, "f"*40)
        (packages / "SHA256SUMS").write_bytes(b"another")
        with self.assertRaises(ValueError):
            promote.check_feed(self.root, packages, self.build, self.build["source"])

    def test_wrong_or_incomplete_archive(self):
        archive = self.root / "feed.zip"
        with ZipFile(archive, "w") as feed:
            feed.writestr("unexpected", b"bytes")
        with self.assertRaisesRegex(ValueError, "digest"):
            promote.unpack(self.build, archive, self.root / "packages")
        self.build["archiveSha256"] = promote.sha(archive)
        with self.assertRaisesRegex(ValueError, "inventory"):
            promote.unpack(self.build, archive, self.root / "packages")

    def test_only_repository_signature_can_be_added(self):
        original, signed = self.root / "original", self.root / "signed"
        with ZipFile(original, "w") as package:
            package.writestr("assembly", b"original")
        with ZipFile(signed, "w") as package:
            package.writestr("assembly", b"original")
            package.writestr(".signature.p7s", b"signature")
        verify_nuget.compare(original, signed)
        with self.assertRaises(ValueError):
            verify_nuget.compare(original, original)
        with ZipFile(signed, "w") as package:
            package.writestr("assembly", b"changed")
            package.writestr(".signature.p7s", b"signature")
        with self.assertRaises(ValueError):
            verify_nuget.compare(original, signed)
