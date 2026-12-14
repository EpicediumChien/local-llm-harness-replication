# Specification: `oracle/imu_oracle.py` and `tools/imu_live_check.py`

You are to write two Python files. This document is the complete specification for both. Follow it exactly: names, signatures, return types, and printed text are all checked (see §9).

| File | What it is | Touches hardware? | Specified in |
|---|---|---|---|
| `oracle/imu_oracle.py` | Test oracle: the "correct answer" for FR1–FR5 packet parsing | **Never.** Same result with or without the IMU. | §1–§8 |
| `tools/imu_live_check.py` | Live connection check: auto-scans the ports, locates the IMU, tells whether it is connected, and checks that data arrives (FR6, FR8) | **Yes.** It is the only file that does. | §10 |

---

## 1. Purpose

`imu_oracle.py` is the **test oracle** for five requirements (FR1–FR5) of an IMU (inertial sensor) packet parser. It produces the "correct answer" for any input.

It is a **self-contained re-implementation** of the parsing behaviour of an existing Python program, the prototype `IMU_Data_UI_YAHBOOM.py`, described in detail in §4 with its full source in Appendix A. For FR1–FR4 the oracle must give **exactly** what the prototype gives, bit for bit, on every input. FR5 is the exception: the prototype has no FR5 logic, so FR5 is a small reference model written from the requirement text (§6.5).

The oracle does **not** load, import, read or execute the prototype. A separate script, `oracle/verify_oracle_vs_prototype.py`, which already exists and is not part of your task, runs the real prototype next to your oracle and proves they are equivalent (§9).

| Requirement | Oracle function | Prototype behaviour it reproduces |
|---|---|---|
| FR1 checksum validation | `is_valid_checksum(packet)` | The checksum test in `IMUGUI.GetDataDeal` (§4.4) |
| FR2 packet-type dispatch | `classify(type_code)` | The `0x51` / `0x52` / `0x53` dispatch in `IMUGUI.GetDataDeal` (§4.4) |
| FR3 numeric conversion | `convert(payload, type_name)` | `IMUGUI.get_acc` / `get_gyro` / `get_angle` (§4.8) |
| FR4 byte-stream state machine | `assemble(chunks)` | `IMUGUI.update_serial` + `process_byte` + `GetDataDeal` acceptance (§4.4–4.6) |
| FR5 stationary detection | `stationary_states(samples, window, …)` | No prototype; reference model (§6.5) |

The file must also contain a self-test (§7), run with `python -I imu_oracle.py`.

Because the oracle never opens a serial port, its self-test **cannot** tell whether the IMU is connected; it passes either way. Connection detection is the job of the second file, `tools/imu_live_check.py` (§10).

---

## 2. Environment and constraints

The constraints in this section apply to `oracle/imu_oracle.py` only. `tools/imu_live_check.py` has its own (§10.2).

- Python 3.13. The file is run with the `-I` (isolated) flag.
- **Standard library only.** The only imports allowed are `math` and `random`.
- **Pure computation.** The module must not open, read or write any file; import `serial`, `tkinter` or `importlib`; load or `exec` the prototype; or access the network. Importing the module must have no side effects (it only defines names).
- Do not copy GUI, serial-port, CSV or timing code from the prototype. Reproduce only the parsing behaviour listed in §1.
- Private helper functions are allowed. Their names are your choice but must start with `_`.

---

## 3. Domain background (protocol)

- Packets are exactly **11 bytes**. Byte 0 is the header `0x55`. Byte 1 is the type code. Bytes 2–7 are the payload. Bytes 8–9 are unused (temperature). Byte 10 is the checksum.
- **Checksum:** `(byte[0] + … + byte[9]) & 0xFF == byte[10]`.
- **Type codes:** `0x51` = Acceleration, `0x52` = Gyroscope, `0x53` = Angle. Any other code = Unknown.
- **Payload:** the 6 bytes are `xL, xH, yL, yH, zL, zH`. Each axis is little-endian: `raw = (H << 8) | L`.
- **Conversion per axis:** `value = raw / 32768.0 * scale`, then `if value >= scale: value -= 2 * scale`.
- **Scales:** Acceleration `16.0` (g), Gyroscope `2000.0` (deg/s), Angle `180.0` (deg).

---

## 4. The prototype `IMU_Data_UI_YAHBOOM.py` in detail

This section describes the program whose parsing behaviour the oracle must reproduce exactly. It is a 217-line Tkinter desktop application that reads a Yahboom IMU over a USB serial port, shows the latest readings in a window, and logs every valid packet to a CSV file. The full verbatim source, with line numbers, is in **Appendix A**. Line numbers below refer to it.

### 4.1 File layout

| Lines | Content |
|---|---|
| 1–9 | Imports: `struct`, `serial`, `time`, `tkinter as tk`, `from tkinter import ttk`, `csv`, `os`, `sys`, `signal`. Only `serial`, `time`, `tk`/`ttk` and `csv` are used; `struct`, `os`, `sys` and `signal` are unused. |
| 11 | `class IMUGUI:`. This is the only class; there are no module-level functions or globals. |
| 12–25 | Class attributes (§4.2) |
| 27–72 | `__init__(self, root)` (§4.3) |
| 74–96 | `GetDataDeal(self, list_buf)`: checksum check and dispatch (§4.4) |
| 98–114 | `update_serial(self)`: non-blocking polling loop (§4.5) |
| 116–131 | `process_byte(self, byte)`: byte-stream state machine (§4.6) |
| 133–162 | `update_gui_and_log(self)`: label refresh and CSV row (§4.7) |
| 164–202 | `get_acc`, `get_gyro`, `get_angle`: `@staticmethod` conversions (§4.8) |
| 204–212 | `on_close(self)`: resource cleanup (§4.9) |
| 214–217 | `if __name__ == "__main__":` creates `tk.Tk()`, then `IMUGUI(root)`, then `root.mainloop()` |

Importing the file (rather than running it) only defines the class. Nothing executes, no window opens and no port is touched. Importing it does require modules named `serial` and `tkinter` to be importable.

### 4.2 Class attributes (lines 12–25)

| Name | Initial value | Used? | Notes |
|---|---|---|---|
| `PACKET_LENGTH` | `11` | Yes | Packet size used everywhere |
| `ACCData`, `GYROData`, `AngleData` | `[0]*6` each | **No** | Leftovers from the legacy version, never read or written |
| `start` | `0` | Yes | State flag: `0` = waiting for header, `1` = inside a packet |
| `data_length` | `0` | Yes | Countdown of bytes still expected in the current packet |
| `RxBuff` | `[0]*PACKET_LENGTH` | Yes | Receive buffer. **This is a class attribute.** `process_byte` mutates it in place (`self.RxBuff[i] = …`) and never rebinds it, so every `IMUGUI` instance shares the one list. |
| `CheckSum` | `0` | **No** | Never used; `GetDataDeal` computes the checksum locally |

`start` and `data_length` are rebound with `self.start = …` and `self.data_length = …`, so after their first assignment each instance has its own copy.

### 4.3 `__init__(self, root)` (lines 27–72): GUI and I/O setup, not reproduced

In order:
1. Stores `root` and sets the window title to `"IMU Real-Time Monitor"`.
2. Sets `self.acc = self.gyro = self.angle = (0.0, 0.0, 0.0)` (three separate tuples) and `self.mag = ("N/A", "N/A", "N/A")`. The sensor has no magnetometer.
3. Builds the GUI. For each of `("accel", "Accel (g)")`, `("gyro", "Gyro (deg/s)")`, `("mag", "Mag (uT)")`, `("rpy", "RPY (deg)")` and `("time", "Time (s)")`, it packs a bold Helvetica 10 caption label. Under each caption it packs a Courier 10 value label with the initial text `"Waiting for data..."`, stored in `self.labels[key]`.
4. Registers `self.on_close` for the window-close button (`WM_DELETE_WINDOW`).
5. Opens the serial port. It sets `self.hf_imu = None`, then tries `serial.Serial(port='COM6', baudrate=9600, timeout=0.1)`. The port name is **hard-coded**. On success it prints `✅ IMU connected on COM6`. On `serial.SerialException` it prints `❌ Failed to open serial port: {e}` and shows `"ERROR: Could not connect to IMU."` in the accel label. The program keeps running either way.
6. Sets up the CSV log. `self.start_time = time.time()`. It opens `imu_log_yahboom.csv` in write mode (`newline=''`) in the **current working directory**, wraps it in `csv.writer`, and writes the header row `time_elapsed, ax, ay, az, gx, gy, gz, roll, pitch, yaw`.
7. Calls `self.update_serial()` once, which starts the polling loop.

