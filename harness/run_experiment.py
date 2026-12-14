#!/usr/bin/env python3
"""
Experiment harness: Branch A (vibe coding) vs Branch B (test-first).
  --experiment 1 (default): IMU packet parsing, FR1-FR5.
  --experiment 2          : ConnectionManager, FR6-FR8. The harness adds
                            spec/exp2/Imu.Core.Provided.cs (PacketValidator +
                            PacketAssembler) to every generated project and shows
                            it to the model as existing code.

Models (--models), any mix:
  claude-opus-5-5                  Claude Code CLI in print mode (`claude -p`), as before.
  groq:llama-3.3-70b-versatile     any OpenAI-compatible chat endpoint: "<provider>:<model>".
  openrouter:qwen/qwen3-coder:free   (a ':' inside the model id is fine; only the first
  ollama:qwen2.5-coder:14b            ':' after a known provider name is the separator.)
  xai:<grok-model>                 Grok through the xAI API (OpenAI-compatible, pay per token).
  cmd:codex                        any command-line tool: it reads the prompt on stdin and prints
                                   its answer on stdout; define it with  --cmd codex="<command>".
Built-in providers: groq, openrouter, github, mistral, cerebras, xai, ollama (see PROVIDERS).
Add or override one with  --provider name=BASE_URL,ENV_VAR   (ENV_VAR may be empty).
API keys are read from environment variables, never from the command line.

Feedback policy (identical loop for both branches except where noted):
  - Both branches : dotnet build diagnostics of the generated Imu.Core project.
  - Branch B only : failing PUBLIC tests (names + messages), because only B was shown them.
  - Hidden test results are NEVER put in any prompt.

Fairness note: the grading artefacts (oracle, hidden tests) were written by Gemini.
Do not add Gemini as a model under test.

Usage examples
  python run_experiment.py --repo <TESTSUITE> \\
      --spec IMU_Requirements_Specification.md --models claude-opus-5-5 --reps 1 --out runs_pilot
  python run_experiment.py --repo ... --experiment 2 --contract-mode signatures \\
      --models groq:llama-3.3-70b-versatile --reps 5 --sleep 4 --out runs_exp2_groq
  python run_experiment.py ... --dry-run        # print prompts only
  python run_experiment.py --self-test          # offline unit checks

Requires: `dotnet` SDK 10, Python 3.9+; `claude` CLI only for Claude models.

v5.0 additions (second study: improving local models). Every option defaults to the v4.3
behaviour, so old commands and result files still work and resume as before.
  --scaffold provided-types  (v5.1) the contract types without behaviour (interfaces, enums, data-only
                             classes) are added to the project as existing code; the model
                             implements only the classes with behaviour, starting from their skeleton.
  v5.1 also treats an answer without code (empty, or cut off by the output/context limit) as a
  failed build, tells the model so in the next round, and prints a warning when an answer is cut off.
  --feedback context         (v5.2) each compiler error is shown with the offending source lines of the
                             generated file, and the model is told when its answer repeated the
                             previous code unchanged. Default 'plain' = v4.3 feedback.
  --temperature X            now part of the condition label (t-X) when set.
  --samples N                (v5.3) round 0 generates N candidates and keeps the best one: in branch B
                             the one that builds and passes the most PUBLIC tests, in branch A the
                             first one that builds (A never sees tests). Use with --temperature > 0.
  --review-effort low|...    (v5.3) reasoning level for review calls only (default: --reasoning-effort).
  v5.3 also retries a review whose answer is empty or not valid JSON once; if it still fails, the
  round is recorded with review_issues = null and review_failed = true.
  With --feedback context, branch B feedback (v5.3) also shows the source of up to 3 failing
  public tests (the model already has them; this points it at the right ones).
  --scaffold skeleton        give both branches a compilable skeleton built from the contract
                             (all public types and signatures declared; bodies throw); the model
                             fills it in. --skeleton-file PATH overrides the generated skeleton.
  --repair patch             refinement rounds ask for SEARCH/REPLACE edit blocks instead of the
                             whole file; blocks are applied by the harness (fuzzy on whitespace).
  --reasoning-effort low|medium|high
                             for reasoning models (gpt-oss): sent as "Reasoning: <x>" in the system
                             prompt and/or as reasoning_effort in the request (--reasoning-via).
  --review self|<model>      after each round whose code builds, a reviewer model (the same model
                             with "self") reads spec + contract (+ public tests in branch B) and the
                             code and lists defects as JSON; the findings are fed back and the loop
                             continues until the reviewer finds nothing or rounds run out.
  --score-every-round        also run the hidden tests on every round's code and store the result
                             in the record for analysis (never shown to any model).
  v5.4 additions (all off by default, so v5.3 commands give v5.3 behaviour):
  --select best              the code that is graded is the best round, not the last one: B = the
                             round that builds and passes the most PUBLIC tests (fewest errors, then the
                             later round, as tie-breaks); A = the last round that builds (A has no tests).
                             The record keeps "selected_round"; per-round public_passed is stored.
  --restart-on-stall         when a round fails in exactly the same way as the round before (same
                             compiler error codes and messages, or the same failing public tests, or
                             unchanged code), the next round starts from the original prompt again
                             instead of the refine prompt (a fresh attempt). Restarts use the same round
                             budget (--max-rounds), so the number of model calls does not grow.
  --diag-hints               a fixed table of explanations for .NET compiler messages that point the
                             wrong way (e.g. CS1503 on Math.Min with TimeSpan arguments) is added under
                             the diagnostics. The table is in DIAG_HINTS and is reported in the paper.
  v5.5 additions:
  --attempts N               up to N independent attempts per run (each a full generate-and-repair loop
                             in its own folder att1, att2, ...). A new attempt starts only when the
                             previous one did not pass every PUBLIC test (Branch A: did not build). The
                             attempt that builds and passes the most public tests is graded (ties: the
                             earlier one). Hidden tests are never used for the choice. Wall time and
                             tokens are summed over all attempts; "attempts" lists each one.
  --diag-hints now uses hint table v2 (label "hints2"): adds CS0070 (raising another class's event) and
                             "missing using" notes for common System types, which the general CS0246
                             note had answered misleadingly. v5.4 runs used table v1 (label "hints").
  An answer that ends in a tool call (finish_reason "tool_calls") is told that no tools exist.
  Each condition gets its own label (results field "condition", run folder level), so several
  conditions can share one --out folder. calls.jsonl in each run folder logs every model call
  (role, round, time, tokens, reasoning length, finish reason).
"""

import argparse
import json
import os
import random
import re
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET
from pathlib import Path

HARNESS_VERSION = "5.5"
BRANCHES = ("A", "B")  # A = vibe coding (no tests shown), B = test-first (public tests shown)

# Per-experiment inputs. Paths are relative to --repo. "provided" is existing code that
# is copied into every generated project and shown to the model (never generated).
EXPERIMENTS = {
    1: {"frs": "FR1-FR5", "title": "IMU Desktop Connection Program: Requirements Specification",
        "spec": None, "contract": "spec/API_Contract.md", "tests": "Imu.Tests.{}", "provided": None},
    2: {"frs": "FR6-FR8", "title": None,
        "spec": "spec/exp2/Exp2_Requirements_Specification.md",
        "contract": "spec/exp2/Exp2_API_Contract.md", "tests": "Imu.Tests.Exp2.{}",
        "provided": "spec/exp2/Imu.Core.Provided.cs"},
}
PROVIDED_FILE = "Imu.Core.Provided.cs"

# OpenAI-compatible providers: name -> (base URL, API-key environment variable or None).
# Free tiers change often; check each provider's documentation for the current URL, limits
# and model ids before a real run, and record the exact model string and date in the paper.
PROVIDERS = {
    "groq": ("https://api.groq.com/openai/v1", "GROQ_API_KEY"),
    "openrouter": ("https://openrouter.ai/api/v1", "OPENROUTER_API_KEY"),
    "github": ("https://models.github.ai/inference", "GITHUB_TOKEN"),
    "mistral": ("https://api.mistral.ai/v1", "MISTRAL_API_KEY"),
    "cerebras": ("https://api.cerebras.ai/v1", "CEREBRAS_API_KEY"),
    "xai": ("https://api.x.ai/v1", "XAI_API_KEY"),
    "ollama": ("http://localhost:11434/v1", None),
}

SYSTEM_PROMPT = (
    "You are an expert C# developer. Implement the library described by the user.\n"
    "Output requirements:\n"
    "- Return exactly ONE C# source file in a single ```csharp code block.\n"
    "- Target .NET 10, namespace `Imu.Core`, no external packages, no file/serial/UI/clock access.\n"
    "- Public members must match the API contract exactly (names, signatures, namespace).\n"
)

REVIEW_SYSTEM_PROMPT = (
    "You are a senior C# code reviewer. You review a library implementation against its "
    "requirements and API contract.\n"
    "Report concrete defects only: behaviour that contradicts the requirements or contract, "
    "missed edge cases (boundaries, ordering, timing, state after errors, resource disposal), "
    "and code that will not compile. Do not report style issues.\n"
    "Answer with ONE JSON array in a ```json code block and nothing else. Each element: "
    '{"line": <int or null>, "severity": "high"|"medium"|"low", "issue": "<what is wrong>", '
    '"fix": "<how to fix it>"}. At most 10 elements; return [] if you find no defect.\n'
)


CHECKLIST_SYSTEM_PROMPT = (
    "You are a senior C# code reviewer. You check a library implementation against a numbered list "
    "of required behaviours (decisions).\n"
    "For each decision, decide whether the code violates it. Report only decisions you believe are "
    "violated, with the line and a short reason.\n"
    "Answer with ONE JSON object in a ```json code block and nothing else: "
    '{"violated": [{"id": "<decision id>", "line": <int or null>, "reason": "<why>"}]}. '
    'Use {"violated": []} if the code satisfies every decision.\n'
)


def effort_for(args, role: str = "gen"):
    if role in ("review", "checklist") and getattr(args, "review_effort", None):
        return args.review_effort
    return getattr(args, "reasoning_effort", None)


def system_prompt(args, role: str = "gen") -> str:
    base = {"review": REVIEW_SYSTEM_PROMPT, "checklist": CHECKLIST_SYSTEM_PROMPT}.get(role, SYSTEM_PROMPT)
    eff = effort_for(args, role)
    if eff and getattr(args, "reasoning_via", "both") in ("system", "both"):
        base = f"Reasoning: {eff}\n" + base   # gpt-oss reads its reasoning level from the system prompt
    return base

# ---------------------------------------------------------------------------
# Prompt assembly
# ---------------------------------------------------------------------------

def load_spec(path: Path, full: bool, title: str | None = EXPERIMENTS[1]["title"]) -> str:
    text = path.read_text(encoding="utf-8")
    # The header describes the research design (test-first vs vibe coding). The
    # model must not see it: drop the title/project/purpose/translation-note lines.
    lines = text.splitlines()
    lines = [ln for ln in lines
             if not ln.startswith(("**Project**", "**Purpose of this document**",
                                   "This document is written in English"))]
    text = "\n".join(lines)
    if title:
        text = re.sub(r"^# .*$", f"# {title}", text, count=1, flags=re.M)
    if full:
        return text
    # Core comparison covers FR1-FR5 only: keep sections 0-2, drop the
    # integration requirements (FR6-FR10), NFRs and the research-mapping table.
    cut = text.find("## 3. ")
    return text[:cut].rstrip() + "\n" if cut != -1 else text


def check_spec(text: str, experiment: int, full: bool):
    """The requirements spec must be the one for this experiment. A wrong file (e.g. the
    Experiment 2 spec passed to Experiment 1) once produced prompts that asked for FR1-FR5
    while describing FR6-FR8, so fail loudly."""
    has = lambda fr: re.search(rf"(?m)^###\s+{fr}\b", text) is not None
    if experiment == 1:
        need, forbid = ("FR1", "FR5"), (() if full else ("FR6", "FR7", "FR8"))
    else:
        need, forbid = ("FR6", "FR8"), ("FR1", "FR2", "FR3", "FR4", "FR5")
    missing = [f for f in need if not has(f)]
    wrong = [f for f in forbid if has(f)]
    if missing or wrong:
        raise ValueError(f"requirements spec does not match experiment {experiment}: "
                         f"missing {missing}, unexpected {wrong}. Check the --spec path.")


# Sections of the API contract that state behaviour (the decisions). In 'signatures' mode
# they are removed, so only the requirements spec defines behaviour. Works for both contract
# layouts: Experiment 1 ("## 4. Behaviour of each member") and Experiment 2 ("## Clarifications").
DEFAULT_DROP_SECTIONS = r"Behaviou?r of each member|Clarifications"


# Metadata lines of the contract that describe the research design ("both experimental
# branches: direct generation (vibe coding) and test-first ...") or claim completeness that the
# 'signatures' condition deliberately removes. The model must not see them (same idea as load_spec).
CONTRACT_META = re.compile(r"(?m)^\*\*(Audience|Purpose)\*\*:.*\n?")

# Words that must never reach a model prompt: they reveal the study design or the grading set.
LEAK_WORDS = ("vibe", "test-first", "experimental branch", "oracle", "hidden test", "hidden suite",
              "split: public", "golden_vectors", "mutation", "grading tests",
              "harness", "models under test", "mut_", "experiment 1", "experiment 2")


