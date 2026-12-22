# Swedish fish catalogue v1

[fish-se-v1.json](fish-se-v1.json) is embedded in Application for the picker and API.
The catch form displays its embedded `credit` offline under **Catalogue sources**. Keep the
source ZIP and verification files out of the app.

> SLU Artdatabanken (2026). Dyntaxa – Swedish taxonomic database.
> [Checklist DOI 10.15468/j43wfc](https://doi.org/10.15468/j43wfc) via GBIF /
> ChecklistBank 2041, version 2026-12-14, accessed 2026-12-22. Filtered and
> indexed by Catchlogr. Additional English names from Wikidata, 14 item revisions
> checked 2026-12-22. Both datasets [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/).
> No SLU endorsement.

## Rebuild and check

From the repository root with Python 3.10+ and its standard library, run offline.

```sh
python3 catalogue/build.py
python3 -B -m unittest discover -s catalogue -v
git diff --exit-code -- catalogue/fish-se-v1.json
```

The builder checks both SHA-256 pins before publishing UTF-8 JSON with LF
endings. Tests rebuild in isolation, compare bytes and reject changed inputs.

## Sources and refresh

- [ChecklistBank metadata](https://api.checklistbank.org/dataset/2041)
  showed CC0 and import on 2026-12-20. The [rolling download](https://api.checklistbank.org/dataset/2041/archive)
  is retained as [the original ZIP](inputs/dyntaxa-2026-12-14.zip), including
  the publication date and CC0 dedication in `eml.xml` under `intellectualRights`.
  Preserve the [GBIF acknowledgement](https://www.gbif.org/terms/data-user)
  with published subsets. Only the checklist data is used. No direct SLU API,
  linked works, media or credentials are needed.
- [English supplement v1](inputs/english-v1.json) contains only 14 reviewed
  [Wikidata structured data](https://www.wikidata.org/wiki/Wikidata:Licensing)
  terms, nine labels and five aliases. To repeat the independent check, save
  each [revision response](https://www.wikidata.org/wiki/Wikidata:Data_access)
  from `https://www.wikidata.org/wiki/Special:EntityData/{item}.json?revision={revision}`
  as `{item}.json` in a temporary directory, using the manifest values.
  Run `python3 catalogue/verify_english.py DIRECTORY`. It checks item, revision,
  the exact English field and one nondeprecated claim each for P1939 (Dyntaxa),
  P225 (scientific name) and P105 (species Q7432). The build joins on accepted
  LSID and checks the scientific name. Do not import other aliases.

Changed bytes require a new review. Recheck terms and EML, compare IDs,
occurrence, names, aliases, collisions and gaps, verify each supplement
revision and update the version, pins, checks and credits together. No automatic
refresh. Preserve historical IDs and original text pending verified successor
evidence and explicit resolution.

## Selection and search

The builder reads tab-separated Taxon, SpeciesDistribution and VernacularName
members. Across Actinopterygii, Chondrichthyes, Petromyzontida and Myxini,
377 accepted species self-reference and have one SE record each. Exclude 106
absent and two doubtful species. The remaining records retain establishment
and occurrence, with no habitat split or implication of fishing permission.

| SE status | Species | Native / introduced / uncertain | Swedish | English archive / combined |
| --- | ---: | --- | ---: | --- |
| Present | 153 | 145 / 7 / 1 | 153 | 11 / 24 |
| Irregular | 116 | 96 / 19 / 1 | 114 | 20 / 21 |

For the exact 224 English gaps, filter `species` for empty `en` arrays. Fall
back to Swedish then scientific. Only *Liopsetta glacialis* (267072) and
*Misgurnus nikolskyi* (6330588) lack Swedish. The latter has neither language.
The national list includes inland and coastal examples without claiming
exhaustive habitat coverage.

Use full accepted Taxon LSIDs as keys. The `index` maps trimmed, casefolded
terms to sorted candidate LSIDs, preserving å, ä and ö. It covers both
languages including nonpreferred forms, accepted scientific names and three
synonym types joined by acceptedNameUsageID. Exclude misapplied and partial
synonyms. Supplement terms carry item and revision and have no preferred status.
For example, gös, *Perca lucioperca* and zander all lead to *Sander lucioperca*
(206199). Keep strömming with sill, separate from skarpsill.

The 924 keys yield 928 mappings. Fläckrocka, löja, skrubbskädda and vimma
each have two candidates. Show scientific names and require explicit choice.
Recheck collisions if normalization changes. Never infer identity from legacy text.
