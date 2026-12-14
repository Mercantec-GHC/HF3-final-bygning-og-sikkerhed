#include <ArduinoBLE.h>

// Same UUID as WORKER_BEACON_UUID in firmware/shared/src/arduino_secrets.h
const char* WORKER_BEACON_UUID = "f7826da6-4fa2-4e98-8024-bc5b71e0893e";

// Standalone RSSI measurement sketch:
// - no MKR IoT Carrier / display / LEDs / buzzer
// - no Wi-Fi / HTTP
// - no hardware watchdog
// Just BLE scanning and RSSI logging. Flash this to measure the beacon range,
// then flash hazard-radar-02 back for the real alarm demo.

int rssiSamples[5];
int rssiIndex = 0;
int rssiCount = 0;

int updateRssiAverage(int newRssi) {
  rssiSamples[rssiIndex] = newRssi;
  rssiIndex = (rssiIndex + 1) % 5;
  if (rssiCount < 5) {
    rssiCount++;
  }

  long sum = 0;
  for (int i = 0; i < rssiCount; i++) {
    sum += rssiSamples[i];
  }
  return (int)(sum / rssiCount);
}

void setup() {
  Serial.begin(115200);
  unsigned long start = millis();
  while (!Serial && millis() - start < 3000) {
  }

  if (!BLE.begin()) {
    Serial.println("ERROR: BLE.begin() failed");
    while (true) {
    }
  }

  // withDuplicates=true: receive every advertisement, not just the first one per address.
  BLE.scanForUuid(WORKER_BEACON_UUID, true);

  Serial.print("BLE RSSI test started. UUID: ");
  Serial.println(WORKER_BEACON_UUID);
}

void loop() {
  BLEDevice peripheral = BLE.available();
  if (!peripheral) {
    return;
  }

  int rawRssi = peripheral.rssi();
  int avgRssi = updateRssiAverage(rawRssi);

  Serial.print("RSSI: ");
  Serial.print(rawRssi);
  Serial.print(" | Avg(5): ");
  Serial.print(avgRssi);
  Serial.print(" | Address: ");
  Serial.println(peripheral.address());
}
