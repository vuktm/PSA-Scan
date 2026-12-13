# Peugeot Expert III (K0) – aproximativ 2020

Motorizarea și ECU sunt necunoscute. FAPlite nu a recunoscut modulele în proba utilizatorului. Din acest rezultat nu putem distinge între o limitare de profil, protocol, adaptor sau rută prin gateway. Testele au loc numai cu automobilul staționat și cu acordul proprietarului sau angajatorului. Sunt limitate la citire.

## Ce arată PSA-RE

[Fișa K0 din PSA-RE](https://github.com/prototux/PSA-RE/blob/b4f092cdd1f8001bb20d1d11861ddaf6c6c76ef2/cars/K0.yml) indică platforma EMP2, AEE2010.ev pentru versiunea generală și AEE2010.electric pentru cea electrică. Lista CMM mai include `EDC17C10_BR2` și `EDC17C60`. Cele trei familii studiate au aceeași rută documentată CAN-TP/UDS, `6A8 → 688`, și o citire de identificare `22 F0 FE`. Identificarea familiei cere dovezi suplimentare, deoarece adresa și DID-ul sunt comune. Toate sunt piste bibliografice pentru vehiculul nostru.

| Familie urmărită | Identificator PSA-RE | Fișiere DID în revizia studiată | Sursa |
|---|---|---:|---|
| Bosch MD1CS003 | `CMM_MD1CS003` | 348 | [AEE2010.ev](https://github.com/prototux/PSA-RE/tree/b4f092cdd1f8001bb20d1d11861ddaf6c6c76ef2/diag/AEE2010.ev/CMM/CMM_MD1CS003) |
| Delphi DCM6.2A | `DCM62` (familie candidată; sufixul A de verificat) | 301 | [AEE2010.full](https://github.com/prototux/PSA-RE/tree/b4f092cdd1f8001bb20d1d11861ddaf6c6c76ef2/diag/AEE2010.full/CMM/DCM62) |
| Delphi DCM7.1A | `CMM_DCM71` (familie candidată; sufixul A de verificat) | 336 | [AEE2010.ev](https://github.com/prototux/PSA-RE/tree/b4f092cdd1f8001bb20d1d11861ddaf6c6c76ef2/diag/AEE2010.ev/CMM/CMM_DCM71) |

Fișierele `ecu.yml` indică variante și referințe. Toate trei au `F0FE.yml` cu un câmp de 24 octeți și o referință BCD în octeții 22–24 ai datelor, după identificatorul UDS. Numărul de fișiere include definiții din sursă cu acces și scopuri diferite. Pentru un catalog activ se selectează doar citiri explicite, revizuite individual.

## Flux pentru un ECU necunoscut

1. Alege profilul K0 în **Vehicle → Read-only ECU identification** și apasă **Capture ECU identification**. Aplicația încearcă o citire VIN și o citire F0FE în sesiunea de diagnoză curentă, fără trimiterea vreunei cereri de schimbare a sesiunii. Jurnalul păstrează și răspunsurile negative sau lipsa răspunsului.
2. Deschide `ecu-report.json` din folderul afișat. Raportul JSON conține ora, ID-ul CAN al răspunsului, octeții răspunsului pozitiv F0FE și eventual referința candidată. Rezultatul `unresolved-ecu` indică un răspuns pozitiv cu model nedeterminat. Valoarea va lipsi pentru răspunsuri cu altă lungime, alt CAN ID sau BCD invalid. Poți analiza din nou un `traffic.json` salvat din **Log → ECU report from saved log**.
3. Compară referința cu varianta din PSA-RE și cu o a doua dovadă precum identificarea producătorului/ECU sau eticheta disponibilă. Păstrează cazul necunoscut dacă există mai multe potriviri. Pentru alte module, documentează separat echiparea și rutele constatate.

Profilul de cercetare este în `data/research/vehicles/peugeot-expert-k0.json`. În simulator, proba K0 păstrează octeții unui răspuns sintetic cu format necunoscut și generează raportul fără o referință de calibrare. Captura pe mașină și confirmarea printr-un catalog de referințe urmează în sesiunile următoare.
