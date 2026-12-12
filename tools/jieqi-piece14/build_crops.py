# -*- coding: utf-8 -*-
"""14-class jieqi piece cropper.

Sources (all previously human-verified, no Web16 predictions used as truth):
  - frames.json  : {split, game, file, top_side, cells:90 ints} for 144 labeled frames + 6 holdout.
  - *.geom.json  : real BoardLocator geometry {left,top,right,bottom,redAtTop,width,height}.
  - original PNG screenshots (located by basename under 测试图/).

Board intersection mapping (from C# LocalBoardClassifier + BoardCalibration):
  model cell i: r=i//9, c=i%9 (model order). display=(89-i) if redAtTop else i.
  screen x = left + disp_c*(right-left)/8 ; y = top + disp_r*(bottom-top)/9.
  Orientation authority = human-confirmed truth.top_side (same override Web16 used).

Output under dataset/:
  raw_crops/<class>/<sample_id>.png       original-resolution crop (traceable)
  model_input/<class>/<sample_id>.png     resized 64x64 model input
  samples.csv / samples.jsonl             full provenance per crop
  crop_errors.csv                         rejected crops with reasons
"""
import json, csv, os, glob, hashlib
from pathlib import Path
from collections import defaultdict
from PIL import Image

ROOT = Path('F:/dev/PaddiChess/05_14类棋子分类')
DATA = ROOT / 'dataset'
RAW = DATA / 'raw_crops'
MODEL = DATA / 'model_input'
for d in (RAW, MODEL):
    d.mkdir(parents=True, exist_ok=True)

PRECHECK = Path('F:/dev/PaddiChess/02_Web16模型与训练数据/web16_precheck')
AUD = Path('F:/dev/PaddiChess/03_Web16训练结果/reports/16类专项审计')
FRAMES = json.load(open(AUD / 'frames.json', encoding='utf-8'))

ORDER = list('RNBACKP') + list('rnbakcp')   # 14 classes: red R N B A K C P + black r n b a k c p
CLASS_EN = {'R':'red_rook','N':'red_knight','B':'red_bishop','A':'red_advisor',
            'K':'red_king','C':'red_cannon','P':'red_pawn',
            'r':'black_rook','n':'black_knight','b':'black_bishop','a':'black_advisor',
            'k':'black_king','c':'black_cannon','p':'black_pawn'}
CLASS_CN = {'R':('俥','红车'),'N':('傌','红马'),'B':('相','红相'),'A':('仕','红士'),
            'K':('帥','红帅'),'C':('炮','红炮'),'P':('兵','红兵'),
            'r':('車','黑车'),'n':('馬','黑马'),'b':('象','黑象'),'a':('士','黑士'),
            'k':('將','黑将'),'c':('砲','黑炮'),'p':('卒','黑卒')}
ALLCLS = '.xKABNRCPkabnrcp'

SCHEMES = {'full_v1': 0.52, 'compact_v1': 0.44, 'glyph_v1': 0.34}
MAIN = 'full_v1'
INPUT_SIZE = (64, 64)

IMG_ROOTS = ['F:/work-ai/zcode/PaddiChess-plus/测试图',
             'F:/work-ai/zcode/PaddiChess-plus/测试图/2026-12-02',
             'F:/work-ai/zcode/PaddiChess-plus/测试图/2026-12-02b']
IMG = {}
for r in IMG_ROOTS:
    for f in glob.glob(r + '/*.png'):
        IMG.setdefault(os.path.basename(f), f)


def sha256(path):
    h = hashlib.sha256()
    with open(path, 'rb') as fh:
        for b in iter(lambda: fh.read(1 << 20), b''):
            h.update(b)
    return h.hexdigest()


def cross_xy(g, i, red_at_top):
    disp = (89 - i) if red_at_top else i
    dr, dc = divmod(disp, 9)
    return (g['left'] + dc * (g['right'] - g['left']) / 8,
            g['top'] + dr * (g['bottom'] - g['top']) / 9)


rows, errors = [], []
stats = defaultdict(lambda: defaultdict(int))
bad_by_class = defaultdict(int)
ori_mismatch = 0

