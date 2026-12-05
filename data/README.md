# Navigation inputs

The default build creates four gzip-compressed JSON resources from the original synthetic data in [sample.json](sample.json). The sample map name, `cs2gg_example`, is reserved for the fixture.

To use real maps, give `scripts/build.py --data-dir` a directory containing:

| Filename | Required structure |
| --- | --- |
| `navigation-meshes.json.gz` | A map-name object. Each value is an array of `[areaId, outgoingAreaIds, polygonXYZ]` rows. |
| `navigation-ladders.json.gz` | A map-name object. Each value is an array of directed `[fromAreaId, toAreaId]` links. Use an empty array if there are no ladders. |
| `cs2-parkour-coordinates.json.gz` | A `maps` object with matching map keys, plus a `m1xerLocalMarkers.markers` array. Each map has `workshop.alignment`, `workshop.checkpoints`, and `candidateTransitions`. Recorded demos and authored trials are optional. |
| `cs2-bot-jump-offline-screening.json.gz` | A `maps` object with a `selected` array per map. Use empty arrays if you have no reviewed demo jump entries. |

The [catalog reader](../bridge/PlatformJumpCatalog.cs) defines the full format. The [ladder extraction utility](../scripts/extract-aim-nav-ladders.py) derives ladder links from a matching set of locally supplied NAV files. Upstream research used the [awpy-data NAV release](https://github.com/pnxenopoulos/awpy-data/releases/tag/2000940), [Movement Hub](https://steamcommunity.com/sharedfiles/filedetails/?id=3355497176), other workshop checkpoints, and DEMO-derived jump observations. Those inputs have their own provenance and terms. The public source preview includes the synthetic fixture.