# Benign phrases that contain a LEAK_WORD. Exp1's API contract has always said the
# project file is "provided by the harness"; it names the build setup, not the study.
LEAK_ALLOW = ("provided by the harness",)


def leak_check(label: str, text: str):
    low = text.lower()
    for ok in LEAK_ALLOW:
        low = low.replace(ok, "")
    found = [w for w in LEAK_WORDS if w in low]
    if found:
        raise ValueError(f"{label} leaks study-design wording {found}; fix the source or strip it in the harness")


def split_sections(text: str):
    """Split markdown into [(heading_line_or_None, body_text)] on level-2 headings ('## ').
    Level-3 headings stay inside their level-2 section."""
    parts = re.split(r"(?m)^(?=## )", text)
    out = []
    for p in parts:
        if not p:
            continue
        first, _, _ = p.partition("\n")
        out.append((first if first.startswith("## ") else None, p))
    return out


def load_contract(path: Path, mode: str, drop_pattern: str = DEFAULT_DROP_SECTIONS):
    """mode 'full' = whole contract; 'signatures' = behaviour sections removed.
    Returns (text, dropped_headings). In 'signatures' mode it raises if nothing was removed,
    so the condition can never silently become identical to 'full'."""
    text = CONTRACT_META.sub("", path.read_text(encoding="utf-8"))
    if mode != "signatures":
        return text, []
    keep, dropped = [], []
    for heading, body in split_sections(text):
        if heading is not None and re.search(drop_pattern, heading, re.I):
            dropped.append(heading.strip())
        else:
            keep.append(body)
    if not dropped:
        raise ValueError(f"--contract-mode signatures removed nothing from {path}; "
                         f"no '## ' heading matches /{drop_pattern}/ (use --drop-sections)")
    return "".join(keep).rstrip() + "\n", dropped


def read_public_tests(repo: Path, tests: str = EXPERIMENTS[1]["tests"]) -> str:
    d = repo / "tests" / tests.format("Public")
    parts = []
    for f in sorted(d.glob("*.cs")):
        body = f.read_text(encoding="utf-8-sig")
        if f.name.endswith(".g.cs"):  # drop the generator banner (mentions oracle / split)
            lines = body.splitlines()
            i = 0
            while i < len(lines) and lines[i].lstrip().startswith("//"):
                i += 1
            body = "\n".join(lines[i:]) + "\n"
        parts.append(f"// ===== {f.name} =====\n{body}")
    return "\n\n".join(parts)


SKELETON_HEADING = ("### Starting skeleton (start from this file: keep every declaration and signature, "
                    "replace each `throw new NotImplementedException()` with a real implementation; "
                    "you may add private members)")


def build_initial_prompt(branch: str, spec: str, contract: str, public_tests: str,
                         frs: str = EXPERIMENTS[1]["frs"], provided: str | None = None,
                         skeleton: str | None = None) -> str:
    p = f"### Requirements\n{spec}\n\n### API contract\n{contract}\n\n"
    if provided:
        provided = re.sub(r"\A(?:[ \t]*//[^\n]*\n)+", "", provided.lstrip("\ufeff"))  # drop leading banner comments
        p += ("### Existing code (already in the project as a separate file; use it as it is, "
              "do not repeat or modify it)\n"
              f"```csharp\n{provided}\n```\n\n")
    if branch == "B":
        p += (
            "### Example tests (these show expected behavior; your code must satisfy them, "
            "and will also be checked against additional unseen tests)\n"
            f"```csharp\n{public_tests}\n```\n\n"
        )
    if skeleton:
        p += f"{SKELETON_HEADING}\n```csharp\n{skeleton.rstrip()}\n```\n\n"
    p += f"Implement {frs} now as a single file.\n"
    return p


PATCH_INSTRUCTIONS = (
    "Do NOT return the whole file. Return only your edits, as one or more blocks in exactly this format:\n"
    "<<<<<<< SEARCH\n(lines copied exactly from your previous code)\n=======\n(the replacement lines)\n"
    ">>>>>>> REPLACE\n"
    "Copy the SEARCH lines exactly as they appear in the previous code, and keep each block short. "
    "To add a new member, SEARCH for a nearby existing line and repeat it in the replacement "
    "together with the addition.\n"
)


def build_refine_prompt(base_prompt: str, prev_code: str, feedback: str, repair: str = "full") -> str:
    tail = (PATCH_INSTRUCTIONS if repair == "patch" else
            "Fix the code and return the complete updated file in a single ```csharp code block.\n")
    return (
        f"{base_prompt}\n"
        f"### Your previous code\n```csharp\n{prev_code}\n```\n\n"
        f"### Feedback on the previous code\n{feedback}\n\n"
        + tail
    )

# ---------------------------------------------------------------------------
# Model calls
# ---------------------------------------------------------------------------

def parse_model_spec(spec: str, providers=None, cmds=None):
    """'claude-x' -> ('claude', None, 'claude-x'); 'groq:m' -> ('openai', 'groq', 'm');
    'cmd:codex' -> ('cmd', 'cmd', 'codex') when 'codex' was defined with --cmd."""
    providers = PROVIDERS if providers is None else providers
    head, sep, rest = spec.partition(":")
    if sep and head == "cmd" and cmds and rest in cmds:
        return "cmd", "cmd", rest
    if sep and head in providers:
        return "openai", head, rest
    return "claude", None, spec


def safe_name(s: str) -> str:
    return re.sub(r"[^A-Za-z0-9._-]+", "_", s)


def call_claude(model: str, prompt: str, extra_flags, timeout: int, cwd: Path, system: str = SYSTEM_PROMPT):
    cmd = ["claude", "-p", "--model", model, "--system-prompt", system,
           "--tools", "", "--output-format", "json", "--no-session-persistence",
           "--disable-slash-commands"] + list(extra_flags)
    t0 = time.monotonic()
    proc = subprocess.run(cmd, input=prompt, capture_output=True, text=True,
                          timeout=timeout, cwd=str(cwd), encoding="utf-8")
    wall = time.monotonic() - t0
    if proc.returncode != 0:
        raise RuntimeError(f"claude exit {proc.returncode}: stderr={proc.stderr[:400]!r} stdout={proc.stdout[:400]!r}")
    data = json.loads(proc.stdout)
    if data.get("is_error"):
        raise RuntimeError(f"claude error: {str(data.get('result'))[:500]}")
    usage = data.get("usage", {}) or {}
    return {
        "text": data.get("result", ""),
        "wall_s": wall,
        "api_ms": data.get("duration_api_ms"),
        # input_tokens alone excludes prompt-cache tokens (often just "2"), so sum all input kinds.
        "input_tokens": (usage.get("input_tokens") or 0)
                        + (usage.get("cache_read_input_tokens") or 0)
                        + (usage.get("cache_creation_input_tokens") or 0),
        "output_tokens": usage.get("output_tokens"),
        "cache_read_tokens": usage.get("cache_read_input_tokens"),
        "cache_creation_tokens": usage.get("cache_creation_input_tokens"),
        "cost_usd": data.get("total_cost_usd"),
        "reasoning_chars": None, "finish_reason": data.get("stop_reason"),
    }


class RetryableHTTP(Exception):
    pass


def call_openai_compat(base_url: str, api_key: str | None, model: str, prompt: str,
                       timeout: int, temperature=None, max_tokens=None, max_retries: int = 6,
                       system: str = SYSTEM_PROMPT, extra_body: dict | None = None):
    """Single chat-completion call against an OpenAI-compatible endpoint (stdlib only).
    Retries 429/5xx with back-off (honours Retry-After). Free tiers: cost_usd is 0.0."""
    url = base_url.rstrip("/") + "/chat/completions"
    body = {"model": model, "messages": [{"role": "system", "content": system},
                                         {"role": "user", "content": prompt}]}
    if extra_body:
        body.update(extra_body)
    if temperature is not None:
        body["temperature"] = temperature
    if max_tokens:
        body["max_tokens"] = max_tokens
    data = json.dumps(body).encode("utf-8")
    headers = {"Content-Type": "application/json"}
    if api_key:
        headers["Authorization"] = f"Bearer {api_key}"
    t0 = time.monotonic()
    last = None
    for attempt in range(max_retries):
        req = urllib.request.Request(url, data=data, headers=headers, method="POST")
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                payload = json.loads(resp.read().decode("utf-8"))
            break
        except urllib.error.HTTPError as e:
            detail = e.read().decode("utf-8", "replace")[:300]
            if e.code in (408, 429, 500, 502, 503, 504):
                wait = e.headers.get("Retry-After")
                delay = float(wait) if wait and wait.replace(".", "", 1).isdigit() else min(60, 2 ** (attempt + 1))
                last = f"HTTP {e.code}: {detail}"
                time.sleep(delay)
                continue
            raise RuntimeError(f"HTTP {e.code} from {url}: {detail}")
        except (urllib.error.URLError, TimeoutError) as e:
            last = str(e)
            time.sleep(min(60, 2 ** (attempt + 1)))
    else:
        raise RuntimeError(f"giving up after {max_retries} attempts: {last}")
    wall = time.monotonic() - t0
    try:
        choice = payload["choices"][0]
        msg = choice["message"]
        text = msg.get("content") or ""
    except (KeyError, IndexError, TypeError):
        raise RuntimeError(f"unexpected response: {str(payload)[:300]}")
    usage = payload.get("usage") or {}
    reasoning = msg.get("reasoning") or msg.get("reasoning_content") or ""  # Ollama / other servers
    return {"text": text, "wall_s": wall, "api_ms": None,
            "input_tokens": usage.get("prompt_tokens"),
            "output_tokens": usage.get("completion_tokens"),
            "cache_read_tokens": None, "cache_creation_tokens": None, "cost_usd": 0.0,
            "reasoning_chars": len(reasoning) if reasoning else 0,
            "finish_reason": choice.get("finish_reason")}


def call_command(template: str, prompt: str, timeout: int, cwd: Path):
    """Run a command-line model tool: prompt on stdin, answer on stdout. Token counts are
    unknown (None). NOTE: agentic CLIs may use tools; restrict them (read-only, no shell) when
    the tool allows it, and say so in the paper. Runs in the empty per-run directory."""
    t0 = time.monotonic()
    proc = subprocess.run(template, input=prompt, capture_output=True, text=True, shell=True,
                          timeout=timeout, cwd=str(cwd), encoding="utf-8", errors="replace")
    wall = time.monotonic() - t0
    if proc.returncode != 0:
        raise RuntimeError(f"command exit {proc.returncode}: {(proc.stderr or proc.stdout)[:500]}")
    if not proc.stdout.strip():
        raise RuntimeError("command printed nothing on stdout")
    return {"text": proc.stdout, "wall_s": wall, "api_ms": None, "input_tokens": None,
            "output_tokens": None, "cache_read_tokens": None, "cache_creation_tokens": None,
            "cost_usd": 0.0, "reasoning_chars": None, "finish_reason": None}


def call_model(spec: str, prompt: str, args, cwd: Path, role: str = "gen"):
    """role 'gen' = code generation (SYSTEM_PROMPT), 'review' = code review (REVIEW_SYSTEM_PROMPT).
    A command-line model (cmd:) gets the system prompt prepended to stdin."""
    kind, provider, model = parse_model_spec(spec, args.providers, args.cmds)
    system = system_prompt(args, role)
    if kind == "claude":
        return call_claude(model, prompt, args.claude_flag, args.timeout, cwd, system)
    if kind == "cmd":
        resp = call_command(args.cmds[model], prompt if role == "gen" else system + "\n\n" + prompt,
                            args.timeout, cwd)
        if args.sleep:
            time.sleep(args.sleep)
        return resp
    base_url, env = args.providers[provider]
    key = os.environ.get(env) if env else None
    if env and not key:
        raise RuntimeError(f"environment variable {env} is not set (provider '{provider}')")
    extra = None
    eff = effort_for(args, role)
    if eff and getattr(args, "reasoning_via", "both") in ("body", "both"):
        extra = {"reasoning_effort": eff}
    resp = call_openai_compat(base_url, key, model, prompt, args.timeout,
                              args.temperature, args.max_output_tokens, system=system, extra_body=extra)
    if args.sleep:
        time.sleep(args.sleep)  # stay under the provider's requests-per-minute limit
    return resp


def extract_code(text: str) -> str:
    for lang in ("csharp", "cs", "c#"):
        m = re.findall(rf"```{re.escape(lang)}\s*\n(.*?)```", text, re.S | re.I)
        if m:
            return m[-1].strip() + "\n"
    m = re.findall(r"```\s*\n(.*?)```", text, re.S)
    if m:
        return m[-1].strip() + "\n"
    return text.strip() + "\n"

def has_code_block(text: str) -> bool:
    return re.search(r"```(?:csharp|cs|c#)?\s*\n", text, re.I) is not None

# ---------------------------------------------------------------------------
# v5: skeleton scaffold
# ---------------------------------------------------------------------------

_TYPE_RE = re.compile(r"^\s*(?:(?:public|internal|private|protected|static|sealed|abstract|partial|readonly|ref)\s+)*"
                      r"(?P<kind>class|struct|interface|enum|record(?:\s+struct|\s+class)?)\s+(?P<name>\w+)")
_SIG_RE = re.compile(r"^(?P<indent>\s*)(?P<decl>(?:public|internal|protected)\b[^;{}=]*\([^;]*\))\s*;\s*(?P<cmt>//.*)?$")
SKELETON_USINGS = ("using System;\nusing System.Collections.Generic;\nusing System.Linq;\n"
                   "using System.IO;\n\n")


