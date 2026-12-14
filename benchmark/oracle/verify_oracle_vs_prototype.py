"""Prove that the self-contained oracle (imu_oracle.py) is equivalent to the
real prototype (prototype/IMU_Data_UI_YAHBOOM.py) for FR1-FR4.

imu_oracle.py re-implements the prototype's parsing logic and never touches the
prototype. This script is the bridge: it executes the unmodified prototype on a
headless IMUGUI instance (no window, no COM port, no CSV file) and compares
its behaviour with the oracle's on exhaustive and randomised inputs. It also
cross-checks FR4 against the legacy console version (imu_usb.py) and checks
that every value in the prototype's own CSV log round-trips through the oracle.

Usage:  python -I verify_oracle_vs_prototype.py [n_streams]
Exit code 0 and a final "EQUIVALENT" line means every check passed.
"""
import ast
import contextlib
import csv
import hashlib
import importlib.util
import io
import random
import sys
import tokenize
import types
from pathlib import Path

HERE = Path(__file__).resolve().parent
PROTOTYPE = HERE / "prototype" / "IMU_Data_UI_YAHBOOM.py"
PROTOTYPE_LOG = HERE / "prototype" / "imu_log_yahboom.csv"
LEGACY = HERE / "prototype" / "imu_usb.py"
ORACLE = HERE / "imu_oracle.py"
PROTOTYPE_SHA256 = "dd297aaba7b7b0082d3196142f9df10332949d243049ea6ae711bd131af1ca0d"
TYPES = ("Acceleration", "Gyroscope", "Angle")
SCALES = {"Acceleration": 16.0, "Gyroscope": 2000.0, "Angle": 180.0}
SEED = 20261018


def fail(msg):
    print(f"NOT EQUIVALENT: {msg}")
    sys.exit(1)