### 4.4 `GetDataDeal(self, list_buf)` (lines 74–96): checksum and dispatch

```
calculated_checksum = sum(list_buf[0:10]) & 0xFF
if list_buf[10] != calculated_checksum:
    print(f"Checksum error! Rx: {list_buf[10]}, Calc: {calculated_checksum}")   # decimal numbers
    return                                                                     # nothing updated, nothing logged
data_payload = list_buf[2:8]                                                   # 6 bytes
if   list_buf[1] == 0x51: self.acc   = self.get_acc(data_payload)
elif list_buf[1] == 0x52: self.gyro  = self.get_gyro(data_payload)
elif list_buf[1] == 0x53: self.angle = self.get_angle(data_payload)
self.update_gui_and_log()                                                      # for EVERY valid frame
```

The oracle must reproduce these properties:
- **It never checks the header byte** (`list_buf[0]`). Any 11 values whose checksum matches are accepted.
- **Unknown type codes are not an error.** A valid frame with, say, type `0x59` updates nothing but still calls `update_gui_and_log()`, which logs a row with the previous values.
- At most one of `acc`, `gyro` and `angle` changes per frame. Each holds a 3-tuple of floats.
- Bytes 8–9 (temperature) are ignored except for their part in the checksum.

### 4.5 `update_serial(self)` (lines 98–114): non-blocking polling loop

```
if self.hf_imu and self.hf_imu.is_open:
    try:
        if self.hf_imu.in_waiting > 0:
            data_bytes = self.hf_imu.read(self.hf_imu.in_waiting)   # read everything waiting
            for byte in data_bytes:                                 # iterating bytes yields ints
                self.process_byte(byte)
    except Exception as e:
        print(f"Error reading from serial: {e}")
        self.on_close()
self.root.after(20, self.update_serial)                            # re-schedule in 20 ms, always
```

- One call reads **everything currently waiting**, so each call handles one "chunk" of the stream. Chunk boundaries can fall anywhere, including inside a packet; the state machine carries over between calls.
- If `hf_imu` is `None` (port failed to open), it only reschedules itself.
- It reschedules itself even after an exception has called `on_close()`. This is a latent quirk in the prototype, not reproduced by the oracle.

### 4.6 `process_byte(self, byte)` (lines 116–131): byte-stream state machine

```
if self.start == 0:                       # IDLE: hunting for a header
    if byte == 0x55:
        self.start = 1
        self.RxBuff[0] = byte
        self.data_length = 10             # PACKET_LENGTH - 1 bytes still to come
    # any other byte is silently discarded
else:                                     # INSIDE a packet
    self.RxBuff[11 - self.data_length] = byte   # fills indices 1..10 in order
    self.data_length -= 1
    if self.data_length == 0:
        self.GetDataDeal(self.RxBuff)     # passes the buffer object itself, not a copy
        self.start = 0                    # back to IDLE whether the checksum passed or not
```

The oracle must reproduce these properties:
- **No resync.** Once a `0x55` starts a packet, the next 10 bytes are taken unconditionally, even if they contain `0x55`. A `0x55` inside a payload is harmless. A stray `0x55` in noise, however, swallows the 10 bytes after it, and a real packet starting within those 10 bytes is lost (example in §4.10).
- After a failed checksum the machine does **not** go back and rescan the 10 consumed bytes. It simply returns to IDLE at the next byte.
- `RxBuff` is never cleared. Each packet overwrites indices 0–10, so stale bytes never leak into a completed packet.
- `GetDataDeal` receives the live `RxBuff` list, which is overwritten by the next packet. Anyone keeping a packet must copy it.

### 4.7 `update_gui_and_log(self)` (lines 133–162): GUI and CSV only, not reproduced

1. Formats the label text:
   - accel: `f"X: {x:>8.3f}, Y: {y:>8.3f}, Z: {z:>8.3f}"`
   - gyro: the same pattern with `.2f`
   - mag: `"N/A"`
   - rpy: `f"R: {r:>8.2f}, P: {p:>8.2f}, Y: {y:>8.2f}"`
2. `time_elapsed = time.time() - self.start_time`. The time label shows `f"{time_elapsed:.2f}"`.
3. Updates the five labels with `.config(text=…)`.
4. Writes one CSV row: `f"{time_elapsed:.4f}"`, then the nine **unrounded** floats `acc[0..2]`, `gyro[0..2]`, `angle[0..2]`. These are written with Python's default `str(float)`, so the log holds exact conversion outputs.
5. Calls `self.csv_file.flush()` after every row.

Because the instance starts with `(0.0, 0.0, 0.0)` for all three readings, the first log rows contain zeros for readings that have not arrived yet. Example: `0.0311,0.0,0.0,0.0,0.0,0.0,0.0,0.0,0.0,0.0`.

### 4.8 `get_acc`, `get_gyro`, `get_angle(datahex)` (lines 164–202)

The three methods are identical apart from the scale `k`: `get_acc` uses `k = 16.0` (g), `get_gyro` uses `k = 2000.0` (deg/s) and `get_angle` uses `k = 180.0` (deg).
- `datahex` must have exactly 6 elements, because it is unpacked as `xl, xh, yl, yh, zl, zh = datahex`.
- Per axis: `v = (h << 8 | l) / 32768.0 * k`, then `if v >= k: v -= 2 * k`.
- Returns the tuple `(x, y, z)` of Python floats.
- Edge values are exact:

  | Raw value | Result |
  |---|---|
  | `0x0000` | `0.0` |
  | `0x7FFF` | `k * 32767/32768` (largest positive) |
  | `0x8000` | `-k` (wraps exactly to the negative limit) |
  | `0xFFFF` | `-k/32768` (one LSB below zero) |

### 4.9 `on_close(self)` (lines 204–212)

Prints `🛑 Closing program...`. If `self.csv_file` exists, it closes it and prints `✅ CSV file closed.`. If the port is open, it closes it and prints `✅ Serial port closed.`. Then it calls `self.root.destroy()`.

### 4.10 Worked examples (all produced by executing the prototype)

**Conversion**

| Call | Result |
|---|---|
| `get_acc([0x31, 0xFF, 0x53, 0x02, 0xCD, 0x07])` | `(-0.10107421875, 0.29052734375, 0.97509765625)` |
| `get_gyro([0xE8, 0x03, 0xFF, 0xFF, 0x00, 0x80])` (raws 1000, 0xFFFF, 0x8000) | `(61.03515625, -0.06103515625, -2000.0)` |
| `get_angle([0xFF, 0x7F, 0x00, 0x40, 0x00, 0x00])` (raws 0x7FFF, 0x4000, 0) | `(179.9945068359375, 90.0, 0.0)` |
| `get_acc` on raws 0x7FFF, 0x8000, 0xFFFF | `(15.99951171875, -16.0, -0.00048828125)` |

**Complete frames** (bytes 8–9 = `0x12 0x0A`)

| Frame | Meaning |
|---|---|
| `55 51 31 FF 53 02 CD 07 12 0A 1B` | Valid acceleration frame: the example from the legacy file's comments. Checksum `0x1B` = 795 & 0xFF. |
| `55 52 E8 03 FF FF 00 80 12 0A 2C` | Valid gyro frame |
| `55 53 FF 7F 00 40 00 00 12 0A 82` | Valid angle frame |

