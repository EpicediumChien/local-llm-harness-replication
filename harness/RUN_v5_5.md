# Runs for harness v5.5 (Windows, from <HARNESS>)

Self-test first:   python run_experiment.py --self-test     (should print "self-test OK")

    set COMMON=--repo <TESTSUITE> --experiment 2 --contract-mode signatures --branches B --reps 5 --score-every-round --timeout 1800 --out <RESULTS>

## 1. gpt-oss 32K: context feedback + 2 attempts (about 2-3 h)
    python run_experiment.py %COMMON% --models ollama:gpt-oss-20b-32k --max-output-tokens 28000 --feedback context --attempts 2

## 2. Qwen: provided types + context + t0.7 + hints v2 + 2 attempts (about 1.5 h)
    python run_experiment.py %COMMON% --models ollama:qwen2.5-coder-14b-16k --max-output-tokens 8192 --scaffold provided-types --feedback context --temperature 0.7 --diag-hints --attempts 2

## 3. (optional, to separate the two v5.5 changes for Qwen) hints v2 without attempts (about 1 h)
    python run_experiment.py %COMMON% --models ollama:qwen2.5-coder-14b-16k --max-output-tokens 8192 --scaffold provided-types --feedback context --temperature 0.7 --diag-hints

## 4. (optional) gpt-oss 16K: context feedback + 2 attempts, the cheaper context (about 2 h)
    python run_experiment.py %COMMON% --models ollama:gpt-oss-20b-16k --max-output-tokens 16384 --feedback context --attempts 2

## Summary
    python summarize.py <RESULTS>\results.jsonl --branch B --csv <RESULTS>\summary.csv

New condition labels (hints2, att-2) mean nothing already in results.jsonl is skipped or overwritten.
