# -*- coding: utf-8 -*-
"""Build deduplicated training manifests.

Policy:
  - Splits always follow GameId boundary (never split one game across train/val/test).
  - Within a split, collapse identical CropSHA256 to one representative.
  - For cross-split identical hashes (identical printed glyphs appearing in different
    games, e.g. K/k/p), keep them but flag in duplicate_report; do NOT move game data.
  - Holdout (B012/B015) is excluded entirely from the Colab bundle.
"""
import csv, json
from collections import defaultdict
from pathlib import Path

ROOT = Path('F:/dev/PaddiChess/05_14类棋子分类')
DATA = ROOT / 'dataset'
REP = ROOT / 'reports'
rows = list(csv.DictReader(open(DATA / 'samples.csv', encoding='utf-8-sig')))

# Exclude low-quality crops (partially occluded pieces) from Colab manifest
suspects = set()
sq = REP / 'low_quality_suspects.csv'
if sq.exists():
    for x in csv.DictReader(open(sq, encoding='utf-8-sig')):
        suspects.add(x['SampleId'])

FIELDS = list(rows[0].keys())

# representative per (split, hash): first sample
seen = {}
dedup = []
for r in rows:
    if r['Split'] == 'holdout' or r['SampleId'] in suspects:
        continue
    key = (r['Split'], r['CropSHA256'])
    if key in seen:
        continue
    seen[key] = r['SampleId']
    dedup.append(r)

# per split class counts
from collections import Counter
cnt = defaultdict(Counter)
for r in dedup:
    cnt[r['Split']][r['Class']] += 1

ORDER = list('RNBACKP') + list('rnbakcp')
with open(DATA / 'dataset_manifest.csv', 'w', newline='', encoding='utf-8-sig') as fh:
    w = csv.DictWriter(fh, fieldnames=FIELDS + ['InDedupManifest'])
    w.writeheader()
    for r in rows:
        r2 = dict(r)
        r2['InDedupManifest'] = '1' if (r['SampleId'] in seen.values() and r['Split'] != 'holdout' and r['SampleId'] not in suspects) else '0'
        w.writerow(r2)

summary = {}
for sp in ('train', 'val', 'test'):
    summary[sp] = {c: cnt[sp].get(c, 0) for c in ORDER}
    summary[sp]['_total'] = sum(cnt[sp].values())
(REP / 'dedup_manifest_summary.json').write_text(
    json.dumps(summary, ensure_ascii=False, indent=2), encoding='utf-8')
print('dedup samples', len(dedup))
for sp in ('train', 'val', 'test'):
    print(sp, summary[sp]['_total'])
    print('  ', {c: summary[sp][c] for c in ORDER})
