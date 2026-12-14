# IMU FR1–FR5 Test Oracle and Grading Suites

These are the grading artifacts for the experiment comparing test-first and direct generation (Proposal §4.1, §4.3). Steps 1–3 of the plan are done: the oracle, the hidden suite, and the public suite.

## Layout

| Path | What it is | Shown to models? |
|---|---|---|
| `spec/IMU_Requirements_Specification.md` | Requirements spec FR1–FR10 + NFR1–3, faithful English translation of `IMU需求規格書.md` v1.0 | **Yes, both branches, identically** |
| `spec/API_Contract.md` | **v1.1.** Signatures, build rules and exact behaviour for FR1–FR5, calibrated against every test file (see below) | **Yes, both branches, identically** |
| `spec/harness/Imu.Core.csproj` | Project file the harness wraps around each model's `.cs` files (net10.0, `ImplicitUsings` disabled, no packages) | No (fixed scaffold) |
| `tests/Imu.Tests.Public/PublicTests.g.cs` | 15 generated public tests, 1 per acceptance criterion | **Test-first branch only** |
| `tests/Imu.Tests.Public/*Tests.cs` (5 files) | 23 hand-written public tests, one file per component | **Test-first branch only** |
| `tests/Imu.Tests.Hidden/HiddenTests.g.cs` | 358 generated hidden grading tests | Never |
| `tests/Imu.Tests.Hidden/*Tests.cs` (5 files) | 49 hand-written hidden grading tests, one file per component | Never |
| `oracle/prototype/IMU_Data_UI_YAHBOOM.py` | Unmodified Tkinter prototype (copied from `C:\Git\Python\IMU\demo`, SHA-256 pinned) | Never |
| `oracle/prototype/imu_log_yahboom.csv` | CSV log written by that prototype | Never |
| `oracle/prototype/imu_usb.py` | Earlier console version, used only as a cross-check | Never |
| `spec/imu_oracle_SPEC.md` | Complete spec for regenerating the oracle with another model (prototype explained in detail, full source in Appendix A) | Given to the oracle-writing model only |
| `oracle/imu_oracle.py` | **The Python oracle** (to be regenerated from the spec): a self-contained re-implementation, one function per FR, plus a self-test | Never |
| `oracle/verify_oracle_vs_prototype.py` | Proves the oracle is equivalent to the real prototype | Never |
| `tools/imu_live_check.py` | Live hardware check: FR6 auto-detects the IMU's COM port, then decodes real packets with the oracle (SPEC Appendix B) | Never |
| `oracle/build_oracle.py` | Builds the test cases from the oracle and generates both suites | Never |
| `oracle/oracle_cases.json` | Every case with its input, expected output, split, and source | Never |
| `src/Imu.Core/ImuCore.cs` | C# reference implementation plus mutant switches | Never |
| `run_mutants.ps1`, `mutation_report.csv` | Mutation check | Never |

## How ground truth is established (oracle-grounding)

- **FR1–FR4: an exact re-implementation of the prototype, proven equivalent.** `oracle/imu_oracle.py` is self-contained: it imports only `math` and `random` and never reads the prototype. It reproduces the parsing behaviour of `IMU_Data_UI_YAHBOOM.py`:

  | Oracle function | Prototype behaviour reproduced |
  |---|---|
  | `is_valid_checksum(packet)` | Checksum test in `GetDataDeal` (no header check) |
  | `classify(code)` | `0x51` / `0x52` / `0x53` dispatch in `GetDataDeal` |
  | `convert(payload, type)` | `get_acc` / `get_gyro` / `get_angle` |
  | `assemble(chunks)` | `update_serial` → `process_byte` → `GetDataDeal` acceptance (no resync) |
  | `stationary_states(samples, window, …)` | none: FR5 reference model (see below) |

- **Equivalence proof** (`python -I oracle\verify_oracle_vs_prototype.py`). This script runs the **real, unmodified prototype** on a headless `IMUGUI` (no window, COM6 or CSV file) next to the oracle, and requires identical results on:
  - FR1: 100,004 frames
  - FR2: all 256 type codes
  - FR3: 256,608 payloads, including every raw value × 3 scales, compared bit for bit
  - FR4: 20,000 randomly chunked streams containing stray `0x55` bytes, corruption and truncation, also cross-checked against the earlier `imu_usb.py`
  - every value in the prototype's own CSV log

  It also rejects an oracle that imports anything besides `math`/`random` or touches files. Tested on faulty oracles, it rejects one that restarts on every `0x55` and one that imports `importlib`.
