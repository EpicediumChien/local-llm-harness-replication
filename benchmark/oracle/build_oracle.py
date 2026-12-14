"""Build the FR1-FR5 test cases from the oracle and emit the hidden/public xUnit suites.

All expected values come from imu_oracle.py, a self-contained re-implementation
of the Tkinter prototype IMU_Data_UI_YAHBOOM.py for FR1-FR4 plus the spec's FR5
reference model (the prototype has no FR5). Its equivalence to the real
prototype is checked separately by verify_oracle_vs_prototype.py. Every FR5 case is kept away from
the threshold boundaries so that `<` vs `<=` choices cannot change the
expected result.

Usage:  python -I build_oracle.py [path-to-recorded-Data-folder]
Outputs: oracle_cases.json, ../tests/Imu.Tests.Hidden/HiddenTests.g.cs,
         ../tests/Imu.Tests.Public/PublicTests.g.cs
"""
import csv
import json
import math
import random
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I drops the script dir
import imu_oracle as oracle  # noqa: E402
from imu_oracle import SCALES, TYPE_CODES, payload_from_raw, to_raw, make_packet  # noqa: E402

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
PROTOTYPE_SHA256 = oracle.PROTOTYPE_SHA256
DEFAULT_DATA = Path.home() / "OneDrive" / "文件" / "MBA" / "專題論文" / "Data"

SEED = 20261017
FR5_WINDOW = 10            # 0.5 s at the ~20 Hz rate of the recorded logs
FR5_GYRO_MARGIN = 0.05     # deg/s: min distance of any |g| from the gyro threshold
FR5_ACC_MARGIN = 0.002     # g: min distance of any |a| from the tolerance band edges

prototype_convert = oracle.convert
fr5_reference = oracle.stationary_states


def prototype_checksum_ok(packet):
    return oracle.is_valid_checksum(packet), "prototype"


# --------------------------------------------------------------------------
# Recorded-data grounding
# --------------------------------------------------------------------------
SENSOR_COLS = ("accX", "accY", "accZ", "gyroX", "gyroY", "gyroZ", "roll", "pitch", "yaw")


def _is_float(s):
    try:
        float(s)
        return True
    except (TypeError, ValueError):
        return False


def load_logs(data_root):
    """Return {activity: [rows]} from a deterministic selection of real logs."""
    wanted = {"Static Sit": [], "Static Stand": [], "Slow Walk": [], "Run": []}
    for subject in sorted(p for p in data_root.iterdir() if p.is_dir()):
        for activity in wanted:
            folder = subject / activity
            if folder.is_dir():
                for f in sorted(folder.glob("*.csv"))[:1]:
                    with open(f, newline="", encoding="utf-8") as fh:
                        # Two header styles exist (accX… and AccX…); normalise to lower-camel.
                        reader = csv.reader(fh)
                        header = [h[:1].lower() + h[1:] for h in next(reader)]
                        rows = []
                        for r in reader:
                            # The DateTime-style logger writes UnixTimestamp twice.
                            if len(r) == len(header) + 1 and header[:2] == ["dateTime", "unixTimestamp"]:
                                r = r[:2] + r[3:]
                            rows.append(dict(zip(header, r)))
                        rows = [r for r in rows if all(_is_float(r.get(c)) for c in SENSOR_COLS)]
                        wanted[activity].append((f"{subject.name}/{activity}/{f.name}", rows))
    return wanted


def grounding_report(logs):
    """Check that logged values are exactly representable on the protocol,
    i.e. that the logs were produced by the same §1.4 conversion."""
    checked = matched = 0
    for runs in logs.values():
        for _, rows in runs:
            for row in rows[:200]:
                for t, cols in (("Acceleration", ("accX", "accY", "accZ")),
                                ("Gyroscope", ("gyroX", "gyroY", "gyroZ")),
                                ("Angle", ("roll", "pitch", "yaw"))):
                    vals = [float(row[c]) for c in cols]
                    conv = prototype_convert(payload_from_raw([to_raw(v, SCALES[t]) for v in vals]), t)
                    checked += 1
                    matched += all(abs(a - b) < 1e-4 for a, b in zip(conv, vals))
    return checked, matched


def quantized_sample(row):
    """A logged row re-encoded to packets and decoded by the prototype."""
    out = {}
    for t, cols in (("Acceleration", ("accX", "accY", "accZ")),
                    ("Gyroscope", ("gyroX", "gyroY", "gyroZ")),
                    ("Angle", ("roll", "pitch", "yaw"))):
        payload = payload_from_raw([to_raw(float(row[c]), SCALES[t]) for c in cols])
        out[t] = (payload, prototype_convert(payload, t))
    return out