def make_skeleton(contract: str) -> str:
    """Build a compilable skeleton from the ```csharp blocks of the API contract: interfaces,
    enums and declared properties stay as written; every body-less method in a class or struct
    gets `=> throw new NotImplementedException();`, every constructor an empty body."""
    blocks = re.findall(r"```(?:csharp|cs|c#)\s*\n(.*?)```", contract, re.S | re.I)
    if not blocks:
        raise ValueError("the API contract has no ```csharp block to build a skeleton from")
    out, stack, depth = [], [], 0      # stack of (kind, name, depth at which its body opened)
    pending = None
    for block in blocks:
        merged, buf = [], None          # join declarations that span several lines (open parenthesis)
        for line in block.splitlines():
            code_part = line.split("//")[0]
            if buf is not None:
                buf += " " + line.strip()
                if buf.split("//")[0].count("(") <= buf.split("//")[0].count(")"):
                    merged.append(buf); buf = None
            elif code_part.count("(") > code_part.count(")"):
                buf = line.rstrip()
            else:
                merged.append(line)
        if buf is not None:
            merged.append(buf)
        for line in merged:
            m = _TYPE_RE.match(line)
            if m:
                pending = (m["kind"].split()[0], m["name"])
            if "{" in line and pending:
                stack.append((pending[0], pending[1], depth + 1)); pending = None
            cur = stack[-1] if stack else None
            sm = _SIG_RE.match(line)
            if sm and cur and cur[0] in ("class", "struct", "record") and depth + line.count("{") - line.count("}") == cur[2]:
                decl = sm["decl"].rstrip()
                name = re.search(r"(\w+)\s*\(", decl).group(1)
                cmt = f" {sm['cmt']}" if sm["cmt"] else ""
                if name == cur[1] and not re.search(r"\b(void|static)\b", decl.split("(")[0].replace(name, "")):
                    line = f"{sm['indent']}{decl} {{ }}{cmt}"                      # constructor
                elif re.search(r"\b(Dispose)\s*\(", decl):
                    line = f"{sm['indent']}{decl} {{ }}{cmt}"                      # keep using-blocks safe
                else:
                    line = f"{sm['indent']}{decl} => throw new NotImplementedException();{cmt}"
            depth += line.count("{") - line.count("}")
            while stack and depth < stack[-1][2]:
                stack.pop()
            out.append(line)
        out.append("")
    body = "\n".join(out).strip() + "\n"
    if not re.search(r"^\s*namespace\s", body, re.M):
        body = "namespace Imu.Core;\n\n" + body
    return SKELETON_USINGS + body

CONTRACT_TYPES_FILE = "Imu.Core.ContractTypes.cs"


def split_skeleton(skeleton: str):
    """Split a generated skeleton into (contract_types, implementation_skeleton).
    Top-level types without behaviour (no `NotImplementedException`, no constructor body) go to
    contract_types; the rest stays for the model. Comment lines directly above a type travel with it."""
    lines = skeleton.split("\n")
    head, blocks, cur, pending, depth = [], [], None, [], 0
    for line in lines:
        if cur is None:
            if _TYPE_RE.match(line) and depth == 0:
                cur = pending + [line]; pending = []
                depth += line.count("{") - line.count("}")
                if depth == 0 and "{" in line:          # one-line type, e.g. an enum
                    blocks.append(cur); cur = None
                continue
            if line.strip().startswith("//"):
                pending.append(line); continue
            if not blocks:
                head.extend(pending + [line])
            pending = []
            continue
        cur.append(line)
        depth += line.count("{") - line.count("}")
        if depth == 0 and "{" in "".join(cur):
            blocks.append(cur); cur = None
    if cur:
        blocks.append(cur)
    hdr = "\n".join(l for l in head if l.strip()) + "\n\n"
    def is_impl(b):
        s = "\n".join(b)
        return "NotImplementedException" in s or re.search(r"\)\s*\{\s*\}", s) is not None
    types = [b for b in blocks if not is_impl(b)]
    impl = [b for b in blocks if is_impl(b)]
    if not impl:
        raise ValueError("the skeleton has no type with behaviour to implement")
    join = lambda bs: hdr + "\n\n".join("\n".join(b).rstrip() for b in bs) + "\n"
    return (join(types) if types else None), join(impl)

# ---------------------------------------------------------------------------
# v5: patch repair (SEARCH/REPLACE blocks)
# ---------------------------------------------------------------------------

_PATCH_RE = re.compile(r"<{5,}\s*SEARCH\s*\n(.*?)\n?={5,}\s*\n(.*?)\n?>{5,}\s*REPLACE", re.S)


def parse_patch(text: str):
    return [(s, r) for s, r in _PATCH_RE.findall(text)]


def apply_patch(code: str, blocks):
    """Apply SEARCH/REPLACE blocks in order. Exact match first, then a line match that ignores
    leading/trailing whitespace. Returns (new_code, applied_count, failed_block_indices)."""
    applied, failed = 0, []
    for i, (search, replace) in enumerate(blocks, 1):
        if search and search in code:
            code = code.replace(search, replace, 1); applied += 1; continue
        lines = code.split("\n")
        want = [l.strip() for l in search.split("\n") if l.strip()]
        hit = None
        if want:
            idx = [k for k, l in enumerate(lines) if l.strip()]
            for s in range(len(idx) - len(want) + 1):
                if all(lines[idx[s + j]].strip() == want[j] for j in range(len(want))):
                    hit = (idx[s], idx[s + len(want) - 1]); break
        if hit is None:
            failed.append(i); continue
        lines[hit[0]:hit[1] + 1] = replace.split("\n")
        code = "\n".join(lines); applied += 1
    return code, applied, failed

# ---------------------------------------------------------------------------
# v5: code review
# ---------------------------------------------------------------------------

def build_review_prompt(spec: str, contract: str, code: str, provided: str | None = None,
                        public_tests: str | None = None) -> str:
    p = f"### Requirements\n{spec}\n\n### API contract\n{contract}\n\n"
    if provided:
        provided = re.sub(r"\A(?:[ \t]*//[^\n]*\n)+", "", provided.lstrip("﻿"))
        p += f"### Existing code in the project (correct; do not review it)\n```csharp\n{provided}\n```\n\n"
    if public_tests:
        p += f"### Example tests the code must pass\n```csharp\n{public_tests}\n```\n\n"
    numbered = "\n".join(f"{i:4d}  {l}" for i, l in enumerate(code.rstrip("\n").split("\n"), 1))
    p += (f"### Code to review (line numbers added)\n```csharp\n{numbered}\n```\n\n"
          "Review the code now and answer with the JSON array only.\n")
    return p


def parse_review(text: str):
    """Return a list of issue dicts, or None when the answer cannot be parsed."""
    cands = re.findall(r"```(?:json)?\s*\n(.*?)```", text, re.S | re.I) or [text]
    for c in reversed(cands):
        s, e = c.find("["), c.rfind("]")
        if s == -1 or e <= s:
            continue
        try:
            data = json.loads(c[s:e + 1])
        except json.JSONDecodeError:
            continue
        if isinstance(data, list):
            return [d for d in data if isinstance(d, dict) and str(d.get("issue", "")).strip()][:10]
    return None


def format_review(issues) -> str:
    lines = [f"Code review found {len(issues)} possible defect(s):"]
    for k, d in enumerate(issues, 1):
        where = f"line {d['line']}: " if isinstance(d.get("line"), int) else ""
        fix = f" Suggested fix: {d['fix']}" if d.get("fix") else ""
        lines.append(f"  {k}. [{d.get('severity', '?')}] {where}{d['issue']}{fix}")
    lines.append("Check each finding against the requirements; fix the real defects and keep "
                 "correct behaviour unchanged.")
    return "\n".join(lines)

# ---------------------------------------------------------------------------
# dotnet build / test
# ---------------------------------------------------------------------------

DIAG_RE = re.compile(r"^(?P<file>.*?)\((?P<line>\d+),(?P<col>\d+)\):\s+(?P<sev>error|warning)\s+(?P<code>\w+):\s+(?P<msg>.*?)(?:\s+\[.*\])?$")


def run(cmd, cwd=None, timeout=600):
    return subprocess.run(cmd, capture_output=True, text=True, cwd=cwd, timeout=timeout,
                          encoding="utf-8", errors="replace")


TEST_TIMEOUT_S = 300  # a generated Tick() with an endless loop must not stall the whole batch


def run_tree(cmd, timeout):
    """Like run(), but on timeout the whole process tree (dotnet + testhost) is killed, so a hung
    test host cannot keep spinning in the background. Raises subprocess.TimeoutExpired."""
    kw = {}
    if os.name == "nt":
        kw["creationflags"] = subprocess.CREATE_NEW_PROCESS_GROUP
    else:
        kw["start_new_session"] = True
    proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True,
                            encoding="utf-8", errors="replace", **kw)
    try:
        out, err = proc.communicate(timeout=timeout)
    except subprocess.TimeoutExpired:
        if os.name == "nt":
            subprocess.run(["taskkill", "/F", "/T", "/PID", str(proc.pid)], capture_output=True)
        else:
            import signal
            try:
                os.killpg(proc.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
        try:
            proc.communicate(timeout=30)
        except Exception:
            pass
        raise
    return subprocess.CompletedProcess(cmd, proc.returncode, out, err)


def parse_diagnostics(output: str):
    seen, diags = set(), []
    for line in output.splitlines():
        m = DIAG_RE.match(line.strip())
        if not m:
            continue
        key = (Path(m["file"]).name, m["line"], m["col"], m["code"], m["msg"])
        if key in seen:
            continue
        seen.add(key)
        diags.append({"file": Path(m["file"]).name, "line": int(m["line"]), "col": int(m["col"]),
                      "severity": m["sev"], "code": m["code"], "message": m["msg"]})
    return diags


def write_core_project(proj_dir: Path, code: str, provided: Path | None = None, types_code: str | None = None):
    proj_dir.mkdir(parents=True, exist_ok=True)
    (proj_dir / "Imu.Core.csproj").write_text(
        '<Project Sdk="Microsoft.NET.Sdk">\n  <PropertyGroup>\n'
        "    <TargetFramework>net10.0</TargetFramework>\n"
        "    <Nullable>enable</Nullable>\n    <ImplicitUsings>disable</ImplicitUsings>\n"
        "  </PropertyGroup>\n</Project>\n", encoding="utf-8")
    (proj_dir / "ImuCore.cs").write_text(code, encoding="utf-8")
    if provided is not None:  # existing code the model builds on (Experiment 2)
        shutil.copyfile(provided, proj_dir / PROVIDED_FILE)
    if types_code:            # v5.1 --scaffold provided-types
        (proj_dir / CONTRACT_TYPES_FILE).write_text(types_code, encoding="utf-8")


def build_core(proj_dir: Path):
    r = run(["dotnet", "build", str(proj_dir / "Imu.Core.csproj"), "-nologo", "-v", "q",
             "-clp:NoSummary", "-p:TreatWarningsAsErrors=false"], cwd=proj_dir)
    diags = parse_diagnostics(r.stdout + "\n" + r.stderr)
    errors = [d for d in diags if d["severity"] == "error"]
    return {"ok": r.returncode == 0 and not errors, "diagnostics": diags,
            "errors": len(errors), "warnings": len(diags) - len(errors)}


TRX_NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}


def parse_trx(path: Path):
    root = ET.parse(path).getroot()
    results = []
    for r in root.iterfind(".//t:UnitTestResult", TRX_NS):
        msg = r.find(".//t:ErrorInfo/t:Message", TRX_NS)
        results.append({"name": r.get("testName"), "outcome": r.get("outcome"),
                        "message": (msg.text or "").strip() if msg is not None else ""})
    return results


def run_tests(repo: Path, which: str, core_csproj: Path, art: Path, work: Path,
              tests: str = EXPERIMENTS[1]["tests"]):
    name = tests.format(which)
    test_proj = repo / "tests" / name / f"{name}.csproj"
    res_dir = work / f"trx_{which}"
    if res_dir.exists():
        shutil.rmtree(res_dir)
    try:
        r = run_tree(["dotnet", "test", str(test_proj), f"-p:ImuCoreProject={core_csproj}",
                      "--artifacts-path", str(art), "--logger", "trx;LogFileName=r.trx",
                      "--results-directory", str(res_dir), "-nologo"], timeout=TEST_TIMEOUT_S)
    except subprocess.TimeoutExpired:
        print(f"    {which} tests hung (> {TEST_TIMEOUT_S}s); process tree killed, scored as a failed run")
        return {"built": False, "hang": True, "total": None, "passed": 0, "failed": [],
                "compile_errors": [], "all": []}
    trx = next(res_dir.rglob("*.trx"), None) if res_dir.exists() else None
    if trx is None:  # test project failed to compile against the generated code
        diags = [d for d in parse_diagnostics(r.stdout + "\n" + r.stderr) if d["severity"] == "error"]
        return {"built": False, "total": None, "passed": 0, "failed": [], "compile_errors": diags,
                "all": []}
    results = parse_trx(trx)
    failed = [x for x in results if x["outcome"] != "Passed"]
    return {"built": True, "total": len(results), "passed": len(results) - len(failed),
            "failed": failed, "compile_errors": [], "all": results}


