"""
imu_oracle.py — Test oracle for IMU packet parser requirements (FR1–FR5).

This module is a self-contained re-implementation of the parsing behaviour of
the prototype application IMU_Data_UI_YAHBOOM.py, pinned to:
  PROTOTYPE_SHA256 = dd297aaba7b7b0082d3196142f9df10332949d243049ea6ae711bd131af1ca0d

Requirement mapping:
| Requirement                | Oracle function                     | Prototype behaviour it reproduces                      |
|----------------------------|-------------------------------------|--------------------------------------------------------|
| FR1 checksum validation    | is_valid_checksum(packet)           | The checksum test in IMUGUI.GetDataDeal                |
| FR2 packet-type dispatch   | classify(type_code)                 | The 0x51 / 0x52 / 0x53 dispatch in IMUGUI.GetDataDeal  |
| FR3 numeric conversion     | convert(payload, type_name)         | IMUGUI.get_acc / get_gyro / get_angle                  |
| FR4 byte-stream parser     | assemble(chunks)                    | IMUGUI.update_serial + process_byte + GetDataDeal      |
| FR5 stationary detection   | stationary_states(samples, window…) | Reference model (no prototype implementation)          |

Equivalence is verified externally by oracle/verify_oracle_vs_prototype.py.
Run the self-test with:
    python -I imu_oracle.py
"""

import math
import random

# ==============================================================================
# Constants
# ==============================================================================

# PROTOTYPE_SHA256 identifies the exact prototype version reproduced by this oracle.
# It is for documentation and traceability only; it is never verified at runtime
# because the oracle never reads or accesses the prototype file.
PROTOTYPE_SHA256 = "dd297aaba7b7b0082d3196142f9df10332949d243049ea6ae711bd131af1ca0d"
PACKET_LENGTH = 11
HEADER = 0x55
TYPES = ("Acceleration", "Gyroscope", "Angle")
SCALES = {"Acceleration": 16.0, "Gyroscope": 2000.0, "Angle": 180.0}
TYPE_CODES = {"Acceleration": 0x51, "Gyroscope": 0x52, "Angle": 0x53}


# ==============================================================================
# Oracle API
# ==============================================================================

def is_valid_checksum(packet):
    """FR1: Checksum validation reproducing the test in IMUGUI.GetDataDeal.

    Calculates: (sum(packet[0:10]) & 0xFF) == packet[10].
    Note on prototype behaviour: the prototype never validates the header byte
    (packet[0] == 0x55) or the type code (packet[1]) inside GetDataDeal.
    Any 11-byte sequence whose first 10 bytes sum to the 11th byte modulo 256 is accepted.
    """
    return (sum(packet[0:10]) & 0xFF) == packet[10]


def classify(type_code):
    """FR2: Packet-type dispatch reproducing IMUGUI.GetDataDeal.

    Maps 0x51 -> 'Acceleration', 0x52 -> 'Gyroscope', 0x53 -> 'Angle'.
    Any other byte value (0–255) maps to 'Unknown'.
    """
    if type_code == 0x51:
        return "Acceleration"
    elif type_code == 0x52:
        return "Gyroscope"
    elif type_code == 0x53:
        return "Angle"
    return "Unknown"


def convert(payload, type_name):
    """FR3: Numeric conversion per axis reproducing IMUGUI.get_acc / get_gyro / get_angle.

    For each axis (X, Y, Z) in the 6-byte little-endian payload:
      1. raw = (H << 8) | L
      2. v = raw / 32768.0 * k
      3. if v >= k: v -= 2 * k
    Notice the divide-then-multiply order of operations (raw / 32768.0 * k), which
    must be followed exactly to match the prototype's floating-point results bit-for-bit.
    Returns a list of 3 unrounded floats: [x, y, z].
    """
    k = SCALES[type_name]
    xl, xh, yl, yh, zl, zh = payload
    result = []
    for l, h in ((xl, xh), (yl, yh), (zl, zh)):
        raw = (h << 8) | l
        # Divide first, then multiply: follows prototype's exact float calculation
        v = raw / 32768.0 * k
        if v >= k:
            v -= 2 * k
        result.append(v)
    return result