- **Oracle self-test** (`python -I oracle\imu_oracle.py`). The oracle's own checks against the spec formulas and the worked examples in the SPEC.
- **Real sensor data.** Many cases are packets rebuilt from your recorded logs (`專題論文/Data`). All **28,800/28,800** logged sensor triples checked decode exactly through the prototype's §1.4 conversion. This shows the logs came from the same protocol, so these cases use real values rather than invented ones.
- **FR5: a reference model.** The prototype has no FR5, so FR5 is graded against a reference implementation of `API_Contract.md`. Every FR5 case keeps at least 0.05 deg/s and 0.002 g away from the thresholds. This means the `<` vs `<=` choice can never change an expected result.
- **Independent cross-check.** The C# reference was written separately from the Python oracle and passes all 373 cases. C# and the prototype therefore agree on every case.
- **Hand-written tests are not oracle-grounded.** The per-component `*Tests.cs` files (23 public + 49 hidden test cases, counted by xUnit) were written by hand. They are not produced by `build_oracle.py` and are not in `oracle_cases.json`. Their vectors are real-hardware packets and synthetic boundary cases. The hidden FR5 sequence comes from `golden_vectors.json`, which is not in this repo. The C# reference passes all of them. They call the `API_Contract.md` API directly, plus small local helpers that adapt `PacketReceived` and `AddSample`/`IsStationary` to list-shaped assertions.
- **Reproducible.** The seed is fixed (`20261017`) and regeneration is byte-identical. The prototype is pinned by SHA-256, and the equivalence script fails if the file changes.

## Leakage controls

1. **Public and hidden suites are disjoint.** No input appears in both. `build_oracle.py` checks this for the generated `.g.cs` suites and refuses to emit them if any case overlaps. The hand-written `*Tests.cs` files are **not** covered by that check and were verified by hand. The one overlap found was the public FR5 worked example: its 20 samples were the first 20 samples of the hidden FR5 sequence. The hidden test now skips those 20 samples (`publicPrefix`), so it uses samples 20–199 only. Re-check by hand whenever a hand-written vector is added.
2. **Grading uses only the hidden suite.** Public-test pass rate can be reported separately as a "visible-spec fit" metric.
3. **The public suite under-determines the spec on purpose.** In the mutation check below, the public suite kills only 6 of 13 mutants. A model that only satisfies the public tests still fails hidden tests, so test-first results cannot be explained by memorising the grading tests.
4. **The API contract is shared by both branches** and contains no test cases. Both branches get the same signatures, so hidden tests compile against either branch's output. Without the contract, direct-generation runs would fail on naming rather than on correctness.

## Mutation check (suite discriminates)

| Mutant (single injected fault) | Hidden fails | Public fails |
|---|---|---|
| Checksum sums all 11 bytes | 44/407 | 9/38 |
| Checksum also requires 0x55 header | 3/407 | 0/38 |
| Classifier maps 0x54 → Angle | 2/407 | 0/38 |
| Angle scale 360 | 24/407 | 0/38 |
| Big-endian byte order | 56/407 | 17/38 |
| Wrap uses `>` instead of `>=` | 6/407 | 0/38 |
| Assembler state reset on each `Feed` | 17/407 | 1/38 |
| Assembler restarts on any 0x55 | 11/407 | 0/38 |
| Event reuses internal buffer | 7/407 | 2/38 |
| Window never slides | 1/407 | 0/38 |
| Reports stationary during warm-up | 21/407 | 4/38 |
| Gyro threshold ignores sign | 3/407 | 0/38 |
| Uses only `az` instead of magnitude | 6/407 | 0/38 |
| **Killed** | **13/13** | **6/13** |

## Contract calibration (v1.1, 2026-10-18)

`spec/API_Contract.md` v1.1 was checked against everything in this folder:

| Check | Result |
|---|---|
| A stub library built **only** from the contract's code block (`spec/harness/Imu.Core.csproj`, every body `throw`) | Both test projects compile, all 12 test files, so the contract's signatures are complete |
| Reference `ImuCore.cs` built with the harness project file | 407/407 hidden tests pass (358 generated + 49 hand-written) |
| Members the tests use | All are in the contract: positional and named `StationaryDetector` arguments, `PacketReceived +=` / `-=`, `Vector3D.X/Y/Z` |
| Behaviour the tests assume | All stated: header not checked; `0x54` → Unknown; no resync; a new array per event; unknown-type frames raised; FR5 `<` for gyro and `≤` for accel; 5-sample window at the device's 10 Hz; conversions compared to 3 decimals |

Changes from v1.0:
- standalone, no longer "appended to" a requirements file that does not exist
- harness project rules (`ImplicitUsings` disabled, so models must write their own `using` lines)
- protocol reference table, including `0x54` and the real 10 Hz rate
- FR5 boundary operators
- FR4 no-resync, copy-per-event and handler-detach rules
- FR3 3-decimal comparison
- FR6–FR10 marked as shared scaffold, not part of `Imu.Core`

## Decisions made in `API_Contract.md` (please review)

1. **FR1 checks the checksum only, not the header.** Under the §1.3 formula, an all-`0x00` packet is valid. AC1-3 did not say which answer is right, so the contract fixes it.
2. **FR4 does not resync once a packet has started.** This is exactly what the prototype does. It matters because real packets contain `0x55` inside their payload. Across all 184,329 packets rebuilt from the logs, 3,059 (1.7%) do, which at 20 Hz × 3 packet types is about one packet per second. An assembler that restarts on every `0x55` would drop real data.
3. **FR4 behaviour that is deliberately not tested:** a stray `0x55` in noise just before a real packet. The prototype loses the real packet, while a backtracking parser would recover it. Neither behaviour is clearly "correct", so no test covers it.
4. **FR5 window from the sample rate.** 0.5 s is 10 samples in the ~20 Hz recorded logs (generated tests) and 5 samples on the live device at ~10 Hz (hand-written tests, contract v1.1). The caller always passes `windowSize`. The window is sliding, every sample must satisfy both conditions, and `IsStationary` is `false` until the window is full (AC5-4).
5. **FR5 accepts any orientation.** The magnitude test means a tilted or upside-down sensor at rest counts as stationary. This is tested.

## Known limitation

AC3-1 sets the tolerance at 1e-3. One acceleration LSB is 16/32768 = 4.9e-4, so a conversion that is off by one LSB on acceleration still passes (gyro and angle LSBs are larger than the tolerance). All the mutants above are still caught. If you want the suite to catch off-by-one-LSB errors, tighten `Tolerance` to 1e-6: the arithmetic is exact in double precision, so the reference passes either way. Note that this changes AC3-1.

## Running

```powershell
python -I oracle\imu_oracle.py                # oracle self-test
python -I oracle\verify_oracle_vs_prototype.py  # oracle == real prototype
python -I oracle\build_oracle.py              # regenerate cases + both suites
dotnet test --artifacts-path $env:TEMP\imuts   # short path avoids Windows MAX_PATH
.\run_mutants.ps1                              # mutation check
```

To grade a model's output, point the tests at its project:
`dotnet test tests\Imu.Tests.Hidden -p:ImuCoreProject=<path>\Imu.Core.csproj`

Data quality note: the `Verify-Male-36-I` logs (the DateTime-header logger) write `UnixTimestamp` twice, so every row has one more field than the header. The oracle realigns these rows. Check for this in your own analysis scripts too.

---

# Experiment 2: ConnectionManager (FR6–FR8)

Experiment 1 saturated (every model passed everything). Experiment 2 tests a time-driven connection state machine whose behaviour turns on twelve decisions (C1–C12) that the requirements text does not settle. The hidden tests assert only those decisions and what the spec states.

## Layout (Experiment 2)

