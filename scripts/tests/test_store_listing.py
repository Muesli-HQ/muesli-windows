"""Offline coverage for Store listing validation, diffing and delivery."""
import copy
import json
import os
import struct
import sys
import tempfile
import unittest
import zipfile
import zlib
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import store_listing as content
import store_submission as store


def png(width, height):
    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data))

    header = struct.pack(">IIBBBBB", width, height, 8, 0, 0, 0, 0)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", header) +
            chunk(b"IDAT", zlib.compress(bytes((width + 1) * height))) + chunk(b"IEND", b""))


class ListingTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.fields = {"description": "description.txt", "useReleaseNotes": True}
        self.spec = {"locales": {"en-US": self.fields}}
        (self.root / "description.txt").write_text("New copy")
        self.identity = json.loads(Path("windows-native/store-identity.json").read_text())
        self.app = dict(id=store.PRODUCT, packageIdentityName=self.identity["packageName"],
                        lastPublishedApplicationSubmission={"id": "1"}, hasAdvancedListingPermission=True)
        self.live = dict(id="1", applicationPackages=[dict(fileName="current.msix", version="0.2.2.0",
                         architecture="x64", fileStatus="Uploaded", minimumDirectXVersion="None",
                         minimumSystemRam="None")], trailers=[], listings={
            "en-us": {"baseListing": {"description": "Old", "releaseNotes": "Keep", "images": [
                dict(imageType="Icon", fileStatus="Uploaded", fileName="icon.png"),
                dict(imageType="Screenshot", fileStatus="Uploaded", fileName="old.png")]},
                      "platformOverrides": {"Windows81": {"title": "Keep"}}},
            "fr-fr": {"baseListing": {"description": "Bonjour"}}})
        self.calls = []
        self.upload = self.enterContext(patch.object(store, "upload"))
        self.tamper = lambda draft: None

    def load(self, version=None):
        (self.root / "listing.json").write_text(json.dumps(self.spec))
        return content.load(self.root, version)

    def api(self, path, method="GET", body=None):
        self.calls.append((method, path))
        if path == "":
            return self.app
        if path == "/submissions/1":
            return self.live
        if path == "/submissions":
            return dict(copy.deepcopy(self.live), id="2", fileUploadUrl="url", status="PendingCommit")
        if method == "PUT":
            self.saved = copy.deepcopy(body)
            return body
        if method == "GET":
            self.tamper(self.saved)
            return self.saved
        self.assertEqual((method, path), ("POST", "/submissions/2/commit"))

    def media(self):
        (self.root / "shot.png").write_bytes(png(1500, 900))
        self.fields["images"] = {"Screenshot": [{"file": "shot.png", "caption": "Show notes"}]}

    def test_preview_and_unchanged_submit_do_not_write(self):
        before = copy.deepcopy(self.live)
        store.submit(self.api, self.identity, "listing-preview", listing=self.load())
        self.assertEqual(before, self.live)
        (self.root / "description.txt").write_text("Old")
        store.submit(self.api, self.identity, "listing-submit", listing=self.load())
        self.assertEqual(self.calls, [("GET", ""), ("GET", "/submissions/1")] * 2)
        self.upload.assert_not_called()

    def test_copy_only_preserves_packages_notes_images_and_overrides(self):
        self.fields.update(features=["Dictate"], keywords=["notes"])
        store.submit(self.api, self.identity, "listing-submit", listing=self.load())
        self.assertEqual(self.live["applicationPackages"], self.saved["applicationPackages"])
        expected = copy.deepcopy(self.live["listings"])
        expected["en-us"]["baseListing"].update(description="New copy", features=["Dictate"], keywords=["notes"])
        self.assertEqual(self.saved["listings"], expected)
        self.assertEqual(self.saved["targetPublishMode"], "Manual")
        self.assertEqual(self.calls[-2:], [("GET", "/submissions/2"), ("POST", "/submissions/2/commit")])
        self.upload.assert_not_called()

    def test_only_changed_media_uploaded_and_draft_not_committed(self):
        self.media()
        listing = self.load()
        store.submit(self.api, self.identity, "listing-draft", listing=listing)
        self.assertEqual(self.calls[-1], ("GET", "/submissions/2"))
        self.upload.assert_called_once_with("url", listing.files)
        images = self.saved["listings"]["en-us"]["baseListing"]["images"]
        self.assertEqual([x["fileStatus"] for x in images], ["Uploaded", "PendingDelete", "PendingUpload"])
        self.assertEqual(images[-1]["description"], "Show notes")
        self.assertEqual(self.live["applicationPackages"], self.saved["applicationPackages"])
        images[-1]["fileStatus"] = "Uploaded"
        self.fields["images"]["Screenshot"][0]["caption"] = "Edited"
        plan = content.apply(self.saved, self.load())
        self.assertEqual(plan.changes, ["en-us.Screenshot"])
        self.assertFalse(plan.files)

    def test_combined_release_shares_one_upload(self):
        self.media()
        listing = self.load("0.2.2")
        store.submit(self.api, self.identity, "submit", Path("new.msix"), "0.2.3", listing)
        self.upload.assert_called_once_with("url", {**listing.files, "new.msix": Path("new.msix")})
        notes = self.saved["listings"]["en-us"]["baseListing"]["releaseNotes"]
        self.assertIn("Keep your library", notes)
        self.assertNotIn("**", notes)
        self.assertEqual(self.calls[-1], ("POST", "/submissions/2/commit"))

    def test_preserve_pending_submission_and_require_identity(self):
        for key in ("pendingApplicationSubmission", "packageIdentityName"):
            with patch.dict(self.app, {key: "conflict"}), self.assertRaises(ValueError):
                store.submit(self.api, self.identity, "listing-submit", listing=self.load())
        self.assertTrue(all(method == "GET" for method, _ in self.calls))

    def test_readback_drift_blocks_commit(self):
        for change in (lambda d: d.update(targetPublishMode="Immediate"),
                       lambda d: d["applicationPackages"][0].update(version="1.0.0.0"),
                       lambda d: d["listings"]["en-us"]["baseListing"].update(description="Lost")):
            self.tamper = change
            with self.assertRaises(ValueError):
                store.submit(self.api, self.identity, "listing-submit", listing=self.load())
            self.assertEqual(self.calls[-1], ("GET", "/submissions/2"))

    def test_bad_content_fails_before_submission(self):
        for value in ({"keywords": ["x"] * 8}, {"features": ["x" * 201]},
                      {"description": "../outside.txt"}, {"description": "/tmp/outside.txt"},
                      {"images": {"Screenshot": []}}, {"privacyPolicy": "unexpected"}):
            with patch.dict(self.fields, value), self.assertRaises(ValueError):
                self.load()
        with patch.dict(self.spec["locales"], {"en-us": {}}), self.assertRaises(ValueError):
            self.load()
        with patch.dict(self.spec["locales"], {"es-ES": {"keywords": ["voz"]}}), self.assertRaises(ValueError):
            store.submit(self.api, self.identity, "listing-submit", listing=self.load())
        self.assertTrue(all(method == "GET" for method, _ in self.calls))

    def test_corrupt_wrong_size_or_duplicate_media(self):
        self.media()
        for data in (b"invalid", png(300, 300), png(1500, 900)[:-2]):
            (self.root / "shot.png").write_bytes(data)
            with self.assertRaises(ValueError):
                self.load()
        self.media()
        self.fields["images"]["Screenshot"] *= 2
        with self.assertRaises(ValueError):
            self.load()

    def test_localized_fields_and_branding(self):
        self.spec["locales"]["fr-FR"] = {"features": ["Notes de réunion"]}
        (self.root / "icon.png").write_bytes(png(300, 300))
        (self.root / "hero.png").write_bytes(png(1920, 1080))
        self.fields["images"] = {"Icon": [{"file": "icon.png"}],
                                 "PromotionalArt16x9": [{"file": "hero.png"}]}
        listing = self.load()
        store.submit(self.api, self.identity, "listing-draft", listing=listing)
        self.assertEqual(self.saved["listings"]["fr-fr"]["baseListing"],
                         {"description": "Bonjour", "features": ["Notes de réunion"]})
        self.assertIn(self.live["listings"]["en-us"]["baseListing"]["images"][1],
                      self.saved["listings"]["en-us"]["baseListing"]["images"])
        self.upload.assert_called_once_with("url", listing.files)

    def test_listing_only_rejects_package_and_unrecognized_mode(self):
        for mode in ("listing-submit", "listing-typo"):
            with self.assertRaises(ValueError):
                store.submit(self.api, self.identity, mode, Path("app.msix"), "0.2.3", self.load())
        self.assertFalse(self.calls)

    def test_listing_upload_failure_preserves_draft(self):
        self.media()
        self.upload.side_effect = TimeoutError
        with self.assertRaises(TimeoutError):
            store.submit(self.api, self.identity, "listing-submit", listing=self.load())
        self.assertEqual(self.calls[-1], ("PUT", "/submissions/2"))

    def test_localized_trailer_requires_permission_and_is_idempotent(self):
        (self.root / "clip.mp4").write_bytes(b"offline")
        (self.root / "thumb.png").write_bytes(png(1920, 1080))
        self.spec["trailers"] = [{"file": "clip.mp4", "locales": {
            "en-US": {"title": "Demo", "thumbnail": "thumb.png"}}}]
        with patch.object(content.subprocess, "check_output", return_value=b"1920,1080"):
            listing = self.load()
        with patch.dict(self.app, hasAdvancedListingPermission=False), self.assertRaises(ValueError):
            store.submit(self.api, self.identity, "listing-submit", listing=listing)
        self.assertTrue(all(method == "GET" for method, _ in self.calls))
        store.submit(self.api, self.identity, "listing-draft", listing=listing)
        self.upload.assert_called_once_with("url", listing.files)
        self.assertFalse(content.apply(self.saved, listing).changes)

    def test_listing_entry_point_skips_package_verification(self):
        env = dict(GITHUB_REF="refs/heads/main", GITHUB_EVENT_NAME="workflow_dispatch",
                   GITHUB_REPOSITORY="Muesli-HQ/muesli-windows", STORE_SUBMISSION="listing-preview")
        with patch.dict(os.environ, env, clear=True), patch.object(content, "load", return_value=self.load()), \
                patch.object(store, "verified_package") as verify, \
                patch.object(store, "access_token", return_value="test"), \
                patch.object(store, "request", side_effect=[self.app, self.live]) as request:
            store.main()
            verify.assert_not_called()
            self.assertEqual([call.args[1] for call in request.call_args_list], ["GET", "GET"])


class ArchiveTests(unittest.TestCase):
    def test_one_zip_with_named_files(self):
        def inspect(url, method, data, headers):
            self.assertEqual(method, "PUT")
            self.assertEqual(data.tell(), 0)
            with zipfile.ZipFile(data) as archive:
                self.assertEqual(archive.namelist(), ["a.png", "b.msix"])
                self.assertEqual(archive.read("a.png"), b"one")
                self.assertEqual(archive.read("b.msix"), b"two")

        with tempfile.TemporaryDirectory() as tmp, patch.object(store, "request", inspect):
            files = {"a.png": Path(tmp, "a"), "b.msix": Path(tmp, "b")}
            files["a.png"].write_bytes(b"one")
            files["b.msix"].write_bytes(b"two")
            store.upload("https://example.blob.core.windows.net/upload?test=1", files)