def short_test_name(name: str) -> str:
    """'Ns.Class.Method(arg: 1)' -> 'Method(arg: 1)'; keeps the C-decision prefix visible."""
    m = re.match(r"^(?:[\w.]*\.)?(\w+)(\(.*\))?$", name or "")
    return (m.group(1) + (m.group(2) or "")) if m else (name or "")


def per_test_record(hidden: dict | None, experiment: int):
    """What to store per run so decisions can be analysed later.
    Experiment 2 (few tests, names start with C1..C12): every test -> passed?
    Experiment 1 (hundreds of data rows): only the failed test names."""
    if not hidden or not hidden["built"]:
        return None
    if experiment == 2:
        return {short_test_name(x["name"]): x["outcome"] == "Passed" for x in hidden["all"]}
    return {"failed": [short_test_name(x["name"]) for x in hidden["failed"]]}


def test_source(public_tests: str, name: str, max_lines: int = 40) -> str | None:
    """Source of one public test method, found by its method name."""
    meth = short_test_name(name).split("(")[0]
    m = re.search(rf"^[ \t]*(?:\[[^\n]*\][ \t]*\n[ \t]*)*public[^\n]*\b{re.escape(meth)}\s*\(", public_tests, re.M)
    if not m:
        return None
    start = public_tests.rfind("\n", 0, m.start()) + 1
    i = public_tests.find("{", m.end())
    if i == -1:
        return None
    depth, j = 0, i
    while j < len(public_tests):
        if public_tests[j] == "{":
            depth += 1
        elif public_tests[j] == "}":
            depth -= 1
            if depth == 0:
                break
        j += 1
    lines = public_tests[start:j + 1].split("\n")
    if len(lines) > max_lines:
        lines = lines[:max_lines] + ["    // ... (shortened)"]
    return "\n".join(lines)


# v5.4: explanations for compiler messages that mislead small models. Each entry:
# (error code, regex on the offending source line or None, regex on the message or None, note).
# The table is fixed before the main runs and printed in the paper; it is not tuned per run.
DIAG_HINTS_VERSION = 2
DIAG_HINTS = [
    # v2: specific entries come first; the first matching entry is used for each diagnostic
    ("CS0070", None, None,
     "An event can only be raised inside the class that declares it. To pass on an event of another "
     "object, subscribe to it (other.SomeEvent += handler) and raise your own event inside the handler; "
     "never call other.SomeEvent(...) or other.SomeEvent?.Invoke(...)."),
    ("CS0246", None, r"'(IOException|EndOfStreamException|FileNotFoundException|Stream|File|Path)'",
     "This is a .NET type in the System.IO namespace: add 'using System.IO;' at the top of the file "
     "(or write System.IO.<Type>). Do not declare it yourself."),
    ("CS0246", None, r"'(Stopwatch|Debug|Trace)'",
     "This is a .NET type in System.Diagnostics: add 'using System.Diagnostics;'. Do not declare it yourself."),
    ("CS0246", None, r"'(List|Dictionary|Queue|Stack|HashSet|IEnumerable|IList|IReadOnlyList)(<[^']*>)?'",
     "This is a .NET type in System.Collections.Generic: add 'using System.Collections.Generic;'."),
    ("CS0246", None, r"'(Task|CancellationToken|CancellationTokenSource|Thread|Timer|Interlocked|Monitor)'",
     "This is a .NET type in System.Threading or System.Threading.Tasks: add the matching using directive."),
    ("CS1503", r"Math\.(Min|Max)\s*\(", r"TimeSpan|DateTime",
     "Math.Min and Math.Max have no TimeSpan or DateTime overload, so the compiler picks another "
     "overload (for example byte) and reports a conversion error. Compare the two values with < or > "
     "instead, or use TimeSpan.FromTicks(Math.Min(a.Ticks, b.Ticks))."),
    ("CS0019", None, r"TimeSpan.*\b(int|double|long)\b|\b(int|double|long)\b.*TimeSpan",
     "A TimeSpan cannot be combined with a plain number. Convert the number first, e.g. "
     "TimeSpan.FromMilliseconds(x), or use t.TotalMilliseconds."),
    ("CS0029", None, r"TimeSpan",
     "There is no implicit conversion between TimeSpan and a number. Use TimeSpan.FromMilliseconds(x) "
     "or t.TotalMilliseconds."),
    ("CS0103", None, r"The name '(\w+)' does not exist",
     "The name is not declared anywhere in your file or in the existing code. Declare it as a field or "
     "local variable, or use the member that the contract defines (check the exact spelling)."),
    ("CS0246", None, r"type or namespace name '(\w+)'",
     "The type is not declared. If it belongs to the contract, declare it exactly as the contract shows, "
     "unless it is already in the existing code; do not omit any contract type."),
    ("CS1061", None, r"does not contain a definition for '(\w+)'",
     "That member does not exist on this type. Use only members declared in the contract or in the "
     "existing code, with the exact names shown there."),
    ("CS0535", None, r"does not implement interface member",
     "Every member of the interface must be implemented with exactly the signature declared in the contract."),
    ("CS0161", None, None,
     "Every code path of the method must return a value; add a return at the end or a throw."),
]


def diag_hints(diags, code: str | None, max_items: int = 25):
    """Notes from DIAG_HINTS that apply to these diagnostics (each note at most once)."""
    src = (code or "").split("\n")
    out = []
    for d in diags[:max_items]:
        if d.get("severity") != "error":
            continue
        line = src[d["line"] - 1] if d.get("line") and 1 <= d["line"] <= len(src) and d.get("file") == "ImuCore.cs" else ""
        for c, line_re, msg_re, note in DIAG_HINTS:
            if d.get("code") != c:
                continue
            if line_re and not re.search(line_re, line):
                continue
            if msg_re and not re.search(msg_re, d.get("message", "")):
                continue
            if note not in out:
                out.append(note)
            break
    return out


def failure_signature(build: dict, pub: dict | None):
    """What a round failed on, independent of line numbers (used to detect a stalled loop)."""
    if not build["ok"]:
        return ("build", frozenset((d["code"], d["message"]) for d in build["diagnostics"]
                                   if d.get("severity") == "error"))
    if pub is None:
        return ("built", None)
    if pub.get("hang"):
        return ("hang", None)
    if not pub["built"]:
        return ("tests-compile", frozenset((d["code"], d["message"]) for d in pub["compile_errors"]))
    return ("tests", frozenset(f["name"] for f in pub["failed"]))


def select_round(branch: str, rounds: list) -> int:
    """Index of the round to grade under --select best."""
    best_i, best_key = len(rounds) - 1, None
    for i, r in enumerate(rounds):
        if branch == "B":
            key = (r["build_ok"], r.get("public_passed") or 0, -(r["errors"] or 0), i)
        else:
            key = (r["build_ok"], i)
        if best_key is None or key > best_key:
            best_i, best_key = i, key
    return best_i


def format_feedback(branch: str, build: dict, pub: dict | None, max_items: int = 25,
                    patch_failed=None, review=None, empty=False, truncated=False,
                    code: str | None = None, context: bool = False, repeated: bool = False,
                    public_tests: str | None = None, hints: bool = False, tool_call: bool = False) -> str:
    lines = []
    if tool_call:
        lines.append("Your previous answer tried to call a tool. No tools are available in this task: "
                     "return the complete code in a single ```csharp code block.")
    if context and repeated:
        lines.append("Your last answer repeated the previous code unchanged, so the same problems remain. "
                     "Change the lines shown below.")
    if empty and truncated:
        lines.append("Your previous answer was cut off by the output limit before it contained any code. "
                     "Keep your reasoning short and write the code directly.")
    elif empty and not tool_call:
        lines.append("Your previous answer contained no code. Return the code as instructed.")
    if patch_failed:
        lines.append("These edit blocks could not be applied because their SEARCH text was not found "
                     f"in your previous code: {', '.join(map(str, patch_failed))}. "
                     "The code shown above is the result after the other blocks were applied.")
    diags = build["diagnostics"]
    if diags:
        lines.append("Compiler diagnostics:")
        for d in diags[:max_items]:
            lines.append(f"  {d['severity']} {d['code']} ({d['file']}:{d['line']}): {d['message']}")
        if context and code:
            src = code.rstrip("\n").split("\n")
            shown = set()
            for d in diags[:max_items]:
                ln = d.get("line")
                if d["severity"] != "error" or d.get("file") != "ImuCore.cs" or not ln or ln in shown:
                    continue
                if not (1 <= ln <= len(src)):
                    continue
                shown.add(ln)
                lines.append(f"  Source around line {ln} ({d['code']}):")
                for k in range(max(1, ln - 1), min(len(src), ln + 1) + 1):
                    lines.append(f"    {'>' if k == ln else ' '}{k:4d}  {src[k - 1]}")
        if hints:
            notes = diag_hints(diags, code, max_items)
            if notes:
                lines.append("Notes on these diagnostics:")
                lines.extend(f"  - {n}" for n in notes)
    if branch == "B" and pub is not None:
        if pub.get("hang"):
            lines.append("Running the example tests did not finish (it was stopped after "
                         f"{TEST_TIMEOUT_S} seconds). Your code probably loops forever; "
                         "make sure every Tick() call returns.")
        elif not pub["built"]:
            lines.append("The example tests do not compile against your code:")
            for d in pub["compile_errors"][:max_items]:
                lines.append(f"  error {d['code']} ({d['file']}:{d['line']}): {d['message']}")
        elif pub["failed"]:
            lines.append(f"Failing example tests ({len(pub['failed'])} of {pub['total']}):")
            for f in pub["failed"][:max_items]:
                lines.append(f"  {f['name']}: {f['message'][:300]}")
            if context and public_tests:
                shown = 0
                for f in pub["failed"]:
                    src = test_source(public_tests, f["name"])
                    if src:
                        lines.append(f"Source of failing test {short_test_name(f['name']).split('(')[0]}:\n{src}")
                        shown += 1
                    if shown == 3:
                        break
    if review:
        lines.append(format_review(review))
    return "\n".join(lines) if lines else "(no issues reported)"

# ---------------------------------------------------------------------------
# One experimental run
# ---------------------------------------------------------------------------

def call_with_retry(model, prompt, args, run_dir, role, rnd, log_path: Path):
    resp = None
    for attempt in range(2):
        try:
            resp = call_model(model, prompt, args, run_dir, role)
            break
        except Exception as e:  # noqa: BLE001
            if attempt == 1:
                raise
            print(f"    retry after error: {e}")
    with log_path.open("a", encoding="utf-8") as f:
        f.write(json.dumps({"round": rnd, "role": role, "model": model, "wall_s": resp["wall_s"],
                            "input_tokens": resp.get("input_tokens"), "output_tokens": resp.get("output_tokens"),
                            "reasoning_chars": resp.get("reasoning_chars"),
                            "finish_reason": resp.get("finish_reason"),
                            "response_chars": len(resp["text"] or "")}) + "\n")
    return resp


def best_of_n(args, model, prompt, branch, run_dir, log_path, provided, types_code, art, tests):
    """Round 0 with N candidates. B: keep the candidate that builds and passes the most PUBLIC tests
    (fewest errors as tie-break); A: the first candidate that builds (A never uses tests)."""
    best, best_key, resps, info = None, None, [], []
    for s in range(args.samples):
        r = call_with_retry(model, prompt, args, run_dir, "gen", 0, log_path)
        resps.append(r)
        txt = r["text"] or ""
        (run_dir / f"response_r0_s{s + 1}.txt").write_text(txt, encoding="utf-8")
        c = extract_code(txt)
        rec = {"sample": s + 1, "build_ok": False, "errors": None, "public_passed": None,
               "truncated": r.get("finish_reason") == "length"}
        if re.search(r"\b(class|struct|interface|enum|record)\b", c):
            proj = run_dir / f"core_r0_s{s + 1}"
            write_core_project(proj, c, provided, types_code)
            b = build_core(proj)
            rec.update(build_ok=b["ok"], errors=b["errors"])
            if b["ok"] and branch == "B":
                pu = run_tests(args.repo, "Public", proj / "Imu.Core.csproj", art, run_dir, tests)
                rec["public_passed"] = pu["passed"] if pu["built"] else 0
        info.append(rec)
        key = (rec["build_ok"], rec["public_passed"] or 0, -(rec["errors"] if rec["errors"] is not None else 999))
        if best_key is None or key > best_key:
            best, best_key = r, key
        if branch == "A" and rec["build_ok"]:
            break            # A: first building candidate (no test-based selection)
        if branch == "B" and rec["public_passed"] is not None and pu["built"] and not pu["failed"]:
            break            # B: all public tests pass, no need for more candidates
    chosen = next(i for i, r in enumerate(resps) if r is best) + 1
    for rec in info:
        rec["chosen"] = rec["sample"] == chosen
    print(f"    round 0: {len(resps)} candidate(s), kept #{chosen}")
    return best, resps, info


