# Peugeot 2008 (A94) – 2017, 1.6 BlueHDi 100 CP

Date furnizate de utilizator: model, an, motorizare, putere și adaptor vLinker FS USB. Confirmări prin comunicație pe acest exemplar: **zero**. VIN-ul, codul motorului, echiparea și identificările ECU urmează să fie citite pe laptop.

[Fișa familiei A9/A94](https://github.com/prototux/PSA-RE/blob/b4f092cdd1f8001bb20d1d11861ddaf6c6c76ef2/cars/A9.yml) încadrează 2008 A94 la PF1/AEE2010.eco. Tabelul transmite rezultate de documentare pentru această arhitectură și piste de verificare. Perechile sunt în hexazecimal, **cerere → răspuns**. Un nod poate exista în documentația arhitecturii și să lipsească din echiparea exemplară sau să fie inaccesibil prin OBD. [Tabelul nodurilor AEE2010.eco](https://github.com/prototux/PSA-RE/blob/b4f092cdd1f8001bb20d1d11861ddaf6c6c76ef2/nodes/AEE2010.eco.yml)

| Modul sau funcție | Candidat din documentație | Date urmărite la validare |
|---|---|---|
| ECU motor (CMM) | `6A8 → 688`. `EDC17C60` apare în familia A9 alături de alte modele ECU | Referințe software/hardware, DTC, freeze frame, MAF/MAP, EGR, turbo, injectoare și rampă |
| BSI | `752 → 652`, candidat BSI2010 | Identificare, DTC, tensiune, stări alimentare |
| ABS/ESP | `6AD → 68D`, ABSMK100 / ESPMK100. Definiția ABSMK100 indică KWP-PSA2000 | Identificare, DTC, turații roți și semnale disponibile |
| Airbag | `744 → 644`, candidat RBG_UDS | Identificare și DTC |
| Servodirecție | `6B5 → 695`, candidați DAE, DAE_A515, DAE_UDS | Identificare, DTC, unghi/cuplu unde sunt expuse |
| Climatizare | `76D → 66D`, variante TDC după echipare | Identificare, temperaturi și valori comandate/măsurate unde sunt expuse |
| Tablou de bord | `75F → 65F`, candidat CLUSTER_UDS | Identificare și DTC |
| Multimedia | `764 → 664` pentru BTEL, sau `760 → 660` pentru radio (RAD) | Modelul unității, versiune și DTC |
| SCR/AdBlue, NOx | Adresa unui modul separat rămâne necunoscută. Verifică mai întâi ce expune CMM | Nivel, temperatură, presiune, dozare, stare SCR/NOx și erori expuse |
| DPF/FAP | CMM este punctul de plecare. Adresa unui modul dedicat rămâne necunoscută | Presiune diferențială, temperaturi, funingine, cenușă, distanță de la regenerare și stare |
| Eolys / aditiv | ADDGO apare pe LIN, cu perechea de diagnoză documentată `775 → 675`. Accesul prin gateway și echiparea rămân de confirmat | Cantitate, dozare și erori ale sistemului de aditivare |
| Alte module | BVA `6A9 → 689`, AAS `75D → 65D`, HDC `742 → 642`, BTA `77C → 67C`, EMF `765 → 665`, potrivit echipării | Inventar după identificare, apoi DTC și parametrii disponibili |

Pentru MAF, MAP, comandă EGR, turbo, presiune rampă și dozare, salvează perechi dorit/real acolo unde ambele valori există. Pentru injectoare notează unitățile, cilindrul și condiția de măsurare. DID-urile, PID-urile și formulele OEM pentru această mașină intră în profilul executabil după identificarea calculatorului și validarea răspunsurilor. Starea actuală este în `data/research/vehicles/peugeot-2008-a94.json`.

## Captura de identificare

Fluxul dedicat face o citire VIN și o citire UDS `22 F0 FE` la `6A8 → 688`. PSA-RE documentează această citire pentru candidați ai familiei A9, inclusiv EDC17C60 și MD1CS003. Suportul pe acest A94 urmează să fie verificat. Simulatorul salvează un răspuns sintetic complet care produce referința candidată `012008` și lasă familia ECU nedeterminată. [EDC17C60 în PSA-RE](https://github.com/prototux/PSA-RE/blob/b4f092cdd1f8001bb20d1d11861ddaf6c6c76ef2/diag/AEE2004.ev/CMM/EDC17C60/ecu.yml) · [MD1CS003 în PSA-RE](https://github.com/prototux/PSA-RE/blob/b4f092cdd1f8001bb20d1d11861ddaf6c6c76ef2/diag/AEE2010.ev/CMM/CMM_MD1CS003/ecu.yml)