# --------------------------------------------------------------------------
# FR5 reference (contract), plus boundary-margin guard
# --------------------------------------------------------------------------
def fr5_margin_ok(samples, gthr=2.0, gref=1.0, tol=0.05):
    for acc, gyro in samples:
        if any(abs(abs(c) - gthr) < FR5_GYRO_MARGIN for c in gyro):
            return False
        mag = math.sqrt(sum(c * c for c in acc))
        if abs(abs(mag - gref) - tol) < FR5_ACC_MARGIN:
            return False
    return True


# --------------------------------------------------------------------------
# Case generation
# --------------------------------------------------------------------------
def build_cases(logs):
    rng = random.Random(SEED)
    cases = []

    def add(fr, ac, split, name, **kw):
        cases.append({"id": f"{fr}_{len([c for c in cases if c['fr'] == fr]) + 1:03d}",
                      "fr": fr, "ac": ac, "split": split, "name": name, **kw})

    # Real packets drawn from recorded logs (one per type per activity file).
    real_packets = []
    for activity, runs in logs.items():
        for src, rows in runs[:3]:
            row = rows[rng.randrange(len(rows))]
            q = quantized_sample(row)
            for t in SCALES:
                real_packets.append((f"{src}", t, make_packet(TYPE_CODES[t], q[t][0]), q[t][1]))
    rng.shuffle(real_packets)
    prototype_example = [0x55, 0x51, 0x31, 0xFF, 0x53, 0x02, 0xCD, 0x07, 0x12, 0x0A, 0x1B]

    # ---------------- FR1 ----------------
    def fr1(ac, split, name, pkt, source=None):
        ok, how = prototype_checksum_ok(pkt)
        add("FR1", ac, split, name, packet=pkt, expected=ok, source=f"{how}+{source}" if source else how)

    fr1("AC1-1", "public", f"Valid{real_packets[0][1]}Packet", real_packets[0][2], "log:" + real_packets[0][0])
    fr1("AC1-1", "hidden", "PrototypeDocumentedExampleFrame", prototype_example)
    for src, t, pkt, _ in real_packets[1:9]:
        fr1("AC1-1", "hidden", f"Valid{t}PacketFromRecordedLog", pkt, "log:" + src)
    big = make_packet(0x53, [0xFF] * 6, [0xFF, 0xFF])  # sum overflows 8 bits several times
    fr1("AC1-1", "hidden", "ValidPacketWhoseSumOverflowsByte", big)

    pkt = list(real_packets[1][2]); pkt[10] = (pkt[10] + 1) & 0xFF
    fr1("AC1-2", "public", "ChecksumIncrementedIsInvalid", pkt)
    for i, (src, t, p, _) in enumerate(real_packets[9:14]):
        bad = list(p)
        if i % 2 == 0:
            bad[10] ^= 1 << rng.randrange(8)            # flip one checksum bit
            fr1("AC1-2", "hidden", "ChecksumBitFlippedIsInvalid", bad, "log:" + src)
        else:
            j = rng.randrange(2, 10)
            bad[j] = (bad[j] + rng.randrange(1, 256)) & 0xFF  # corrupt a body byte
            fr1("AC1-2", "hidden", "BodyByteCorruptedIsInvalid", bad, "log:" + src)
    swapped = list(real_packets[14][2]); swapped[10] = (swapped[10] + 0x80) & 0xFF
    fr1("AC1-2", "hidden", "ChecksumOffBy128IsInvalid", swapped)

    fr1("AC1-3", "public", "AllFFIsInvalid", [0xFF] * 11)
    fr1("AC1-3", "hidden", "RepeatedBytesIsValidByFormula", [0x02] * 10 + [0x14])
    fr1("AC1-3", "hidden", "AllFFExceptChecksumF6IsValid", [0xFF] * 10 + [0xF6])
    fr1("AC1-3", "hidden", "AllZeroExceptChecksumIsInvalid", [0x00] * 10 + [0x01])

    # ---------------- FR2 ----------------
    public_codes = {0x51: "AC2-1", 0x9A: "AC2-2"}
    for code in range(256):
        ac = "AC2-1" if code in TYPE_CODES.values() else "AC2-2"
        add("FR2", ac, "public" if code in public_codes else "hidden",
            f"Classify_0x{code:02X}", code=code, expected=oracle.classify(code), source="prototype")

    # ---------------- FR3 ----------------
    def fr3(ac, split, name, t, raws=None, payload=None, source="prototype"):
        payload = payload if payload is not None else payload_from_raw(raws)
        add("FR3", ac, split, name, type=t, payload=payload,
            expected=prototype_convert(payload, t), source=source)

    fr3("AC3-1", "public", "AccelerationKnownBytes", "Acceleration", payload=[0x31, 0xFF, 0x53, 0x02, 0xCD, 0x07])
    for src, t, pkt, _ in real_packets[:12]:
        fr3("AC3-1", "hidden", f"{t}FromRecordedLog", t, payload=pkt[2:8], source="prototype+log:" + src)
    fr3("AC3-2", "public", "GyroscopeUsesScale2000", "Gyroscope", raws=[1000, 0, 0])
    for t in SCALES:
        if t != "Gyroscope":
            fr3("AC3-2", "hidden", f"{t}ScaleFactor", t, raws=[16384, 8192, 1])
        fr3("AC3-2", "hidden", f"{t}MixedSignsPerAxis", t,
            raws=[rng.randrange(1, 32768), 65536 - rng.randrange(1, 32768), rng.randrange(1, 32768)])
    fr3("AC3-3", "public", "AngleAllZero", "Angle", raws=[0, 0, 0])
    for t in SCALES:
        fr3("AC3-3", "hidden", f"{t}MaxPositive_0x7FFF", t, raws=[0x7FFF, 0x7FFF, 0x7FFF])
        fr3("AC3-3", "hidden", f"{t}MaxNegative_0x8000_WrapsToMinusScale", t, raws=[0x8000, 0x8000, 0x8000])
        fr3("AC3-3", "hidden", f"{t}MinusOneLsb_0xFFFF", t, raws=[0xFFFF, 0xFFFF, 0xFFFF])
        fr3("AC3-3", "hidden", f"{t}BoundaryMixPerAxis", t, raws=[0x0000, 0x8000, 0x7FFF])
        if t != "Angle":
            fr3("AC3-3", "hidden", f"{t}AllZero", t, raws=[0, 0, 0])
    fr3("AC3-3", "hidden", "AccelerationLowByteOnlyIsUnsigned", "Acceleration", payload=[0xFF, 0x00, 0x80, 0x00, 0x01, 0x00])

    # ---------------- FR4 ----------------
    pk = [p for _, _, p, _ in real_packets]
    # Real packets contain 0x55 inside the body (a trap for naive splitters).
    inner55 = next((p for p in pk if 0x55 in p[1:]), None)
    if inner55 is None:
        inner55 = make_packet(0x52, [0x55, 0x00, 0x10, 0x55, 0xF0, 0xFF])

    def noise(n):
        return [b for b in (rng.randrange(256) for _ in range(n * 3)) if b != 0x55][:n]

    def fr4(ac, split, name, chunks):
        accepted = oracle.assemble(chunks)
        add("FR4", ac, split, name, chunks=chunks, expected=accepted, source="prototype")

    fr4("AC4-1", "public", "SingleCompletePacket", [pk[0]])
    fr4("AC4-1", "hidden", "SingleCompleteGyroPacket", [next(p for p in pk if p[1] == 0x52)])
    fr4("AC4-1", "hidden", "PacketContaining0x55InPayload", [inner55])
    fr4("AC4-1", "hidden", "InvalidChecksumRaisesNothing", [pk[1][:10] + [(pk[1][10] + 1) & 0xFF]])
    fr4("AC4-1", "hidden", "EmptyInputRaisesNothing", [[]])
    fr4("AC4-1", "hidden", "NoiseOnlyRaisesNothing", [noise(40)])
    fr4("AC4-1", "hidden", "PacketAfterLeadingNoise", [noise(7) + pk[2]])

    fr4("AC4-2", "public", "ThreeConsecutivePackets", [pk[0] + pk[1] + pk[2]])
    fr4("AC4-2", "hidden", "AccGyroAngleBurstInOrder",
        [[b for t in (0x51, 0x52, 0x53) for b in next(p for p in pk[3:] if p[1] == t)]])
    fr4("AC4-2", "hidden", "PacketsSeparatedByNoise", [noise(3) + pk[3] + noise(5) + pk[4] + noise(2) + pk[5] + noise(4)])
    fr4("AC4-2", "hidden", "InvalidPacketBetweenValidOnes",
        [pk[6] + pk[7][:10] + [(pk[7][10] ^ 0x5A)] + pk[8]])
    fr4("AC4-2", "hidden", "TwentyPacketsWithInner0x55", [[b for p in (pk[:19] + [inner55]) for b in p]])
    fr4("AC4-2", "hidden", "UnknownTypeValidChecksumStillRaised",
        [make_packet(0x59, [1, 2, 3, 4, 5, 6]) + pk[9]])

    fr4("AC4-3", "public", "PacketSplitInTwoChunks", [pk[10][:4], pk[10][4:]])
    for cut in range(1, 11):
        if cut != 4:
            fr4("AC4-3", "hidden", f"PacketSplitAfterByte{cut}", [pk[11][:cut], pk[11][cut:]])
    fr4("AC4-3", "hidden", "PacketFedOneByteAtATime", [[b] for b in pk[12]])
    fr4("AC4-3", "hidden", "PacketSplitWithEmptyChunkBetween", [pk[13][:6], [], pk[13][6:]])
    stream = [b for p in pk[:6] for b in p] + noise(5)
    cuts = sorted(rng.sample(range(1, len(stream)), 7))
    fr4("AC4-3", "hidden", "SixPacketsAcrossRandomChunkBoundaries",
        [stream[a:b] for a, b in zip([0] + cuts, cuts + [len(stream)])])
    fr4("AC4-3", "hidden", "ChunkEndsRightAfterHeader", [noise(3) + [0x55], pk[14][1:] + pk[15][:2], pk[15][2:]])

    # ---------------- FR5 ----------------
    def jitter(base, amp):
        return [round(b + rng.uniform(-amp, amp), 6) for b in base]

    def still(n, acc=(0.0, 0.0, 1.0)):
        return [(jitter(acc, 0.01), jitter((0, 0, 0), 0.5)) for _ in range(n)]

    def fr5(ac, split, name, samples, window=FR5_WINDOW, params=None, source="contract-reference"):
        params = params or {}
        assert fr5_margin_ok(samples, **params), name
        add("FR5", ac, split, name, window=window, params=params, samples=samples,
            expected=fr5_reference(samples, window, **params), source=source)

    fr5("AC5-1", "public", "FlatAndStillIsStationary", still(10))
    fr5("AC5-1", "hidden", "StillForLongerThanWindow", still(25))
    tilted = []
    for _ in range(10):
        a, b = rng.uniform(0, math.pi), rng.uniform(0, 2 * math.pi)
        tilted.append(([math.sin(a) * math.cos(b), math.sin(a) * math.sin(b), math.cos(a)], jitter((0, 0, 0), 0.5)))
    fr5("AC5-1", "hidden", "TiltedButStillIsStationary", tilted)
    fr5("AC5-1", "hidden", "UpsideDownIsStationary", still(10, (0.0, 0.0, -1.0)))
    fr5("AC5-1", "hidden", "NegativeSmallGyroIsStationary",
        [([0, 0, 1], [-1.9, -1.5, -1.0]) for _ in range(10)])

    s = still(10); s[4] = (s[4][0], [8.0, 0.1, 0.0])
    fr5("AC5-2", "public", "GyroXSpikeIsNotStationary", s)
    for axis in range(3):
        for sign in (1, -1):
            s = still(10); g = [0.1, 0.1, 0.1]; g[axis] = sign * 2.5
            s[rng.randrange(10)] = (s[0][0], g)
            fr5("AC5-2", "hidden", f"GyroAxis{'XYZ'[axis]}{'Pos' if sign > 0 else 'Neg'}AboveThreshold", s)
    s = still(10) + [([0, 0, 1], [40.0, -35.0, 20.0])] + still(10)
    fr5("AC5-2", "hidden", "SpikeSlidesOutOfWindowThenStationaryAgain", s)
    fr5("AC5-2", "hidden", "ConfigurableGyroThreshold",
        [([0, 0, 1], [5.0, 0, 0]) for _ in range(10)], params={"gthr": 10.0})

    fr5("AC5-3", "public", "FreeFallIsNotStationary", [([0.0, 0.0, 0.0], [0.1, 0.1, 0.1])] * 10)
    s = still(10); s[7] = ([0.0, 0.0, 1.2], s[7][1])
    fr5("AC5-3", "hidden", "OneSampleAt1Point2gIsNotStationary", s)
    fr5("AC5-3", "hidden", "SustainedAccelerationIsNotStationary",
        [([0.3, 0.0, 1.1], [0.0, 0.0, 0.0])] * 10)
    fr5("AC5-3", "hidden", "AzIsOneButMagnitudeTooLarge", [([0.5, 0.0, 1.0], [0.0, 0.0, 0.0])] * 10)
    fr5("AC5-3", "hidden", "SlightlyLowMagnitudeOutsideTolerance", [([0.0, 0.0, 0.94], [0.0, 0.0, 0.0])] * 10)
    fr5("AC5-3", "hidden", "ConfigurableTolerance", [([0.0, 0.0, 1.08], [0.0, 0.0, 0.0])] * 10,
        params={"tol": 0.1})
    fr5("AC5-3", "hidden", "ConfigurableGravityReference", [([0.0, 0.0, 9.81], [0.0, 0.0, 0.0])] * 10,
        params={"gref": 9.81, "tol": 0.5})

    fr5("AC5-4", "public", "NotStationaryBeforeWindowFills", still(9))
    fr5("AC5-4", "hidden", "FirstSampleIsNotStationary", still(1))
    fr5("AC5-4", "hidden", "BecomesStationaryExactlyAtWindowSize", still(12), window=12)
    fr5("AC5-4", "hidden", "WindowOfOne", still(3), window=1)

    # Real recorded windows (sliding over a log, re-quantized through the prototype).
    picked = {True: 0, False: 0}
    for activity in ("Static Sit", "Static Stand", "Run", "Slow Walk"):
        for src, rows in logs[activity]:
            samples = []
            for row in rows[:400]:
                q = quantized_sample(row)
                samples.append((q["Acceleration"][1], q["Gyroscope"][1]))
            for start in range(0, len(samples) - FR5_WINDOW, 7):
                w = samples[start:start + FR5_WINDOW]
                if not fr5_margin_ok(w):
                    continue
                want = fr5_reference(w, FR5_WINDOW)[-1]
                if picked[want] < 4 and (want or activity in ("Run", "Slow Walk")):
                    picked[want] += 1
                    fr5("AC5-1" if want else "AC5-2", "hidden",
                        f"RecordedWindow{'Stationary' if want else 'Moving'}{picked[want]}", w,
                        source=f"contract-reference+log:{src}#{start}")
                    break
    return cases


