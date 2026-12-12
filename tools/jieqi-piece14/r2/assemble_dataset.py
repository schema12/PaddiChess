# -*- coding: utf-8 -*-
"""Assemble a dataset directory from a manifest (round-2 tool).

What was wrong before: crop files were named once, at crop time, as
  <split at that time>_<game>_<frame>_s<cell>_<class>.png
and later moved to another split without being renamed. The v2 dataset therefore has 539
files whose name still says train_/val_/test_ of the old split while the directory is the
real split.

Fix: the file name is written here, from the split the sample has in THIS manifest. The
leading token is always the directory the file is written to. Every sample also gets a
split-free id (<game>_<frame>_s<cell>_<class>) that stays the same across dataset versions,
and a manifest with old id, old split, new file and the SHA256 of every image is written
next to the data.

The tool copies images; it never alters them. It refuses to write into a directory that
already has content unless --force is given.

Manifest columns required: the source image path (ModelInputPath by default), Class, and the
split column given with --split-col. There is no default for the split column on purpose: the
v2 manifest carries both "Split" (the old v1 split) and "Split_v2" (the real one), and reading
the wrong one silently rebuilds the old split. When the manifest has more than one split
column, every other one must be named with --ignore-split-col.
When the manifest has GameId / FrameId / ModelCellIndex columns, they must agree with the id
parsed from the old file name; a disagreement stops the tool.

Usage:
  python assemble_dataset.py --manifest dataset_manifest_v2.csv --split-col Split_v2 --ignore-split-col Split
                             --class_map class_map.json --out <new dir>
                             [--source-col ModelInputPath] [--splits train,val,test] [--where COL=VALUE ...]

Rows whose split is holdout / excluded / none are skipped (and counted). Any other unknown
split value, or a class outside class_map, stops the tool: nothing is dropped silently. The
summary prints the games of every split; compare them with the intended split before training.
"""
import argparse
import csv
import hashlib
import json
import re
import shutil
import sys
from collections import Counter
from pathlib import Path

SPLITS = ('train', 'val', 'test')
OUTSIDE_SPLITS = ('holdout', 'excluded', 'none', '')     # rows that are not part of the dataset; any other value is an error
# The leading "<split>_" is optional: 539 archived ids carry the split of an older dataset version.
OLD_ID = re.compile(r'^(?:(?:train|val|test)_)?(?P<game>[A-Za-z0-9]+)_(?P<frame>.+)_s(?P<cell>\d{2})_(?P<cls>[A-Za-z])$')
PROVENANCE = ('GameId', 'FrameId', 'ModelCellIndex', 'Class')     # manifest columns that must agree with the parsed id


def stem_of(path):
    """File name without folder and without .png; accepts / and backslash as separators."""
    name = str(path).replace('\\', '/').rsplit('/', 1)[-1]
    return name[:-4] if name.lower().endswith('.png') else name


def split_free_id(old_id):
    """train_C001_SnowShot_2026-12-02_20-41-00_s67_R -> (C001, SnowShot_2026-12-02_20-41-00, 67, R).

    The leading split token is dropped: it was written at crop time and is not part of the
    identity of the sample."""
    m = OLD_ID.match(stem_of(old_id))
    if not m:
        raise SystemExit('cannot parse sample id: %s' % old_id)
    if m.group('game') in SPLITS:
        raise SystemExit('sample id carries the split twice: %s' % old_id)
    return m.group('game'), m.group('frame'), int(m.group('cell')), m.group('cls')


def old_split_of(old_id):
    """The split written in the old id, or '' when the id has none."""
    head = stem_of(old_id).split('_', 1)[0]
    return head if head in SPLITS else ''


def file_name(split, sid):
    game, frame, cell, cls = sid
    return '%s_%s_%s_s%02d_%s.png' % (split, game, frame, cell, cls)


