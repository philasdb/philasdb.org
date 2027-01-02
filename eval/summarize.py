"""Writes a Markdown comparison of the model evaluation results (<name>.result.json and the optional
<name>.tokencheck.json from each model's job) to stdout.

Usage: python eval/summarize.py <results-dir>
"""
import glob
import json
import os
import sys

results_dir = sys.argv[1]
rows = []
for path in sorted(glob.glob(os.path.join(results_dir, "**", "*.result.json"), recursive=True)):
    r = json.load(open(path, encoding="utf-8"))
    check_path = path.replace(".result.json", ".tokencheck.json")
    tokens = "?"
    if os.path.exists(check_path):
        c = json.load(open(check_path, encoding="utf-8"))
        tokens = "✅" if c["mismatches"] == 0 else f"❌ {c['mismatches']}/{c['samples']} differ"
    for s in r["scores"]:
        rows.append((r, s, tokens))

rows.sort(key=lambda row: (-row[1]["hitAt3"], -row[1]["mrrAt10"]))
n = rows[0][0]["questions"] if rows else 0
print(f"## Embedding models on {n} Bible search questions (KJV)\n")
print("hit@k: share of questions with an expected verse in the top k (the app shows 3). Timings are on the CI runner (4 vCPUs).\n")
print("| Model | Dims | hit@1 | hit@3 | hit@10 | MRR@10 | Query ms (median) | Verses/s | Load ms | Files MB | Tokenizer |")
print("|---|---|---|---|---|---|---|---|---|---|---|")
for r, s, tokens in rows:
    print(f"| {r['name']} | {s['dimensions']} | {s['hitAt1']:.0%} | {s['hitAt3']:.0%} | {s['hitAt10']:.0%} | {s['mrrAt10']:.3f} "
          f"| {r['queryMsMedian']} | {r['versesPerSecond']:.0f} | {r['loadMs']:.0f} | {r['fileMb']:.0f} | {tokens} |")

print("\n### Questions each model missed (no expected verse in the top 3)\n")
for r, s, _ in rows:
    missed = [q["query"] for q in s["questions"] if q["rank"] is None or q["rank"] > 3]
    print(f"- **{r['name']} ({s['dimensions']})**: " + ("; ".join(missed) if missed else "none"))
