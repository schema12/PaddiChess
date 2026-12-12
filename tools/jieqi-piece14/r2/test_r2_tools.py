# -*- coding: utf-8 -*-
"""Independent verification of the round-2 tools. Runs locally, trains nothing, reads sources only.

  python test_r2_tools.py --dataset <v2 dataset root> --class_map <class_map.json> --config <dataset_config.json>
                          --manifest <dataset_manifest_v2.csv>

Every check prints PASS or FAIL; the exit code is 1 if anything failed. Temporary directories
are created under the system temp dir and removed afterwards.
"""
import argparse
import csv
import hashlib
import importlib.util
import json
import shutil
import sys
import tempfile
import types
import inspect
from collections import Counter
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent
NL = '\n'
RESULTS = []


def check(name, ok, detail=''):
    RESULTS.append((name, bool(ok), str(detail)))
    print(('PASS ' if ok else 'FAIL ') + name, '|', detail, flush=True)


def load(name, file):
    spec = importlib.util.spec_from_file_location(name, HERE / file)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def sha(p):
    return hashlib.sha256(Path(p).read_bytes()).hexdigest()


def run(cmd):
    import subprocess
    p = subprocess.run([sys.executable] + cmd, capture_output=True, text=True)
    return p.returncode, p.stdout + p.stderr


# ------------------------------------------------------------------ 1. R2 train.py: what reaches the model
def trace_transforms(train, dataset, classes, cdir):
    import torch
    from torchvision import transforms
    import torchvision.transforms.functional as F
    from torch.utils.data import DataLoader
    from PIL import Image
    calls = []
    rec = types.SimpleNamespace()
    for n in dir(F):
        fn = getattr(F, n)
        if inspect.isfunction(fn) and not n.startswith('_'):
            def make(nm, f):
                def w(*a, **k):
                    if nm == 'rotate':
                        calls.append((nm, float(a[1]) if len(a) > 1 else float(k.get('angle', 0))))
                    else:
                        calls.append((nm, None))
                    return f(*a, **k)
                return w
            setattr(rec, n, make(n, fn))
    real = transforms.transforms.F
    transforms.transforms.F = rec
    try:
        tr_tf, ev_tf = train.build_transforms(augment=True)
        ds = train.make_dataset(dataset / 'train', ev_tf, classes, cdir)
        imgs = [Image.open(p).convert('RGB') for p, _ in ds.samples[:200]]
        calls.clear(); [tr_tf(im) for im in imgs]; aug = list(calls)
        calls.clear(); [ev_tf(im) for im in imgs]; ev = list(calls)
        dst = train.make_dataset(dataset / 'train', tr_tf, classes, cdir)
        calls.clear(); batch = next(iter(DataLoader(dst, batch_size=32, shuffle=True, num_workers=0))); fed = list(calls)
    finally:
        transforms.transforms.F = real
    danger = {'hflip', 'vflip', 'rot90', 'affine', 'perspective', 'elastic_transform', 'adjust_hue', 'adjust_saturation', 'invert'}
    summ = lambda c: {'rotations': [a for n, a in c if n == 'rotate'],
                      'danger': dict(Counter(n for n, _ in c if n in danger)),
                      'functions': sorted({n for n, _ in c})}
    return summ(aug), summ(ev), summ(fed), tuple(batch[0].shape), ev_tf


