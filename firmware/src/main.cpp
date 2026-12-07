// LED Speed Display v2 firmware (ESP32)
//
// The ESP32 owns the hardware: the 3-digit display, the TURBO latching button,
// the mode (toggle) button and the key lock. The PC only sends text to show and
// a brightness level. Nothing here blocks: every animation runs off millis(),
// so buttons stay responsive at all times.
//
// Serial protocol, 115200 baud, one command per line ('\n', '\r' ignored):
//
//   PC -> ESP                          ESP -> PC
//   HELLO        handshake             HELLO LSD <version> id=<chip MAC>, then TURBO/LOCK/MODE
//   VAL <text>   show text, e.g.       TURBO 0|1     latching button changed
//                "3.96", "42", "-"     LOCK 0|1      key switch changed
//   BRI <0-15>   display brightness    MODE CPU|GPU|NET|RAM
//   PING         keepalive check       PONG
//   IDENT        blink "Id" and both   (no reply)
//                button lights for 5 s
//                                      ERR <line>    unknown command
//
// The ESP only talks when something changes (or when asked), instead of
// streaming its state ten times a second like v1 did.

#include <Arduino.h>
#include <SPI.h>
#include <esp_mac.h>

#ifndef LSD_FW_VERSION
#define LSD_FW_VERSION "dev"
#endif

// ---------------------------------------------------------------------------
// Pins (same wiring as v1, see wiring/Wiring Diagram.png)
// ---------------------------------------------------------------------------
static const int PIN_MAX_DIN = 23;
static const int PIN_MAX_CLK = 18;
static const int PIN_MAX_CS = 5;

static const int PIN_TURBO_SW = 12;   // latching button
static const int PIN_TURBO_LED = 32;
static const int PIN_MODE_SW = 16;    // momentary button
static const int PIN_MODE_LED = 17;
static const int PIN_LOCK_SW = 27;    // key switch

// Switch polarity, as v1 read it: TURBO is on when its pin reads HIGH,
// LOCK is on when its pin reads LOW. The mode button's idle level is sampled
// at boot, so either polarity works for it.
static const int TURBO_ON_LEVEL = HIGH;
static const int LOCK_ON_LEVEL = LOW;

// ---------------------------------------------------------------------------
// Timing
// ---------------------------------------------------------------------------
static const uint32_t DEBOUNCE_MS = 40;
static const uint32_t LABEL_MS = 1000;        // "CPu", "LOC", ... overlays
static const uint32_t VALUE_TIMEOUT_MS = 5000; // no VAL for this long -> waiting animation
static const uint32_t IDENT_MS = 5000;

// TURBO spin-up, same as v1: frame n (1..200) lasts 2000/n ms, so it starts at
// 2 s per step and accelerates, about 12 seconds in all.
static const int TURBO_FRAMES = 200;

// ---------------------------------------------------------------------------
// MAX7219 driver (no-decode mode, raw segment bytes)
// Segment bits: 7=DP 6=A 5=B 4=C 3=D 2=E 1=F 0=G. Digit 0 is the left-most.
// ---------------------------------------------------------------------------
static const int NUM_DIGITS = 3;

class Max7219 {
 public:
  void begin() {
    pinMode(PIN_MAX_CS, OUTPUT);
    digitalWrite(PIN_MAX_CS, HIGH);
    SPI.begin(PIN_MAX_CLK, -1, PIN_MAX_DIN, PIN_MAX_CS);
    write(0x0F, 0);  // display test off
    write(0x09, 0);  // no BCD decode
    write(0x0B, 3);  // scan digits 0-3 (same as v1; the board has room for 4)
    write(0x0A, 8);  // intensity
    write(0x0C, 1);  // normal operation
    for (int i = 0; i < 4; i++) write(0x01 + i, 0);
  }

  void setIntensity(uint8_t level) { write(0x0A, level > 15 ? 15 : level); }

  // Writes only the digits that changed.
  void show(const uint8_t frame[NUM_DIGITS]) {
    for (int i = 0; i < NUM_DIGITS; i++) {
      if (frame[i] != shown_[i] || !valid_) {
        write(0x01 + i, frame[i]);
        shown_[i] = frame[i];
      }
    }
    valid_ = true;
  }

 private:
  void write(uint8_t reg, uint8_t value) {
    SPI.beginTransaction(SPISettings(1000000, MSBFIRST, SPI_MODE0));
    digitalWrite(PIN_MAX_CS, LOW);
    SPI.transfer(reg);
    SPI.transfer(value);
    digitalWrite(PIN_MAX_CS, HIGH);
    SPI.endTransaction();
  }

  uint8_t shown_[NUM_DIGITS] = {0};
  bool valid_ = false;
};

static Max7219 display;

static const uint8_t SEG_DP = 0x80;

