# -*- coding: utf-8 -*-
"""Build contact sheets for the 14-class crop dataset."""
import csv, json
from collections import defaultdict
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

ROOT = Path('F:/dev/PaddiChess/05_14类棋子分类')
DATA = ROOT / 'dataset'
REP = ROOT / 'reports'
SHEETS = REP / 'contact_sheets'
SHEETS.mkdir(parents=True, exist_ok=True)
rows = list(csv.DictReader(open(DATA / 'samples.csv', encoding='utf-8-sig')))

ORDER = list('RNBACKP') + list('rnbakcp')
CN = {'R':'红车俥','N':'红马傌','B':'红相','A':'红仕','K':'红帅','C':'红炮','P':'红兵',
      'r':'黑車','n':'黑馬','b':'黑象','a':'黑士','k':'黑將','c':'黑砲','p':'黑卒'}
COLOR = {'R':'red','N':'red','B':'red','A':'red','K':'red','C':'red','P':'red',
         'r':'black','n':'black','b':'black','a':'black','k':'black','c':'black','p':'black'}

thumb = 84
label_h = 34
cell_h = thumb + label_h
cols = 10


def make_sheet(path, title, items, ncols=cols):
    n = len(items)
    if n == 0:
        return
    nrows = (n + ncols - 1) // ncols
    W = ncols * thumb
    H = 46 + nrows * cell_h
    im = Image.new('RGB', (W, H), 'white')
    d = ImageDraw.Draw(im)
    d.text((8, 8), title, fill='black')
    for k, r in enumerate(items):
        row, col = divmod(k, ncols)
        x = col * thumb
        y = 46 + row * cell_h
        p = r['ModelInputPath']
        if not Path(p).exists():
            continue
        t = Image.open(p).convert('RGB').resize((thumb - 4, thumb - 4), Image.LANCZOS)
        im.paste(t, (x + 2, y))
        # label: Chinese + code + Game + Frame + board pos
        short = Path(r['FrameId']).stem[-14:]
        info = f"{r['Chinese']} {r['Class']} | {r['GameId']} {short} | r{r['BoardRow']}c{r['BoardCol']}"
        d.text((x + 2, y + thumb), info[:18], fill=COLOR.get(r['Class'], 'black'))
    im.save(path)
    print('wrote', path.name, n)


# all classes overview: up to 24 per class
allitems = []
for c in ORDER:
    crs = [r for r in rows if r['Class'] == c]
    allitems.append((c, crs[:24]))
W = 5 * thumb
H = len(ORDER) * (thumb + 6)
im = Image.new('RGB', (W, H), 'white')
d = ImageDraw.Draw(im)
for i, (c, crs) in enumerate(allitems):
    d.text((4, i * (thumb + 6) + 4), f'{CN[c]} {c}', fill=COLOR.get(c, 'black'))
    for j, r in enumerate(crs):
        if not Path(r['ModelInputPath']).exists():
            continue
        t = Image.open(r['ModelInputPath']).convert('RGB').resize((thumb - 4, thumb - 4), Image.LANCZOS)
        im.paste(t, (90 + j * (thumb // 2), i * (thumb + 6)))
im.save(SHEETS / 'all_classes_contact_sheet.png')
print('wrote all_classes_contact_sheet.png')

for c in ORDER:
    crs = [r for r in rows if r['Class'] == c]
    make_sheet(SHEETS / f'class_{c}_{CN[c]}.png', f'Class {c} {CN[c]} - n={len(crs)}', crs)

# split overview
cnt = defaultdict(lambda: defaultdict(int))
for r in rows:
    cnt[r['Split']][r['Class']] += 1
W = 1200; H = 520
im = Image.new('RGB', (W, H), 'white')
d = ImageDraw.Draw(im)
d.text((12, 8), '14-class dataset split overview (raw crops, before dedup)', fill='black')
y = 40
for sp in ('train', 'val', 'test', 'holdout'):
    d.text((12, y), f'{sp} total={sum(cnt[sp].values())}', fill='blue'); y += 22
    for c in ORDER:
        n = cnt[sp][c]
        bar = '#' * min(60, n // 5)
        d.text((28, y), f'{c} {CN[c]:4s} {n:4d} {bar}', fill=COLOR.get(c, 'black'))
        y += 17
im.save(SHEETS / 'dataset_split_overview.png')
print('wrote dataset_split_overview.png')

# crop quality examples: first good (full), compact, glyph sample
ex = []
for c in ['R','r','N','n']:
    crs = [r for r in rows if r['Class'] == c][:1]
    ex.extend(crs)
make_sheet(SHEETS / 'crop_quality_examples.png', 'Crop examples (full_v1, 64x64 model input)', ex)
