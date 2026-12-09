#pragma once

// Copy this file to "arduino_secrets.h" in the same folder and fill in real values.
// "arduino_secrets.h" is in .gitignore so real Wi-Fi passwords and keys never go to GitHub.

const char* WIFI_SSID = "YOUR_WIFI_NAME";
const char* WIFI_PASS = "YOUR_WIFI_PASSWORD";

// Local LAN IP and HTTP port of Person B's laptop running the C# backend
// (Note to self: double-check http port in backend launchSettings.json before demo)
const char* SERVER_HOST = "192.168.1.100";
const int SERVER_PORT = 5000;

// BLE UUID of the beacon on the worker's helmet
const char* WORKER_BEACON_UUID = "f7826da6-4fa2-4e98-8024-bc5b71e0893e";

// Public HTTPS URL (Cloudflare Tunnel) shown as QR code on Gate Node #1
// Points to "/" because the worker PWA (index.html) is served from wwwroot root
const char* CHECKIN_URL = "https://safety.byggeplads.dk/";

// Shared secrets for 60s TOTP PIN and HMAC-SHA256 signing
// TOTP_SECRET_KEY matches Security:TotpSeed ("20261117" in appsettings.Development.json)
// SHARED_SECRET_KEY matches Security:HmacSharedSecret on the C# backend
#define TOTP_SECRET_KEY "20261117"
const char* SHARED_SECRET_KEY = "byggeplads-hmac-secret-key-2026-h3";
