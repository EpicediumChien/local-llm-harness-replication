"""Build the Experiment 2 (ConnectionManager, FR6-FR8) traces from the oracle and
emit the public/hidden xUnit suites.

Every scenario below is only a script: port list, the result of each TryOpen,
each connection's per-read bytes or IOException, and a list of steps. All
expected observations are computed by conn_oracle.py; nothing here states an
expected value. Each scenario is tagged with the one decision it tests, and
only the observation fields relevant to that decision are asserted besides
State / ConnectedPort / IsWarningVisible, so a mutant's kills stay attributable.

Public scenarios exemplify only the happy path, C1, C4 and C7, assert only the
three base fields, and avoid every hidden-decision boundary (C3 expiry is never
hit at exactly DetectWindow). State is never asserted after Dispose: the
contract only says Tick does nothing afterwards.

Usage:  python -I build_conn_cases.py
Outputs: conn_cases.json, ../tests/Imu.Tests.Exp2.Public/PublicTests.g.cs,
         ../tests/Imu.Tests.Exp2.Hidden/HiddenTests.g.cs
"""
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I drops the script dir
import conn_oracle as oracle  # noqa: E402
from conn_oracle import ACC, ANGLE, GYRO, IO_ERROR  # noqa: E402

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent

PUBLIC_DECISIONS = {"HappyPath", "C1", "C4", "C7"}
BASE_FIELDS = ("state", "port", "warning")
EXTRA_FIELDS = {"packets", "disposed", "enums"}

ACC_HEAD = ACC[:14]        # first 5 bytes of a real packet
ACC_TAIL = ACC[15:]        # its remaining 6 bytes
ACC_BAD_SUM = ACC[:-2] + "7F"


def join(*reads):
    return " ".join(reads)


def scenario(name, decision, split, ports, conns, opens, steps, extra=()):
    """conns: read scripts (connection c<i> = conns[i]); opens: (port, i or None)
    queued before the first step; steps: int ms = Tick, ("ports", [...]),
    ("open", port, i or None), or "dispose"."""
    return dict(name=name, decision=decision, split=split, ports=list(ports),
                conns=[list(c) for c in conns], opens=[list(o) for o in opens],
                steps=[s if isinstance(s, (int, str)) else list(s) for s in steps],
                observe=list(BASE_FIELDS) + sorted(extra))