static uint8_t glyph(char c) {
  switch (c) {
    case '0': return 0x7E;
    case '1': return 0x30;
    case '2': return 0x6D;
    case '3': return 0x79;
    case '4': return 0x33;
    case '5': return 0x5B;
    case '6': return 0x5F;
    case '7': return 0x70;
    case '8': return 0x7F;
    case '9': return 0x7B;
    case '-': return 0x01;
    case '_': return 0x08;
    case 'A': return 0x77;
    case 'C': return 0x4E;
    case 'E': return 0x4F;
    case 'G': return 0x5E;
    case 'H': return 0x37;
    case 'I': return 0x30;
    case 'L': return 0x0E;
    case 'P': return 0x67;
    case 'U': return 0x3E;
    case 'd': return 0x3D;
    case 'm': return 0x55;  // best-effort "m": an n with a top bar
    case 'n': return 0x15;
    case 'o': return 0x1D;
    case 'r': return 0x05;
    case 't': return 0x0F;
    case 'u': return 0x1C;
    default: return 0x00;  // space and anything unknown
  }
}

// Turns text into a right-aligned 3-digit frame. A '.' lights the decimal
// point of the character before it, so "3.96" fits in three digits.
static void renderText(const char* text, uint8_t frame[NUM_DIGITS]) {
  uint8_t cells[16];
  int n = 0;
  for (const char* p = text; *p && n < 16; p++) {
    if (*p == '.') {
      if (n == 0) cells[n++] = 0;
      cells[n - 1] |= SEG_DP;
    } else {
      cells[n++] = glyph(*p);
    }
  }
  for (int i = 0; i < NUM_DIGITS; i++) {
    int src = n - NUM_DIGITS + i;
    frame[i] = src >= 0 ? cells[src] : 0;
  }
}

// ---------------------------------------------------------------------------
// Debounced input
// ---------------------------------------------------------------------------
struct Input {
  int pin;
  int stable;
  int raw;
  uint32_t rawSince;

  void begin(int p) {
    pin = p;
    pinMode(pin, INPUT_PULLUP);
    stable = raw = digitalRead(pin);
    rawSince = millis();
  }

  // Returns true when the debounced level changes.
  bool update(uint32_t now) {
    int r = digitalRead(pin);
    if (r != raw) {
      raw = r;
      rawSince = now;
    } else if (raw != stable && now - rawSince >= DEBOUNCE_MS) {
      stable = raw;
      return true;
    }
    return false;
  }
};

static Input turboSw, modeSw, lockSw;
static int modeIdleLevel;

// ---------------------------------------------------------------------------
// State
// ---------------------------------------------------------------------------
static const char* const MODE_NAMES[] = {"CPU", "GPU", "NET", "RAM"};
static const char* const MODE_LABELS[] = {"CPu", "GPu", "nEt", "rAm"};
static const int NUM_MODES = 4;

static bool turbo = false;
static bool locked = false;
static int mode = 0;

static char valueText[16] = "";
static uint32_t lastValueMs = 0;
static bool haveValue = false;

static char overlayText[8] = "";
static uint32_t overlayUntil = 0;
static bool overlayLightsModeLed = false;

static uint32_t identUntil = 0;
static char chipId[18] = "";  // factory MAC, e.g. "24:6f:28:ab:cd:ef"; esptool's read-mac shows the same

static bool turboAnimating = false;
static uint32_t turboNextFrame = 0;
static int turboFrame = 0;  // 1..TURBO_FRAMES

// One trip around the outside of the display, as {digit, segments}.
static const uint8_t SPIN[][2] = {
    {0, 0x08}, {0, 0x04}, {0, 0x02}, {0, 0x40}, {1, 0x40},
    {2, 0x40}, {2, 0x20}, {2, 0x10}, {2, 0x08}, {1, 0x08},
};
static const int SPIN_LEN = sizeof(SPIN) / sizeof(SPIN[0]);

// ---------------------------------------------------------------------------
// Serial out
// ---------------------------------------------------------------------------
static void sendTurbo() { Serial.printf("TURBO %d\n", turbo ? 1 : 0); }
static void sendLock() { Serial.printf("LOCK %d\n", locked ? 1 : 0); }
static void sendMode() { Serial.printf("MODE %s\n", MODE_NAMES[mode]); }

static void sendHello() {
  Serial.printf("HELLO LSD %s id=%s\n", LSD_FW_VERSION, chipId);
  sendTurbo();
  sendLock();
  sendMode();
}

static void showOverlay(const char* text, bool modeLed, uint32_t now) {
  strncpy(overlayText, text, sizeof(overlayText) - 1);
  overlayText[sizeof(overlayText) - 1] = 0;
  overlayUntil = now + LABEL_MS;
  overlayLightsModeLed = modeLed;
}

// ---------------------------------------------------------------------------
// Serial in
// ---------------------------------------------------------------------------
static char lineBuf[48];
static int lineLen = 0;
static bool lineOverflow = false;

static void handleLine(char* line, uint32_t now) {
  if (strcmp(line, "HELLO") == 0) {
    sendHello();
  } else if (strcmp(line, "IDENT") == 0) {
    identUntil = now + IDENT_MS;
  } else if (strcmp(line, "PING") == 0) {
    Serial.print("PONG\n");
  } else if (strncmp(line, "VAL ", 4) == 0) {
    strncpy(valueText, line + 4, sizeof(valueText) - 1);
    valueText[sizeof(valueText) - 1] = 0;
    lastValueMs = now;
    haveValue = true;
  } else if (strncmp(line, "BRI ", 4) == 0) {
    int level = atoi(line + 4);
    display.setIntensity(level < 0 ? 0 : level);
  } else if (line[0] != 0) {
    Serial.printf("ERR %s\n", line);
  }
}

