# -*- coding: utf-8 -*-
"""Package v2 Colab bundle into a NEW zip (v1 bundle untouched)."""
import hashlib
from pathlib import Path

PROJ = Path('F:/dev/jieqi-piece-classifier_v2')
PKG = PROJ / 'packages'
PKG.mkdir(exist_ok=True)
zpath = PKG / 'jieqi_piece14_colab_bundle_v2.zip'

import zipfile
with zipfile.ZipFile(zpath, 'w', zipfile.ZIP_DEFLATED) as z:
    for name in ['README.md', 'class_map.json', 'dataset_config.json', 'requirements-colab.txt']:
        z.write(PROJ / name, name)
    for sp in ('train', 'val', 'test'):
        for f in sorted((PROJ / 'dataset' / sp).rglob('*.png')):
            z.write(f, str(f.relative_to(PROJ)))
    for f in sorted((PROJ / 'scripts').glob('*.py')):
        z.write(f, str(f.relative_to(PROJ)))
    z.write(PROJ / 'notebooks/train_jieqi_piece14_colab.ipynb',
            'notebooks/train_jieqi_piece14_colab.ipynb')

sha = hashlib.sha256(zpath.read_bytes()).hexdigest()
(PROJ / 'BUNDLE_SHA256.txt').write_text(f'{sha}  jieqi_piece14_colab_bundle_v2.zip\n', encoding='utf-8')
print('v2 bundle', zpath.stat().st_size, 'bytes')
print('sha256', sha)
# confirm no holdout
with zipfile.ZipFile(zpath) as z:
    n = z.namelist()
    print('entries', len(n), 'holdout?', any('g012' in x or 'g015' in x or 'holdout' in x for x in n))
