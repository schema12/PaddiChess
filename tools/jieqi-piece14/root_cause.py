# -*- coding: utf-8 -*-
"""Root-cause analysis of Val/Test class shortages, using raw FEN presence
per game/split (independent of any crop/exclusion logic)."""
import csv, json
from collections import defaultdict, Counter
from pathlib import Path

ROOT = Path('F:/dev/PaddiChess/05_14类棋子分类')
REP = ROOT / 'reports'
AUD = Path('F:/dev/PaddiChess/03_Web16训练结果/reports/16类专项审计')
SUP = REP / 'supplementary_audit'
ORDER = list('RNBACKP') + list('rnbakcp')
ALLCLS = '.xKABNRCPkabnrcp'
frames = json.load(open(AUD / 'frames.json', encoding='utf-8'))

# raw FEN piece counts per split (before dedup/exclusion)
raw_split = defaultdict(Counter)
raw_split_games = defaultdict(lambda: defaultdict(set))
for fr in frames:
    for ci in fr['cells']:
        c = ALLCLS[ci]
        if c in ORDER:
            raw_split[fr['split']][c] += 1
            raw_split_games[fr['split']][c].add(fr['game'])

# final manifest counts per split
man = list(csv.DictReader(open(ROOT / 'dataset/dataset_manifest.csv', encoding='utf-8-sig')))
final = defaultdict(Counter)
for m in man:
    if m['InDedupManifest'] == '1' and m['Split'] != 'holdout':
        final[m['Split']][m['Class']] += 1

rows = []
for c in ORDER:
    rows.append([c,
        raw_split['train'][c], final['train'][c],
        raw_split['val'][c], final['val'][c],
        raw_split['test'][c], final['test'][c],
        len(raw_split_games['train'][c]), len(raw_split_games['val'][c]), len(raw_split_games['test'][c]),
    ])
with open(SUP / 'raw_fen_vs_final.csv', 'w', newline='', encoding='utf-8-sig') as fh:
    w = csv.writer(fh)
    w.writerow(['class','train_rawFEN','train_final','val_rawFEN','val_final','test_rawFEN','test_final',
                'train_games','val_games','test_games'])
    w.writerows(rows)

print('=== raw FEN presence vs final samples per split ===')
print('cls trFEN trFin vaFEN vaFin teFEN teFin | games tr/va/te')
for r in rows:
    print(f'{r[0]:2s} {r[1]:4d} {r[2]:4d} {r[3]:4d} {r[4]:4d} {r[5]:4d} {r[6]:4d} | {r[7]:2d}/{r[8]:2d}/{r[9]:2d}')

# detail: which games contain C and N and r in val/test
print('\n=== games containing scarce classes in val/test ===')
for c in ['r','N','C']:
    for sp in ('val','test','train'):
        gs = raw_split_games[sp][c]
        if gs:
            print(f'  {c} {sp}: {sorted(gs)}')
        else:
            print(f'  {c} {sp}: NONE')

# holdout FEN presence
hold = Counter()
for fr in frames:
    if fr['split'] == 'holdout':
        for ci in fr['cells']:
            c = ALLCLS[ci]
            if c in ORDER:
                hold[c] += 1
print('\n=== holdout FEN bright pieces (available but reserved) ===')
print(dict(hold))
