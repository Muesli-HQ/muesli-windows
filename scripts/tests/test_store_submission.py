"""Offline Partner Center contract tests. No GitHub or Microsoft credentials."""
import copy
import hashlib
import json
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import store_submission as store


class SubmissionTests(unittest.TestCase):
    def setUp(self):
        self.identity = json.loads(Path("windows-native/store-identity.json").read_text())
        self.app = dict(id=store.PRODUCT, packageIdentityName=self.identity["packageName"],
                        publisherName=self.identity["publisher"],
                        packageFamilyName=self.identity["packageFamilyName"],
                        lastPublishedApplicationSubmission={"id": "1"})
        self.live = dict(id="1", applicationPackages=[dict(fileStatus="Uploaded", version="0.2.2.0",
                                                  architecture="X64", minimumSystemRam="None",
                                                  minimumDirectXVersion="None")],
                         listings={"en-us": {"description": "unchanged"}})
        self.calls = []
        self.mode = "Manual"
        self.upload = self.enterContext(patch.object(store, "upload"))

    def api(self, path, method="GET", body=None):
        self.calls.append((method, path))
        if path == "":
            return self.app
        if path == "/submissions/1":
            return self.live
        if path == "/submissions":
            return dict(copy.deepcopy(self.live), id="2", fileUploadUrl="upload",
                        targetPublishMode="Immediate", status="PendingCommit")
        if method == "PUT":
            self.saved = body
            return body
        if method == "GET":
            return dict(self.saved, targetPublishMode=self.mode)
        self.assertEqual((method, path), ("POST", "/submissions/2/commit"))

    def deliver(self, mode="submit"):
        store.submit(self.api, self.identity, mode, Path("release.msix"), "0.2.3")

    def test_check_is_read_only(self):
        self.deliver("check")
        self.assertEqual(self.calls, [("GET", ""), ("GET", "/submissions/1")])
        self.upload.assert_not_called()

    def test_missing_family_allows_draft_and_submit(self):
        del self.app["packageFamilyName"]
        for mode in ("draft", "submit"):
            with self.subTest(mode=mode):
                self.calls.clear()
                self.upload.reset_mock()
                self.deliver(mode)
                self.upload.assert_called_once_with("upload", {"release.msix": Path("release.msix")})
                self.assertEqual(self.saved["targetPublishMode"], "Manual")
                expected = [("GET", ""), ("GET", "/submissions/1"), ("POST", "/submissions"),
                            ("PUT", "/submissions/2"), ("GET", "/submissions/2")]
                if mode == "submit":
                    expected.append(("POST", "/submissions/2/commit"))
                self.assertEqual(self.calls, expected)

    def test_missing_package_name_only_allows_check(self):
        del self.app["packageIdentityName"]
        self.deliver("check")
        self.assertEqual(self.calls, [("GET", ""), ("GET", "/submissions/1")])
        for mode in ("draft", "submit"):
            with self.assertRaisesRegex(ValueError, "packageIdentityName"):
                self.deliver(mode)
        self.assertTrue(all(method == "GET" for method, _ in self.calls))
        self.upload.assert_not_called()

    def test_invalid_metadata_stops_before_writes(self):
        original = self.app.copy()
        for mode in ("check", "draft", "submit"):
            for key in ("packageFamilyName", "publisherName", "packageIdentityName"):
                for value in ("different", "", None):
                    with self.subTest(mode=mode, key=key, value=value):
                        self.app = original.copy()
                        del self.app["packageFamilyName"]
                        self.app[key] = value
                        self.calls.clear()
                        with self.assertRaisesRegex(ValueError, key):
                            self.deliver(mode)
                        self.assertEqual(self.calls, [("GET", "")])
        self.upload.assert_not_called()

    def test_missing_family_preserves_pending_submission(self):
        del self.app["packageFamilyName"]
        self.app["pendingApplicationSubmission"] = {"id": "2"}
        with self.assertRaisesRegex(ValueError, "Existing submission"):
            self.deliver()
        self.assertEqual(self.calls, [("GET", ""), ("GET", "/submissions/1")])
        self.upload.assert_not_called()

    def test_wrong_msix_publisher_rejected_even_with_matching_hash(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            package = root / "Muesli.Windows.WinUI_0.2.3_x64.msix"
            with zipfile.ZipFile(package, "w") as archive:
                archive.writestr("AppxManifest.xml",
                                 f'<Package><Identity Name="{self.identity["packageName"]}" '
                                 'Publisher="CN=wrong" Version="0.2.3.0" '
                                 'ProcessorArchitecture="x64"/></Package>')
            report = dict(storeId=store.PRODUCT, storeIdentity=self.identity, gitHead="test",
                          package=package.name, version="0.2.3.0", unsignedForStoreSubmission=True,
                          productTestsPassed=True, payloadChecksPassed=True,
                          sha256=hashlib.sha256(package.read_bytes()).hexdigest())
            (root / "store-submission-report.json").write_text(json.dumps(report))
            with self.assertRaisesRegex(ValueError, "Store manifest mismatch"):
                store.verified_package(root, self.identity, "test", "0.2.3")

    def test_check_rejects_wrong_submission(self):
        self.live["id"] = "other"
        with self.assertRaises(ValueError):
            self.deliver("check")

    def test_pending_draft_preserved(self):
        self.app["pendingApplicationSubmission"] = {"id": "2"}
        with self.assertRaises(ValueError):
            self.deliver()
        self.assertTrue(all(method == "GET" for method, _ in self.calls))

    def test_wrong_product(self):
        self.app["id"] = "different"
        with self.assertRaises(ValueError):
            self.deliver()
        self.assertEqual(len(self.calls), 1)

    def test_existing_version_or_another_architecture(self):
        for change in (dict(version="0.2.3.0"), dict(version="0.2.2.0", architecture="arm64")):
            self.live["applicationPackages"][0].update(change)
            with self.assertRaises(ValueError):
                self.deliver()
        self.assertTrue(all(method == "GET" for method, _ in self.calls))

    def test_draft(self):
        self.deliver("draft")
        self.upload.assert_called_once_with("upload", {"release.msix": Path("release.msix")})
        self.assertEqual(self.saved["targetPublishMode"], "Manual")
        self.assertEqual(self.saved["listings"], self.live["listings"])
        self.assertEqual([p["fileStatus"] for p in self.saved["applicationPackages"]],
                         ["PendingDelete", "PendingUpload"])
        self.assertEqual(self.calls[-1], ("GET", "/submissions/2"))

    def test_submit_only_after_readback(self):
        self.deliver()
        self.assertEqual(self.calls[-2:], [("GET", "/submissions/2"), ("POST", "/submissions/2/commit")])

    def test_publication_mode_changed(self):
        self.mode = "Immediate"
        with self.assertRaises(ValueError):
            self.deliver()
        self.assertEqual(self.calls[-1], ("GET", "/submissions/2"))

    def test_upload_fails(self):
        self.upload.side_effect = TimeoutError
        with self.assertRaises(TimeoutError):
            self.deliver()
        self.assertEqual(self.calls[-1], ("PUT", "/submissions/2"))


if __name__ == "__main__":
    unittest.main()
