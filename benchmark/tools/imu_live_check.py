"""Live IMU connection check: FR6 auto-detection, FR8 status, data reception.

Scans every serial port (no hard-coded COM number), locates the IMU by
listening for a packet that passes the FR1 checksum, then captures live data
and decodes it with the oracle (oracle/imu_oracle.py). It always ends with one
unambiguous STATUS line telling whether the IMU is connected:

  STATUS: CONNECTED on COMx   - the IMU was found and its data decoded
  STATUS: NOT_CONNECTED       - no port delivered a valid IMU packet
  STATUS: PORT_BUSY           - a port could not be opened because another
                                program holds it (e.g. OpenRGB); the IMU may be
                                behind it

Exit codes: 0 connected and acc/gyro/angle all received, 1 connected but data
check failed, 2 not connected, 3 port busy.

Usage:
    python -I tools/imu_live_check.py               # live check, 5 s capture
    python -I tools/imu_live_check.py 10            # live check, 10 s capture
    python -I tools/imu_live_check.py --self-test   # simulated ports, no hardware
"""
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "oracle"))  # -I drops script dirs
import imu_oracle as oracle  # noqa: E402

# =============================================================================
# Constants
# =============================================================================

BAUD = 9600              # spec section 1.1
READ_TIMEOUT = 0.1       # spec section 1.1: <= 100 ms, non-blocking polling
DETECT_WINDOW = 2.0      # FR6: listen up to 2 s per candidate port
DEFAULT_CAPTURE = 5.0    # seconds of live data captured after detection
FR5_SECONDS = 0.5        # FR5: window length in seconds (converted via measured rate)

EXIT_PASS, EXIT_DATA_FAIL, EXIT_NOT_CONNECTED, EXIT_PORT_BUSY = 0, 1, 2, 3
UNITS = {"Acceleration": "g", "Gyroscope": "deg/s", "Angle": "deg"}


# =============================================================================
# Serial access (pyserial is imported lazily so --self-test needs no hardware)
# =============================================================================

def list_ports():
    """FR6: every serial port on the system as (device, description), sorted by device."""
    import serial.tools.list_ports
    return sorted(((p.device, p.description) for p in serial.tools.list_ports.comports()))


def open_port(device):
    """Open one port with the spec section 1.1 settings."""
    import serial
    return serial.Serial(device, BAUD, timeout=READ_TIMEOUT)


def is_busy_error(exc):
    """True if opening failed because another program already holds the port."""
    text = str(exc)
    return isinstance(exc, PermissionError) or "PermissionError" in text or "Access is denied" in text


# =============================================================================
# Detection and capture
# =============================================================================

def probe(device, opener, clock, window=DETECT_WINDOW):
    """FR6: open `device` and listen up to `window` s for one FR1-valid packet.

    Returns a dict: device, status ("found" | "busy" | "error" | "silent"),
    conn (open connection when found, else None), chunks, first_packet,
    elapsed, error.
    """
    result = {"device": device, "status": "silent", "conn": None, "chunks": [],
              "first_packet": None, "elapsed": 0.0, "error": ""}
    try:
        conn = opener(device)
    except Exception as exc:  # pyserial raises SerialException / OSError
        result["status"] = "busy" if is_busy_error(exc) else "error"
        result["error"] = str(exc)
        return result
    start = clock()
    while clock() - start < window:
        chunk = conn.read(conn.in_waiting or 1)
        if chunk:
            result["chunks"].append(bytes(chunk))
            frames = oracle.assemble(result["chunks"])
            if frames:
                result.update(status="found", conn=conn, first_packet=frames[0], elapsed=clock() - start)
                return result
    conn.close()
    result["elapsed"] = clock() - start
    return result


def detect(ports, opener, clock, out, window=DETECT_WINDOW):
    """FR6 + FR8: try ports in order; return (status, found_probe_or_None, all_probes)."""
    out(f"FR6 auto-detect: {len(ports)} serial port(s) found")
    for device, description in ports:
        out(f"  candidate {device}: {description}")
    probes = []
    for device, _ in ports:
        p = probe(device, opener, clock, window)
        probes.append(p)
        if p["status"] == "found":
            out(f"  {device}: valid packet after {p['elapsed']:.2f} s -> "
                f"{' '.join(f'{b:02X}' for b in p['first_packet'])}")
            return "CONNECTED", p, probes
        if p["status"] == "busy":
            out(f"  {device}: busy - access denied (another program has the port open)")
        elif p["status"] == "error":
            out(f"  {device}: cannot open ({p['error']})")
        else:
            out(f"  {device}: no valid packet within {window:.0f} s")
    if any(p["status"] == "busy" for p in probes):
        return "PORT_BUSY", None, probes
    return "NOT_CONNECTED", None, probes


