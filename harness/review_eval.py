#!/usr/bin/env python3
"""
Code-review evaluation (second study, RQ2): can a model find which decisions a piece of
generated code violates?

Items to review
  --runs DIR ...     result folders written by run_experiment.py (results.jsonl + run folders).
                     Every Experiment 2 run whose final code built is one item. Ground truth =
                     the decisions (C1..C12) with at least one failing hidden test.
  --mutants DIR      optional: a folder of .cs files plus labels.json {"file.cs": ["C3"], ...}
                     (e.g. the reference implementation with one switchable fault turned on).
                     A file with an empty list is a correct control item.

Review modes
  checklist  the reviewer gets the decision register (--register) and returns the violated IDs.
             Scored automatically: per-item TP/FP/FN, precision, recall, F1, per-decision recall.
  free       the reviewer gets no register and lists defects in its own words (same prompt as
             run_experiment.py --review). Scored automatically only as "found something" on
             faulty items vs. false alarms on correct items; review_coding.csv is written so the
             findings can be mapped to decisions by hand.

Hidden tests and their names are never shown to the reviewer.

Example
  python review_eval.py --repo <TESTSUITE> --contract-mode signatures ^
      --runs C:\\exp_runs\\exp2_gptoss C:\\exp_runs\\exp2_qwen14b --mode checklist ^
      --reviewers ollama:gpt-oss-20b-16k ollama:qwen2.5-coder-14b-16k ^
      --max-output-tokens 16384 --timeout 3600 --out C:\\exp_runs\\review_eval
  python review_eval.py --self-test
"""
import argparse
import csv
import json
import re
import sys
import tempfile
import types
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import run_experiment as R  # noqa: E402

DEC_RE = re.compile(r"^(C\d+)_")


def decisions_of(hidden_by_test: dict) -> tuple[set, set]:
    """-> (violated, all decisions seen) from a per-test pass map of Experiment 2."""
    seen, bad = set(), set()
    for name, ok in hidden_by_test.items():
        m = DEC_RE.match(name)
        if not m:
            continue
        seen.add(m.group(1))
        if not ok:
            bad.add(m.group(1))
    return bad, seen


def find_run_dir(root: Path, r: dict) -> Path | None:
    base = root / r.get("contract_mode", "full")
    cond = r.get("condition", "base")
    if cond != "base":
        base = base / cond
    d = base / R.safe_name(r["model"]) / r["branch"] / f"rep{r['rep']}"
    return d if d.exists() else None


def final_code(run_dir: Path, r: dict) -> str | None:
    f = run_dir / "final_code.cs"
    if f.exists():
        return f.read_text(encoding="utf-8")
    last = r["rounds"][-1]["round"] if r.get("rounds") else r.get("rounds_used", 1) - 1
    f = run_dir / f"core_r{last}" / "ImuCore.cs"
    return f.read_text(encoding="utf-8") if f.exists() else None


def collect_run_items(roots, contract_mode=None):
    items = []
    for root in roots:
        res = root / "results.jsonl"
        if not res.exists():
            print(f"skip {root}: no results.jsonl", file=sys.stderr)
            continue
        for line in res.read_text(encoding="utf-8").splitlines():
            if not line.strip():
                continue
            r = json.loads(line)
            if "error" in r or r.get("experiment") != 2 or not r.get("final_build_ok"):
                continue
            if contract_mode and r.get("contract_mode") != contract_mode:
                continue
            hb = r.get("hidden_by_test")
            if not isinstance(hb, dict):
                continue
            d = find_run_dir(root, r)
            code = d and final_code(d, r)
            if not code:
                print(f"skip {r['model']} {r['branch']} rep{r['rep']}: code not found", file=sys.stderr)
                continue
            bad, seen = decisions_of(hb)
            items.append({"item": f"{root.name}/{r.get('contract_mode')}/{r.get('condition', 'base')}/"
                                  f"{r['model']}/{r['branch']}/rep{r['rep']}",
                          "source": "run", "code": code, "truth": sorted(bad, key=dec_key),
                          "decisions": sorted(seen, key=dec_key),
                          "generator": r["model"], "branch": r["branch"]})
    return items