def condition_label(args) -> str:
    parts = []
    if getattr(args, "scaffold", "none") != "none":
        parts.append(f"scaf-{args.scaffold}")
    if getattr(args, "repair", "full") != "full":
        parts.append(f"repair-{args.repair}")
    if getattr(args, "reasoning_effort", None):
        parts.append(f"re-{args.reasoning_effort}" + ("" if args.reasoning_via == "both" else f"-{args.reasoning_via}"))
    if getattr(args, "review", None):
        parts.append("review-" + ("self" if args.review == "self" else safe_name(args.review)))
    if getattr(args, "feedback", "plain") != "plain":
        parts.append(f"fb-{args.feedback}")
    if getattr(args, "samples", 1) > 1:
        parts.append(f"n-{args.samples}")
    if getattr(args, "review_effort", None):
        parts.append(f"rev-re-{args.review_effort}")
    if getattr(args, "temperature", None) is not None:
        parts.append(f"t-{args.temperature:g}")
    if getattr(args, "diag_hints", False):
        parts.append("hints" if DIAG_HINTS_VERSION == 1 else f"hints{DIAG_HINTS_VERSION}")
    if getattr(args, "restart_on_stall", False):
        parts.append("restart")
    if getattr(args, "select", "last") != "last":
        parts.append(f"sel-{args.select}")
    if getattr(args, "attempts", 1) > 1:
        parts.append(f"att-{args.attempts}")
    return "_".join(parts) or "base"


def attempt_passed(branch: str, r: dict) -> bool:
    """An attempt that needs no further attempt: B passes every public test, A builds."""
    if not r.get("final_build_ok"):
        return False
    return branch == "A" or r.get("public_pass_rate") == 1.0


def run_attempts(args, spec, contract, public_tests, model, branch, rep, run_dir: Path, art: Path):
    """v5.5 --attempts N: independent attempts, chosen by build + public tests (never hidden tests)."""
    n = max(1, getattr(args, "attempts", 1))
    if n == 1:
        return one_run(args, spec, contract, public_tests, model, branch, rep, run_dir, art)
    recs = []
    for a in range(1, n + 1):
        print(f"    attempt {a}/{n}")
        r = one_run(args, spec, contract, public_tests, model, branch, rep, run_dir / f"att{a}", art)
        recs.append(r)
        if attempt_passed(branch, r):
            break
    def key(r):
        return (bool(r.get("final_build_ok")), (r.get("public_pass_rate") or 0) if branch == "B" else 0)
    best_i = 0
    for i, r in enumerate(recs):
        if key(r) > key(recs[best_i]):
            best_i = i
    res = dict(recs[best_i])
    res["attempts_used"] = len(recs)
    res["chosen_attempt"] = best_i + 1
    res["attempts"] = [{"attempt": i + 1, "final_build_ok": r.get("final_build_ok"),
                        "public_pass_rate": r.get("public_pass_rate"), "hidden_passed": r.get("hidden_passed"),
                        "rounds_used": r.get("rounds_used"), "total_wall_s": r.get("total_wall_s"),
                        "output_tokens": r.get("output_tokens")} for i, r in enumerate(recs)]
    for k in ("total_wall_s", "input_tokens", "output_tokens", "cost_usd", "review_wall_s", "review_output_tokens"):
        vals = [r.get(k) for r in recs if r.get(k) is not None]
        if vals:
            res[k] = sum(vals)
    shutil.copyfile(run_dir / f"att{best_i + 1}" / "final_code.cs", run_dir / "final_code.cs")
    return res


def one_run(args, spec, contract, public_tests, model, branch, rep, run_dir: Path, art: Path):
    run_dir.mkdir(parents=True, exist_ok=True)
    exp, provided = args.exp, args.provided
    tests = exp["tests"]
    provided_text = provided and provided.read_text(encoding="utf-8")
    types_code = getattr(args, "contract_types_code", None)
    if types_code:   # shown to the model as existing code, next to the provided file
        provided_text = ((provided_text + "\n\n") if provided_text else "") + \
            f"// ===== {CONTRACT_TYPES_FILE} =====\n" + types_code
    skeleton = getattr(args, "skeleton_code", None)
    base_prompt = build_initial_prompt(branch, spec, contract, public_tests, exp["frs"],
                                       provided_text, skeleton)
    reviewer = None
    if getattr(args, "review", None):
        reviewer = model if args.review == "self" else args.review
    log_path = run_dir / "calls.jsonl"
    if log_path.exists():
        log_path.unlink()
    prompt, code, rounds = base_prompt, "", []
    prev_code = None
    prev_sig = None
    codes = []            # code of every round (for --select best)
    restarts = 0
    total = {"wall_s": 0.0, "input_tokens": 0, "output_tokens": 0, "cost_usd": 0.0}
    rtotal = {"wall_s": 0.0, "input_tokens": 0, "output_tokens": 0}
    for rnd in range(args.max_rounds + 1):  # round 0 = initial generation
        (run_dir / f"prompt_r{rnd}.txt").write_text(prompt, encoding="utf-8")
        sample_info = None
        if rnd == 0 and getattr(args, "samples", 1) > 1:
            resp, all_resps, sample_info = best_of_n(args, model, prompt, branch, run_dir, log_path,
                                                     provided, types_code, art, tests)
        else:
            resp = call_with_retry(model, prompt, args, run_dir, "gen", rnd, log_path)
            all_resps = [resp]
        text = resp["text"] or ""
        (run_dir / f"response_r{rnd}.txt").write_text(text, encoding="utf-8")
        for r_ in all_resps:
            for k in total:
                total[k] += (r_.get(k) or 0)
        empty = not text.strip()
        truncated = resp.get("finish_reason") == "length"
        if truncated:
            print(f"    WARNING round {rnd}: answer cut off by the output/context limit "
                  f"({resp.get('output_tokens')} output tokens, {len(text)} characters of content)")
        patch_info, patch_failed = None, []
        fresh = rnd > 0 and prompt is base_prompt    # v5.4 restart: a new attempt, not a repair
        if rnd > 0 and getattr(args, "repair", "full") == "patch" and not fresh:
            blocks = parse_patch(text)
            if blocks:
                code, applied, patch_failed = apply_patch(code, blocks)
                patch_info = {"blocks": len(blocks), "applied": applied, "failed": len(patch_failed)}
            elif has_code_block(text):      # the model returned a whole file anyway: accept it
                code = extract_code(text)
                patch_info = {"blocks": 0, "applied": 0, "failed": 0, "full_file": True}
            else:
                patch_info = {"blocks": 0, "applied": 0, "failed": 0, "full_file": False}
        else:
            code = extract_code(text)          # same as v4.3 (an empty answer gives an empty file)
        proj = run_dir / f"core_r{rnd}"
        write_core_project(proj, code, provided, types_code)
        no_code = not re.search(r"\b(class|struct|interface|enum|record)\b", code or "")
        if no_code:   # an empty file would compile next to the provided code: never count it as built
            empty = True
            build = {"ok": False, "errors": 1, "warnings": 0,
                     "diagnostics": [{"severity": "error", "code": "NOCODE", "file": "ImuCore.cs", "line": 1,
                                      "col": 1, "message": "the answer contained no C# code"
                                      + (" (cut off by the output limit)" if truncated else "")}]}
        else:
            build = build_core(proj)
        pub = None
        if branch == "B" and build["ok"]:
            pub = run_tests(args.repo, "Public", proj / "Imu.Core.csproj", art, run_dir, tests)
        passed_checks = build["ok"] and (branch == "A" or (pub and pub["built"] and not pub["failed"]))
        issues = None
        if reviewer and build["ok"] and rnd < args.max_rounds:
            rprompt = build_review_prompt(spec, contract, code, provided_text,
                                          public_tests if branch == "B" else None)
            (run_dir / f"review_prompt_r{rnd}.txt").write_text(rprompt, encoding="utf-8")
            rresp = call_with_retry(reviewer, rprompt, args, run_dir, "review", rnd, log_path)
            (run_dir / f"review_r{rnd}.txt").write_text(rresp["text"] or "", encoding="utf-8")
            for k in rtotal:
                rtotal[k] += (rresp.get(k) or 0)
            issues = parse_review(rresp["text"] or "")
            if issues is None:      # empty (e.g. cut off) or not JSON: one retry with a reminder
                rprompt2 = rprompt + ("\nYour previous review answer was empty or not valid JSON. "
                                      "Keep your reasoning short and answer with the JSON array only.\n")
                rresp = call_with_retry(reviewer, rprompt2, args, run_dir, "review", rnd, log_path)
                (run_dir / f"review_r{rnd}_retry.txt").write_text(rresp["text"] or "", encoding="utf-8")
                for k in rtotal:
                    rtotal[k] += (rresp.get(k) or 0)
                issues = parse_review(rresp["text"] or "")
        rec = {"round": rnd, "build_ok": build["ok"], "errors": build["errors"],
               "warnings": build["warnings"], "call_wall_s": resp["wall_s"],
               "public_failed": None if pub is None or not pub["built"] else len(pub["failed"]),
               "public_hang": bool(pub and pub.get("hang")),
               "empty_response": empty, "truncated": truncated, "finish_reason": resp.get("finish_reason"),
               "same_as_previous": rnd > 0 and code == prev_code,
               "public_passed": None if pub is None or not pub["built"] else pub["passed"],
               "restart": fresh,
               "output_tokens": resp.get("output_tokens"), "reasoning_chars": resp.get("reasoning_chars")}
        if patch_info is not None:
            rec["patch"] = patch_info
        if reviewer and build["ok"] and rnd < args.max_rounds:
            rec["review_issues"] = None if issues is None else len(issues)   # None = unparseable answer
            rec["review_failed"] = issues is None
        if sample_info is not None:
            rec["samples"] = sample_info
        if getattr(args, "score_every_round", False) and build["ok"]:
            h = run_tests(args.repo, "Hidden", proj / "Imu.Core.csproj", art, run_dir, tests)
            rec["hidden_passed"] = h["passed"] if h["built"] else 0     # analysis only, never fed back
            rec["hidden_by_test"] = per_test_record(h, args.experiment)
        rounds.append(rec)
        codes.append(code)
        done = passed_checks and not issues
        if done or rnd == args.max_rounds:
            break
        repeated = rnd > 0 and code == prev_code
        sig = failure_signature(build, pub)
        stalled = rnd > 0 and not fresh and not issues and (repeated or sig == prev_sig)
        prev_sig = sig
        if getattr(args, "restart_on_stall", False) and stalled:
            print(f"    round {rnd}: no progress since the previous round -> next round starts afresh")
            rec["stalled"] = True
            restarts += 1
            prev_code = code
            prev_sig = None
            prompt = base_prompt
            continue
        feedback = format_feedback(branch, build, pub, patch_failed=patch_failed, review=issues, empty=empty,
                                   truncated=truncated, code=code,
                                   context=getattr(args, "feedback", "plain") == "context", repeated=repeated,
                                   public_tests=public_tests if branch == "B" else None,
                                   hints=getattr(args, "diag_hints", False),
                                   tool_call=resp.get("finish_reason") == "tool_calls")
        prev_code = code
        prompt = build_refine_prompt(base_prompt, code, feedback, getattr(args, "repair", "full"))

    sel = select_round(branch, rounds) if getattr(args, "select", "last") == "best" else len(rounds) - 1
    code = codes[sel]
    final_proj = run_dir / f"core_r{rounds[sel]['round']}" / "Imu.Core.csproj"
    final_build = {"ok": rounds[sel]["build_ok"], "errors": rounds[sel]["errors"],
                   "warnings": rounds[sel]["warnings"]}
    hidden = run_tests(args.repo, "Hidden", final_proj, art, run_dir, tests) if final_build["ok"] else None
    public = run_tests(args.repo, "Public", final_proj, art, run_dir, tests) if final_build["ok"] else None
    (run_dir / "final_code.cs").write_text(code, encoding="utf-8")   # kept even if later runs reuse folders

    def rate(t):
        return 0.0 if not t or not t["built"] or not t["total"] else t["passed"] / t["total"]

    kind, provider, _ = parse_model_spec(model, args.providers, args.cmds)
    return {
        "experiment": args.experiment,
        "model": model, "provider": provider or "claude-cli", "branch": branch, "rep": rep,
        "contract_mode": args.contract_mode, "condition": condition_label(args),
        "scaffold": getattr(args, "scaffold", "none"), "repair": getattr(args, "repair", "full"),
        "feedback": getattr(args, "feedback", "plain"), "temperature": getattr(args, "temperature", None),
        "samples": getattr(args, "samples", 1), "review_effort": getattr(args, "review_effort", None),
        "reasoning_effort": getattr(args, "reasoning_effort", None), "reviewer": reviewer,
        "max_output_tokens": args.max_output_tokens, "harness_version": HARNESS_VERSION,
        "select": getattr(args, "select", "last"), "diag_hints": getattr(args, "diag_hints", False),
        "diag_hints_version": DIAG_HINTS_VERSION if getattr(args, "diag_hints", False) else None,
        "restart_on_stall": getattr(args, "restart_on_stall", False),
        "selected_round": rounds[sel]["round"], "restarts": restarts,
        "rounds_used": len(rounds), "final_build_ok": final_build["ok"],
        "final_warnings": final_build["warnings"],
        "hidden_pass_rate": rate(hidden), "hidden_passed": hidden and hidden["passed"],
        "hidden_total": hidden and hidden["total"],
        "hidden_by_test": per_test_record(hidden, args.experiment),
        "public_pass_rate": rate(public),
        "public_total": public and public["total"],
        "test_hang": bool((hidden and hidden.get("hang")) or (public and public.get("hang"))
                          or any(r.get("public_hang") for r in rounds)),
        "total_wall_s": total["wall_s"], "input_tokens": total["input_tokens"],
        "output_tokens": total["output_tokens"], "cost_usd": total["cost_usd"],
        "review_wall_s": rtotal["wall_s"], "review_output_tokens": rtotal["output_tokens"],
        "rounds": rounds,
    }