**`GetDataDeal` behaviour**
- On the acceleration frame with its last byte changed to `0x1C`, it prints exactly `Checksum error! Rx: 28, Calc: 27` and updates or logs nothing.
- On a valid frame with type `0x59` and payload `01 02 03 04 05 06`, it calls `update_gui_and_log()` once and leaves `acc`, `gyro` and `angle` unchanged.

**State-machine traces**
- **Partial packet.** After the first 5 bytes of the acceleration frame: `start == 1`, `data_length == 6`, and `RxBuff[0:5] == [0x55, 0x51, 0x31, 0xFF, 0x53]`.
- **Noise, then a frame with `0x55` in its payload.** Noise bytes `00 AA 13` are discarded. The frame `55 52 55 00 10 55 F0 FF 12 0A 6C` is accepted once, with gyro `(5.18798828125, 1329.1015625, -0.9765625)`.
- **Stray `0x55`.** Stream `55 01 02` followed by the acceleration frame twice:
  1. The stray `0x55` starts a packet that takes `01 02` and the first 8 bytes of the first real frame.
  2. That candidate fails (`Checksum error! Rx: 7, Calc: 80`).
  3. The leftover `12 0A 1B` contain no `0x55` and are discarded.
  4. Only the second real frame is accepted: **1 of the 2 real frames is lost.**

### 4.11 Legacy console version `imu_usb.py` (background; used by the equivalence checker)

`prototype/imu_usb.py` is an earlier, module-based version of the same parser. It has no class. Its state lives in module globals: `CheckSum`, `RxBuff`, `start`, `data_length`, and `buf_length = 11`.
- **`DueData(byte)`** is its byte-wise state machine, with the same no-resync behaviour as §4.6.
  - On a `0x55` while idle, it clears `RxBuff` and resets `CheckSum = 0`. It then adds every byte of the packet, including the checksum byte, to `CheckSum`.
  - When the packet completes, it sets `CheckSum = (CheckSum - last_byte) & 0xFF`. It then calls the module-level `GetDataDeal(RxBuff)` through a global name lookup, so replacing `module.GetDataDeal` intercepts the call.
  - A frame is valid exactly when `buf[10] == module.CheckSum` at that moment.
- Its `GetDataDeal` prints readings. Its conversion functions `get_acc`, `get_gyro` and `get_angle` are module-level and numerically identical to §4.8.
- It does `import serial` at the top. Its `__main__` block (port `COM9`, read loop) never runs on import.

---

## 5. Module-level constants (public, exact names and values)

```
PROTOTYPE_SHA256 = "dd297aaba7b7b0082d3196142f9df10332949d243049ea6ae711bd131af1ca0d"
PACKET_LENGTH    = 11
HEADER           = 0x55
TYPES            = ("Acceleration", "Gyroscope", "Angle")            # this order
SCALES           = {"Acceleration": 16.0, "Gyroscope": 2000.0, "Angle": 180.0}   # this insertion order
TYPE_CODES       = {"Acceleration": 0x51, "Gyroscope": 0x52, "Angle": 0x53}
```

- `PROTOTYPE_SHA256` identifies the exact prototype version this oracle reproduces. It is **documentation only**: it is never checked at runtime, because the oracle never reads the file. A comment must say so. `build_oracle.py` copies it into its outputs.
- The type-name strings must be exactly `"Acceleration"`, `"Gyroscope"`, `"Angle"` and `"Unknown"`. Downstream code turns them into C# enum names.

---

## 6. Public oracle API (exact signatures)

### 6.1 `is_valid_checksum(packet) -> bool` — FR1
- `packet`: any sequence of 11 ints in 0–255.
- Return `(sum(packet[0:10]) & 0xFF) == packet[10]`.
- Like the prototype (§4.4), it **does not check the header or type byte**. For example, `[0x00] * 11` returns `True` and `[0xFF] * 11` returns `False`.
- Never raises for 11 ints in 0–255. Behaviour for other lengths is unspecified.

### 6.2 `classify(type_code) -> str` — FR2
- `0x51` → `"Acceleration"`, `0x52` → `"Gyroscope"`, `0x53` → `"Angle"`. Every other int 0–255 → `"Unknown"`.
- Never raises for 0–255.

### 6.3 `convert(payload, type_name) -> list[float]` — FR3
- `payload`: 6 ints `xL, xH, yL, yH, zL, zH`. `type_name`: one of the three `TYPES` names. An unknown name raises `KeyError`, which is unspecified and acceptable.
- `k = SCALES[type_name]`. For each axis, in the prototype's exact order of operations (§4.8):
  1. `raw = (H << 8) | L`
  2. `v = raw / 32768.0 * k` (divide first, then multiply)
  3. `if v >= k: v -= 2 * k`
- Return a **list** (not a tuple) `[x, y, z]` of floats. No rounding. The results must be bit-identical to the prototype's: the self-test and §9 use exact `==`.

### 6.4 `assemble(chunks) -> list[list[int]]` — FR4
Reproduces the prototype's serial polling and byte state machine (§4.5, §4.6) together with the acceptance rule of `GetDataDeal` (§4.4).
- `chunks`: a sequence of byte sequences (lists of ints or `bytes`). Each chunk is what one serial read delivered. An empty chunk is allowed and does nothing.
- Each call starts from a fresh state: idle, `buffer = [0] * PACKET_LENGTH`, `remaining = 0`. The state then **persists across all chunks of that call**, so where the chunk boundaries fall never changes the result.
- For every byte `b` of every chunk, in order:
  - **Idle:** if `b == HEADER`, set `buffer[0] = b` and `remaining = PACKET_LENGTH - 1`, and switch to inside. Any other byte is discarded.
  - **Inside:** set `buffer[PACKET_LENGTH - remaining] = b`, then `remaining -= 1`. When `remaining == 0`: if `is_valid_checksum(buffer)`, append a **copy** `list(buffer)` to the result. Return to idle **whether or not** the checksum passed.
- **No resync and no rescan.** Inside a packet, a `0x55` is stored like any other byte. After a failed packet, the consumed bytes are never re-examined.
- Accepted frames include valid frames with unknown type codes, exactly as in the prototype.
- Return the list of accepted 11-int frames in stream order. Every element is an independent list of ints.

### 6.5 `stationary_states(samples, window, gthr=2.0, gref=1.0, tol=0.05) -> list[bool]` — FR5 reference model
- `samples`: a sequence of `(accel_xyz, gyro_xyz)` pairs. Each is a 3-sequence of numbers: accel in g, gyro in deg/s.
- `window`: number of samples in the sliding window (≥ 1). `gthr`: gyro threshold. `gref`: gravity reference. `tol`: accel tolerance.
- Return one bool per input sample: the stationary state **after** adding that sample.
- Algorithm. Start with an empty buffer. For each sample, append it and keep only the last `window` samples (`buf = (buf + [sample])[-window:]`). The state is `True` only if **both**:
  - `len(buf) == window`. Before the window fills, the state is always `False`.
  - For **every** sample `(a, g)` in `buf`:
    - **Condition A:** `abs(c) < gthr` for all three gyro components (strict `<`).
    - **Condition B:** `abs(math.sqrt(a0*a0 + a1*a1 + a2*a2) - gref) <= tol` (inclusive `<=`). Compute the magnitude as `math.sqrt(sum(c * c for c in a))`.
- The docstring must state conditions A and B and the "False until `window` samples" rule.

### 6.6 Helpers (public; also imported by `build_oracle.py`)
- **`to_raw(value, scale) -> int`**: `raw = round(value * 32768.0 / scale)` using Python's built-in `round`; add 65536 if `raw < 0`; return `raw`.
- **`payload_from_raw(raws) -> list[int]`**: for each raw 16-bit int, append `r & 0xFF` and then `(r >> 8) & 0xFF` (little-endian). Return the flat list (6 ints for 3 raws).
- **`make_packet(type_code, payload, temp=(0x12, 0x0A)) -> list[int]`**: `body = [HEADER, type_code] + list(payload) + list(temp)`; return `body + [sum(body) & 0xFF]`. The default temperature bytes come from the legacy prototype's example frame (§4.10).