def capture(found, seconds, clock):
    """Read the detected port for `seconds`; return (chunks, elapsed). Closes the port."""
    conn, chunks = found["conn"], list(found["chunks"])
    start = clock()
    while clock() - start < seconds:
        chunk = conn.read(conn.in_waiting or 1)
        if chunk:
            chunks.append(bytes(chunk))
    elapsed = clock() - start
    conn.close()
    return chunks, elapsed


def summarize(chunks, skip, elapsed):
    """Decode captured bytes with the oracle (FR1-FR5) into a report dict."""
    frames = oracle.assemble(chunks)[skip:]
    counts, unknown, latest, samples, acc = {}, {}, {}, [], None
    for f in frames:
        t = oracle.classify(f[1])
        counts[t] = counts.get(t, 0) + 1
        if t == "Unknown":
            unknown[f[1]] = unknown.get(f[1], 0) + 1
            continue
        latest[t] = oracle.convert(f[2:8], t)
        if t == "Acceleration":
            acc = latest[t]
        elif t == "Gyroscope" and acc is not None:
            samples.append((acc, latest[t]))
    elapsed = max(elapsed, 1e-9)
    gyro_rate = counts.get("Gyroscope", 0) / elapsed
    window = max(1, round(FR5_SECONDS * gyro_rate))
    states = oracle.stationary_states(samples, window) if samples else []
    return {"bytes": sum(len(c) for c in chunks), "frames": len(frames), "elapsed": elapsed,
            "counts": counts, "unknown": unknown, "latest": latest, "gyro_rate": gyro_rate,
            "window": window, "states": states,
            "missing": [t for t in oracle.TYPES if counts.get(t, 0) == 0]}


def report(rep, out):
    e = rep["elapsed"]
    out(f"Bytes received: {rep['bytes']}   valid packets: {rep['frames']} ({rep['frames'] / e:.1f}/s)")
    for t in oracle.TYPES:
        n = rep["counts"].get(t, 0)
        out(f"  {t:<12} {n:>5} packets  {n / e:6.1f} Hz")
    for code in sorted(rep["unknown"]):
        n = rep["unknown"][code]
        out(f"  {'Unknown 0x%02X' % code:<12} {n:>5} packets  {n / e:6.1f} Hz")
    if rep["latest"]:
        out("Latest values:")
        for t in oracle.TYPES:
            if t in rep["latest"]:
                x, y, z = rep["latest"][t]
                out(f"  {t:<12} X {x:10.4f}  Y {y:10.4f}  Z {z:10.4f}  {UNITS[t]}")
        if "Acceleration" in rep["latest"]:
            a = rep["latest"]["Acceleration"]
            out(f"  |acc| = {sum(c * c for c in a) ** 0.5:.4f} g")
    if rep["states"]:
        s = rep["states"]
        out(f"FR5 stationary (window {rep['window']} = {FR5_SECONDS} s at {rep['gyro_rate']:.1f} Hz): "
            f"{sum(s)}/{len(s)} samples stationary; now {'STATIONARY' if s[-1] else 'MOVING'}")


def run(seconds, ports, opener, clock, out, window=DETECT_WINDOW):
    """Full check. Returns the exit code; prints exactly one STATUS and one RESULT line."""
    status, found, probes = detect(ports, opener, clock, out, window)
    if status == "PORT_BUSY":
        busy = ", ".join(p["device"] for p in probes if p["status"] == "busy")
        out(f"STATUS: PORT_BUSY - {busy} busy; close the program using it and retry")
        out("RESULT: FAIL - IMU port busy")
        return EXIT_PORT_BUSY
    if status == "NOT_CONNECTED":
        out("STATUS: NOT_CONNECTED - no port delivered a valid IMU packet")
        out("RESULT: FAIL - IMU not connected")
        return EXIT_NOT_CONNECTED
    device = found["device"]
    out(f"STATUS: CONNECTED on {device} ({BAUD} baud)")
    skip = len(oracle.assemble(found["chunks"]))
    out(f"Capturing {seconds:g} s ...")
    chunks, elapsed = capture(found, seconds, clock)
    rep = summarize(chunks, skip, elapsed)
    report(rep, out)
    if rep["missing"]:
        out(f"RESULT: FAIL - IMU connected on {device} but missing packet types: {rep['missing']}")
        return EXIT_DATA_FAIL
    out(f"RESULT: PASS - IMU connected on {device} and streaming acc, gyro and angle data")
    return EXIT_PASS


# =============================================================================
# Self-test with simulated ports (no hardware)
# =============================================================================

