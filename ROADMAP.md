# Roadmap

| Etapă | Livrabil | Stare |
|---|---|---|
| 1. Bază | Fork, upstream, mediu .NET 8, build upstream și simulator, documentație hardware și arhitectură | Bază compilată pe PC |
| 2. Peugeot 2008 (A94) | Profil 2017, 1.6 BlueHDi 100 CP, inventar și confirmare ECU, module, adrese și parametri | Profil de cercetare și captură de identificare verificată în simulator |
| 2. Peugeot Expert III (K0) | Identificare motorizare și ECU, verificare gateway, inventar de module; FAPlite nu a recunoscut modulele în proba utilizatorului | Candidați PSA-RE și captură de identificare verificată în simulator |
| 3. Diagnoză | VIN și ECU, scanare modul cu modul, DTC și Freeze Frame, live data OEM, dorit vs. real, grafice, CSV și rapoarte | B78 are o parte din fluxuri în upstream. Adaptarea la Peugeot urmează validării |
| 3. Captură | Sesiuni cu metadate, payloaduri brute, replay, captură CAN reală și export pentru analiză/AI; detecția anomaliilor după validarea datelor | Logul de diagnoză upstream și raportul offline F0FE sunt disponibile |
| 4. Funcții avansate | Actuatoare, adaptări, inițializări, resetări, codare injectoare, DPF, BSI, activări și backup/restaurare ECU | Etapă viitoare, cu implementare, validare și aprobare separate |

## Suport pentru mai multe generații

Separă profilul vehiculului, ruta de diagnoză și familia/revizia ECU. Identitatea modulului include rolul și ruta (magistrală, format CAN, IDs, protocol); catalogul citirilor depinde apoi de familia și revizia ECU. Păstrează sursa, commitul și starea verificării la nivel de definiție. Rezervă asocierea automată pentru potriviri unice. Un ECU care răspunde, dar are o identitate ambiguă, rămâne necunoscut și produce dovezi pentru analiză.

1. Mută alegerea catalogului OEM, presetărilor și decodoarelor Freeze Frame de la calea B78 fixă la profilul selectat. Păstrează înregistrarea demonstrativă B78 și catalogul generic SAE distincte.
2. Extinde fluxul de captură după primele probe. Versiunea curentă permite două citiri pe rute fixate, salvează jurnal per sesiune și acoperă în teste blocarea cererilor nepermise, răspunsul pozitiv, refuzul, timeout-ul și deconectarea adaptorului.
3. Pe laptop, testează adaptorul, apoi pe A94 citește VIN și identificarea ECU motor. Pe K0, confirmă motorizarea și identitatea ECU înainte de sondarea controlată a altor module. Verifică accesul prin gateway înainte de a adăuga rute.
4. Promovează fiecare definiție din `data/research/vehicles` numai după ce există suficiente dovezi pentru ruta și citirea ei. Testează decodarea, lungimea, pozițiile de biți și unitățile înainte de afișarea ca valoare reală.