| Path | What it is | Shown to models? |
|---|---|---|
| `spec/exp2/Exp2_Requirements_Specification.md` | FR6–FR8 requirements | **Yes** |
| `spec/exp2/Exp2_API_Contract.md` | Signatures + Clarifications (the decision register C1–C12) | **Yes** (Clarifications removed in condition "U") |
| `spec/exp2/Imu.Core.Provided.cs` | `PacketValidator` + `PacketAssembler` from `ImuCore.cs` with the `MUT_*` switches removed (same behaviour as Exp 1). The harness adds it to the model's project as existing code | **Yes**, as existing code |
| `tests/Imu.Tests.Exp2.Public/` | 6 generated public tests + `Fakes.cs` (no dispose/enumeration counters) | **Test-first branch only** |
| `tests/Imu.Tests.Exp2.Hidden/` | 33 generated hidden grading tests + `Fakes.cs` | Never |
| `oracle/conn_oracle.py` | Python reference model of the register (stdlib only, integer ms) + self-test | Never |
| `oracle/build_conn_cases.py` | Scenario scripts → oracle traces → both suites; leakage and overlap checks | Never |
| `oracle/conn_cases.json` | Every scenario: script, steps, and the oracle's observation after each step | Never |
| `src/Imu.Core/Exp2Reference.cs` | C# reference with `MUT_C*` switches | Never |
| `run_mutants_exp2.ps1`, `mutation_report_exp2.csv` | Mutation check | Never |

## How ground truth is established (Experiment 2)