---

## 7. Self-test: `self_test(n_streams=500, seed=1)` (public)

Use a single `rng = random.Random(seed)`. Run these steps in order. Each check is an `assert`, and each step ends by printing exactly the line shown. All the fixed values come from §4.10; `EX` below means the acceleration frame `[0x55, 0x51, 0x31, 0xFF, 0x53, 0x02, 0xCD, 0x07, 0x12, 0x0A, 0x1B]`.

1. `print(f"Oracle reproduces prototype {PROTOTYPE_SHA256[:16]}...")`
2. **FR1.**
   - Repeat 5000 times: `p = [rng.randrange(256) for _ in range(11)]`; `if rng.random() < 0.5: p[10] = sum(p[:10]) & 0xFF`; assert `is_valid_checksum(p) == ((sum(p[:10]) & 0xFF) == p[10])`.
   - Fixed frames: `EX` → `True`; `EX` with the last byte `0x1C` → `False`; `[0x00] * 11` → `True`; `[0xFF] * 11` → `False`.

   Print `FR1 agrees with spec section 1.3 on 5000 random frames and 4 fixed frames`
3. **FR2.** For every code 0–255, assert `classify(c) == {0x51: "Acceleration", 0x52: "Gyroscope", 0x53: "Angle"}.get(c, "Unknown")`.
   Print `FR2 agrees with spec section 1.2 on all 256 type codes`
4. **FR3.**
   - For each `(t, k)` in `SCALES.items()` and each `raw` in `range(65536)`: `v = raw / 32768.0 * k`; `v = v - 2 * k if v >= k else v`; assert `convert(payload_from_raw([raw, raw, raw]), t) == [v, v, v]`.
   - Exact worked examples:
     - `convert([0x31, 0xFF, 0x53, 0x02, 0xCD, 0x07], "Acceleration") == [-0.10107421875, 0.29052734375, 0.97509765625]`
     - `convert([0xE8, 0x03, 0xFF, 0xFF, 0x00, 0x80], "Gyroscope") == [61.03515625, -0.06103515625, -2000.0]`
     - `convert([0xFF, 0x7F, 0x00, 0x40, 0x00, 0x00], "Angle") == [179.9945068359375, 90.0, 0.0]`
     - `convert(payload_from_raw([0x7FFF, 0x8000, 0xFFFF]), "Acceleration") == [15.99951171875, -16.0, -0.00048828125]`

   Print `FR3 agrees with spec section 1.4 on all 65536 raw values x 3 scales and 4 worked examples`
5. **FR4.** Repeat `n_streams` times:
   - Start with `stream = []`. Repeat `rng.randrange(1, 8)` times:
     - `pkt = make_packet(rng.choice([0x51, 0x52, 0x53, 0x59]), [rng.randrange(256) for _ in range(6)])`
     - `if rng.random() < 0.2: pkt[rng.randrange(1, 11)] ^= 1 + rng.randrange(255)`
     - `stream += [rng.randrange(256) for _ in range(rng.randrange(4))] + pkt`
   - `cuts = sorted(rng.sample(range(len(stream) + 1), min(len(stream), rng.randrange(0, 6))))`
   - `chunks = [stream[a:b] for a, b in zip([0] + cuts, cuts + [len(stream)])]`
   - Assert `assemble(chunks) == assemble([stream])`.

   Then the three worked traces:
   - Partial packet: `assemble([EX[:5]]) == []` and `assemble([EX[:5], EX[5:]]) == [EX]`.
   - `0x55` inside the payload: let `INNER = [0x55, 0x52, 0x55, 0x00, 0x10, 0x55, 0xF0, 0xFF, 0x12, 0x0A, 0x6C]`; assert `assemble([[0x00, 0xAA, 0x13] + INNER]) == [INNER]`.
   - Stray `0x55`: `assemble([[0x55, 0x01, 0x02] + EX + EX]) == [EX]` (one of the two real frames is lost).

   Print `f"FR4 chunk-invariant on {n_streams} random noisy streams; 3 worked traces reproduced"`
6. **FR5.** With `S = ((0.0, 0.0, 1.0), (0.0, 0.0, 0.0))` assert:
   - `stationary_states([S] * 3, 3) == [False, False, True]`
   - `stationary_states([S, S, ((0.0, 0.0, 1.0), (0.0, 2.0, 0.0))], 3) == [False, False, False]` (gyro exactly at the threshold is not below it)
   - `stationary_states([((0.0, 0.0, 1.04), (0.0, 0.0, 0.0))] * 2, 2) == [False, True]` and `stationary_states([((0.0, 0.0, 1.06), (0.0, 0.0, 0.0))] * 2, 2) == [False, False]`
   - `stationary_states([S, ((0.0, 0.0, 1.0), (5.0, 0.0, 0.0)), S, S], 2) == [False, False, False, True]` (the spike slides out of the window)

   Print `FR5 reference model passes 4 fixed checks`
7. Print `Self-test passed.`

The file ends with:
```
if __name__ == "__main__":
    self_test()
```

---

## 8. Documentation and style

- The module docstring must:
  - say that this is a self-contained re-implementation of the prototype's parsing behaviour, identified by `PROTOTYPE_SHA256`
  - include the FR → function → prototype-behaviour table from §1
  - say that equivalence is verified externally by `verify_oracle_vs_prototype.py`
  - give the self-test command `python -I imu_oracle.py`
- Each public function has a docstring naming its FR and the prototype method it reproduces.
- Section comments divide the file into: constants; oracle API (one function per requirement); helpers shared with the suite builder; self-test.
- Comments explain the non-obvious points: why there is no header check in FR1; the divide-then-multiply order in FR3; no resync and the copy on accept in FR4; and why chunk boundaries don't matter.

---

## 9. Acceptance criteria

Run from `imu-testsuite/`:

1. `python -I oracle\imu_oracle.py` prints exactly these 7 lines and exits with code 0:
   ```
   Oracle reproduces prototype dd297aaba7b7b008...
   FR1 agrees with spec section 1.3 on 5000 random frames and 4 fixed frames
   FR2 agrees with spec section 1.2 on all 256 type codes
   FR3 agrees with spec section 1.4 on all 65536 raw values x 3 scales and 4 worked examples
   FR4 chunk-invariant on 500 random noisy streams; 3 worked traces reproduced
   FR5 reference model passes 4 fixed checks
   Self-test passed.
   ```
2. **Self-contained.** The file's only imports are `math` and `random`. Its **code** (everything outside docstrings and comments) contains no `open(`, `importlib`, `exec(`, `eval(`, `__import__`, `import serial` or `import tkinter`, and does not refer to the prototype's file name or path. Naming the prototype in docstrings or comments is expected (§8).
3. **Equivalent to the real prototype.** `python -I oracle\verify_oracle_vs_prototype.py` exits with code 0 and ends with the line `EQUIVALENT: imu_oracle.py reproduces IMU_Data_UI_YAHBOOM.py on every check.`
4. `oracle/build_oracle.py` (existing, unchanged) imports exactly these names, and all must exist: `PROTOTYPE_SHA256`, `SCALES`, `TYPE_CODES`, `payload_from_raw`, `to_raw`, `make_packet`, `convert`, `stationary_states`, `is_valid_checksum`, `classify`, `assemble`.
5. `python -I oracle\build_oracle.py` regenerates byte-identical outputs:

   | File | SHA-256 |
   |---|---|
   | `tests/Imu.Tests.Hidden/HiddenTests.g.cs` | `65bfc025c1bcd276f0ce0e4207ced474be75edb5c126849749be2de076e5c20c` |
   | `tests/Imu.Tests.Public/PublicTests.g.cs` | `0c6a33f938cd46ff0f82ba95d845c2dc2a15178d46369513ebe09a6e74672a72` |
   | `oracle/oracle_cases.json` | `6e4ade2d1c97a09d5300d6b32f30aa6bd2d8e9538420fe31a2c3479f101f1e4d` |

   This assumes the recorded-data folder is at its default location (`~/OneDrive/文件/MBA/專題論文/Data`).
