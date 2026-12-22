"""Only the published, intact Windows installer is available for download."""

import hashlib
import json
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
from unittest.mock import patch

try:
    import frappe
except ImportError:
    frappe = None


@unittest.skipUnless(frappe is not None, "requires Frappe")
class TestProjectAddInMenu(unittest.TestCase):
    def test_download_menu_uses_only_the_site_setting(self):
        from dinext_msproject import boot

        cases = [({}, False)] + [
            ({"ms_project_show_addin_download": raw}, enabled)
            for raw, enabled in ((False, False), ("0", False), ("invalid", False), (True, True), ("1", True))
        ]
        for conf, enabled in cases:
            with self.subTest(conf=conf):
                bootinfo = SimpleNamespace()
                with patch.object(boot, "frappe", SimpleNamespace(conf=conf)):
                    boot.extend_bootinfo(bootinfo)
                self.assertIs(bootinfo.dinext_msproject_show_addin_download, enabled)


@unittest.skipUnless(frappe is not None, "requires Frappe")
class TestProjectAddInRelease(unittest.TestCase):
    def setUp(self):
        from dinext_msproject.api.addin_release import download

        if not hasattr(frappe.local, "flags"):
            frappe.local.flags = frappe._dict(in_test=True)
            self.addCleanup(frappe.destroy)
        self.download = download
        workspace = TemporaryDirectory()
        self.addCleanup(workspace.cleanup)
        self.site_path = Path(workspace.name)
        self.release_folder = self.site_path / "private" / "dinext_msproject" / "add-in"
        self.release_folder.mkdir(parents=True)
        self.release = self.release_folder / "release.json"
        self.installer = self.release_folder / "Dinext-Project-AddIn-0.1.2.exe"
        self.content = b"Signed installer fixture"
        site_path = patch.object(frappe, "get_site_path", side_effect=self.site_path.joinpath)
        site_path.start()
        self.addCleanup(site_path.stop)

    def publish(self, **overrides):
        metadata = {"version": "0.1.2", "sha256": hashlib.sha256(self.content).hexdigest(), **overrides}
        self.release.write_text(json.dumps(metadata), encoding="utf-8")
        self.installer.write_bytes(self.content)

    def test_download_matches_the_published_installer(self):
        self.publish()
        response = self.download()
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.data, self.content)
        self.assertEqual(response.headers["Content-Disposition"], 'attachment; filename="Dinext-Project-AddIn-0.1.2.exe"')
        self.assertEqual(response.headers["Cache-Control"], "private, no-store")

    def test_legacy_edition_package_is_not_offered_under_the_universal_command(self):
        self.publish()
        self.installer.rename(self.release_folder / "Dinext-Project-2019-0.1.2.exe")
        self.assertEqual(self.download().status_code, 404)

    def test_installer_is_withheld_until_published(self):
        self.installer.write_bytes(self.content)
        self.assertEqual(self.download().status_code, 404)

    def test_installer_is_withheld_if_contents_change(self):
        self.publish()
        self.installer.write_bytes(b"Different installer")
        self.assertEqual(self.download().status_code, 404)

    def test_invalid_or_incomplete_release_is_unavailable(self):
        for metadata in ("{", "[]", '{"version":"../0.1.2","sha256":"' + "a" * 64 + '"}'):
            with self.subTest(metadata=metadata):
                self.release.write_text(metadata, encoding="utf-8")
                self.assertEqual(self.download().status_code, 404)
        self.publish()
        self.installer.unlink()
        self.assertEqual(self.download().status_code, 404)
