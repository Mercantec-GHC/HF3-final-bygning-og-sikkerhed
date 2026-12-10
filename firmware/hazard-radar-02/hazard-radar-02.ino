#include <SPI.h>
#include <math.h>
#include <WiFiNINA.h>
#include <ArduinoBLE.h>
#include <Arduino_MKRIoTCarrier.h>
#include <ArduinoJson.h>
#include <Adafruit_SleepyDog.h>
#include <safety_protocol.h>
#include <safety_crypto.h>
#include <arduino_secrets.h>

MKRIoTCarrier carrier;
WiFiClient wifiClient;

// Main radar state machine
enum RadarState {
  IDLE,         // Safe: green LEDs, buzzer off
  DETECTING,    // Worker detected nearby: counting 1.5s debounce before triggering alarm
  ALARM_ACTIVE  // Confirmed danger: blinking red LEDs + siren until someone ACKs
};

RadarState currentState = IDLE;
unsigned long detectStartTime = 0;
unsigned long lastTagSeenTime = 0;
unsigned long lastPrintTime = 0;
unsigned long lastStatePollTime = 0;
unsigned long lastBlinkTime = 0;
unsigned long lastWifiAttemptTime = 0;
unsigned long lastAckTime = 0;
unsigned long lastTamperSentTime = 0;
unsigned long backendRetryAfter = 0;
bool inAckCooldown = false;
bool alarmBlinkOn = false;
bool wdtEnabled = false;
bool zonePaused = false;
bool isManualTestAlarm = false;
bool isBeaconAlarm = false;
unsigned long releaseStartTime = 0;

// TEMP for testing in the library: true = LEDs still blink, but the siren is silent.
// Set back to false for the final demonstration.
const bool SIREN_MUTED = true;

// Circular buffer for the last 5 BLE RSSI readings (smooths out signal jumps from metal/concrete)
int rssiSamples[RSSI_WINDOW_SIZE];
int rssiIndex = 0;
int rssiCount = 0;
int lastAvgRssi = -100;
const char* activeBeaconUuid = WORKER_BEACON_UUID;

// Clear old RSSI history after an alarm is acknowledged
void resetRssiFilter() {
  rssiIndex = 0;
  rssiCount = 0;
  lastAvgRssi = -100;
}

// Add one new RSSI reading into the 5-slot ring buffer and return the average
int updateRssiAverage(int newRssi) {
  rssiSamples[rssiIndex] = newRssi;
  rssiIndex = (rssiIndex + 1) % RSSI_WINDOW_SIZE; // Wrap back to 0 after slot 4

  if (rssiCount < RSSI_WINDOW_SIZE) {
    rssiCount++; // Only divide by how many slots are actually filled at startup
  }

  long sum = 0;
  for (int i = 0; i < rssiCount; i++) {
    sum += rssiSamples[i];
  }

  return (int)(sum / rssiCount);
}

const char* currentZoneName() {
  return zonePaused ? ZONE_PAUSED : ZONE_ACTIVE;
}

// Show diagnostic boot screen (Device ID, Wi-Fi IP, NTP status) for 2.5s at startup
void showBootSplash() {
  carrier.display.fillScreen(ST77XX_BLACK);
  carrier.display.setTextColor(ST77XX_CYAN);
  carrier.display.setTextSize(2);
  carrier.display.setCursor(42, 45);
  carrier.display.print("BOOT CHECK");

  carrier.display.setTextColor(ST77XX_WHITE);
  carrier.display.setTextSize(1);
  carrier.display.setCursor(36, 90);
  carrier.display.print("ID: ");
  carrier.display.print(DEVICE_ID_RADAR);

  carrier.display.setCursor(36, 115);
  carrier.display.print("IP: ");
  if (WiFi.status() == WL_CONNECTED) {
    carrier.display.setTextColor(ST77XX_GREEN);
    carrier.display.print(WiFi.localIP());
  } else {
    carrier.display.setTextColor(ST77XX_YELLOW);
    carrier.display.print("OFFLINE (FAIL-SAFE)");
  }

  carrier.display.setTextColor(ST77XX_WHITE);
  carrier.display.setCursor(36, 140);
  carrier.display.print("NTP: ");
  if (WiFi.status() == WL_CONNECTED && WiFi.getTime() > 0) {
    carrier.display.setTextColor(ST77XX_GREEN);
    carrier.display.print("SYNCED");
  } else {
    carrier.display.setTextColor(ST77XX_YELLOW);
    carrier.display.print("WAITING...");
  }

  unsigned long startWait = millis();
  while (millis() - startWait < BOOT_SPLASH_DURATION_MS) {
    // Non-blocking wait before Watchdog is enabled
  }
}

