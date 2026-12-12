# -*- coding: utf-8 -*-
"""Local half of the R1 image-orientation audit (read-only on all sources).

Question: were pieces from the upper half of the board fed to the model rotated or mirrored?

Four independent checks, none of which relies on the trained model or on training accuracy:

  1. re-crop      For every sample, crop the original screenshot again at the recorded box with a
                  flip-free implementation and compare pixels with the stored raw crop and the 64x64
                  training image. Also test whether any stored image equals a rotated / mirrored crop.
  2. geometry     Recompute every crop box from the board geometry file and the cell formula, without
                  trusting the manifest. Then show the coordinate flip is what makes labels fit ink:
                  without it, labels of red-at-top games would sit on the wrong cells.
  3. consistency  Nearest class centroid on the 64x64 images (centroids from Train only), accuracy
                  stratified by board half x board orientation.
  4. sheets       Evidence images: the full chain from screenshot to model input for upper-half and
                  lower-half pieces, plus the same two sheets that were saved to Drive.

Usage: python audit_orientation_local.py
"""
import csv
import hashlib
import json
import re
from collections import Counter, defaultdict
from pathlib import Path

import numpy as np
from PIL import Image, ImageDraw

DATA = Path('F:/dev/PaddiChess/05_14类棋子分类/dataset')
V2DATASET = Path('F:/dev/jieqi-piece-classifier_v2/dataset')
GEOM = Path('F:/dev/PaddiChess/02_Web16模型与训练数据/web16_precheck')
CMAP = json.load(open('F:/dev/jieqi-piece-classifier_v2/class_map.json', encoding='utf-8'))
CLASSES, CDIR = CMAP['classes'], CMAP['class_to_dir']
OUT = Path('F:/dev/jieqi-piece-classifier_v2/exp_r1/audit_orientation')
OUT.mkdir(parents=True, exist_ok=True)
RADIUS = 0.52                                   # the crop scheme v2 was built with (full_v1)
UPPER = 'upper'


def sha(p):
    return hashlib.sha256(Path(p).read_bytes()).hexdigest()


def screen_pos(cell, red_at_top):
    """Model-order cell index -> (screen row, screen col) on the original screenshot."""
    disp = (89 - cell) if red_at_top else cell
    return divmod(disp, 9)


rows = list(csv.DictReader(open(DATA / 'samples.csv', encoding='utf-8-sig')))
v2 = {r['SampleId']: r['Split_v2'] for r in csv.DictReader(open(DATA / 'dataset_manifest_v2.csv', encoding='utf-8-sig'))}
report = {'samples': len(rows), 'v2_samples': len(v2)}

# ---------------------------------------------------------------- 1. re-crop
cache = {}


def source(path):
    if path not in cache:
        if len(cache) >= 4:
            cache.clear()
        cache[path] = Image.open(path).convert('RGB')
    return cache[path]


cnt, problems, symmetric = Counter(), [], []
for r in rows:
    x0, y0, x1, y1 = [int(v) for v in r['CropBox'].split(',')]
    crop = source(r['SourceImage']).crop((x0, y0, x1, y1))
    raw = np.asarray(Image.open(r['RawCropPath']).convert('RGB'))
    mi = np.asarray(Image.open(r['ModelInputPath']).convert('RGB'))
    again = np.asarray(crop)
    if np.array_equal(again, raw):
        cnt['raw_crop == flip-free re-crop (pixels identical)'] += 1
    else:
        problems.append([r['SampleId'], 'raw crop differs from flip-free re-crop'])
    if np.array_equal(np.asarray(crop.resize((64, 64), Image.LANCZOS)), mi):
        cnt['training image == re-crop resized with LANCZOS (pixels identical)'] += 1
    else:
        problems.append([r['SampleId'], 'training image differs from re-crop'])
    for name, op in (('rot180', Image.ROTATE_180), ('hflip', Image.FLIP_LEFT_RIGHT), ('vflip', Image.FLIP_TOP_BOTTOM)):
        same = np.array_equal(np.asarray(crop.transpose(op)), raw)
        if same and not np.array_equal(again, raw):
            problems.append([r['SampleId'], 'stored crop equals the %s version of the screenshot crop' % name])
        elif same:
            symmetric.append([r['SampleId'], name])
    if r['SampleId'] in v2:
        p = V2DATASET / v2[r['SampleId']] / CDIR[r['Class']] / (r['SampleId'] + '.png')
        if p.exists() and sha(p) == sha(r['ModelInputPath']):
            cnt['v2 dataset file == training image (bytes identical)'] += 1
        else:
            problems.append([r['SampleId'], 'v2 dataset file differs from the training image'])
