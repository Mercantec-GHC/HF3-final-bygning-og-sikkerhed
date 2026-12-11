#include <SPI.h>
#include <ctype.h>
#include <math.h>
#include <string.h>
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

// Main radar state machine (IDLE / ALARM)
enum RadarState {
  IDLE,   // Safe: green LEDs (or yellow when paused), buzzer off
  ALARM   // Breach / tamper / test active: blinking red LEDs + buzzer
};

RadarState currentState = IDLE;
unsigned long breachStartTime = 0;
unsigned long lastCloseSignalTime = 0;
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

// Set to true only during silent desk tests; false enables the local buzzer.
const bool SIREN_MUTED = false;

// Circular buffer for the last 5 BLE RSSI readings (smooths out signal jumps from metal/concrete)
int rssiSamples[RSSI_WINDOW_SIZE];
int rssiIndex = 0;
int rssiCount = 0;
int lastAvgRssi = -100;
char activeBeaconId[64] = "";

// Clear old RSSI history after an alarm finishes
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

bool equalsIgnoreCase(const char* a, const char* b) {
  if (a == nullptr || b == nullptr) {
    return false;
  }
  while (*a != '\0' && *b != '\0') {
    if (tolower((unsigned char)*a) != tolower((unsigned char)*b)) {
      return false;
    }
    a++;
    b++;
  }
  return *a == *b;
}