# ---------------------------------------------------------------------------
# Main
# ---------------------------------------------------------------------------

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo", type=Path, help="path to imu-testsuite")
    ap.add_argument("--experiment", type=int, choices=sorted(EXPERIMENTS), default=1,
                    help="1: FR1-FR5 packet parsing (default); 2: FR6-FR8 ConnectionManager")
    ap.add_argument("--spec", type=Path,
                    help="requirements spec (experiment 1: English IMU_Requirements_Specification.md; "
                         "experiment 2 defaults to spec/exp2/Exp2_Requirements_Specification.md)")
    ap.add_argument("--full-spec", action="store_true",
                    help="experiment 1 only: include FR6-FR10 (default: FR1-FR5 only)")
    ap.add_argument("--models", nargs="+", default=["claude-opus-5-5"],
                    help="Claude model ids, and/or <provider>:<model> for OpenAI-compatible APIs")
    ap.add_argument("--provider", action="append", default=[], metavar="NAME=BASE_URL,ENV_VAR",
                    help="add/override an OpenAI-compatible provider (repeatable)")
    ap.add_argument("--cmd", action="append", default=[], metavar='NAME="COMMAND"',
                    help="define a command-line model used as cmd:NAME (prompt on stdin, "
                         "answer on stdout), e.g. --cmd codex=\"codex exec ...\"")
    ap.add_argument("--temperature", type=float, default=None,
                    help="OpenAI-compatible calls only; default = provider default (record it)")
    ap.add_argument("--max-output-tokens", type=int, default=None,
                    help="OpenAI-compatible calls only; default = provider default")
    ap.add_argument("--sleep", type=float, default=0.0,
                    help="seconds to wait after each OpenAI-compatible call (rate limits)")
    ap.add_argument("--stop-after-errors", type=int, default=3,
                    help="stop the batch after this many consecutive failed runs (e.g. daily quota)")
    ap.add_argument("--branches", nargs="+", default=list(BRANCHES), choices=BRANCHES)
    ap.add_argument("--reps", type=int, default=1)
    ap.add_argument("--contract-mode", choices=("full", "signatures"), default="full",
                    help="full: whole contract (default); signatures: behaviour sections removed")
    ap.add_argument("--drop-sections", default=DEFAULT_DROP_SECTIONS,
                    help="regex on '## ' headings removed in signatures mode")
    ap.add_argument("--max-rounds", type=int, default=3, help="max refine rounds after the first generation")
    ap.add_argument("--seed", type=int, default=20261023, help="shuffles run order only")
    ap.add_argument("--timeout", type=int, default=900)
    ap.add_argument("--out", type=Path, default=Path("runs"))
    ap.add_argument("--claude-flag", action="append", default=[],
                    help="extra flag passed to `claude` (repeatable), e.g. --claude-flag=--bare")
    g = ap.add_argument_group("v5 conditions (defaults reproduce v4.3)")
    g.add_argument("--scaffold", choices=("none", "skeleton", "provided-types"), default="none",
                   help="skeleton: give a compilable skeleton generated from the contract")
    g.add_argument("--skeleton-file", type=Path, default=None,
                   help="use this C# file as the skeleton instead of generating one (implies --scaffold skeleton)")
    g.add_argument("--samples", type=int, default=1,
                   help="round 0: generate N candidates and keep the best (B: most public tests passed)")
    g.add_argument("--review-effort", choices=("low", "medium", "high"), default=None,
                   help="reasoning level for review calls only")
    g.add_argument("--feedback", choices=("plain", "context"), default="plain",
                   help="context: show the offending source lines under each compiler error and say when "
                        "the answer repeated the previous code")
    g.add_argument("--repair", choices=("full", "patch"), default="full",
                   help="patch: refinement rounds return SEARCH/REPLACE blocks instead of the whole file")
    g.add_argument("--reasoning-effort", choices=("low", "medium", "high"), default=None,
                   help="reasoning level for reasoning models such as gpt-oss (default: model default)")
    g.add_argument("--reasoning-via", choices=("system", "body", "both"), default="both",
                   help="how --reasoning-effort is sent: system-prompt line, request field, or both")
    g.add_argument("--review", default=None, metavar="self|MODEL",
                   help="add a code-review step after each building round: 'self' or another model spec")
    g.add_argument("--select", choices=("last", "best"), default="last",
                   help="v5.4 best: grade the best round (B: most public tests passed) instead of the last")
    g.add_argument("--restart-on-stall", action="store_true",
                   help="v5.4: after a round that fails exactly like the previous one, start afresh")
    g.add_argument("--attempts", type=int, default=1,
                   help="v5.5: up to N independent attempts; a new one only if the last failed a public test")
    g.add_argument("--diag-hints", action="store_true",
                   help="v5.4: add fixed explanations for misleading .NET compiler messages")
    g.add_argument("--score-every-round", action="store_true",
                   help="also run hidden tests on every round (stored for analysis only)")
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--self-test", action="store_true")
    args = ap.parse_args()

    if args.self_test:
        return self_test()
    if not args.repo:
        ap.error("--repo is required")
    args.providers = dict(PROVIDERS)
    for item in args.provider:
        name, _, rest = item.partition("=")
        url, _, env = rest.partition(",")
        if not name or not url:
            ap.error(f"bad --provider '{item}' (expected NAME=BASE_URL,ENV_VAR)")
        args.providers[name] = (url, env or None)
    args.cmds = {}
    for item in args.cmd:
        name, _, command = item.partition("=")
        if not name or not command.strip():
            ap.error(f"bad --cmd '{item}' (expected NAME=COMMAND)")
        args.cmds[name] = command
    for m in args.models:
        kind, _, mid = parse_model_spec(m, args.providers, args.cmds)
        if m.startswith("cmd:") and kind != "cmd":
            ap.error(f"{m}: define it with --cmd {m[4:]}=\"<command>\"")
        if m.lower().startswith(("gemini", "google:")):
            print("WARNING: Gemini wrote the grading artefacts; it must not be a model under test.",
                  file=sys.stderr)
    exp = args.exp = EXPERIMENTS[args.experiment]
    if args.spec is None and exp["spec"]:
        args.spec = args.repo / exp["spec"]
    if not args.spec:
        ap.error("--spec is required for experiment 1")
    args.provided = args.repo / exp["provided"] if exp["provided"] else None
    if args.provided and not args.provided.exists():
        ap.error(f"provided code not found: {args.provided}")

    # Experiment 2's spec is FR6-FR8 + NFRs only, so it is always used whole.
    spec = load_spec(args.spec, args.full_spec or args.experiment != 1, exp["title"])
    check_spec(spec, args.experiment, args.full_spec or args.experiment != 1)
    contract, dropped = load_contract(args.repo / exp["contract"], args.contract_mode, args.drop_sections)
    if args.contract_mode == "signatures":
        print(f"contract mode 'signatures': removed sections {dropped}")
    public_tests = read_public_tests(args.repo, exp["tests"])
    if args.skeleton_file and args.scaffold == "none":
        args.scaffold = "skeleton"
    args.skeleton_code = None
    args.contract_types_code = None
    if args.scaffold in ("skeleton", "provided-types"):
        if args.skeleton_file:
            args.skeleton_code = args.skeleton_file.read_text(encoding="utf-8-sig")
        else:
            args.skeleton_code = make_skeleton(contract)
        if args.scaffold == "provided-types":
            args.contract_types_code, args.skeleton_code = split_skeleton(args.skeleton_code)
            leak_check("contract types", args.contract_types_code or "")
        leak_check("skeleton", args.skeleton_code)
    if args.review and args.review != "self":
        kind, _, _ = parse_model_spec(args.review, args.providers, args.cmds)
        if args.review.startswith("cmd:") and kind != "cmd":
            ap.error(f"--review {args.review}: define it with --cmd")
    leak_check("requirements spec", spec)
    leak_check("API contract", contract)
    leak_check("public tests", public_tests)
    args.out.mkdir(parents=True, exist_ok=True)
    (args.out / f"contract_used_{args.contract_mode}.md").write_text(contract, encoding="utf-8")  # audit trail
    (args.out / f"spec_used_{args.contract_mode}.md").write_text(spec, encoding="utf-8")
    cond = condition_label(args)
    if args.skeleton_code:
        (args.out / f"skeleton_used_{cond}.cs").write_text(args.skeleton_code, encoding="utf-8")
        if args.contract_types_code:
            (args.out / f"contract_types_{cond}.cs").write_text(args.contract_types_code, encoding="utf-8")
        if not args.dry_run and shutil.which("dotnet"):
            with tempfile.TemporaryDirectory() as td:   # the skeleton itself must compile
                write_core_project(Path(td) / "skel", args.skeleton_code, args.provided, args.contract_types_code)
                b = build_core(Path(td) / "skel")
            if not b["ok"]:
                msgs = "\n".join(f"  {d['code']} line {d['line']}: {d['message']}"
                                  for d in b["diagnostics"] if d["severity"] == "error")
                sys.exit(f"The generated skeleton does not compile:\n{msgs}\n"
                         f"Fix {args.out / f'skeleton_used_{cond}.cs'} by hand and pass it with --skeleton-file.")
            print("skeleton compiles")

    if args.dry_run:
        sys.stdout.reconfigure(encoding="utf-8")  # specs contain non-cp1252 characters
        provided = args.provided and args.provided.read_text(encoding="utf-8")
        if args.contract_types_code:
            provided = ((provided + "\n\n") if provided else "") + \
                f"// ===== {CONTRACT_TYPES_FILE} =====\n" + args.contract_types_code
        for b in args.branches:
            print(f"\n{'=' * 30} BRANCH {b} {'=' * 30}\n")
            print(build_initial_prompt(b, spec, contract, public_tests, exp["frs"], provided,
                                       args.skeleton_code))
            if args.repair == "patch":
                print("\n--- refinement rounds end with ---\n" + PATCH_INSTRUCTIONS)
        print(f"\ncondition label: {cond}")
        return

    # Each run happens in an empty cwd so no CLAUDE.md / project files leak into the prompt.
    jobs = [(m, b, k) for m in args.models for b in args.branches for k in range(1, args.reps + 1)]
    random.Random(args.seed).shuffle(jobs)  # interleave branches/models: no time-of-day bias
    results_path = args.out / "results.jsonl"
    done = set()
    if results_path.exists():
        for line in results_path.read_text(encoding="utf-8").splitlines():
            if not line.strip():
                continue
            r = json.loads(line)
            if "error" in r:  # failed runs are retried on resume
                continue
            done.add((r.get("experiment", 1), r["model"], r["branch"], r["rep"],
                      r.get("contract_mode", "full"), r.get("condition", "base")))
    art = Path(tempfile.gettempdir()) / "imuts-run"  # short path: testhost fails past MAX_PATH

    consecutive_errors = 0
    for i, (m, b, k) in enumerate(jobs, 1):
        if (args.experiment, m, b, k, args.contract_mode, cond) in done:
            continue
        print(f"[{i}/{len(jobs)}] experiment={args.experiment} model={m} branch={b} rep={k} condition={cond}")
        run_dir = args.out / args.contract_mode   # mode in path: Full and Signatures must not overwrite each other
        if cond != "base":                        # v4.3 layout kept for the base condition
            run_dir = run_dir / cond
        run_dir = (run_dir / safe_name(m) / b / f"rep{k}").resolve()
        try:
            res = run_attempts(args, spec, contract, public_tests, m, b, k, run_dir, art)
        except Exception as e:  # noqa: BLE001
            res = {"experiment": args.experiment, "model": m, "branch": b, "rep": k,
                   "contract_mode": args.contract_mode, "condition": cond, "error": str(e)}
            print(f"    FAILED: {e}")
            consecutive_errors += 1
        else:
            consecutive_errors = 0
            print(f"    hidden={res['hidden_pass_rate']:.3f} public={res['public_pass_rate']:.3f} "
                  f"rounds={res['rounds_used']} wall={res['total_wall_s']:.1f}s")
        with results_path.open("a", encoding="utf-8") as f:
            f.write(json.dumps(res, ensure_ascii=False) + "\n")
        if consecutive_errors >= args.stop_after_errors:
            print(f"Stopping: {consecutive_errors} consecutive failures (quota or setup problem?). "
                  "Fix and re-run the same command; finished runs are skipped.")
            break

# ---------------------------------------------------------------------------
# Offline self-test (no claude / dotnet needed)
# ---------------------------------------------------------------------------

