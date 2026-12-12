# -*- coding: utf-8 -*-
"""Horse (N/n) dedicated verification sheets with original-screenshot context,
plus an observed-glyph verification sheet for all 14 classes."""
import csv, json, glob, os
from pathlib import Path
from PIL import Image, ImageDraw

ROOT = Path('F:/dev/PaddiChess/05_14类棋子分类')
DATA = ROOT / 'dataset'
SHEETS = ROOT / 'reports/contact_sheets'
SHEETS.mkdir(parents=True, exist_ok=True)
REJ = ROOT / 'rejected_or_review'
rows = list(csv.DictReader(open(DATA / 'samples.csv', encoding='utf-8-sig')))

IMG = {}
for r in ['F:/work-ai/zcode/PaddiChess-plus/测试图', 'F:/work-ai/zcode/PaddiChess-plus/测试图/2026-12-02', 'F:/work-ai/zcode/PaddiChess-plus/测试图/2026-12-02b']:
    for f in glob.glob(r + '/*.png'):
        IMG.setdefault(os.path.basename(f), f)


def sheet_for_class(cls, path, max_n=None):
    crs = [r for r in rows if r['Class'] == cls and r['Split'] != 'holdout']
    if max_n:
        crs = crs[:max_n]
    n = len(crs)
    cw, ch = 150, 200
    cols = 8
    W = cols * cw
    H = ((n + cols - 1) // cols) * ch + 40
    im = Image.new('RGB', (W, H), 'white')
    d = ImageDraw.Draw(im)
    d.text((8, 8), f'Class {cls} - {n} samples | fen_label={cls} observed={rows[[i for i,r in enumerate(rows) if r["Class"]==cls][0]]["observed_glyph"]} {rows[[i for i,r in enumerate(rows) if r["Class"]==cls][0]]["observed_color"]}', fill='black')
    for k, r in enumerate(crs):
        col, row = k % cols, k // cols
        x, y = col * cw, 40 + row * ch
        p = Path(r['ModelInputPath'])
        if p.exists():
            t = Image.open(p).convert('RGB').resize((cw - 6, cw - 6), Image.LANCZOS)
            im.paste(t, (x + 3, y))
        info = f"{r['fen_label']} {r['piece_name']} | {r['GameId']} {r['FrameId'][-14:]}"
        d.text((x + 3, y + cw + 2), info[:22], fill='red' if cls.isupper() else 'black')
        d.text((x + 3, y + cw + 16), f"r{r['BoardRow']}c{r['BoardCol']} {r['observed_color']}{r['observed_glyph']}", fill='blue')
    im.save(path)
    print('wrote', path.name, n)


sheet_for_class('N', SHEETS / 'class_N_horse_red_verified.png')
sheet_for_class('n', SHEETS / 'class_n_horse_black_verified.png')

# observed glyph verification sheet: one representative per class
ORDER = list('RNBACKP') + list('rnbakcp')
one = []
for c in ORDER:
    cr = [r for r in rows if r['Class'] == c]
    if cr:
        one.append(cr[len(cr) // 2])
cw, ch = 130, 170
W, H = 7 * cw, 2 * ch + 40
im = Image.new('RGB', (W, H), 'white')
d = ImageDraw.Draw(im)
d.text((8, 8), 'Observed glyph verification (FEN label vs actual screenshot glyph/color)', fill='black')
for k, r in enumerate(one):
    col, row = k % 7, k // 7
    x, y = col * cw, 40 + row * ch
    p = Path(r['ModelInputPath'])
    if p.exists():
        t = Image.open(p).convert('RGB').resize((cw - 6, cw - 6), Image.LANCZOS)
        im.paste(t, (x + 3, y))
    d.text((x + 3, y + cw + 2), f"FEN={r['fen_label']} {r['piece_name']}", fill='black')
    d.text((x + 3, y + cw + 16), f"seen {r['observed_color']}「{r['observed_glyph']}」", fill='blue')
im.save(SHEETS / 'observed_glyph_verification.png')
print('wrote observed_glyph_verification.png')
