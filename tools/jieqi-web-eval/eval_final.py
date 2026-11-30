"""Formal evaluation of the phone-side jieqi v2 model on the 10 web screenshots.

All ten screenshots show RED AT TOP (帅 on top, 将 at the bottom), so the board is
flipped vertically before classification to match the model's black-at-top
canonical training orientation.

Truth is entered by hand (see truth_web.json) from zoomed piece crops; the model
never supplies its own labels.
"""
import argparse
import json
import os

import cv2
import numpy as np
import onnxruntime as ort

CLASSES = ['.', 'X', 'x', 'K', 'A', 'B', 'N', 'R', 'C', 'P', 'k', 'a', 'b', 'n', 'r', 'c', 'p']
MEAN = np.array([123.675, 116.28, 103.53], np.float32)
STD = np.array([58.395, 57.12, 57.375], np.float32)


def imread_u(p):
    return cv2.imdecode(np.fromfile(p, np.uint8), cv2.IMREAD_COLOR)


def imwrite_u(p, img):
    ok, buf = cv2.imencode(os.path.splitext(p)[1], img)
    if ok:
        buf.tofile(p)


def detect_board(img):
    hsv = cv2.cvtColor(img, cv2.COLOR_BGR2HSV)
    mask = ((hsv[:, :, 2] > 150) & (hsv[:, :, 1] > 25) & (hsv[:, :, 1] < 130)).astype(np.uint8) * 255
    mask = cv2.morphologyEx(mask, cv2.MORPH_CLOSE, np.ones((15, 15), np.uint8))
    mask = cv2.morphologyEx(mask, cv2.MORPH_OPEN, np.ones((9, 9), np.uint8))
    contours, _ = cv2.findContours(mask, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    if not contours:
        return None
    x, y, w, h = cv2.boundingRect(max(contours, key=cv2.contourArea))
    return (x, y, w, h) if w * h >= img.shape[0] * img.shape[1] * 0.15 else None


def warp_board(img, rect):
    """Board frame -> full 450x500 warp; the 9x10 grid then spans [25,425]x[25,475]."""
    x, y, w, h = rect
    src = np.float32([[x, y], [x + w, y], [x + w, y + h], [x, y + h]])
    dst = np.float32([[0, 0], [450, 0], [450, 500], [0, 500]])
    return cv2.warpPerspective(img, cv2.getPerspectiveTransform(src, dst), (450, 500),
                               flags=cv2.INTER_LINEAR)


def infer(warp_rgb, sess):
    crop = warp_rgb[25:475, 25:425]
    inp = cv2.resize(crop, (280, 315), interpolation=cv2.INTER_LINEAR)
    x = ((inp.astype(np.float32) - MEAN) / STD).transpose(2, 0, 1)[None]
    return sess.run(None, {'input': x})[0].reshape(90, 17)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--images', required=True)
    ap.add_argument('--model', required=True)
    ap.add_argument('--out', required=True)
    ap.add_argument('--truth', default='')
    args = ap.parse_args()
    os.makedirs(args.out, exist_ok=True)

    sess = ort.InferenceSession(args.model, providers=['CPUExecutionProvider'])
    truth = json.load(open(args.truth, encoding='utf8'))['images'] if args.truth else {}

    results = []
    for name in sorted(os.listdir(args.images)):
        if not name.lower().endswith('.png'):
            continue
        img = imread_u(os.path.join(args.images, name))
        rect = detect_board(img)
        if rect is None:
            print(name, 'board not found')
            continue
        warp = warp_board(img, rect)
        # all shots are red-at-top -> flip to black-at-top canonical
        canon = cv2.flip(warp, 0)
        probs = infer(cv2.cvtColor(canon, cv2.COLOR_BGR2RGB), sess)

        grid, conf, margin = [], [], []
        for r in range(10):
            row = ''
            for c in range(9):
                p = probs[r * 9 + c]
                o = np.argsort(-p)
                row += CLASSES[int(o[0])]
                conf.append(float(p[o[0]]))
                margin.append(float(p[o[0]] - p[o[1]]))
            grid.append(row)

        stem = os.path.splitext(name)[0]
        imwrite_u(os.path.join(args.out, f'{stem}_warp.png'), canon)
        results.append({'file': name, 'rect': list(rect), 'grid': grid,
                        'confidence': [round(v, 4) for v in conf],
                        'margin': [round(v, 4) for v in margin]})
        print(f'\n=== {name} rect={rect}')
        for row in grid:
            print('  ' + row)

    with open(os.path.join(args.out, 'predictions.json'), 'w', encoding='utf8') as f:
        json.dump(results, f, ensure_ascii=False, indent=1)
    print(f'\n{len(results)} predictions -> {args.out}')


if __name__ == '__main__':
    main()