static void pollSerial(uint32_t now) {
  while (Serial.available() > 0) {
    char c = (char)Serial.read();
    if (c == '\r') continue;
    if (c == '\n') {
      lineBuf[lineLen] = 0;
      if (!lineOverflow) handleLine(lineBuf, now);
      lineLen = 0;
      lineOverflow = false;
    } else if (lineLen < (int)sizeof(lineBuf) - 1) {
      lineBuf[lineLen++] = c;
    } else {
      lineOverflow = true;
    }
  }
}

// ---------------------------------------------------------------------------
// Buttons
// ---------------------------------------------------------------------------
static void pollInputs(uint32_t now) {
  if (turboSw.update(now)) {
    turbo = turboSw.stable == TURBO_ON_LEVEL;
    sendTurbo();
    if (turbo) {
      turboAnimating = true;
      turboFrame = 1;
      turboNextFrame = now + 2000 / turboFrame;
    } else {
      turboAnimating = false;
    }
  }

  if (lockSw.update(now)) {
    locked = lockSw.stable == LOCK_ON_LEVEL;
    sendLock();
    showOverlay(locked ? "LoC" : "unL", false, now);
  }

  if (modeSw.update(now) && modeSw.stable != modeIdleLevel) {
    mode = (mode + 1) % NUM_MODES;
    sendMode();
    showOverlay(MODE_LABELS[mode], true, now);
    valueText[0] = 0;  // the old value belongs to the previous mode
  }
}

// ---------------------------------------------------------------------------
// Display + LEDs
// ---------------------------------------------------------------------------
static void render(uint32_t now) {
  uint8_t frame[NUM_DIGITS] = {0, 0, 0};
  bool turboLed = turbo;
  bool modeLed = false;

  if ((int32_t)(identUntil - now) > 0) {
    // "Which board is this?" Blink "Id" and both button lights.
    bool on = (now / 250) % 2 == 0;
    if (on) renderText("Id", frame);
    display.show(frame);
    digitalWrite(PIN_TURBO_LED, on);
    digitalWrite(PIN_MODE_LED, on);
    return;
  }

  if (turboAnimating) {
    while ((int32_t)(now - turboNextFrame) >= 0 && turboAnimating) {
      turboFrame++;
      if (turboFrame > TURBO_FRAMES) turboAnimating = false;
      else turboNextFrame += 2000 / turboFrame;
    }
    if (turboAnimating) {
      // v1 stepped through SPIN starting at index 0 and toggled both button LEDs each step.
      const uint8_t* step = SPIN[(turboFrame - 1) % SPIN_LEN];
      frame[step[0]] = step[1];
      turboLed = (turboFrame & 1) != 0;
      modeLed = !turboLed;
      display.show(frame);
      digitalWrite(PIN_TURBO_LED, turboLed);
      digitalWrite(PIN_MODE_LED, modeLed);
      return;
    }
  }

  if ((int32_t)(overlayUntil - now) > 0) {
    renderText(overlayText, frame);
    modeLed = overlayLightsModeLed;
  } else if (haveValue && now - lastValueMs < VALUE_TIMEOUT_MS) {
    renderText(valueText, frame);
  } else {
    // Nothing from the PC: walk a decimal point under dashes.
    int pos = (now / 300) % NUM_DIGITS;
    for (int i = 0; i < NUM_DIGITS; i++) frame[i] = glyph('-') | (i == pos ? SEG_DP : 0);
  }

  display.show(frame);
  digitalWrite(PIN_TURBO_LED, turboLed);
  digitalWrite(PIN_MODE_LED, modeLed);
}

// ---------------------------------------------------------------------------
void setup() {
  Serial.begin(115200);

  uint8_t mac[6];
  esp_efuse_mac_get_default(mac);
  snprintf(chipId, sizeof(chipId), "%02x:%02x:%02x:%02x:%02x:%02x", mac[0], mac[1], mac[2], mac[3], mac[4], mac[5]);

  pinMode(PIN_TURBO_LED, OUTPUT);
  pinMode(PIN_MODE_LED, OUTPUT);
  display.begin();

  turboSw.begin(PIN_TURBO_SW);
  modeSw.begin(PIN_MODE_SW);
  lockSw.begin(PIN_LOCK_SW);
  modeIdleLevel = modeSw.stable;

  turbo = turboSw.stable == TURBO_ON_LEVEL;
  locked = lockSw.stable == LOCK_ON_LEVEL;

  uint32_t now = millis();
  showOverlay(MODE_LABELS[mode], true, now);
  sendHello();  // in case the PC is already listening
}

void loop() {
  uint32_t now = millis();
  pollSerial(now);
  pollInputs(now);
  render(now);
  delay(2);  // ~500 Hz loop is plenty; lets the CPU idle
}
