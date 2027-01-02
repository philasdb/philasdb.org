"""Compares the token ids the .NET embedder produced (<name>.tokens.json from PhilaSDB.Bible.ModelEval) with
the model's reference tokenizer (its tokenizer.json, run by Hugging Face's tokenizers library). A mismatch
means the embedder feeds the model different input than it was trained on, which quietly hurts quality.

Usage: python eval/check_tokens.py <tokens.json> <tokenizer.json> <out.json>
"""
import json
import sys

from tokenizers import Tokenizer

tokens_path, tokenizer_path, out_path = sys.argv[1:4]
samples = json.load(open(tokens_path, encoding="utf-8"))
tokenizer = Tokenizer.from_file(tokenizer_path)
tokenizer.no_truncation()
tokenizer.no_padding()

mismatches = []
for sample in samples:
    expected = tokenizer.encode(sample["text"], add_special_tokens=True).ids
    if expected != sample["ids"]:
        mismatches.append({"text": sample["text"], "dotnet": sample["ids"][:40], "reference": expected[:40]})

result = {"samples": len(samples), "mismatches": len(mismatches), "examples": mismatches[:3]}
json.dump(result, open(out_path, "w", encoding="utf-8"), indent=2)
print(f"Tokenizer check: {len(samples) - len(mismatches)}/{len(samples)} samples match the reference tokenizer")
for m in mismatches[:3]:
    print(f"  {m['text'][:70]!r}\n    dotnet:    {m['dotnet']}\n    reference: {m['reference']}")