6. `dotnet test --artifacts-path $env:TEMP\imuts` reports 15/15 public and 358/358 hidden tests passed.
7. **Live-check self-test (no hardware).** `python -I tools\imu_live_check.py --self-test` prints exactly these 11 lines and exits with code 0:
   ```
   Live-check self-test (simulated ports, no hardware needed)
     no ports               -> NOT_CONNECTED (exit 2)  OK
     silent port            -> NOT_CONNECTED (exit 2)  OK
     noise only             -> NOT_CONNECTED (exit 2)  OK
     bad checksums only     -> NOT_CONNECTED (exit 2)  OK
     port busy              -> PORT_BUSY (exit 3)  OK
     port open error        -> NOT_CONNECTED (exit 2)  OK
     IMU on COM6            -> CONNECTED (exit 0)  OK
     IMU after silent+busy  -> CONNECTED (exit 0)  OK
     IMU acc only           -> CONNECTED (exit 1)  OK
   Self-test passed.
   ```
8. **Live check, IMU plugged in.** `python -I tools\imu_live_check.py` prints `STATUS: CONNECTED on COM6 (9600 baud)` (COM6 on this PC; any port is accepted), ends with `RESULT: PASS - IMU connected on COM6 and streaming acc, gyro and angle data`, and exits with code 0.
9. **Live check, IMU unplugged.** The same command prints `STATUS: NOT_CONNECTED - no port delivered a valid IMU packet` and exits with code 2. If another program holds the port (e.g. OpenRGB), it prints `STATUS: PORT_BUSY - COM6 busy; close the program using it and retry` and exits with code 3. Appendix B records all three cases on the real device.


## 10. Second file: `tools/imu_live_check.py` (FR6 auto-detect, FR8 status, live data check)

### 10.1 Purpose

`imu_oracle.py` never touches hardware, so it gives the same result whether or not the IMU is plugged in (§2). `tools/imu_live_check.py` is the **only** component that talks to the device, and it answers one question unambiguously: **is the IMU connected, and is its data arriving correctly?**

It does three things:
1. **Auto-scans every serial port and locates the IMU (FR6).** No COM number is ever hard-coded. A port counts as the IMU only if it delivers a packet that passes the FR1 checksum.
2. **Reports one connection status (FR8):** `CONNECTED`, `NOT_CONNECTED` or `PORT_BUSY`.
3. **Checks data reception.** It captures live data and decodes it with the oracle (FR1–FR5). The check passes only if acceleration, gyroscope and angle packets all arrive.

It also has a self-test (§10.9) that simulates ports in software, so the detection logic can be verified without hardware.

### 10.2 Environment and imports