report['recrop'] = {'counts': dict(cnt), 'problems': problems, 'symmetric_images': symmetric}

# ---------------------------------------------------------------- 2. geometry
def ink(arr):
    c = arr[20:44, 20:44].astype(np.float32)
    R, G, B = c[..., 0], c[..., 1], c[..., 2]
    red = float(((R > G + 35) & (R > B + 35) & (R < 200)).mean())
    blk = float(((R < 110) & (G < 110) & (B < 110) & (np.abs(R - G) < 40) & (np.abs(G - B) < 40)).mean())
    return red, blk


geo = {'boxes_checked': 0, 'box_mismatches': [], 'center_mismatches': [], 'truth_vs_geom_orientation_mismatch': 0,
       'frames': 0, 'red_at_top_frames': 0, 'black_at_top_frames': 0,
       'without_coordinate_flip': {'labels_wrong_ink': 0, 'labels_checked': 0}}
seen = set()
for r in rows:
    red = r['top_side'] == 'red'
    sub = 'holdout_out' if r['Split'] == 'holdout' else 'full_out'
    g = json.load(open(GEOM / sub / (r['FrameId'] + '.geom.json'), encoding='utf-8'))
    if red != bool(g['redAtTop']):
        geo['truth_vs_geom_orientation_mismatch'] += 1
    key = r['FrameId']
    if key not in seen:
        seen.add(key)
        geo['frames'] += 1
        geo['red_at_top_frames' if red else 'black_at_top_frames'] += 1
    spacing = min((g['right'] - g['left']) / 8, (g['bottom'] - g['top']) / 9)
    rad = int(round(spacing * RADIUS))
    i = int(r['ModelCellIndex'])
    dr, dc = screen_pos(i, red)
    cx = g['left'] + dc * (g['right'] - g['left']) / 8
    cy = g['top'] + dr * (g['bottom'] - g['top']) / 9
    box = '%d,%d,%d,%d' % (int(round(cx - rad)), int(round(cy - rad)), int(round(cx + rad)), int(round(cy + rad)))
    geo['boxes_checked'] += 1
    if box != r['CropBox']:
        geo['box_mismatches'].append([r['SampleId'], box, r['CropBox']])
    if (round(cx, 3), round(cy, 3)) != (float(r['BoardCenterX']), float(r['BoardCenterY'])):
        geo['center_mismatches'].append([r['SampleId']])
    # what if the coordinate flip had NOT been applied for red-at-top boards?
    if red:
        ar, ac = divmod(i, 9)                  # the un-flipped (wrong) screen position for a red-at-top board
        ax = g['left'] + ac * (g['right'] - g['left']) / 8
        ay = g['top'] + ar * (g['bottom'] - g['top']) / 9
        alt = source(r['SourceImage']).crop((int(round(ax - rad)), int(round(ay - rad)), int(round(ax + rad)), int(round(ay + rad))))
        alt = alt.resize((64, 64), Image.LANCZOS)
        red_ink, blk_ink = ink(np.asarray(alt))
        own, other = (red_ink, blk_ink) if r['Class'].isupper() else (blk_ink, red_ink)
        geo['without_coordinate_flip']['labels_checked'] += 1
        if not (own > 0.05 and own > other):
            geo['without_coordinate_flip']['labels_wrong_ink'] += 1
report['geometry'] = geo

# ---------------------------------------------------------------- 3. label / crop consistency (model-free)
items = [(r, v2[r['SampleId']]) for r in rows if r['SampleId'] in v2]
X = np.stack([np.asarray(Image.open(r['ModelInputPath']).convert('L'), dtype=np.float64).ravel() for r, _ in items])
X -= X.mean(1, keepdims=True)
X /= np.linalg.norm(X, axis=1, keepdims=True) + 1e-9
y = np.array([CLASSES.index(r['Class']) for r, _ in items])
sp = np.array([s for _, s in items])
half = np.array([UPPER if screen_pos(int(r['ModelCellIndex']), r['top_side'] == 'red')[0] <= 4 else 'lower' for r, _ in items])
top = np.array([r['top_side'] for r, _ in items])
cent = np.stack([X[(y == k) & (sp == 'train')].mean(0) for k in range(len(CLASSES))])
cent /= np.linalg.norm(cent, axis=1, keepdims=True) + 1e-9
pred = (X @ cent.T).argmax(1)
ok = pred == y
strata = {}
for h in ('upper', 'lower'):
    for t in ('red', 'black'):
        m = (half == h) & (top == t)
        strata['%s half / %s at top' % (h, t)] = {'n': int(m.sum()), 'agree': int(ok[m].sum())}
