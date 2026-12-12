#pragma once

// Device IDs sent in the X-Device-Id HTTP header so the backend knows which board is talking
const char* DEVICE_ID_GATE = "ARDUINO-GATE-01";
const char* DEVICE_ID_RADAR = "ARDUINO-HAZARD-02";

// C# backend API endpoints
const char* API_PATH_TELEMETRY = "/api/telemetry/event";
const char* API_PATH_RADAR_STATE = "/api/devices/ARDUINO-HAZARD-02/state";

// Pre-seeded helmet BLE UUIDs (match HelmetCatalog.cs in C# backend)
const char* HJELM_1_UUID = "f7826da6-4fa2-4e98-8024-bc5b71e0893e";
const char* HJELM_2_UUID = "f7826da6-4fa2-4e98-8024-bc5b71e0893f";
const char* HJELM_3_UUID = "f7826da6-4fa2-4e98-8024-bc5b71e08940";

// Event names (must match the C# TelemetryController strings)
const char* EVENT_CRANE_RADAR = "CRANE_RADAR";
const char* EVENT_LOCAL_ACK = "LOCAL_ACK";
const char* EVENT_AUTO_CLEAR = "AUTO_CLEAR";
const char* EVENT_CLIMATE_DATA = "CLIMATE_DATA";
const char* EVENT_HEARTBEAT = "HEARTBEAT";
const char* EVENT_SECURITY_TAMPER = "SECURITY_TAMPER";

// Zone status strings
const char* ZONE_ACTIVE = "ACTIVE";
const char* ZONE_PAUSED = "PAUSED";

// Timers in milliseconds (1000 ms = 1 second) - used with millis() instead of delay()
const unsigned long HEARTBEAT_INTERVAL_MS = 5000;        // Tell backend we are alive every 5s
const unsigned long CLIMATE_INTERVAL_MS = 30000;         // Send temp & humidity every 30s
const unsigned long STATE_POLL_INTERVAL_MS = 1500;       // Check if worker ACKed on phone every 1.5s
const unsigned long RSSI_DEBOUNCE_MS = 1500;             // Worker must stay close for 1.5s before alarm
const unsigned long BEACON_LOST_TIMEOUT_MS = 1200;       // Cancel debounce if signal disappears
const unsigned long ALARM_RELEASE_MS = 3000;             // Stop alarm 3s after worker walks away
const unsigned long ALARM_BLINK_INTERVAL_MS = 250;       // Fast red blink + beep speed during alarm
const unsigned long ACK_COOLDOWN_MS = 5000;              // 5s grace period after manual ACK
const unsigned long TAMPER_COOLDOWN_MS = 5000;           // Avoid spamming tamper events on one bump
const unsigned long WIFI_RETRY_INTERVAL_MS = 10000;      // Retry Wi-Fi every 10s when offline
const unsigned long BACKEND_OFFLINE_BACKOFF_MS = 30000;  // Pause HTTP retries 30s if backend is offline
const unsigned long BOOT_SPLASH_DURATION_MS = 2500;      // Show diagnostic splash for 2.5s at power-up
const int WATCHDOG_TIMEOUT_MS = 2000;                    // Auto-reboot board if loop freezes > 2s

// BLE RSSI filter & physical sensor thresholds
const int RSSI_WINDOW_SIZE = 5;              // Average the last 5 BLE readings to smooth out noise
const int RSSI_ALARM_THRESHOLD = -60;        // ~1.5-2m danger zone trigger threshold
const int RSSI_RELEASE_THRESHOLD = -68;      // Hysteresis threshold when worker steps back
const float HIGH_TEMP_THRESHOLD_C = 30.0f;   // Show red warning border on Gate #1 above 30 C
const float TAMPER_DELTA_G_THRESHOLD = 0.6f; // Resting gravity is 1.0g; >0.6g jump = board hit/moved
