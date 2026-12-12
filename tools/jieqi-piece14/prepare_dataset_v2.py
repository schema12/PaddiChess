# -*- coding: utf-8 -*-
"""Populate NEW v2 dataset dirs from dataset_manifest_v2.csv.
Writes to F:/dev/jieqi-piece-classifier_v2/ so v1 is untouched.
Uses red_X/black_x dirs (Windows case-insensitive safe).
"""
import csv, json, shutil
from collections import defaultdict
from pathlib import Path

SRC = Path('F:/dev/PaddiChess/05_14类棋子分类/dataset')
MAN = SRC / 'dataset_manifest_v2.csv'
PROJ = Path('F:/dev/jieqi-piece-classifier_v2')
CM = json.load(open('F:/dev/jieqi-piece-classifier/class_map.json', encoding='utf-8'))
CLASSES = CM['classes']; DIR = CM['class_to_dir']

for sp in ('train', 'val', 'test'):
    for c in CLASSES:
        dd = PROJ / 'dataset' / sp / DIR[c]
        dd.mkdir(parents=True, exist_ok=True)
        for f in dd.glob('*'):
            if f.is_file():
                f.unlink()

rows = list(csv.DictReader(open(MAN, encoding='utf-8-sig')))
cnt = defaultdict(lambda: defaultdict(int))
for r in rows:
    if r['InManifest_v2'] != '1':
        continue
    sp, c = r['Split_v2'], r['Class']
    if sp not in ('train','val','test') or c not in CLASSES:
        continue
    dst = PROJ / 'dataset' / sp / DIR[c] / (r['SampleId'] + '.png')
    shutil.copy2(r['ModelInputPath'], dst)
    cnt[sp][c] += 1

cfg = {
    'manifest': str(MAN), 'version': 'v2',
    'split_counts': {sp: {c: cnt[sp][c] for c in CLASSES} for sp in ('train','val','test')},
    'val_games': ['C001','C002'], 'test_games': ['B013','B014','C003'],
    'holdout_excluded': True, 'input_size': 64,
    'classes': CLASSES, 'class_to_dir': DIR,
}
json.dump(cfg, open(PROJ / 'dataset_config.json','w',encoding='utf-8'), ensure_ascii=False, indent=2)
for sp in ('train','val','test'):
    print(sp, sum(cnt[sp].values()), {c:cnt[sp][c] for c in CLASSES})