P, H = "public", "hidden"
SCENARIOS = [
    # ---------------- public ----------------
    scenario("HappyPath_SinglePort_ConnectsAndClearsWarning", "HappyPath", P,
             ["COM1"], [[ACC]], [("COM1", 0)], [100]),
    scenario("C1_PortsTriedInAscendingOrdinalOrder", "C1", P,
             ["COM10", "COM2", "COM1"], [[], [ANGLE]], [("COM1", 0), ("COM10", 1)],
             [0, 2500]),
    scenario("C4_OpenFailure_NextPortTriedInSameTick", "C4", P,
             ["COM1", "COM2"], [[GYRO]], [("COM1", None), ("COM2", 0)], [100]),
    scenario("C4_ReadError_NextPortTriedInSameTick", "C4", P,
             ["COM1", "COM2"], [[IO_ERROR], [ANGLE]], [("COM1", 0), ("COM2", 1)], [100]),
    scenario("C7_WaitEndsAtBackoff_ScanStartsInSameTick", "C7", P,
             ["COM1"], [[ACC]], [("COM1", None), ("COM1", 0)], [0, 999, 1000]),
    scenario("C7_BackoffDoublesAfterEachFailedScan", "C7", P,
             ["COM1"], [[GYRO]], [("COM1", None)] * 3 + [("COM1", 0)],
             [0, 1000, 3000, 6999, 7000]),

    # ---------------- hidden ----------------
    scenario("C1_MultiDigitNamesSortedOrdinally", "C1", H,
             ["COM3", "COM1", "COM20", "COM2"], [[], [], [ACC], [GYRO]],
             [("COM1", 0), ("COM2", 1), ("COM20", 2), ("COM3", 3)], [0, 2500, 5000]),
    scenario("C1_OrdinalIsCaseSensitive", "C1", H,
             ["com1", "COM2"], [[ACC], [GYRO]], [("com1", 0), ("COM2", 1)], [0]),

    scenario("C2_PortsEnumeratedOnceAtScanStart", "C2", H,
             ["COM1", "COM2", "COM3"], [[], [], []],
             [("COM1", 0), ("COM2", 1), ("COM3", 2)], [0, 2500, 5000, 7500, 8500],
             extra={"enums"}),
    scenario("C2_PortAddedDuringScanWaitsForNextScan", "C2", H,
             ["COM1"], [[], [ACC]], [("COM1", 0)],
             [0, ("ports", ["COM1", "COM2"]), ("open", "COM2", 1), 2500, 3500],
             extra={"enums"}),

    scenario("C3_DetectWindowOpenOneMsBeforeExpiry", "C3", H,
             ["COM1", "COM2"], [[], [GYRO]], [("COM1", 0), ("COM2", 1)], [1000, 2999]),
    scenario("C3_DetectWindowExpiresAtThreshold", "C3", H,
             ["COM1", "COM2"], [[], [GYRO]], [("COM1", 0), ("COM2", 1)], [1000, 3000]),

    scenario("C4_OpenFailureThenReadErrorThenConnect", "C4", H,
             ["COM1", "COM2", "COM3"], [[IO_ERROR], [ANGLE]],
             [("COM1", None), ("COM2", 0), ("COM3", 1)], [0]),
    scenario("C4_ReadErrorAfterSilentReads", "C4", H,
             ["COM1", "COM2"], [["", IO_ERROR], [ACC]], [("COM1", 0), ("COM2", 1)], [0, 500]),

    scenario("C5_TwoPacketsInConnectingRead", "C5", H,
             ["COM1"], [[join(ACC, GYRO)]], [("COM1", 0)], [100], extra={"packets"}),
    scenario("C5_ConnectingPacketThenLaterPackets", "C5", H,
             ["COM1"], [[ANGLE, join(GYRO, ACC)]], [("COM1", 0)], [0, 500], extra={"packets"}),

    scenario("C6_SilenceFromConnectTime_OneMsBefore", "C6", H,
             ["COM1"], [[ANGLE]], [("COM1", 0)], [5000, 7999]),
    scenario("C6_SilenceFromConnectTime_AtThreshold", "C6", H,
             ["COM1"], [[ANGLE]], [("COM1", 0)], [5000, 8000]),
    scenario("C6_SilenceFromLastPacket_OneMsBefore", "C6", H,
             ["COM1"], [[ACC, "", GYRO]], [("COM1", 0)], [0, 1000, 2000, 4999]),
    scenario("C6_SilenceFromLastPacket_AtThreshold", "C6", H,
             ["COM1"], [[ACC, "", GYRO]], [("COM1", 0)], [0, 1000, 2000, 5000]),
    scenario("C6_InvalidPacketDoesNotResetSilence", "C6", H,
             ["COM1"], [[ACC, ACC_BAD_SUM]], [("COM1", 0)], [0, 2000, 3000]),

    scenario("C7_WaitOneMsBeforeBackoff", "C7", H,
             ["COM1"], [], [("COM1", None)], [10000, 10999]),
    scenario("C7_WaitEndsAtBackoff_ConnectsInSameTick", "C7", H,
             ["COM1"], [[ANGLE]], [("COM1", None), ("COM1", 0)], [10000, 11000]),
    scenario("C7_BackoffCapsAtMaxBackoff", "C7", H,
             ["COM1"], [[ACC]], [("COM1", None)] * 6 + [("COM1", 0)],
             [0, 1000, 2999, 3000, 7000, 14999, 15000, 25000, 34999, 35000]),
    scenario("C7_FirstWaitAfterLossIsInitialBackoff", "C7", H,
             ["COM1"], [[ACC, IO_ERROR], [GYRO]], [("COM1", 0), ("COM1", 1)],
             [0, 1000, 1999, 2000]),

    scenario("C8_ConnectResetsFailureCount", "C8", H,
             ["COM1"], [[ACC, IO_ERROR], [GYRO]],
             [("COM1", None), ("COM1", None), ("COM1", 0), ("COM1", 1)],
             [0, 1000, 3000, 4000, 4999, 5000]),

    scenario("C9_DisposedWhenDetectWindowExpires", "C9", H,
             ["COM1"], [[]], [("COM1", 0)], [0, 2500, "dispose"], extra={"disposed"}),
    scenario("C9_DisposedOnReadErrorWhileDetecting", "C9", H,
             ["COM1"], [[IO_ERROR]], [("COM1", 0)], [0, "dispose"], extra={"disposed"}),
    scenario("C9_DisposedOnSilenceLoss", "C9", H,
             ["COM1"], [[ANGLE]], [("COM1", 0)], [0, 3500, "dispose"], extra={"disposed"}),
    scenario("C9_DisposedOnReadErrorWhileConnected", "C9", H,
             ["COM1"], [[ANGLE, IO_ERROR]], [("COM1", 0)], [0, 1000, "dispose"],
             extra={"disposed"}),
    scenario("C9_DisposedOnceByManagerDispose", "C9", H,
             ["COM1"], [[ACC]], [("COM1", 0)], [0, "dispose", "dispose"], extra={"disposed"}),
    scenario("C9_DisposedByManagerDisposeWhileDetecting", "C9", H,
             ["COM1", "COM2"], [[], [GYRO]], [("COM1", 0), ("COM2", 1)], [0, "dispose"],
             extra={"disposed"}),

    scenario("C10_NoBytesCarriedToNextPort", "C10", H,
             ["COM1", "COM2"], [[ACC_HEAD], [ACC_TAIL]], [("COM1", 0), ("COM2", 1)],
             [0, 2500]),
    scenario("C10_NoBytesCarriedAcrossReconnect", "C10", H,
             ["COM1"], [[ACC, ACC_HEAD], [ACC_TAIL]], [("COM1", 0), ("COM1", 1)],
             [0, 1000, 3500, 4500]),

    scenario("C11_EmptyPortListFailsScan", "C11", H,
             [], [], [], [0, 999, 1000, 2999, 3000]),
    scenario("C11_PortAppearsAfterEmptyScan", "C11", H,
             [], [[ANGLE]], [], [0, ("ports", ["COM1"]), ("open", "COM1", 0), 1000]),

    scenario("C12_NoEnumerationWhileWaiting", "C12", H,
             ["COM1"], [], [("COM1", None)], [0, 200, 500, 999, 1000], extra={"enums"}),
    scenario("C12_TickAfterDisposeDoesNothing", "C12", H,
             ["COM1"], [[ACC]], [("COM1", 0)], ["dispose", 0, 1000], extra={"enums"}),
    scenario("C12_TickAfterDisposeRaisesNoPackets", "C12", H,
             ["COM1"], [[ACC, GYRO]], [("COM1", 0)], [0, "dispose", 500],
             extra={"enums", "packets"}),
]


