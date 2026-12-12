# -*- coding: utf-8 -*-
"""Verify a piece-classifier dataset directory (round-2 tool).

What was wrong in round 1: verify_dataset.py opened cfg['source_manifest'], a key that the v2
dataset_config.json does not have (and a path that only exists on one PC), so it crashed with
KeyError before reaching the game-isolation check.

Fix: everything is checked from the dataset directory itself plus class_map.json. No manifest
file is needed. dataset_config.json is optional and only used for the expected counts.

Checks (FAIL stops with exit code 1, WARN is reported only):
  FAIL  class directory set equals class_to_dir values
  FAIL  every image opens, is RGB and has the expected size
  FAIL  the class token in the file name equals the class of its directory
  FAIL  counts equal dataset_config.json (when --config is given)
  FAIL  games of each split equal the "games" entry of dataset_config.json (when it has one; the v2 config has none)
  FAIL  a GameId appears in more than one split directory
  FAIL  a file name carries the split twice (<split>_<split>_<game>_...)
  FAIL  the same (game, frame, cell) is present in two splits
  FAIL  --forbid-games names occur (holdout protection)
  FAIL  --val-games / --test-games do not match exactly (when given)
  FAIL  file-name split prefix differs from the directory (only with --strict-names)
  WARN  file-name split prefix differs from the directory (without --strict-names; the archived v2 has 539 such files)
  WARN  a class directory is empty or missing (FAIL with --require-all-classes)
  WARN  identical image content twice inside one split

File names are expected as  <split>_<game>_<frame>_s<cell>_<class>.png  ; the GameId is the
second token and is what the isolation check uses.

Usage:
  python verify_dataset.py --root <dataset root> --class_map class_map.json [--config dataset_config.json]
                            [--strict-names] [--require-all-classes] [--forbid-games g012,g015]
"""
import argparse
import hashlib
import json
import re
import sys
from collections import Counter, defaultdict
from pathlib import Path

from PIL import Image

NAME = re.compile(r'^(train|val|test)_([A-Za-z0-9]+)_(.+)_s(\d{2})_([A-Za-z])\.png$')
SPLITS = ('train', 'val', 'test')


def verify(root, classes, class_to_dir, expected=None, size=64, strict_names=False, require_all_classes=False,
           forbid_games=(), val_games=None, test_games=None, expected_games=None):
    fails, warns, facts = [], [], {}
    games, keys = defaultdict(set), defaultdict(set)
    per_split_stale = {}
    total = 0
    for sp in SPLITS:
        d = root / sp
        if not d.is_dir():
            fails.append('missing split directory: %s' % d)
            continue
        found_dirs = sorted(p.name for p in d.iterdir() if p.is_dir())
        if found_dirs != sorted(class_to_dir.values()):
            fails.append('%s: class directories %s != %s' % (sp, found_dirs, sorted(class_to_dir.values())))
        counts = {c: 0 for c in classes}
        stale_prefixes = Counter()
        for c in classes:
            cd = d / class_to_dir[c]
            files = sorted(p for p in cd.glob('*.png')) if cd.is_dir() else []
            if not files:
                (fails if require_all_classes else warns).append('%s: class %s has no images' % (sp, c))
            for p in files:
                total += 1
                counts[c] += 1
                m = NAME.match(p.name)
                if not m:
                    fails.append('unparsable file name: %s' % p)
                    continue
                fsp, game, frame, cell, fcls = m.groups()
                if game in SPLITS:
                    fails.append('file name carries the split twice: %s' % p.name)
                    continue
                if fcls != c:
                    fails.append('class in name (%s) != directory class (%s): %s' % (fcls, c, p.name))
                if fsp != sp:
                    stale_prefixes['%s -> carries %s_' % (sp, fsp)] += 1
                games[game].add(sp)
                keys[(game, frame, cell)].add(sp)
                try:
                    with Image.open(p) as im:
                        im.verify()
                    with Image.open(p) as im:
                        if im.mode != 'RGB' or im.size != (size, size):
                            fails.append('%s is %s %s, expected RGB %dx%d' % (p.name, im.mode, im.size, size, size))
                except Exception as e:                                   # noqa: BLE001 - any decode problem is a failure
                    fails.append('unreadable image %s: %r' % (p.name, e))
        if expected is not None and counts != {c: expected[sp].get(c, 0) for c in classes}:
            fails.append('%s: counts %s != dataset_config %s' % (sp, counts, {c: expected[sp].get(c, 0) for c in classes}))
        facts[sp] = counts
        per_split_stale[sp] = stale_prefixes
    for g, s in games.items():
        if len(s) > 1:
            fails.append('game %s appears in %s' % (g, sorted(s)))
    for k, s in keys.items():
        if len(s) > 1:
            fails.append('cell %s appears in %s' % (k, sorted(s)))
    for g in forbid_games:
        if g in games:
            fails.append('forbidden game %s is present in %s' % (g, sorted(games[g])))
    if val_games is not None and {g for g, s in games.items() if s == {'val'}} != set(val_games):
        fails.append('val games %s != %s' % (sorted(g for g, s in games.items() if s == {'val'}), sorted(val_games)))
    if test_games is not None and {g for g, s in games.items() if s == {'test'}} != set(test_games):
        fails.append('test games %s != %s' % (sorted(g for g, s in games.items() if s == {'test'}), sorted(test_games)))
    found_games = {s: sorted(g for g, v in games.items() if v == {s}) for s in SPLITS}
    if expected_games is not None:
        for sp, want in expected_games.items():
            if found_games.get(sp) != sorted(want):
                fails.append('%s games %s != dataset_config %s' % (sp, found_games.get(sp), sorted(want)))
    stale_total = {sp: sum(per_split_stale[sp].values()) for sp in SPLITS}
    if sum(stale_total.values()):
        detail = ', '.join('%s %d' % (sp, n) for sp, n in stale_total.items() if n)
        msg = '%d file names carry another split prefix (%s); the directory is the real split' % (sum(stale_total.values()), detail)
        (fails if strict_names else warns).append(msg)
    facts['total_images'] = total
    facts['games'] = found_games
    return fails, warns, facts


