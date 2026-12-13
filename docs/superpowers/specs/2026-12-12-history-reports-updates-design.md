# PSA Scan – History, reports (PDF / email / print) and updates design

Date: 2026-12-12 · Status: draft for Alan's approval · Built **after** Live data Plan 1
(`2026-12-12-live-data.md`), on top of whatever it adds (live recordings, `UserSettingsStore`).

## 1. Intent

Alan wants PSA Scan to behave like a finished workshop tool:
- keep a **history** of every scan, so he can look back at what a car had and when;
- turn any scan into a **PDF** he can **email** or **save**, and **print** the report;
- **update itself** when a new version is released, so testers (like the Reddit 208 tester) stay current.

## 2. Alan's decisions

- **History keeps:** fault scans and live data recordings. Service resets and coding changes will get
  **their own history section** when those features exist (not built now; the storage must allow it).
- **Delete:** entries can be deleted **one by one**.
- **Email:** both — **open my email app with the PDF attached**, and **Save PDF** (saves and opens the folder).
- **Print:** **report preview in the app** with a Print button using the system print dialog.
- **Updates:** **check, then one-click update** — on start it checks GitHub releases, shows that a new
  version is available, Alan clicks Update, it downloads, installs and restarts. **Our own updater**
  using the existing GitHub releases and installer (not Velopack).
- **Order:** right after Live data Plan 1.

## 3. Goals, non-goals, anti-goals

**Goals**
- Every completed fault scan (and every clear-and-rescan) is saved to history automatically.
- Live recordings appear in history beside scans.
- History page: list, open, delete one entry (with confirm).
- One report layout available as: preview + Print, Save PDF, Email PDF, and the existing Save text.
- Update check on start + "Check now"; one-click update on Windows (installer and portable), Linux and macOS.

**Non-goals**
- Service/coding history (later section), cloud sync, sending email from inside the app (SMTP),
  delete-all / bulk delete, automatic background updates without a click, delta updates.

**Anti-goals**
- Losing history because of a crash mid-save, or deleting the wrong entry.
- Updating while a scan or live session is running, or leaving a half-installed app.
- Installing a download that is corrupt or not from the PSA Scan GitHub releases.
- Putting a VIN or personal data anywhere other than the user's own PC (no telemetry in the update check).

## 4. Constraints

- C# 12 / .NET 8; Core / Presentation / App; Avalonia 11.3.x; xUnit + FluentAssertions 7.2.0; CI on Ubuntu + Windows; releases built by `.github/workflows/ci.yml` for win-x64 (zip + Inno Setup installer), linux-x64, osx-arm64, osx-x64 (zips, ad-hoc codesign).
- New libraries must be MIT/Apache/BSD-compatible with GPL-3.0 and work on all three OSes.
- User data lives in the per-OS app data folder already used by Live data: `ApplicationData/PSA Scan/`.
- Repo: `wardy-uk1/PSA-Scan` (public). Commit trailers as in the main design.

## 5. Approaches considered

| Area | Option | Trade-off | Verdict |
|---|---|---|---|
| Updates | **A. Own updater on GitHub releases** | Keeps Inno Setup and current CI; we write download, checksum, swap and restart. | **Chosen by Alan** |
| | B. Velopack | Smoother, delta updates; replaces installer and release pipeline; macOS wants a paid certificate. | Rejected |
| Printing | **A. Preview in the built-in viewer, system print dialog** | Reuses the Docs viewer; needs an HTML layout as well as the PDF. | **Chosen by Alan** |
| | B. Open the PDF in the system viewer | Least code, clunkier. | Rejected |
| PDF | **PDFsharp-MigraDoc 6.x (MIT)** | Pure .NET, cross-platform; needs a font resolver (embed Inter, already shipped via Avalonia.Fonts.Inter, OFL). | *My call* |
| | QuestPDF | Nicer API, but its licence is not open source for all users. | Rejected |
| | HTML → PDF via the web view | One layout, but not every OS web view can print to a file from code. | Rejected |

## 6. Design

### 6.1 History storage

- Folder `ApplicationData/PSA Scan/history/`. One JSON file per entry:
  `scans/<yyyyMMdd-HHmmss>-<VIN or "unknown">.json`, written atomically (temp file + move).
- Scan entry: schema version, entry kind (`scan` | `clear-and-rescan`), time, VIN, vehicle profile id
  and name, adapter description, app version, and per module: module id/name, verified flag, status,
  protocol, faults (code, description, states), error text, and which modules were cleared.
  A **clear-and-rescan** entry covers only the cleared modules and holds both **before** (faults read
  just before the clear — one extra read-only fault read, so codes are kept even if no scan was done
  earlier in the session) and **after** (the rescan result). *(My call, from the builder check.)*
  Saved after the scan finishes (also partial results if the scan was cancelled or the adapter was
  lost, marked as such). *My call: always on; no setting.*
