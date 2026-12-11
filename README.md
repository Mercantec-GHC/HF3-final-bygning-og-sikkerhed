# Byggeplads Safety System (H3 Project)

IoT-baseret adgangs- og farezoneovervågning på byggepladser uden GPS og uden tunge native mobilapps.
Udviklet af **Oleh & Roman** (`Person A`: Hardware & Embedded C++ | `Person B`: C# .NET 8 Backend, PWA & Security).

---

## Projektstruktur (Monorepo)

```text
H3-project/
├── AGENTS.md                        # AI-agent regler, API-kontrakt og MoSCoW-scope
├── README.md                        # Projektoversigt og mappestruktur
├── docker-compose.yml               # PostgreSQL 16 til lokal udvikling
├── docker-compose.dokploy.yml       # Web, API, migrering og privat PostgreSQL
├── docs/                            # Projekt- og arkitekturdokumentation
│   ├── architecture.md              # Systemarkitektur, Mermaid-diagrammer, DB-model & DoD
│   ├── plan-person-a.md             # Dag-for-dag arbejdsplan for Person A (Hardware & C++)
│   ├── plan-person-b.md             # Dag-for-dag arbejdsplan for Person B (C# Backend & Frontend)
│   ├── git-workflow.md              # Git-branching model (main, dev, feat/person-a, feat/person-b)
│   └── images/                      # Visuelle arkitekturdiagrammer fra projektgrundlaget
├── firmware/                        # [PERSON A] 2 × Arduino MKR WiFi 1010 + IoT Carrier (C++)
│   ├── gate-node-01/                # Arduino #1: QR-kode, 60s TOTP PIN, HTS221 Klima
│   ├── hazard-radar-02/             # Arduino #2: BLE RSSI-radar (5-pkt filter), Sirene, Touch0, LSM6DS3
│   └── shared/                      # Fælles C++ headers (protokol, HMAC-SHA256, TOTP, secrets)
├── backend/                         # [PERSON B] C# .NET 8 Web API, SignalR, EF Core & Web Push
│   ├── ByggepladsSafety.sln
│   └── src/
│       └── ByggepladsSafety.Api/
│           ├── ByggepladsSafety.Api.csproj
│           ├── appsettings.json
│           ├── Controllers/         # REST API controllers (Telemetry, Shifts, Incidents, Devices, Alerts)
│           ├── Data/                # EF Core SafetyDbContext & Migrations
│           ├── Hubs/                # SafetyHub (SignalR real-time WebSockets)
│           ├── Middleware/          # HmacAuthenticationMiddleware (Should Have)
│           ├── Models/              # Entities (Worker, Shift, Incident, DeviceState) & DTOs
│           └── Services/            # HeartbeatMonitor, WebPush, TotpPin, DmiWeather BackgroundService
└── frontend/                        # [PERSON B] Vanilla JS (ES6+), HTML5, CSS3 & Service Worker
    ├── pwa/                         # Arbejder Mobil PWA (Check-in, Grøn/Rød Alarm, sw.js, manifest.json)
    │   ├── css/
    │   ├── js/
    │   └── assets/
    └── dashboard/                   # Formand Dashboard (Live status, Nødknapper, Security Audit Log)
        ├── css/
        ├── js/
        └── assets/
```

---

## Drift på Dokploy

Brug `./docker-compose.dokploy.yml` fra `main`. Domænet peger på `web` på port 3000 med TLS ved Cloudflare. Nginx videresender både PWA, dashboard, API og SignalR til ASP.NET Core på det private net. Ingen værtsporte skal åbnes.

Websiderne omdirigerer HTTP til HTTPS. De to signerede Arduino-kald understøtter fortsat HTTP af hensyn til den nuværende firmware. HMAC beskytter mod ændringer, men krypterer ikke indholdet.

- Angiv et ledigt privat subnet i `DANGERZONE_SUBNET` (fx et /28). Kun `web` er også på `dokploy-network`.
- Behold `POSTGRES_USER`, `POSTGRES_PASSWORD` og `POSTGRES_DB` for den tilknyttede volumen. Standardnavnet er `byggeplads-postgres-data`. Brug et særskilt `POSTGRES_VOLUME` til andre miljøer.
- Sæt `ConnectionStrings__SafetyDb` til `Host=postgres;Database=<databasenavn>;Username=safety_app;Password=<særskilt adgangskode>`. Engangsjobbet `migrate` anvender EF-migreringer og rettigheder fra `incident-append-only.sql`, før API'et starter. Kun databasen og migreringsjobbet får administratorens adgangskode.
- Brug uafhængige, hemmelige værdier til `Security__OperatorApiKey`, `Security__HmacSharedSecret` og `Security__TotpSeed`. Brug operatørnøglen på `/dashboard.html`. Enhedernes lokale konfiguration skal matche de to sidstnævnte værdier. Eksempelværdier i repoet er offentlige.
- Web Push bruger `WebPush__Subject`, `WebPush__PublicKey` og `WebPush__PrivateKey`. Bevar nøgleparret ved genudrulning.

Kontrollér efter deploy, at `migrate` er afsluttet med kode 0, at `/healthz` og `/api/incidents` svarer med HTTP 200, og at forsiden viser “Forbundet”.

## Lokal backend-konfiguration

1. Kopier `.env.example` til `.env`, og vælg sikre lokale PostgreSQL-værdier.
2. Start databasen: `docker compose up -d postgres`.
3. Gem PostgreSQL-forbindelsen i User Secrets:
   ```bash
   dotnet user-secrets set "ConnectionStrings:SafetyDb" "Host=localhost;Port=5432;Database=byggeplads_safety;Username=safety_admin;Password=<password>" --project backend/src/ByggepladsSafety.Api/ByggepladsSafety.Api.csproj
   ```
4. Gem HMAC, TOTP og Web Push-secrets i User Secrets eller production environment variables. Se `backend/src/ByggepladsSafety.Api/appsettings.example.json` for nøglestrukturen.
5. Anvend EF Core-migreringen:
   ```bash
   dotnet ef database update --project backend/src/ByggepladsSafety.Api/ByggepladsSafety.Api.csproj --startup-project backend/src/ByggepladsSafety.Api/ByggepladsSafety.Api.csproj
   ```
6. Efter migreringen, opret append-only rollen ved at køre `backend/scripts/incident-append-only.sql` som PostgreSQL-administrator. Indsæt derefter et sikkert password på `safety_app` og brug kun denne rolle i runtime-appen.

HMAC er deaktiveret i Development-konfigurationen og aktiveres som standard i production. Produktionsmiljøet skal afslutte opstarten, hvis `Security:HmacSharedSecret` eller `Security:OperatorApiKey` mangler. Formand Dashboard sender operator-nøglen i `X-Operator-Key`; PWA-ACK sender det aktuelle 4-cifrede PIN i `X-Worker-Pin`.

## Web Push-konfiguration

Opret lokale VAPID-nøgler med `pwsh -File backend/scripts/Generate-VapidKeys.ps1`. Nøglerne gemmes i .NET User Secrets og vises ikke i output; commit dem aldrig. Produktion skal bruge tilsvarende secret/environment configuration. PWA'en henter den offentlige nøgle fra `GET /api/push/public-key`. Push sendes til arbejdere med en gemt browser-subscription og en aktiv vagt; subscription opbevares i `Worker.PushSubscriptionJson`.

Manifest og Service Worker hostes fra backendens `wwwroot` (`/manifest.json`, `/sw.js`). Web Push kræver HTTPS (localhost er tilladt i udvikling), brugerens tilladelse og en gyldig subscription. Verificering på en fysisk låst telefon kræver en tilgængelig Android/iOS-enhed.

---

## Dokumentation

* [AGENTS.md](./AGENTS.md) — Regler for AI-agenter og fælles API-kontrakt.
* [docs/architecture.md](./docs/architecture.md) — Systemarkitektur, MoSCoW DoD og PostgreSQL datamodel.
* [docs/plan-person-a.md](./docs/plan-person-a.md) — Arbejdsplan for **Person A** (`firmware/`).
* [docs/plan-person-b.md](./docs/plan-person-b.md) — Arbejdsplan for **Person B** (`backend/` & `frontend/`).
* [docs/git-workflow.md](./docs/git-workflow.md) — Git-strategi (`main`, `dev`, `feat/person-a`, `feat/person-b`).

---

## Hardware Pinout & Firmware Opsætning (`MKR WiFi 1010 + IoT Carrier`)

Begge `Arduino MKR WiFi 1010`-boards sidder direkte i `Arduino MKR IoT Carrier` (intern bus, ingen løse ledninger):

| Komponent | Pin / Interface | Anvendelse |
| :--- | :--- | :--- |
| **NINA-W102** (`Wi-Fi + BLE`) | Indbygget (`SPI` / `UART`) | Samtidig Wi-Fi (`WiFiNINA`) og BLE-scanner (`ArduinoBLE`) — kræver NINA firmware `3.0.1+` |
| **5 × RGB LED** (`DotStar`) | `D5` (`DATAPIN`), `D4` (`CLOCKPIN`) | Grøn (`IDLE`) / blinkende rød (`ALARM_ACTIVE`) |
| **Buzzer** (Sirene) | `D7` | Lokal Fail-Safe alarmsirene (`1800 Hz`) |
| **Touch-knapper** (`Touch0–4`) | `MCHPTouch` | `Touch0`: Lokal alarmkvittering (`LOCAL_ACK`) |
| **TFT Display** (`ST7789`) | `SPI` + `D3` (`Backlight`) | QR-kode og 60s TOTP PIN på `Arduino #1` |
| **HTS221 & LSM6DS3** | Intern `I2C` (`Wire`) | Klima (`Temp/Fugt`) og sabotage-accelerometer (`Tamper`) |

### Opsætning af fælles bibliotek (`firmware/shared/`)
1. Kopier eller symlink `firmware/shared/` ind i din lokale Arduino-biblioteksmappe som `ByggepladsShared` (fx `Documents/Arduino/libraries/ByggepladsShared`).
2. Installer følgende biblioteker i Arduino Library Manager: `WiFiNINA`, `ArduinoBLE`, `Arduino_MKRIoTCarrier`, `ArduinoJson`, `Adafruit SleepyDog`, og `QRCode` (ricmoo).
3. Kopier `firmware/shared/src/arduino_secrets.example.h` til `firmware/shared/src/arduino_secrets.h` og udfyld Wi-Fi, backend-IP, `CHECKIN_URL` og `SHARED_SECRET_KEY` (`arduino_secrets.h` ignoreres af Git).
4. Flash `firmware/gate-node-01/gate-node-01.ino` til **Arduino #1** og `firmware/hazard-radar-02/hazard-radar-02.ino` til **Arduino #2** (board: **Arduino MKR WiFi 1010**).