class _Clock:
    """Simulated time; every read advances it by READ_TIMEOUT."""
    def __init__(self):
        self.t = 0.0

    def __call__(self):
        return self.t


class _FakePort:
    """Serves scripted chunks, one per read; b"" when the script is exhausted."""
    def __init__(self, clock, script):
        self.clock, self.script, self.closed = clock, list(script), False

    @property
    def in_waiting(self):
        return len(self.script[0]) if self.script else 0

    def read(self, n):
        self.clock.t += READ_TIMEOUT
        return self.script.pop(0) if self.script else b""

    def close(self):
        self.closed = True


def _imu_stream(types=(0x51, 0x52, 0x53, 0x54), cycles=80, chunk=22):
    """A realistic IMU byte stream: still sensor, one packet of each type per cycle."""
    payloads = {0x51: oracle.payload_from_raw([oracle.to_raw(v, 16.0) for v in (0.01, -0.01, 1.0)]),
                0x52: [0] * 6,
                0x53: oracle.payload_from_raw([oracle.to_raw(v, 180.0) for v in (0.3, -0.1, 45.0)]),
                0x54: [0x6D, 0x09, 0x14, 0xE9, 0x16, 0xDB]}
    data = b"".join(bytes(oracle.make_packet(t, payloads[t])) for _ in range(cycles) for t in types)
    return [data[i:i + chunk] for i in range(0, len(data), chunk)]


def self_test():
    print("Live-check self-test (simulated ports, no hardware needed)")
    noise = [bytes([0x00, 0xAA, 0x13, 0x7E] * 5)] * 40
    corrupt = [bytes(oracle.make_packet(0x51, [1, 2, 3, 4, 5, 6])[:10] + [0x00])] * 40
    scenarios = [
        # name, ports {device: script | PermissionError | OSError}, expected status, exit code
        ("no ports", {}, "NOT_CONNECTED", EXIT_NOT_CONNECTED),
        ("silent port", {"COM3": []}, "NOT_CONNECTED", EXIT_NOT_CONNECTED),
        ("noise only", {"COM3": noise}, "NOT_CONNECTED", EXIT_NOT_CONNECTED),
        ("bad checksums only", {"COM3": corrupt}, "NOT_CONNECTED", EXIT_NOT_CONNECTED),
        ("port busy", {"COM6": PermissionError(13, "Access is denied.")}, "PORT_BUSY", EXIT_PORT_BUSY),
        ("port open error", {"COM6": OSError("device not functioning")}, "NOT_CONNECTED", EXIT_NOT_CONNECTED),
        ("IMU on COM6", {"COM6": _imu_stream()}, "CONNECTED", EXIT_PASS),
        ("IMU after silent+busy", {"COM3": [], "COM4": PermissionError(13, "Access is denied."),
                                   "COM6": _imu_stream()}, "CONNECTED", EXIT_PASS),
        ("IMU acc only", {"COM6": _imu_stream(types=(0x51,))}, "CONNECTED", EXIT_DATA_FAIL),
    ]
    for name, spec, want_status, want_code in scenarios:
        clock, lines, opened = _Clock(), [], []

        def opener(device, spec=spec, clock=clock, opened=opened):
            item = spec[device]
            if isinstance(item, Exception):
                raise item
            port = _FakePort(clock, item)
            opened.append(port)
            return port

        code = run(DEFAULT_CAPTURE, sorted((d, "simulated") for d in spec), opener, clock, lines.append)
        status_lines = [ln for ln in lines if ln.startswith("STATUS: ")]
        result_lines = [ln for ln in lines if ln.startswith("RESULT: ")]
        assert len(status_lines) == 1 and len(result_lines) == 1, (name, lines)
        assert status_lines[0].startswith(f"STATUS: {want_status}"), (name, status_lines)
        assert code == want_code, (name, code, lines)
        assert all(p.closed for p in opened), (name, "port left open")
        if want_status == "CONNECTED":
            assert status_lines[0] == "STATUS: CONNECTED on COM6 (9600 baud)", (name, status_lines)
        print(f"  {name:<22} -> {want_status} (exit {code})  OK")
    print("Self-test passed.")


def main():
    if sys.argv[1:] == ["--self-test"]:
        self_test()
        return
    seconds = float(sys.argv[1]) if len(sys.argv) > 1 else DEFAULT_CAPTURE
    try:
        ports = list_ports()
    except ImportError:
        print("pyserial is not installed: pip install pyserial")
        sys.exit(EXIT_NOT_CONNECTED)
    sys.exit(run(seconds, ports, open_port, time.monotonic, print))


if __name__ == "__main__":
    main()