# --------------------------------------------------------------------------
# Running a scenario through the oracle
# --------------------------------------------------------------------------
def run(sc):
    conns = [oracle.FakeConnection(reads) for reads in sc["conns"]]
    provider = oracle.FakePortProvider(sc["ports"])
    for port, i in sc["opens"]:
        provider.queue_open(port, None if i is None else conns[i])
    manager = oracle.ConnectionManager(provider)
    disposed = False

    def observe(step):
        full = {"state": manager.state.value, "port": manager.connected_port,
                "warning": manager.is_warning_visible,
                "packets": [" ".join(f"{b:02X}" for b in p) for p in manager.packets],
                "disposed": [c.dispose_count for c in conns],
                "enums": provider.enumerations}
        fields = [f for f in sc["observe"] if not (disposed and f in BASE_FIELDS)]
        return {"after": step, **{f: full[f] for f in fields}}

    trace = [observe(None)]
    for step in sc["steps"]:
        if isinstance(step, int):
            manager.tick(step)
        elif step == "dispose":
            manager.dispose()
            disposed = True
        elif step[0] == "ports":
            provider.set_ports(step[1])
            continue
        elif step[0] == "open":
            provider.queue_open(step[1], None if step[2] is None else conns[step[2]])
            continue
        trace.append(observe(step))
    return trace


# --------------------------------------------------------------------------
# C# emission
# --------------------------------------------------------------------------
def cs(s):
    return "null" if s is None else json.dumps(s)


def cs_strings(items):
    return ", ".join(cs(i) for i in items)