def assemble(manifest, class_map, out, split_col, source_col='ModelInputPath', splits=SPLITS, force=False,
             ignore_split_cols=(), where=()):
    cmap = json.load(open(class_map, encoding='utf-8'))
    classes, cdir = cmap['classes'], cmap['class_to_dir']
    out = Path(out)
    if out.exists() and any(out.iterdir()) and not force:
        raise SystemExit('%s is not empty; give --force to rebuild it' % out)
    rows = []
    with open(manifest, encoding='utf-8-sig', newline='') as fh:
        reader = csv.DictReader(fh)
        fields = reader.fieldnames or []
        for col in [split_col, source_col, 'Class'] + [c for c, _ in where]:
            if col not in fields:
                raise SystemExit('manifest %s has no column %r; its columns are %s' % (manifest, col, fields))
        twin = [c for c in fields if c != split_col and (c == 'Split' or c.startswith('Split_'))
                and c not in ignore_split_cols]
        if twin:
            raise SystemExit('manifest %s also has %s. Refusing to guess which column holds the target split of THIS dataset: '
                             'pass --split-col for the target and --ignore-split-col for every other split column. '
                             '(In dataset_manifest_v2.csv, Split is the old v1 split and Split_v2 is the real one.)' % (manifest, twin))
        outside, bad_split, bad_class = Counter(), Counter(), Counter()
        for r in reader:
            if any(r[c] != v for c, v in where):
                continue
            if r[split_col] not in splits:
                (outside if r[split_col] in OUTSIDE_SPLITS else bad_split)[r[split_col]] += 1
                continue
            if r['Class'] not in classes:
                bad_class[r['Class']] += 1
                continue
            src = Path(r[source_col])
            if not src.is_file():
                raise SystemExit('source image missing: %s (row %s)' % (src, r.get('SampleId', '?')))
            rows.append((r, src))
    if bad_split or bad_class:
        raise SystemExit('manifest rows that cannot be used: unknown split value (allowed: %s and %s) %s, class not in class_map %s'
                         % (list(splits), list(OUTSIDE_SPLITS), dict(bad_split), dict(bad_class)))
    if not rows:
        raise SystemExit('no rows selected from %s (split column %s, filters %s); nothing was written'
                         % (manifest, split_col, ['%s=%s' % w for w in where]))
    if outside:
        print('skipped %d rows outside the dataset: %s' % (sum(outside.values()), dict(outside)))

    provenance = [c for c in PROVENANCE if c in rows[0][0]]
    ids, names = [], Counter()
    for r, src in rows:
        sid = split_free_id(r[source_col])
        for col, value in zip(provenance, sid):          # same order as the id: game, frame, cell, class
            if r[col] != '' and str(r[col]) != str(value):
                raise SystemExit('column %s (%r) does not agree with the id %r parsed from %s (row %s)'
                                 % (col, r[col], '_'.join([sid[0], sid[1], 's%02d' % sid[2], sid[3]]), r[source_col], r.get('SampleId', '?')))
        names[file_name(r[split_col], sid)] += 1
        ids.append(sid)
    clash = [n for n, k in names.items() if k > 1]
    if clash:
        raise SystemExit('two manifest rows map to the same file name, e.g. %s' % clash[:5])

    for sp in splits:                                    # fresh directories, never merged with old content
        if (out / sp).exists():
            shutil.rmtree(out / sp)
    manifest_rows = []
    for (r, src), sid in zip(rows, ids):
        sp = r[split_col]
        old_id, old_split = r.get('SampleId') or stem_of(src), old_split_of(src)
        dst = out / sp / cdir[r['Class']] / file_name(sp, sid)
        dst.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(src, dst)
        digest = hashlib.sha256(dst.read_bytes()).hexdigest()
        if digest != hashlib.sha256(src.read_bytes()).hexdigest():
            raise SystemExit('copy differs from source: %s' % dst)
        manifest_rows.append({'split': sp, 'class': r['Class'], 'game': sid[0],
                              'split_free_id': '_'.join([sid[0], sid[1], 's%02d' % sid[2], sid[3]]),
                              'file': dst.relative_to(out).as_posix(), 'old_id': old_id, 'old_split': old_split,
                              'renamed': '1' if old_split != sp else '0',
                              'source': str(src), 'sha256': digest})
    counts = {sp: {c: 0 for c in classes} for sp in splits}
    for m in manifest_rows:
        counts[m['split']][m['class']] += 1
    games = {sp: sorted({m['game'] for m in manifest_rows if m['split'] == sp}) for sp in splits}
    json.dump({'classes': classes, 'class_to_dir': cdir, 'split_counts': counts, 'games': games, 'input_size': 64,
               'naming': '<split>_<game>_<frame>_s<cell>_<class>.png ; the leading token is always the directory split'},
              open(out / 'dataset_config.json', 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
    shutil.copy2(class_map, out / 'class_map.json')
    with open(out / 'manifest.csv', 'w', newline='', encoding='utf-8-sig') as fh:
        w = csv.DictWriter(fh, fieldnames=['split', 'class', 'game', 'split_free_id', 'file', 'old_id', 'old_split', 'renamed',
                                           'source', 'sha256'])
        w.writeheader()
        w.writerows(manifest_rows)
    with open(out / 'IMAGE_SHA256SUMS.txt', 'w', encoding='utf-8') as fh:
        for m in sorted(manifest_rows, key=lambda m: m['file']):
            fh.write('%s  %s\n' % (m['sha256'], m['file']))
    sums = {sp: hashlib.sha256('\n'.join(sorted(m['sha256'] for m in manifest_rows if m['split'] == sp)).encode()).hexdigest()
            for sp in splits}
    return {'images': len(manifest_rows), 'split_col': split_col, 'counts': {sp: sum(counts[sp].values()) for sp in splits},
            'games': games, 'renamed_from_old_split': sum(int(m['renamed']) for m in manifest_rows),
            'provenance_columns_checked': provenance, 'content_fingerprint': sums}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--manifest', required=True)
    ap.add_argument('--class_map', required=True)
    ap.add_argument('--out', required=True)
    ap.add_argument('--split-col', required=True,
                    help='the ONE column that holds the target split of this dataset (no default: manifests can carry several split columns)')
    ap.add_argument('--ignore-split-col', action='append', default=[],
                    help='another split column of the manifest that is NOT the target (repeatable); needed when there is more than one')
    ap.add_argument('--where', action='append', default=[], metavar='COL=VALUE',
                    help='keep only rows with COL == VALUE (repeatable), e.g. --where InManifest_v2=1')
    ap.add_argument('--source-col', default='ModelInputPath')
    ap.add_argument('--splits', default='train,val,test')
    ap.add_argument('--force', action='store_true')
    a = ap.parse_args()
    wheres = [tuple(w.split('=', 1)) for w in a.where]
    if any(len(w) != 2 or not w[1] for w in wheres):
        raise SystemExit('--where expects COL=VALUE')
    res = assemble(a.manifest, a.class_map, a.out, a.split_col, a.source_col, tuple(a.splits.split(',')), a.force,
                   tuple(a.ignore_split_col), tuple(wheres))
    print(json.dumps(res, ensure_ascii=False, indent=1))


if __name__ == '__main__':
    sys.exit(main())
