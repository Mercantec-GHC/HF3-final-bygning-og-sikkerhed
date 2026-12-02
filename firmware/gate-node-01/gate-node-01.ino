#include <SPI.h>
#include <WiFiNINA.h>
#include <Arduino_MKRIoTCarrier.h>
#include <ArduinoJson.h>
#include <Adafruit_SleepyDog.h>
#include <qrcode.h>
#include <safety_protocol.h>
#include <safety_crypto.h>
#include <arduino_secrets.h>

MKRIoTCarrier carrier;
WiFiClient wifiClient;

// Timers for millis() so we never freeze the board with delay()
unsigned long lastWifiAttemptTime = 0;
unsigned long lastPinCheckTime = 0;
unsigned long lastHeartbeatTime = 0;
unsigned long lastClimateTime = 0;
unsigned long lastPinWindow = 0;
int currentPin = -1;
bool wdtEnabled = false;

// Redraw only the bottom PIN box so the QR code above doesn't flicker every minute
void drawPinText(int pin) {
  carrier.display.fillRect(20, 164, 200, 36, ST77XX_BLACK);
  carrier.display.setTextColor(ST77XX_GREEN);
  carrier.display.setTextSize(3);
  carrier.display.setCursor(42, 170);

  if (pin < 1000) {
    carrier.display.print("PIN: ----");
  } else {
    char pinText[16];
    snprintf(pinText, sizeof(pinText), "PIN: %04d", pin);
    carrier.display.print(pinText);
  }
}

// Draw a high-contrast QR code (black on white) in the center of the 240x240 screen
void drawCheckInQr(const char* url) {
  const uint8_t qrVersion = 4; // 33x33 modules (fits URLs up to 78 chars)
  QRCode qrcode;
  uint8_t qrcodeData[qrcode_getBufferSize(qrVersion)];
  qrcode_initText(&qrcode, qrcodeData, qrVersion, ECC_LOW, url);

  const int scale = 3; // Each QR dot is 3x3 pixels -> 99x99 px total
  const int qrPixelSize = qrcode.size * scale;
  const int quietZone = 8; // White border around QR code so phone cameras can read it
  const int boxSize = qrPixelSize + (quietZone * 2);

  const int boxX = (240 - boxSize) / 2;
  const int boxY = 38;
  const int qrStartX = boxX + quietZone;
  const int qrStartY = boxY + quietZone;

  carrier.display.fillScreen(ST77XX_BLACK);

  // Top title
  carrier.display.setTextColor(ST77XX_WHITE);
  carrier.display.setTextSize(2);
  carrier.display.setCursor(72, 14);
  carrier.display.print("CHECK-IN");

  // White square behind QR code
  carrier.display.fillRect(boxX, boxY, boxSize, boxSize, ST77XX_WHITE);

  // Loop through every module and draw the black squares
  for (uint8_t y = 0; y < qrcode.size; y++) {
    for (uint8_t x = 0; x < qrcode.size; x++) {
      if (qrcode_getModule(&qrcode, x, y)) {
        carrier.display.fillRect(
          qrStartX + (x * scale),
          qrStartY + (y * scale),
          scale,
          scale,
          ST77XX_BLACK
        );
      }
    }
  }

  drawPinText(currentPin);
}

// Send signed JSON event (HEARTBEAT or CLIMATE_DATA) to C# backend
bool sendGateEvent(const char* eventType, bool includeClimate, float tempC, float humPct) {
  if (WiFi.status() != WL_CONNECTED) {
    return false;
  }

  JsonDocument doc;
  doc["eventType"] = eventType;
  if (includeClimate) {
    doc["temperature"] = tempC;
    doc["humidity"] = humPct;
  }
  doc["zoneState"] = ZONE_ACTIVE;

  char jsonBody[256];
  size_t bodyLen = serializeJson(doc, jsonBody, sizeof(jsonBody));

  // Sign "DeviceId:Timestamp:RawJsonBody" with HMAC-SHA256 so backend knows it's authentic
  unsigned long timestamp = WiFi.getTime();
  if (timestamp == 0) {
    Serial.println("Note: NTP clock not synced yet (timestamp = 0).");
  }
  char signatureHex[65];
  SafetyCrypto::signTelemetryRequest(SHARED_SECRET_KEY, DEVICE_ID_GATE, timestamp, jsonBody, signatureHex);

  // Pet Watchdog around network connect so slow Wi-Fi doesn't trigger a reset
  Watchdog.reset();
  wifiClient.stop();
  if (!wifiClient.connect(SERVER_HOST, SERVER_PORT)) {
    Watchdog.reset();
    Serial.println("ERROR: Gate Node could not connect to C# backend!");
    return false;
  }
  Watchdog.reset();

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
  wifiClient.println(DEVICE_ID_GATE);
  wifiClient.println(timestampHeader);
  wifiClient.print("X-Signature: ");
  wifiClient.println(signatureHex);
  wifiClient.println("Content-Type: application/json");
  wifiClient.println(contentLengthHeader);
  wifiClient.println("Connection: close");
  wifiClient.println();
  wifiClient.print(jsonBody); // Use print (not println) so byte count matches Content-Length

  // Wait up to 1.5s for HTTP status line without blocking forever
  unsigned long waitStart = millis();
  while (wifiClient.connected() && !wifiClient.available() && (millis() - waitStart < 1500)) {
    Watchdog.reset();
  }

  if (wifiClient.available()) {
    char statusLine[64];
    size_t len = wifiClient.readBytesUntil('\n', statusLine, sizeof(statusLine) - 1);
    statusLine[len] = '\0';
    Serial.print("HTTP response: ");
    Serial.println(statusLine);
  }

  wifiClient.stop();
  Watchdog.reset();
  return true;
}

