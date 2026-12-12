# PSA Scan – Live data design

Date: 2026-12-12 · Status: draft for Alan's approval · Builds on
`2026-12-03-psa-scan-design.md` (roadmap item "Live data") and the Avalonia app on master (93c476c).

## 1. Intent

Alan wants a **Live data** page for **diagnosing problems** on his 2014 C4 Picasso II (B78) 1.6 HDi:
watch values while a fault happens, record it, and look back over it afterwards. This is the next
build after the Avalonia switch (Alan chose live data ahead of J2534).

He wants all four kinds of reading:

1. **Standard engine basics** – RPM, coolant, boost/MAP, airflow, load, battery voltage and so on (SAE J1979 mode 01).
2. **DPF health** – soot/additive amounts, differential pressure, distance since last regen, regen status, additive level.
3. **Fuelling / injectors** – rail pressure, per-cylinder injector flow corrections, injector classification.
4. **Body / other modules** – BSI, ABS/ESP, gearbox, cluster and the rest.

Success: Alan can plug in his ELM327, open Live data, pick the DPF preset, drive, press Mark when
something happens, and later replay the drive or open it in Excel.

## 2. Where the PSA-specific readings come from (Alan's decision)

Only the standard readings are open knowledge. For the PSA ones, Alan chose **"standard + public
list, marked"** and then **"bundle in our repo"**:

- Source: **PSA-RE** (github.com/prototux/PSA-RE, Apache 2.0, active). It has `cars/B78.yml`
  listing the ECU models fitted to the C4 Picasso II, and per-model diagnostic data under
  `diag/<architecture>.<variant>/<node>/<model>/`: UDS DIDs (`dids/*.yml`, read with 0x22) and
  KWP2000 local IDs (`lids/*.yml`, read with 0x21), each with byte/bit layout, type, factor,
  offset, units and value names.
- Confirmed during research: `EDC17C10_BR2` (Bosch 1.6 HDi engine ECU, req 0x6A8 / resp 0x688,
  KWP-PSA2000 + UDS) has 29 LID records covering DPF soot/additive/differential pressure/regen
  data, rail pressure and injector corrections for cylinders 1–4. `BSI2010` (0x752/0x652) has
  1,272 DIDs, 651 of them `kind: live`. The 1.6 HDi alternative `HDI_SID807_BR2` is also listed.
- Every PSA-RE reading is shown in the app with a ⚠ **unverified** mark until it is checked
  on a real car (section 6.5).
- Known caveat, told to Alan: PSA-RE's data is probably derived from PSA's own diagnostic
  software, though the project does not say so. It is public on GitHub under Apache 2.0, which
  meets Alan's "public GitHub sources" rule. We credit it, include its licence, and keep it in its
  own folder so it can be removed cleanly if ever needed. Apache 2.0 data is compatible with our
  GPL-3.0 code.

## 3. Goals, non-goals, anti-goals

**Goals**
- Live data page: pick readings from any module, live table, graph of up to 4 readings, presets.
- Record a session to a file, with markers; replay it in the app; export it to CSV.
- A converter script that turns pinned PSA-RE data into PSA Scan's own JSON reading files.
- Standard OBD mode 01 readings authored by us from the public SAE J1979 PID table.
- "Checked" ticks so Alan can confirm readings against his Launch tool.
- Fuel rail pressure available live (standard PID) and a listen mode to capture what the Launch tool asks.
- Works on Windows, Linux and macOS (Avalonia), with the ELM327 path and the simulator.

**Non-goals (this build)**
- Actuator tests, coding, service functions, J2534 (separate roadmap items).
- Custom gauge dashboards, alarms/thresholds, imperial unit conversion.
- Other CAN adapters (SocketCAN, J2534, ESP32) – they reuse the ISO-TP layer later.
- Cars other than the B78 (data structure should not prevent them later).
- Discovering unknown IDs by scanning ranges (the "finder" idea Alan did not pick).

**Anti-goals (a failure even if it "works")**
- Sending anything other than read requests, session control and tester-present. Live data must
  never write, run routines or drive actuators. The car is a daily driver.
- Showing an unverified PSA-RE value without its ⚠ mark, or a decoding failure as a plausible number.
- Locking up the UI or the adapter when the car stops answering, the adapter is unplugged, or the
  ignition is switched off mid-recording.