def test_train(a):
    import torch
    r2 = load('train_r2', 'train.py')
    r1 = load('train_r1', 'train_r1_as_run.py')
    cmap = json.load(open(a.class_map, encoding='utf-8'))
    classes, cdir = cmap['classes'], cmap['class_to_dir']

    aug, ev, fed, shape, ev_tf = trace_transforms(r2, a.dataset, classes, cdir)
    check('R2 train.py: training augmentation makes no rotation', len(aug['rotations']) == 0, '%d rotate calls on 200 images' % len(aug['rotations']))
    check('R2 train.py: no flip / mirror / 90-degree / colour-shift call in augmentation, eval or the batch fed to the model',
          not aug['danger'] and not ev['danger'] and not fed['danger'], (aug['danger'], ev['danger'], fed['danger']))
    check('R2 train.py: validation/test preprocessing is resize + to_tensor + normalize only',
          ev['functions'] == ['normalize', 'resize', 'to_tensor'], ev['functions'])
    check('R2 train.py: the batch fed to the model is 3-channel 64x64', shape[1:] == (3, 64, 64), shape)

    aug1, _, _, _, _ = trace_transforms(r1, a.dataset, classes, cdir)
    check('negative control: the same test DOES detect the +/-4 degree rotation of the R1 script',
          len(aug1['rotations']) == 200 and max(abs(x) for x in aug1['rotations']) <= 4.0,
          '%d rotate calls, max |angle| %.2f' % (len(aug1['rotations']), max(abs(x) for x in aug1['rotations'])))

    # label order: label i is classes[i], proven from directory and file name for every sample
    bad = 0; n = 0
    for sp in ('train', 'val', 'test'):
        ds = r2.make_dataset(a.dataset / sp, ev_tf, classes, cdir)
        for p, t in ds.samples:
            n += 1
            stem = Path(p).stem
            if Path(p).parent.name != cdir[classes[t]] or stem.rsplit('_', 1)[1] != classes[t]:
                bad += 1
    check('R2 train.py: label index == class_map index for every sample (directory and file name agree)', bad == 0, '%d samples, %d wrong' % (n, bad))

    model = r2.make_model(len(classes), pretrained=False)
    model.eval()
    ds = r2.make_dataset(a.dataset / 'val', ev_tf, classes, cdir)
    from torch.utils.data import DataLoader
    probs, yy, _ = r2.predict_probs(model, DataLoader(ds, batch_size=16, shuffle=False, num_workers=0), torch.device('cpu'))
    check('R2 train.py: forward pass works (untrained weights, no training step)', probs.shape == (len(ds), len(classes)) and np.isfinite(probs).all(), probs.shape)


# ------------------------------------------------------------------ 2. evaluate.py against the real round-1 test result
R1 = {'support': {'R': 14, 'N': 11, 'B': 11, 'A': 4, 'K': 14, 'C': 16, 'P': 32, 'r': 9, 'n': 17, 'b': 16, 'a': 12, 'k': 15, 'c': 4, 'p': 38},
      'errors': [('B', 'R', 1), ('a', 'p', 3)],
      'expected': {'R': (0.9333, 1.0, 0.9655), 'B': (1.0, 0.9091, 0.9524), 'a': (1.0, 0.75, 0.8571), 'p': (0.9268, 1.0, 0.9620), 'N': (1.0, 1.0, 1.0)}}


def test_evaluate(a, tmp):
    cmap = json.load(open(a.class_map, encoding='utf-8'))
    classes = cmap['classes']
    y, pred = [], []
    for c, n in R1['support'].items():
        y += [classes.index(c)] * n
        pred += [classes.index(c)] * n
    for t, p, k in R1['errors']:                    # turn the last k samples of class t into predictions p
        idx = [i for i in range(len(y) - 1, -1, -1) if y[i] == classes.index(t)][:k]
        for i in idx:
            pred[i] = classes.index(p)
    rng = np.random.default_rng(0)
    probs = rng.random((len(y), len(classes))) * 0.05
    for i in range(len(y)):
        probs[i, pred[i]] += 0.9
    probs /= probs.sum(1, keepdims=True)
    npz = tmp / 'r1_test_confusion.npz'
    np.savez(npz, probs=probs, labels=np.array(y), preds=np.array(pred), paths=np.array(['x/%d.png' % i for i in range(len(y))]), classes=np.array(classes))
    ev = load('evaluate_r2', 'evaluate.py')
    res = ev.analyze(probs, np.array(y), classes)
    got = {r['class']: (round(r['precision'], 4), round(r['recall'], 4), round(r['f1'], 4)) for r in res['per_class']}
    ok = all(got[c] == e for c, e in R1['expected'].items())
    check('evaluate.py reproduces the per-class precision / recall / F1 of the real R1 test result', ok, {c: got[c] for c in R1['expected']})
    s = res['summary']
    check('evaluate.py reproduces R1 top-1 0.9812, macro P 0.9900 / R 0.9756 / F1 0.9812 (exact: (12 + 10/11 + 9/12) / 14)',
          (round(s['top1_accuracy'], 4), round(s['macro_precision'], 4), round(s['macro_recall'], 4), round(s['macro_f1'], 4)) == (0.9812, 0.99, 0.9756, 0.9812),
          (round(s['top1_accuracy'], 4), round(s['macro_precision'], 4), round(s['macro_recall'], 4), round(s['macro_f1'], 4)))
    check('evaluate.py reports the R1 targeted confusions (R<->N 0, r<->n 0, red<->black 0) and 0 high-confidence errors by construction',
          res['targeted_confusions'] == {'R->N': 0, 'N->R': 0, 'r->n': 0, 'n->r': 0} and sum(res['same_piece_red_black'].values()) == 0
          and res['off_diagonal'] == [['B', 'R', 1], ['a', 'p', 3]] and len(res['errors']) == 4, res['off_diagonal'])
    # a rotated label order must be refused
    wrong = np.load(npz)
    np.savez(tmp / 'wrong_order.npz', probs=wrong['probs'], labels=wrong['labels'], classes=np.array(classes[::-1]))
    rc, out = run([str(HERE / 'evaluate.py'), '--probs', str(tmp / 'wrong_order.npz'), '--class_map', a.class_map, '--out', str(tmp / 'ev_wrong')])
    check('evaluate.py refuses probabilities whose stored class order differs from class_map.json', rc != 0 and 'class order' in out, out.strip().splitlines()[-1][:120])
    # a sample predicted as the black twin of its red class is reported as a cross-side error
    y2 = np.array([classes.index('R'), classes.index('n')]); p2 = np.array([classes.index('r'), classes.index('N')])
    pr = np.zeros((2, len(classes))); pr[np.arange(2), p2] = 1.0
    r2res = ev.analyze(pr, y2, classes)
    check('evaluate.py counts a red->black mistake as a cross-side error and as same-piece red<->black',
          r2res['summary']['cross_side_errors_red_black'] == 2 and r2res['same_piece_red_black']['Rr'] == 1 and r2res['same_piece_red_black']['Nn'] == 1,
          r2res['same_piece_red_black'])


