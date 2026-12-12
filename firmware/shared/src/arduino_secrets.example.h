#pragma once

// Copy this file to "arduino_secrets.h" in the same folder and fill in real values.
// "arduino_secrets.h" is in .gitignore so real Wi-Fi passwords and keys never go to GitHub.

const char* WIFI_SSID = "YOUR_WIFI_NAME";
const char* WIFI_PASS = "YOUR_WIFI_PASSWORD";

// Production Dokploy HTTPS domain (port 443 automatically uses WiFiSSLClient TLS;
// for local laptop HTTP testing, set SERVER_HOST = "192.168.x.x" and SERVER_PORT = 8080)
const char* SERVER_HOST = "dangerzone.mercantec.tech";
const int SERVER_PORT = 443;

// Default BLE UUID for Hjelm 1 (Hjelm 2 and Hjelm 3 are also built into safety_protocol.h)
const char* WORKER_BEACON_UUID = "f7826da6-4fa2-4e98-8024-bc5b71e0893e";

// Public HTTPS URL shown as QR code on Gate Node #1
const char* CHECKIN_URL = "https://dangerzone.mercantec.tech/";

// Shared secrets for 60s TOTP PIN and HMAC-SHA256 signing
// Must match Security__TotpSeed and Security__HmacSharedSecret in Dokploy
#define TOTP_SECRET_KEY "20261117"
const char* SHARED_SECRET_KEY = "byggeplads-hmac-secret-key-2026-h3";