for fr in FRAMES:
    stem = Path(fr['file']).stem
    sub = 'holdout_out' if fr['split'] == 'holdout' else 'full_out'
    gp = PRECHECK / sub / (stem + '.geom.json')
    if not gp.exists():
        errors.append([fr['file'], 'NO_GEOM', '']); continue
    g = json.load(open(gp, encoding='utf-8'))
    imgp = IMG.get(fr['file'])
    if not imgp:
        errors.append([fr['file'], 'NO_IMAGE', '']); continue
    img = Image.open(imgp).convert('RGB')
    iw, ih = img.size
    if abs(g['width'] - iw) > 2 or abs(g['height'] - ih) > 2:
        errors.append([fr['file'], 'GEOM_SIZE_MISMATCH', f"geom {g['width']}x{g['height']} vs img {iw}x{ih}"])
    red = (fr['top_side'] == 'red')          # authority
    if red != bool(g['redAtTop']):
        ori_mismatch += 1
        errors.append([fr['file'], 'ORIENTATION_TRUTH_VS_GEOM', f"truth={fr['top_side']} geom_red={g['redAtTop']}"])
    src_sha = sha256(imgp)
    spacing = min((g['right'] - g['left']) / 8, (g['bottom'] - g['top']) / 9)

    for i, ci in enumerate(fr['cells']):
        cls = ALLCLS[ci]
        if cls not in ORDER:
            continue
        x, y = cross_xy(g, i, red)
        r = int(round(spacing * SCHEMES[MAIN]))
        x0, y0, x1, y1 = int(round(x - r)), int(round(y - r)), int(round(x + r)), int(round(y + r))
        if x0 < 0 or y0 < 0 or x1 > iw or y1 > ih:
            errors.append([fr['file'], 'CROP_OUT_OF_BOUNDS', f'cell={i} cls={cls} box=({x0},{y0},{x1},{y1})'])
            bad_by_class[cls] += 1; continue
        crop = img.crop((x0, y0, x1, y1))
        cw, ch = crop.size
        if cw < 12 or ch < 12:
            errors.append([fr['file'], 'CROP_TOO_SMALL', f'cell={i} cls={cls} size={crop.size}'])
            bad_by_class[cls] += 1; continue
        sample_id = f"{fr['split']}_{fr['game']}_{stem}_s{i:02d}_{cls}"
        rawp = RAW / cls / (sample_id + '.png')
        rawp.parent.mkdir(parents=True, exist_ok=True)
        crop.save(rawp)
        mp = MODEL / cls / (sample_id + '.png')
        mp.parent.mkdir(parents=True, exist_ok=True)
        crop.resize(INPUT_SIZE, Image.LANCZOS).save(mp)
        rows.append({
            'SampleId': sample_id,
            'SourceImage': str(imgp),
            'SourceSHA256': src_sha,
            'GameId': fr['game'],
            'FrameId': stem,
            'Split': fr['split'],
            'BoardRow': i // 9,
            'BoardCol': i % 9,
            'ModelCellIndex': i,
            'Class': cls,
            'ClassEn': CLASS_EN[cls],
            'Chinese': CLASS_CN[cls][0],
            'LabelName': CLASS_CN[cls][1],
            'top_side': fr['top_side'],
            'geom_redAtTop': g['redAtTop'],
            'BoardCenterX': round(x, 3),
            'BoardCenterY': round(y, 3),
            'CropBox': f'{x0},{y0},{x1},{y1}',
            'CropSize': f'{cw}x{ch}',
            'CropSHA256': sha256(rawp),
            'CropScheme': MAIN,
            'RawCropPath': str(rawp),
            'ModelInputPath': str(mp),
        })
        stats[cls][fr['split']] += 1

FIELDS = list(rows[0].keys()) if rows else ['SampleId']
with open(DATA / 'samples.csv', 'w', newline='', encoding='utf-8-sig') as fh:
    w = csv.DictWriter(fh, fieldnames=FIELDS); w.writeheader(); w.writerows(rows)
with open(DATA / 'samples.jsonl', 'w', encoding='utf-8') as fh:
    for r in rows:
        fh.write(json.dumps(r, ensure_ascii=False) + '\n')
with open(DATA / 'crop_errors.csv', 'w', newline='', encoding='utf-8-sig') as fh:
    w = csv.writer(fh); w.writerow(['file', 'reason', 'detail']); w.writerows(errors)

print('TOTAL CROPS:', len(rows))
print('orientation truth-vs-geom mismatches:', ori_mismatch)
print('by class (train/val/test/holdout):')
for c in ORDER:
    s = stats[c]
    print(f"  {c} {CLASS_CN[c][1]:5s}: {s['train']:4d}/{s['val']:3d}/{s['test']:4d}/{s['holdout']:3d}")
print('crop errors:', len(errors), 'bad_by_class:', dict(bad_by_class))
for e in errors[:15]:
    print('  ', e)