// Try connecting to Wi-Fi once; pause Watchdog during WiFi.begin() because it blocks for a few seconds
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
    Serial.println("Wi-Fi not ready yet, will retry later.");
  }
}

// Check NTP time once per second and update the 4-digit PIN whenever a new 60s minute starts
void updateTotpPinIfDue(unsigned long now) {
  if (now - lastPinCheckTime < 1000) {
    return;
  }
  lastPinCheckTime = now;

  if (WiFi.status() != WL_CONNECTED) {
    return;
  }

  unsigned long unixEpoch = WiFi.getTime();
  if (unixEpoch == 0) {
    return; // Wait until Wi-Fi module finishes syncing NTP time
  }

  unsigned long window = unixEpoch / 60UL;
  if (window != lastPinWindow) {
    lastPinWindow = window;
    currentPin = SafetyCrypto::computeTotpPin(SHARED_SECRET_KEY, unixEpoch);
    drawPinText(currentPin);

    Serial.print("New 60s TOTP PIN: ");
    Serial.println(currentPin);
  }
}

// Read temperature and humidity from HTS221 every 30s and send to backend
void sendClimateIfDue(unsigned long now) {
  if (now - lastClimateTime < CLIMATE_INTERVAL_MS) {
    return;
  }
  lastClimateTime = now;

  float temperature = carrier.Env.readTemperature();
  float humidity = carrier.Env.readHumidity();

  Serial.print("Climate -> Temp: ");
  Serial.print(temperature, 1);
  Serial.print(" C | Humidity: ");
  Serial.print(humidity, 1);
  Serial.println(" %");

  sendGateEvent(EVENT_CLIMATE_DATA, true, temperature, humidity);
}

// Send HEARTBEAT every 5s so the foreman dashboard shows Gate Node as ONLINE
void sendHeartbeatIfDue(unsigned long now) {
  if (now - lastHeartbeatTime < HEARTBEAT_INTERVAL_MS) {
    return;
  }
  lastHeartbeatTime = now;

  Serial.println("Gate Node sending HEARTBEAT...");
  sendGateEvent(EVENT_HEARTBEAT, false, 0.0f, 0.0f);
}

void setup() {
  Serial.begin(115200);
  while (!Serial && millis() < 3000) {}

  CARRIER_CASE = false;
  carrier.begin();

  Serial.print("Starting device: ");
  Serial.println(DEVICE_ID_GATE);

  // Green LEDs = Gate Node is powered and running
  carrier.leds.fill(carrier.leds.Color(0, 255, 0), 0, 5);
  carrier.leds.show();

  drawCheckInQr(CHECKIN_URL);
  connectWiFiOnce();
  lastWifiAttemptTime = millis();

  // Enable 2s hardware Watchdog so the board reboots itself if it ever hangs
  int actualWdtMs = Watchdog.enable(WATCHDOG_TIMEOUT_MS);
  wdtEnabled = true;
  Serial.print("Hardware Watchdog active (ms): ");
  Serial.println(actualWdtMs);
}

void loop() {
  Watchdog.reset();
  unsigned long now = millis();

  if (WiFi.status() != WL_CONNECTED && (now - lastWifiAttemptTime >= WIFI_RETRY_INTERVAL_MS)) {
    lastWifiAttemptTime = now;
    connectWiFiOnce();
  }

  updateTotpPinIfDue(now);
  sendClimateIfDue(now);
  sendHeartbeatIfDue(now);
}