- Live recordings stay where Live data writes them (`recordings/*.psalive`); history lists them by
  reading each file's header (time, VIN, readings). No copy.
- The `kind` field leaves room for `service` and `coding` entries later, which will be shown in their
  own section.
- Damaged or unreadable entry files are listed as "Damaged entry" (can still be deleted), never crash the page.

### 6.2 History page

```
┌ History ───────────────────────────────────────────────────────┐
│ [All] [Fault scans] [Live recordings]     Vehicle: [All ▾]      │
├────────────────────────────────────────────────────────────────┤
│ 12 Dec 2026 20:14  Fault scan   VF7…1234  3 faults (Engine, BSI)│ [Open] [🗑]
│ 12 Dec 2026 19:58  Live data    VF7…1234  DPF preset, 14 min    │ [Open] [🗑]
│ 10 Dec 2026 08:02  Cleared      VF7…1234  Engine cleared        │ [Open] [🗑]
└────────────────────────────────────────────────────────────────┘
```

- New sidebar entry **History** (between Log and Settings). Newest first; filter by type and by VIN.
- **Open** on a scan shows it read-only (same module/fault table as Faults) with the report actions
  (6.3). **Open** on a live recording switches to Live data in replay with that file.
- **🗑 Delete** asks "Delete the scan from 12 Dec 2026 20:14? This can't be undone." and removes that
  one file (for a live recording, the `.psalive` file). No delete-all.
- After a scan on the Faults page, a small "Saved to history" note appears.

### 6.3 Reports: preview, print, PDF, email

- One `ScanReport` model (from a live scan or a history entry) feeds three renderers: the existing
  text report, a new **HTML** report, and a new **PDF** report. Same content and order as the text
  report: header (date, VIN, vehicle, adapter, app version), per module status and faults with
  descriptions and states, unverified markers, checked-readings section (from Live data Task 11),
  footer "Made with PSA Scan – github.com/wardy-uk1/PSA-Scan".
- **Report…** button on Faults and on an opened history scan opens a **preview** in the built-in web
  viewer (the Docs viewer and its private local server: new route serving the HTML report behind the
  same token/Host/Origin checks). Toolbar: **Print** — on Windows the embedded viewer (WebView2)
  opens the system print dialog; on macOS and Linux the embedded web views cannot print reliably from
  code, so Print there opens the report PDF in the system's PDF viewer to print from (same for the
  browser fallback if its print doesn't work); *(my call, forced by the platforms)*,
  **Save PDF**, **Email**, **Save text**. Browser fallback, as Docs has, when the embedded viewer is unavailable.
- **Save PDF:** file picker (default name `PSA-Scan-<VIN>-<yyyyMMdd-HHmm>.pdf`), then opens the folder.
- **Email:** writes the PDF to a temp folder and opens the user's email program with it attached and
  subject "PSA Scan report – <vehicle> – <date>":
  - Windows: Simple MAPI (`MAPISendMailW`) with the attachment — works with classic Outlook,
    Thunderbird and other MAPI mail programs;
  - Linux: `xdg-email --subject … --attach <pdf>`;
  - macOS: open the PDF with Apple Mail (`open -a Mail <pdf>`) when Mail is present;
  - **fallback** when none of these works (e.g. the new Outlook, which has no MAPI, or webmail only):
    save the PDF, open its folder, open a `mailto:` with the subject, and tell Alan to attach the file.

### 6.3a Emailing and saving live recordings (Alan's decision)

