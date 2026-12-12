# -*- coding: utf-8 -*-
"""Supplementary audit: extraction coverage, category scarcity, split reasoning.
READ-ONLY: does not modify any existing dataset, manifest, bundle, or report.
"""
import csv, json
from collections import defaultdict, Counter
from pathlib import Path

ROOT = Path('F:/dev/PaddiChess/05_14类棋子分类')
DATA = ROOT / 'dataset'
REP = ROOT / 'reports'
OUT = ROOT / 'reports'  # supplementary report artifacts go to a NEW subdir
SUP = REP / 'supplementary_audit'
SUP.mkdir(parents=True, exist_ok=True)
AUD = Path('F:/dev/PaddiChess/03_Web16训练结果/reports/16类专项审计')

ORDER = list('RNBACKP') + list('rnbakcp')
ALLCLS = '.xKABNRCPkabnrcp'
CLASSSET = set(ORDER)

frames = json.load(open(AUD / 'frames.json', encoding='utf-8'))
by_file = {f['file']: f for f in frames}
samples = list(csv.DictReader(open(DATA / 'samples.csv', encoding='utf-8-sig')))
manifest = list(csv.DictReader(open(DATA / 'dataset_manifest.csv', encoding='utf-8-sig')))
anomaly = list(csv.DictReader(open(REP / 'anomaly_samples.csv', encoding='utf-8-sig')))

# ---------- 1. full 14-class statistics ----------
raw_cnt = Counter(r['Class'] for r in samples)
# dedup: InDedupManifest==1 (already excludes holdout+low quality+anomaly via v2)
dedup_cnt = Counter(m['Class'] for m in manifest if m['InDedupManifest'] == '1' and m['Split'] != 'holdout')
excl_cnt = Counter(m['Class'] for m in manifest if m['InDedupManifest'] != '1' or m['Split'] == 'holdout')
# split counts from manifest (final, post-exclusion)
split_cnt = defaultdict(Counter)
for m in manifest:
    if m['InDedupManifest'] == '1' and m['Split'] != 'holdout':
        split_cnt[m['Split']][m['Class']] += 1

# holdout separate
hold_cnt = Counter(m['Class'] for m in manifest if m['Split'] == 'holdout')
# exclusion reason breakdown
excl_reason = Counter()
for a in anomaly:
    for rr in a['exclude_reasons'].split('|'):
        excl_reason[rr] += 1

stat_rows = []
for c in ORDER:
    stat_rows.append([
        c, raw_cnt[c], dedup_cnt[c], excl_cnt[c],
        split_cnt['train'][c], split_cnt['val'][c], split_cnt['test'][c],
        dedup_cnt[c] + hold_cnt[c], hold_cnt[c],
    ])
with open(SUP / 'stats_14classes.csv', 'w', newline='', encoding='utf-8-sig') as fh:
    w = csv.writer(fh)
    w.writerow(['class','raw_crops','after_dedup','excluded','train','val','test','all_split_sum','holdout'])
    w.writerows(stat_rows)

print('=== 14-class stats (raw/dedup/excl/train/val/test/all/holdout) ===')
for r in stat_rows:
    print(' ', r)
print('exclusion reasons:', dict(excl_reason))
print('holdout by class:', dict(hold_cnt))

# ---------- 2. per-frame extraction coverage ----------
# group samples by FrameId
samples_by_frame = defaultdict(list)
for r in samples:
    samples_by_frame[Path(r['FrameId']).stem if r['FrameId'].endswith('.png') else r['FrameId']].append(r)

coverage_rows = []
missing_rows = []
frame_class_games = defaultdict(set)  # class -> games where it appears (all splits)
for fr in frames:
    cells = fr['cells']
    expect = Counter(ALLCLS[ci] for ci in cells if ALLCLS[ci] in CLASSSET)
    fkey = Path(fr['file']).stem
    got = Counter(r['Class'] for r in samples_by_frame.get(fkey, []))
    # per-cell check: which model cell indices should have crops but don't
    got_cells = set()
    for r in samples_by_frame.get(fkey, []):
        got_cells.add(int(r['ModelCellIndex']))
    missing_cells = []
    for i, ci in enumerate(cells):
        c = ALLCLS[ci]
        if c in CLASSSET and i not in got_cells:
            missing_cells.append((i, c))
    # dark / empty counts for context
    dark = sum(1 for ci in cells if ALLCLS[ci] == 'x')
    empty = sum(1 for ci in cells if ALLCLS[ci] == '.')
    exp_total = sum(expect.values())
    got_total = sum(got.values())
    coverage_rows.append([
        fr['split'], fr['game'], fr['file'], fr['top_side'],
        exp_total, got_total, dark, empty,
        len(missing_cells),
        '|'.join(f'{i}:{c}' for i, c in missing_cells[:20]),
    ])
    for i, c in missing_cells:
        missing_rows.append([fr['split'], fr['game'], fr['file'], i, c, fr['top_side']])
    for c in expect:
        frame_class_games[c].add((fr['game'], fr['split']))

with open(SUP / 'per_frame_coverage.csv', 'w', newline='', encoding='utf-8-sig') as fh:
    w = csv.writer(fh)
    w.writerow(['split','game','file','top_side','fen_bright_pieces','crops_generated','dark_x','empty','missing_count','missing_cells'])
    w.writerows(coverage_rows)
with open(SUP / 'missing_extraction.csv', 'w', newline='', encoding='utf-8-sig') as fh:
    w = csv.writer(fh)
    w.writerow(['split','game','file','cell_index','class','top_side'])
    w.writerows(missing_rows)

exp_sum = sum(r[4] for r in coverage_rows)
got_sum = sum(r[5] for r in coverage_rows)
print(f'\n=== extraction coverage ===')
print(f'FEN bright pieces total = {exp_sum}, crops generated = {got_sum}, missing = {len(missing_rows)}')
print('frames with any missing:', sum(1 for r in coverage_rows if r[8] > 0))

# ---------- 3. per-class game distribution ----------
game_rows = []
for c in ORDER:
    games = defaultdict(Counter)
    for fr in frames:
        n = sum(1 for ci in fr['cells'] if ALLCLS[ci] == c)
        if n:
            games[fr['split']][fr['game']] += n
    game_rows.append([c] + [
        '|'.join(f'{g}:{n}' for g, n in sorted(games[sp].items()))
        for sp in ('train','val','test')
    ] + [
        len(games['train']), len(games['val']), len(games['test'])
    ])
with open(SUP / 'class_game_distribution.csv', 'w', newline='', encoding='utf-8-sig') as fh:
    w = csv.writer(fh)
    w.writerow(['class','train_games','val_games','test_games','n_train_games','n_val_games','n_test_games'])
    w.writerows(game_rows)
print('\n=== class game distribution (n games with class) ===')
for r in game_rows:
    print(f'  {r[0]}: train={r[4]} val={r[5]} test={r[6]}')

json.dump({
    'stats_14classes': stat_rows,
    'extraction': {'fen_bright_total': exp_sum, 'crops_generated': got_sum,
                   'missing': len(missing_rows),
                   'frames_with_missing': sum(1 for r in coverage_rows if r[8] > 0)},
    'exclusion_reasons': dict(excl_reason),
    'holdout_by_class': dict(hold_cnt),
}, open(SUP / 'supplementary_summary.json', 'w', encoding='utf-8'), ensure_ascii=False, indent=2)
