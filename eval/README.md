# Embedding model evaluation

Compares embedding models for the app's semantic search on Bible questions, to decide whether to replace
the current model (`data/model.json`).

- `questions.json`: 80 search questions in modern wording, each with the KJV verses that count as finding it
  ("love is patient and kind" → 1 Corinthians 13:4, "Charity suffereth long, and is kind").
- `models/*.json`: candidate models, in the same format as `data/model.json` plus two evaluation-only fields:
  `referenceTokenizer` (the model's `tokenizer.json`, to check our tokenization) and `alsoEvaluateAt`
  (shorter dimensions to score, for Matryoshka models). Candidate files aren't pinned by sha256; the
  evaluation prints each file's hash so a chosen model can be pinned.
- `PhilaSDB.Bible.ModelEval` (Native AOT) embeds all 31,102 KJV verses and each question with a model, and
  reports how often an expected verse is in the top 1, 3 and 10 (hit@k, the app shows 3), the mean
  reciprocal rank, and timings: model load, verses per second, and milliseconds per search query.
- `check_tokens.py` compares our token ids with the model's own tokenizer (Hugging Face `tokenizers`), so a
  tokenizer difference shows up as such instead of as a mysteriously weak model.

## Running

In CI: the **Model evaluation** workflow runs one job per model when anything here changes, or from the
Actions tab; the run's summary page has the comparison table.

Locally (needs Hugging Face access for the model files):

```bash
dotnet publish PhilaSDB.Bible.ModelEval -c Release -r linux-x64 -o .eval-tool
.eval-tool/PhilaSDB.Bible.ModelEval --model eval/models/bge-small-en-v1.5.json   # or data/model.json
python3 eval/summarize.py eval-results
```

## Adopting a model

Copy its file to `data/model.json`, add the `sha256` of each file (printed by the evaluation), and remove the
evaluation-only fields if you like. The data builder refuses unpinned files. CI then rebuilds `bible.db`
with the new model, and the app checks at startup that its model matches the database's.

Bigger models search better but embed each query more slowly on the app's shared-CPU machine, and their
vectors take more space (`dimensions` × 4 bytes × 31,102 verses per translation: 47 MB at 384, 95 MB at 768).
Matryoshka models could be stored at fewer dimensions; `alsoEvaluateAt` shows what that would cost in quality (the app and builder don't truncate vectors yet, so that needs a small setting when a model is adopted).