def load(path, name):
    try:
        import serial  # noqa: F401  (only referenced inside the bypassed __init__)
    except ImportError:
        sys.modules["serial"] = types.ModuleType("serial")
    spec = importlib.util.spec_from_file_location(name, path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


# --------------------------------------------------------------------------
# Static check: the oracle must be self-contained
# --------------------------------------------------------------------------
def _code_only(src, tree):
    """Source with comments and docstrings removed: describing the prototype in
    prose is fine; only executable code must not reference it."""
    lines = src.splitlines()
    for node in ast.walk(tree):
        if isinstance(node, (ast.Module, ast.FunctionDef, ast.AsyncFunctionDef, ast.ClassDef)):
            body = node.body
            if body and isinstance(body[0], ast.Expr) and isinstance(getattr(body[0], "value", None), ast.Constant) \
                    and isinstance(body[0].value.value, str):
                for i in range(body[0].lineno - 1, body[0].end_lineno):
                    lines[i] = ""
    out = []
    for tok in tokenize.generate_tokens(io.StringIO("\n".join(lines) + "\n").readline):
        if tok.type not in (tokenize.COMMENT, tokenize.NL, tokenize.NEWLINE, tokenize.INDENT, tokenize.DEDENT):
            out.append(tok.string)
    return " ".join(out)


def check_self_contained():
    src = ORACLE.read_text(encoding="utf-8")
    tree = ast.parse(src)
    code = _code_only(src, tree)
    imports = set()
    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            imports |= {a.name.split(".")[0] for a in node.names}
        elif isinstance(node, ast.ImportFrom):
            imports.add((node.module or "").split(".")[0])
    if not imports <= {"math", "random"}:
        fail(f"imu_oracle.py imports {sorted(imports - {'math', 'random'})}; only math and random are allowed")
    for token in ("open (", "importlib", "exec (", "eval (", "__import__", "IMU_Data_UI_YAHBOOM", "imu_usb"):
        if token in code:
            fail(f"imu_oracle.py code (outside docstrings/comments) contains forbidden text {token!r}")
    print(f"Self-contained: imports {sorted(imports)} only, no file or prototype access in code")


# --------------------------------------------------------------------------
# Real prototype, driven headless
# --------------------------------------------------------------------------
class FakeSerial:
    is_open = True

    def __init__(self):
        self.pending = b""

    @property
    def in_waiting(self):
        return len(self.pending)

    def read(self, n):
        out, self.pending = self.pending[:n], self.pending[n:]
        return out


class FakeRoot:
    def after(self, ms, fn):  # update_serial reschedules itself; we drive it manually
        pass


class Prototype:
    def __init__(self):
        digest = hashlib.sha256(PROTOTYPE.read_bytes()).hexdigest()
        if digest != PROTOTYPE_SHA256:
            fail(f"prototype file changed (sha256 {digest})")
        self.cls = load(PROTOTYPE, "IMU_Data_UI_YAHBOOM").IMUGUI

    def headless(self):
        gui = self.cls.__new__(self.cls)  # __init__ (Tk window, COM6, CSV file) is bypassed
        gui.root, gui.hf_imu = FakeRoot(), FakeSerial()
        gui.start, gui.data_length = 0, 0
        gui.RxBuff = [0] * self.cls.PACKET_LENGTH  # the class attribute is shared between instances
        gui.acc = gui.gyro = gui.angle = None
        gui.accepted = []
        gui.update_gui_and_log = lambda: gui.accepted.append(list(gui.RxBuff))  # copy: buffer is reused
        return gui

    def checksum_ok(self, packet):
        gui = self.headless()
        with contextlib.redirect_stdout(io.StringIO()):
            gui.GetDataDeal(list(packet))
        return len(gui.accepted) == 1

    def classify(self, code):
        body = [0x55, code, 1, 2, 3, 4, 5, 6, 0, 0]
        gui = self.headless()
        gui.GetDataDeal(body + [sum(body) & 0xFF])
        updated = [t for t, v in zip(TYPES, (gui.acc, gui.gyro, gui.angle)) if v is not None]
        return updated[0] if updated else "Unknown"

    def convert(self, payload, t):
        fn = {"Acceleration": self.cls.get_acc, "Gyroscope": self.cls.get_gyro, "Angle": self.cls.get_angle}[t]
        return list(fn(list(payload)))

    def assemble(self, chunks):
        gui = self.headless()
        with contextlib.redirect_stdout(io.StringIO()):
            for chunk in chunks:
                gui.hf_imu.pending = bytes(chunk)
                gui.update_serial()
        return gui.accepted


def legacy_assemble(data):
    mod = load(LEGACY, "imu_usb_legacy")  # fresh module: its parser state lives in globals
    accepted, original = [], mod.GetDataDeal

    def recorder(buf):
        if buf[10] == mod.CheckSum:
            accepted.append(list(buf))
        with contextlib.redirect_stdout(io.StringIO()):
            original(buf)

    mod.GetDataDeal = recorder
    for b in data:
        mod.DueData(b)
    return accepted


# --------------------------------------------------------------------------
# Random stream generator with every hazard the parser can meet
# --------------------------------------------------------------------------
def random_stream(rng):
    stream = []
    for _ in range(rng.randrange(1, 10)):
        kind = rng.random()
        if kind < 0.15:    # noise that may contain stray 0x55 headers
            stream += [rng.choice([0x55, rng.randrange(256)]) for _ in range(rng.randrange(1, 15))]
            continue
        body = [0x55, rng.choice([0x51, 0x52, 0x53, 0x50, 0x54, 0x59, rng.randrange(256)])]
        body += [rng.choice([0x55, rng.randrange(256)]) for _ in range(8)]
        pkt = body + [sum(body) & 0xFF]
        if kind < 0.35:    # corrupt one byte
            pkt[rng.randrange(1, 11)] ^= 1 + rng.randrange(255)
        if kind > 0.95:    # truncated packet
            pkt = pkt[:rng.randrange(1, 11)]
        stream += pkt
    return stream


def random_chunks(rng, stream):
    cuts = sorted(rng.sample(range(len(stream) + 1), min(len(stream) + 1, rng.randrange(0, 12))))
    return [stream[a:b] for a, b in zip([0] + cuts, cuts + [len(stream)])]


# --------------------------------------------------------------------------
def main():
    n_streams = int(sys.argv[1]) if len(sys.argv) > 1 else 20000
    rng = random.Random(SEED)
    check_self_contained()
    sys.path.insert(0, str(HERE))  # -I drops the script dir
    import imu_oracle as oracle
    proto = Prototype()
    print(f"Prototype sha256 OK: {PROTOTYPE_SHA256[:16]}...; oracle claims {oracle.PROTOTYPE_SHA256[:16]}...")
    if oracle.PROTOTYPE_SHA256 != PROTOTYPE_SHA256:
        fail("oracle.PROTOTYPE_SHA256 names a different prototype version")

    # FR1
    fixed = [[0] * 11, [0xFF] * 11, [0xFF] * 10 + [0xF6], [0] * 10 + [1]]
    frames = fixed + [[rng.randrange(256) for _ in range(11)] for _ in range(100000)]
    for p in frames[len(fixed):][::2]:
        p[10] = sum(p[:10]) & 0xFF
    for p in frames:
        got, want = oracle.is_valid_checksum(p), proto.checksum_ok(p)
        if got != want:
            fail(f"FR1 is_valid_checksum({p}) = {got!r}, prototype {want!r}")
        if not isinstance(got, bool):
            fail(f"FR1 is_valid_checksum returned {type(got).__name__}, expected bool")
    print(f"FR1 identical on {len(frames)} frames (half valid, header not required)")

    # FR2
    for code in range(256):
        if oracle.classify(code) != proto.classify(code):
            fail(f"FR2 classify(0x{code:02X}) = {oracle.classify(code)!r}, prototype {proto.classify(code)!r}")
    print("FR2 identical on all 256 type codes")

    # FR3: every raw value on every axis position, plus random mixed payloads
    n3 = 0
    for t in SCALES:
        for raw in range(65536):
            payload = [raw & 0xFF, raw >> 8] * 3
            got, want = oracle.convert(payload, t), proto.convert(payload, t)
            if got != want or type(got) is not list:
                fail(f"FR3 convert({payload}, {t!r}) = {got!r}, prototype {want!r}")
            n3 += 1
        for _ in range(20000):
            payload = [rng.randrange(256) for _ in range(6)]
            if oracle.convert(payload, t) != proto.convert(payload, t):
                fail(f"FR3 convert({payload}, {t!r}) differs")
            n3 += 1
    print(f"FR3 bit-identical on {n3} payloads (all 65536 raw values x 3 scales + random)")

    # FR4
    for i in range(n_streams):
        stream = random_stream(rng)
        chunks = random_chunks(rng, stream)
        got = oracle.assemble(chunks)
        want = proto.assemble(chunks)
        if got != want:
            fail(f"FR4 assemble({chunks}) = {got}, prototype {want}")
        if i % 10 == 0 and legacy_assemble(stream) != want:
            fail(f"FR4 legacy imu_usb.py disagrees with UI prototype on {stream}")
        if len(got) > 1 and got[0] is got[1]:
            fail("FR4 assemble returned the same list object twice (missing copy)")
    print(f"FR4 identical on {n_streams} random chunked streams (stray 0x55, corruption, truncation)")

    # Prototype's own log: every value is an exact oracle FR3 output
    with open(PROTOTYPE_LOG, newline="") as fh:
        rows = list(csv.DictReader(fh))
    groups = {"Acceleration": ("ax", "ay", "az"), "Gyroscope": ("gx", "gy", "gz"), "Angle": ("roll", "pitch", "yaw")}
    for row in rows:
        for t, cols in groups.items():
            vals = [float(row[c]) for c in cols]
            payload = oracle.payload_from_raw([oracle.to_raw(v, SCALES[t]) for v in vals])
            if oracle.convert(payload, t) != vals:
                fail(f"prototype log row {row} not reproduced for {t}")
    print(f"Prototype log: all {len(rows)} rows x 9 values reproduced exactly")

    print("EQUIVALENT: imu_oracle.py reproduces IMU_Data_UI_YAHBOOM.py on every check.")


if __name__ == "__main__":
    main()