- From the Live data page (replay) and from an opened history recording: **Email recording** and
  **Save recording as…**. Alan chose to send **all three** together:
  1. a **PDF summary**: car, VIN, date, adapter, duration, the readings recorded with units, min / max /
     average for each, the ⚑ markers with times and notes, ⚠ marks for unverified readings, and **graphs**
     (one per reading, up to 4 readings per graph, markers drawn as vertical lines; drawn as vector
     paths in the PDF);
  2. the **CSV** export (same as Live data's Export CSV);
  3. the **`.psalive`** recording itself, so someone with PSA Scan can replay it exactly.
- Email uses the same launchers as 6.3 with **three attachments** (MAPI, `xdg-email --attach` repeated,
  Apple Mail with all three files), and the same fallback: save the three files to one folder, open it,
  and open a `mailto:` with the subject "PSA Scan live recording – <vehicle> – <date>".
- Save writes the three files to a folder the user picks.
- Large recordings: if the three files together exceed 20 MB, say so before emailing (many mail
  servers reject bigger attachments) and offer Save instead. *(My call.)*

### 6.4 Updates

- **When:** on start (at most once every 24 h), and **Check now** in Settings. Settings toggle
  "Check for updates on start" (default on). No VIN, settings or IDs are sent: one anonymous GET to
  `https://api.github.com/repos/wardy-uk1/PSA-Scan/releases`.
- **Version numbers:** CI stamps the build from the release tag (`dotnet publish -p:Version=<tag without v>`,
  e.g. `0.4.0-alpha`) on every OS, and the app reads `AssemblyInformationalVersion` (so `-alpha` is kept).
  Builds that are not from a release tag (local dev, CI branch builds) still check but only show
  "development build – updates are installed from release builds", never install. *(My call.)*
- **Which version:** newest published release whose tag (`vX.Y.Z[-pre]`) is greater than the running
  version by semantic-version rules. Pre-releases are included (all current releases are alphas).
- **Banner:** "PSA Scan v0.4.0-alpha is available – [What's new] [Update] [Later]". What's new shows
  the release notes text. Later hides it until the next start.
- **Incomplete releases:** a release whose matching asset or `SHA256SUMS.txt` is missing (CI still
  attaching files) is skipped silently; the newest complete release is offered instead. *(My call.)*
- **Integrity:** CI adds `SHA256SUMS.txt` to every release (one line per asset), from a final job
  that runs after all publish jobs; a manual re-attach (`workflow_dispatch`) rebuilds it. The updater downloads
  only from that release's assets on github.com, checks the asset's SHA-256 against it, and refuses if
  missing or different. *(Limit, stated plainly: this protects against corrupt downloads, not against
  someone taking over the GitHub account; code signing is a later item.)*
- **Not while busy:** Update is disabled while a scan, clear, live session or recording is running.
- **Per install type** (detected from how the app is running):
  - **Windows installed (Inno Setup):** download `PsaScan-<tag>-setup.exe`, run it with
    `/VERYSILENT /SUPPRESSMSGBOXES /CLOSEAPPLICATIONS /NORESTART`, exit; the installer relaunches
    PSA Scan when done (installer `[Run]` entry for silent installs). Installer detection: the app
    folder contains the Inno uninstaller (`unins000.exe`).
  - **Windows portable, Linux, macOS (zips):** download the matching zip (`win-x64`, `linux-x64`,
    `osx-arm64`/`osx-x64` by the running architecture), unpack to a temp folder, start a small helper
    (a copy of a bundled script: PowerShell on Windows, sh on Linux/macOS) that waits for PSA Scan to
    exit, moves the old app folder to `<folder>.old`, moves the new one in, keeps the executable bit and
    the macOS ad-hoc signature, relaunches, and deletes `.old` on success (restores it if the move fails).
  - **Installed for all users** (Inno install in Program Files): run the setup with `/ALLUSERS` as well,
    so Windows shows one admin (UAC) prompt and upgrades that copy rather than adding a second
    per-user one. Install mode detected from the uninstall registry entry (HKLM vs HKCU). *(My call.)*
  - A zip install in a folder that is not writable: say so and offer to open the release page.
- Failures (no internet, GitHub limit, checksum mismatch) show a short message and never block the app.

## 7. Testing

- History: save/load round trip, atomic write, damaged file listed, delete removes exactly one file,
  cancelled/partial scans saved and marked, live recordings listed from headers.
- Reports: same ScanReport → text/HTML/PDF contain the same modules and faults (PDF text extracted
  in the test); file name rule; HTML route needs the token.
- Email: launcher chosen per OS with fakes; fallback path when MAPI returns an error / tool missing.
- Updates: version comparison (pre-release ordering), release JSON parsing (fixture), checksum
  pass/fail, install-type detection, helper script tested on Linux in CI with a fake app folder
  (swap, relaunch marker, rollback on failure), busy guard.
- Real-world: the first release containing the updater is the next one after this work (v0.3.0-alpha
  or later); the first real update test is from that release to the one after it, e.g. v0.3 → v0.4 on Windows (installed) once the first release with the updater ships.

## 8. Decided by Alan / my calls / left to the builder

**Alan:** email/save a live recording as PDF summary with graphs + CSV + .psalive; history = fault scans + live recordings, service/coding later in their own section; delete
one by one; email by opening the mail app with PDF attached, plus Save PDF; print via in-app preview;
check-then-one-click updates; own updater; built after Live data Plan 1.

**My calls:** history always on; clear entries keep before + after for cleared modules; CI stamps the
version from the tag and dev builds never install; incomplete releases skipped; sums file from a
final CI job; all-users installs updated with one admin prompt; Print on macOS/Linux opens the PDF; clear-and-rescan saved as its own entry; PDFsharp-MigraDoc with
embedded Inter font; MAPI / xdg-email / Apple Mail with mailto fallback; update check at most daily,
pre-releases included, `SHA256SUMS.txt` in CI; installer relaunch after silent install; helper-script
folder swap with rollback.

**Left to the builder:** HTML/PDF styling (matching the app's look), exact JSON property names,
helper script details, MAPI interop code.
