#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""Standalone inference for the 14-class jieqi piece classifier (ONNX).

Usage:
  python infer_piece14.py --model jieqi_piece14.onnx --image crop.png [--threshold 0.8] [--topk 2]
  python infer_piece14.py --model jieqi_piece14.onnx --batch-dir some/folder [--threshold 0.8]

Input: a crop of ONE piece (the disc plus a little board), any size.
Preprocessing (must match training): RGB (never BGR), bilinear resize to 64x64,
  /255, (x-0.5)/0.5 per channel, NCHW float32.
Class order is read from the ONNX metadata key 'classes'; output index i == classes[i].
The model outputs raw logits; probabilities are softmax(logits).
If the top-1 probability is below --threshold the decision is 'abstain':
the model is never forced to return a class it is not confident about.
Dependencies: Pillow, numpy, onnxruntime.
"""
import argparse
import json
import os

import numpy as np
from PIL import Image


def preprocess(path):
    im = Image.open(path).convert('RGB')                 # RGB channel order
    im = im.resize((64, 64), Image.BILINEAR)             # same as torchvision Resize on PIL
    x = np.asarray(im, dtype=np.float32) / 255.0         # HWC
    x = (x - 0.5) / 0.5                                  # same as Normalize([0.5]*3, [0.5]*3)
    return x.transpose(2, 0, 1)[None].astype(np.float32)  # 1x3x64x64


def softmax(z):
    z = z - z.max(-1, keepdims=True)
    e = np.exp(z)
    return e / e.sum(-1, keepdims=True)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--model', required=True)
    ap.add_argument('--image')
    ap.add_argument('--batch-dir')
    ap.add_argument('--threshold', type=float, default=0.8)
    ap.add_argument('--topk', type=int, default=2)
    a = ap.parse_args()
    if not a.image and not a.batch_dir:
        ap.error('give --image or --batch-dir')

    import onnxruntime as ort
    sess = ort.InferenceSession(a.model, providers=['CPUExecutionProvider'])
    classes = sess.get_modelmeta().custom_metadata_map['classes'].split(',')
    name = sess.get_inputs()[0].name
    if a.image:
        files = [a.image]
    else:
        files = sorted(os.path.join(a.batch_dir, f) for f in os.listdir(a.batch_dir)
                       if f.lower().endswith(('.png', '.jpg', '.jpeg', '.bmp', '.webp')))
    for f in files:
        probs = softmax(sess.run(None, {name: preprocess(f)})[0])[0]
        order = np.argsort(-probs)
        top = [{'class': classes[i], 'prob': round(float(probs[i]), 6)} for i in order[:a.topk]]
        gap = float(probs[order[0]] - probs[order[1]])
        accept = bool(probs[order[0]] >= a.threshold)
        print(json.dumps({
            'file': f,
            'decision': classes[order[0]] if accept else 'abstain',
            'abstain': not accept,
            'top': top,
            'gap': round(gap, 6),
            'threshold': a.threshold,
            'probabilities': {c: round(float(probs[i]), 6) for i, c in enumerate(classes)},
        }, ensure_ascii=False))


if __name__ == '__main__':
    main()
