# -*- coding: utf-8 -*-
"""Render context sheets for the round-1 misclassified samples (local, read-only).

For each sample: the 64x64 model input, the original-resolution crop, and the
source screenshot around the cell (5x5 cells) with the cell boxed in red.
Sources are the local v2 manifest; nothing is modified.
"""
import csv
import sys
from pathlib import Path

from PIL import Image, ImageDraw

MAN = Path('F:/dev/PaddiChess/05_14类棋子分类/dataset/dataset_manifest_v2.csv')
OUT = Path('F:/dev/jieqi-piece-classifier_v2/exp_r1/analysis')
OUT.mkdir(parents=True, exist_ok=True)

rows = {r['SampleId']: r for r in csv.DictReader(open(MAN, encoding='utf-8-sig'))}


def context(r, cells=2.5):
    x, y = float(r['BoardCenterX']), float(r['BoardCenterY'])
    x0, y0, x1, y1 = [int(v) for v in r['CropBox'].split(',')]
    spacing = (x1 - x0) / (2 * 0.52)
    im = Image.open(r['SourceImage']).convert('RGB')
    box = (int(x - cells * spacing), int(y - cells * spacing), int(x + cells * spacing), int(y + cells * spacing))
    return im.crop(box), spacing


def sheet(ids, title, path, size=230):
    tiles = []
    for sid in ids:
        r = rows[sid]
        ctx, spacing = context(r)
        ctx = ctx.resize((size, size), Image.LANCZOS)
        d = ImageDraw.Draw(ctx)
        half = size / (2 * 2.5) * 0.52          # crop radius as a fraction of the 5x5 window
        c = size / 2
        d.rectangle([c - half, c - half, c + half, c + half], outline='red', width=3)
        mi = Image.open(r['ModelInputPath']).convert('RGB').resize((size, size), Image.BILINEAR)
        raw = Image.open(r['RawCropPath']).convert('RGB').resize((size, size), Image.LANCZOS)
        tiles.append((r, mi, raw, ctx, spacing))
    W, H = size * 3, (size + 16) * len(tiles) + 18
    im = Image.new('RGB', (W, H), 'white')
    d = ImageDraw.Draw(im)
    d.text((4, 3), title, fill='black')
    for i, (r, mi, raw, ctx, spacing) in enumerate(tiles):
        y = 18 + i * (size + 16)
        im.paste(mi, (0, y)); im.paste(raw, (size, y)); im.paste(ctx, (2 * size, y))
        d.text((4, y + size + 2), 'true %s  pred %s | %s | cell %s row%s col%s | crop %s px | spacing %.1f px' % (
            sys.argv[1] if False else '', '', '', '', '', '', '', spacing), fill='black')
    im.save(path)
    return tiles


if __name__ == '__main__':
    test_errors = [
        ('train_B013_QQ20261202-142428_s64_a', 'a', 'p', 0.5181),
        ('train_B014_QQ20261202-143235_s26_a', 'a', 'p', 0.6024),
        ('train_C003_SnowShot_2026-12-02_20-51-21_s88_a', 'a', 'p', 0.5233),
        ('train_B014_QQ20261202-143313_s47_B', 'B', 'R', 0.7812),
    ]
    train_errors = [
        ('test_A002_SnowShot_2026-12-01_02-22-05_s07_a', 'a', 'p', 0.6035),
        ('test_A002_SnowShot_2026-12-01_02-24-02_s07_a', 'a', 'p', 0.5302),
        ('test_A006_SnowShot_2026-12-01_15-29-33_s24_a', 'a', 'p', 0.4937),
        ('val_A008_SnowShot_2026-12-01_18-31-27_s38_a', 'a', 'p', 0.5317),
        ('train_B003_QQ20261202-015913_s03_k', 'k', 'n', 0.3692),
    ]

    def render(items, title, path):
        size = 230
        W, H = size * 3, (size + 18) * len(items) + 20
        im = Image.new('RGB', (W, H), 'white')
        d = ImageDraw.Draw(im)
        d.text((4, 4), title + '   [model input | original crop | source screenshot, 5x5 cells, red box = cell]', fill='black')
        for i, (sid, t, p, c) in enumerate(items):
            r = rows[sid]
            ctx, spacing = context(r)
            ctx = ctx.resize((size, size), Image.LANCZOS)
            dc = ImageDraw.Draw(ctx)
            half = size / 5 * 0.52
            cc = size / 2
            dc.rectangle([cc - half, cc - half, cc + half, cc + half], outline='red', width=3)
            mi = Image.open(r['ModelInputPath']).convert('RGB').resize((size, size), Image.BILINEAR)
            raw = Image.open(r['RawCropPath']).convert('RGB').resize((size, size), Image.LANCZOS)
            y = 20 + i * (size + 18)
            im.paste(mi, (0, y)); im.paste(raw, (size, y)); im.paste(ctx, (2 * size, y))
            x0, y0, x1, y1 = r['CropBox'].split(',')
            d.text((4, y + size + 3), 'true %s -> pred %s  conf %.4f | game %s split %s | cell r%sc%s | raw crop %sx%s | spacing %.1f px | %s' % (
                t, p, c, r['GameId'], r['Split_v2'], r['BoardRow'], r['BoardCol'], int(x1) - int(x0), int(y1) - int(y0), spacing,
                Path(r['SourceImage']).name), fill='black')
        im.save(path)
        print('saved', path, im.size)

    render(test_errors, 'TEST errors (4 of 213)', OUT / 'test_errors_context.png')
    render(train_errors, 'TRAIN/VAL errors of best.pth without augmentation (5 shown of 7)', OUT / 'train_errors_context.png')
