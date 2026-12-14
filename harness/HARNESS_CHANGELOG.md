# Harness changelog (study 2: improving local models)

All options are off by default, so the same command run on any later version gives the same
behaviour as on the earlier version. Each condition has its own label and output folder.
Models stay fixed: gpt-oss:20b (Ollama, 16K or 32K context) and Qwen2.5-Coder-14B (16K).

Evidence below is from Branch B, Scenario 2 (33 hidden tests, 6 public tests).
n = 1 marks a single pilot run; n = 5 marks a full condition.

| Version | What was added | Failure mode targeted | Evidence so far | Verdict |
|---|---|---|---|---|
| v4.3 | Baseline loop: generate, build, run public tests (B), feed back errors and failing tests, up to 3 repair rounds | – | Reference behaviour | Baseline |
| v5.0 | `--scaffold skeleton`, `--repair patch` | F1 omitted types, code dropped between rounds | Qwen: no build with either (n = 1); F1 persisted with the skeleton | No effect |
| v5.0 | `--reasoning-effort low/high` | F4 truncation | high: 7 of 8 answers cut off, 0/33 (16K and 32K); low: builds, 0–2/33 (n = 1) | Harmful (high) / no effect (low) |
| v5.0 | `--review self`, `--score-every-round`, `calls.jsonl`, condition labels | unwritten conventions; measurement | Review never ran: reviewer cut off, or code never built (n = 1) | Not testable yet |
| v5.1 | `--scaffold provided-types` (contract types added as existing code) | F1 | Qwen: omitted-type errors disappeared; build errors fell to 2, all F2 (n = 1) | **Fixes F1** |
| v5.1 | Answer without code counts as a failed build (NOCODE) | measurement bug | Earlier, empty or cut-off answers compiled as "builds" | **Correctness fix** |
| v5.2 | `--feedback context` (source lines under each error, "you repeated your code" notice) | F2 misleading error, F5 repetition | gpt-oss 32K: 26, 26, 8, 25, 24 (mean 21.8, median 25) vs base 21.2 / 22; wall time −28%, output tokens −24%. Qwen: did not fix F2 or F5 | Fails the pre-set accuracy rule (min 8 < base median 22); **saves time and tokens** |
| v5.3 | `--samples N` (best of N at round 0) | run-to-run variance | Qwen, n = 3 samples at t = 0.7: all three hit F2, no build (n = 1) | No effect on Qwen |
| v5.3 | `--temperature` in the label | F5 repetition | Qwen provided-types + context + t = 0.7: 2/5 builds, mean 0.8/33; one run returned a byte-identical file in all 4 rounds at t = 0.7 | Small effect (first building Qwen code) |
| v5.3 | Review retry, `--review-effort`, failing-test source in feedback | review cut off | Review step still never triggered in the 32K pilot (code did not build) | Not testable yet |
| setting | Ollama `num_ctx` 16K → 32K (same weights) | F4 truncation | Base ×5: 16K mean 23.6 (27, 28, 20, 18, 25) vs 32K 21.2 (Mann–Whitney p = 0.60); only 1 of 18 calls cut off at 16K. 32K matters only for high reasoning and review | No effect at default reasoning (corrects the pilot claim) |
| v5.4 | `--select best` (grade the round with most public tests passed) | regression across rounds | Kept the earlier code after every failed restart; saved gpt-oss run 5 (last round was a tool call, no code: 14 instead of 0) | Safeguard; no gain on its own |
| v5.4 | `--restart-on-stall` (fresh attempt when a round fails exactly like the previous one) | F3, F5 | Fired mostly after round 2, leaving no repair round; 4/5 Qwen restarts and the gpt-oss restart did not build. gpt-oss context + restart + best: 27, 2, 25, 17, 14 (mean 17.0); Qwen hints + restart + best: mean 1.0 vs 2.2 | **No effect / harmful** with a 3-round budget |
| v5.4 | `--diag-hints` (fixed table of notes for misleading .NET messages) | F2 | F2 in round 0 of 5/5 Qwen runs, gone one round later in 5/5; without hints it persisted all 3 rounds in 3/3. Builds 2/5 → 4/5, mean 0.8 → 2.2 (0, 2, 7, 0, 2) | **Clear effect on F2** |
| v5.4 | `summarize.py` | reporting | One table per model x condition, decision rule against base, re-scored best round | Tool |
| v5.5 | `--attempts N` (new independent attempt only if the previous one failed a public test; graded attempt chosen by build + public tests) | run-to-run spread, F3 | Retrospective estimate from the v5.3/v5.4 runs: context feedback 21.8 → 25.2 (min 24) at 1.2 attempts per run | To test |
| v5.5 | Hint table v2 (`hints2`): CS0070, "missing using" for System types | new Qwen build errors | CS0070 blocked one v5.4 hints run for 3 rounds; the v1 CS0246 note answered a missing `using System.IO` misleadingly | To test |
| v5.5 | Tool-call answers told that no tools exist | gpt-oss answer ending in a tool call | Seen once (gpt-oss 32K, round 3) | Robustness |

## What has worked best so far (five-run evidence, 29 Nov 2026)

1. **Diagnostic hints** for Qwen: F2 fixed one round later in every run; builds 2/5 → 4/5.
2. **Provided contract types** for Qwen: removed F1 (Qwen base: 0/5 builds).
3. **Context feedback** for gpt-oss: same accuracy as base, 28% faster than the 32K base.

No gain: 32K context (at default reasoning), skeleton, patch repair, sampling, high reasoning,
restart-on-stall. For gpt-oss, run-to-run spread (2 to 27 hidden tests in one condition) is larger
than any condition effect (Kruskal–Wallis over four cells p = 0.64).

Retrospective estimate (to confirm in v5.5): public tests predict hidden scores (all-public runs
scored 20–28), so a second independent attempt only when the first fails a public test would give
context feedback a mean of 25.2, minimum 24, at 1.2 attempts per run.

## Note for the paper

`DIAG_HINTS` was written after F2 was observed in pilot runs. Report the full table, state that
it was fixed before the five-run study, and treat its effect as specific to the hinted messages.
