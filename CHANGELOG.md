# Changelog – ramura Peugeot

## 2026-12-13

- Bază upstream `v0.3.0-alpha`, commit `e509337`, build Release și executabil Windows autonom.
- Profiluri de cercetare separate pentru Peugeot 2008 A94 și Expert K0, inventar și surse PSA-RE cu revizie fixată.
- În pagina Log, un raport JSON offline extrage răspunsurile UDS F0FE dintr-un jurnal salvat și păstrează octeții originali. Semnalează ECU necunoscut și poate extrage o referință de calibrare candidată. Testele folosesc răspunsuri sintetice și transportul Simulator.
- Testul upstream de formatare zecimală folosește explicit cultura invariantă, păstrând formatarea regională a aplicației.
