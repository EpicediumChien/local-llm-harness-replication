# IMU PC-Side Interface Program: Requirements Specification (C# Port)

**Document version**: v1.0
**Project**: Test-First or Direct Generation? A Comparative Study of LLM C# Code Generation, Using an IMU Sensing System as the Case
**Source basis**: The existing Python prototype (Tkinter + pySerial, Yahboom IMU module, verified to work correctly)
**Purpose of this document**: The shared requirements input for both generation workflows, the "test-first group" and the "direct-generation group" (see Research Method §4.1). FR1–FR5 are core-logic requirements that can be unit-tested independently. FR6–FR10 are application-integration requirements.

---

## 0. Terms and coordinate definitions

| Symbol | Meaning | Unit | Source packet |
|---|---|---|---|
| ax, ay, az | Three-axis acceleration | g (gravitational acceleration) | Packet type 0x51 |
| gx, gy, gz | Three-axis angular velocity | deg/s | Packet type 0x52 |
| rx, ry, rz | Three-axis attitude angle (roll, pitch, yaw) | deg | Packet type 0x53 |

"9-axis" refers to the three groups above, nine values in total. The three 3D diagrams correspond to the three data groups: acceleration, angular velocity and attitude angle (see FR9).

---

## 1. Hardware communication specification (ported from the Python prototype; this is existing correct behaviour and must not be changed)

### 1.1 Physical layer
- Connection: USB-to-serial (virtual COM port)
- Baud rate: 9600
- Timeout: a read timeout within 100 ms is recommended (non-blocking polling)

### 1.2 Packet format
- Packet length: fixed at 11 bytes
- Start code: byte 1 (index 0) is always `0x55`
- Type code: byte 2 (index 1), as defined in the table below
- Data payload: bytes 3–8 (indices 2–7; 6 bytes in total: three little-endian 16-bit integers)
- Checksum: byte 11 (index 10, the last byte)

| Type code | Packet type | Payload content |
|---|---|---|
| 0x51 | Acceleration | ax, ay, az (2 bytes each, little-endian) |
| 0x52 | Angular velocity | gx, gy, gz (2 bytes each, little-endian) |
| 0x53 | Attitude angle | rx, ry, rz (2 bytes each, little-endian) |
| Other | Undefined | Must be marked as Unknown; must not interrupt the overall parsing flow |

### 1.3 Checksum algorithm
```
checksum = SUM(byte[0..9]) & 0xFF
Valid packet condition: checksum == byte[10]
```

### 1.4 Numeric conversion formula
The conversion formula has the same structure for all three groups; only the range coefficient differs:
```
raw16 = (highByte << 8) | lowByte          // little-endian combination
value = (raw16 / 32768.0) * scale
if value >= scale:
    value -= 2 * scale                      // range wrap-around correction
```

| Data group | scale (range coefficient) |
|---|---|
| Acceleration | 16.0 (unit: g) |
| Angular velocity | 2000.0 (unit: deg/s) |
| Attitude angle | 180.0 (unit: deg) |

---

## 2. Core-logic functional requirements (FR1–FR5, independently unit-testable)

### FR1: Packet checksum validation
- **Input**: an 11-byte packet
- **Behaviour**: compute and compare the checksum according to the formula in §1.3
- **Output**: a Boolean (valid / invalid)
- **Acceptance criteria**:
  - AC1-1: a valid packet (correct checksum) returns true
  - AC1-2: a packet whose checksum has been tampered with returns false
  - AC1-3: the boundary packets of all `0x00` and all `0xFF` must be judged correctly

### FR2: Packet type dispatch
- **Input**: byte 2 of the packet (index 1, the type code)
- **Behaviour**: classify according to the table in §1.2
- **Output**: an enumeration (Acceleration / Gyroscope / Angle / Unknown)
- **Acceptance criteria**:
  - AC2-1: each of the three known codes 0x51 / 0x52 / 0x53 maps to its correct classification
  - AC2-2: an undefined type code returns Unknown and must not throw an exception that interrupts the parsing flow

### FR3: Sensor value conversion
- **Input**: a 6-byte payload (three little-endian 16-bit integers) plus the data-group type
- **Behaviour**: convert to physical values according to the formula in §1.4
- **Output**: a triple (X, Y, Z floating-point numbers)
- **Acceptance criteria**:
  - AC3-1: for known byte combinations, the converted result must be within 1e-3 of the Python prototype's corresponding output
  - AC3-2: must cover the range coefficient of each of the three data groups (acceleration / angular velocity / attitude angle)
  - AC3-3: boundary tests include the maximum positive value, the maximum negative value (range-boundary wrap-around), and a value of 0

### FR4: Byte state machine (packet assembly)
- **Input**: a byte sequence of any length (it may contain noise, multiple packets, and incomplete packets that arrive across batches)
- **Behaviour**: scan for the start code 0x55, collect 11 bytes to form a candidate packet, and submit it to FR1 for validation
- **Output**: each time a valid packet is completely assembled, trigger the downstream processing once (an event or callback)
- **Acceptance criteria**:
  - AC4-1: when the input is exactly one complete valid packet, parsing is triggered once
  - AC4-2: when the input contains multiple consecutive packets (possibly interleaved with noise bytes), each one triggers in order
  - AC4-3: when a packet is cut at any position and arrives in two (or more) parts, the state machine must accumulate correctly across calls and assemble it