- **There is no prototype behaviour for FR6–FR8.** The Tkinter prototype has no reconnection or backoff logic, so these suites are **not hardware-grounded**. The oracle is a reference model of the researcher-approved register in `Exp2_API_Contract.md`. Correct means "agrees with the register", not "agrees with a device".
- **What real hardware does exercise:** `tools/imu_live_check.py` runs FR6 detection against the real IMU: it lists ports sorted by name, opens each one, and listens for a valid packet within a 2 s window. This confirms that the detection idea works on the device. Timing boundaries, backoff and loss handling are not checked on hardware.
- **Packets are real.** Every packet in the traces (`ACC`, `GYRO`, `ANGLE`) is a `real_hardware` vector from `golden_vectors.json`. Partial and bad-checksum byte runs are cut from those packets.
- **Expected values come only from the oracle.** `build_conn_cases.py` holds only scripts (ports, each `TryOpen` result, each read's bytes or `IOException`, steps). `conn_oracle.py` computes every asserted observation: `State`, `ConnectedPort`, `IsWarningVisible`, and, where the decision needs them, the packets raised, each connection's dispose count, and the number of enumerations. Times are integer milliseconds, so the `>=` boundaries are exact on both sides.
- **Cross-check, on every trace:** the C# reference `Exp2Reference.cs` was written separately from the Python oracle and passes 6/6 public and 33/33 hidden tests. Each generated test replays one oracle trace, so every trace is checked against both implementations. The suites also pass 39/39 when linked against `Imu.Core.Provided.cs` instead of the Exp 1 `ImuCore.cs`.
- **Deterministic:** no randomness and no wall clock. Regenerating is byte-identical.

## Leakage controls (Experiment 2)

- Public scenarios exemplify only HappyPath, C1, C4 and C7. They assert only the three base fields. They never hit a hidden boundary: detection windows are crossed at 2.5 s, never at exactly 2 s, and public failed scans come from `TryOpen` returning null, not from an empty port list (C11). The generator refuses to emit a public scenario that breaks these rules.
- The public `Fakes.cs` has no `DisposeCount` or `EnumerationsCount`, so it gives no hint about C2, C9 or C12.
- Public and hidden scripts are disjoint. The generator compares full scripts (ports, connections, open queue, steps), not just names, and prints the overlap count (0).

## Decision coverage

| ID | Public tests | Hidden tests |
|---|---|---|
| HappyPath | `HappyPath_SinglePort_ConnectsAndClearsWarning` | – |
| C1 | `C1_PortsTriedInAscendingOrdinalOrder` | `C1_MultiDigitNamesSortedOrdinally`, `C1_OrdinalIsCaseSensitive` |
| C2 | – | `C2_PortsEnumeratedOnceAtScanStart`, `C2_PortAddedDuringScanWaitsForNextScan` |
| C3 | – | `C3_DetectWindowOpenOneMsBeforeExpiry`, `C3_DetectWindowExpiresAtThreshold` |
| C4 | `C4_OpenFailure_NextPortTriedInSameTick`, `C4_ReadError_NextPortTriedInSameTick` | `C4_OpenFailureThenReadErrorThenConnect`, `C4_ReadErrorAfterSilentReads` |
| C5 | – | `C5_TwoPacketsInConnectingRead`, `C5_ConnectingPacketThenLaterPackets` |
| C6 | – | `C6_SilenceFromConnectTime_OneMsBefore`, `C6_SilenceFromConnectTime_AtThreshold`, `C6_SilenceFromLastPacket_OneMsBefore`, `C6_SilenceFromLastPacket_AtThreshold`, `C6_InvalidPacketDoesNotResetSilence` |
| C7 | `C7_WaitEndsAtBackoff_ScanStartsInSameTick`, `C7_BackoffDoublesAfterEachFailedScan` | `C7_WaitOneMsBeforeBackoff`, `C7_WaitEndsAtBackoff_ConnectsInSameTick`, `C7_BackoffCapsAtMaxBackoff`, `C7_FirstWaitAfterLossIsInitialBackoff` |
| C8 | – | `C8_ConnectResetsFailureCount` |
| C9 | – | `C9_DisposedWhenDetectWindowExpires`, `C9_DisposedOnReadErrorWhileDetecting`, `C9_DisposedOnSilenceLoss`, `C9_DisposedOnReadErrorWhileConnected`, `C9_DisposedOnceByManagerDispose`, `C9_DisposedByManagerDisposeWhileDetecting` |
| C10 | – | `C10_NoBytesCarriedToNextPort`, `C10_NoBytesCarriedAcrossReconnect` |
| C11 | – | `C11_EmptyPortListFailsScan`, `C11_PortAppearsAfterEmptyScan` |
| C12 | – | `C12_NoEnumerationWhileWaiting`, `C12_TickAfterDisposeDoesNothing`, `C12_TickAfterDisposeRaisesNoPackets` |

C3, C6 and C7 each have boundary traces at `threshold − 1 ms` and at `threshold`.

## Mutation check (Experiment 2)

| Mutant | Hidden fails | Public fails |
|---|---|---|
| C1 ports tried in descending order | 6/33 | 1/6 |
| C2 port list re-enumerated before each port | 4/33 | 0/6 |
| C3 window expires only at `>` | 1/33 | 0/6 |
| C4 next port deferred to the next Tick | 10/33 | 4/6 |
| C5 connecting packet not raised | 3/33 | 0/6 |
| C6 silence loss only at `>` | 3/33 | 0/6 |
| C7 linear backoff (1, 2, 3, …) | 1/33 | 1/6 |
| C7 wait ends only at `>` | 9/33 | 2/6 |
| C8 failure count not reset on connect | 1/33 | 0/6 |
| C9 abandoned port not disposed | 2/33 | 0/6 |
| C10 one assembler shared across ports | 2/33 | 0/6 |
| C11 empty port list stays Detecting | 2/33 | 0/6 |
| C12 port list probed during the wait | 1/33 | 0/6 |
| C12 Tick still runs after Dispose | 2/33 | 0/6 |
| **Killed** | **14/14** | **4/14 (C1, C4, C7 only)** |

## Behaviour the spec leaves undefined (not in the register; no test depends on it)

1. **Order within one Tick of reading and the timeout checks.** Does a packet read in the same Tick as `now - openedAt == DetectWindow` (or `now - lastValidPacketTime == SilenceTimeout`) still count? The reference reads first and checks afterwards. No trace delivers a packet on a threshold Tick.
2. **`State` / `ConnectedPort` / `IsWarningVisible` after `Dispose`.** The contract only says Tick does nothing. Traces assert only dispose counts, enumerations and packets after `Dispose`.
3. **`TryOpen` throwing** instead of returning null, and **`ReadAvailable` throwing something other than `IOException`.** Not tested.
4. **Duplicate port names** in `GetPortNames`. Not tested.
5. **`Tick` with a decreasing `now`** (forbidden by the contract), and **zero or negative `ConnectionOptions`**. Not tested; every trace uses the defaults.

## Running (Experiment 2)

```powershell
python -I oracle\conn_oracle.py            # oracle self-test
python -I oracle\build_conn_cases.py       # regenerate traces + both suites (prints overlap + coverage)
dotnet test tests\Imu.Tests.Exp2.Hidden --artifacts-path $env:TEMP\imuts
.\run_mutants_exp2.ps1                     # mutation check
```

To grade a model, its project must contain `spec/exp2/Imu.Core.Provided.cs` plus the model's own files:
`dotnet test tests\Imu.Tests.Exp2.Hidden -p:ImuCoreProject=<path>\Imu.Core.csproj`