// Show current radar status (ACTIVE / PAUSED / ALARM!) and touch button hints on the screen
void drawRadarStatusScreen() {
  carrier.display.fillScreen(ST77XX_BLACK);
  carrier.display.setTextColor(ST77XX_WHITE);
  carrier.display.setTextSize(2);
  carrier.display.setCursor(48, 22);
  carrier.display.print("HAZARD RADAR");

  carrier.display.setTextSize(3);
  carrier.display.setCursor(30, 88);
  if (currentState == ALARM_ACTIVE) {
    carrier.display.setTextColor(ST77XX_RED);
    carrier.display.print("ALARM!");
  } else if (zonePaused) {
    carrier.display.setTextColor(ST77XX_YELLOW);
    carrier.display.print("PAUSED");
  } else {
    carrier.display.setTextColor(ST77XX_GREEN);
    carrier.display.print("ACTIVE");
  }

  carrier.display.setTextColor(ST77XX_WHITE);
  carrier.display.setTextSize(1);
  carrier.display.setCursor(26, 175);
  carrier.display.print("T0:ACK   T1:PAUSE   T2:TEST");
}

// Set LED color (red = alarm, yellow = paused, green = active) and buzzer state
void setAlarmHardware(bool alarmOn) {
  if (alarmOn) {
    carrier.leds.fill(carrier.leds.Color(255, 0, 0), 0, 5);
    carrier.leds.show();
    if (SIREN_MUTED) {
      carrier.Buzzer.noSound();
    } else {
      carrier.Buzzer.sound(1800);
    }
  } else if (zonePaused) {
    carrier.leds.fill(carrier.leds.Color(255, 180, 0), 0, 5);
    carrier.leds.show();
    carrier.Buzzer.noSound();
  } else {
    carrier.leds.fill(carrier.leds.Color(0, 255, 0), 0, 5);
    carrier.leds.show();
    carrier.Buzzer.noSound();
  }
}

// Blink red LEDs and pulse the siren every 250ms without using delay()
void updateAlarmBlink(unsigned long now) {
  if (now - lastBlinkTime >= ALARM_BLINK_INTERVAL_MS) {
    lastBlinkTime = now;
    alarmBlinkOn = !alarmBlinkOn;

    if (alarmBlinkOn) {
      carrier.leds.fill(carrier.leds.Color(255, 0, 0), 0, 5);
      if (SIREN_MUTED) {
        carrier.Buzzer.noSound();
      } else {
        carrier.Buzzer.sound(1800);
      }
    } else {
      carrier.leds.fill(carrier.leds.Color(0, 0, 0), 0, 5);
      carrier.Buzzer.noSound();
    }
    carrier.leds.show();
  }
}

