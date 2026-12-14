#include <SPI.h>
#include <WiFiNINA.h>
#include <Arduino_MKRIoTCarrier.h>
#include <ArduinoJson.h>
#include <Adafruit_SleepyDog.h>
#include <qrcode.h>
#include <safety_protocol.h>
#include <safety_crypto.h>
#include <arduino_secrets.h>

#ifndef TOTP_SECRET_KEY
#define TOTP_SECRET_KEY SHARED_SECRET_KEY
#endif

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

// Timers for millis() so we never freeze the board with delay()
unsigned long lastWifiAttemptTime = 0;
unsigned long lastPinCheckTime = 0;
unsigned long lastHeartbeatTime = 0;
unsigned long lastClimateTime = 0;
unsigned long lastPinWindow = 0;
unsigned long backendRetryAfter = 0;
int currentPin = -1;
bool wdtEnabled = false;
bool highTempActive = false;

// Draw or clear the red warning frame around the round 240x240 screen when temp > 30 C
void updateHighTempWarning(bool isHighTemp) {
  if (isHighTemp == highTempActive) {
    return; // Nothing changed, skip redrawing
  }
  highTempActive = isHighTemp;

  uint16_t borderColor = highTempActive ? ST77XX_RED : ST77XX_BLACK;
  for (int r = 114; r <= 119; r++) {
    carrier.display.drawCircle(120, 120, r, borderColor);
  }
  carrier.display.drawRect(0, 0, 240, 240, borderColor);
  carrier.display.drawRect(1, 1, 238, 238, borderColor);

  // Also switch Carrier LEDs between red (heat warning) and green (normal)
  if (highTempActive) {
    carrier.leds.fill(carrier.leds.Color(255, 0, 0), 0, 5);
  } else {
    carrier.leds.fill(carrier.leds.Color(0, 255, 0), 0, 5);
  }
  carrier.leds.show();
}

// Update small temperature line at the bottom of the screen so we can see live readings on demo day
void drawClimateText(float tempC, float humPct) {
  carrier.display.fillRect(50, 202, 140, 16, ST77XX_BLACK);
  carrier.display.setTextSize(1);
  carrier.display.setTextColor(tempC > HIGH_TEMP_THRESHOLD_C ? ST77XX_RED : ST77XX_WHITE);
  carrier.display.setCursor(58, 206);

  char climateLine[32];
  snprintf(climateLine, sizeof(climateLine), "%.1f C  |  %.0f %%", tempC, humPct);
  carrier.display.print(climateLine);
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
  carrier.display.print(DEVICE_ID_GATE);

  carrier.display.setCursor(36, 115);
  carrier.display.print("IP: ");
  if (WiFi.status() == WL_CONNECTED) {
    carrier.display.setTextColor(ST77XX_GREEN);
    carrier.display.print(WiFi.localIP());
  } else {
    carrier.display.setTextColor(ST77XX_YELLOW);
    carrier.display.print("OFFLINE");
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

// Redraw only the bottom PIN box so the QR code above doesn't flicker every minute
void drawPinText(int pin) {
  carrier.display.fillRect(36, 164, 168, 34, ST77XX_BLACK);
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
  carrier.display.setCursor(72, 18);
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

  if (backendRetryAfter != 0 && (long)(millis() - backendRetryAfter) < 0) {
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

  // Pause Watchdog for the entire HTTP/HTTPS transaction (TLS handshake on port 443 can take ~2s)
  if (wdtEnabled) {
    Watchdog.disable();
  }

  // Sign "DeviceId:Timestamp:RawJsonBody" with HMAC-SHA256 so backend knows it's authentic
  unsigned long timestamp = WiFi.getTime();
  if (timestamp == 0) {
    Serial.println("Note: NTP clock not synced yet (timestamp = 0).");
  }
  char signatureHex[65];
  SafetyCrypto::signTelemetryRequest(SHARED_SECRET_KEY, DEVICE_ID_GATE, timestamp, jsonBody, signatureHex);

  Client& client = activeHttpClient();
  client.stop();
  bool connected = client.connect(SERVER_HOST, SERVER_PORT);
  if (!connected) {
    backendRetryAfter = millis() + BACKEND_OFFLINE_BACKOFF_MS;
    Serial.println("ERROR: Gate Node could not connect to C# backend (pausing HTTP retries for 30s)!");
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
  client.println(DEVICE_ID_GATE);
  client.println(timestampHeader);
  client.print("X-Signature: ");
  client.println(signatureHex);
  client.println("Content-Type: application/json");
  client.println(contentLengthHeader);
  client.println("Connection: close");
  client.println();
  client.print(jsonBody); // Use print (not println) so byte count matches Content-Length

  // Wait up to 2s for HTTP status line without blocking forever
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

  if (wdtEnabled) {
    Watchdog.disable();
  }
  unsigned long unixEpoch = WiFi.getTime();
  if (wdtEnabled) {
    Watchdog.enable(WATCHDOG_TIMEOUT_MS);
  }
  if (unixEpoch == 0) {
    return; // Wait until Wi-Fi module finishes syncing NTP time
  }

  unsigned long window = unixEpoch / 60UL;
  if (window != lastPinWindow) {
    lastPinWindow = window;
    currentPin = SafetyCrypto::computeTotpPin(TOTP_SECRET_KEY, unixEpoch);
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

  drawClimateText(temperature, humidity);
  updateHighTempWarning(temperature > HIGH_TEMP_THRESHOLD_C);
  sendGateEvent(EVENT_CLIMATE_DATA, true, temperature, humidity);
}

// Send HEARTBEAT every 5s so the foreman dashboard shows Gate Node as ONLINE
void sendHeartbeatIfDue(unsigned long now) {
  if (now - lastHeartbeatTime < HEARTBEAT_INTERVAL_MS) {
    return;
  }

  Serial.println("Gate Node sending HEARTBEAT...");
  sendGateEvent(EVENT_HEARTBEAT, false, 0.0f, 0.0f);
  lastHeartbeatTime = millis();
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

  connectWiFiOnce();
  lastWifiAttemptTime = millis();
  showBootSplash();
  drawCheckInQr(CHECKIN_URL);

  // Show initial temperature & humidity right away instead of waiting 30s
  float initTemp = carrier.Env.readTemperature();
  float initHum = carrier.Env.readHumidity();
  drawClimateText(initTemp, initHum);
  updateHighTempWarning(initTemp > HIGH_TEMP_THRESHOLD_C);

  // Enable 2s hardware Watchdog so the board reboots itself if it ever hangs
  int actualWdtMs = Watchdog.enable(WATCHDOG_TIMEOUT_MS);
  wdtEnabled = true;
  Serial.print("Hardware Watchdog active (ms): ");
  Serial.println(actualWdtMs);
}

void loop() {
  Watchdog.reset();
  unsigned long now = millis();

  if (now - lastWifiAttemptTime >= WIFI_RETRY_INTERVAL_MS) {
    lastWifiAttemptTime = now;
    if (WiFi.status() != WL_CONNECTED) {
      connectWiFiOnce();
    }
  }

  updateTotpPinIfDue(now);
  sendClimateIfDue(now);
  sendHeartbeatIfDue(now);
}
