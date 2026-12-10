#pragma once

// Device IDs sent in the X-Device-Id HTTP header so the backend knows which
// board is talking
const char *DEVICE_ID_GATE = "ARDUINO-GATE-01";
const char *DEVICE_ID_RADAR = "ARDUINO-HAZARD-02";

// C# backend API endpoints
const char *API_PATH_TELEMETRY = "/api/telemetry/event";
const char *API_PATH_RADAR_STATE = "/api/devices/ARDUINO-HAZARD-02/state";

// Event names (must match the C# TelemetryController strings)
const char *EVENT_CRANE_RADAR = "CRANE_RADAR";
const char *EVENT_BREACH_START = "BREACH_START";
const char *EVENT_BREACH_END = "BREACH_END";
const char *EVENT_LOCAL_ACK = "LOCAL_ACK";
const char *EVENT_CLIMATE_DATA = "CLIMATE_DATA";
const char *EVENT_HEARTBEAT = "HEARTBEAT";
const char *EVENT_SECURITY_TAMPER = "SECURITY_TAMPER";

// BLE Beacon matching (nRF Connect local names, e.g. "WORKER-01")
const char *BEACON_NAME_PREFIX = "WORKER-";
const char *KNOWN_BEACON_IDS[] = {"WORKER-01", "WORKER-02", "WORKER-03"};
const int KNOWN_BEACON_COUNT = 3;

// Zone status strings
const char *ZONE_ACTIVE = "ACTIVE";
const char *ZONE_PAUSED = "PAUSED";

// Timers in milliseconds (1000 ms = 1 second) - used with millis() instead of
// delay()
const unsigned long HEARTBEAT_INTERVAL_MS =
    5000; // Tell backend we are alive every 5s
const unsigned long CLIMATE_INTERVAL_MS =
    30000; // Send temp & humidity every 30s
const unsigned long STATE_POLL_INTERVAL_MS =
    1500; // Check if worker ACKed on phone every 1.5s
const unsigned long BREACH_COOLDOWN_MS =
    5000; // Clear alarm after 5s without close signal
const unsigned long RSSI_DEBOUNCE_MS =
    1500; // Legacy debounce constant
const unsigned long ALARM_BLINK_INTERVAL_MS =
    250; // Fast red blink + beep speed during alarm
const unsigned long ACK_COOLDOWN_MS =
    5000; // 5s grace period after ACK so worker can walk away
const unsigned long TAMPER_COOLDOWN_MS =
    5000; // Avoid spamming tamper events on one bump
const unsigned long WIFI_RETRY_INTERVAL_MS =
    10000; // Retry Wi-Fi every 10s when offline
const unsigned long BACKEND_OFFLINE_BACKOFF_MS =
    30000; // Pause HTTP retries 30s if backend is offline
const unsigned long BOOT_SPLASH_DURATION_MS =
    2500; // Show diagnostic splash for 2.5s at power-up
const int WATCHDOG_TIMEOUT_MS = 2000; // Auto-reboot board if loop freezes > 2s

// BLE RSSI filter & physical sensor thresholds
const int RSSI_WINDOW_SIZE =
    5; // Average the last 5 BLE readings to smooth out noise
const int RSSI_ALARM_THRESHOLD =
    -25; // ~2m distance (-55 is closer/stronger than -65)
const float HIGH_TEMP_THRESHOLD_C =
    30.0f; // Show red warning border on Gate #1 above 30 C
const float TAMPER_DELTA_G_THRESHOLD =
    0.6f; // Resting gravity is 1.0g; >0.6g jump = board hit/moved
