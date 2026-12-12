# -*- coding: utf-8 -*-
"""Build the round-2 training script from the round-1 one and record the difference.

Source: the original v2 scripts/train.py -> the round-1 patch (apply_train_patch.apply,
reproduces byte for byte the train.py that ran R1, sha256 acb97d5d...) -> one further
change for round 2: RandomRotation(4) is removed from the training augmentation.

Why: the round-2 input rule is "crop from the original screenshot, no orientation flip
or rotation; training and inference use the same original-orientation preprocessing".
The +/-4 degree random rotation was a training-only jitter. It is not a flip and was not
used at validation, test or inference, but it is a rotation of the training input, so the
default round-2 script drops it. Restore the line to get the round-1 behaviour back.

Usage: python build_r2_train.py --orig <v2 scripts/train.py> --out <this directory>
"""
import argparse
import difflib
import hashlib
import importlib.util
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
R1_SHA = 'acb97d5dcbcc30a3f4d4d6ce9719dba40077ba0e93e0729ee852b164d3ee6d38'
ROTATION_LINE = "            transforms.RandomRotation(4),                 # small rotation only\n"


def sha(t):
    return hashlib.sha256(t.encode('utf-8')).hexdigest()


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--orig', required=True)
    ap.add_argument('--out', default=str(HERE))
    a = ap.parse_args()
    spec = importlib.util.spec_from_file_location('apply_train_patch', HERE.parent / 'apply_train_patch.py')
    atp = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(atp)
    r1 = atp.apply(Path(a.orig).read_text(encoding='utf-8').replace('\r\n', '\n'))
    assert sha(r1) == R1_SHA, 'round-1 train.py does not reproduce: %s' % sha(r1)
    assert r1.count(ROTATION_LINE) == 1, r1.count(ROTATION_LINE)
    r2 = r1.replace(ROTATION_LINE, '')
    compile(r2, 'train.py', 'exec')
    diff = '\n'.join(difflib.unified_diff(r1.splitlines(), r2.splitlines(), 'train.py (R1, as run)',
                                          'train.py (R2)', lineterm='', n=2)) + '\n'
    out = Path(a.out)
    out.mkdir(parents=True, exist_ok=True)
    for name, text in (('train.py', r2), ('train_r1_to_r2.diff', diff)):
        (out / name).write_bytes(text.encode('utf-8'))
        print('%-22s sha256 %s  lines %d' % (name, sha(text), len(text.splitlines())))
    (out / 'train_r1_as_run.py').write_bytes(r1.encode('utf-8'))
    print('train_r1_as_run.py    sha256 %s  (the script that ran R1, kept for reference)' % sha(r1))


if __name__ == '__main__':
    sys.exit(main())
