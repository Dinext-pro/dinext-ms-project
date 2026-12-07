import json
import unittest
from pathlib import Path

from dinext_msproject.exchange import ExchangeError, _digest
from dinext_msproject.rules import catalog_lookup, evaluate_rules

VECTORS = json.loads((Path(__file__).parent / "data" / "profile-rule-vectors.json").read_text(encoding="utf-8"))


class ProfileRuleTests(unittest.TestCase):
    def test_shared_rule_evaluation_vectors(self):
        for item in VECTORS["validation"]:
            with self.subTest(case=item["case"]):
                self.assertEqual(
                    evaluate_rules(VECTORS["rules"], item["values"], online=item["online"]), item["expected"]
                )

    def test_unsupported_rule_version_blocks(self):
        rule = {**VECTORS["rules"][0], "version": 2}
        self.assertEqual(
            evaluate_rules([rule], {}, online=True),
            [{"id": "milestone-zone", "field": "task.zone", "severity": "block", "code": "unsupported_rule"}],
        )

    def test_shared_catalog_lookup_vectors(self):
        for item in VECTORS["catalogLookup"]:
            with self.subTest(case=item):
                options = {"import_to_dinext": item["direction"] == "import"}
                entries = item.get("entries", VECTORS["catalogEntries"])
                if item["code"]:
                    with self.assertRaisesRegex(ExchangeError, item["code"]):
                        catalog_lookup(entries, item["value"], **options)
                else:
                    self.assertEqual(catalog_lookup(entries, item["value"], **options), item["expected"])

    def test_shared_catalog_versions_match_the_server_digest(self):
        for item in VECTORS["catalogVersions"]:
            with self.subTest(case=item["case"]):
                self.assertEqual(_digest(item["entries"]), item["version"])