def assemble(chunks):
    """FR4: Byte-stream state machine reproducing IMUGUI.update_serial, process_byte, and GetDataDeal acceptance.

    Simulates arrival of data over serial in arbitrary chunks. Chunk boundaries
    do not alter parsing because parser state (idle vs inside, remaining bytes, buffer)
    persists across chunks within each assemble() call.

    State machine rules reproduced from prototype:
    - Idle: wait for HEADER (0x55). Any non-0x55 byte is discarded.
    - Inside: next 10 bytes are taken unconditionally into buffer (no resync:
      any 0x55 inside payload is treated as payload data).
    - When 11 bytes are collected, validate checksum. If valid, append a copy (list(buffer))
      to results. This copy is required because the prototype reuses a single shared RxBuff list.
    - After 11 bytes, return to idle regardless of whether checksum passed (no rescan of consumed bytes).
    - Unknown type codes with valid checksum are accepted.
    """
    buffer = [0] * PACKET_LENGTH
    remaining = 0
    state = 0  # 0 = IDLE, 1 = INSIDE
    accepted = []

    for chunk in chunks:
        for b in chunk:
            if state == 0:
                if b == HEADER:
                    state = 1
                    buffer[0] = b
                    remaining = PACKET_LENGTH - 1
            else:
                buffer[PACKET_LENGTH - remaining] = b
                remaining -= 1
                if remaining == 0:
                    if is_valid_checksum(buffer):
                        accepted.append(list(buffer))
                    state = 0

    return accepted


def stationary_states(samples, window, gthr=2.0, gref=1.0, tol=0.05):
    """FR5: Stationary detection reference model.

    Evaluates whether the sensor is stationary using a sliding window.
    The stationary state is False until 'window' samples have been accumulated
    (len(buf) == window).

    Once 'window' samples are present in the buffer, the state is True if and only if
    for every sample (accel_xyz, gyro_xyz) in the window, both conditions hold:
      - Condition A: abs(c) < gthr for all three gyro components c (strict <).
      - Condition B: abs(math.sqrt(sum(c * c for c in a)) - gref) <= tol (inclusive <=).
    """
    buf = []
    states = []
    for sample in samples:
        buf = (buf + [sample])[-window:]
        if len(buf) < window:
            states.append(False)
        else:
            is_stat = True
            for a, g in buf:
                # Condition A: strict < on all gyro axes
                cond_a = all(abs(c) < gthr for c in g)
                # Condition B: inclusive <= on accel magnitude vs gref
                mag = math.sqrt(sum(c * c for c in a))
                cond_b = abs(mag - gref) <= tol
                if not (cond_a and cond_b):
                    is_stat = False
                    break
            states.append(is_stat)
    return states


# ==============================================================================
# Helpers shared with test-suite builder
# ==============================================================================

def to_raw(value, scale):
    """Convert an engineering value back to a 16-bit raw integer."""
    raw = round(value * 32768.0 / scale)
    if raw < 0:
        raw += 65536
    return raw


def payload_from_raw(raws):
    """Convert a sequence of 16-bit raw integers into a 6-byte little-endian payload list."""
    res = []
    for r in raws:
        res.append(r & 0xFF)
        res.append((r >> 8) & 0xFF)
    return res


def make_packet(type_code, payload, temp=(0x12, 0x0A)):
    """Assemble an 11-byte packet with a valid trailing checksum byte."""
    body = [HEADER, type_code] + list(payload) + list(temp)
    return body + [sum(body) & 0xFF]


# ==============================================================================
# Self-test
# ==============================================================================

