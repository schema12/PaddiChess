# -*- coding: utf-8 -*-
"""Package the Colab bundle ZIP (excludes holdout, reports, packages, __pycache__)."""
import hashlib, json, shutil
from pathlib import Path

PROJ = Path('F:/dev/jieqi-piece-classifier')
PKG = PROJ / 'packages'
PKG.mkdir(parents=True, exist_ok=True)
zpath = PKG / 'jieqi_piece14_colab_bundle.zip'
if zpath.exists():
    zpath.unlink()

import zipfile
INCLUDE = ['README.md', 'class_map.json', 'dataset_config.json', 'requirements-colab.txt']
with zipfile.ZipFile(zpath, 'w', zipfile.ZIP_DEFLATED, compresslevel=6) as z:
    for name in INCLUDE:
        p = PROJ / name
        if p.exists():
            z.write(p, name)
    for sp in ('train', 'val', 'test'):
        for f in sorted((PROJ / 'dataset' / sp).rglob('*.png')):
            z.write(f, str(f.relative_to(PROJ)))
    for f in sorted((PROJ / 'scripts').glob('*.py')):
        z.write(f, str(f.relative_to(PROJ)))
    nb = PROJ / 'notebooks' / 'train_jieqi_piece14_colab.ipynb'
    z.write(nb, 'notebooks/train_jieqi_piece14_colab.ipynb')

sha = hashlib.sha256(zpath.read_bytes()).hexdigest()
(PROJ / 'BUNDLE_SHA256.txt').write_text(
    f'{sha}  jieqi_piece14_colab_bundle.zip\n', encoding='utf-8')
print('bundle', zpath.stat().st_size, 'bytes')
print('sha256', sha)