def duplicate_content(root):
    """Images with identical bytes inside one split (a copy, not a new sample)."""
    out = {}
    for sp in SPLITS:
        d = root / sp
        if not d.is_dir():
            continue
        seen = Counter()
        for p in d.rglob('*.png'):
            seen[hashlib.sha256(p.read_bytes()).hexdigest()] += 1
        out[sp] = sum(v - 1 for v in seen.values() if v > 1)
    return out


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--root', required=True)
    ap.add_argument('--class_map', required=True)
    ap.add_argument('--config', help='dataset_config.json with split_counts (and, if present, games); optional')
    ap.add_argument('--size', type=int, default=64)
    ap.add_argument('--strict-names', action='store_true', help='fail when the name prefix is not the directory split')
    ap.add_argument('--require-all-classes', action='store_true')
    ap.add_argument('--forbid-games', default='')
    ap.add_argument('--val-games', default=None)
    ap.add_argument('--test-games', default=None)
    a = ap.parse_args()
    cmap = json.load(open(a.class_map, encoding='utf-8'))
    cfg = json.load(open(a.config, encoding='utf-8')) if a.config else {}
    expected, expected_games = cfg.get('split_counts'), cfg.get('games')
    split = lambda s: sorted(x for x in s.split(',') if x) if s is not None else None   # noqa: E731
    root = Path(a.root)
    fails, warns, facts = verify(root, cmap['classes'], cmap['class_to_dir'], expected, a.size, a.strict_names,
                                 a.require_all_classes, [x for x in a.forbid_games.split(',') if x],
                                 split(a.val_games), split(a.test_games), expected_games)
    dup = duplicate_content(root)
    for sp, n in dup.items():
        if n:
            warns.append('%s: %d images are byte-identical copies of another image in the same split' % (sp, n))
    for sp in SPLITS:
        if sp in facts:
            print('%-5s images=%5d classes=%2d games=%d' % (sp, sum(facts[sp].values()), len(facts[sp]), len(facts['games'][sp])))
    for w in warns:
        print('WARN', w)
    for f in fails:
        print('FAIL', f)
    print('VERIFY', 'FAILED (%d)' % len(fails) if fails else 'OK', '| warnings: %d' % len(warns))
    sys.exit(1 if fails else 0)


if __name__ == '__main__':
    main()