# ------------------------------------------------------------------ 3. verify_dataset.py
def copy_dataset(src, dst):
    shutil.copytree(src, dst)


def test_verify(a, tmp):
    V = str(HERE / 'verify_dataset.py')
    base = [V, '--root', str(a.dataset), '--class_map', a.class_map, '--config', a.config]
    rc, out = run(base)
    check('verify_dataset.py passes on the v2 dataset without needing any manifest file',
          rc == 0 and 'VERIFY OK' in out, out.strip().splitlines()[-1])
    check('verify_dataset.py reports the known v2 naming issue as a warning (539 files), not as a failure',
          '539 file names carry another split prefix' in out, [l for l in out.splitlines() if 'carry another split prefix' in l])
    rc, out = run(base + ['--strict-names'])
    check('verify_dataset.py --strict-names fails on v2 because of the 539 stale prefixes', rc != 0 and '539 file names carry another split prefix' in out,
          [l for l in out.splitlines() if '539 file names' in l])

    def scenario(name, mutate, extra=(), expect='', must_fail=True):
        d = tmp / name
        if d.exists():
            shutil.rmtree(d)
        copy_dataset(a.dataset, d)
        mutate(d)
        rc, out = run([V, '--root', str(d), '--class_map', a.class_map] + list(extra))
        hit = expect in out and (rc != 0) == must_fail
        check('verify_dataset.py %s: %s' % ('catches' if must_fail else 'accepts', name), hit, out.strip().splitlines()[-1][:150])
        return rc, out

    def leak(d):
        f = next((d / 'val' / 'black_p').glob('*.png')); shutil.copy2(f, d / 'train' / 'black_p' / f.name)
    scenario('a val image copied into train (same game in two splits)', leak, (), "appears in ['train', 'val']")

    def wrong_class(d):
        f = next((d / 'test' / 'red_B').glob('*.png')); shutil.move(str(f), str(d / 'test' / 'red_K' / f.name))
    scenario('a file moved into another class directory without renaming', wrong_class, (), 'class in name')

    def corrupt(d):
        f = next((d / 'train' / 'black_n').glob('*.png')); Path(f).write_bytes(Path(f).read_bytes()[:200])
    scenario('a truncated PNG', corrupt, (), 'unreadable image')

    scenario('a holdout game that must not be present', lambda d: None, ['--forbid-games', 'B013'], 'forbidden game B013')

    def drop_class(d):
        shutil.rmtree(d / 'val' / 'black_r')
    scenario('a class with no images in val when every class is required', drop_class, ['--require-all-classes'], 'has no images')

    scenario('wrong validation games', lambda d: None, ['--val-games', 'C001,C003'], 'val games')

    def duplicate(d):
        f = next((d / 'train' / 'black_c').glob('*.png'))
        head, tail = f.name.rsplit('_s', 1)             # tail = NN_<class>.png
        other = '91' if tail[:2] != '91' else '92'      # same game and frame, another cell number
        shutil.copy2(f, f.with_name(head + '_s' + other + tail[2:]))
    scenario('a byte-identical copy under another name (warning, not a failure)', duplicate, (), 'byte-identical copies', must_fail=False)

    def doubled(d):
        f = next((d / 'train' / 'black_n').glob('*.png')); shutil.move(str(f), str(f.with_name('train_' + f.name)))
    scenario('a file name with the split written twice', doubled, (), 'carries the split twice')

    cfg = json.loads(Path(a.config).read_text(encoding='utf-8'))
    cfg['games'] = dict(GAMES, val=['C001'])
    cfg_path = tmp / 'config_with_wrong_games.json'
    cfg_path.write_text(json.dumps(cfg), encoding='utf-8')
    scenario('games that differ from the ones recorded in dataset_config.json', lambda d: None, ['--config', str(cfg_path)],
             "val games ['C001', 'C002'] != dataset_config ['C001']")
    cfg['games'] = dict(GAMES)
    cfg_path.write_text(json.dumps(cfg), encoding='utf-8')
    scenario('the correct games in dataset_config.json', lambda d: None, ['--config', str(cfg_path)], 'VERIFY OK', must_fail=False)


