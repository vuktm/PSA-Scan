# PSA Scan

PSA Scan is a free, open-source diagnostic tool for Windows, Linux and macOS, in the spirit of FORScan but for Citroën/Peugeot (PSA) cars. It talks to your car through a cheap OBD adapter and shows you, in plain English, what is wrong. It is licensed under GPL-3.0. "PSA Scan" is a working name and may change.

## Current status

This is Plan 1 of the project. It can currently:

- Scan the car's modules for fault codes, and clear them.
- Read the VIN.
- Save a fault report.
- Record a traffic log of everything sent to and from the adapter.
- Show live data (see below), and record and replay it.
- Run in a simulator mode, so you can try the app without a car.
- Show the car's workshop documents on the **Docs** page (see below), and open the repair information for a fault code with one click.

The first car is the Citroën C4 Picasso II (B78) 1.6 HDi. **The module data for this car is UNVERIFIED until it has been tested on a real car.** Treat what you see as a best guess. Anything unknown is shown as "Unknown" with the raw hex value rather than a made-up label.

Coding, adaptations and other write features do not exist yet.

## Supported adapters

- ELM327 over USB (a serial port).
- ELM327 over Bluetooth (as a serial port).
- ELM327 over Wi-Fi.
- J2534 pass-through adapters are planned, but not supported yet.