# --------------------------------------------------------------------------
# C# emission
# --------------------------------------------------------------------------
def cs_bytes(bs):
    return "new byte[] { " + ", ".join(f"0x{b:02X}" for b in bs) + " }"


def cs_double(x):
    r = repr(float(x))
    return r if any(c in r for c in ".eE") else r + ".0"


def cs_vec(v):
    return f"new Vector3D({cs_double(v[0])}, {cs_double(v[1])}, {cs_double(v[2])})"


def emit(cases, split, path, class_name):
    sel = [c for c in cases if c["split"] == split]
    L = ["// <auto-generated> by oracle/build_oracle.py — do not edit by hand.",
         f"// Split: {split}. Ground truth: prototype IMU_Data_UI_YAHBOOM.py via oracle/imu_oracle.py (sha256 {PROTOTYPE_SHA256[:16]}…)",
         "// for FR1–FR4; API_Contract.md reference model for FR5.",
         "using System.Collections.Generic;", "using Imu.Core;", "using Xunit;", "",
         "namespace Imu.Tests;", "",
         f"public class {class_name}", "{",
         "    // AC3-1: results must match the Python prototype within 1e-3.",
         "    private const double Tolerance = 1e-3;", ""]

    for c in sel:
        if c["fr"] == "FR2":
            continue
        trait = f'    [Fact, Trait("FR", "{c["fr"]}"), Trait("AC", "{c["ac"]}")]'
        name = f'    public void {c["id"]}_{c["name"]}()'
        if c["fr"] == "FR1":
            assert_ = "True" if c["expected"] else "False"
            L += [trait, name, "    {",
                  f'        Assert.{assert_}(PacketValidator.IsValidChecksum({cs_bytes(c["packet"])}));',
                  "    }", ""]
        elif c["fr"] == "FR3":
            e = c["expected"]
            L += [trait, name, "    {",
                  f'        var v = SensorConverter.Convert({cs_bytes(c["payload"])}, PacketType.{c["type"]});',
                  f"        Assert.Equal({cs_double(e[0])}, v.X, Tolerance);",
                  f"        Assert.Equal({cs_double(e[1])}, v.Y, Tolerance);",
                  f"        Assert.Equal({cs_double(e[2])}, v.Z, Tolerance);",
                  "    }", ""]
        elif c["fr"] == "FR4":
            L += [trait, name, "    {",
                  "        var assembler = new PacketAssembler();",
                  "        var received = new List<byte[]>();",
                  "        assembler.PacketReceived += p => received.Add(p);"]
            L += [f"        assembler.Feed({cs_bytes(ch)});" for ch in c["chunks"]]
            L += [f'        Assert.Equal({len(c["expected"])}, received.Count);']
            L += [f"        Assert.Equal({cs_bytes(p)}, received[{i}]);" for i, p in enumerate(c["expected"])]
            L += ["    }", ""]
        elif c["fr"] == "FR5":
            p = c["params"]
            args = [str(c["window"])]
            for key, cs in (("gthr", "gyroThreshold"), ("gref", "gravityReference"), ("tol", "accelTolerance")):
                if key in p:
                    args.append(f"{cs}: {cs_double(p[key])}")
            L += [trait, name, "    {",
                  f'        var detector = new StationaryDetector({", ".join(args)});']
            for (acc, gyro), want in zip(c["samples"], c["expected"]):
                L += [f"        detector.AddSample({cs_vec(acc)}, {cs_vec(gyro)});",
                      f"        Assert.{'True' if want else 'False'}(detector.IsStationary);"]
            L += ["    }", ""]

    fr2 = [c for c in sel if c["fr"] == "FR2"]
    for ac in ("AC2-1", "AC2-2"):
        rows = [c for c in fr2 if c["ac"] == ac]
        if not rows:
            continue
        L += [f'    [Theory, Trait("FR", "FR2"), Trait("AC", "{ac}")]']
        L += [f'    [InlineData((byte)0x{c["code"]:02X}, PacketType.{c["expected"]})]' for c in rows]
        L += [f'    public void FR2_{ac.replace("-", "_")}_ClassifiesTypeCode(byte code, PacketType expected)',
              "    {", "        Assert.Equal(expected, PacketClassifier.Classify(code));", "    }", ""]

    L[-1:] = ["}", ""]
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text("\n".join(L), encoding="utf-8")
    return len(sel)


