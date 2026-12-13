"""Tests for tools/import-psa-re.py. Run: python3 -m unittest discover tools/tests"""
import importlib.util
import json
import os
import shutil
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
FIXTURE = os.path.join(HERE, "fixtures", "psa-re")
SCRIPT = os.path.join(HERE, "..", "import-psa-re.py")

_spec = importlib.util.spec_from_file_location("import_psa_re", SCRIPT)
conv = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(conv)

CONFIG = {
    "commit": "b4f092cdd1f8001bb20d1d11861ddaf6c6c76ef2",
    "car": "B78",
    "phase": "phase1",
    "modules": {
        "engine": {"node": "CMM", "models": ["TESTECU", "NOTINB78"]},
        "airbag": {"nodeNameContains": "airbag"},
        "bsi": {"node": "BSI", "models": ["NOFOLDER"]},
    },
}

# Keys of data/obd/mode01.json (Task 1 shape).
FILE_KEYS = {"moduleId", "ecuModel", "source", "readings", "identification"}
READING_KEYS = {"id", "name", "group", "service", "identifier", "recordLength", "verified", "notes", "params"}
PARAM_KEYS = {"name", "displayName", "bits", "type", "factor", "offset", "units", "values"}
SNAPSHOT_KEYS = {"id", "name", "service", "identifier", "recordLength", "verified", "selector", "params"}
TYPES = {"uint", "int", "bool", "enum", "bcd", "bytes", "str"}


class ConverterTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.out = tempfile.mkdtemp(prefix="psare-test-")
        cls.summary = conv.convert(FIXTURE, CONFIG, cls.out, check_commit=False)
        path = os.path.join(cls.out, "readings", "engine", "TESTECU.json")
        with open(path, encoding="utf-8") as f:
            cls.engine = json.load(f)
        cls.by_id = {r["id"]: r for r in cls.engine["readings"]}

    @classmethod
    def tearDownClass(cls):
        shutil.rmtree(cls.out, ignore_errors=True)

    def ids_for(self, ident):
        return [i for i in self.by_id if f".{ident}." in i]

    def test_keeps_live_and_other(self):
        self.assertIn("engine.TESTECU.lidC9.ENGINE_SPEED", self.by_id)
        self.assertIn("engine.TESTECU.lidCA.SOOT_MASS", self.by_id)
        self.assertIn("engine.TESTECU.didD401.BATTERY_VOLTAGE", self.by_id)
        r = self.by_id["engine.TESTECU.lidC9.ENGINE_SPEED"]
        self.assertEqual(r["service"], "kwp21")
        self.assertEqual(r["identifier"], "0xC9")
        self.assertEqual(r["recordLength"], 6)
        self.assertEqual(r["name"], "Engine speed")
        p = r["params"][0]
        self.assertEqual((p["bits"], p["factor"], p["offset"], p["units"]), ("1.7-2.0", 0.125, 0, "rpm"))
        d = self.by_id["engine.TESTECU.didD401.BATTERY_VOLTAGE"]
        self.assertEqual((d["service"], d["identifier"]), ("uds22", "0xD401"))
        # all params of a record share identifier and length; one reading per param
        flag = self.by_id["engine.TESTECU.didD401.RAIL_FLAG"]
        self.assertEqual((flag["identifier"], flag["recordLength"]), ("0xD401", 1))
        self.assertEqual(len(flag["params"]), 1)
        # unused params are not readings
        self.assertNotIn("engine.TESTECU.lidC9.RESERVED", self.by_id)

    def test_drops_config_and_mux_and_mapped(self):
        self.assertEqual(self.ids_for("lidC0"), [])   # config
        self.assertEqual(self.ids_for("lid87"), [])   # mux: snapshot list, never readings
        self.assertEqual(self.ids_for("lidA0"), [])   # mux (not 0x87)
        self.assertEqual(self.ids_for("didF190"), [])  # mapped
        self.assertEqual(self.ids_for("lidDA"), [])   # write-only
        self.assertEqual(self.ids_for("lidE0"), [])   # sandbox never read
        s = self.summary["models"]["engine/TESTECU"]
        self.assertEqual(s["skipped-mux"], 1)
        self.assertEqual(s["skipped-mapped"], 1)

    def test_lid87_goes_to_snapshots_with_selector_and_fault_independent_params(self):
        snaps = self.engine["snapshots"]
        self.assertEqual(len(snaps), 1)
        s = snaps[0]
        self.assertEqual(set(s), SNAPSHOT_KEYS)
        self.assertEqual((s["id"], s["service"], s["identifier"], s["recordLength"]),
                         ("engine.TESTECU.lid87", "kwp21", "0x87", 8))
        self.assertIs(s["verified"], False)
        self.assertEqual(s["selector"], "DTC_CODE")
        # selector first; 'mux' params and params another layout reads differently are left out
        self.assertEqual([p["name"] for p in s["params"]], ["DTC_CODE", "COOLANT", "MILEAGE"])
        for p in s["params"]:
            self.assertEqual(set(p), PARAM_KEYS)
        self.assertEqual(s["params"][1]["offset"], -40)
        stats = self.summary["models"]["engine/TESTECU"]
        self.assertEqual(stats["snapshots"], 1)

    def test_files_without_snapshots_have_no_snapshots_key(self):
        path = os.path.join(self.out, "readings", "airbag", "AIRBAG1.json")
        with open(path, encoding="utf-8") as f:
            self.assertNotIn("snapshots", json.load(f))

    def test_identification_goes_to_own_list(self):
        self.assertEqual(self.ids_for("lid80"), [])
        ident = self.engine["identification"]
        self.assertEqual(len(ident), 1)
        self.assertEqual(ident[0]["identifier"], "0x80")
        self.assertEqual(ident[0]["service"], "kwp21")
        self.assertEqual(ident[0]["params"][0]["type"], "str")

    def test_alternatives_note(self):
        r = self.by_id["engine.TESTECU.lidD8.ADDITIVE_LEVEL"]
        self.assertEqual(r["notes"], "PSA-RE lists another layout of these bytes")
        self.assertEqual(r["params"][0]["bits"], "1.7-2.0")  # main layout
        self.assertIsNone(self.by_id["engine.TESTECU.lidC9.ENGINE_SPEED"]["notes"])
        self.assertEqual(self.summary["models"]["engine/TESTECU"]["alternatives-noted"], 1)

    def test_sint_maps_to_int(self):
        p = self.by_id["engine.TESTECU.lidC9.CORRECTION_INJECTOR_FLOW_RATE_CYLINDER_1"]["params"][0]
        self.assertEqual(p["type"], "int")
        self.assertEqual((p["factor"], p["offset"]), (0.1, -50))

    def test_group_rules(self):
        g = {k.split(".", 3)[3]: v["group"] for k, v in self.by_id.items()}
        self.assertEqual(g["SOOT_MASS"], "DPF")
        self.assertEqual(g["ADDITIVE_LEVEL"], "DPF")
        self.assertEqual(g["CORRECTION_INJECTOR_FLOW_RATE_CYLINDER_1"], "Injectors")
        self.assertEqual(g["RAIL_FLAG"], "Injectors")
        self.assertEqual(g["ENGINE_SPEED"], "Other")

    def test_output_loads_shape(self):
        self.assertEqual(set(self.engine), FILE_KEYS | {"snapshots"})
        self.assertEqual(self.engine["moduleId"], "engine")
        self.assertEqual(self.engine["ecuModel"], "TESTECU")
        self.assertEqual(self.engine["source"], "PSA-RE b4f092c diag/AEE2010.ev/CMM/TESTECU")
        for r in self.engine["readings"]:
            self.assertEqual(set(r), READING_KEYS, r["id"])
            self.assertIn(r["service"], {"kwp21", "uds22"})
            for p in r["params"]:
                self.assertEqual(set(p), PARAM_KEYS, r["id"])
                self.assertIn(p["type"], TYPES)
                for k in p["values"]:
                    self.assertRegex(k, r"^[0-9]+$")
        values = self.by_id["engine.TESTECU.lidC9.STATE"]["params"][0]["values"]
        self.assertEqual(values, {"0": "Off", "1": "On"})

    def test_generated_readings_are_unverified(self):
        self.assertTrue(self.engine["readings"])
        for r in self.engine["readings"]:
            self.assertIs(r["verified"], False, r["id"])

    def test_bits_rejected_by_loader_are_dropped_and_counted(self):
        # PSA-RE's '1.7-n' is valid there but Task 1's loader only takes '<b>.<bit>-n.<bit>'
        self.assertEqual(self.ids_for("lidDB"), [])
        self.assertEqual(self.summary["models"]["engine/TESTECU"]["skipped-bits"], 1)

    def test_airbag_node_resolved_by_display_name(self):
        path = os.path.join(self.out, "readings", "airbag", "AIRBAG1.json")
        with open(path, encoding="utf-8") as f:
            data = json.load(f)
        self.assertEqual([r["id"] for r in data["readings"]], ["airbag.AIRBAG1.didD400.CRASH"])
        self.assertEqual(data["source"], "PSA-RE b4f092c diag/AEE2010.full/RBG/AIRBAG1")

    def test_unresolved_mappings_are_reported_not_guessed(self):
        problems = "\n".join(self.summary["problems"])
        self.assertIn("NOTINB78", problems)
        self.assertIn("NOFOLDER", problems)
        self.assertFalse(os.path.exists(os.path.join(self.out, "readings", "bsi")))
        self.assertFalse(os.path.exists(os.path.join(self.out, "readings", "engine", "NOTINB78.json")))

    def test_reading_ids_unique(self):
        ids = [r["id"] for r in self.engine["readings"]]
        self.assertEqual(len(ids), len(set(ids)))


if __name__ == "__main__":
    unittest.main()