// Match BLE advertisements from nRF Connect by prefix ("WORKER-") or explicit known IDs
bool isKnownWorkerBeacon(BLEDevice& peripheral, char* outBeaconId, size_t outSize) {
  if (outSize == 0) {
    return false;
  }
  outBeaconId[0] = '\0';

  if (peripheral.hasLocalName()) {
    char localName[64];
    peripheral.localName().toCharArray(localName, sizeof(localName));

    if (strncmp(localName, BEACON_NAME_PREFIX, strlen(BEACON_NAME_PREFIX)) == 0) {
      snprintf(outBeaconId, outSize, "%s", localName);
      return true;
    }

    for (int i = 0; i < KNOWN_BEACON_COUNT; i++) {
      if (equalsIgnoreCase(localName, KNOWN_BEACON_IDS[i])) {
        snprintf(outBeaconId, outSize, "%s", KNOWN_BEACON_IDS[i]);
        return true;
      }
    }
  }

  // Fallback for legacy hardware tags advertising WORKER_BEACON_UUID without LocalName
  if (peripheral.hasAdvertisedServiceUuid()) {
    char uuidBuf[64];
    peripheral.advertisedServiceUuid().toCharArray(uuidBuf, sizeof(uuidBuf));
    if (equalsIgnoreCase(uuidBuf, WORKER_BEACON_UUID)) {
      snprintf(outBeaconId, outSize, "%s", KNOWN_BEACON_IDS[0]);
      return true;
    }
  }

  return false;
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

// Show current radar status (ACTIVE / PAUSED / ALARM!) and active Beacon ID on screen
void drawRadarStatusScreen() {
  carrier.display.fillScreen(ST77XX_BLACK);
  carrier.display.setTextColor(ST77XX_WHITE);
  carrier.display.setTextSize(2);
  carrier.display.setCursor(48, 22);
  carrier.display.print("HAZARD RADAR");

  carrier.display.setTextSize(3);
  carrier.display.setCursor(30, 82);
  if (currentState == ALARM) {
    carrier.display.setTextColor(ST77XX_RED);
    carrier.display.print("ALARM!");
  } else if (zonePaused) {
    carrier.display.setTextColor(ST77XX_YELLOW);
    carrier.display.print("PAUSED");
  } else {
    carrier.display.setTextColor(ST77XX_GREEN);
    carrier.display.print("ACTIVE");
  }

  carrier.display.setTextSize(1);
  if (currentState == ALARM && activeBeaconId[0] != '\0') {
    carrier.display.setTextColor(ST77XX_YELLOW);
    carrier.display.setCursor(30, 132);
    carrier.display.print("BEACON: ");
    carrier.display.print(activeBeaconId);
  }

  carrier.display.setTextColor(ST77XX_WHITE);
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
bool sendTelemetryEvent(
    const char* eventType,
    const char* beaconId,
    int rssi,
    unsigned long durationSeconds = 0) {
  if (WiFi.status() != WL_CONNECTED) {
    Serial.println("Wi-Fi offline: cannot send event (local Fail-Safe alarm keeps running).");
    return false;
  }

  // If backend recently failed to connect, back off for 30s so TCP timeouts don't freeze touch buttons & BLE
  if (backendRetryAfter != 0 && (long)(millis() - backendRetryAfter) < 0) {
    return false;
  }

  JsonDocument doc;
  doc["eventType"] = eventType;
  if (beaconId != nullptr && beaconId[0] != '\0') {
    doc["beaconId"] = beaconId;
    doc["bleUuid"] = beaconId;
  }
  if (rssi != 0) {
    doc["rssi"] = rssi;
  }
  if (strcmp(eventType, EVENT_BREACH_END) == 0) {
    doc["durationSeconds"] = durationSeconds;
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
bool checkRemoteAlarmClear() {
  if (WiFi.status() != WL_CONNECTED) {
    return false;
  }

  if (backendRetryAfter != 0 && (long)(millis() - backendRetryAfter) < 0) {
    return false;
  }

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

// Send HEARTBEAT every 5s
void sendHeartbeatIfDue(unsigned long now) {
  if (now - lastPrintTime >= HEARTBEAT_INTERVAL_MS) {
    Serial.println("Sending HEARTBEAT to server...");
    sendTelemetryEvent(EVENT_HEARTBEAT, nullptr, 0);
    lastPrintTime = millis();
  }
}

// Read built-in LSM6DS3 accelerometer to detect if someone hits or moves the radar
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

    if (currentState != ALARM) {
      currentState = ALARM;
      isManualTestAlarm = false;
      isBeaconAlarm = false;
      activeBeaconId[0] = '\0';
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

void clearToIdle(unsigned long now, bool startAckCooldown) {
  currentState = IDLE;
  isManualTestAlarm = false;
  isBeaconAlarm = false;
  breachStartTime = 0;
  lastCloseSignalTime = 0;
  activeBeaconId[0] = '\0';
  setAlarmHardware(false);
  drawRadarStatusScreen();
  resetRssiFilter();

  if (startAckCooldown) {
    inAckCooldown = true;
    lastAckTime = now;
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

  // 1. Start BLE scan with duplicates=true so RSSI updates continuously for nRF Connect beacons
  if (!BLE.begin()) {
    Serial.println("ERROR: Could not start BLE!");
    while (true) {}
  }

  BLE.scan(true);
  Serial.println("BLE scanner started. Listening for nRF Connect beacons (prefix WORKER-)...");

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
  if (currentState == ALARM && carrier.Buttons.onTouchDown(TOUCH0)) {
    bool wasManualTest = isManualTestAlarm;
    char clearedBeacon[64];
    snprintf(clearedBeacon, sizeof(clearedBeacon), "%s", activeBeaconId);
    int clearedRssi = lastAvgRssi;

    clearToIdle(now, true);
    Serial.println("LOCAL_ACK! Alarm cleared via Touch0.");
    if (!wasManualTest) {
      sendTelemetryEvent(EVENT_LOCAL_ACK, clearedBeacon, clearedRssi);
    }
    return;
  } else if (currentState != ALARM && carrier.Buttons.onTouchDown(TOUCH1)) {
    zonePaused = !zonePaused;
    clearToIdle(now, false);
    Serial.print("Zone state toggled via Touch1 -> ");
    Serial.println(currentZoneName());
    sendTelemetryEvent(EVENT_HEARTBEAT, nullptr, 0);
  } else if (currentState != ALARM && !zonePaused && carrier.Buttons.onTouchDown(TOUCH2)) {
    currentState = ALARM;
    isManualTestAlarm = true;
    isBeaconAlarm = false;
    activeBeaconId[0] = '\0';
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

  // 4. ALARM state: blink LEDs/buzzer, reset 5s cooldown on close beacon signal, or clear on cooldown expiry
  if (currentState == ALARM) {
    updateAlarmBlink(now);

    if (isBeaconAlarm) {
      BLEDevice peripheral = BLE.available();
      if (peripheral) {
        char foundId[64];
        if (isKnownWorkerBeacon(peripheral, foundId, sizeof(foundId))
            && equalsIgnoreCase(foundId, activeBeaconId)) {
          int rawRssi = peripheral.rssi();
          int avgRssi = updateRssiAverage(rawRssi);
          lastAvgRssi = avgRssi;

          Serial.print("ALARM BLE [");
          Serial.print(foundId);
          Serial.print("] Raw RSSI: ");
          Serial.print(rawRssi);
          Serial.print(" | Avg(5): ");
          Serial.println(avgRssi);

          if (avgRssi >= RSSI_ALARM_THRESHOLD) {
            lastCloseSignalTime = now; // Reset 5s cooldown while beacon stays inside proximity zone
          }
        }
      }

      // 5-second continuous absence of close signal -> return to IDLE and emit BREACH_END
      if (now - lastCloseSignalTime >= BREACH_COOLDOWN_MS) {
        char endedBeacon[64];
        snprintf(endedBeacon, sizeof(endedBeacon), "%s", activeBeaconId);
        int endedRssi = lastAvgRssi;
        unsigned long durationSeconds = (now - breachStartTime + 500UL) / 1000UL;
        if (durationSeconds == 0) {
          durationSeconds = 1;
        }

        clearToIdle(now, false);
        Serial.print("BREACH_END [");
        Serial.print(endedBeacon);
        Serial.print("] Duration (s): ");
        Serial.println(durationSeconds);
        sendTelemetryEvent(EVENT_BREACH_END, endedBeacon, endedRssi, durationSeconds);
        return;
      }
    }

    if (!isManualTestAlarm && (now - lastStatePollTime >= STATE_POLL_INTERVAL_MS)) {
      lastStatePollTime = now;
      if (checkRemoteAlarmClear()) {
        bool wasBeaconAlarm = isBeaconAlarm;
        char clearedBeacon[64];
        snprintf(clearedBeacon, sizeof(clearedBeacon), "%s", activeBeaconId);
        int clearedRssi = lastAvgRssi;
        unsigned long clearedDuration = (now - breachStartTime + 500UL) / 1000UL;

        clearToIdle(now, true);
        Serial.println("REMOTE_ACK! Alarm cleared from phone/dashboard.");
        if (wasBeaconAlarm) {
          // Close the open breach on the backend so it is not left dangling in memory.
          sendTelemetryEvent(EVENT_BREACH_END, clearedBeacon, clearedRssi, clearedDuration);
        }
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

  // 5. Wait 5s after manual ACK so the worker can walk out of the zone
  if (inAckCooldown) {
    if (now - lastAckTime < ACK_COOLDOWN_MS) {
      BLEDevice ignored = BLE.available();
      (void)ignored;
      return;
    }
    inAckCooldown = false;
  }

  // 6. IDLE state: scan BLE advertisements for known worker beacons (nRF Connect prefix / list)
  BLEDevice peripheral = BLE.available();
  if (!peripheral) {
    return;
  }

  char foundBeaconId[64];
  if (!isKnownWorkerBeacon(peripheral, foundBeaconId, sizeof(foundBeaconId))) {
    return;
  }

  int rawRssi = peripheral.rssi();
  int avgRssi = updateRssiAverage(rawRssi);
  lastAvgRssi = avgRssi;

  Serial.print("BLE [");
  Serial.print(foundBeaconId);
  Serial.print("] Raw RSSI: ");
  Serial.print(rawRssi);
  Serial.print(" | Avg(5): ");
  Serial.println(avgRssi);

  if (avgRssi >= RSSI_ALARM_THRESHOLD) {
    snprintf(activeBeaconId, sizeof(activeBeaconId), "%s", foundBeaconId);
    currentState = ALARM;
    isManualTestAlarm = false;
    isBeaconAlarm = true;
    breachStartTime = now;
    lastCloseSignalTime = now;
    alarmBlinkOn = true;
    lastBlinkTime = now;
    lastStatePollTime = now;

    // Hardware Fail-Safe: trigger local LEDs & buzzer first, then send signed BREACH_START
    setAlarmHardware(true);
    drawRadarStatusScreen();

    Serial.print("BREACH_START [");
    Serial.print(activeBeaconId);
    Serial.print("] Avg RSSI: ");
    Serial.println(avgRssi);
    sendTelemetryEvent(EVENT_BREACH_START, activeBeaconId, avgRssi);
  }
}
