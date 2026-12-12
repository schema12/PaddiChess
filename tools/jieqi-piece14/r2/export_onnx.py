# -*- coding: utf-8 -*-
"""Export a trained piece classifier to a single-file ONNX (round-2 tool).

What happened in round 1 with the v2 export_onnx.py:
  - it asked for opset 13, but under torch 2.14 torch.onnx.export is the dynamo exporter,
    which cannot go below opset 18. It tried to downgrade, failed, printed a traceback and
    still exited 0 with an opset-18 model. The caller was told "13" and got 18.
  - the first export stored the weights in a side-car file (<model>.onnx.data), so the
    model was not a single file.
  - it needed onnxscript, which was not in requirements.
None of this changed the numbers of the round-1 model; the final round-1 ONNX was made
single-file by a separate step. This script does all of it in one place and says what it did.

What it does:
  1. exports with the opset that is asked for (default 18, the native one of this exporter);
  2. loads the result, inlines any external weights, and removes the side-car files;
  3. embeds the deployment contract (class order, RGB, size, normalisation, raw logits) as
     ONNX metadata, so infer_piece14.py can read the class order from the model itself;
  4. checks the file with the ONNX checker and re-opens it with onnxruntime;
  5. compares PyTorch and ONNX on random inputs and reports the largest difference;
  6. refuses to finish if the opset, the shapes or the parity are not as expected.

Compatibility note for the Windows target: opset 18 / IR 10 need an ONNX Runtime that
supports them (ORT 1.16 or newer by the version table). The project's C# runtime is
Microsoft.ML.OnnxRuntime 1.24.4, which is newer than that, but this model has NOT been
loaded in that environment. Do that before any integration work.

Usage:
  python export_onnx.py --weights best.pth --class_map class_map.json --out jieqi_piece14.onnx [--opset 18]
"""
import argparse
import hashlib
import json
import sys
from pathlib import Path

import numpy as np


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--weights', required=True)
    ap.add_argument('--class_map', required=True)
    ap.add_argument('--out', required=True)
    ap.add_argument('--opset', type=int, default=18)
    ap.add_argument('--max_abs_diff', type=float, default=1e-3)
    a = ap.parse_args()

    import torch
    import onnx
    import onnxruntime as ort
    import importlib.util
    spec = importlib.util.spec_from_file_location('piece14_train', Path(__file__).with_name('train.py'))
    train = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(train)

    cmap = json.load(open(a.class_map, encoding='utf-8'))
    classes = cmap['classes']
    model = train.make_model(len(classes), pretrained=False)
    model.load_state_dict(torch.load(a.weights, map_location='cpu'))
    model.eval()

    out = Path(a.out)
    out.parent.mkdir(parents=True, exist_ok=True)
    tmp = out.with_name(out.stem + '.export_tmp.onnx')
    torch.onnx.export(model, torch.randn(1, 3, 64, 64), str(tmp), input_names=['input'], output_names=['output'],
                      opset_version=a.opset, dynamic_axes={'input': {0: 'batch'}, 'output': {0: 'batch'}},
                      do_constant_folding=True)

    # single file: bring external weights into the model protobuf and delete the side-car files
    m = onnx.load(str(tmp), load_external_data=True)
    sidecars = 0
    for init in m.graph.initializer:
        if init.data_location == onnx.TensorProto.EXTERNAL:
            init.ClearField('external_data')
            init.data_location = onnx.TensorProto.DEFAULT
            sidecars += 1
    onnx.helper.set_model_props(m, {
        'classes': ','.join(classes),
        'label_order': 'class_map.json order; output index i == classes[i]',
        'piece_names': ','.join(cmap['class_to_label'][c]['name'] for c in classes),
        'input.color': 'RGB (not BGR)', 'input.size': '64x64', 'input.layout': 'NCHW float32',
        'input.resize': 'bilinear (PIL) to 64x64', 'input.normalize': 'x/255, then (x-0.5)/0.5 per channel',
        'output': 'raw logits [batch,%d]; softmax gives probabilities' % len(classes),
        'torch': torch.__version__,
    })
    onnx.checker.check_model(m)
    onnx.save(m, str(out))
    for p in out.parent.glob(out.stem + '.export_tmp.onnx*'):
        p.unlink()

    m2 = onnx.load(str(out))
    opsets = [[o.domain or 'ai.onnx', o.version] for o in m2.opset_import]
    external = sum(1 for init in m2.graph.initializer if init.data_location == onnx.TensorProto.EXTERNAL)
    so = ort.SessionOptions(); so.log_severity_level = 3
    sess = ort.InferenceSession(str(out), providers=['CPUExecutionProvider'], sess_options=so)
    ins, outs = sess.get_inputs(), sess.get_outputs()
    meta = sess.get_modelmeta().custom_metadata_map
    x = np.random.default_rng(0).standard_normal((32, 3, 64, 64)).astype(np.float32)
    with torch.no_grad():
        ref = model(torch.from_numpy(x)).numpy()
    got = sess.run(None, {ins[0].name: x})[0]
    diff = float(np.abs(ref - got).max())
    agree = int((ref.argmax(1) == got.argmax(1)).sum())
    report = {'file': str(out), 'bytes': out.stat().st_size, 'sha256': hashlib.sha256(out.read_bytes()).hexdigest(),
              'opset': opsets, 'ir_version': m2.ir_version, 'requested_opset': a.opset,
              'inputs': [[i.name, i.shape, i.type] for i in ins], 'outputs': [[o.name, o.shape, o.type] for o in outs],
              'weights_inlined_from_side_car_files': sidecars, 'external_data_references_left': external,
              'metadata_classes': meta.get('classes'), 'metadata_equals_class_map': meta.get('classes') == ','.join(classes),
              'parity_random_inputs': {'n': 32, 'max_abs_logit_diff': diff, 'argmax_agree': agree},
              'windows_note': 'opset %d / IR %d: load in the target Microsoft.ML.OnnxRuntime before any integration' % (a.opset, m2.ir_version)}
    Path(str(out) + '.report.json').write_text(json.dumps(report, ensure_ascii=False, indent=1), encoding='utf-8')
    print(json.dumps(report, ensure_ascii=False, indent=1))
    problems = []
    if [[d for d, v in opsets if d == 'ai.onnx'][0]] != [a.opset]:
        problems.append('opset written is %s, not the requested %d' % (opsets, a.opset))
    if external:
        problems.append('%d tensors still point to external files' % external)
    if not report['metadata_equals_class_map']:
        problems.append('class order metadata does not match class_map.json')
    shape = list(outs[0].shape)
    if len(shape) != 2 or str(shape[1]) != str(len(classes)) or str(shape[0]) != 'batch':
        problems.append('unexpected output shape %s' % (shape,))
    if diff > a.max_abs_diff or agree != len(x):
        problems.append('PyTorch and ONNX disagree: max diff %g, argmax agree %d/%d' % (diff, agree, len(x)))
    if problems:
        print('EXPORT CHECK FAILED: ' + '; '.join(problems))
        sys.exit(1)
    print('EXPORT CHECK OK')


if __name__ == '__main__':
    main()