def collect_mutants(folder: Path, all_ids):
    labels = json.loads((folder / "labels.json").read_text(encoding="utf-8"))
    items = []
    for name, truth in labels.items():
        f = folder / name
        if not f.exists():
            print(f"skip mutant {name}: file missing", file=sys.stderr)
            continue
        items.append({"item": f"mutant/{name}", "source": "mutant", "code": f.read_text(encoding="utf-8"),
                      "truth": sorted(truth, key=dec_key), "decisions": sorted(all_ids, key=dec_key),
                      "generator": "reference+fault", "branch": "-"})
    return items


def dec_key(d):
    return int(d[1:]) if d[1:].isdigit() else 999


def build_checklist_prompt(spec, contract, code, provided, register: dict):
    p = R.build_review_prompt(spec, contract, code, provided, None)
    p = p.replace("Review the code now and answer with the JSON array only.\n", "")
    lines = "\n".join(f"- {k}: {v}" for k, v in register.items() if not k.startswith("_"))
    return p + (f"### Required behaviours (decisions)\n{lines}\n\n"
                "For each decision, check the code. Answer with the JSON object only.\n")


def parse_checklist(text: str, ids):
    cands = re.findall(r"```(?:json)?\s*\n(.*?)```", text, re.S | re.I) or [text]
    for c in reversed(cands):
        s, e = c.find("{"), c.rfind("}")
        if s == -1 or e <= s:
            continue
        try:
            data = json.loads(c[s:e + 1])
        except json.JSONDecodeError:
            continue
        viol = data.get("violated") if isinstance(data, dict) else None
        if isinstance(viol, list):
            out = []
            for v in viol:
                vid = (v.get("id") if isinstance(v, dict) else v)
                vid = str(vid).strip().upper() if vid is not None else ""
                if vid in ids and vid not in out:
                    out.append(vid)
            return out
    return None


def score(pred, truth, ids):
    p, t = set(pred), set(truth)
    tp, fp, fn = len(p & t), len(p - t), len(t - p)
    tn = len(set(ids) - p - t)
    return {"tp": tp, "fp": fp, "fn": fn, "tn": tn}