### FR5: Stationary detection (new; not provided by the Python prototype; a requirement added for this work)
- **Input**: the sequence of angular-velocity and acceleration samples within the most recent time window (0.5 s suggested, converted to N samples according to the sampling rate)
- **Behaviour**:
  - Condition A: for every sample in the time window, |gx|, |gy| and |gz| are all below the angular-velocity stationary threshold (suggested default 2.0 deg/s; must be configurable)
  - Condition B: within the time window, the acceleration vector magnitude `sqrt(ax²+ay²+az²)` must fall within the allowed range around the static gravity reference value (suggested: centred on 1g with an allowed error of ±0.05g; must be configurable)
  - When Condition A and Condition B both hold, the state is judged stationary (IsStationary = true)
- **Output**: a Boolean (stationary / not stationary)
- **Acceptance criteria**:
  - AC5-1: a sample sequence that continuously has angular velocity close to (0,0,0) and acceleration magnitude continuously close to 1g should be judged stationary
  - AC5-2: when the angular velocity on any axis clearly exceeds the threshold (e.g. shaking), it should be judged not stationary
  - AC5-3: when the acceleration magnitude clearly deviates from 1g (e.g. free fall or strong acceleration), it should be judged not stationary even if the angular velocity is very small
  - AC5-4: before the time window has accumulated enough samples (just after program start), the behaviour must be clearly defined (suggested default: not stationary until there are enough samples)

---

## 3. Application-integration functional requirements (FR6–FR10; depend on external environments such as the serial port and UI; both generation workflows share the same scaffold; not included in the core comparison)

### FR6: Automatic USB / COM port detection
- At program start, enumerate the serial ports currently available on the system (`SerialPort.GetPortNames()` or equivalent). The port number must not be hard-coded as in the Python prototype (e.g. COM4).
- Try to open each candidate port in turn with the §1.1 specification (9600 baud), and within a short timeout window (2 seconds suggested) listen for whether at least one valid packet that passes FR1 validation is received.
- The first port that validates successfully is judged to be the IMU's port and is formally connected. If all ports fail, the state is treated as not connected (entering the FR8 warning state).

### FR7: Automatic reconnection
- During a connection, if either of the following occurs, the reconnection flow must be triggered: the serial port throws an I/O exception (e.g. the device is unplugged), or no valid packet is received within a continuous timeout window (3 seconds suggested).
- Reconnection flow: close the existing connection → wait for a back-off period (suggested: start at 1 second, double on each failure, up to a limit such as 10 seconds) → re-run the FR6 port detection.
- After a successful reconnection, normal data acquisition and UI updates must resume, and the FR8 warning state must be cleared.

### FR8: Not-connected state warning
- While the program is in the "not yet connected" or "attempting to reconnect" state, the UI must show a clear and continuously visible warning (such as a banner, a status light or a text prompt). It must not let the user mistakenly believe the data is still updating normally.
- In the warning state, the last valid values may remain displayed (marked as "not real-time"), or be replaced by a clear waiting prompt. Choose one of the two and define it clearly in the implementation.

### FR9: Real-time 9-axis 3D visualization
The UI must contain three independent 3D dynamic diagrams that reflect the FR3 output values in real time:

1. **Acceleration 3D vector diagram**: draw a 3D arrow from the origin with (ax, ay, az) as its components. The arrow's direction and length update in real time, presenting the direction and magnitude of the current resultant acceleration.
2. **Angular-velocity 3D vector diagram**: draw another 3D arrow (or an equivalent rotation-rate indicator) with (gx, gy, gz), presenting the axis and magnitude of the current angular velocity.
3. **Attitude-angle 3D orientation indicator**: rotate a 3D object in real time using (rx, ry, rz) as the rotation (a cube or a simplified body model is suggested), presenting the sensor's current spatial attitude (roll / pitch / yaw).

The three diagrams must be displayed simultaneously and updated in sync (consistent with the data arrival rate, or at least at a recognizable update rate; ≥20 Hz suggested). They must also be linked to the FR5 stationary-detection result (for example, when stationary, all three diagrams visibly stay still, serving as visual evidence of FR5's correctness).

### FR10: Data logging (carried over from the Python prototype)
- Following the prototype's real-time CSV logging behaviour: after each valid packet is parsed, write the timestamp, ax–az, gx–gz and rx–rz to the CSV file and flush immediately.
- The field format follows the prototype: `time_elapsed, ax, ay, az, gx, gy, gz, roll, pitch, yaw`

---

## 4. Non-functional requirements

- NFR1: the UI thread must not be blocked by serial-port reads (following the prototype's asynchronous / polling design)
- NFR2: when the program closes, the serial port and file resources must be released correctly (following the prototype's `on_close` logic)
- NFR3: packets that fail the checksum should be recorded, but must not interrupt the program or throw an unhandled exception

---

## 5. Mapping to the research method

| Requirement | Unit-testable? (public / hidden test target) | Corresponding research-method section |
|---|---|---|
| FR1–FR5 | Yes; pure functions; the main comparison target of test-first vs. direct generation | 4.1, 4.3 |
| FR6–FR10 | No / difficult; depend on external environments such as the serial port and UI | 4.1 (both groups share the scaffold; not counted in the comparison) |

FR5 (stationary detection) is logic newly added in this work and not provided by the Python prototype. Its input/output boundaries are clear and it has no external dependencies, so it is recommended as a fifth core testable function in addition to FR1–FR4, used in the comparison experiment for both the test-first and the direct-generation groups.