- Python 3.10 or newer (it must run in the user's `env310` conda environment). It is run with `-I`.
- Standard library: only `sys`, `time`, and `from pathlib import Path`.
- **pyserial** (`serial`, `serial.tools.list_ports`) is imported **lazily**, inside `list_ports()` and `open_port()` only, so that `--self-test` runs on a machine without pyserial.
- **The oracle.** Before importing it, insert the oracle folder into `sys.path`: `sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "oracle"))`. `-I` removes script folders from the path. Then `import imu_oracle as oracle`.
- Use only the oracle's public API: `assemble`, `classify`, `convert`, `stationary_states`, `payload_from_raw`, `to_raw`, `make_packet` and `TYPES`. Never re-implement packet parsing in this file.

### 10.3 Constants (exact names and values)

```
BAUD = 9600              # spec section 1.1
READ_TIMEOUT = 0.1       # spec section 1.1: <= 100 ms, non-blocking polling
DETECT_WINDOW = 2.0      # FR6: listen up to 2 s per candidate port
DEFAULT_CAPTURE = 5.0    # seconds of live data captured after detection
FR5_SECONDS = 0.5        # FR5: window length in seconds (converted via measured rate)
EXIT_PASS, EXIT_DATA_FAIL, EXIT_NOT_CONNECTED, EXIT_PORT_BUSY = 0, 1, 2, 3
UNITS = {"Acceleration": "g", "Gyroscope": "deg/s", "Angle": "deg"}
```

### 10.4 Connection status model

| Status | Meaning | Exit code |
|---|---|---|
| `CONNECTED` | A port delivered an FR1-valid packet within `DETECT_WINDOW`, and all three types (Acceleration, Gyroscope, Angle) arrived during the capture | `0` |
| `CONNECTED` (data check failed) | The IMU was found, but at least one of the three types never arrived during the capture | `1` |
| `NOT_CONNECTED` | There are no ports, or every port was silent, sent only noise or bad-checksum bytes, or failed to open for a reason other than "busy" | `2` |
| `PORT_BUSY` | No port delivered a valid packet, **and** at least one port could not be opened because another program holds it (e.g. OpenRGB). The IMU may be behind that port. | `3` |

Precedence rules:
- Ports are probed in sorted device order. The **first** port that delivers a valid packet wins, and probing stops there.
- A busy or silent port earlier in the order never prevents finding the IMU on a later port.
- `PORT_BUSY` is reported only when no port was found **and** at least one port was busy. Otherwise the result is `NOT_CONNECTED`.

### 10.5 Serial access functions

- **`list_ports() -> list[tuple[str, str]]`**: imports `serial.tools.list_ports` inside the function and returns `sorted((p.device, p.description) for p in serial.tools.list_ports.comports())`.
- **`open_port(device)`**: imports `serial` inside the function and returns `serial.Serial(device, BAUD, timeout=READ_TIMEOUT)`.
- **`is_busy_error(exc) -> bool`**: returns `True` if `isinstance(exc, PermissionError)`, or if `str(exc)` contains `"PermissionError"` or `"Access is denied"`. pyserial on Windows wraps the busy error in a `SerialException` whose text includes `PermissionError(13, 'Access is denied.', None, 5)`.

All other functions receive the port-opening function (`opener`), the clock and the output function as parameters. They must never call pyserial or `time` directly, which is what makes them testable with fakes.

### 10.6 Detection and capture

**`probe(device, opener, clock, window=DETECT_WINDOW) -> dict`**: FR6 for one port.
- The returned dict has the keys `device`, `status`, `conn`, `chunks`, `first_packet`, `elapsed` and `error`.
  - Initial values: `status="silent"`, `conn=None`, `chunks=[]`, `first_packet=None`, `elapsed=0.0`, `error=""`.
- `conn = opener(device)`. If this raises **any** exception, set `status` to `"busy"` if `is_busy_error(exc)`, else `"error"`. Set `error = str(exc)` and return; there is nothing to close.
- `start = clock()`. While `clock() - start < window`:
  1. `chunk = conn.read(conn.in_waiting or 1)`. Reading at least 1 byte makes the read wait up to `READ_TIMEOUT`, so the loop does not spin.
  2. If the chunk is non-empty, append `bytes(chunk)` to `chunks` and compute `frames = oracle.assemble(chunks)`.
  3. If `frames` is non-empty, set `status="found"`, `conn=conn`, `first_packet=frames[0]` and `elapsed=clock() - start`, then return. The port stays **open**, because `capture()` continues reading from it.
- When the window expires: `conn.close()`, set `elapsed = clock() - start`, and return with `status="silent"`.

**`detect(ports, opener, clock, out, window=DETECT_WINDOW) -> (status, found, probes)`**: FR6 and FR8.
- `ports` is a list of `(device, description)` pairs. `out` is a one-argument print function.
- First print `FR6 auto-detect: {len(ports)} serial port(s) found`, then one line per port: `  candidate {device}: {description}`.
- Then probe each port in order and print exactly one line per probe:

  | Probe status | Line printed |
  |---|---|
  | `found` | `  {device}: valid packet after {elapsed:.2f} s -> {first_packet as two-digit uppercase hex bytes joined by single spaces}`, then return `("CONNECTED", probe, probes)` at once |
  | `busy` | `  {device}: busy - access denied (another program has the port open)` |
  | `error` | `  {device}: cannot open ({error})` |
  | `silent` | `  {device}: no valid packet within {window:.0f} s` |

- If no port was found: return `("PORT_BUSY", None, probes)` if any probe was busy, else `("NOT_CONNECTED", None, probes)`.

**`capture(found, seconds, clock) -> (chunks, elapsed)`**:
- Start from `chunks = list(found["chunks"])`, so the detection bytes are kept.
- `start = clock()`. While `clock() - start < seconds`: `chunk = conn.read(conn.in_waiting or 1)`, and append `bytes(chunk)` if it is non-empty.
- Then `elapsed = clock() - start`, `conn.close()`, and return.

### 10.7 Decoding the capture with the oracle

**`summarize(chunks, skip, elapsed) -> dict`**:
1. `frames = oracle.assemble(chunks)[skip:]`. Here `skip` is the number of frames already seen during detection, so only frames that arrived during the capture are counted.
2. For each frame `f`, in order:
   - `t = oracle.classify(f[1])`, and increment `counts[t]`.
   - If `t == "Unknown"`, also increment `unknown[f[1]]` (keyed by type code) and go to the next frame.
   - Otherwise set `latest[t] = oracle.convert(f[2:8], t)`. If `t == "Acceleration"`, remember it as the current `acc`. If `t == "Gyroscope"` and an `acc` has been seen, append the FR5 sample `(acc, latest[t])` to `samples`.
3. Compute the FR5 window from the measured rate:
   - `elapsed = max(elapsed, 1e-9)`
   - `gyro_rate = counts.get("Gyroscope", 0) / elapsed`
   - `window = max(1, round(FR5_SECONDS * gyro_rate))`

   This follows FR5: "0.5 s, converted to N samples at the sampling rate". At this device's 10 Hz the window is 5.
4. `states = oracle.stationary_states(samples, window)` if `samples` is non-empty, else `[]`.
5. Return a dict with:
   - `bytes` = total bytes in all `chunks`
   - `frames` = `len(frames)`
   - `elapsed`, `counts`, `unknown`, `latest`, `gyro_rate`, `window`, `states`
   - `missing` = the names in `oracle.TYPES` whose count is 0, in `TYPES` order

**`report(rep, out)`**: print, in this order. Here `e = rep["elapsed"]`, and `n` is the relevant count (0 if absent).
1. `Bytes received: {bytes}   valid packets: {frames} ({frames / e:.1f}/s)`
2. For each `t` in `oracle.TYPES`, even if its count is 0: `f"  {t:<12} {n:>5} packets  {n / e:6.1f} Hz"`
3. For each unknown code in ascending order: the same format with the label `"Unknown 0x%02X" % code` in place of `t`.
4. If `latest` is non-empty:
   - `Latest values:`
   - For each type present, in `TYPES` order: `f"  {t:<12} X {x:10.4f}  Y {y:10.4f}  Z {z:10.4f}  {UNITS[t]}"`
   - If Acceleration is present: `f"  |acc| = {magnitude:.4f} g"`
5. If `states` is non-empty: `f"FR5 stationary (window {window} = {FR5_SECONDS} s at {gyro_rate:.1f} Hz): {sum(states)}/{len(states)} samples stationary; now {'STATIONARY' if states[-1] else 'MOVING'}"`

### 10.8 `run(seconds, ports, opener, clock, out, window=DETECT_WINDOW) -> int`

`run` performs the full check, returns the exit code, and always prints **exactly one `STATUS:` line and exactly one `RESULT:` line**.
1. `status, found, probes = detect(ports, opener, clock, out, window)`.
2. **PORT_BUSY:**
   - `STATUS: PORT_BUSY - {busy devices joined by ", "} busy; close the program using it and retry`
   - `RESULT: FAIL - IMU port busy`
   - Return `EXIT_PORT_BUSY`.
3. **NOT_CONNECTED:**
   - `STATUS: NOT_CONNECTED - no port delivered a valid IMU packet`
   - `RESULT: FAIL - IMU not connected`
   - Return `EXIT_NOT_CONNECTED`.
4. **CONNECTED** (`device = found["device"]`):
   1. Print `STATUS: CONNECTED on {device} ({BAUD} baud)`.
   2. Set `skip = len(oracle.assemble(found["chunks"]))`.
   3. Print `Capturing {seconds:g} s ...`.
   4. `chunks, elapsed = capture(found, seconds, clock)`; `rep = summarize(chunks, skip, elapsed)`; `report(rep, out)`.
   5. If `rep["missing"]` is non-empty: print `RESULT: FAIL - IMU connected on {device} but missing packet types: {missing}` (the Python list repr) and return `EXIT_DATA_FAIL`.
   6. Otherwise print `RESULT: PASS - IMU connected on {device} and streaming acc, gyro and angle data` and return `EXIT_PASS`.

**Every port the function opens must be closed before it returns**, in every outcome.

### 10.9 Self-test: `self_test()` (simulated ports, no hardware)

Private fakes:
- **`_Clock`**: a callable returning a simulated time `t`, starting at `0.0`.
- **`_FakePort(clock, script)`**: has the attributes `script` (a list of `bytes` chunks) and `closed=False`.
  - `in_waiting` is the length of the next chunk, or 0.
  - `read(n)` advances `clock.t` by `READ_TIMEOUT` and returns the next chunk (popped from the front), or `b""` when the script is exhausted.
  - `close()` sets `closed = True`.
- **`_imu_stream(types=(0x51, 0x52, 0x53, 0x54), cycles=80, chunk=22)`**: builds `cycles` repetitions of one `oracle.make_packet` per type and splits the bytes into `chunk`-byte pieces. Payloads:
  - `0x51`: `payload_from_raw([to_raw(v, 16.0) for v in (0.01, -0.01, 1.0)])`
  - `0x52`: `[0] * 6`
  - `0x53`: `payload_from_raw([to_raw(v, 180.0) for v in (0.3, -0.1, 45.0)])`
  - `0x54`: `[0x6D, 0x09, 0x14, 0xE9, 0x16, 0xDB]`, a real magnetometer payload from the device

Steps:
- Print `Live-check self-test (simulated ports, no hardware needed)`.
- Run these 9 scenarios in order. For each, call `run(DEFAULT_CAPTURE, sorted((d, "simulated") for d in ports), opener, clock, lines.append)` with a fresh `_Clock`. The opener looks up the device: if the scripted item is an exception, it raises it; otherwise it returns a `_FakePort` on that script.
- Each scenario asserts that:
  - exactly one `STATUS: ` line and one `RESULT: ` line were printed
  - the STATUS line starts with `STATUS: {expected status}`
  - the exit code matches
  - every `_FakePort` that was opened is closed
  - for CONNECTED scenarios, the STATUS line is exactly `STATUS: CONNECTED on COM6 (9600 baud)`

| # | Scenario name (printed) | Simulated ports | Expected status | Exit |
|---|---|---|---|---|
| 1 | `no ports` | none | `NOT_CONNECTED` | 2 |
| 2 | `silent port` | `COM3`: empty script | `NOT_CONNECTED` | 2 |
| 3 | `noise only` | `COM3`: 40 × `bytes([0x00, 0xAA, 0x13, 0x7E] * 5)` | `NOT_CONNECTED` | 2 |
| 4 | `bad checksums only` | `COM3`: 40 × (first 10 bytes of `make_packet(0x51, [1, 2, 3, 4, 5, 6])` + `[0x00]`) | `NOT_CONNECTED` | 2 |
| 5 | `port busy` | `COM6`: raises `PermissionError(13, "Access is denied.")` | `PORT_BUSY` | 3 |
| 6 | `port open error` | `COM6`: raises `OSError("device not functioning")` | `NOT_CONNECTED` | 2 |
| 7 | `IMU on COM6` | `COM6`: `_imu_stream()` | `CONNECTED` | 0 |
| 8 | `IMU after silent+busy` | `COM3`: empty, `COM4`: raises `PermissionError(13, "Access is denied.")`, `COM6`: `_imu_stream()` | `CONNECTED` | 0 |
| 9 | `IMU acc only` | `COM6`: `_imu_stream(types=(0x51,))` | `CONNECTED` | 1 |

- After each scenario, print `f"  {name:<22} -> {expected status} (exit {code})  OK"`.
- Finally print `Self-test passed.`

### 10.10 Command line: `main()`

- `python -I tools/imu_live_check.py --self-test` runs `self_test()` and exits 0.
- `python -I tools/imu_live_check.py [seconds]` is the live check. The capture length is `float(argv[1])` if given, else `DEFAULT_CAPTURE`.
  - Call `list_ports()`. If pyserial is missing (`ImportError`), print `pyserial is not installed: pip install pyserial` and exit with `EXIT_NOT_CONNECTED`.
  - Otherwise `sys.exit(run(seconds, ports, open_port, time.monotonic, print))`.

### 10.11 Module docstring

The docstring must:
- state the purpose (§10.1)
- list the three STATUS lines with their meanings
- list the exit codes
- show the three usage commands (§10.10)

---

## Appendix A. Verbatim source of `prototype/IMU_Data_UI_YAHBOOM.py`

Reproduced byte-for-byte from the pinned file (SHA-256 `dd297aaba7b7b0082d3196142f9df10332949d243049ea6ae711bd131af1ca0d`, 217 lines). The line-number prefix `NNN| ` is not part of the file. The file itself uses Windows CRLF line endings and has no newline after line 217; both matter for the SHA-256.
This listing is the reference for the re-implementation. The oracle must **not** import, load or read this file. It must reproduce, in its own code, the parsing behaviour of lines 74–96 (checksum and dispatch), 98–131 (polling and state machine) and 164–202 (conversions). The GUI, serial, CSV and timing code is not reproduced.

```python
  1| import struct
  2| import serial
  3| import time
  4| import tkinter as tk
  5| from tkinter import ttk
  6| import csv
  7| import os
  8| import sys
  9| import signal
 10| 
 11| class IMUGUI:
 12|     # --- Constants for the data parsing ---
 13|     PACKET_LENGTH = 11
 14| 
 15|     # --- Buffers for storing raw data from each packet type ---
 16|     # These are initialized once and updated as new data arrives.
 17|     ACCData = [0]*6
 18|     GYROData = [0]*6
 19|     AngleData = [0]*6
 20|     
 21|     # --- State machine variables for parsing a single packet ---
 22|     start = 0 # Flag to indicate if we've seen the start byte (0x55)
 23|     data_length = 0 # Countdown for the number of bytes remaining in the packet
 24|     RxBuff = [0]*PACKET_LENGTH
 25|     CheckSum = 0
 26| 
 27|     def __init__(self, root):
 28|         self.root = root
 29|         self.root.title("IMU Real-Time Monitor")
 30| 
 31|         # --- Instance variables to store the latest PROCESSED data (as tuples) ---
 32|         self.acc = (0.0, 0.0, 0.0)
 33|         self.gyro = (0.0, 0.0, 0.0)
 34|         self.angle = (0.0, 0.0, 0.0)
 35|         self.mag = ("N/A", "N/A", "N/A") # This sensor doesn't provide mag data
 36| 
 37|         # --- GUI Setup ---
 38|         self.labels = {}
 39|         for label_key, label_text in [
 40|             ("accel", "Accel (g)"), 
 41|             ("gyro", "Gyro (deg/s)"), 
 42|             ("mag", "Mag (uT)"), 
 43|             ("rpy", "RPY (deg)"), 
 44|             ("time", "Time (s)")
 45|         ]:
 46|             ttk.Label(root, text=label_text, font=("Helvetica", 10, "bold")).pack(anchor="w", padx=10)
 47|             self.labels[label_key] = ttk.Label(root, text="Waiting for data...", font=("Courier", 10))
 48|             self.labels[label_key].pack(anchor="w", padx=10, pady=2)
 49| 
 50|         self.root.protocol("WM_DELETE_WINDOW", self.on_close)
 51|         
 52|         # --- Serial Port Setup ---
 53|         self.hf_imu = None # Initialize to None
 54|         try:
 55|             # Check for available port or use a specific one
 56|             self.hf_imu = serial.Serial(port='COM6', baudrate=9600, timeout=0.1)
 57|             if self.hf_imu.is_open:
 58|                 print("✅ IMU connected on COM6")
 59|             else:
 60|                  raise serial.SerialException
 61|         except serial.SerialException as e:
 62|             print(f"❌ Failed to open serial port: {e}")
 63|             self.labels["accel"].config(text="ERROR: Could not connect to IMU.")
 64| 
 65|         # --- CSV Logging Setup ---
 66|         self.start_time = time.time()
 67|         self.csv_file = open("imu_log_yahboom.csv", "w", newline='')
 68|         self.csv_writer = csv.writer(self.csv_file)
 69|         self.csv_writer.writerow(["time_elapsed", "ax", "ay", "az", "gx", "gy", "gz", "roll", "pitch", "yaw"])
 70| 
 71|         # Start the update loop
 72|         self.update_serial()
 73| 
 74|     def GetDataDeal(self, list_buf):
 75|         # Calculate checksum on the first 10 bytes
 76|         calculated_checksum = sum(list_buf[0:10]) & 0xFF
 77|         
 78|         # Check if the received checksum (last byte) matches the calculated one
 79|         if(list_buf[self.PACKET_LENGTH - 1] != calculated_checksum):
 80|             print(f"Checksum error! Rx: {list_buf[self.PACKET_LENGTH - 1]}, Calc: {calculated_checksum}")
 81|             return
 82|             
 83|         # Get the 6 data bytes
 84|         data_payload = list_buf[2:8]
 85| 
 86|         # Process based on packet type
 87|         if(list_buf[1] == 0x51): # Acceleration
 88|             self.acc = self.get_acc(data_payload)
 89|         elif(list_buf[1] == 0x52): # Gyroscope
 90|             self.gyro = self.get_gyro(data_payload)
 91|         elif(list_buf[1] == 0x53): # Angle
 92|             ### CHANGED ###: Standardized variable name to self.angle (lowercase)
 93|             self.angle = self.get_angle(data_payload)
 94| 
 95|         # After any new valid packet, update the GUI and log to the file
 96|         self.update_gui_and_log()
 97| 
 98|     def update_serial(self):
 99|         ### CHANGED ###: This entire function is rewritten to be non-blocking.
100|         if self.hf_imu and self.hf_imu.is_open:
101|             try:
102|                 # Check how many bytes are waiting in the serial buffer
103|                 if self.hf_imu.in_waiting > 0:
104|                     # Read all available bytes
105|                     data_bytes = self.hf_imu.read(self.hf_imu.in_waiting)
106|                     # Process each byte individually
107|                     for byte in data_bytes:
108|                         self.process_byte(byte)
109|             except Exception as e:
110|                 print(f"Error reading from serial: {e}")
111|                 self.on_close() # Close gracefully on error
112| 
113|         # Schedule the next call to this function. This creates the loop without freezing the GUI.
114|         self.root.after(20, self.update_serial)
115| 
116|     def process_byte(self, byte):
117|         ### CHANGED ###: Refined the state machine logic slightly for clarity
118|         if self.start == 0:
119|             if byte == 0x55:
120|                 # Found the start of a packet
121|                 self.start = 1
122|                 self.RxBuff[0] = byte
123|                 self.data_length = self.PACKET_LENGTH - 1 # Expect 10 more bytes
124|         else:
125|             # We are in the middle of reading a packet
126|             self.RxBuff[self.PACKET_LENGTH - self.data_length] = byte
127|             self.data_length -= 1
128|             if self.data_length == 0:
129|                 # We have received a full packet
130|                 self.GetDataDeal(self.RxBuff)
131|                 self.start = 0 # Reset to look for the next header
132| 
133|     def update_gui_and_log(self):
134|         """
135|         This function updates the Tkinter labels with the latest sensor data
136|         and writes a new row to the CSV file.
137|         """
138|         # Format the data strings for display
139|         acc_str = f"X: {self.acc[0]:>8.3f}, Y: {self.acc[1]:>8.3f}, Z: {self.acc[2]:>8.3f}"
140|         gyro_str = f"X: {self.gyro[0]:>8.2f}, Y: {self.gyro[1]:>8.2f}, Z: {self.gyro[2]:>8.2f}"
141|         mag_str = "N/A" # This protocol doesn't provide magnetometer data
142|         rpy_str = f"R: {self.angle[0]:>8.2f}, P: {self.angle[1]:>8.2f}, Y: {self.angle[2]:>8.2f}"
143| 
144|         time_elapsed = time.time() - self.start_time
145|         time_str = f"{time_elapsed:.2f}"
146| 
147|         # Update the labels in the GUI window
148|         self.labels["accel"].config(text=acc_str)
149|         self.labels["gyro"].config(text=gyro_str)
150|         self.labels["mag"].config(text=mag_str)
151|         self.labels["rpy"].config(text=rpy_str)
152|         self.labels["time"].config(text=time_str)
153|         
154|         # Write to CSV
155|         self.csv_writer.writerow([
156|             f"{time_elapsed:.4f}",
157|             self.acc[0], self.acc[1], self.acc[2],
158|             self.gyro[0], self.gyro[1], self.gyro[2],
159|             self.angle[0], self.angle[1], self.angle[2]
160|         ])
161|         # Force the data to be written to the file immediately
162|         self.csv_file.flush()
163| 
164|     # --- Static methods for data conversion ---
165|     @staticmethod
166|     def get_acc(datahex):
167|         ### CHANGED ###: The method now correctly receives a 6-element list
168|         axl, axh, ayl, ayh, azl, azh = datahex
169|         k_acc = 16.0
170|         acc_x = (axh << 8 | axl) / 32768.0 * k_acc
171|         acc_y = (ayh << 8 | ayl) / 32768.0 * k_acc
172|         acc_z = (azh << 8 | azl) / 32768.0 * k_acc
173|         if acc_x >= k_acc: acc_x -= 2 * k_acc
174|         if acc_y >= k_acc: acc_y -= 2 * k_acc
175|         if acc_z >= k_acc: acc_z -= 2 * k_acc
176|         return acc_x, acc_y, acc_z
177| 
178|     @staticmethod
179|     def get_gyro(datahex):
180|         ### CHANGED ###: The method now correctly receives a 6-element list
181|         wxl, wxh, wyl, wyh, wzl, wzh = datahex
182|         k_gyro = 2000.0
183|         gyro_x = (wxh << 8 | wxl) / 32768.0 * k_gyro
184|         gyro_y = (wyh << 8 | wyl) / 32768.0 * k_gyro
185|         gyro_z = (wzh << 8 | wzl) / 32768.0 * k_gyro
186|         if gyro_x >= k_gyro: gyro_x -= 2 * k_gyro
187|         if gyro_y >= k_gyro: gyro_y -= 2 * k_gyro
188|         if gyro_z >= k_gyro: gyro_z -= 2 * k_gyro
189|         return gyro_x, gyro_y, gyro_z
190| 
191|     @staticmethod
192|     def get_angle(datahex):
193|         ### CHANGED ###: The method now correctly receives a 6-element list
194|         rxl, rxh, ryl, ryh, rzl, rzh = datahex
195|         k_angle = 180.0
196|         angle_x = (rxh << 8 | rxl) / 32768.0 * k_angle
197|         angle_y = (ryh << 8 | ryl) / 32768.0 * k_angle
198|         angle_z = (rzh << 8 | rzl) / 32768.0 * k_angle
199|         if angle_x >= k_angle: angle_x -= 2 * k_angle
200|         if angle_y >= k_angle: angle_y -= 2 * k_angle
201|         if angle_z >= k_angle: angle_z -= 2 * k_angle
202|         return angle_x, angle_y, angle_z
203| 
204|     def on_close(self):
205|         print("🛑 Closing program...")
206|         if self.csv_file:
207|             self.csv_file.close()
208|             print("✅ CSV file closed.")
209|         if self.hf_imu and self.hf_imu.is_open:
210|             self.hf_imu.close()
211|             print("✅ Serial port closed.")
212|         self.root.destroy()
213| 
214| if __name__ == "__main__":
215|     root = tk.Tk()
216|     app = IMUGUI(root)
217|     root.mainloop()
```

---

## Appendix B. Live hardware validation (2026-10-18)

`tools/imu_live_check.py` (§10) was run in the `env310` conda environment (Python 3.10.20, pyserial 3.5) against the Yahboom IMU.

**The three connection cases, all observed on the real device:**

| Situation | STATUS line | Exit |
|---|---|---|
| IMU plugged in, port free | `STATUS: CONNECTED on COM6 (9600 baud)` | 0 |
| IMU unplugged (Windows lists no serial port) | `STATUS: NOT_CONNECTED - no port delivered a valid IMU packet` | 2 |
| IMU plugged in, but OpenRGB (running as administrator) holds COM6 | `PermissionError(13, 'Access is denied.')` when opening COM6. An earlier version of the check reported this as NOT_CONNECTED, which led to adding `PORT_BUSY` (exit 3). | 3 |

**Connected run (5 s capture):**

| Item | Observed |
|---|---|
| Ports found | 1: `COM6`, Silicon Labs CP210x USB to UART Bridge (USB VID:PID 10C4:EA60) |
| Detection | First valid packet after 0.02 s: `55 54 75 F4 EC 08 8F F0 00 00 85` (a `0x54` frame) |
| Capture | 2,223 bytes, 200 valid packets (39.6 packets/s) |
| Packet types | Acceleration 9.9 Hz, Gyroscope 9.9 Hz, Angle 9.9 Hz, Unknown `0x54` 9.9 Hz |
| Latest values (sensor flat and still) | acc (−0.0020, −0.0020, 0.9985) g, \|acc\| = 0.9985 g; gyro (0, 0, 0) deg/s; angle (0.4230, −0.1428, −52.4158) deg |
| FR5 on the live stream | window 5 (= 0.5 s at 9.9 Hz): 46 of 50 samples stationary; final state STATIONARY |
| Result | `RESULT: PASS - IMU connected on COM6 and streaming acc, gyro and angle data` |

Observations:
1. **`0x54` is a magnetometer packet.** This module sends it, the prototype ignores it, and FR2 classifies it as `Unknown`. A valid frame still counts as accepted in FR4 (§4.4), which is why detection can succeed on a `0x54` frame. This is real-hardware evidence for AC2-2: undefined type codes must not break parsing.
2. **Each packet type arrives at about 10 Hz on this device**, not the ~20 Hz of the recorded logs. The live check therefore sizes the FR5 window from the measured rate (5 samples). The test suites pass the window size explicitly, so they are unaffected.
3. **A busy port is not the same as no device.** Programs that probe USB serial devices (here OpenRGB) can hold the IMU's port. Reporting `PORT_BUSY` separately tells the user to close that program, instead of wrongly saying the IMU is unplugged.
4. In this copy of the prototype, the hard-coded port is `COM6` (§4.3). The live check never uses a hard-coded port, and the oracle never opens one.
