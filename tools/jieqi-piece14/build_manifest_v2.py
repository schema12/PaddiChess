# -*- coding: utf-8 -*-
"""Generate NEW split manifest (v2) with C001/C002 as Val, B013/B014/C003 as Test.

Rules (UNCHANGED from v1):
  - split boundary by GameId; never split a game across sets.
  - within a split, keep one representative per identical CropSHA256.
  - v2 quality exclusions (5 anomaly samples) still excluded.
  - holdout B012/B015 excluded entirely (no copy, no augmentation).
  - no sample duplication, no cross-game reuse.
Writes NEW files only; does not touch existing dataset_manifest.csv / bundle.
"""
import csv, json
from collections import defaultdict, Counter
from pathlib import Path

D = Path('F:/dev/PaddiChess/05_14类棋子分类/dataset')
REP = Path('F:/dev/PaddiChess/05_14类棋子分类/reports')
AUD = Path('F:/dev/PaddiChess/03_Web16训练结果/reports/16类专项审计')
CM = json.load(open('F:/dev/jieqi-piece-classifier/class_map.json', encoding='utf-8'))
ORDER = CM['classes']

OLD_VAL = {'A008', 'B007'}
OLD_TEST = {'A002', 'A006', 'A007'}
NEW_VAL = {'C001', 'C002'}
NEW_TEST = {'B013', 'B014', 'C003'}
HOLDOUT = {'g012', 'g015'}

frames = json.load(open(AUD / 'frames.json', encoding='utf-8'))
game2split = {}
for fr in frames:
    g = fr['game']
    if g in HOLDOUT:
        game2split[g] = 'holdout'
    elif g in NEW_VAL:
        game2split[g] = 'val'
    elif g in NEW_TEST:
        game2split[g] = 'test'
    elif g in OLD_VAL or g in OLD_TEST:
        game2split[g] = 'train'          # old val/test games move to train
    else:
        game2split[g] = 'train'          # rest of original train stays

# sanity: disjoint and all games covered
assert not (NEW_VAL & NEW_TEST)
assert not ((NEW_VAL | NEW_TEST) & (OLD_VAL | OLD_TEST)), 'new val/test must come from original train'
games_all = set(game2split)
print('games total', len(games_all), Counter(game2split.values()))

samples = list(csv.DictReader(open(D / 'samples.csv', encoding='utf-8-sig')))
# v2 quality exclusions from anomaly list
excl_ids = set(r['SampleId'] for r in csv.DictReader(open(REP / 'anomaly_samples.csv', encoding='utf-8-sig')))

# dedup: one per (NEW split, CropSHA256)
seen = {}
rows = []
for r in samples:
    g = r['GameId']
    sp = game2split.get(g)
    if sp is None or sp == 'holdout':
        continue
    if r['SampleId'] in excl_ids:
        continue
    key = (sp, r['CropSHA256'])
    if key in seen:
        continue
    seen[key] = r['SampleId']
    x = dict(r)
    x['Split_v2'] = sp
    x['InManifest_v2'] = '1'
    rows.append(x)

# write new manifest (new filename; old untouched)
fields = list(rows[0].keys())
out = D / 'dataset_manifest_v2.csv'
with open(out, 'w', newline='', encoding='utf-8-sig') as fh:
    w = csv.DictWriter(fh, fieldnames=fields); w.writeheader(); w.writerows(rows)

cnt = defaultdict(Counter)
frames_cnt = defaultdict(set)
for r in rows:
    cnt[r['Split_v2']][r['Class']] += 1
    frames_cnt[r['Split_v2']].add(r['FrameId'])
print('v2 samples', len(rows))
for sp in ('train', 'val', 'test'):
    print(sp, 'frames', len(frames_cnt[sp]), 'samples', sum(cnt[sp].values()))
    print('  ', {c: cnt[sp][c] for c in ORDER})

# verify every class present in each split
missing = {sp: [c for c in ORDER if cnt[sp][c] == 0] for sp in ('val', 'test')}
print('missing classes val:', missing['val'], 'test:', missing['test'])
# verify no game cross split
gsp = defaultdict(set)
for r in rows:
    gsp[r['GameId']].add(r['Split_v2'])
leak = {g: s for g, s in gsp.items() if len(s) > 1}
print('game cross-split leaks:', leak)

json.dump({
    'val_games': sorted(NEW_VAL), 'test_games': sorted(NEW_TEST),
    'frames': {sp: len(frames_cnt[sp]) for sp in ('train','val','test')},
    'counts': {sp: {c: cnt[sp][c] for c in ORDER} for sp in ('train','val','test')},
    'excluded_quality': sorted(excl_ids), 'missing_val': missing['val'], 'missing_test': missing['test'],
    'game_leak': leak,
}, open(REP / 'v2_split_summary.json', 'w', encoding='utf-8'), ensure_ascii=False, indent=2)
