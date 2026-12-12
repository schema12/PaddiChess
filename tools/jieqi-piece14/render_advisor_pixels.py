# -*- coding: utf-8 -*-
"""Pixel-level zoom of selected samples (local, read-only), nearest-neighbour x8.

Each tile: sample id tail, game/frame/cell, crop size, and for reference the
class. Used to tell apart "different piece skin" from "blur / scale / overlay".
"""
import csv
import sys
from pathlib import Path

from PIL import Image, ImageDraw

MAN = Path('F:/dev/PaddiChess/05_14类棋子分类/dataset/dataset_manifest_v2.csv')
OUT = Path('F:/dev/jieqi-piece-classifier_v2/exp_r1/analysis')
rows = {r['SampleId']: r for r in csv.DictReader(open(MAN, encoding='utf-8-sig'))}

Z = 7
IDS = [
    # same game A001: low-confidence advisor vs high-confidence advisor
    ('train_A001_SnowShot_2026-11-30_23-49-17_s22_a', '0.59'),
    ('train_A001_SnowShot_2026-11-30_23-54-12_s05_a', '0.98'),
    # same frame B001 012223: the two black advisors
    ('train_B001_QQ20261202-012223_s40_a', '0.73'),
    ('train_B001_QQ20261202-012223_s44_a', '0.99'),
    # test errors
    ('train_B013_QQ20261202-142428_s64_a', '0.52->p'),
    ('train_B014_QQ20261202-143235_s26_a', '0.60->p'),
    ('train_C003_SnowShot_2026-12-02_20-51-21_s88_a', '0.52->p'),
    ('test_A002_SnowShot_2026-12-01_02-25-11_s07_a', '0.46->p'),
]


def crop_size(r):
    x0, y0, x1, y1 = [int(v) for v in r['CropBox'].split(',')]
    return x1 - x0, y1 - y0


tiles = []
for sid, conf in IDS:
    r = rows[sid]
    raw = Image.open(r['RawCropPath']).convert('RGB')
    w, h = crop_size(r)
    im = raw.resize((w * Z, h * Z), Image.NEAREST)
    T = max(t[1].size[0] for t in tiles) if tiles else 0
    tiles.append((r, im, conf, (w, h)))
TW = max(t[1].size[0] for t in tiles)
TH = max(t[1].size[1] for t in tiles)
cols = 4
W, H = TW * cols, (TH + 44) * 2
sheet = Image.new('RGB', (W, H), 'white')
d = ImageDraw.Draw(sheet)
for i, (r, im, conf, (w, h)) in enumerate(tiles):
    cx, cy = (i % cols) * TW, (i // cols) * (TH + 44)
    sheet.paste(im, (cx + (TW - im.size[0]) // 2, cy + 20))
    fr = r['FrameId'].replace('SnowShot_', '').replace('QQ', 'QQ')
    d.text((cx + 3, cy + 2), '%s %s  cell r%sc%s  %dx%d  conf %s' % (r['GameId'], fr[-19:], r['BoardRow'], r['BoardCol'], w, h, conf), fill='black')
    d.text((cx + 3, cy + TH + 24), 'game %s  top_side %s' % (r['GameId'], r['top_side']), fill='black')
sheet.save(OUT / 'advisor_pixel_zoom.png')
print('saved', OUT / 'advisor_pixel_zoom.png', sheet.size)
for r, _, conf, wh in tiles:
    print(r['SampleId'], wh, 'top', r['top_side'], 'conf', conf, 'src', Path(r['SourceImage']).name)
