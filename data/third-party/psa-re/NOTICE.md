# PSA-RE data in PSA Scan

**What:** The ECU reading files under `data/vehicles/citroen-c4-picasso-b78/readings/` are generated
from the PSA-RE project (https://github.com/prototux/PSA-RE), licensed under the Apache License 2.0
(copy in `LICENCE` next to this file).

**Which commit:** `b4f092cdd1f8001bb20d1d11861ddaf6c6c76ef2`

**When:** 2026-12-12

**What was taken:** For the ECU models listed for the Citroën C4 Picasso II (B78, phase 1) in PSA-RE's
`cars/B78.yml`, the readable live and other records (`diag/<architecture>/<node>/<model>/lids/*.yml`
and `dids/*.yml`): identifier, record length, and each value's name, English text, bit position,
type, factor, offset, units and value names. Identification records are kept in a separate list.
Nothing from PSA-RE's `sandbox/` folder is used.

**Changes made:** The YAML was converted to PSA Scan's JSON format by `tools/import-psa-re.py`
(mapping in `tools/psa-re-import.json`): English text only, one reading per value, PSA-RE's `sint`
written as `int`, configuration/write-only/multiplexed/mapped records left out, and only the main
layout of records that list alternative layouts.

**Caveat:** This data is probably derived from manufacturer diagnostic data, though PSA-RE does not
say so. It has not been verified: every reading is marked `verified: false` and shown with a ⚠ in
the app until it is checked on a real car.

The Peugeot development branch also references this revision in its research
profiles under `data/research/vehicles/`. They summarize selected vehicle,
node and addressing metadata for A94 and K0. The offline ECU identification
report follows the documented F0FE field layout for CMM_MD1CS003, DCM62 and
CMM_DCM71. These research definitions have not been verified on either Peugeot.
