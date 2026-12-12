# -*- coding: utf-8 -*-
"""Check an exported piece-classifier ONNX file (round-2 tool).

Reads only the ONNX file and class_map.json; it does not need the weights. Checks that the
file is self-contained, that its metadata agrees with class_map.json, that it loads in
onnxruntime, and that its output is a finite [batch, 14] tensor. The PyTorch-versus-ONNX
comparison is done by export_onnx.py at export time, where the weights are available.

Usage:
  python verify_onnx.py --onnx jieqi_piece14.onnx --class_map class_map.json
"""
import argparse
import hashlib
import json
import sys
from pathlib import Path

import numpy as np


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--onnx', required=True)
    ap.add_argument('--class_map', required=True)
    a = ap.parse_args()
    import onnx
    import onnxruntime as ort

    raw = Path(a.onnx).read_bytes()
    m = onnx.load(str(a.onnx))
    onnx.checker.check_model(m)
    classes = json.load(open(a.class_map, encoding='utf-8'))['classes']
    meta = {p.key: p.value for p in m.metadata_props}
    so = ort.SessionOptions(); so.log_severity_level = 3
    sess = ort.InferenceSession(str(a.onnx), providers=['CPUExecutionProvider'], sess_options=so)
    ins, outs = sess.get_inputs(), sess.get_outputs()
    x = np.random.default_rng(0).standard_normal((8, 3, 64, 64)).astype(np.float32)
    y = sess.run(None, {ins[0].name: x})[0]
    res = {
        'file': str(a.onnx), 'bytes': len(raw), 'sha256': hashlib.sha256(raw).hexdigest(),
        'opset': [[o.domain or 'ai.onnx', o.version] for o in m.opset_import], 'ir_version': m.ir_version,
        'external_tensors': sum(1 for t in m.graph.initializer if t.data_location == onnx.TensorProto.EXTERNAL),
        'inputs': [[i.name, i.shape, i.type] for i in ins], 'outputs': [[o.name, o.shape, o.type] for o in outs],
        'metadata_classes': meta.get('classes'), 'metadata_matches_class_map': meta.get('classes') == ','.join(classes),
        'run_output_shape': list(y.shape), 'output_finite': bool(np.isfinite(y).all()),
        'output_is_logits_not_probabilities': bool(np.abs(np.exp(y).sum(-1) - 1).max() > 1e-3),
    }
    print(json.dumps(res, ensure_ascii=False, indent=1))
    bad = []
    if res['external_tensors']:
        bad.append('%d tensors point to external files' % res['external_tensors'])
    if not res['metadata_matches_class_map']:
        bad.append('class order metadata does not match class_map.json')
    if list(y.shape) != [8, len(classes)] or not res['output_finite']:
        bad.append('unexpected output %s' % (y.shape,))
    if not res['output_is_logits_not_probabilities']:
        bad.append('output already sums to 1; the contract says raw logits')
    print('ONNX VERIFY', 'FAILED: ' + '; '.join(bad) if bad else 'OK')
    sys.exit(1 if bad else 0)


if __name__ == '__main__':
    main()