def summarize(rows, ids):
    out = []
    by = {}
    for r in rows:
        by.setdefault((r["reviewer"], r["mode"]), []).append(r)
    for (rev, mode), rs in sorted(by.items()):
        ok = [r for r in rs if r["parsed"]]
        rec = {"reviewer": rev, "mode": mode, "items": len(rs), "unparsed": len(rs) - len(ok)}
        if mode == "checklist" and ok:
            tp = sum(r["tp"] for r in ok); fp = sum(r["fp"] for r in ok); fn = sum(r["fn"] for r in ok)
            prec = tp / (tp + fp) if tp + fp else None
            recall = tp / (tp + fn) if tp + fn else None
            f1 = 2 * prec * recall / (prec + recall) if prec and recall else None
            rec.update({"tp": tp, "fp": fp, "fn": fn, "precision": prec, "recall": recall, "f1": f1,
                        "exact_match": sum(1 for r in ok if r["fp"] == 0 and r["fn"] == 0) / len(ok)})
            for d in ids:
                had = [r for r in ok if d in r["truth"]]
                if had:
                    rec[f"recall_{d}"] = sum(1 for r in had if d in r["pred"]) / len(had)
        if mode == "free" and ok:
            faulty = [r for r in ok if r["truth"]]; clean = [r for r in ok if not r["truth"]]
            rec["flagged_faulty"] = (sum(1 for r in faulty if r["n_issues"] > 0) / len(faulty)) if faulty else None
            rec["false_alarm_clean"] = (sum(1 for r in clean if r["n_issues"] > 0) / len(clean)) if clean else None
            rec["mean_issues"] = sum(r["n_issues"] for r in ok) / len(ok)
        rec["mean_wall_s"] = sum(r["wall_s"] for r in rs) / len(rs)
        out.append(rec)
    return out


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo", type=Path)
    ap.add_argument("--runs", type=Path, nargs="*", default=[])
    ap.add_argument("--mutants", type=Path, default=None)
    ap.add_argument("--reviewers", nargs="+")
    ap.add_argument("--mode", choices=("checklist", "free"), nargs="+", default=["checklist"])
    ap.add_argument("--register", type=Path, default=Path(__file__).with_name("decision_register_exp2.json"))
    ap.add_argument("--contract-mode", choices=("full", "signatures"), default="signatures",
                    help="contract shown to the reviewer; also filters run items to this mode")
    ap.add_argument("--all-contract-modes", action="store_true", help="do not filter run items by contract mode")
    ap.add_argument("--reps", type=int, default=1)
    ap.add_argument("--limit", type=int, default=None, help="review at most N items (trial runs)")
    ap.add_argument("--provider", action="append", default=[])
    ap.add_argument("--cmd", action="append", default=[])
    ap.add_argument("--temperature", type=float, default=None)
    ap.add_argument("--max-output-tokens", type=int, default=None)
    ap.add_argument("--reasoning-effort", choices=("low", "medium", "high"), default=None)
    ap.add_argument("--reasoning-via", choices=("system", "body", "both"), default="both")
    ap.add_argument("--timeout", type=int, default=1800)
    ap.add_argument("--sleep", type=float, default=0.0)
    ap.add_argument("--claude-flag", action="append", default=[])
    ap.add_argument("--out", type=Path, default=Path("review_eval"))
    ap.add_argument("--self-test", action="store_true")
    args = ap.parse_args()
    if args.self_test:
        return self_test()
    if not args.repo or not args.reviewers:
        ap.error("--repo and --reviewers are required")
    args.providers = dict(R.PROVIDERS)
    for item in args.provider:
        name, _, rest = item.partition("="); url, _, env = rest.partition(",")
        args.providers[name] = (url, env or None)
    args.cmds = {}
    for item in args.cmd:
        name, _, command = item.partition("="); args.cmds[name] = command

    exp = R.EXPERIMENTS[2]
    spec = R.load_spec(args.repo / exp["spec"], True, exp["title"])
    contract, _ = R.load_contract(args.repo / exp["contract"], args.contract_mode)
    provided = (args.repo / exp["provided"]).read_text(encoding="utf-8")
    register = json.loads(args.register.read_text(encoding="utf-8"))
    ids = [k for k in register if not k.startswith("_")]

    items = collect_run_items(args.runs, None if args.all_contract_modes else args.contract_mode)
    if args.mutants:
        items += collect_mutants(args.mutants, ids)
    if args.limit:
        items = items[:args.limit]
    print(f"{len(items)} items, {len(args.reviewers)} reviewer(s), modes {args.mode}, reps {args.reps}")
    args.out.mkdir(parents=True, exist_ok=True)
    (args.out / "items.json").write_text(json.dumps([{k: v for k, v in it.items() if k != "code"} for it in items],
                                                    indent=1, ensure_ascii=False), encoding="utf-8")
    res_path = args.out / "review_results.jsonl"
    done = set()
    if res_path.exists():
        for line in res_path.read_text(encoding="utf-8").splitlines():
            if line.strip():
                r = json.loads(line)
                if "error" not in r:
                    done.add((r["item"], r["reviewer"], r["mode"], r["rep"]))
    work = args.out / "work"
    work.mkdir(exist_ok=True)
    for rev in args.reviewers:
        for mode in args.mode:
            for rep in range(1, args.reps + 1):
                for it in items:
                    key = (it["item"], rev, mode, rep)
                    if key in done:
                        continue
                    if mode == "checklist":
                        prompt = build_checklist_prompt(spec, contract, it["code"], provided, register)
                        role = "checklist"
                    else:
                        prompt = R.build_review_prompt(spec, contract, it["code"], provided, None)
                        role = "review"
                    tag = R.safe_name(f"{rev}_{mode}_r{rep}_{it['item']}")[:150]
                    try:
                        resp = R.call_model(rev, prompt, args, work, role)
                    except Exception as e:  # noqa: BLE001
                        rec = {"item": it["item"], "reviewer": rev, "mode": mode, "rep": rep, "error": str(e)}
                        print(f"  FAILED {tag}: {e}")
                    else:
                        (work / f"{tag}.txt").write_text(resp["text"] or "", encoding="utf-8")
                        rec = {"item": it["item"], "source": it["source"], "generator": it["generator"],
                               "branch": it["branch"], "reviewer": rev, "mode": mode, "rep": rep,
                               "truth": it["truth"], "wall_s": resp["wall_s"],
                               "output_tokens": resp.get("output_tokens"),
                               "reasoning_chars": resp.get("reasoning_chars"),
                               "finish_reason": resp.get("finish_reason")}
                        if mode == "checklist":
                            pred = parse_checklist(resp["text"] or "", ids)
                            rec["parsed"] = pred is not None
                            rec["pred"] = pred or []
                            rec.update(score(pred or [], it["truth"], ids))
                        else:
                            issues = R.parse_review(resp["text"] or "")
                            rec["parsed"] = issues is not None
                            rec["issues"] = issues or []
                            rec["n_issues"] = len(issues or [])
                        print(f"  {rev} {mode} rep{rep} {it['item']}: truth={it['truth']} "
                              f"pred={rec.get('pred', rec.get('n_issues'))} ({resp['wall_s']:.0f}s)")
                    with res_path.open("a", encoding="utf-8") as f:
                        f.write(json.dumps(rec, ensure_ascii=False) + "\n")
    write_reports(args.out, ids)