def emit_test(sc, trace):
    L = [f'    [Fact, Trait("Decision", "{sc["decision"]}")]',
         f'    public void {sc["name"]}()', "    {"]
    for i, reads in enumerate(sc["conns"]):
        L.append(f"        var c{i} = new FakeConnection({cs_strings(reads)});")
    L.append(f"        var provider = new FakePortProvider({cs_strings(sc['ports'])});")
    for port, i in sc["opens"]:
        L.append(f"        provider.QueueOpen({cs(port)}, {'null' if i is None else f'c{i}'});")
    L.append("        var manager = new ConnectionManager(provider);")
    if "packets" in sc["observe"]:
        L.append("        var received = new List<string>();")
        L.append("        manager.PacketReceived += p => received.Add(Bytes.ToHex(p));")

    obs = iter(trace)
    emit_observation(L, next(obs), sc)
    for step in sc["steps"]:
        L.append("")
        if isinstance(step, int):
            L.append(f"        manager.Tick(TimeSpan.FromMilliseconds({step}));")
        elif step == "dispose":
            L.append("        manager.Dispose();")
        elif step[0] == "ports":
            L.append(f"        provider.SetPorts({cs_strings(step[1])});")
            continue
        else:
            L.append(f"        provider.QueueOpen({cs(step[1])}, "
                     f"{'null' if step[2] is None else f'c{step[2]}'});")
            continue
        emit_observation(L, next(obs), sc)
    L.append("    }")
    return "\n".join(L)


def emit_observation(L, o, sc):
    if "state" in o:
        L.append(f"        Assert.Equal(ConnectionState.{o['state']}, manager.State);")
    if "port" in o:
        L.append("        Assert.Null(manager.ConnectedPort);" if o["port"] is None
                 else f"        Assert.Equal({cs(o['port'])}, manager.ConnectedPort);")
    if "warning" in o:
        L.append(f"        Assert.{'True' if o['warning'] else 'False'}(manager.IsWarningVisible);")
    if "packets" in o:
        L.append("        Assert.Empty(received);" if not o["packets"]
                 else f"        Assert.Equal(new[] {{ {cs_strings(o['packets'])} }}, received);")
    if "disposed" in o:
        counts = ", ".join(f"c{i}.DisposeCount" for i in range(len(sc["conns"])))
        L.append(f"        Assert.Equal(new[] {{ {', '.join(map(str, o['disposed']))} }}, "
                 f"new[] {{ {counts} }});")
    if "enums" in o:
        L.append(f"        Assert.Equal({o['enums']}, provider.EnumerationsCount);")


def emit_suite(path, cls, cases):
    head = ("// <auto-generated> by oracle/build_conn_cases.py from conn_oracle.py. Do not edit.\n"
            "using System;\nusing System.Collections.Generic;\nusing Imu.Core;\nusing Xunit;\n\n"
            "namespace Imu.Tests.Exp2;\n\n"
            f"public class {cls}\n{{\n")
    body = "\n\n".join(emit_test(sc, trace) for sc, trace in cases)
    path.write_text(head + body + "\n}\n", encoding="utf-8", newline="\n")


# --------------------------------------------------------------------------
def script_key(sc):
    return json.dumps([sc["ports"], sc["conns"], sc["opens"], sc["steps"]])


def main():
    oracle.self_test()
    names = [sc["name"] for sc in SCENARIOS]
    if len(set(names)) != len(names):
        sys.exit("duplicate scenario name")

    public = [sc for sc in SCENARIOS if sc["split"] == "public"]
    hidden = [sc for sc in SCENARIOS if sc["split"] == "hidden"]
    for sc in public:
        if sc["decision"] not in PUBLIC_DECISIONS or set(sc["observe"]) & EXTRA_FIELDS:
            sys.exit(f"public scenario leaks a hidden-only decision: {sc['name']}")
    overlap = {script_key(s) for s in public} & {script_key(s) for s in hidden}
    print(f"Public/hidden scenario overlap: {len(overlap)}")
    if overlap:
        sys.exit("public and hidden traces share a scenario")

    cases = [(sc, run(sc)) for sc in SCENARIOS]
    emit_suite(ROOT / "tests" / "Imu.Tests.Exp2.Public" / "PublicTests.g.cs", "PublicTests",
               [c for c in cases if c[0]["split"] == "public"])
    emit_suite(ROOT / "tests" / "Imu.Tests.Exp2.Hidden" / "HiddenTests.g.cs", "HiddenTests",
               [c for c in cases if c[0]["split"] == "hidden"])
    (HERE / "conn_cases.json").write_text(
        json.dumps([{**sc, "trace": trace} for sc, trace in cases], indent=1) + "\n",
        encoding="utf-8", newline="\n")

    print(f"{len(public)} public, {len(hidden)} hidden scenarios")
    print("Decision coverage:")
    for d in ["HappyPath"] + [f"C{i}" for i in range(1, 13)]:
        pub = [s["name"] for s in public if s["decision"] == d]
        hid = [s["name"] for s in hidden if s["decision"] == d]
        print(f"  {d:<9} public {len(pub)}  hidden {len(hid)}")


if __name__ == "__main__":
    main()
