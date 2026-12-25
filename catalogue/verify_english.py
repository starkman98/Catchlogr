"""Audit the curated English supplement against saved Special:EntityData JSON."""
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent


def single_value(entity, prop):
    claims = entity["claims"][prop]
    values = [c["mainsnak"]["datavalue"]["value"] for c in claims if c["rank"] != "deprecated"]
    if len(values) != 1:
        raise ValueError(f"{entity['id']} needs exactly one active {prop}")
    return values[0]


def verify(row, folder):
    item = row["item"]
    entity = json.loads((folder / f"{item}.json").read_bytes())["entities"][item]
    actual = (entity["id"], entity["lastrevid"], single_value(entity, "P105")["id"],
              single_value(entity, "P1939"), single_value(entity, "P225"))
    expected = (item, row["revision"], "Q7432", row["taxon"].split(":")[-1], row["scientific"])
    if actual != expected:
        raise ValueError(f"Identity or revision mismatch for {item}")
    terms = {"label": [entity["labels"]["en"]], "alias": entity["aliases"].get("en", [])}
    if row["term"] not in [value["value"] for value in terms[row["field"]]]:
        raise ValueError(f"Missing approved English term for {item}")


if __name__ == "__main__":
    for record in json.loads((ROOT / "inputs/english-v1.json").read_bytes()):
        verify(record, Path(sys.argv[1]))
        print(record["item"], record["revision"], record["term"])