def self_test():
    import http.server
    import threading
    # code extraction
    assert extract_code("x\n```csharp\nA\n```\ny\n```csharp\nB\n```") == "B\n"
    assert extract_code("```cs\nC\n```") == "C\n"
    assert extract_code("```\nD\n```") == "D\n"
    assert extract_code("plain") == "plain\n"
    # diagnostics parsing + dedupe
    out = ("C:\\x\\ImuCore.cs(12,5): error CS0103: The name 'foo' does not exist [C:\\x\\Imu.Core.csproj]\n"
           "C:\\x\\ImuCore.cs(12,5): error CS0103: The name 'foo' does not exist [C:\\x\\Imu.Core.csproj]\n"
           "C:\\x\\ImuCore.cs(3,1): warning CS8618: Non-nullable field [C:\\x\\Imu.Core.csproj]\n")
    d = parse_diagnostics(out)
    assert len(d) == 2 and d[0]["severity"] == "error" and d[1]["code"] == "CS8618"
    # trx parsing
    with tempfile.TemporaryDirectory() as td:
        p = Path(td) / "r.trx"
        p.write_text('<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>'
                     '<UnitTestResult testName="T1" outcome="Passed"/>'
                     '<UnitTestResult testName="T2" outcome="Failed"><Output><ErrorInfo><Message>boom</Message>'
                     '</ErrorInfo></Output></UnitTestResult></Results></TestRun>', encoding="utf-8")
        r = parse_trx(p)
        assert [x["outcome"] for x in r] == ["Passed", "Failed"] and r[1]["message"] == "boom"
    # prompts: A and B must differ ONLY by the example-tests block
    a = build_initial_prompt("A", "SPEC", "CONTRACT", "TESTS")
    b = build_initial_prompt("B", "SPEC", "CONTRACT", "TESTS")
    assert "TESTS" not in a and "TESTS" in b
    block = ("### Example tests (these show expected behavior; your code must satisfy them, "
             "and will also be checked against additional unseen tests)\n```csharp\nTESTS\n```\n\n")
    assert b.replace(block, "") == a
    a2 = build_initial_prompt("A", "SPEC", "CONTRACT", "TESTS", "FR6-FR8", "PROVIDED")
    b2 = build_initial_prompt("B", "SPEC", "CONTRACT", "TESTS", "FR6-FR8", "PROVIDED")
    assert "PROVIDED" in a2 and "Implement FR6-FR8" in a2 and b2.replace(block, "") == a2
    with tempfile.TemporaryDirectory() as td:
        src = Path(td) / "p.cs"
        src.write_text("// provided\n", encoding="utf-8")
        write_core_project(Path(td) / "core", "// generated\n", src)
        assert (Path(td) / "core" / PROVIDED_FILE).read_text(encoding="utf-8") == "// provided\n"
        write_core_project(Path(td) / "core1", "// generated\n")
        assert not (Path(td) / "core1" / PROVIDED_FILE).exists()
    # feedback never leaks public tests to branch A
    build = {"diagnostics": [{"severity": "error", "code": "CS1", "file": "f", "line": 1, "message": "m"}]}
    pub = {"built": True, "total": 3, "failed": [{"name": "T", "message": "x"}]}
    assert "Failing example tests" not in format_feedback("A", build, pub)
    assert "Failing example tests" in format_feedback("B", build, pub)

    # --- contract 'signatures' mode: both layouts, and it must never be a silent no-op ---
    exp1 = ("# C\n\n## 1. What you must deliver\nX\n\n## 2. Required public API\nSIG\n\n"
            "## 3. Protocol reference\nPROTO\n\n## 4. Behaviour of each member\n### FR1\nSECRET\n\n"
            "## 5. Out of scope\nOOS\n")
    exp2 = ("# C\n\n## Rules\nR\n\n```csharp\nSIG\n```\n\n---\n\n## Clarifications\n### FR6\nSECRET\n")
    with tempfile.TemporaryDirectory() as td:
        p1, p2, p3 = Path(td) / "e1.md", Path(td) / "e2.md", Path(td) / "e3.md"
        p1.write_text(exp1, encoding="utf-8"); p2.write_text(exp2, encoding="utf-8")
        p3.write_text("# C\n\n## Rules\nonly signatures\n", encoding="utf-8")
        full1, dr = load_contract(p1, "full"); assert full1 == exp1 and dr == []
        sig1, dr = load_contract(p1, "signatures")
        assert "SECRET" not in sig1 and "SIG" in sig1 and "PROTO" in sig1 and "OOS" in sig1
        assert dr == ["## 4. Behaviour of each member"]
        sig2, dr = load_contract(p2, "signatures")
        assert "SECRET" not in sig2 and "SIG" in sig2 and dr == ["## Clarifications"]
        try:
            load_contract(p3, "signatures")
            raise AssertionError("signatures mode on a contract with nothing to drop must raise")
        except ValueError:
            pass
    # real contracts, if the repo checkout is next to this script
    for rel, needle in (("spec/API_Contract.md", "Behaviour of each member"),
                        ("spec/exp2/Exp2_API_Contract.md", "## Clarifications")):
        cp = Path(__file__).with_name("testsuite_review") / "imu-testsuite" / rel
        if cp.exists():
            full, _ = load_contract(cp, "full"); sig, dr = load_contract(cp, "signatures")
            assert needle in full and needle not in sig and dr, rel

    # --- contract metadata stripped; leak check ---
    with tempfile.TemporaryDirectory() as td:
        pm = Path(td) / "m.md"
        pm.write_text("# C\n\n**Version**: v1\n**Audience**: both branches (vibe coding, test-first)\n"
                      "**Purpose**: resolves every ambiguity\n\n## 2. API\nSIG\n", encoding="utf-8")
        for mode in ("full",):
            t, _ = load_contract(pm, mode)
            assert "vibe" not in t.lower() and "Audience" not in t and "Purpose" not in t and "SIG" in t
            leak_check("contract", t)
        try:
            leak_check("x", "see oracle/build_oracle.py")
            raise AssertionError("leak must raise")
        except ValueError:
            pass
        pg = Path(td) / "tests" / "Imu.Tests.Public"; pg.mkdir(parents=True)
        (pg / "P.g.cs").write_text("// <auto-generated> by oracle/x.py\n// Split: public\nusing Xunit;\nclass A {}\n",
                                   encoding="utf-8-sig")
        (pg / "H.cs").write_text("// real comment\nclass B {}\n", encoding="utf-8")
        pt = read_public_tests(Path(td), "Imu.Tests.{}")
        assert "oracle" not in pt and "Split" not in pt and "using Xunit;" in pt and "// real comment" in pt
        leak_check("tests", pt)

    # --- model spec parsing ---
    assert parse_model_spec("claude-haiku-4-5-20251001") == ("claude", None, "claude-haiku-4-5-20251001")
    assert parse_model_spec("groq:llama-3.3-70b-versatile") == ("openai", "groq", "llama-3.3-70b-versatile")
    assert parse_model_spec("openrouter:qwen/qwen3-coder:free") == ("openai", "openrouter", "qwen/qwen3-coder:free")
    assert parse_model_spec("ollama:qwen2.5-coder:14b") == ("openai", "ollama", "qwen2.5-coder:14b")
    assert parse_model_spec("unknown:model") == ("claude", None, "unknown:model")
    assert safe_name("openrouter:qwen/qwen3-coder:free") == "openrouter_qwen_qwen3-coder_free"
    # per-test records
    h = {"built": True, "all": [{"name": "Imu.Tests.Exp2.Hidden.HiddenTests.C3_X", "outcome": "Passed"},
                                {"name": "Imu.Tests.Exp2.Hidden.HiddenTests.C6_Y", "outcome": "Failed"}],
         "failed": [{"name": "Imu.Tests.Exp2.Hidden.HiddenTests.C6_Y", "outcome": "Failed"}]}
    assert per_test_record(h, 2) == {"C3_X": True, "C6_Y": False}
    assert per_test_record(h, 1) == {"failed": ["C6_Y"]}
    assert per_test_record(None, 2) is None
    assert short_test_name("A.B.Fact(x: 1)") == "Fact(x: 1)"

    # --- OpenAI-compatible adapter against a local fake server (429 once, then success) ---
    state = {"calls": 0, "seen": None}

    class H(http.server.BaseHTTPRequestHandler):
        def log_message(self, *a):  # silence
            pass

        def do_POST(self):
            n = int(self.headers.get("Content-Length", 0))
            state["seen"] = (self.path, self.headers.get("Authorization"), json.loads(self.rfile.read(n)))
            state["calls"] += 1
            if state["calls"] == 1:
                self.send_response(429); self.send_header("Retry-After", "0"); self.end_headers()
                self.wfile.write(b'{"error":"slow down"}'); return
            body = json.dumps({"choices": [{"message": {"content": "```csharp\nOK\n```"}}],
                               "usage": {"prompt_tokens": 11, "completion_tokens": 7}}).encode()
            self.send_response(200); self.send_header("Content-Type", "application/json"); self.end_headers()
            self.wfile.write(body)

    srv = http.server.HTTPServer(("127.0.0.1", 0), H)
    th = threading.Thread(target=srv.serve_forever, daemon=True); th.start()
    try:
        base = f"http://127.0.0.1:{srv.server_address[1]}/v1"
        resp = call_openai_compat(base, "KEY", "m1", "PROMPT", 10, temperature=0.2, max_tokens=99)
        assert state["calls"] == 2, state
        assert resp["input_tokens"] == 11 and resp["output_tokens"] == 7 and resp["cost_usd"] == 0.0
        assert extract_code(resp["text"]) == "OK\n"
        path, auth, body = state["seen"]
        assert path == "/v1/chat/completions" and auth == "Bearer KEY"
        assert body["model"] == "m1" and body["temperature"] == 0.2 and body["max_tokens"] == 99
        assert body["messages"][0]["role"] == "system" and body["messages"][1]["content"] == "PROMPT"
    finally:
        srv.shutdown()

    # --- spec guard: the Experiment 2 spec must be rejected for Experiment 1 and vice versa ---
    spec1 = "# S\n\n## 2. Core\n\n### FR1: a\n\n### FR5: b\n"
    spec2 = "# S\n\n## 2. Functional\n\n### FR6: a\n\n### FR7: b\n\n### FR8: c\n"
    check_spec(spec1, 1, False); check_spec(spec2, 2, True)
    for bad, exp, full in ((spec2, 1, False), (spec1, 2, True), ("# S\n### FR1\n### FR5\n### FR6\n", 1, False)):
        try:
            check_spec(bad, exp, full)
            raise AssertionError("wrong spec must raise")
        except ValueError:
            pass

    # --- command-line model adapter ---
    with tempfile.TemporaryDirectory() as td:
        script = Path(td) / "fake_model.py"
        script.write_text("import sys\nsys.stdin.read()\nprint('```csharp\\nCMD\\n```')\n", encoding="utf-8")
        tmpl = f'"{sys.executable}" "{script}"'
        r = call_command(tmpl, "PROMPT", 30, Path(td))
        assert extract_code(r["text"]) == "CMD\n" and r["output_tokens"] is None
        assert parse_model_spec("cmd:codex", None, {"codex": tmpl}) == ("cmd", "cmd", "codex")
        assert parse_model_spec("cmd:other", None, {"codex": tmpl})[0] == "claude"
        bad = Path(td) / "fail.py"
        bad.write_text("import sys\nsys.exit(3)\n", encoding="utf-8")
        try:
            call_command(f'"{sys.executable}" "{bad}"', "P", 30, Path(td))
            raise AssertionError("non-zero exit must raise")
        except RuntimeError:
            pass
    assert parse_model_spec("xai:grok-4.3") == ("openai", "xai", "grok-4.3")

    sp = Path(__file__).with_name("IMU_Requirements_Specification.md")
    if sp.exists() and "FR1" in sp.read_text(encoding="utf-8"):  # leak check is for the Exp 1 spec
        s = load_spec(sp, False)
        for bad in ("Test-First", "Vibe", "experimental", "research", "FR6", "## 5."):
            assert bad.lower() not in s.lower(), f"spec leaks '{bad}'"
    # run_tree: a hung child is killed on timeout, a normal one returns its output
    t0 = time.monotonic()
    try:
        run_tree([sys.executable, "-c", "import time; time.sleep(60)"], timeout=2)
        raise AssertionError("run_tree did not time out")
    except subprocess.TimeoutExpired:
        assert time.monotonic() - t0 < 20
    ok = run_tree([sys.executable, "-c", "print('hi')"], timeout=20)
    assert ok.returncode == 0 and ok.stdout.strip() == "hi"
    fb = format_feedback("B", {"diagnostics": []}, {"built": False, "hang": True, "failed": [], "compile_errors": []})
    assert "did not finish" in fb
    # ===================== v5 checks =====================
    # skeleton: methods throw, constructors get bodies, interfaces untouched, multi-line ctor joined
    con = ("## API\n```csharp\nnamespace Imu.Core;\npublic interface IFoo : IDisposable\n{\n    int Get();\n}\n"
           "public sealed class Bar : IDisposable\n{\n    public Bar(IFoo foo,\n               int n = 2);\n"
           "    public int Count { get; }\n    public void Tick(TimeSpan now);   // note\n"
           "    public static int Parse(string s);\n    public void Dispose();\n}\n```\n")
    sk = make_skeleton(con)
    assert "int Get();" in sk and "public Bar(IFoo foo, int n = 2) { }" in sk
    assert "public void Tick(TimeSpan now) => throw new NotImplementedException(); // note" in sk
    assert "public static int Parse(string s) => throw new NotImplementedException();" in sk
    assert "public void Dispose() { }" in sk and sk.startswith("using System;")
    try:
        make_skeleton("no code here"); raise AssertionError("skeleton without code must raise")
    except ValueError:
        pass
    # prompts with skeleton: A and B still differ only by the example-tests block
    a3 = build_initial_prompt("A", "SPEC", "CONTRACT", "TESTS", "FR6-FR8", "PROVIDED", "SKEL")
    b3 = build_initial_prompt("B", "SPEC", "CONTRACT", "TESTS", "FR6-FR8", "PROVIDED", "SKEL")
    assert SKELETON_HEADING in a3 and "SKEL" in a3 and b3.replace(block, "") == a3
    assert build_initial_prompt("A", "S", "C", "T") == build_initial_prompt("A", "S", "C", "T", skeleton=None)
    # patch parsing and application (exact, whitespace-tolerant, failing)
    code0 = "class A\n{\n    int x = 1;\n    void F() { }\n}\n"
    ans = ("text\n<<<<<<< SEARCH\n    int x = 1;\n=======\n    int x = 2;\n>>>>>>> REPLACE\n"
           "<<<<<<< SEARCH\nvoid F() { }\n=======\n    void F() { x++; }\n>>>>>>> REPLACE\n"
           "<<<<<<< SEARCH\n    int missing;\n=======\n    int y;\n>>>>>>> REPLACE\n")
    blocks = parse_patch(ans)
    assert len(blocks) == 3
    new, applied, failed = apply_patch(code0, blocks)
    assert applied == 2 and failed == [3] and "int x = 2;" in new and "void F() { x++; }" in new
    assert parse_patch("```csharp\nclass A {}\n```") == [] and has_code_block("```csharp\nX\n```")
    rp = build_refine_prompt("BASE", "CODE", "FB", "patch")
    assert "<<<<<<< SEARCH" in rp and "complete updated file" not in rp
    assert "complete updated file" in build_refine_prompt("BASE", "CODE", "FB")
    # review parsing
    iss = parse_review('ok\n```json\n[{"line": 3, "severity": "high", "issue": "off by one", "fix": "use >="},'
                       ' {"issue": ""}]\n```')
    assert iss == [{"line": 3, "severity": "high", "issue": "off by one", "fix": "use >="}]
    assert parse_review("```json\n[]\n```") == [] and parse_review("no json") is None
    fb = format_feedback("A", {"diagnostics": []}, None, review=iss, patch_failed=[2])
    assert "off by one" in fb and "could not be applied" in fb and "line 3" in fb
    rv = build_review_prompt("SPEC", "CON", "int a;\nint b;", "PROV", None)
    assert "   1  int a;" in rv and "   2  int b;" in rv and "Example tests" not in rv
    assert "Example tests" in build_review_prompt("SPEC", "CON", "x", None, "TESTS")
    # condition labels and system prompts
    class NS: pass
    ns = NS(); ns.scaffold = "none"; ns.repair = "full"; ns.reasoning_effort = None; ns.review = None
    ns.reasoning_via = "both"
    assert condition_label(ns) == "base" and system_prompt(ns) == SYSTEM_PROMPT
    ns.scaffold, ns.repair, ns.reasoning_effort, ns.review = "skeleton", "patch", "low", "self"
    assert condition_label(ns) == "scaf-skeleton_repair-patch_re-low_review-self"
    assert system_prompt(ns).startswith("Reasoning: low\n") and "code reviewer" in system_prompt(ns, "review")
    ns.reasoning_via = "body"
    assert system_prompt(ns) == SYSTEM_PROMPT
    # OpenAI-compatible: extra body fields, custom system prompt, reasoning length and finish reason
    seen = {}

    class H2(http.server.BaseHTTPRequestHandler):
        def log_message(self, *a):
            pass

        def do_POST(self):
            n = int(self.headers.get("Content-Length", 0)); seen["body"] = json.loads(self.rfile.read(n))
            out = json.dumps({"choices": [{"message": {"content": "```json\n[]\n```", "reasoning": "abcd"},
                                           "finish_reason": "stop"}],
                              "usage": {"prompt_tokens": 5, "completion_tokens": 9}}).encode()
            self.send_response(200); self.send_header("Content-Type", "application/json"); self.end_headers()
            self.wfile.write(out)

    srv2 = http.server.HTTPServer(("127.0.0.1", 0), H2)
    threading.Thread(target=srv2.serve_forever, daemon=True).start()
    try:
        base2 = f"http://127.0.0.1:{srv2.server_address[1]}/v1"
        r2 = call_openai_compat(base2, None, "m", "P", 10, system="SYS", extra_body={"reasoning_effort": "low"})
        assert seen["body"]["reasoning_effort"] == "low" and seen["body"]["messages"][0]["content"] == "SYS"
        assert r2["reasoning_chars"] == 4 and r2["finish_reason"] == "stop" and parse_review(r2["text"]) == []
        ns2 = NS(); ns2.providers = {"loc": (base2, None)}; ns2.cmds = {}; ns2.timeout = 10
        ns2.temperature = None; ns2.max_output_tokens = 64; ns2.sleep = 0; ns2.claude_flag = []
        ns2.reasoning_effort = "high"; ns2.reasoning_via = "both"
        call_model("loc:m", "P", ns2, Path("."), role="review")
        sysmsg = seen["body"]["messages"][0]["content"]
        assert sysmsg.startswith("Reasoning: high") and "code reviewer" in sysmsg
        assert seen["body"]["reasoning_effort"] == "high" and seen["body"]["max_tokens"] == 64
        with tempfile.TemporaryDirectory() as td:
            lp = Path(td) / "calls.jsonl"
            call_with_retry("loc:m", "P", ns2, Path(td), "gen", 0, lp)
            rec = json.loads(lp.read_text().splitlines()[0])
            assert rec["role"] == "gen" and rec["reasoning_chars"] == 4 and rec["output_tokens"] == 9
    finally:
        srv2.shutdown()
    # ===================== v5.1 checks =====================
    sk2 = make_skeleton("```csharp\nnamespace Imu.Core;\npublic interface IP\n{\n    int Get();\n}\n"
                        "public enum St { A, B }\n// opts\npublic sealed class Opt\n{\n    public int N { get; init; } = 2;\n}\n"
                        "// impl\npublic sealed class Mgr : IDisposable\n{\n    public Mgr(IP p);\n"
                        "    public void Tick(TimeSpan now);\n    public void Dispose();\n}\n```")
    types_c, impl_c = split_skeleton(sk2)
    assert "interface IP" in types_c and "enum St" in types_c and "class Opt" in types_c and "// opts" in types_c
    assert "class Mgr" not in types_c and "class Mgr" in impl_c and "// impl" in impl_c
    assert "interface IP" not in impl_c and impl_c.startswith("using System;") and "namespace Imu.Core;" in impl_c
    assert types_c.startswith("using System;") and "namespace Imu.Core;" in types_c
    with tempfile.TemporaryDirectory() as td:
        write_core_project(Path(td) / "c", "// gen\n", None, types_c)
        assert (Path(td) / "c" / CONTRACT_TYPES_FILE).read_text(encoding="utf-8") == types_c
    # v5.2: source context under compiler errors, repeated-answer notice, labels
    dg = {"diagnostics": [{"severity": "error", "code": "CS1503", "file": "ImuCore.cs", "line": 3, "message": "m"},
                          {"severity": "error", "code": "CS1503", "file": "ImuCore.cs", "line": 3, "message": "m2"},
                          {"severity": "warning", "code": "CS8602", "file": "ImuCore.cs", "line": 1, "message": "w"}]}
    src5 = "a\nb\n_x = Math.Min(t, u);\nd\ne\n"
    fc = format_feedback("A", dg, None, code=src5, context=True, repeated=True)
    assert ">   3  _x = Math.Min(t, u);" in fc and "     2  b" in fc and "     4  d" in fc
    assert fc.count("Source around line 3") == 1 and "repeated the previous code" in fc and "    1  a" not in fc
    fp = format_feedback("A", dg, None, code=src5)
    assert "Source around" not in fp and "repeated" not in fp
    ns3 = NS(); ns3.scaffold = "none"; ns3.repair = "full"; ns3.reasoning_effort = None; ns3.review = None
    ns3.feedback = "context"; ns3.temperature = 0.7
    assert condition_label(ns3) == "fb-context_t-0.7"
    ns3.feedback = "plain"; ns3.temperature = None
    assert condition_label(ns3) == "base"
    # v5.3: failing-test source, per-role effort, labels
    pts = ("// ===== P.cs =====\nusing Xunit;\npublic class PublicTests\n{\n    [Fact]\n"
           "    public void HappyPath_X()\n    {\n        var m = 1;\n        Assert.Equal(1, m);\n    }\n\n"
           "    [Fact]\n    public void C1_Y()\n    {\n        if (true) { Assert.True(true); }\n    }\n}\n")
    s1 = test_source(pts, "Imu.Tests.Exp2.PublicTests.C1_Y")
    assert s1.strip().startswith("[Fact]") and "public void C1_Y()" in s1 and s1.rstrip().endswith("}") and "HappyPath" not in s1
    assert "Assert.True(true); }" in s1 and test_source(pts, "Nope") is None
    pubf = {"built": True, "total": 2, "failed": [{"name": "N.PublicTests.C1_Y", "message": "boom"}]}
    fbx = format_feedback("B", {"diagnostics": []}, pubf, context=True, public_tests=pts)
    assert "Source of failing test C1_Y" in fbx and "Assert.True(true)" in fbx
    assert "Source of failing test" not in format_feedback("B", {"diagnostics": []}, pubf, public_tests=pts)
    ns4 = NS(); ns4.reasoning_effort = "medium"; ns4.review_effort = "low"; ns4.reasoning_via = "both"
    assert effort_for(ns4, "gen") == "medium" and effort_for(ns4, "review") == "low"
    assert system_prompt(ns4, "review").startswith("Reasoning: low") and system_prompt(ns4).startswith("Reasoning: medium")
    ns3.samples = 3; ns3.review_effort = "low"; ns3.temperature = 0.7
    assert condition_label(ns3) == "n-3_rev-re-low_t-0.7"
    fbt = format_feedback("A", {"diagnostics": []}, None, empty=True, truncated=True)
    assert "cut off" in fbt
    # v5.4: diagnostic hints, stall signature, round selection, labels
    dh = {"diagnostics": [{"severity": "error", "code": "CS1503", "file": "ImuCore.cs", "line": 3,
                           "message": "Argument 1: cannot convert from 'System.TimeSpan' to 'byte'"},
                          {"severity": "error", "code": "CS1503", "file": "ImuCore.cs", "line": 3,
                           "message": "Argument 2: cannot convert from 'System.TimeSpan' to 'byte'"}]}
    fh = format_feedback("A", dh, None, code=src5, hints=True)
    assert fh.count("no TimeSpan or DateTime overload") == 1 and "Notes on these diagnostics" in fh
    assert "Notes on" not in format_feedback("A", dh, None, code=src5)
    assert diag_hints(dh["diagnostics"], "a\nb\nx = Foo(t);\n") == []      # line does not match: no note
    d103 = [{"severity": "error", "code": "CS0103", "file": "ImuCore.cs", "line": 1,
             "message": "The name '_w' does not exist in the current context"}]
    assert len(diag_hints(d103 * 3, "x")) == 1
    b1 = {"ok": False, "diagnostics": dh["diagnostics"]}
    b2 = {"ok": False, "diagnostics": [dict(x, line=9) for x in dh["diagnostics"]]}
    assert failure_signature(b1, None) == failure_signature(b2, None)          # line numbers ignored
    p1 = {"built": True, "failed": [{"name": "T.a"}, {"name": "T.b"}]}
    p2 = {"built": True, "failed": [{"name": "T.a"}]}
    assert failure_signature({"ok": True}, p1) != failure_signature({"ok": True}, p2)
    rr = [{"build_ok": True, "public_passed": 5, "errors": 0}, {"build_ok": True, "public_passed": 2, "errors": 0},
          {"build_ok": False, "public_passed": None, "errors": 3}]
    assert select_round("B", rr) == 0 and select_round("A", rr) == 1
    rr.append({"build_ok": True, "public_passed": 5, "errors": 0})
    assert select_round("B", rr) == 3                                          # tie -> later round
    ns5 = NS(); ns5.feedback = "context"; ns5.diag_hints = True; ns5.restart_on_stall = True; ns5.select = "best"
    assert condition_label(ns5) == "fb-context_hints2_restart_sel-best"
    ns5.attempts = 2
    assert condition_label(ns5).endswith("_att-2")
    # v5.5: hint table v2, tool-call feedback, attempt choice
    d246 = [{"severity": "error", "code": "CS0246", "file": "ImuCore.cs", "line": 1,
             "message": "The type or namespace name 'IOException' could not be found (are you missing a using directive?)"}]
    assert "System.IO" in diag_hints(d246, "x")[0]
    d246b = [dict(d246[0], message="The type or namespace name 'IImuLink' could not be found")]
    assert "contract" in diag_hints(d246b, "x")[0]
    d070 = [{"severity": "error", "code": "CS0070", "file": "ImuCore.cs", "line": 1,
             "message": "The event 'PacketAssembler.PacketReceived' can only appear on the left hand side of += or -="}]
    assert "subscribe" in diag_hints(d070, "x")[0]
    ft = format_feedback("B", {"diagnostics": []}, None, empty=True, tool_call=True)
    assert "No tools are available" in ft and "contained no code" not in ft
    assert attempt_passed("B", {"final_build_ok": True, "public_pass_rate": 1.0})
    assert not attempt_passed("B", {"final_build_ok": True, "public_pass_rate": 5 / 6})
    assert attempt_passed("A", {"final_build_ok": True, "public_pass_rate": None})
    print("self-test OK")


if __name__ == "__main__":
    main()
