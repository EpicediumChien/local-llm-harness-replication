# Replication package: Harness-level interventions for local LLMs in test-first C# code generation

This package accompanies the article "Making Air-Gapped Code Assistants Usable: An Empirical Study of
Harness-Level Interventions for Local Large Language Models in Test-First Code Generation"
(H.-H. Chien and W.-H. Chen, submitted to IEEE Access).

## Contents

| Folder | What it holds |
|---|---|
| `harness/` | Experiment harness (`run_experiment.py`, v5.5), review scorer, `summarize.py`, figure script, change log and run commands |
| `benchmark/` | Requirement, API contract, existing code, public tests, fakes and the 33 hidden tests (C# / .NET) |
| `results/study2_exp2/` | `results.jsonl` (one record per run), and for every run the prompts, model answers, build logs and final code |

Absolute paths in logs were replaced by `<HARNESS>`, `<TESTSUITE>`, `<RESULTS>` and `<HOME>`.
The user and computer names in the `.trx` files were replaced by `<USER>` and `<COMPUTER>`.

## Environment used

- Laptop: NVIDIA GeForce RTX 4060 Laptop GPU (8 GB), 32 GB RAM, CPU: Intel Core i7-14700HX, Windows 11 Pro 26H2
- .NET runtime 10.0.15 (recorded in the test logs), target framework `net10.0`; the exact SDK version was not recorded
- Ollama 0.40.15
  - `gpt-oss-20b-16k` / `gpt-oss-20b-32k`: gpt-oss:20b (MXFP4), `num_ctx` 16384 / 32768, temperature 1 (model default)
  - `qwen2.5-coder-14b-16k`: Qwen2.5-Coder-14B-Instruct (Q4_K_M), `num_ctx` 16384, temperature 0.8 (Ollama default)
- Python 3.13.1, standard library only

## Reproduce the summary table and figure

```
python harness/summarize.py results/study2_exp2/results.jsonl --branch B
python harness/fig.py results/study2_exp2/results.jsonl
```

## Re-run an experiment

See `harness/RUN_v5_5.md` for the exact commands of every condition (create the Ollama models first,
see the article, Section III-B).

## License

- Code (`harness/`, `benchmark/`): MIT, see `LICENSE`
- Data and results (`results/`): CC BY 4.0, see `LICENSE-DATA`
