import json, sys, statistics as st
import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt
rows = [json.loads(l) for l in open(sys.argv[1]) if l.strip()]
rows = [r for r in rows if r["branch"] == "B" and "error" not in r]
cells = [
 ("gpt-oss-20b-16k", "base", "gpt-oss, 16K window: base"),
 ("gpt-oss-20b-16k", "fb-context_att-2", "gpt-oss, 16K window: context feedback + 2 attempts"),
 ("gpt-oss-20b-32k", "base", "gpt-oss, 32K window: base"),
 ("gpt-oss-20b-32k", "fb-context", "gpt-oss, 32K window: context feedback"),
 ("gpt-oss-20b-32k", "fb-context_restart_sel-best", "gpt-oss, 32K window: context feedback + restart + best round"),
 ("gpt-oss-20b-32k", "fb-context_att-2", "gpt-oss, 32K window: context feedback + 2 attempts"),
 ("qwen2.5-coder-14b-16k", "base", "Qwen 14B: base"),
 ("qwen2.5-coder-14b-16k", "scaf-provided-types_fb-context_t-0.7", "Qwen 14B: provided types + context feedback + t=0.7 (T)"),
 ("qwen2.5-coder-14b-16k", "scaf-provided-types_fb-context_t-0.7_hints", "Qwen 14B: T + hints v1"),
 ("qwen2.5-coder-14b-16k", "scaf-provided-types_fb-context_t-0.7_hints_restart_sel-best", "Qwen 14B: T + hints v1 + restart + best round"),
 ("qwen2.5-coder-14b-16k", "scaf-provided-types_fb-context_t-0.7_hints2", "Qwen 14B: T + hints v2"),
 ("qwen2.5-coder-14b-16k", "scaf-provided-types_fb-context_t-0.7_hints2_att-2", "Qwen 14B: T + hints v2 + 2 attempts"),
]
plt.rcParams.update({"font.size": 7, "font.family": "serif"})
fig, ax = plt.subplots(figsize=(7.0, 2.9))
for i, (m, c, lab) in enumerate(cells):
    rs = sorted([r for r in rows if r["model"].endswith(m) and r["condition"] == c], key=lambda r: r["rep"])
    assert len(rs) == 5, (m, c, len(rs))
    y = len(cells) - 1 - i
    col = "#2F6DB5" if "gpt" in m else "#C8641E"
    vals = [r["hidden_passed"] or 0 for r in rs]
    builds = [bool(r["final_build_ok"]) for r in rs]
    offs = {}
    for v, b in zip(vals, builds):
        k = offs.get(v, 0); offs[v] = k + 1
        ax.scatter(v, y + (k - 0) * 0.16 - 0.16 * (vals.count(v) - 1) / 2, s=14, facecolor=col if b else "white",
                   edgecolor=col, linewidth=0.9, zorder=3)
    mu = st.mean(vals)
    ax.plot([mu, mu], [y - 0.38, y + 0.38], color="#222222", lw=1.2, zorder=4)
ax.set_yticks(range(len(cells)))
ax.set_yticklabels([lab for *_, lab in reversed(cells)])
ax.set_xlim(-1, 34); ax.set_xticks([0, 5, 10, 15, 20, 25, 30])
ax.set_xlabel("Hidden tests passed (of 33)")
ax.axhline(5.5, color="#999999", lw=0.6)
ax.grid(axis="x", color="#dddddd", lw=0.5); ax.set_axisbelow(True)
for s in ("top", "right"): ax.spines[s].set_visible(False)
fig.tight_layout(pad=0.3)
fig.savefig("results.pdf"); fig.savefig("results.png", dpi=600)
