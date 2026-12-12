# -*- coding: utf-8 -*-
"""Add explicit visual-vs-FEN columns to samples.csv.

FEN label = standard class (never modified).
Observed glyph/color = what actually appears in the screenshot (recorded, not inferred).
"""
import csv
from pathlib import Path

ROOT = Path('F:/dev/PaddiChess/05_14类棋子分类')
DATA = ROOT / 'dataset'
CM = json.load(open('F:/dev/jieqi-piece-classifier/class_map.json', encoding='utf-8')) if False else None
import json
CM = json.load(open('F:/dev/jieqi-piece-classifier/class_map.json', encoding='utf-8'))

# Observed glyphs from human inspection of contact sheets:
# red pieces render in red ink; black pieces in black/dark ink.
# R/r both show "車"; N/n both show "馬"; color is the only side discriminator.
OBSERVED = {
    'R': ('車', '红色'), 'N': ('馬', '红色'), 'B': ('相', '红色'), 'A': ('仕', '红色'),
    'K': ('帥', '红色'), 'C': ('炮', '红色'), 'P': ('兵', '红色'),
    'r': ('車', '黑色'), 'n': ('馬', '黑色'), 'b': ('象', '黑色'), 'a': ('士', '黑色'),
    'k': ('將', '黑色'), 'c': ('砲', '黑色'), 'p': ('卒', '黑色'),
}

src = DATA / 'samples.csv'
rows = list(csv.DictReader(open(src, encoding='utf-8-sig')))
new_fields = ['fen_label', 'piece_name', 'observed_glyph', 'observed_color']
fields = list(rows[0].keys()) + [f for f in new_fields if f not in rows[0]]
for r in rows:
    c = r['Class']
    r['fen_label'] = c
    r['piece_name'] = CM['class_to_label'][c]['name']
    r['observed_glyph'], r['observed_color'] = OBSERVED[c]
with open(src, 'w', newline='', encoding='utf-8-sig') as fh:
    w = csv.DictWriter(fh, fieldnames=fields)
    w.writeheader(); w.writerows(rows)
print('updated samples.csv with', len(rows), 'rows; fields added:', new_fields)
