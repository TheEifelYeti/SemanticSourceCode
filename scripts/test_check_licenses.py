import shutil
import tempfile
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path

from check_licenses import ROOT, XUNIT_URL, bom_document, check_native, license_id, prepare_notices


class LicensePolicyTests(unittest.TestCase):
    def test_dirty_publish_directory_is_rejected(self):
        with tempfile.TemporaryDirectory() as temp:
            out = Path(temp)
            (out / "nuget-notices").mkdir()
            with self.assertRaises(ValueError) as error:
                prepare_notices(out)
            self.assertIn("fresh publish directory", str(error.exception))
            shutil.rmtree(out / "nuget-notices")
            self.assertTrue(prepare_notices(out).is_dir())

    def test_sbom_document_is_identified_per_run(self):
        bom = bom_document([{"type": "library", "name": "Demo", "version": "1"}])
        self.assertEqual("CycloneDX", bom["bomFormat"])
        self.assertEqual("1.6", bom["specVersion"])
        self.assertEqual(1, bom["version"])
        self.assertTrue(bom["serialNumber"].startswith("urn:uuid:"))
        self.assertNotEqual(bom["serialNumber"], bom_document([])["serialNumber"])
        self.assertRegex(bom["metadata"]["timestamp"], r"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$")
        self.assertEqual("SemanticSourceCode", bom["metadata"]["component"]["name"])
        self.assertEqual("Demo", bom["components"][0]["name"])

    def test_allowed_expressions(self):
        for expression in ("MIT", "Apache-2.0"):
            meta = ET.fromstring(f'<metadata><license type="expression">{expression}</license></metadata>')
            self.assertEqual(expression, license_id("Demo/1", meta, False))

    def test_unknown_missing_and_file_licenses_require_review(self):
        for item in ("", '<license type="file">MIT</license>',
                     '<license type="expression">MIT OR Unknown</license>'):
            with self.assertRaises(ValueError):
                license_id("Demo/1", ET.fromstring(f"<metadata>{item}</metadata>"), False)

    def test_test_only_policy(self):
        meta = ET.fromstring('<metadata><license type="expression">BSD-3-Clause</license></metadata>')
        self.assertEqual("BSD-3-Clause", license_id("Demo/1", meta, True))
        with self.assertRaises(ValueError):
            license_id("Demo/1", meta, False)

    def test_legacy_exception_is_exact(self):
        meta = ET.fromstring(f"<metadata><licenseUrl>{XUNIT_URL}</licenseUrl></metadata>")
        key = "xunit.abstractions/2.0.3"
        self.assertEqual("Apache-2.0", license_id(key, meta, True))
        for name, test in [(key, False), ("xunit.abstractions/2.0.4", True)]:
            with self.assertRaises(ValueError):
                license_id(name, meta, test)
        meta[0].text = "https://example.invalid"
        with self.assertRaises(ValueError):
            license_id(key, meta, True)

    def test_changed_distribution_files_fail(self):
        with tempfile.TemporaryDirectory() as temp:
            out = Path(temp)
            files = ("LICENSE", "THIRD-PARTY-NOTICES.txt", "vec0.so")
            for name in files:
                shutil.copyfile(ROOT / name, out / name)
            check_native(out)
            for name in files:
                (out / name).write_bytes(b"changed")
                with self.assertRaises(ValueError):
                    check_native(out)
                shutil.copyfile(ROOT / name, out / name)


if __name__ == "__main__":
    unittest.main()
