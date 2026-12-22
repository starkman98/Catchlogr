"""Acceptance checks for the packaged data, independent of the app."""
import json
import shutil
import subprocess
import sys
import tempfile
import unittest
from collections import Counter
from pathlib import Path

ROOT = Path(__file__).resolve().parent
PREFIX = "urn:lsid:dyntaxa.se:Taxon:"


class CatalogueTests(unittest.TestCase):
    def setUp(self):
        self.data = json.loads((ROOT / "fish-se-v1.json").read_bytes())
        self.species = self.data["species"]

    def test_national_scope(self):
        self.assertEqual(len(self.species), 269)
        self.assertEqual(Counter(s["occurrenceStatus"] for s in self.species.values()),
                         {"present": 153, "irregular": 116})
        self.assertEqual(self.species[PREFIX + "206198"]["scientific"], "Perca fluviatilis")
        self.assertEqual(self.species[PREFIX + "206227"]["establishmentMeans"], "introduced")

    def test_aliases_and_exclusions(self):
        index = self.data.get("index", {})
        for term, number in {
            "gös": 206199, "perca lucioperca": 206199, "sander lucioperca": 206199,
            "bäcköring": 100127, "havsöring": 100127, "insjööring": 100127,
            "strömming": 206089, "skarpsill": 206091, "greenland shark": 206259,
            "carassius auratus": 6004146, "acipenser sturio": 249905,
        }.items():
            self.assertEqual(index.get(term), [PREFIX + str(number)], term)
        for excluded in ("coregonus lavaretus", "sebastes marinus", "proterorhinus marmoratus"):
            self.assertNotIn(excluded, index)

    def test_all_ambiguous_names_retain_both_choices(self):
        collisions = {k: v for k, v in self.data["index"].items() if len(v) > 1}
        self.assertEqual(collisions, {
            "fläckrocka": [PREFIX + "232198", PREFIX + "235072"],
            "löja": [PREFIX + "206120", PREFIX + "6000083"],
            "skrubbskädda": [PREFIX + "6039901", PREFIX + "6039902"],
            "vimma": [PREFIX + "206119", PREFIX + "6000083"],
        })

    def test_reviewed_english_only(self):
        index = self.data["index"]
        self.assertEqual(index.get("european perch"), [PREFIX + "206198"])
        self.assertEqual(index["northern pike"], [PREFIX + "206139"])
        self.assertEqual(index["rainbow trout"], [PREFIX + "206227"])
        for term in ("lake trout", "brook trout"):
            self.assertNotIn(PREFIX + "206227", index.get(term, []))
        self.assertEqual(len(index), 924)
        self.assertEqual(sum(map(len, index.values())), 928)

    def test_language_gaps_and_synonym_scope(self):
        missing_sv = {key for key, s in self.species.items() if not s["sv"]}
        self.assertEqual(missing_sv, {PREFIX + "267072", PREFIX + "6330588"})
        self.assertTrue(self.species[PREFIX + "267072"]["en"])
        self.assertFalse(self.species[PREFIX + "6330588"]["en"])
        counts = Counter(s["occurrenceStatus"] for s in self.species.values() if s["en"])
        self.assertEqual(counts, {"present": 24, "irregular": 21})
        statuses = Counter(n["status"] for s in self.species.values() for n in s["synonyms"])
        self.assertEqual(statuses, {"synonym": 236, "homotypicSynonym": 23, "heterotypicSynonym": 18})
        self.assertIn("10.15468/j43wfc", self.data["credit"])

    def test_offline_regeneration_and_pin_rejection(self):
        with tempfile.TemporaryDirectory() as folder:
            work = Path(folder)
            shutil.copytree(ROOT / "inputs", work / "inputs")
            script = shutil.copy(ROOT / "build.py", work)
            output = work / "fish-se-v1.json"
            subprocess.run([sys.executable, script], check=True)
            self.assertEqual(output.read_bytes(), (ROOT / output.name).read_bytes())
            for name in ("english-v1.json", "dyntaxa-2026-12-14.zip"):
                source = work / "inputs" / name
                source.write_bytes(source.read_bytes() + b" ")
                result = subprocess.run([sys.executable, script], capture_output=True)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn(b"Unreviewed", result.stderr)
                self.assertEqual(output.read_bytes(), (ROOT / output.name).read_bytes())
                shutil.copy(ROOT / "inputs" / name, source)