- Losing a recording because the app was closed or the adapter dropped.

## 4. Constraints (carried over)

- C# 12 / .NET 8; Core / Presentation / App layering; Avalonia 11.3.x with compiled bindings; xUnit +
  FluentAssertions 7.2.0; tests run on Ubuntu and Windows in CI.
- No Citroën/PSA manuals, Diagbox files or forum dumps in the repo. PSA-RE data is allowed (section 2).
- Listen mode sends no diagnostic requests at all (adapter AT commands only).
- Allowed requests while live data runs: UDS `10 03`, `3E 00`/`3E 80`, `22 xx xx`; KWP `10 C0`,
  `3E`, `21 xx`; OBD `01 xx` on 7E0/7E8 (engine). Nothing else.
- Existing ELM327 transport rules (R6 parsing, R9 flow control, resync after timeout) apply unchanged.
  Live data uses `IDiagnosticChannel.SendAsync`; it does not talk to the ELM directly.
- Commit trailers and PR body ending as in the main design doc.

## 5. Approaches considered

| Approach | Trade-off | Verdict |
|---|---|---|
| **A. Build-time converter → our JSON** (picked) | One Python script, pinned PSA-RE commit, output committed under `data/`. App reads only our format. Re-run to update. | Chosen: keeps one data format in the app, reviewable diffs, works offline. |
| B. Ship PSA-RE YAML and parse at runtime | Adds a YAML dependency and a second schema to the app; bigger download. | Rejected: no gain over A. |
| C. Hand-copy chosen readings | Thousands of entries, easy to mistype scaling. | Rejected. |
| D. Download PSA-RE on demand (Alan's other option) | Repo stays our own work; needs internet. | Alan chose bundling instead. |

## 6. Design

### 6.1 Data

**Converter** `tools/import-psa-re.py` (Python 3, standard library + PyYAML; run by hand, not in CI):
- Inputs: a PSA-RE checkout path and `tools/psa-re-import.json` (our config): the pinned PSA-RE
  commit, and a mapping from each of our 9 module ids (`engine`, `bsi`, `abs-esp`, …) to the PSA-RE
  node and the candidate ECU models from `cars/B78.yml` (e.g. `engine` → CMM:
  `EDC17C10_BR2`, `HDI_SID807_BR2`). Models are looked up across all architecture folders, because
  some B78 models live under `AEE2010.ev` rather than `AEE2010.full`.
- Keeps readable DIDs/LIDs (`access` includes read) of kind `live` or `other` (PSA-RE's kinds are
  `config`, `identification`, `live`, `other`; several DPF/additive records such as CA and D1 are
  `other`). Drops `config`, write-only entries, routines, ioctls and the `sandbox/` folder entirely.
  `identification` records are imported into a separate `identification` list used only for model
  detection, never shown as readings. *(My call, from the builder check.)*
- Records with an `alternatives:` block: import the **main layout only**; list the alternatives'
  existence in the reading's `notes` so a later change can add them. *(My call.)*
- PSA-RE's signed type `sint` maps to our `int`.
- Output: `data/vehicles/citroen-c4-picasso-b78/readings/<module-id>/<ecu-model>.json`, one file per
  ECU model, English text only. Each reading record:
  - `id` (stable, e.g. `engine.EDC17C10_BR2.lid87.PRESSURE_RAIL`), `name`, `group` (see presets)
  - `service` (`uds22` | `kwp21` | `obd01`), `identifier` (hex), `recordLength`
  - `params[]`: `name`, `bits` (PSA-RE notation, byte.bit-byte.bit, 1-based bytes after the
    positive-response header), `type` (`uint` | `int` | `bool` | `enum` | `bcd` | `bytes` | `str`),
    `factor`, `offset`, `units`, `values` (enum/bool names)
  - `source` (`PSA-RE <commit> <path>`), `verified: false`
- Writes `data/third-party/psa-re/LICENCE`, a `NOTICE.md` (what was taken, the commit, the date) and a
  credit line in the README.
- Multiplexed records (`mux_selector`) are skipped in this build and listed in the converter's summary.
  On EDC17C10_BR2 this means LID 0x87, which is a per-fault snapshot (it includes "vehicle mileage
  when the fault appeared"), not live data. DPF differential pressure, soot, regen data (CB) and
  injector corrections (C9) are unaffected.

**Fuel rail pressure must be live (Alan's requirement).** PSA-RE has no live rail pressure for
EDC17C10_BR2, EDC17C10 or HDI_SID807(_BR2). Alan chose **both** of these routes:
1. Standard OBD PIDs in `mode01.json`: 0x22 (rail pressure relative to manifold), 0x23 (rail gauge
   pressure, the usual diesel one) and 0x59 (absolute rail pressure). Whichever the ECU reports as
   supported is shown; the Injectors and Basics presets include the first supported one.
2. **Listen mode** (section 6.6), so Alan can capture the request his Launch tool uses for rail
   pressure (and any other reading missing from the public list). A reading found this way is added
   to our data by hand as `source: "Alan's car (Launch capture <date>)"`.

**Standard readings** `data/obd/mode01.json`: written by us from the public J1979 table, same record
shape with `service: obd01`, `verified: true` for the formula (support is checked at run time with
PIDs 00/20/40…; unsupported PIDs are hidden).

**Engine model detection:** when Live data opens the engine (or any module with more than one
candidate model), the app reads the ECU's identification and matches it against the candidates;
if it cannot tell, it asks Alan to pick from the candidates (remembered per VIN). *Builder's call
on which identification read and matching rule, using the imported identification records and
`ecu.yml` variant data where present.* Guard against a wrong pick: if a record's response length
differs from the expected `recordLength`, that reading shows **wrong model?** instead of a value,
and the page offers to change the model. *(My call.)*

**Presets** (`data/vehicles/citroen-c4-picasso-b78/live-presets.json`, ours): **Basics** (standard
PIDs), **DPF**, **Injectors**. Each lists reading ids per engine model; readings missing on the
detected model are left out.

### 6.2 Core: reading and decoding

- `ReadingCatalog` loads `data/obd` + the vehicle's `readings/**` and gives readings per module/model.
- `ReadingDecoder` turns a positive response's bytes into typed values per param. Any length or
  layout mismatch gives a **decode error** for that reading (shown as such), never a number.
- `LivePoller` runs one background loop over the selected readings:
  - chooses each module's session **from the service its selected readings use**, not from the
  protocol the fault scanner detected: `kwp21` → KWP `10 C0`, `uds22` → UDS `10 03`, `obd01` → no
  session (OBD on 7E0/7E8). A module with readings of both kinds is opened in whichever session
  its first request needs and re-opened when the poller switches service. *(My call: PSA-RE lists the
  1.6 HDi engine ECUs as UDS + KWP, but all their live data is KWP LIDs.)*
  - groups readings that share one request (one LID/DID/PID returns several params), so each
    request is sent once per cycle;
  - orders requests by module to limit header switching; starts each module's session once
    (UDS `10 03` or KWP `10 C0`, detected as for faults) and sends tester-present when a module
    has not been spoken to for 2 s *(my call: within typical 5 s session timeouts)*;
  - per-request timeout as for faults; a module that stops answering is marked **no answer**
    and retried every few cycles instead of stalling the others;
  - publishes samples (time, reading id, raw bytes, decoded values) and the overall
    **readings/second** rate;
  - stops cleanly on Stop, page leave, disconnect or app close (bounded, as shutdown does today).
- Only the request types in section 4 can be built; a test asserts that every request the poller
  can emit starts with an allowed service byte.

### 6.3 Recording and replay

- Format `*.psalive` (JSON, our own): header (app version, VIN, adapter, start time, readings list
  with source and verified/checked state) then samples with **raw bytes** and decoded values, and
  markers (time + optional note). Raw bytes mean a later scaling fix can re-decode old recordings.
- Written incrementally (append + flush at least once a second) so a crash or unplug loses at most
  the last second; the file is valid to replay even if never closed properly.
- **Naming (Alan's decision):** when Alan presses **Stop**, a box asks for the recording's name,
  pre-filled with a suggested name built from the **car** and the **preset or main reading**:
  `C4 Picasso – DPF check`, `C4 Picasso – Injectors check`, `C4 Picasso – Basics`, or for a custom
  pick `C4 Picasso – Rail pressure + 3 more` (first reading added). Car = the vehicle profile's short
  name (VIN-matched). Enter accepts; Cancel keeps the suggested name. The name is stored in the file
  (a `{"type":"name"}` line appended on stop) and the file is renamed to the name (unsafe characters
  removed, ` (2)`, ` (3)` added on a clash). Until Stop, the file uses its timestamp name, so a crash
  still leaves a replayable file. Replay and History show the name.
- **⚑ Mark** button (and the M key) adds a marker while recording.
- **Replay** opens a file into the same page: table + graph driven by a time slider and play/pause,
  marker list to jump to. No car needed.
- **Export CSV**: one row per poll cycle, one column per param, marker column; opens in Excel.
- Default folder: the app's data folder `recordings/` per OS; Save-as allowed.

### 6.4 The page

```
┌ Live data ──────────────────────────────────────────────────┐
│ [+ Add readings]  Presets: [Basics] [DPF] [Injectors]        │
│ [▶ Start] ● REC 02:14  [■ Stop] [⚑ Mark] [Replay…] 8 reads/s │
├──────────────────────────────┬──────────────────────────────┤
│ Reading               Value  │  Graph (tick up to 4)         │
│ ☑ Engine speed        812 rpm│   ╱╲__╱╲___                   │
│ ☑ Rail pressure    ⚠ 285 bar │                              │
│ ☐ Inj. corr. cyl 2 ⚠ +1.9 mg │                              │
│ ☐ DPF soot mass    ⚠ 12.3 g  │                              │
└──────────────────────────────┴──────────────────────────────┘
 ⚠ = from the public list, not yet checked on your car
```

- New sidebar entry **Live data**, between Faults and Log, in the existing FORScan-style shell.
- **Add readings** dialog: modules on the left, searchable reading list on the right, with ⚠ marks;
  standard readings first under the engine.
- Table columns: graph tick, name, value + units (or *no answer* / *decode error*), min, max, module.
  Enum/bool values show their names.
- Graph: up to 4 lines, own scale per line, last 60 s live (whole file in replay). *Library is the
  builder's call; it must be MIT/Apache-compatible and work on Avalonia 11.3 on all three OSes.*
- Recording runs while polling; **Start** begins polling; **Record** is a toggle while running.
- Works with the simulator (demo mode) with plausible moving values for the presets.
- Light/dark themes as the rest of the app.

### 6.5 "Checked" readings

- Right-click / button on a reading: **Mark as checked on my car**. Stored per user in the app's
  settings (not the repo), keyed by reading id and ECU model; removes the ⚠ on this PC.
- Recordings and the existing scan report list which readings are checked, so Alan can send them
  and the repo's `verified` flags can be flipped by hand (a separate small change each time).

### 6.6 Listen mode (capture another tool's traffic)

For Alan's ELM327 sitting on an OBD splitter cable alongside his Launch tool.
- Separate button **Listen…** on the Live data page, with a short "connect both tools with a splitter
  cable" explanation. While listening, PSA Scan **sends nothing to the car**: it puts the ELM327 in
  monitor mode (headers on, CAN filter to IDs 0x600–0x7FF, which covers all PSA diagnostic and OBD
  IDs; silent monitoring `ATCSM1` where the adapter supports it) and only records what it hears.
- Shows the captured conversation grouped by module: each request seen, how often, and the latest
  reply bytes, so Alan can see which request changes when the Launch tool's rail pressure changes.
- Saves to a `*.psalisten` file (raw frames with time stamps, plus Alan's notes and markers). Alan sends
  the file; turning a captured request into a reading (scaling, name) is done by hand in our data
  for now. An in-app reading editor is out of scope.
- Must cope with cheap-clone limits: `BUFFER FULL` / dropped frames are counted and shown, and
  monitoring is restarted automatically; stop always returns the adapter to normal mode (`ATZ` and
  the usual init) before any request is allowed.
- Multi-frame (ISO-TP) replies are reassembled in the capture view; raw frames are kept regardless.

**Listening adapters (Alan's decision: ELM327, vLinker and CANable):**
- **ELM327 clone:** `ATMA` monitor as above; clones may drop frames (counted, auto-restart).
- **vLinker FS (STN chip):** detected at connect with `STI` / `STDI`. When an STN chip is found, use
  its own monitor and filter commands (`STMA`, `STFAP`/`STFCP` pass filters for 0x600–0x7FF) and its
  larger buffer instead of `ATMA`. **The vLinker does everything (Alan's requirement):** faults,
  live data, VIN read, reliability test and listening all work through the existing ELM327 channel,
  which the STN chip understands; the STN detection is also logged so reports show the adapter type.
- **CANable 2.0 (slcan firmware):** new listen-only transport, `SlcanListener`, over the same serial
  port code as the ELM327 (works on Windows, Linux and macOS). Opens with bitrate `S6` (500 kbit/s)
  and **`L` (listen-only)**, so the CANable never acknowledges or sends a frame; parses `t`/`T` frame
  lines with timestamps on (`Z1`); closes with `C`. If the device does not answer as slcan (e.g. it
  has candleLight firmware), the app says so and links to how to switch firmware.
- **CANable does everything (Alan's decision):** a second CANable mode, `SlcanChannel`, implements
  `IDiagnosticChannel` so Faults, Live data, VIN read and the reliability test work through it:
  - opened normally (`S6`, `Z1`, `O`) — this mode acknowledges frames, so it is only used when PSA Scan
    is the only tester on the car; Listen uses `L` as above;
  - our own **ISO-TP layer** (ISO 15765-2): single frames, first/consecutive frames when sending,
    flow control (`30 00 00` as the ELM path uses) when receiving multi-frame replies, separation time
    and block size honoured from the ECU's flow control, N_Bs/N_Cr timeouts, and waiting through
    `7F xx 78` like the ELM path;
  - frames sent with DLC 8; the padding byte is taken from what the Launch tool and the ELM path put
    on the wire (Alan's listen capture is the check) — *builder's call until then, default 0x00*;
  - all existing safety rules apply unchanged: the same WriteGate / adapter reliability test, the same
    allowed services, the same disconnect handling (USB pulled → `AdapterDisconnectedException`).
  - ISO-TP is written transport-neutral (frames in, frames out) so the later SocketCAN, direct-USB
    J2534 and own-ESP32 adapters reuse it.
- Connection screen: adapter type **ELM327 / vLinker (auto-detected)** or **CANable**. Using the
  CANable for scanning while another tool is also connected is warned against; listening is always fine.

### 6.7 Additions chosen by Alan (2026-12-12)

**Fault snapshots (freeze frame).** On EDC17C10_BR2 the engine stores, per fault, a snapshot record
(KWP LID 0x87, 44 bytes): fault code (bytes 1–2), coolant, RPM, **rail pressure**, boost, vehicle speed,
inlet air temperature, atmospheric pressure, battery voltage, **mileage when the fault appeared**, and
further values whose meaning depends on the fault (PSA-RE marks these as multiplexed by the fault code).
- Converter: import LID 0x87 into a separate `snapshots` list in the model file: the selector param
  and every param that does not depend on the fault code (no `mux` key); fault-dependent params are
  left out this build. `verified: false`.
- Request (read-only; PSA-RE documents KWP `21 LID [OPTION...]`): first `21 87 <code hi> <code lo>`;
  if refused, `21 87`, accepted only when the returned code matches the fault. Otherwise "No snapshot
  stored". **Unverified** — Alan's listen-mode capture of the Launch tool's freeze-frame screen is the
  check. The allowed-request guard gains exactly one form: `21 87 hh ll` (4 bytes, LID 0x87 only).
- Faults page: an engine fault row gets **Show snapshot**; the values appear under the fault with ⚠.
  Read on demand only (never during a scan). Snapshots that were read go into the saved report and,
  once History exists, into the history entry.

**Injector balance view.** When the Live data table holds the injector flow-rate corrections for
cylinders 1–4 (the Injectors preset), a panel beside the graph shows four bars centred on zero with
their values, live and in replay; the bar furthest from zero is highlighted. No "good/bad" limits are
shown (we have no verified limits for this engine). Mapping of the four reading ids per engine model
lives in `live-presets.json` (`"injectorBalance"`).

**Before/after comparison.** In replay, **Compare with…** opens a second recording:
- graph overlays readings present in both (matched by reading id); the second recording is drawn dashed;
- alignment: by time from each recording's start (default), or at a chosen ⚑ marker in each;
- table adds columns A, B and B−A for min / max / average;
- readings in only one recording are listed for that one only; Close comparison returns to normal replay.

**Auto-record on fault (Alan's choice: engine light / new engine code, record including the 60 s before).**
- Toolbar toggle **Auto-record on fault** (off by default *(my call)*; remembered in user settings).
- While Live data runs with the toggle on, the poller also sends the standard `01 01` (engine light
  status + number of stored engine codes) **every 3 s** *(my call)* — an already-allowed request, so no
  new request type. Requests get an optional minimum interval for this.
- Trigger: the engine light (MIL bit, byte A bit 7) goes from off to on, or the stored-code count
  (byte A bits 0–6) rises above the highest value seen since Start.
- The view-model always keeps the **last 60 s of cycles** in memory while running (bounded ring buffer).
  On a trigger it starts a recording, writes the buffered 60 s first, adds a ⚑ marker at the trigger
  time with the note "Engine light on" or "New engine fault (codes 1 → 2)", and keeps recording until
  Alan presses Stop (then the usual name box, suggestion `<car> – Auto: engine fault`).
- If a recording is already running, a trigger only adds the ⚑ marker. Later triggers during the same
  auto-recording add markers too.
- A banner says "Engine fault detected – recording started (includes the last minute)". The actual
  code is not read during live data (fault reads are not live-data requests); Alan runs a Faults scan
  afterwards, and the marker tells him when it happened.
- Unsupported `01 01` (from the PID support check) → the toggle is disabled with the reason.

## 7. Testing

- Converter: run against a small fixture copy of PSA-RE files in `tools/tests/`; checks filtering,
  output shape, skipped mux records.
- Decoder: table tests per type, bit layouts across byte boundaries, signed values, enum names,
  short/long responses → decode error.
- Poller with `SimulatorChannel` extended for 0x22/0x21/0x01 replies: grouping, session start once,
  tester-present timing, a module going silent, disconnect mid-run, cancel; allowed-services test.
- Recording: write → replay round trip; truncated file still replays; CSV columns and markers.
- App: headless tests for the page bindings (existing BindingErrorSink guard), Add-readings dialog,
  preset loading, replay slider.
- ISO-TP layer against scripted frame sequences: single/multi-frame both ways, flow control with
  block size and STmin, timeouts, `7F 78` pending, out-of-order sequence numbers → error.
- `SlcanChannel` end to end over a fake slcan device that answers like an ECU (reuse the simulator's
  replies), including USB unplug mid-request.
- `SlcanListener` with a fake serial stream: open sequence `S6`/`Z1`/`L`/`O`, frame parsing (11-bit,
  timestamps, bad lines), close `C`, non-slcan device detection; STN detection and STN monitor commands.
- Listen mode with a fake ELM stream: monitor output parsing, ISO-TP reassembly, BUFFER FULL restart,
  and a test that no request is sent while listening.
- Real car: Alan's read-only drive with the ELM327, DPF + Injectors presets, compared with his Launch tool.

## 8. Decided by Alan / left to the builder

**Alan decided:** all four reading kinds; use is diagnosing; standard + public list marked
unverified; bundle PSA-RE data in our repo; fuel rail pressure must be live, via the standard PID
and a listen mode for capturing the Launch tool's requests; listening works with ELM327 clones,
vLinker FS (STN) and CANable 2.0; the CANable also does faults and live data through our own
ISO-TP layer.

**My calls (Alan can change):** import `live` + `other` records; main layout only where PSA-RE gives
alternatives; skip multiplexed records;
session chosen from the readings' service; "wrong model?" length guard; presets Basics/DPF/Injectors; ⚑ Mark; "checked" ticks stored locally
and listed in reports; `.psalive` + CSV; graph of up to 4 lines with 60 s window; tester-present at
2 s; skip multiplexed records for now; English text only; standard PIDs authored by us.

**Left to the builder:** graph library; identification read and matching rule for engine model
detection; exact JSON property names; simulator value curves; converter internals.
