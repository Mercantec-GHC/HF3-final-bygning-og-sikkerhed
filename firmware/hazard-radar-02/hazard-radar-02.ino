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
WiFiClient plainClient;
WiFiSSLClient sslClient;

Client& activeHttpClient() {
  return (SERVER_PORT == 443) ? (Client&)sslClient : (Client&)plainClient;
}

void formatHostHeader(char* buffer, size_t bufferSize) {
  if (SERVER_PORT == 443 || SERVER_PORT == 80) {
    snprintf(buffer, bufferSize, "Host: %s", SERVER_HOST);
  } else {
    snprintf(buffer, bufferSize, "Host: %s:%d", SERVER_HOST, SERVER_PORT);
  }
}

// Main radar state machine
enum RadarState {
  IDLE,         // Safe: green LEDs, buzzer off
  DETECTING,    // Worker detected nearby: counting 1.5s debounce before triggering alarm
  ALARM_ACTIVE  // Confirmed danger: blinking red LEDs + siren until worker leaves or ACKs
};

RadarState currentState = IDLE;
unsigned long detectStartTime = 0;
unsigned long lastTagSeenTime = 0;
unsigned long releaseStartTime = 0;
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

// Set to false for live demonstration so buzzer sounds; true mutes buzzer while keeping red LEDs.
const bool SIREN_MUTED = false;

// Circular buffer for the last 5 BLE RSSI readings (smooths out signal jumps from metal/concrete)
int rssiSamples[RSSI_WINDOW_SIZE];
int rssiIndex = 0;
int rssiCount = 0;
int lastAvgRssi = -100;
const char* activeBeaconUuid = HJELM_1_UUID;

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

const char* helmetLabelForUuid(const char* uuid) {
  if (equalsIgnoreCase(uuid, HJELM_1_UUID)) return "HJELM 1";
  if (equalsIgnoreCase(uuid, HJELM_2_UUID)) return "HJELM 2";
  if (equalsIgnoreCase(uuid, HJELM_3_UUID)) return "HJELM 3";
  return "HJELM";
}

// Match Hjelm 1..3 either by BLE Service UUID or by nRF Connect Local Name ("Hjelm 1", "WORKER-01", etc.)
const char* matchHelmetUuid(BLEDevice& peripheral) {
  if (peripheral.hasLocalName()) {
    char name[48];
    peripheral.localName().toCharArray(name, sizeof(name));
    if (equalsIgnoreCase(name, "Hjelm 1") || equalsIgnoreCase(name, "Hjelm-1")
        || equalsIgnoreCase(name, "WORKER-01") || equalsIgnoreCase(name, "WorkerTag")) {
      return HJELM_1_UUID;
    }
    if (equalsIgnoreCase(name, "Hjelm 2") || equalsIgnoreCase(name, "Hjelm-2")
        || equalsIgnoreCase(name, "WORKER-02")) {
      return HJELM_2_UUID;
    }
    if (equalsIgnoreCase(name, "Hjelm 3") || equalsIgnoreCase(name, "Hjelm-3")
        || equalsIgnoreCase(name, "WORKER-03")) {
      return HJELM_3_UUID;
    }
  }

  if (peripheral.hasAdvertisedServiceUuid()) {
    int count = peripheral.advertisedServiceUuidCount();
    for (int i = 0; i < count; i++) {
      char uuid[48];
      peripheral.advertisedServiceUuid(i).toCharArray(uuid, sizeof(uuid));
      if (equalsIgnoreCase(uuid, HJELM_1_UUID) || equalsIgnoreCase(uuid, WORKER_BEACON_UUID)) {
        return HJELM_1_UUID;
      }
      if (equalsIgnoreCase(uuid, HJELM_2_UUID)) {
        return HJELM_2_UUID;
      }
      if (equalsIgnoreCase(uuid, HJELM_3_UUID)) {
        return HJELM_3_UUID;
      }
    }
  }

  return nullptr;
}

void resetRssiFilter() {
  rssiIndex = 0;
  rssiCount = 0;
  lastAvgRssi = -100;
}

int updateRssiAverage(int newRssi) {
  rssiSamples[rssiIndex] = newRssi;
  rssiIndex = (rssiIndex + 1) % RSSI_WINDOW_SIZE;

  if (rssiCount < RSSI_WINDOW_SIZE) {
    rssiCount++;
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
  }
}