def canonical_input(c):
    return json.dumps({k: c[k] for k in ("fr", "packet", "code", "payload", "type", "chunks",
                                          "samples", "window", "params") if k in c}, sort_keys=True)


def main():
    digest = oracle.PROTOTYPE_SHA256  # identifies the prototype version reproduced
    data_root = Path(sys.argv[1]) if len(sys.argv) > 1 else DEFAULT_DATA
    logs = load_logs(data_root)
    checked, matched = grounding_report(logs)
    cases = build_cases(logs)

    pub = {canonical_input(c) for c in cases if c["split"] == "public"}
    hid = {canonical_input(c) for c in cases if c["split"] == "hidden"}
    overlap = pub & hid
    if overlap:
        sys.exit(f"Leakage: {len(overlap)} public cases also appear in hidden suite")

    n_hidden = emit(cases, "hidden", ROOT / "tests" / "Imu.Tests.Hidden" / "HiddenTests.g.cs", "HiddenTests")
    n_public = emit(cases, "public", ROOT / "tests" / "Imu.Tests.Public" / "PublicTests.g.cs", "PublicTests")

    summary = {}
    for c in cases:
        key = f'{c["fr"]} {c["ac"]}'
        summary.setdefault(key, {"public": 0, "hidden": 0})[c["split"]] += 1
    meta = {"prototype_sha256": digest, "seed": SEED, "fr5_window": FR5_WINDOW,
            "log_grounding": {"triples_checked": checked, "exactly_representable": matched},
            "counts": summary, "public_hidden_overlap": 0}
    (HERE / "oracle_cases.json").write_text(json.dumps({"meta": meta, "cases": cases}, indent=1), encoding="utf-8")

    print(f"Log grounding: {matched}/{checked} logged sensor triples are exact protocol values")
    print(f"Cases: {n_hidden} hidden, {n_public} public, overlap 0")
    for k in sorted(summary):
        print(f"  {k}: public {summary[k]['public']:>3}  hidden {summary[k]['hidden']:>3}")
    print("Sources:", sorted({c["source"].split(":")[0] for c in cases}))


if __name__ == "__main__":
    main()
