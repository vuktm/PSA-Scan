# Progres și reluare

## 2026-12-13

PC Windows, SDK .NET 8.0.428, dependențe NuGet restaurate din proiect. Baza curată `e509337` coincide cu `origin/master`, `upstream/master` și tagul `v0.3.0-alpha` (prerelease). Build-ul upstream Release a rezultat în 0 erori și 0 avertismente. Testele inițiale au trecut 667 din 669. Cele două cazuri care eșuau comparau șiruri cu punct zecimal pe un PC care folosește virgulă. Ramura Peugeot fixează cultura numai în test și adaugă probe pentru export. Au trecut **672 din 672** de teste pe ramura Peugeot.

- `PsaScan.App` construiește UI Avalonia și compune serviciile în `CompositionRoot`. `PsaScan.Presentation` ține starea, comenzile și fluxurile. `PsaScan.Core` implementează datele, transporturile, protocoalele, scanarea, decodarea și rapoartele.
- `data/vehicles/<id>/vehicle.json` descrie profilul și tiparele VIN. `modules/*.json` conține rolul, protocolul, perechea CAN, viteza, sursa și verificarea. `readings/<rol>/<ecu>.json` descrie înregistrări și parametri cu DID/LID, biți, tip, factor, offset și unități. Upstream mai folosește `ecu-suppliers.json`, `live-presets.json`, `data/obd`, `data/dtc` și `data/recordings`. Încărcătorul de module acceptă ID-uri de 11 biți. Catalogul live rămâne legat de B78 în compunerea upstream.
- Upstream citește VIN prin OBD 09/02, scanează definițiile profilului, citește și poate șterge DTC, afișează Freeze Frame acolo unde îl poate decoda și oferă live data, grafice, CSV, replay și rapoarte. Simulatorul original reproduce B78. Profilurile Peugeot sunt date de cercetare, fără rute active în aplicație.
- Raportul nou se deschide din **Log → ECU report from saved log**. Citește un JSON exportat cu **Save log**. Păstrează răspunsuri pozitive F0FE, ora și CAN ID, iar dacă formatul documentat se potrivește afișează referința candidată. Jurnalul sursă păstrează și cereri, refuzuri, timeout-uri, alte răspunsuri. Exportul nu inițiază citiri și nu autentifică proveniența răspunsului.

## Sincronizare între PC și laptop

Prima configurare pe laptop, din directorul în care va sta proiectul.

```powershell
git clone --branch peugeot-2008 https://github.com/vuktm/PSA-Scan.git
Set-Location PSA-Scan
git remote add upstream https://github.com/wardy-uk1/PSA-Scan.git
git fetch upstream --tags
dotnet --version
dotnet build PsaScan.sln -c Release
dotnet test PsaScan.sln -c Release --no-build
```

La fiecare schimbare de calculator, folosește `git pull --ff-only origin peugeot-2008` pe ramura de dezvoltare, apoi publică progresul pe aceeași ramură cu `git push origin peugeot-2008`. Git pentru Windows folosește Git Credential Manager pentru autentificare. După instalarea .NET, deschide un terminal nou sau folosește executabilul din directorul de instalare.

Pentru actualizări upstream, cu arbore curat și după verificarea diferențelor.

```powershell
git fetch upstream --tags
git switch master
git merge --ff-only upstream/master
git push origin master
git switch peugeot-2008
git merge master
dotnet test PsaScan.sln -c Release
git push origin peugeot-2008
```

Pentru un executabil Windows autonom, rulează `dotnet publish src/PsaScan.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o src/PsaScan.App/bin/portable-win-x64`. Păstrează `data` și `servicebook` lângă executabil.

## Surse și licențe

- [PSA Scan](https://github.com/wardy-uk1/PSA-Scan/tree/e509337) este GPL-3.0. Simulatorul, biblioteca de protocoale și structura JSON provin din aplicația originală.
- [PSA-RE, revizia b4f092c](https://github.com/prototux/PSA-RE/tree/b4f092cdd1f8001bb20d1d11861ddaf6c6c76ef2) este Apache-2.0. Atribuire în `data/third-party/psa-re/NOTICE.md`. Importatorul existent `tools/import-psa-re.py` necesită Python și PyYAML doar dacă regenerăm cataloage. Build-ul .NET nu îl rulează.
- [arduino-psa-diag](https://github.com/ludwig-v/arduino-psa-diag) (GPL-3.0) ilustrează UDS/KWP pe CAN și oferă context de adresare. [PyPSADiag](https://github.com/Barracuda09/PyPSADiag) (GitHub detectează GPL-2.0) este o referință pentru diagnoză PSA în Python. Codul sau datele acestor două proiecte nu au fost importate.
- [Citroën ServiceBook](https://github.com/wardy-uk1/Citroen-ServiceBook) este sursa integrării Docs upstream, versiunea 0.8.0, revizia din `servicebook/SOURCE.md`. API-ul GitHub nu a identificat o licență separată în proiectul sursă. Nu s-au importat componente suplimentare.

## Următoarea sesiune

Înainte de conectarea la mașină, implementează și testează profilul executabil de captură exclusiv de citire. Apoi validează adaptorul pe laptop. A94 și K0 se testează individual. Până acum toate probele au fost efectuate pe PC, fără mașină sau adaptor.