per_class = {CLASSES[k]: {'n': int((y == k).sum()), 'agree': int(ok[y == k].sum())} for k in range(len(CLASSES))}
disagree = [[items[i][0]['SampleId'], CLASSES[y[i]], CLASSES[pred[i]], half[i], top[i]] for i in np.where(~ok)[0]]
report['consistency'] = {'method': 'nearest class centroid, grayscale 64x64, centroids from Train only; independent of the trained model',
                         'overall_agree': int(ok.sum()), 'n': int(len(ok)), 'strata': strata, 'per_class': per_class, 'disagreements': disagree}

# ------------------------------------------- 3b. orientation-specific: upright versus 180-degree-rotated centroid
# A sample that had been rotated 180 degrees would be closer to the rotated centroid of its own class.
Crot = cent.reshape(len(CLASSES), 64, 64)[:, ::-1, ::-1].reshape(len(CLASSES), -1)
margin = (X * cent[y]).sum(1) - (X * Crot[y]).sum(1)          # > 0: closer to the upright centroid
up = {'method': 'cosine similarity to the upright class centroid minus similarity to the 180-degree-rotated centroid (centroids from Train)',
      'overall': {'n': int(len(margin)), 'upright_wins': int((margin > 0).sum()),
                  'closer_to_rotated': int((margin < 0).sum()), 'strongly_rotated_below_minus_0.05': int((margin < -0.05).sum()),
                  'min_margin': round(float(margin.min()), 4), 'median_margin': round(float(np.median(margin)), 4)},
      'strata': {}, 'per_class': {}, 'samples_closer_to_rotated': []}
for h in ('upper', 'lower'):
    for t in ('red', 'black'):
        m = (half == h) & (top == t)
        up['strata']['%s half / %s at top' % (h, t)] = {'n': int(m.sum()), 'upright_wins': int((margin[m] > 0).sum()), 'min_margin': round(float(margin[m].min()), 4)}
for k, c in enumerate(CLASSES):
    m = y == k
    up['per_class'][c] = {'n': int(m.sum()), 'upright_wins': int((margin[m] > 0).sum()), 'min_margin': round(float(margin[m].min()), 4),
                          'mean_margin': round(float(margin[m].mean()), 4)}
for i in np.where(margin < 0)[0]:
    up['samples_closer_to_rotated'].append([items[i][0]['SampleId'], CLASSES[y[i]], half[i], top[i], round(float(margin[i]), 4)])
S = np.concatenate([cent, Crot], 0)
best28 = (X @ S.T).argmax(1)
up['best_of_28_centroids_is_a_rotated_one'] = int((best28 >= len(CLASSES)).sum())
up['best_of_28_by_rotated_class'] = dict(Counter(CLASSES[j - len(CLASSES)] for j in best28 if j >= len(CLASSES)))
report['upright_test'] = up

# ---------------------------------------------------------------- 4. sheets
try:
    from torchvision import transforms
    import importlib.util
    spec = importlib.util.spec_from_file_location('inf', str(Path(__file__).with_name('infer_piece14.py')))
    inf = importlib.util.module_from_spec(spec); spec.loader.exec_module(inf)
    ev_tf = transforms.Compose([transforms.Resize((64, 64)), transforms.ToTensor(), transforms.Normalize([0.5] * 3, [0.5] * 3)])
    HAVE_TORCH = True
except Exception as e:                                    # the round-trip panels need torchvision
    HAVE_TORCH = False
    report['sheets_note'] = 'torchvision round-trip panels skipped: %r' % (e,)

TOP = {r['GameId']: r['top_side'] for r in rows}
bygf = defaultdict(list)
for r, s in items:
    bygf[(r['GameId'], r['FrameId'])].append((r, s))

sheet_files = {}
# 4a. the same two sheets that were saved to Drive, rebuilt here for local viewing
T = 128