// Send signed JSON event to C# backend (POST /api/telemetry/event)
bool sendTelemetryEvent(const char* eventType, const char* bleUuid, int rssi) {
  if (WiFi.status() != WL_CONNECTED) {
    Serial.println("Wi-Fi offline: cannot send event (local Fail-Safe siren keeps running).");
    return false;
  }

  // If backend recently failed to connect, back off for 30s so TCP timeouts don't freeze touch buttons & BLE
  if (backendRetryAfter != 0 && (long)(millis() - backendRetryAfter) < 0) {
    return false;
  }

  JsonDocument doc;
  doc["eventType"] = eventType;
  if (bleUuid != nullptr) {
    doc["bleUuid"] = bleUuid;
  }
  if (rssi != 0) {
    doc["rssi"] = rssi;
  }
  doc["zoneState"] = currentZoneName();

  char jsonBody[256];
  size_t bodyLen = serializeJson(doc, jsonBody, sizeof(jsonBody));

  // Pause Watchdog for the entire HTTP transaction (WiFi.getTime + connect + read + stop)
  if (wdtEnabled) {
    Watchdog.disable();
  }

  // Sign "DeviceId:Timestamp:RawJsonBody" with HMAC-SHA256 to prevent spoofing and replay attacks
  unsigned long timestamp = WiFi.getTime();
  if (timestamp == 0) {
    Serial.println("Note: NTP clock not synced yet (timestamp = 0).");
  }
  char signatureHex[65];
  SafetyCrypto::signTelemetryRequest(SHARED_SECRET_KEY, DEVICE_ID_RADAR, timestamp, jsonBody, signatureHex);

  wifiClient.stop();
  bool connected = wifiClient.connect(SERVER_HOST, SERVER_PORT);
  if (!connected) {
    backendRetryAfter = millis() + BACKEND_OFFLINE_BACKOFF_MS;
    Serial.println("ERROR: Could not connect to C# backend (pausing HTTP retries for 30s)!");
    if (wdtEnabled) {
      Watchdog.enable(WATCHDOG_TIMEOUT_MS);
    }
    return false;
  }
  backendRetryAfter = 0;

  char hostHeader[96];
  char timestampHeader[40];
  char contentLengthHeader[48];
  snprintf(hostHeader, sizeof(hostHeader), "Host: %s:%d", SERVER_HOST, SERVER_PORT);
  snprintf(timestampHeader, sizeof(timestampHeader), "X-Timestamp: %lu", timestamp);
  snprintf(contentLengthHeader, sizeof(contentLengthHeader), "Content-Length: %u", (unsigned int)bodyLen);

  wifiClient.print("POST ");
  wifiClient.print(API_PATH_TELEMETRY);
  wifiClient.println(" HTTP/1.1");
  wifiClient.println(hostHeader);
  wifiClient.print("X-Device-Id: ");
  wifiClient.println(DEVICE_ID_RADAR);
  wifiClient.println(timestampHeader);
  wifiClient.print("X-Signature: ");
  wifiClient.println(signatureHex);
  wifiClient.println("Content-Type: application/json");
  wifiClient.println(contentLengthHeader);
  wifiClient.println("Connection: close");
  wifiClient.println();
  wifiClient.print(jsonBody); // Exact byte length to match Content-Length

  // Wait max 1.5s for HTTP status line
  unsigned long waitStart = millis();
  while (wifiClient.connected() && !wifiClient.available() && (millis() - waitStart < 1500)) {
  }

  if (wifiClient.available()) {
    char statusLine[64];
    size_t len = wifiClient.readBytesUntil('\n', statusLine, sizeof(statusLine) - 1);
    statusLine[len] = '\0';
    Serial.print("HTTP response: ");
    Serial.println(statusLine);
  }

  wifiClient.stop();
  if (wdtEnabled) {
    Watchdog.enable(WATCHDOG_TIMEOUT_MS);
  }
  return true;
}

// Poll C# backend (GET /api/devices/ARDUINO-HAZARD-02/state) during active alarm
// Returns true if worker/foreman clicked ACK on phone or dashboard
bool checkRemoteAlarmClear() {
  if (WiFi.status() != WL_CONNECTED) {
    return false;
  }

  if (backendRetryAfter != 0 && (long)(millis() - backendRetryAfter) < 0) {
    return false;
  }

  // Keep the watchdog paused for the whole HTTP transaction: find()/deserializeJson()
  // can block for up to 1s each, which is enough to trip the 2s hardware watchdog.
  if (wdtEnabled) {
    Watchdog.disable();
  }
  wifiClient.stop();
  bool connected = wifiClient.connect(SERVER_HOST, SERVER_PORT);
  if (!connected) {
    backendRetryAfter = millis() + BACKEND_OFFLINE_BACKOFF_MS;
    if (wdtEnabled) {
      Watchdog.enable(WATCHDOG_TIMEOUT_MS);
    }
    return false;
  }
  backendRetryAfter = 0;

  char hostHeader[96];
  char timestampHeader[40];
  unsigned long timestamp = WiFi.getTime();
  char signatureHex[65];
  SafetyCrypto::signTelemetryRequest(SHARED_SECRET_KEY, DEVICE_ID_RADAR, timestamp, "", signatureHex);

  snprintf(hostHeader, sizeof(hostHeader), "Host: %s:%d", SERVER_HOST, SERVER_PORT);
  snprintf(timestampHeader, sizeof(timestampHeader), "X-Timestamp: %lu", timestamp);

  // HTTP/1.0 makes Kestrel close the connection without chunked transfer encoding.
  // ArduinoJson cannot parse chunk-size lines (it returns InvalidInput on HTTP/1.1).
  wifiClient.print("GET ");
  wifiClient.print(API_PATH_RADAR_STATE);
  wifiClient.println(" HTTP/1.0");
  wifiClient.println(hostHeader);
  wifiClient.print("X-Device-Id: ");
  wifiClient.println(DEVICE_ID_RADAR);
  wifiClient.println(timestampHeader);
  wifiClient.print("X-Signature: ");
  wifiClient.println(signatureHex);
  wifiClient.println("Connection: close");
  wifiClient.println();

  unsigned long waitStart = millis();
  while (wifiClient.connected() && !wifiClient.available() && (millis() - waitStart < 1500)) {
  }

  // Skip HTTP headers until the blank line before JSON body
  if (!wifiClient.find("\r\n\r\n")) {
    wifiClient.stop();
    if (wdtEnabled) {
      Watchdog.enable(WATCHDOG_TIMEOUT_MS);
    }
    return false;
  }

  JsonDocument doc;
  DeserializationError err = deserializeJson(doc, wifiClient);
  wifiClient.stop();
  if (wdtEnabled) {
    Watchdog.enable(WATCHDOG_TIMEOUT_MS);
  }

  if (err) {
    Serial.print("ERROR parsing state JSON: ");
    Serial.println(err.c_str());
    return false;
  }

  bool alarmActive = doc["alarmActive"] | true;
  const char* command = doc["command"] | "";

  return (!alarmActive) || (strcmp(command, "CLEAR_ALARM") == 0);
}

