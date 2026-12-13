# Vgate vLinker FS USB pe Windows

## Ce avem

PC principal pentru .NET, build și simulator. Laptop Windows pentru vLinker FS USB și mașina staționată. Driverul și portul COM al adaptorului se verifică pe laptop odată ce adaptorul este disponibil. Manualul Vgate descrie configurarea FTDI și 115200 baud pentru FORScan. PSA Scan lucrează prin COM virtual, serial 8N1, cu 38400 implicit și 115200 disponibil în interfață. Începem la 115200 când adaptorul este disponibil. Viteza USB/serială și bitrate-ul CAN sunt setări distincte. [Vgate](https://www.vgatemall.com/products-detail/i-19/) · [Manual Vgate](https://m.media-amazon.com/images/I/B1NcSBW-rSL.pdf) · [FTDI VCP](https://ftdichip.com/drivers/vcp%20drivers/)

| Strat | Implementarea upstream | De verificat |
|---|---|---|
| Serial | `SerialByteStream` și port COM. `ATZ`/ `ATI` pentru resetul adaptorului și identificare, apoi `ATE0`, `ATL0`, `ATS1`, `ATH0`, `ATCAF1`, `ATSP6`, `ATAT1` | COM, firmware adaptor și răspunsurile ASCII la 115200 |
| AT/ST | `ATSH`, `ATCRA`, `ATST` și comenzi de flow control `ATFCSH`, `ATFCSD`, `ATFCSM1`. `ATST` este o comandă AT, distinctă de extensiile ST | Suportul fiecărei comenzi folosite. Nu există dependență de extensiile ST în baza actuală. Orice extensie se ia din documentația firmware-ului și se probează separat |
| CAN | `ATSP6` configurează ISO 15765-4 CAN 11 biți, 500 kbit/s. Scanarea upstream are aceeași limită | Accesul prin gateway pentru fiecare mașină. Comutarea HS/MS pentru Ford nu confirmă acces la rețelele PSA. Alte viteze, pinout-uri și adrese extinse cer validare separată |
| ISO-TP | Formatarea, segmentarea și asamblarea sunt delegate adaptorului prin `ATCAF1`. Driverul parsează payloadurile ELM și are fallback la flow control implicit | Cadru unic, răspuns multiframe, filtrare, timeout și revenire după erori pe adaptorul concret |
| UDS / KWP2000 | Protocoale de aplicație peste CAN în `Core/Protocols`. KWP peste K-line / ISO 14230 necesită un transport diferit de ruta CAN curentă | Protocolul fiecărui ECU și traseul real prin OBD. Nu presupune suport K-line deoarece există clasa KWP |
| Captură | `TrafficLog` păstrează cererile și răspunsurile schimbate prin `IDiagnosticChannel`, inclusiv payloadurile reasamblate | Un monitor CAN pasiv are nevoie de o implementare și validare separată. Exportul de log curent nu conține toate cadrele de pe magistrală |

## Ordinea primei probe

1. Confirmă hardware-ul și COM-ul în Device Manager, apoi inițializarea adaptorului și bannerul prin calea de captură din build-ul de test verificat.
2. Pe mașina staționată, pornește cu VIN standard și identificarea ECU motor pe o rută justificată. Exersează planul și filtrul exclusiv de citire înainte de orice transmisie la vehicul. La răspuns negativ sau lipsa răspunsului, salvează dovada și analizeaz-o înainte de extinderea testului.
3. Înregistrează local modelul mașinii, starea contactului, identificarea adaptorului, COM, viteza, ruta, ora, payloadurile și rezultatul. Pentru Expert cere acordul proprietarului sau angajatorului. Interfața upstream include comenzi de ștergere a erorilor, deci folosește pentru probă doar fluxul dedicat după implementarea și verificarea filtrului.
