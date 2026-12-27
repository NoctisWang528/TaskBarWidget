"""Exercise inventory semantics using the same pinned sources as the offline build."""
import csv
import hashlib
import io
import json
import re
import runpy
import tempfile
import unittest
from pathlib import Path

from peripheral_compatibility_vigil import _identity_pairs


SCRIPT = Path(__file__).with_name("generate-peripheral-compatibility.py")
GEN = runpy.run_path(str(SCRIPT))
BROWSER = runpy.run_path(str(SCRIPT.with_name("export-peripheral-browser.py")))


class InventoryTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.data = GEN["inventory"]()
        cls.rows = cls.data["devices"]

    def test_older_catalog_and_spreadsheet_contract(self):
        self.assertEqual(self.data["schemaVersion"], 2)
        self.assertEqual(self.data["sourceReceiverRecords"], 262)
        self.assertEqual(self.data["sourceReceiverProtocols"], 99)
        self.assertEqual(self.data["receiverStatusCounts"], {"implemented": 261, "extension": 1})
        labels = GEN["LABELS"].read_text(encoding="utf-8-sig")
        self.assertEqual(hashlib.sha256(labels.encode()).hexdigest(),
                         "63c5480cb6a962685544144d0b701f63f2ddb5b38a5278fdb1713fccbb84906f")
        output = GEN["render"](self.data)
        raw = output["peripheral-compatibility.csv"]
        self.assertTrue(raw.startswith(b"\xef\xbb\xbf"))
        reader = csv.DictReader(io.StringIO(raw.decode("utf-8-sig")))
        self.assertEqual(reader.fieldnames, ["section", "sourceProtocol", "identity", "name", "nativeAdapter",
                                             "status", "hardwareValidated", "hardwareEvidence", "limit"])
        self.assertEqual(list(reader), [{k: str(v) for k, v in row.items()} for row in self.rows])
        self.assertEqual(json.loads(output["peripheral-compatibility.json"]), self.data)

    def test_offline_browser_preserves_all_records_and_only_inert_source_text(self):
        for data in [self.data, {
            "schemaVersion": 2, "devices": [{"name": '</script><script>alert("x")</script>&'}],
            "hardwareChecks": [{"evidence": "测试"}],
        }]:
            page = BROWSER["render"](data)
            block = re.search(r'<script type="application/json" id="inventory">(.*?)</script>', page, re.S)
            self.assertIsNotNone(block)
            self.assertNotIn("<", block[1])
            rendered = json.loads(block[1])
            for row in rendered["devices"] + rendered["hardwareChecks"]:
                row.pop("searchHints")
            self.assertEqual(rendered, {
                "devices": data["devices"], "hardwareChecks": data["hardwareChecks"],
                "vigilWatt": {"rules": data.get("vigilWatt", {}).get("rules", [])}})
            self.assertEqual(page.count("</script>"), 2)
            self.assertIn("default-src 'none'", page)
            self.assertNotIn("__INVENTORY_JSON__", page)
        with self.assertRaises(ValueError):
            BROWSER["render"]({"schemaVersion": 3})

    def test_search_aliases_do_not_change_device_evidence(self):
        def hints(name, **fields):
            return BROWSER["searchable"]({"name": name, **fields})["searchHints"]

        self.assertIn("罗技", hints("Logitech G502 X"))
        self.assertIn("g502x", hints("LOGITECH G５０２ X"))
        self.assertIn("华硕", hints("ROG Azoth X"))
        self.assertIn("夜魔", hints("ROG Azoth X"))
        self.assertNotIn("华硕", hints("Frog"))
        self.assertNotIn("罗技", hints("Receiver", limit="Logitech", hardwareEvidence="Logitech", identity="046D:C547"))
        self.assertNotIn("苹果", hints("Beats Fit Pro", sourceProtocol="apple-ble-proximity"))
        self.assertIn("mchose", hints("迈从鼠标"))
        self.assertNotIn("夜魔", hints("ROG Claymore II", sourceProtocol="rog_azoth_x"))
        elite = next(row for row in self.rows if row["identity"] == "045E:0B05")
        self.assertIn("精英二代", BROWSER["searchable"](elite)["searchHints"])
        self.assertTrue(all("searchHints" not in row for row in self.rows))

    def test_unknown_database_and_invalid_table_are_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            source = Path(tmp) / "input"
            source.write_text('{"database_version":180}', encoding="utf-8")
            with self.assertRaises(ValueError):
                GEN["labels"](source)
            source.write_text('{0x1234, UNKNOWN},', encoding="utf-8")
            with self.assertRaises(ValueError):
                list(GEN["table"](source))

    def test_vendor_and_product_must_be_a_pair(self):
        source = ("CONST USHORT KEYBOARDVID = 0X1234; CONST USHORT KEYBOARDPID = 0X1000; "
                  "CONST USHORT MOUSEVID = 0X5678; CONST USHORT MOUSEPID = 0X2000;")
        self.assertEqual(_identity_pairs([source]), {"1234:1000", "5678:2000"})

    def test_shared_hardware_id_is_not_a_device_or_proof_of_hardware_acceptance(self):
        routes = {}
        for entry in self.rows:
            routes.setdefault(entry["identity"], set()).add(entry["sourceProtocol"])
            self.assertEqual(bool(entry["hardwareEvidence"]), entry["hardwareValidated"])
            if entry["status"] == "identityOnly":
                self.assertFalse(entry["nativeAdapter"])
            if entry["nativeAdapter"] in ("HeadsetControl 4.1.0", "Special::OHub"):
                self.assertEqual(entry["status"], "extension")
            if entry["section"] == "vigil_watt":
                self.assertFalse(entry["hardwareValidated"])
        self.assertTrue({"royuan_mouse", "vigil-lingbao"} <= routes["3151:402D"])
        self.assertIn("rog_omni_keyboard", routes["0B05:1ACE"])
        self.assertNotIn("rog-report3", routes["0B05:1ACE"])
        self.assertIn("vigil-razer-90b", routes["1532:00DF"])
        self.assertNotIn("vigil-razer-90b", routes["1532:00E6"])
        self.assertTrue(any(r["identity"] == "1532:00F1" and r["hardwareValidated"] and
                            "Basilisk V4 Pro" in r["limit"] for r in self.rows))
        self.assertEqual({identity for identity, entries in routes.items() if "xbox_bt" in entries},
                         {"045E:02E0", "045E:02FD", "045E:0B05"})
        self.assertIn("Bluetooth 004C:200D", routes)
        self.assertNotIn("004C:200D", routes)
        self.assertEqual({f["sourceProtocol"] for f in self.data["families"]},
                         {r["sourceProtocol"] for r in self.rows})
        self.assertEqual(len(self.data["vigilWatt"]["rules"]), len(self.data["vigilWatt"]["plugins"]))

    def test_evidence_covers_each_verified_route_with_the_same_connection_limits(self):
        checks = {}
        for case in self.data["hardwareChecks"]:
            self.assertTrue(case["hardwareValidated"] and case["evidence"].strip())
            if "identity" not in case:
                continue  # System properties can lack a USB identifier.
            for identity in case["identity"].split(" / "):
                key = case["source"], identity
                self.assertNotIn(key, checks)
                checks[key] = case["evidence"]
        verified = {(row["sourceProtocol"], row["identity"]): row["hardwareEvidence"]
                    for row in self.rows if row["hardwareValidated"]}
        self.assertEqual(verified, checks)
        self.assertIn(("blackshark_v2_hs", "1532:0565"), verified)
        self.assertEqual(checks["rog_azoth_x", "0B05:1A83"], checks["rog_azoth_x", "0B05:1A85"])

    def test_generated_tables_cover_admitted_profiles(self):
        by_adapter = {(r["nativeAdapter"], r["identity"]) for r in self.rows}
        for module, protocol, identity in GEN["native_routes"]():
            self.assertIn((module, identity), by_adapter, protocol)
        for identity in GEN["headset_profiles"]():
            self.assertIn(("HeadsetControl 4.1.0", identity), by_adapter)
        self.assertGreaterEqual(len(list(GEN["rapoo_profiles"]())), 182)
        self.assertGreaterEqual(len(list(GEN["apple_profiles"]())), 23)


if __name__ == "__main__":
    unittest.main()