def write_reports(out: Path, ids):
    rows = [json.loads(l) for l in (out / "review_results.jsonl").read_text(encoding="utf-8").splitlines()
            if l.strip()]
    rows = [r for r in rows if "error" not in r]
    summ = summarize(rows, ids)
    (out / "summary.json").write_text(json.dumps(summ, indent=1), encoding="utf-8")
    keys = sorted({k for s in summ for k in s}, key=lambda k: (k.startswith("recall_C"), k))
    with (out / "summary.csv").open("w", newline="", encoding="utf-8-sig") as f:
        w = csv.DictWriter(f, fieldnames=keys); w.writeheader(); w.writerows(summ)
    free = [r for r in rows if r["mode"] == "free"]
    if free:
        with (out / "review_coding.csv").open("w", newline="", encoding="utf-8-sig") as f:
            w = csv.writer(f)
            w.writerow(["item", "reviewer", "rep", "truth", "line", "severity", "issue", "fix", "decision (code by hand)"])
            for r in free:
                for d in r["issues"]:
                    w.writerow([r["item"], r["reviewer"], r["rep"], " ".join(r["truth"]), d.get("line"),
                                d.get("severity"), d.get("issue"), d.get("fix"), ""])
    for s in summ:
        print(json.dumps({k: (round(v, 3) if isinstance(v, float) else v) for k, v in s.items()
                          if not k.startswith("recall_C")}))


