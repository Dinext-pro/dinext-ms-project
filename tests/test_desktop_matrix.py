import unittest
from itertools import product

from tools.verify_desktop_matrix import verify


def evidence(writer, reader):
    return {
        "protocolVersion": 1,
        "writer": {
            "edition": writer, "version": "16.0", "build": "17425.20146",
            "architecture": "x64", "editionConfirmed": True,
        },
        "reader": {
            "edition": reader, "version": "16.0", "build": "17932.20162",
            "architecture": "x86", "editionConfirmed": True,
        },
        "sourceSha256": {2019: "a", 2021: "b", 2024: "c"}[writer] * 64,
        "nativeFormat": "MSProject.MPP",
        "initialSuccessorStart": "2027-03-09T09:00:00",
        "reopenedSuccessorStart": "2027-03-10T09:00:00",
        "reopenedDurationMinutes": 960,
        "cleanDesktopConfirmed": True,
        "noRecoveryOrConversionConfirmed": True,
    }


class DesktopMatrixTests(unittest.TestCase):
    def setUp(self):
        self.reports = [evidence(*pair) for pair in product((2019, 2021, 2024), repeat=2)]

    def test_all_nine_pairs_pass(self):
        self.assertEqual(verify(self.reports), [])

    def test_first_edition_can_be_verified_on_its_own(self):
        self.assertEqual(verify([evidence(2019, 2019)], edition=2019), [])

    def test_single_edition_check_rejects_other_pairs(self):
        self.assertTrue(verify([evidence(2019, 2019), evidence(2019, 2024)], edition=2019))

    def test_first_edition_is_required_in_the_full_matrix(self):
        two_editions = [evidence(*pair) for pair in product((2021, 2024), repeat=2)]
        errors = verify(two_editions)
        self.assertIn("Missing pair 2019 → 2019", errors)
        self.assertIn("Missing pair 2019 → 2024", errors)
        self.assertIn("Missing pair 2024 → 2019", errors)

    def test_missing_pair_is_not_a_passing_matrix(self):
        self.assertEqual(verify(self.reports[:-1]), ["Missing pair 2024 → 2024"])

    def test_automatic_claim_cannot_replace_observation_of_clean_desktop(self):
        self.reports[0]["noRecoveryOrConversionConfirmed"] = False
        self.assertIn("2019 → 2019: recovery/conversion observation missing", verify(self.reports))

    def test_reader_must_receive_same_binary_as_other_reader(self):
        self.reports[1]["sourceSha256"] = "c" * 64
        self.assertIn("2019: source SHA-256 differs between readers", verify(self.reports))

    def test_opening_without_verified_recalculation_is_not_a_pass(self):
        self.reports[0]["reopenedSuccessorStart"] = self.reports[0]["initialSuccessorStart"]
        self.assertIn("2019 → 2019: changed dates did not survive reopening", verify(self.reports))

    def test_duplicate_does_not_stand_in_for_missing_pair(self):
        self.reports[-1] = self.reports[0].copy()
        errors = verify(self.reports)
        self.assertIn("Duplicate pair 2019 → 2019", errors)
        self.assertIn("Missing pair 2024 → 2024", errors)

    def test_non_native_read_format_fails(self):
        self.reports[0]["nativeFormat"] = "MSProject.XML"
        self.assertIn("2019 → 2019: source was not opened as MPP", verify(self.reports))

    def test_missing_edition_confirmation_and_executable_bitness_do_not_count(self):
        self.reports[0]["writer"]["editionConfirmed"] = False
        self.reports[1]["reader"].pop("architecture")
        self.assertIn("Missing or unsupported Desktop edition, version, build or architecture", verify(self.reports))
        self.assertIn("Missing pair 2019 → 2019", verify(self.reports))
        self.assertIn("Missing pair 2019 → 2021", verify(self.reports))