// Send HEARTBEAT every 5s (skipped during the 1.5s DETECTING window so alarm is never delayed)
void sendHeartbeatIfDue(unsigned long now) {
  if (currentState == DETECTING) {
    return;
  }

  if (now - lastPrintTime >= HEARTBEAT_INTERVAL_MS) {
    Serial.println("Sending HEARTBEAT to server...");
    sendTelemetryEvent(EVENT_HEARTBEAT, nullptr, 0);
    lastPrintTime = millis();
  }
}

// Read built-in LSM6DS3 accelerometer to detect if someone hits or moves the radar
// When resting still, gravity = 1.0g. If total force jumps >0.6g away from 1.0g -> trigger tamper alarm
void checkTamperIfDue(unsigned long now) {
  if (now - lastTamperSentTime < TAMPER_COOLDOWN_MS) {
    return;
  }

  if (!carrier.IMUmodule.accelerationAvailable()) {
    return;
  }

  float x = 0.0f;
  float y = 0.0f;
  float z = 0.0f;
  carrier.IMUmodule.readAcceleration(x, y, z);

  float totalG = sqrtf((x * x) + (y * y) + (z * z));
  if (fabsf(totalG - 1.0f) > TAMPER_DELTA_G_THRESHOLD) {
    lastTamperSentTime = now;
    Serial.print("SECURITY_TAMPER! Physical shock/movement detected (g = ");
    Serial.print(totalG, 2);
    Serial.println(")");

    if (currentState != ALARM_ACTIVE) {
      currentState = ALARM_ACTIVE;
      isManualTestAlarm = false;
      isBeaconAlarm = false;
      releaseStartTime = 0;
      alarmBlinkOn = true;
      lastBlinkTime = now;
      lastStatePollTime = now;
      setAlarmHardware(true);
      drawRadarStatusScreen();
    }
    sendTelemetryEvent(EVENT_SECURITY_TAMPER, nullptr, 0);
  }
}

// Connect to Wi-Fi without locking up the board forever if the router is down
void connectWiFiOnce() {
  if (WiFi.status() == WL_NO_MODULE) {
    Serial.println("WARNING: Wi-Fi module not found!");
    return;
  }

  Serial.print("Connecting to Wi-Fi: ");
  Serial.println(WIFI_SSID);

  // Pause Watchdog during WiFi.begin() because connecting can take several seconds
  if (wdtEnabled) {
    Watchdog.disable();
  }
  int status = WiFi.begin(WIFI_SSID, WIFI_PASS);
  if (wdtEnabled) {
    Watchdog.enable(WATCHDOG_TIMEOUT_MS);
  }

  if (status == WL_CONNECTED) {
    Serial.print("Wi-Fi connected! IP: ");
    Serial.println(WiFi.localIP());
  } else {
    Serial.println("Wi-Fi not ready yet (local Fail-Safe radar still active).");
  }
}