Many cheap ELM327 clones are unreliable. Reading faults and the VIN works even on clones that reject the custom flow-control commands (PSA Scan then uses the adapter's default flow control), but such adapters fail the built-in adapter test, so write features stay locked on them. See the safety notes below.

USB and Bluetooth adapters connect at 38400 baud by default; pick 115200 under **Speed (baud)** on the Vehicle page if yours does not answer.

## Platforms

PSA Scan runs on Windows, Linux and macOS. Download the build for your system from the latest CI run on GitHub and unzip it. Keep the `data` and `servicebook` folders next to the program, because it reads its vehicle information from there.

- **Windows:** run `PsaScan.exe`. Windows may warn that the app is unrecognised (it isn't signed yet). Click "More info", then "Run anyway". USB and Bluetooth adapters appear as COM ports (for example `COM3`).
- **Linux:** make the file runnable with `chmod +x PsaScan`, then run `./PsaScan`. To use a USB or Bluetooth serial adapter, add yourself to the `dialout` group with `sudo usermod -aG dialout $USER`, then log out and back in. Ports look like `/dev/ttyUSB0`.
- **macOS:** the first time, right-click `PsaScan` and choose Open. On macOS 15 (Sequoia) and later, try to open the app once, then go to System Settings → Privacy & Security and click "Open Anyway" (or run `xattr -d com.apple.quarantine PsaScan` in Terminal). Ports look like `/dev/tty.usbserial-…`.
- **J2534 is Windows-only for now.**

To build it yourself with .NET 8, for example for Windows:
`dotnet publish src/PsaScan.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish`
(use `linux-x64`, `osx-x64` or `osx-arm64` for the other systems).

## Getting started

1. Get and run the program as described under **Platforms**. On Windows there are two downloads on the [Releases page](https://github.com/wardy-uk1/psa-scan/releases):
   - **Installer** (`...-setup.exe`): installs PSA Scan with a Start menu shortcut and an uninstaller. It installs just for you, so it doesn't need admin rights.
   - **Portable** (`...-win-x64.zip`): nothing to install. Unzip it anywhere (even a USB stick) and run `PsaScan.exe`. Keep the `data` and `servicebook` folders next to it, because the program reads its vehicle information from there.
2. On the **Vehicle** page, in the **Adapter type** list, choose **Simulator** to try it without a car, or pick your adapter and click **Connect**.

## Docs page (ServiceBook built in)

The **Docs** page is [Citroën ServiceBook](https://github.com/wardy-uk1/Citroen-ServiceBook) running inside PSA Scan: repair procedures, parts diagrams and labour times, with search, My garage, bookmarks, printing and offline downloads.

- It shows in a built-in viewer on Windows, macOS and Linux, using the system's own web engine (WebView2 on Windows, WebKit on macOS, WebKitGTK on Linux). Where that isn't available, Docs opens in your web browser instead and the page says so. **Open in browser** at the top of the page works either way.
  - **Linux:** the built-in viewer needs WebKitGTK, the `libwebkit2gtk-4.1` package (for example `sudo apt install libwebkit2gtk-4.1-0` on Ubuntu or Debian). Without it, Docs opens in your browser.
  - **Windows:** the built-in viewer uses Microsoft's WebView2 Runtime, which ships with Windows 11 and most up-to-date Windows 10 PCs. Without it, Docs opens in your browser.
- After you connect, it opens the documents for your car from its VIN. The first time, pick your version (for example 1.6 HDi); it's saved in My garage, so next time it goes straight there.
- On the **Faults** page, click a fault code (or **Repair info**) to jump to the Docs page and search your car's documents for the part involved. Citroën's documents never mention fault codes, so PSA Scan searches by part name ("wheel speed sensor", "pre-heater plug", "EGR"…), using `data/docs/search-rules.json` and each module's `docsSearch` words. If Docs is open in your browser, keep that tab open: this works there too.
- To save a document as a PDF, click Print on the document and choose **Save as PDF** (or Microsoft Print to PDF) as the printer. If printing does nothing in the built-in viewer, click **Open in browser** and print from there.
- PSA Scan shares ServiceBook's own folder, so your garage, bookmarks, service history and offline downloads are the same in both:
  - Windows: `%APPDATA%\ServiceBook`
  - Linux: `~/.config/ServiceBook` (or `$XDG_CONFIG_HOME/ServiceBook`)
  - macOS: `~/Library/Application Support/ServiceBook`
- Documents are read from the community backup online, or from an offline download if you've made one (**Download for offline** on the car's page). PSA Scan itself contains none of Citroën's documentation.
- The pages come from a small web server inside PSA Scan that only this computer can reach (127.0.0.1, with a random key for each run). It stops when PSA Scan closes.
- Keep the `servicebook` folder next to the program, as with `data`.

ServiceBook's screens are copied into `servicebook/` by `tools/update-servicebook.sh`; change them in the ServiceBook repository, then run the script again.

## Live data

The **Live data** page shows what the car is reporting right now, as a table and a graph. Pick a preset (Basics, DPF, Injectors) or add your own readings, record a drive (with flag marks), replay it later and export it as CSV. Standard OBD readings and readings from PSA-RE both work; PSA-RE readings show ⚠ until you tick **Mark as checked on my car**. Checked readings are listed in the saved fault report. Choose **Simulator** on the Vehicle page to try it without a car. Live data only reads: it sends nothing but diagnostic read requests.

## Updating the reading data

The files under `data/vehicles/citroen-c4-picasso-b78/readings/` are generated, so do not edit them by hand. To regenerate them you need Python 3 with PyYAML and a checkout of [PSA-RE](https://github.com/prototux/PSA-RE) at the commit pinned in `tools/psa-re-import.json` (`b4f092cdd1f8001bb20d1d11861ddaf6c6c76ef2`):

```
git clone https://github.com/prototux/PSA-RE.git ../PSA-RE
git -C ../PSA-RE checkout b4f092cdd1f8001bb20d1d11861ddaf6c6c76ef2
python3 tools/import-psa-re.py --psa-re ../PSA-RE --config tools/psa-re-import.json --out data/vehicles/citroen-c4-picasso-b78
```

This rewrites the `readings` folder completely. To move to a newer PSA-RE commit, change `commit` in `tools/psa-re-import.json`, re-run, and update `data/third-party/psa-re/NOTICE.md`. Every imported reading stays `verified: false`.

## Safety notes

- Reading faults and the VIN is safe. It only asks the car questions.
- Clearing codes does not fix the underlying fault. If the problem is still there, the code will come back. Make a note of the codes (use the report) before clearing them.
- Later features that change settings in the car (coding) will only unlock on adapters that pass the built-in reliability test, and will always make a backup first. None of those features exist yet, and this version sends no write requests apart from clearing faults.
- Use at your own risk. Do not scan while driving.

## Adding a vehicle or module

Vehicle information lives in the `data` folder as plain JSON files:

```
data/
  dtc/                                  fault code descriptions shared by all cars:
    generic.json                        hand-written, wins over the others
    sae-p0.json, sae-extra.json         standard OBD-II codes, each file with its "source"
  docs/search-rules.json                fault description → words to search the workshop documents
  recordings/                           simulator recordings
  vehicles/
    <vehicle-id>/
      vehicle.json                      the car itself
      modules/
        01-engine.json                  one file per module (ECU)
```

`vehicle.json`:

```json
{"id":"citroen-c4-picasso-b78","name":"Citroën C4 Picasso II (B78)","shortName":"C4 Picasso","vinPatterns":["^VF7"]}
```

- `id`: a short unique name for the car.
- `name`: what the user sees.
- `shortName` (optional): the model name used in live data recording names, e.g. `C4 Picasso – DPF check`. Without it the full `name` is used.
- `vinPatterns`: regular expressions; a car whose VIN matches one of them is recognised as this vehicle.

A module file:

```json
{"id":"engine","name":"Engine (ECU)","protocol":"auto","requestId":"6A8","responseId":"688","busSpeedKbps":500,"verified":false,"source":"ludwig-v/arduino-psa-diag ECU_LIST.md","dtcs":{}}
```

- `id`: unique within the vehicle.
- `name`: what the user sees.
- `protocol`: `auto`, `uds` or `kwp`.
- `requestId` / `responseId`: the CAN ids (1 to 3 hex digits, up to 7FF) used to talk to the module and to hear its answers. Each module needs its own request id.
- `busSpeedKbps`: bus speed; defaults to 500. Modules on other speeds are reported as "Unsupported" rather than tried.
- `verified`: **required.** Keep it `false` until you have confirmed the module on a real car.
- `source`: **required.** Where the information came from (a public project and file, or "tested on my own car").
- `dtcs`: fault codes specific to this module, as `"code": "description"`.
- `docsSearch`: words to search the workshop documents with when one of this module's faults has no better match (for example `"ABS ESP"`).

Rules for contributions:

- Describe faults in your own words.
- Do not add Diagbox files or dumps from forum databases.
- Always fill in `source`, and only set `verified` to `true` after testing on a car.

## Building and testing

```
dotnet test PsaScan.sln
```

The core logic and tests build on any system with the .NET 8 SDK. The app (`src/PsaScan.App`) is built with Avalonia and runs on Windows, Linux and macOS. The whole solution builds and tests on Linux with `dotnet build PsaScan.sln && dotnet test PsaScan.sln`.

## Credits

- [ludwig-v's arduino-psa-diag](https://github.com/ludwig-v/arduino-psa-diag) for the public PSA diagnostic IDs and commands.
- [jseobd](https://github.com/statictoad/jseobd) by Julien Boutoille (MIT licence) for the standard OBD-II P0 code descriptions.
- [PSA-RE](https://github.com/prototux/PSA-RE) (Apache 2.0), for its public reverse-engineering work on PSA vehicles and the ECU live data readings in `data/vehicles/citroen-c4-picasso-b78/readings/`, generated from commit `b4f092c` by `tools/import-psa-re.py`. Unverified; see `data/third-party/psa-re/NOTICE.md`.

## Licence

GPL-3.0. See the `LICENSE` file.
