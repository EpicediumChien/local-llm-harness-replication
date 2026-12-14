#!/usr/bin/env python3
"""Summarise results.jsonl per model x condition x branch (v5.4).

    python summarize.py <RESULTS>\\results.jsonl [--branch B] [--csv out.csv]

Columns: runs, hidden passed per run, mean, median, min, builds, runs with all public tests,
mean wall time (min), mean output tokens, harness versions, and the paper's decision rule
against the base condition of the same model ("helps" = mean > base mean and min >= base median).
'oracle-best' = mean hidden score if the best scored round had been kept (needs
--score-every-round; analysis only, the harness never sees hidden results).
"""
import argparse
import csv
import json
import statistics
from collections import defaultdict


def load(path):
    rows = []
    for line in open(path, encoding="utf-8"):
        if line.strip():
            r = json.loads(line)
            if "error" not in r:
                rows.append(r)
    # a resumed condition may be re-run: keep the last record per key
    last = {}
    for r in rows:
        last[(r["model"], r.get("condition", "base"), r["branch"], r["rep"], r.get("contract_mode"))] = r
    return list(last.values())


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("results")
    ap.add_argument("--branch", default=None)
    ap.add_argument("--csv", default=None)
    a = ap.parse_args()
    groups = defaultdict(list)
    for r in load(a.results):
        if a.branch and r["branch"] != a.branch:
            continue
        groups[(r["model"].split(":", 1)[-1], r.get("condition", "base"), r["branch"])].append(r)
    out = []
    for (model, cond, br), rs in sorted(groups.items()):
        rs.sort(key=lambda r: r["rep"])
        hid = [r["hidden_passed"] or 0 for r in rs]
        oracle = []
        for r in rs:
            sc = [x.get("hidden_passed") or 0 for x in r.get("rounds", []) if "hidden_passed" in x]
            oracle.append(max(sc + [r["hidden_passed"] or 0]))
        out.append({
            "model": model, "condition": cond, "branch": br, "runs": len(rs),
            "hidden": " ".join(map(str, hid)),
            "mean": round(statistics.mean(hid), 1), "median": statistics.median(hid), "min": min(hid),
            "builds": sum(bool(r["final_build_ok"]) for r in rs),
            "all_public": sum(r.get("public_pass_rate") == 1.0 for r in rs),
            "wall_min": round(statistics.mean(r["total_wall_s"] for r in rs) / 60, 1),
            "out_tokens": round(statistics.mean(r.get("output_tokens") or 0 for r in rs)),
            "oracle_best": round(statistics.mean(oracle), 1),
            "attempts": round(statistics.mean(r.get("attempts_used", 1) for r in rs), 1),
            "versions": ",".join(sorted({str(r.get("harness_version")) for r in rs})),
        })
    base = {(o["model"], o["branch"]): o for o in out if o["condition"] == "base"}
    for o in out:
        b = base.get((o["model"], o["branch"]))
        if o["condition"] == "base" or not b:
            o["rule"] = "-"
        else:
            o["rule"] = "helps" if (o["mean"] > b["mean"] and o["min"] >= b["median"]) else "not shown"
    cols = ["model", "condition", "branch", "runs", "hidden", "mean", "median", "min", "builds",
            "all_public", "wall_min", "out_tokens", "attempts", "oracle_best", "versions", "rule"]
    w = {c: max(len(c), *(len(str(o[c])) for o in out)) for c in cols} if out else {}
    print("  ".join(c.ljust(w[c]) for c in cols))
    for o in out:
        print("  ".join(str(o[c]).ljust(w[c]) for c in cols))
    if a.csv:
        with open(a.csv, "w", newline="", encoding="utf-8") as f:
            wr = csv.DictWriter(f, fieldnames=cols)
            wr.writeheader()
            wr.writerows(out)


if __name__ == "__main__":
    main()