void setup() {
  Serial.begin(115200);
  while (!Serial && millis() < 3000) {}

  CARRIER_CASE = false;
  carrier.begin();
  setAlarmHardware(false);

  Serial.print("Starting device: ");
  Serial.println(DEVICE_ID_RADAR);

  // 1. Start BLE first (NINA-W102 runs BLE + Wi-Fi at the same time)
  if (!BLE.begin()) {
    Serial.println("ERROR: Could not start BLE!");
    while (true) {} // Stop here if BLE hardware failed
  }

  // withDuplicates=true is required for continuous RSSI updates: with the default (false)
  // the controller reports each beacon address only once, so Avg(5) never fills up.
  BLE.scanForUuid(WORKER_BEACON_UUID, true);
  Serial.println("BLE scanner started. Listening for worker helmet tags...");

  // 2. Connect to Wi-Fi afterwards (if Wi-Fi fails, BLE Fail-Safe still works)
  connectWiFiOnce();
  lastWifiAttemptTime = millis();
  showBootSplash();
  drawRadarStatusScreen();

  // 3. Enable 2s hardware Watchdog Timer (auto-reboot if code ever freezes)
  int actualWdtMs = Watchdog.enable(WATCHDOG_TIMEOUT_MS);
  wdtEnabled = true;
  Serial.print("Hardware Watchdog active (ms): ");
  Serial.println(actualWdtMs);
}

