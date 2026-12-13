# PSA Scan v0.3.0-alpha

**Early alpha: for testers.** Free, open-source, FORScan-style diagnostic tool for Citroën/Peugeot (PSA) cars. Windows, Linux and macOS.

## New: Live data

A new **Live data** page shows what your car is reporting right now, as a table and a graph.

- **Presets:** *Basics*, *DPF* and *Injectors* pick a sensible set of readings in one click.
- **Add readings:** choose your own. Readings from the PSA reverse-engineering project show a warning mark (⚠) until they have been checked on a real car.
- **Graph:** plots up to 4 readings at once. The page shows how many readings per second your adapter is managing.
- **Fuel rail pressure:** use the standard reading, shown in **bar**. PSA Scan asks the car which of the three standard ways (PIDs 0x23, 0x22 or 0x59) it supports and uses that one.
- **Standard readings your car does not have:** after asking the car, PSA Scan removes the ones it says it does not support and tells you which. If the engine does not answer at all (for example with the ignition off), the readings stay and show "no answer"; turn the ignition on and press Stop, then Start.
- **Recording:** press Record, drive, press Stop and give it a name. Flag moments with the ⚑ mark (for example "juddered here"). If you close PSA Scan while recording, the recording is kept under the suggested name.
- **Where recordings are saved:** in a `recordings` folder inside PSA Scan's settings folder:
  - Windows: `%APPDATA%\PSA Scan\recordings` (paste that into the File Explorer address bar)
  - Linux: `~/.config/PSA Scan/recordings` (or `$XDG_CONFIG_HOME/PSA Scan/recordings` if you set that). `.config` is a hidden folder: press Ctrl+H in the file manager to show it.
  - macOS: `~/Library/Application Support/PSA Scan/recordings`. The Library folder is hidden: in Finder choose **Go › Go to Folder…** (Shift+Cmd+G) and paste the path.

  The **Replay…** button opens this folder for you. Your ticked readings and engine type are kept in `settings.json` in the same settings folder; if it can't be saved (for example a read-only folder), PSA Scan says so once on the Live data page and keeps your settings until it closes.
- **Replay and CSV export:** open a recording and play it back, or export it to open in a spreadsheet.
- **Mark as checked on my car:** tick a reading once you know it matches another tool. It is remembered and listed in your saved report.
- **Engine type:** PSA Scan works out whether you have a Bosch or Continental engine computer. If it cannot, it asks you to pick.

- **Fault snapshots:** on the Faults page, an engine fault has a **Show snapshot** button. It reads the values the engine stored when the fault appeared (revs, rail pressure, boost, coolant, speed, battery, mileage and more) and lists them under the fault, each with ⚠. If the engine has none stored, or does not answer, it says "No snapshot (none stored or no answer)". A snapshot you read also goes into the saved report. Choose your engine type on the Live data page first.
- The way PSA Scan asks for a snapshot comes from public sources and has not yet been checked against a Launch or dealer tool, so treat the values as unverified until then. It only reads; nothing on the car is changed.
- **Injector balance:** with the Injectors readings on the Live data page, a panel shows the four cylinders' injector corrections as bars either side of zero, live or in a replay, and highlights the one furthest from zero (all of them if two or more are equally far). It is only a guide: one far from the others may point to that injector, but there are no good or bad limits because none have been checked for this engine.
- **Before/after comparison:** while replaying a recording, press **Compare with…** and open a second one (say, after a repair). The graph draws the second recording dashed in the same colour over the first, lined up from the start or at a ⚑ mark you pick in each. The table adds each reading's lowest, highest and average for both recordings and the change in the average. Press **Close comparison** to go back to the normal replay.
- **Auto-record on fault:** tick **Auto-record on fault** on the Live data page (it is off until you turn it on, and is remembered). While live data runs, PSA Scan checks the engine light and the number of stored engine codes every 3 seconds. If the light comes on or a new code appears, it starts a recording that includes the minute before, with a ⚑ mark at the moment it happened, and keeps recording until you press Stop. If you are already recording, it just adds the mark. It does not read the fault itself: run a Faults scan afterwards. If your car does not report the engine light this way, the option is greyed out and says why.

## How to try it without a car

On the **Vehicle** page choose **Simulator** as the adapter type, click **Connect**, then open **Live data**. Demo mode gives readings that move, so you can see the table, graph and recording without touching a car.

## What's not verified yet

- **PSA readings (⚠):** these come from public reverse-engineering notes and have not been checked on a real C4 Picasso. Treat the numbers as a guess until you have compared them with something you trust.
- **Engine detection:** Bosch/Continental detection has not been tried on real cars. If it picks wrongly, use the picker.
- **Rail pressure:** which of the three standard readings your car answers is not yet known. Please tell us which one works.
- Live data only reads. It never changes anything in the car.

## Still there from v0.2.0-alpha

Connect through an ELM327 adapter (USB, Bluetooth serial or Wi-Fi), read the VIN, scan every module for fault codes, clear faults after a confirmation, and save a report and a traffic log. The **Docs** page has ServiceBook's workshop documents built in; click a fault code to search them.

**First car:** Citroën C4 Picasso II (B78). Module data is **unverified** until checked on real cars.

**Install:** Windows installer (`-setup.exe`) or portable zip; on Linux run `chmod +x PsaScan` and join the `dialout` group for USB adapters; on macOS right-click and choose Open. Keep the `data` and `servicebook` folders next to the program.

**Testers:** with the ignition on, run *Scan all*, then *Save report* and *Save log*. If you try Live data, also save a recording and send it to the developer.

## Credits

Reading definitions come from [PSA-RE](https://github.com/prototux/PSA-RE) (Apache 2.0).