def board(game, frame):
    top = TOP[game] == 'red'
    grid = {screen_pos(int(r['ModelCellIndex']), top): r for r, _ in bygf[(game, frame)]}
    im = Image.new('RGB', (9 * T + 150, 10 * T + 60), 'white')
    d = ImageDraw.Draw(im)
    d.text((4, 4), 'game %s  frame %s  %s at top | each tile = the 64x64 image the model was given, at its screen position' % (
        game, frame, 'RED' if top else 'BLACK'), fill='black')
    for r_ in range(10):
        for c_ in range(9):
            x, y = 150 + c_ * T, 40 + r_ * T
            d.rectangle([x, y, x + T - 1, y + T - 1], outline=(200, 200, 200))
            it = grid.get((r_, c_))
            if it:
                im.paste(Image.open(it['ModelInputPath']).convert('RGB').resize((T - 2, T - 2), Image.BILINEAR), (x + 1, y + 1))
                d.rectangle([x, y, x + 58, y + 12], fill='black')
                d.text((x + 2, y + 1), '%s idx%d' % (it['Class'], int(it['ModelCellIndex'])), fill='yellow')
        d.text((4, 40 + r_ * T + T // 2), 'screen row %d%s' % (r_, '  UPPER half' if r_ == 0 else ('  (upper)' if r_ == 1 else ('  LOWER half' if r_ == 5 else ('  (lower)' if r_ == 6 else '')))),
               fill='red' if r_ < 5 else 'blue')
    return im


frames = {w: max(((k, len(v)) for k, v in bygf.items() if (TOP[k[0]] == 'red') == (w == 'red')), key=lambda t: t[1])[0] for w in ('red', 'black')}
a1, a2 = board(*frames['red']), board(*frames['black'])
sheet = Image.new('RGB', (a1.size[0] + a2.size[0] + 20, max(a1.size[1], a2.size[1])), 'white')
sheet.paste(a1, (0, 0)); sheet.paste(a2, (a1.size[0] + 20, 0))
sheet.save(OUT / 'A_model_inputs_on_board.png'); sheet_files['A_model_inputs_on_board.png'] = 'model inputs of one red-at-top and one black-at-top frame, at their screen positions'

Z = 150
sheet = Image.new('RGB', (5 * Z + 560, len(CLASSES) * (Z + 22) + 50), 'white')
d = ImageDraw.Draw(sheet)
d.text((4, 4), 'class | UPPER-half samples as used | LOWER-half samples as used | first upper tile rotated 180 deg (hypothetical, not used in R1)', fill='black')
for i, c in enumerate(CLASSES):
    yy = 40 + i * (Z + 22)
    pools = ([it for it in items if it[0]['Class'] == c and half[items.index(it)] == UPPER] if False else None)
    up = [k for k, (r, _) in enumerate(items) if r['Class'] == c and half[k] == UPPER]
    lo = [k for k, (r, _) in enumerate(items) if r['Class'] == c and half[k] == 'lower']
    d.text((4, yy + 10), 'class %s' % c, fill='black'); d.text((4, yy + 26), 'upper n=%d' % len(up), fill='red'); d.text((4, yy + 40), 'lower n=%d' % len(lo), fill='blue')
    xs = [180, 180 + Z, 520, 520 + Z, 860]
    for j, pool in enumerate((up, lo)):
        seen_games, chosen = set(), []
        for k in sorted(pool, key=lambda k: (items[k][0]['GameId'], items[k][0]['FrameId'], int(items[k][0]['ModelCellIndex']))):
            if items[k][0]['GameId'] not in seen_games:
                seen_games.add(items[k][0]['GameId']); chosen.append(k)
            if len(chosen) == 2:
                break
        for q, k in enumerate(chosen):
            r = items[k][0]
            sheet.paste(Image.open(r['ModelInputPath']).convert('RGB').resize((Z, Z), Image.BILINEAR), (xs[j * 2 + q], yy))
            d.text((xs[j * 2 + q], yy + Z + 2), '%s %s idx%d' % (half[k].upper(), r['GameId'], int(r['ModelCellIndex'])), fill='black')
    if up:
        sheet.paste(Image.open(items[up[0]][0]['ModelInputPath']).convert('RGB').resize((Z, Z), Image.BILINEAR).rotate(180), (xs[4], yy))
        d.text((xs[4], yy + Z + 2), 'ROTATED 180 - not used', fill='red')
sheet.save(OUT / 'B_class_orientation_gallery.png'); sheet_files['B_class_orientation_gallery.png'] = 'every class, upper and lower half as used, with a hypothetical 180-degree rotation for contrast'

# 4b. full chain from the original screenshot, upper and lower half, both board orientations
PREF = ['R', 'N', 'r', 'n', 'B', 'b', 'a', 'k', 'K', 'A', 'C', 'c', 'P', 'p']


def chain(want_top):
    game, frame = frames[want_top]
    top = TOP[game] == 'red'
    cand = bygf[(game, frame)]
    pick = []
    for h in (UPPER, 'lower'):
        pool = [it for it in cand if (screen_pos(int(it[0]['ModelCellIndex']), top)[0] <= 4) == (h == UPPER)]
        for c in PREF:                                   # prefer the classes whose glyph shape depends on orientation
            hit = [it for it in pool if it[0]['Class'] == c and it not in pick]
            if hit:
                pick.append(hit[0])
            if sum(1 for p in pick if (screen_pos(int(p[0]['ModelCellIndex']), top)[0] <= 4) == (h == UPPER)) >= 4:
                break
        for it in pool:                                  # fill up with whatever is left
            if sum(1 for p in pick if (screen_pos(int(p[0]['ModelCellIndex']), top)[0] <= 4) == (h == UPPER)) >= 4:
                break
            if it not in pick:
                pick.append(it)
    src = Image.open(cand[0][0]['SourceImage']).convert('RGB')
    x0s = [int(v) for v in cand[0][0]['CropBox'].split(',')]
    scale = 3 if src.size[1] * 3 <= 1500 else 2
    left = src.resize((src.size[0] * scale, src.size[1] * scale), Image.LANCZOS)
    dl = ImageDraw.Draw(left)
    Zc = 150
    rows_n = len(pick)
    right = Image.new('RGB', (5 * Zc + 330, rows_n * (Zc + 46) + 46), 'white')
    dr_ = ImageDraw.Draw(right)
    dr_.text((4, 4), '%s  frame %s  (%s at top)  |  native crop | training image | train eval tensor -> image | inference tensor -> image | hypothetical 180' % (
        game, frame, 'RED' if top else 'BLACK'), fill='black')
    for n, (r, split) in enumerate(pick):
        i = int(r['ModelCellIndex']); sr, sc = screen_pos(i, top)
        cx, cy = float(r['BoardCenterX']), float(r['BoardCenterY'])
        x0, y0, x1, y1 = [int(v) for v in r['CropBox'].split(',')]
        col = (255, 0, 0) if sr <= 4 else (0, 90, 255)
        dl.rectangle([x0 * scale, y0 * scale, x1 * scale, y1 * scale], outline=col, width=4)
        dl.text((x0 * scale, max(0, y0 * scale - 12)), '%s %d' % (r['Class'], i), fill=col)
        crop = source(r['SourceImage']).crop((x0, y0, x1, y1))
        mi = Image.open(r['ModelInputPath']).convert('RGB')
        yy = 30 + n * (Zc + 46)
        panels = [crop, mi, None, None, mi.rotate(180)]
        notes = ['as on screenshot', 'dataset 64x64', '', '', 'NOT used']
        if HAVE_TORCH:
            t = ev_tf(mi)
            back = Image.fromarray(np.clip(np.round((t.permute(1, 2, 0).numpy() * 0.5 + 0.5) * 255), 0, 255).astype(np.uint8))
            t2 = torch_from(inf, mi)
            back2 = Image.fromarray(np.clip(np.round((t2[0].transpose(1, 2, 0) * 0.5 + 0.5) * 255), 0, 255).astype(np.uint8))
            panels[2], panels[3] = back, back2
            notes[2] = 'max|diff|=%.0f' % np.abs(np.asarray(back).astype(int) - np.asarray(mi).astype(int)).max()
            notes[3] = 'max|diff|=%.0f' % np.abs(np.asarray(back2).astype(int) - np.asarray(mi).astype(int)).max()
        for q, im in enumerate(panels):
            xx = 330 + q * Zc
            if im is not None:
                right.paste(im.convert('RGB').resize((Zc, Zc), Image.BILINEAR if q else Image.LANCZOS), (xx, yy))
            dr_.rectangle([xx, yy, xx + Zc - 1, yy + Zc - 1], outline=(120, 120, 120))
            dr_.text((xx + 2, yy + Zc + 1), notes[q] if notes[q] else 'torchvision unavailable', fill='red' if q == 4 else 'black')
        dr_.text((4, yy + 8), '%s half' % ('UPPER' if sr <= 4 else 'LOWER'), fill=(255, 0, 0) if sr <= 4 else (0, 90, 255))
        dr_.text((4, yy + 22), 'FEN %s' % r['Class'], fill='black')
        dr_.text((4, yy + 36), 'screen r%dc%d' % (sr, sc), fill='black')
        dr_.text((4, yy + 50), 'model idx %d' % i, fill='black')
        dr_.text((4, yy + 64), '%s/%s' % (split, game), fill='black')
        dr_.text((330, yy - 12), '%s  cell box %s  ->  upright, no flip, no rotation   [build_crops.py cross_xy + img.crop | train.py build_transforms | infer_piece14.py preprocess]' % (
            Path(r['SourceImage']).name, r['CropBox']), fill='black')
    H = max(left.size[1], right.size[1])
    out = Image.new('RGB', (left.size[0] + right.size[0] + 12, H), 'white')
    out.paste(left, (0, 0)); out.paste(right, (left.size[0] + 12, 0))
    dl0 = ImageDraw.Draw(out)
    dl0.text((4, 2), 'ORIGINAL SCREENSHOT (scaled x%d), red boxes = upper half, blue boxes = lower half' % scale, fill='black')
    name = 'C_full_chain_%s_at_top.png' % ('red' if top else 'black')
    out.save(OUT / name); sheet_files[name] = 'full chain screenshot -> crop -> training image -> tensors, %s frame' % ('red-at-top' if top else 'black-at-top')


def torch_from(mod, img):
    import tempfile
    with tempfile.NamedTemporaryFile(suffix='.png', delete=False) as fh:
        img.save(fh, format='PNG'); p = fh.name
    try:
        return mod.preprocess(p)
    finally:
        import os
        os.unlink(p)


try:
    chain('red'); chain('black')
except Exception as e:
    report['sheets_note'] = 'full-chain sheets failed: %r' % (e,)
report['sheets'] = sheet_files
report['frames_used_for_sheets'] = {w: list(frames[w]) for w in frames}

json.dump(report, open(OUT / 'audit_orientation_local.json', 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
print('samples', report['samples'], '| v2', report['v2_samples'])
print('1 re-crop :', dict(cnt))
print('  problems:', len(problems), problems[:5], '| perfectly symmetric images:', len(symmetric))
g = report['geometry']
print('2 geometry: boxes checked %d | box mismatches %d | center mismatches %d | frames %d (red at top %d, black at top %d) | truth-vs-geometry orientation mismatches %d' % (
    g['boxes_checked'], len(g['box_mismatches']), len(g['center_mismatches']), g['frames'], g['red_at_top_frames'], g['black_at_top_frames'], g['truth_vs_geom_orientation_mismatch']))
print('  red-at-top labels that would NOT match the ink without the coordinate flip: %d of %d' % (
    g['without_coordinate_flip']['labels_wrong_ink'], g['without_coordinate_flip']['labels_checked']))
c = report['consistency']
print('3 consistency: nearest-centroid agrees with the label on %d of %d' % (c['overall_agree'], c['n']))
for k, v in c['strata'].items():
    print('   %-28s n=%4d agree=%4d' % (k, v['n'], v['agree']))
print('   per class:', {k: '%d/%d' % (v['agree'], v['n']) for k, v in c['per_class'].items()})
print('   disagreements:', len(c['disagreements']))
u = report['upright_test']
print('3b upright test:', u['overall'])
for k, v in u['strata'].items():
    print('   %-28s n=%4d upright wins=%4d  min margin %.3f' % (k, v['n'], v['upright_wins'], v['min_margin']))
print('   per class (upright wins / n, mean margin):', {k: '%d/%d %.2f' % (v['upright_wins'], v['n'], v['mean_margin']) for k, v in u['per_class'].items()})
print('   samples closer to a rotated centroid:', len(u['samples_closer_to_rotated']), u['samples_closer_to_rotated'][:12])
print('   best of the 28 centroids (14 upright + 14 rotated) is a rotated one:', u['best_of_28_centroids_is_a_rotated_one'], u['best_of_28_by_rotated_class'])
print('4 sheets  :', sorted(sheet_files))
