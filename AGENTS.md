# PSA Scan – dezvoltare Peugeot

- Lucrează în `peugeot-2008`. `origin` este fork-ul `vuktm/PSA-Scan`, `upstream` este `wardy-uk1/PSA-Scan`. Rezervă `master` pentru sincronizare fast-forward cu upstream.
- Citește `PROGRESS.md` înainte de a continua. Actualizează `PROGRESS.md`, `CHANGELOG.md` și documentul mașinii sau adaptorului când se schimbă rezultatele.
- Păstrează fluxurile și formatul datelor upstream. Verifică sursa, versiunea și licența înainte de a importa definiții. O informație din documentație devine confirmată pe mașină după o probă reproductibilă.
- Pe PC rulează simulatorul și testele automate. Pentru probele pe laptop, auto staționat, acordul proprietarului sau angajatorului pentru Expert, și numai planul de citire validat în simulator. Fără ștergere DTC, sesiuni necunoscute, scanări brute de adrese, actuatoare, regenerări, adaptări, codări sau firmware.
- Păstrează logurile originale local. Pentru GitHub folosește fixture-uri sintetice sau extrase anonimizate, verificate pentru VIN, serii, date ale proprietarului și alte date identificabile.
- Rulează `dotnet build PsaScan.sln -c Release` și `dotnet test PsaScan.sln -c Release --no-build` înainte de publicare.