# ------------------------------------------------------------------ 4. assemble_dataset.py
KNOWN = {'train': 'bdda276a211a7b3d1116500b3e8b5c707e0d8faccfb7e31936d55249ecb7f1f3',
         'val': '6eae68dee3059c880a42216a42771f8e151b68d3b0eab38f896587c4b7711b82',
         'test': '6d35fe9f07f6b88ddf756c9090f68267c6a22ea72d543ed8a9294a32355894de'}
# The v2 split as the user specified it: Val = C001, C002; Test = B013, B014, C003; Train = the other 20 games.
# Holdout g012 / g015 are in none of them.
GAMES = {'train': ['A00%d' % i for i in range(1, 10)] + ['B%03d' % i for i in range(1, 12)],
         'val': ['C001', 'C002'], 'test': ['B013', 'B014', 'C003']}


def test_assemble(a, tmp):
    base = [str(HERE / 'assemble_dataset.py'), '--manifest', str(a.manifest), '--class_map', str(a.class_map)]
    ok = ['--split-col', 'Split_v2', '--ignore-split-col', 'Split']       # Split_v2 is the real split, Split the old v1 one

    def attempt(tag, extra):
        d = tmp / ('assemble_' + tag)
        rc, out = run(base + ['--out', str(d)] + extra)
        return rc, out, d

    rc, o, d = attempt('no_split_col', [])
    check('assemble_dataset.py has no default split column', rc != 0 and '--split-col' in o, o.strip().splitlines()[-1][:150])
    rc, o, d = attempt('twin', ['--split-col', 'Split_v2'])
    check('assemble_dataset.py refuses to guess when the manifest has a second split column (Split = old v1, Split_v2 is the real one)',
          rc != 0 and 'Refusing to guess' in o, o.strip().splitlines()[-1][:150])
    check('... and has written nothing', not d.exists(), 'directory absent' if not d.exists() else 'directory exists')
    rc, o, d = attempt('empty_filter', ok + ['--where', 'InManifest_v2=0'])
    check('assemble_dataset.py refuses a row filter that selects nothing', rc != 0 and 'no rows selected' in o, o.strip().splitlines()[-1][:120])
    rc, o, d = attempt('unknown_split', ['--split-col', 'Class', '--ignore-split-col', 'Split', '--ignore-split-col', 'Split_v2'])
    check('assemble_dataset.py stops on split values it does not know instead of dropping the rows',
          rc != 0 and 'unknown split value' in o, o.strip().splitlines()[-1][:150])
    rc, o, d = attempt('missing_where_column', ok + ['--where', 'NoSuchColumn=1'])
    check('assemble_dataset.py stops on a --where column the manifest does not have', rc != 0 and 'has no column' in o, o.strip().splitlines()[-1][:150])

    out = tmp / 'assembled'
    rc, res = run(base + ['--out', str(out)] + ok)
    check('assemble_dataset.py runs once the other split column is explicitly acknowledged', rc == 0, res.strip().splitlines()[-1][:150])
    if rc != 0:                                          # everything below reads what this run wrote
        shutil.rmtree(out, ignore_errors=True)
        return
    fp, counts, prefixes_bad, doubled = {}, {}, 0, 0
    for sp in ('train', 'val', 'test'):
        files = sorted((out / sp).rglob('*.png'))
        counts[sp] = len(files)
        fp[sp] = hashlib.sha256(NL.join(sorted(sha(p) for p in files)).encode()).hexdigest()
        prefixes_bad += sum(1 for p in files if not p.name.startswith(sp + '_'))
        doubled += sum(1 for p in files if p.name.split('_', 2)[1] in ('train', 'val', 'test'))
    check('assemble_dataset.py: every file name starts with the split of its directory',
          prefixes_bad == 0, '%d wrong of %d' % (prefixes_bad, sum(counts.values())))
    check('assemble_dataset.py: no file name carries a split token where the game id belongs', doubled == 0, doubled)
    check('assemble_dataset.py: image count per split is 1360 / 98 / 213',
          counts == {'train': 1360, 'val': 98, 'test': 213}, counts)
    check('assemble_dataset.py: the images are exactly the v2 images (content fingerprint per split equals the values recorded on Drive)',
          fp == KNOWN, {k: ('equal' if fp[k] == KNOWN[k] else 'DIFFERENT') for k in fp})
    check('assemble_dataset.py: the summary names the games of every split', json.loads(res)['games'] == GAMES, json.loads(res)['games'])
    V = load('piece14_r2_verify', 'verify_dataset.py')
    cmap = json.loads(Path(a.class_map).read_text(encoding='utf-8'))
    cfg_out = json.loads((out / 'dataset_config.json').read_text(encoding='utf-8'))
    fails, warns, facts = V.verify(out, cmap['classes'], cmap['class_to_dir'], cfg_out['split_counts'], strict_names=True,
                                   require_all_classes=True, forbid_games=['g012', 'g015'], val_games=GAMES['val'], test_games=GAMES['test'],
                                   expected_games=cfg_out['games'])
    check('verify_dataset.py, reading the assembled directory itself (strict names, all classes, holdout forbidden, games from the config): no failure',
          not fails and facts['games'] == GAMES and facts['total_images'] == 1671, fails[:3] or facts['games'])
    rows = list(csv.DictReader(open(out / 'manifest.csv', encoding='utf-8-sig')))
    check('assemble_dataset.py: manifest has one row per image with old id, old split, new file and SHA256',
          len(rows) == 1671 and all(r['old_id'] and r['old_split'] and r['file'] and len(r['sha256']) == 64 for r in rows), len(rows))
    renamed = Counter(r['split'] for r in rows if r['renamed'] == '1')
    check('assemble_dataset.py: the mapping records exactly the 539 samples that moved to another split (train 228, val 98, test 213)',
          renamed == {'train': 228, 'val': 98, 'test': 213}, dict(renamed))
    outside = ('train', 'val', 'test')

    def free_of(old_id):                                 # the old id without its leading split token
        head, rest = old_id.split('_', 1)
        return rest if head in outside else old_id
    consistent = all(Path(r['file']).name == r['split'] + '_' + r['split_free_id'] + '.png'
                    and r['file'] == r['split'] + '/' + cmap['class_to_dir'][r['class']] + '/' + Path(r['file']).name
                    and free_of(r['old_id']) == r['split_free_id']
                    and r['old_split'] == ('' if free_of(r['old_id']) == r['old_id'] else r['old_id'].split('_', 1)[0])
                    and r['renamed'] == ('1' if r['old_split'] != r['split'] else '0')
                    and sha(out / r['file']) == r['sha256'] == sha(r['source'])
                    for r in rows)
    check('assemble_dataset.py: every manifest row is self-consistent and the copied bytes equal the source image', consistent,
          '1671 rows' if consistent else 'first bad row: %s' % next(r for r in rows if Path(r['file']).name != r['split'] + '_' + r['split_free_id'] + '.png'))
    rc, out3 = run(base + ['--out', str(out)] + ok)
    check('assemble_dataset.py refuses to overwrite a non-empty directory without --force',
          rc != 0 and 'not empty' in out3, out3.strip().splitlines()[-1][:120])
    shutil.rmtree(out, ignore_errors=True)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--dataset', required=True)
    ap.add_argument('--class_map', required=True)
    ap.add_argument('--config', required=True)
    ap.add_argument('--manifest', required=True)
    a = ap.parse_args()
    for k in ('dataset', 'class_map', 'config', 'manifest'):
        setattr(a, k, Path(getattr(a, k)))
    tmp = Path(tempfile.mkdtemp(prefix='piece14_r2_tools_'))
    try:
        test_train(a)
        test_evaluate(a, tmp)
        test_verify(a, tmp)
        test_assemble(a, tmp)
    finally:
        shutil.rmtree(tmp, ignore_errors=True)
    failed = [r for r in RESULTS if not r[1]]
    print('\n%d checks, %d passed, %d failed' % (len(RESULTS), len(RESULTS) - len(failed), len(failed)))
    sys.exit(1 if failed else 0)


if __name__ == '__main__':
    main()
