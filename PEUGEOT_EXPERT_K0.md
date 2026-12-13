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

1. După verificarea filtrului exclusiv de citire, capturează întâi identitatea vehiculului și răspunsul ECU pe ruta aprobată. Păstrează și răspunsurile negative sau lipsa răspunsului în jurnalul complet.
2. În aplicație, salvează jurnalul sau deschide unul existent din **Log → ECU report from saved log**. Raportul JSON conține ora, ID-ul CAN al răspunsului, octeții răspunsului pozitiv F0FE și eventual referința candidată. Rezultatul este `unresolved-ecu` până la verificarea familiei. Valoarea va lipsi pentru răspunsuri cu altă lungime, alt CAN ID sau BCD invalid. Nu folosi un răspuns pozitiv drept dovadă a modelului sau a echipării.
3. Compară referința cu varianta din PSA-RE și cu o a doua dovadă precum identificarea producătorului/ECU sau eticheta disponibilă. Păstrează cazul necunoscut dacă există mai multe potriviri. Pentru alte module, documentează separat echiparea și rutele constatate.

Profilul de cercetare este în `data/research/vehicles/peugeot-expert-k0.json`. Exportul offline a fost testat pe PC. Captura directă de identificare și catalogul de potrivire automată rămân de implementat.
