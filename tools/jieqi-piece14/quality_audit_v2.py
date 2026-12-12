# -*- coding: utf-8 -*-
"""v2 quality audit: detect empty-board mislabels, color/class conflicts,
occluded crops; move suspects to rejected_or_review and rebuild clean manifest.

No labels are auto-corrected: confirmed-bad samples are excluded; ambiguous
ones are quarantined. Evidence (original screenshot + crop + reason) is kept.
"""
import csv, json, shutil
from collections import defaultdict, Counter
from pathlib import Path
import numpy as np
from PIL import Image

ROOT = Path('F:/dev/PaddiChess/05_14类棋子分类')
DATA = ROOT / 'dataset'
REP = ROOT / 'reports'
REJ = ROOT / 'rejected_or_review'
REJ.mkdir(parents=True, exist_ok=True)
CM = json.load(open('F:/dev/jieqi-piece-classifier/class_map.json', encoding='utf-8'))
ORDER = CM['classes']

rows = list(csv.DictReader(open(DATA / 'samples.csv', encoding='utf-8-sig')))
audit = {r['SampleId']: r for r in csv.DictReader(open(REP / 'glyph_color_audit.csv', encoding='utf-8-sig'))}


def feat(path):
    a = np.asarray(Image.open(path).convert('RGB'), dtype=np.float32)
    h, w = a.shape[:2]
    yy, xx = np.mgrid[0:h, 0:w]
    rr = int(min(h, w) * 0.34)
    cx, cy = w // 2, h // 2
    m = ((xx - cx) ** 2 + (yy - cy) ** 2) < rr ** 2
    p = a[m]
    R, G, B = p[:, 0], p[:, 1], p[:, 2]
    red = ((R > G + 35) & (R > B + 35) & (R < 200)).mean()
    black = ((R < 110) & (G < 110) & (B < 110) & (abs(R - G) < 40) & (abs(G - B) < 40)).mean()
    return float(red), float(black), float(red + black)


excluded = []
for r in rows:
    a = audit.get(r['SampleId'], {})
    red, black, glyph = feat(r['RawCropPath'])
    r['red_frac2'], r['black_frac2'], r['glyph_frac2'] = round(red, 4), round(black, 4), round(glyph, 4)
    c = r['Class']
    reasons = []
    # empty-board mislabel: almost no glyph ink in the disc center
    if glyph < 0.075:
        reasons.append('EMPTY_OR_OCCLUDED')
    # color vs FEN side conflict (strong evidence)
    if c.isupper() and black > red * 1.8 and black > 0.05:
        reasons.append('RED_CLASS_BUT_BLACK_PIECE')
    if c.islower() and red > black * 1.8 and red > 0.05:
        reasons.append('BLACK_CLASS_BUT_RED_PIECE')
    if reasons:
        r['exclude_reasons'] = '|'.join(reasons)
        excluded.append(r)

print('excluded suspect samples:', len(excluded))
print('by class:', Counter(r['Class'] for r in excluded))
print('by reason:', Counter(rr for r in excluded for rr in r['exclude_reasons'].split('|')))

# write anomaly list with evidence
with open(REP / 'anomaly_samples.csv', 'w', newline='', encoding='utf-8-sig') as fh:
    fields = list(rows[0].keys()) + ['red_frac2', 'black_frac2', 'glyph_frac2', 'exclude_reasons', 'resolution']
    w = csv.DictWriter(fh, fieldnames=fields)
    w.writeheader()
    for r in excluded:
        d = dict(r)
        d['resolution'] = 'EXCLUDED_FROM_TRAINING_QUARANTINED'
        w.writerow(d)

# physically quarantine: copy raw+model crops into rejected_or_review/<reason>/
for r in excluded:
    rr = r['exclude_reasons'].split('|')[0]
    for key in ('RawCropPath', 'ModelInputPath'):
        src = Path(r[key])
        if src.exists():
            dst = REJ / rr / src.name
            dst.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(src, dst)

# rebuild clean manifest: subset of original manifest rows, remove excluded SampleIds
ex_ids = set(r['SampleId'] for r in excluded)
man_path = Path('F:/dev/PaddiChess/05_14类棋子分类/dataset/dataset_manifest.csv')
man = list(csv.DictReader(open(man_path, encoding='utf-8-sig')))
for m in man:
    if m['SampleId'] in ex_ids:
        m['InDedupManifest'] = '0'
        m['ExcludeReason'] = audit.get(m['SampleId'], {}).get('exclude_reasons', '') or \
                             next((r['exclude_reasons'] for r in excluded if r['SampleId'] == m['SampleId']), '')
    else:
        m.setdefault('ExcludeReason', '')
with open(man_path, 'w', newline='', encoding='utf-8-sig') as fh:
    w = csv.DictWriter(fh, fieldnames=list(man[0].keys()))
    w.writeheader(); w.writerows(man)

# summary
cnt = defaultdict(lambda: defaultdict(int))
for m in man:
    if m['InDedupManifest'] == '1' and m['Split'] != 'holdout':
        cnt[m['Split']][m['Class']] += 1
summary = {sp: {c: cnt[sp].get(c, 0) for c in ORDER} for sp in ('train', 'val', 'test')}
for sp in summary:
    summary[sp]['_total'] = sum(summary[sp][c] for c in ORDER)
(REP / 'quality_audit_v2_summary.json').write_text(
    json.dumps({'excluded': len(excluded), 'per_class_excluded': dict(Counter(r['Class'] for r in excluded)),
                'clean_counts': summary}, ensure_ascii=False, indent=2), encoding='utf-8')
print('clean counts:', {sp: summary[sp]['_total'] for sp in summary})
for sp in summary:
    print(sp, {c: summary[sp][c] for c in ORDER})
