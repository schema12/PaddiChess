# -*- coding: utf-8 -*-
"""Quality check, dedup, and leakage analysis for the 14-class crop dataset."""
import csv, json
from collections import defaultdict
from pathlib import Path
import numpy as np
from PIL import Image

ROOT = Path('F:/dev/PaddiChess/05_14类棋子分类')
DATA = ROOT / 'dataset'
REP = ROOT / 'reports'
REP.mkdir(parents=True, exist_ok=True)

ORDER = list('RNBACKP') + list('rnbakcp')
CN = {'R':'红车俥','N':'红马傌','B':'红相','A':'红仕','K':'红帅','C':'红炮','P':'红兵',
      'r':'黑車','n':'黑馬','b':'黑象','a':'黑士','k':'黑將','c':'黑砲','p':'黑卒'}

rows = list(csv.DictReader(open(DATA / 'samples.csv', encoding='utf-8-sig')))
print('samples', len(rows))


def dhash(im, hash_size=8):
    g = im.convert('L').resize((hash_size + 1, hash_size), Image.LANCZOS)
    a = np.asarray(g, dtype=np.int16)
    return ''.join('1' if a[r, c] > a[r, c + 1] else '0' for r in range(hash_size) for c in range(hash_size))


for r in rows:
    r['dhash'] = dhash(Image.open(r['RawCropPath']))

# exact duplicate groups by crop pixel hash
groups = defaultdict(list)
for r in rows:
    groups[r['CropSHA256']].append(r)
dup_exact = [g for g in groups.values() if len(g) > 1]

# near-duplicate hash pairs within same class (distance <=3)
near_pairs = []
for c in ORDER:
    by_d = defaultdict(list)
    for r in rows:
        if r['Class'] == c:
            by_d[r['dhash']].append(r)
    ds = list(by_d.keys())
    for ii in range(len(ds)):
        for jj in range(ii + 1, len(ds)):
            if sum(x != y for x, y in zip(ds[ii], ds[jj])) <= 3:
                near_pairs.append([c, ds[ii], ds[jj], len(by_d[ds[ii]]), len(by_d[ds[jj]])])

# leakage across splits by identical hash
leak = []
for d, g in groups.items():
    sp = set(x['Split'] for x in g)
    if len(sp) > 1:
        leak.append([d, '|'.join(sorted(sp)), len(g), g[0]['Class']])

# identical crops across games
cross_game = []
for d, g in groups.items():
    games = set(x['GameId'] for x in g)
    if len(games) > 1:
        cross_game.append([d, '|'.join(sorted(games)), len(g), g[0]['Class']])

# per-class stats
stats = []
for c in ORDER:
    crs = [r for r in rows if r['Class'] == c]
    uniq_hash = len(set(r['CropSHA256'] for r in crs))
    uniq_dh = len(set(r['dhash'] for r in crs))
    games = set(r['GameId'] for r in rows if r['Class'] == c and r['Split'] != 'holdout')
    frames = set(r['FrameId'] for r in crs if r['Split'] != 'holdout')
    stats.append([c, CN.get(c, c), len(crs), uniq_hash, uniq_dh, len(games), len(frames),
                  sum(1 for r in crs if r['Split'] == 'train'),
                  sum(1 for r in crs if r['Split'] == 'val'),
                  sum(1 for r in crs if r['Split'] == 'test'),
                  sum(1 for r in crs if r['Split'] == 'holdout')])

# duplicate detail rows
dup_detail = []
for g in dup_exact:
    for r in g:
        dup_detail.append([r['CropSHA256'], r['Class'], r['Split'], r['GameId'], r['FrameId'],
                           r['SampleId'], r['CropBox']])

# write CSVs
def wc(name, header, data):
    with open(REP / name, 'w', newline='', encoding='utf-8-sig') as fh:
        w = csv.writer(fh); w.writerow(header); w.writerows(data)

wc('class_distribution.csv',
   ['class','chinese','raw_count','unique_exact','unique_dhash','games','frames',
    'train','val','test','holdout'], stats)
wc('duplicate_report.csv',
   ['crop_sha256','class','split','game','frame','sample_id','crop_box'], dup_detail)
wc('split_leakage.csv',
   ['crop_sha256','splits','n_copies','class'], leak)
wc('cross_game_duplicates.csv',
   ['crop_sha256','games','n_copies','class'], cross_game)
wc('near_duplicate_pairs.csv',
   ['class','dhash_a','dhash_b','n_a','n_b'], near_pairs)

summary = {
    'total_samples': len(rows),
    'exact_duplicate_groups': len(dup_exact),
    'samples_in_exact_duplicates': sum(len(g) for g in dup_exact),
    'near_duplicate_pairs_dhash_le3': len(near_pairs),
    'cross_split_identical_hashes': len(leak),
    'cross_game_identical_hashes': len(cross_game),
    'per_class': [dict(zip(['class','chinese','raw_count','unique_exact','unique_dhash','games','frames','train','val','test','holdout'], s)) for s in stats],
}
(REP / 'duplicate_summary.json').write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding='utf-8')
print(json.dumps({k: v for k, v in summary.items() if k != 'per_class'}, ensure_ascii=False, indent=2))
print('leak examples', leak[:5])
