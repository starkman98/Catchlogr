"""Rebuild the Swedish fish catalogue from reviewed local inputs."""
from collections import Counter
import csv
import hashlib
import io
import json
from pathlib import Path
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parent
INPUTS = ROOT / "inputs"
ZIP = INPUTS / "dyntaxa-2026-12-14.zip"
DIGEST = "07ef0697d9e26a9a8d12aba7db6a8c3cbb747c808c66ed807afd823126f66def"
ENGLISH = INPUTS / "english-v1.json"
ENGLISH_DIGEST = "895e797b83497422643469e1fcea71fd9c2a4405bf10e5ff94895723c4c8cedd"
CREDIT = (
    "SLU Artdatabanken (2026). Dyntaxa – Swedish taxonomic database. "
    "https://doi.org/10.15468/j43wfc via GBIF / ChecklistBank 2041, version 2026-12-14, "
    "accessed 2026-12-22. Filtered and indexed by Catchlogr. Additional English names from "
    "Wikidata, 14 item revisions checked 2026-12-22. Both datasets CC0 1.0 "
    "(https://creativecommons.org/publicdomain/zero/1.0/). No SLU endorsement."
)
CLASSES = {"Actinopterygii", "Chondrichthyes", "Petromyzontida", "Myxini"}


def rows(archive, name):
    with archive.open(name + ".csv") as raw:
        stream = io.TextIOWrapper(raw, encoding="utf-8-sig", newline="")
        yield from csv.DictReader(stream, delimiter="\t", quoting=csv.QUOTE_NONE)


def validate_identity(row, accepted):
    key = row["taxonId"]
    if key in accepted:
        raise ValueError(f"Duplicate accepted identity {key}")
    if key != row["acceptedNameUsageID"] or not row["scientificName"]:
        raise ValueError(f"Invalid accepted identity {key}")


def accepted_species(fish):
    accepted = {}
    for row in fish:
        if row["taxonomicStatus"] != "accepted":
            continue
        validate_identity(row, accepted)
        accepted[row["taxonId"]] = row["scientificName"]
    if any(row["acceptedNameUsageID"] not in accepted for row in fish):
        raise ValueError("Unresolved scientific name target")
    return accepted


def se_records(archive, accepted):
    distribution = {}
    for row in rows(archive, "SpeciesDistribution"):
        key = row["taxonId"]
        if row["countryCode"] == "SE" and key in accepted:
            if key in distribution:
                raise ValueError(f"Duplicate SE record for {key}")
            distribution[key] = row
    return distribution


def check_coverage(distribution, accepted):
    if distribution.keys() != accepted.keys():
        raise ValueError("Missing SE record")
    counts = Counter(row["occurrenceStatus"] for row in distribution.values())
    if counts != {"present": 153, "irregular": 116, "absent": 106, "doubtful": 2}:
        raise ValueError(f"Unexpected SE coverage {counts}")


def swedish_species(archive, accepted):
    distribution = se_records(archive, accepted)
    check_coverage(distribution, accepted)
    return {
        key: dict(scientific=accepted[key], sv=[], en=[], synonyms=[],
                  occurrenceStatus=row["occurrenceStatus"],
                  establishmentMeans=row["establishmentMeans"])
        for key, row in distribution.items()
        if row["occurrenceStatus"] in {"present", "irregular"}
    }


def add_synonyms(fish, species):
    for row in fish:
        key = row["acceptedNameUsageID"]
        kind = row["taxonomicStatus"]
        if key in species and kind in {"synonym", "heterotypicSynonym", "homotypicSynonym"}:
            species[key]["synonyms"].append(dict(name=row["scientificName"], status=kind))


def add_vernacular(archive, species):
    for row in rows(archive, "VernacularName"):
        key, language = row["taxonId"], row["language"]
        if key in species and language in {"sv", "en"}:
            species[key][language].append(dict(name=row["vernacularName"],
                                               preferred=row["isPreferredName"] == "true"))


def search_index(species):
    index = {}
    for key, entry in sorted(species.items()):
        names = entry["sv"] + entry["en"] + entry["synonyms"]
        terms = {item["name"].strip().casefold() for item in names}
        terms.add(entry["scientific"].strip().casefold())
        for term in terms:
            index.setdefault(term, []).append(key)
    return index


def pinned_bytes(path, digest):
    raw = path.read_bytes()
    if hashlib.sha256(raw).hexdigest() != digest:
        raise ValueError(f"Unreviewed input {path.name}")
    return raw


def add_english(species):
    raw = pinned_bytes(ENGLISH, ENGLISH_DIGEST)
    for row in json.loads(raw):
        entry = species[row["taxon"]]
        if entry["scientific"] != row["scientific"]:
            raise ValueError(f"Scientific name mismatch for {row['taxon']}")
        entry["en"].append(dict(name=row["term"], preferred=False,
                                item=row["item"], revision=row["revision"]))


def fish_species(archive):
    return [r for r in rows(archive, "Taxon")
            if r["class"] in CLASSES and r["taxonRank"] == "species"]


def build():
    with ZipFile(io.BytesIO(pinned_bytes(ZIP, DIGEST))) as archive:
        fish = fish_species(archive)
        species = swedish_species(archive, accepted_species(fish))
        add_synonyms(fish, species)
        add_vernacular(archive, species)
    add_english(species)
    return dict(version="fish-se-v1", species=species, index=search_index(species),
                credit=CREDIT, archiveSha256=DIGEST, supplementSha256=ENGLISH_DIGEST)


def write_catalogue(catalogue):
    data = json.dumps(catalogue, ensure_ascii=False, sort_keys=True, indent=2)
    (ROOT / "fish-se-v1.json").write_bytes((data + "\n").encode())


if __name__ == "__main__":
    write_catalogue(build())