def self_test(n_streams=500, seed=1):
    """Verify oracle correctness against fixed specification examples and invariants."""
    rng = random.Random(seed)

    # 1. Header announcement
    print(f"Oracle reproduces prototype {PROTOTYPE_SHA256[:16]}...")

    # 2. FR1: Checksum validation
    ex = [0x55, 0x51, 0x31, 0xFF, 0x53, 0x02, 0xCD, 0x07, 0x12, 0x0A, 0x1B]
    for _ in range(5000):
        p = [rng.randrange(256) for _ in range(11)]
        if rng.random() < 0.5:
            p[10] = sum(p[:10]) & 0xFF
        assert is_valid_checksum(p) == ((sum(p[:10]) & 0xFF) == p[10])

    assert is_valid_checksum(ex) is True
    ex_bad = list(ex)
    ex_bad[10] = 0x1C
    assert is_valid_checksum(ex_bad) is False
    assert is_valid_checksum([0x00] * 11) is True
    assert is_valid_checksum([0xFF] * 11) is False
    print("FR1 agrees with spec section 1.3 on 5000 random frames and 4 fixed frames")

    # 3. FR2: Packet-type dispatch
    expected_types = {0x51: "Acceleration", 0x52: "Gyroscope", 0x53: "Angle"}
    for c in range(256):
        assert classify(c) == expected_types.get(c, "Unknown")
    print("FR2 agrees with spec section 1.2 on all 256 type codes")

    # 4. FR3: Numeric conversion
    for t, k in SCALES.items():
        for raw in range(65536):
            v = raw / 32768.0 * k
            v = v - 2 * k if v >= k else v
            assert convert(payload_from_raw([raw, raw, raw]), t) == [v, v, v]

    assert convert([0x31, 0xFF, 0x53, 0x02, 0xCD, 0x07], "Acceleration") == [-0.10107421875, 0.29052734375, 0.97509765625]
    assert convert([0xE8, 0x03, 0xFF, 0xFF, 0x00, 0x80], "Gyroscope") == [61.03515625, -0.06103515625, -2000.0]
    assert convert([0xFF, 0x7F, 0x00, 0x40, 0x00, 0x00], "Angle") == [179.9945068359375, 90.0, 0.0]
    assert convert(payload_from_raw([0x7FFF, 0x8000, 0xFFFF]), "Acceleration") == [15.99951171875, -16.0, -0.00048828125]
    print("FR3 agrees with spec section 1.4 on all 65536 raw values x 3 scales and 4 worked examples")

    # 5. FR4: Byte-stream parser
    for _ in range(n_streams):
        stream = []
        for _ in range(rng.randrange(1, 8)):
            pkt = make_packet(rng.choice([0x51, 0x52, 0x53, 0x59]), [rng.randrange(256) for _ in range(6)])
            if rng.random() < 0.2:
                pkt[rng.randrange(1, 11)] ^= 1 + rng.randrange(255)
            stream += [rng.randrange(256) for _ in range(rng.randrange(4))] + pkt

        cuts = sorted(rng.sample(range(len(stream) + 1), min(len(stream), rng.randrange(0, 6))))
        chunks = [stream[a:b] for a, b in zip([0] + cuts, cuts + [len(stream)])]
        assert assemble(chunks) == assemble([stream])

    # Worked traces
    assert assemble([ex[:5]]) == []
    assert assemble([ex[:5], ex[5:]]) == [ex]
    inner = [0x55, 0x52, 0x55, 0x00, 0x10, 0x55, 0xF0, 0xFF, 0x12, 0x0A, 0x6C]
    assert assemble([[0x00, 0xAA, 0x13] + inner]) == [inner]
    assert assemble([[0x55, 0x01, 0x02] + ex + ex]) == [ex]
    print(f"FR4 chunk-invariant on {n_streams} random noisy streams; 3 worked traces reproduced")

    # 6. FR5: Stationary detection reference model
    s = ((0.0, 0.0, 1.0), (0.0, 0.0, 0.0))
    assert stationary_states([s] * 3, 3) == [False, False, True]
    assert stationary_states([s, s, ((0.0, 0.0, 1.0), (0.0, 2.0, 0.0))], 3) == [False, False, False]
    assert stationary_states([((0.0, 0.0, 1.04), (0.0, 0.0, 0.0))] * 2, 2) == [False, True]
    assert stationary_states([((0.0, 0.0, 1.06), (0.0, 0.0, 0.0))] * 2, 2) == [False, False]
    assert stationary_states([s, ((0.0, 0.0, 1.0), (5.0, 0.0, 0.0)), s, s], 2) == [False, False, False, True]
    print("FR5 reference model passes 4 fixed checks")

    # 7. Final completion line
    print("Self-test passed.")


if __name__ == "__main__":
    self_test()