def self_test():
    bad, seen = decisions_of({"C1_a": True, "C1_b": False, "C3_x": True, "Happy": False, "C12_q": False})
    assert bad == {"C1", "C12"} and seen == {"C1", "C3", "C12"}
    ids = [f"C{i}" for i in range(1, 13)]
    assert parse_checklist('```json\n{"violated": [{"id": "c3", "line": 4}, {"id": "C3"}, {"id": "C99"}, "C7"]}\n```', ids) == ["C3", "C7"]
    assert parse_checklist('{"violated": []}', ids) == [] and parse_checklist("nothing", ids) is None
    s = score(["C1", "C3"], ["C3", "C5"], ids)
    assert s == {"tp": 1, "fp": 1, "fn": 1, "tn": 9}
    rows = [{"reviewer": "m", "mode": "checklist", "parsed": True, "truth": ["C3"], "pred": ["C3"], "wall_s": 2,
             **score(["C3"], ["C3"], ids)},
            {"reviewer": "m", "mode": "checklist", "parsed": True, "truth": ["C3", "C5"], "pred": ["C1"], "wall_s": 4,
             **score(["C1"], ["C3", "C5"], ids)},
            {"reviewer": "m", "mode": "free", "parsed": True, "truth": ["C3"], "n_issues": 2, "wall_s": 1},
            {"reviewer": "m", "mode": "free", "parsed": True, "truth": [], "n_issues": 0, "wall_s": 1}]
    summ = {(x["mode"]): x for x in summarize(rows, ids)}
    c = summ["checklist"]
    assert c["tp"] == 1 and c["fp"] == 1 and c["fn"] == 2 and abs(c["precision"] - 0.5) < 1e-9
    assert abs(c["recall"] - 1 / 3) < 1e-9 and c["exact_match"] == 0.5 and c["recall_C3"] == 0.5 and c["recall_C5"] == 0
    assert summ["free"]["flagged_faulty"] == 1.0 and summ["free"]["false_alarm_clean"] == 0.0
    prm = build_checklist_prompt("SPEC", "CON", "int a;", "PROV", {"_note": "x", "C1": "order"})
    assert "- C1: order" in prm and "_note" not in prm and "   1  int a;" in prm and "JSON array" not in prm
    # run items are found in both folder layouts (base and named condition) and final_code.cs is preferred
    with tempfile.TemporaryDirectory() as td:
        root = Path(td) / "exp2_x"
        recs = [{"experiment": 2, "model": "ollama:m", "branch": "B", "rep": 1, "contract_mode": "signatures",
                 "final_build_ok": True, "hidden_by_test": {"C1_a": False, "C2_a": True}, "rounds": [{"round": 1}]},
                {"experiment": 2, "model": "ollama:m", "branch": "A", "rep": 1, "contract_mode": "signatures",
                 "condition": "scaf-skeleton", "final_build_ok": True, "hidden_by_test": {"C1_a": True},
                 "rounds": [{"round": 0}]},
                {"experiment": 2, "model": "ollama:m", "branch": "A", "rep": 2, "contract_mode": "signatures",
                 "final_build_ok": False, "hidden_by_test": None, "rounds": [{"round": 3}]}]
        d1 = root / "signatures" / "ollama_m" / "B" / "rep1" / "core_r1"; d1.mkdir(parents=True)
        (d1 / "ImuCore.cs").write_text("CODE_B", encoding="utf-8")
        d2 = root / "signatures" / "scaf-skeleton" / "ollama_m" / "A" / "rep1"; d2.mkdir(parents=True)
        (d2 / "final_code.cs").write_text("CODE_A", encoding="utf-8")
        (root / "results.jsonl").write_text("\n".join(json.dumps(r) for r in recs) + "\n", encoding="utf-8")
        its = collect_run_items([root], "signatures")
        assert [(i["code"], i["truth"]) for i in its] == [("CODE_B", ["C1"]), ("CODE_A", [])], its
        mdir = Path(td) / "mut"; mdir.mkdir()
        (mdir / "m1.cs").write_text("M1", encoding="utf-8")
        (mdir / "labels.json").write_text('{"m1.cs": ["C3"], "gone.cs": []}', encoding="utf-8")
        ms = collect_mutants(mdir, ids)
        assert len(ms) == 1 and ms[0]["truth"] == ["C3"] and ms[0]["code"] == "M1"
    # checklist role uses its own system prompt
    ns = types.SimpleNamespace(reasoning_effort=None, reasoning_via="both")
    assert "decisions" in R.system_prompt(ns, "checklist") and R.system_prompt(ns, "gen") == R.SYSTEM_PROMPT
    print("review_eval self-test OK")


if __name__ == "__main__":
    main()