void loop() {
  Watchdog.reset();
  unsigned long now = millis();

  // 1. Check Carrier touch buttons: Touch0 = ACK, Touch1 = PAUSE/ACTIVE, Touch2 = MANUAL TEST
  carrier.Buttons.update();
  if (currentState == ALARM_ACTIVE && carrier.Buttons.onTouchDown(TOUCH0)) {
    bool wasManualTest = isManualTestAlarm;
    currentState = IDLE;
    isManualTestAlarm = false;
    isBeaconAlarm = false;
    releaseStartTime = 0;
    setAlarmHardware(false);
    drawRadarStatusScreen();
    inAckCooldown = true;
    lastAckTime = now;
    Serial.println("LOCAL_ACK! Alarm cleared via Touch0.");
    if (!wasManualTest) {
      sendTelemetryEvent(EVENT_LOCAL_ACK, activeBeaconUuid, lastAvgRssi);
    }
    resetRssiFilter();
  } else if (currentState != ALARM_ACTIVE && carrier.Buttons.onTouchDown(TOUCH1)) {
    zonePaused = !zonePaused;
    currentState = IDLE;
    isBeaconAlarm = false;
    releaseStartTime = 0;
    resetRssiFilter();
    setAlarmHardware(false);
    drawRadarStatusScreen();
    Serial.print("Zone state toggled via Touch1 -> ");
    Serial.println(currentZoneName());
    sendTelemetryEvent(EVENT_HEARTBEAT, nullptr, 0);
  } else if (currentState != ALARM_ACTIVE && !zonePaused && carrier.Buttons.onTouchDown(TOUCH2)) {
    currentState = ALARM_ACTIVE;
    isManualTestAlarm = true;
    isBeaconAlarm = false;
    releaseStartTime = 0;
    alarmBlinkOn = true;
    lastBlinkTime = now;
    lastStatePollTime = now;
    setAlarmHardware(true);
    drawRadarStatusScreen();
    Serial.println("MANUAL ALARM TEST started via Touch2!");
  }

  // 2. Send 5s heartbeat and check accelerometer for physical tampering
  sendHeartbeatIfDue(now);
  checkTamperIfDue(now);

  // 3. Only retry Wi-Fi when IDLE so it never delays BLE detection or active siren
  if (currentState == IDLE && WiFi.status() != WL_CONNECTED && (now - lastWifiAttemptTime >= WIFI_RETRY_INTERVAL_MS)) {
    lastWifiAttemptTime = now;
    connectWiFiOnce();
  }

  // 4. Blink siren/LEDs during active alarm, track the beacon, and poll backend every 1.5s
  if (currentState == ALARM_ACTIVE) {
    updateAlarmBlink(now);

    // Radar alarm: clear automatically when the worker walks away.
    // Tamper and manual-test alarms stay latched until Touch0 / dashboard ACK.
    if (isBeaconAlarm) {
      BLEDevice peripheral = BLE.available();
      if (peripheral) {
        lastTagSeenTime = now;
        int rawRssi = peripheral.rssi();
        lastAvgRssi = updateRssiAverage(rawRssi);
        Serial.print("Alarm RSSI: ");
        Serial.print(rawRssi);
        Serial.print(" | Avg(5): ");
        Serial.println(lastAvgRssi);
      }

      bool beaconGone = (now - lastTagSeenTime > ALARM_RELEASE_MS);
      if (beaconGone) {
        releaseStartTime = 0;
      } else if (lastAvgRssi < RSSI_RELEASE_THRESHOLD) {
        if (releaseStartTime == 0) {
          releaseStartTime = now;
          Serial.println("RSSI below release threshold, starting 3s auto-clear timer...");
        }
      } else {
        releaseStartTime = 0;
      }

      if (beaconGone || (releaseStartTime != 0 && now - releaseStartTime >= ALARM_RELEASE_MS)) {
        currentState = IDLE;
        isBeaconAlarm = false;
        releaseStartTime = 0;
        setAlarmHardware(false);
        drawRadarStatusScreen();
        inAckCooldown = true;
        lastAckTime = now;
        Serial.println("AUTO_CLEAR! Worker left the zone, alarm stopped.");
        sendTelemetryEvent(EVENT_AUTO_CLEAR, activeBeaconUuid, lastAvgRssi);
        resetRssiFilter();
        return;
      }
    }

    if (!isManualTestAlarm && (now - lastStatePollTime >= STATE_POLL_INTERVAL_MS)) {
      lastStatePollTime = now;
      if (checkRemoteAlarmClear()) {
        currentState = IDLE;
        isBeaconAlarm = false;
        releaseStartTime = 0;
        setAlarmHardware(false);
        drawRadarStatusScreen();
        inAckCooldown = true;
        lastAckTime = now;
        resetRssiFilter();
        Serial.println("REMOTE_ACK! Alarm cleared from phone/dashboard.");
      }
    }
    return;
  }

  // 4b. If zone is paused via Touch1, drain BLE packets and skip alarm checks
  if (zonePaused) {
    BLEDevice ignored = BLE.available();
    (void)ignored;
    return;
  }

  // 5. Wait 5s after ACK so the worker has time to step out of the zone (wraparound-safe subtraction)
  if (inAckCooldown) {
    if (now - lastAckTime < ACK_COOLDOWN_MS) {
      BLEDevice ignored = BLE.available();
      (void)ignored;
      return;
    }
    inAckCooldown = false;
  }

  // 6. Read incoming BLE packet from the worker's helmet beacon (already filtered by UUID)
  BLEDevice peripheral = BLE.available();
  if (peripheral) {
    lastTagSeenTime = now;
    int rawRssi = peripheral.rssi();
    int avgRssi = updateRssiAverage(rawRssi);
    lastAvgRssi = avgRssi;

    Serial.print("Raw RSSI: ");
    Serial.print(rawRssi);
    Serial.print(" | Avg(5): ");
    Serial.println(avgRssi);

    if (avgRssi >= RSSI_ALARM_THRESHOLD) {
      if (currentState == IDLE) {
        currentState = DETECTING;
        detectStartTime = now;
        Serial.println("State -> DETECTING (waiting 1.5s debounce)...");
      }
    } else if (currentState == DETECTING) {
      currentState = IDLE;
      Serial.println("Signal dropped below threshold -> back to IDLE");
    }
  }

  // 7. Confirm alarm once worker stays inside the danger zone for the full 1.5s debounce
  if (currentState == DETECTING) {
    // Require a recent advertisement during the whole debounce. Previously the timeout
    // (2s) was longer than the debounce (1.5s), so a single stray packet was enough
    // to trigger the alarm even when the phone was already far away.
    if (now - lastTagSeenTime > BEACON_LOST_TIMEOUT_MS) {
      currentState = IDLE;
      Serial.println("Beacon lost during debounce -> back to IDLE");
    } else if (now - detectStartTime >= RSSI_DEBOUNCE_MS) {
      currentState = ALARM_ACTIVE;
      isManualTestAlarm = false;
      isBeaconAlarm = true;
      releaseStartTime = 0;
      alarmBlinkOn = true;
      lastBlinkTime = now;
      lastStatePollTime = now;
      setAlarmHardware(true);
      drawRadarStatusScreen();
      if (SIREN_MUTED) {
        Serial.println("ALARM_ACTIVE! Red LEDs blinking (siren muted for test).");
      } else {
        Serial.println("ALARM_ACTIVE! Siren and red LEDs triggered!");
      }
      sendTelemetryEvent(EVENT_CRANE_RADAR, activeBeaconUuid, lastAvgRssi);
    }
  }
}