void drawRadarStatusScreen() {
  carrier.display.fillScreen(ST77XX_BLACK);
  carrier.display.setTextColor(ST77XX_WHITE);
  carrier.display.setTextSize(2);
  carrier.display.setCursor(48, 22);
  carrier.display.print("HAZARD RADAR");

  carrier.display.setTextSize(3);
  carrier.display.setCursor(30, 84);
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

  carrier.display.setTextSize(1);
  if (currentState == ALARM_ACTIVE && isBeaconAlarm) {
    carrier.display.setTextColor(ST77XX_YELLOW);
    carrier.display.setCursor(68, 132);
    carrier.display.print("DETECTED: ");
    carrier.display.print(helmetLabelForUuid(activeBeaconUuid));
  }

  carrier.display.setTextColor(ST77XX_WHITE);
  carrier.display.setCursor(26, 175);
  carrier.display.print("T0:ACK   T1:PAUSE   T2:TEST");
}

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

// Send signed JSON event to C# backend (POST /api/telemetry/event) over HTTP or HTTPS (port 443)
bool sendTelemetryEvent(const char* eventType, const char* bleUuid, int rssi) {
  if (WiFi.status() != WL_CONNECTED) {
    Serial.println("Wi-Fi offline: cannot send event (local Fail-Safe siren keeps running).");
    return false;
  }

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

  if (wdtEnabled) {
    Watchdog.disable();
  }

  unsigned long timestamp = WiFi.getTime();
  if (timestamp == 0) {
    Serial.println("Note: NTP clock not synced yet (timestamp = 0).");
  }
  char signatureHex[65];
  SafetyCrypto::signTelemetryRequest(SHARED_SECRET_KEY, DEVICE_ID_RADAR, timestamp, jsonBody, signatureHex);

  Client& client = activeHttpClient();
  client.stop();
  bool connected = client.connect(SERVER_HOST, SERVER_PORT);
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
  formatHostHeader(hostHeader, sizeof(hostHeader));
  snprintf(timestampHeader, sizeof(timestampHeader), "X-Timestamp: %lu", timestamp);
  snprintf(contentLengthHeader, sizeof(contentLengthHeader), "Content-Length: %u", (unsigned int)bodyLen);

  client.print("POST ");
  client.print(API_PATH_TELEMETRY);
  client.println(" HTTP/1.1");
  client.println(hostHeader);
  client.print("X-Device-Id: ");
  client.println(DEVICE_ID_RADAR);
  client.println(timestampHeader);
  client.print("X-Signature: ");
  client.println(signatureHex);
  client.println("Content-Type: application/json");
  client.println(contentLengthHeader);
  client.println("Connection: close");
  client.println();
  client.print(jsonBody);

  unsigned long waitStart = millis();
  while (client.connected() && !client.available() && (millis() - waitStart < 2000)) {
  }

  if (client.available()) {
    char statusLine[64];
    size_t len = client.readBytesUntil('\n', statusLine, sizeof(statusLine) - 1);
    statusLine[len] = '\0';
    Serial.print("HTTP response: ");
    Serial.println(statusLine);
  }

  client.stop();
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

  Client& client = activeHttpClient();
  client.stop();
  bool connected = client.connect(SERVER_HOST, SERVER_PORT);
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

  formatHostHeader(hostHeader, sizeof(hostHeader));
  snprintf(timestampHeader, sizeof(timestampHeader), "X-Timestamp: %lu", timestamp);

  client.print("GET ");
  client.print(API_PATH_RADAR_STATE);
  client.println(" HTTP/1.0");
  client.println(hostHeader);
  client.print("X-Device-Id: ");
  client.println(DEVICE_ID_RADAR);
  client.println(timestampHeader);
  client.print("X-Signature: ");
  client.println(signatureHex);
  client.println("Connection: close");
  client.println();

  unsigned long waitStart = millis();
  while (client.connected() && !client.available() && (millis() - waitStart < 2000)) {
  }

  if (!client.find("\r\n\r\n")) {
    client.stop();
    if (wdtEnabled) {
      Watchdog.enable(WATCHDOG_TIMEOUT_MS);
    }
    return false;
  }

  JsonDocument doc;
  DeserializationError err = deserializeJson(doc, client);
  client.stop();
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

void setup() {
  Serial.begin(115200);
  while (!Serial && millis() < 3000) {}

  CARRIER_CASE = false;
  carrier.begin();
  setAlarmHardware(false);

  Serial.print("Starting device: ");
  Serial.println(DEVICE_ID_RADAR);

  if (!BLE.begin()) {
    Serial.println("ERROR: Could not start BLE!");
    while (true) {}
  }

  BLE.scan(true);
  Serial.println("BLE scanner started. Listening for Hjelm 1, Hjelm 2, Hjelm 3...");

  connectWiFiOnce();
  lastWifiAttemptTime = millis();
  showBootSplash();
  drawRadarStatusScreen();

  int actualWdtMs = Watchdog.enable(WATCHDOG_TIMEOUT_MS);
  wdtEnabled = true;
  Serial.print("Hardware Watchdog active (ms): ");
  Serial.println(actualWdtMs);
}

void loop() {
  Watchdog.reset();
  unsigned long now = millis();

  // 1. Touch buttons: Touch0 = ACK, Touch1 = PAUSE/ACTIVE, Touch2 = MANUAL TEST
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

  // 2. Heartbeat & physical tamper monitoring
  sendHeartbeatIfDue(now);
  checkTamperIfDue(now);

  // 3. Only retry Wi-Fi when IDLE so BLE detection and siren never freeze
  if (currentState == IDLE && WiFi.status() != WL_CONNECTED && (now - lastWifiAttemptTime >= WIFI_RETRY_INTERVAL_MS)) {
    lastWifiAttemptTime = now;
    connectWiFiOnce();
  }

  // 4. Active alarm: blink LEDs/buzzer, auto-stop when worker steps away, or clear via phone/dashboard ACK
  if (currentState == ALARM_ACTIVE) {
    updateAlarmBlink(now);

    if (isBeaconAlarm) {
      BLEDevice peripheral = BLE.available();
      const char* matchedUuid = peripheral ? matchHelmetUuid(peripheral) : nullptr;
      if (matchedUuid != nullptr && equalsIgnoreCase(matchedUuid, activeBeaconUuid)) {
        lastTagSeenTime = now;
        int rawRssi = peripheral.rssi();
        lastAvgRssi = updateRssiAverage(rawRssi);
        Serial.print("Alarm RSSI [");
        Serial.print(helmetLabelForUuid(activeBeaconUuid));
        Serial.print("]: ");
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
          Serial.println("Worker stepping away (RSSI below release threshold), 3s auto-clear...");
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
        Serial.println("AUTO_CLEAR! Worker left the danger zone, alarm stopped.");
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

  // 4b. Drain packets while zone is paused
  if (zonePaused) {
    BLEDevice ignored = BLE.available();
    (void)ignored;
    return;
  }

  // 5. 5s grace period after manual ACK
  if (inAckCooldown) {
    if (now - lastAckTime < ACK_COOLDOWN_MS) {
      BLEDevice ignored = BLE.available();
      (void)ignored;
      return;
    }
    inAckCooldown = false;
  }

  // 6. Read incoming BLE packets for Hjelm 1, Hjelm 2, or Hjelm 3
  BLEDevice peripheral = BLE.available();
  const char* matchedUuid = peripheral ? matchHelmetUuid(peripheral) : nullptr;
  if (matchedUuid != nullptr) {
    if (currentState == IDLE || equalsIgnoreCase(matchedUuid, activeBeaconUuid)) {
      if (!equalsIgnoreCase(matchedUuid, activeBeaconUuid)) {
        resetRssiFilter();
        activeBeaconUuid = matchedUuid;
      }
      lastTagSeenTime = now;
      int rawRssi = peripheral.rssi();
      int avgRssi = updateRssiAverage(rawRssi);
      lastAvgRssi = avgRssi;

      Serial.print("BLE [");
      Serial.print(helmetLabelForUuid(activeBeaconUuid));
      Serial.print("] Raw RSSI: ");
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
  }

  // 7. Confirm alarm after 1.5s continuous close proximity
  if (currentState == DETECTING) {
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
      Serial.println("ALARM_ACTIVE! Local siren + red LEDs triggered!");
      sendTelemetryEvent(EVENT_CRANE_RADAR, activeBeaconUuid, lastAvgRssi);
    }
  }
}
