# -*- coding: utf-8 -*-
"""Explore GameId-level re-split feasibility (READ-ONLY, proposal only).
Greedy search for a split (val 2 games, test 3 games) covering as many classes
as possible, without reassigning frames within a game.
"""
import json, itertools
from collections import Counter, defaultdict
from pathlib import Path

AUD = Path('F:/dev/PaddiChess/03_Web16训练结果/reports/16类专项审计')
SUP = Path('F:/dev/PaddiChess/05_14类棋子分类/reports/supplementary_audit')
ORDER = list('RNBACKP') + list('rnbakcp')
ALLCLS = '.xKABNRCPkabnrcp'
frames = json.load(open(AUD / 'frames.json', encoding='utf-8'))

# per-game class presence counts and frame counts
games = defaultdict(lambda: {'split': None, 'frames': 0, 'cls': Counter()})
for fr in frames:
    if fr['split'] == 'holdout':
        continue
    g = games[fr['game']]
    g['split'] = fr['split']
    g['frames'] += 1
    for ci in fr['cells']:
        c = ALLCLS[ci]
        if c in ORDER:
            g['cls'][c] += 1

orig = {g: v['split'] for g, v in games.items()}
glist = sorted(games.keys())
print('games:', len(glist), 'orig train/val/test:',
      Counter(orig.values()))

# Constraint: keep holdout B012/B015 out (already excluded).
# Find val(2 games) + test(3 games) subsets maximizing combined class coverage,
# and especially covering r, N, C in both val and test if possible.
SCARCE = ['r', 'N', 'C']
best = []
# search val pairs and test triples among all 25 games (disjoint)
for val in itertools.combinations(glist, 2):
    val_cls = Counter()
    for g in val:
        val_cls.update(games[g]['cls'])
    for test in itertools.combinations([g for g in glist if g not in val], 3):
        test_cls = Counter()
        for g in test:
            test_cls.update(games[g]['cls'])
        # coverage: number of classes present in BOTH val and test
        both = sum(1 for c in ORDER if val_cls[c] > 0 and test_cls[c] > 0)
        scarce_val = sum(1 for c in SCARCE if val_cls[c] > 0)
        scarce_test = sum(1 for c in SCARCE if test_cls[c] > 0)
        min_all = min((val_cls[c] if val_cls[c] else 0) + (test_cls[c] if test_cls[c] else 0) for c in ORDER)
        score = (both, scarce_val + scarce_test, -len(set(val) | set(test)))
        best.append((score, val, test, val_cls, test_cls))
best.sort(reverse=True)

with open(SUP / 'resplit_proposals.txt', 'w', encoding='utf-8') as fh:
    fh.write('GameId-level re-split proposals (READ-ONLY; not applied)\n')
    fh.write('val=2 games, test=3 games; score=(classes_in_both, scarce_rNC_coverage, -games)\n\n')
    for score, val, test, vc, tc in best[:15]:
        fh.write(f'SCORE {score}\n  VAL {val} frames={sum(games[g]["frames"] for g in val)}\n')
        fh.write('    ' + ' '.join(f'{c}:{vc[c]}' for c in ORDER if vc[c]) + '\n')
        fh.write(f'  TEST {test} frames={sum(games[g]["frames"] for g in test)}\n')
        fh.write('    ' + ' '.join(f'{c}:{tc[c]}' for c in ORDER if tc[c]) + '\n')
        fh.write(f'  scarce r/N/C val={[c for c in SCARCE if vc[c]>0]} test={[c for c in SCARCE if tc[c]>0]}\n\n')

print('\n=== TOP 5 re-split proposals ===')
for score, val, test, vc, tc in best[:5]:
    print(f'SCORE={score} VAL={val} TEST={test}')
    print('  both-classes:', [c for c in ORDER if vc[c] and tc[c]])
    print('  scarce r/N/C val:', [c for c in SCARCE if vc[c]], 'test:', [c for c in SCARCE if tc[c]])

# Original split coverage for comparison
ov, ot = Counter(), Counter()
for g, s in orig.items():
    if s == 'val': ov.update(games[g]['cls'])
    if s == 'test': ot.update(games[g]['cls'])
print('\n=== ORIGINAL split coverage ===')
print('VAL games:', [g for g in glist if orig[g]=='val'])
print('  both val&test classes:', [c for c in ORDER if ov[c] and ot[c]])
print('  scarce val:', [c for c in SCARCE if ov[c]], 'test:', [c for c in SCARCE if ot[c]])
