# -*- coding: utf-8 -*-
"""Evaluate a trained 14-class piece model on one dataset split (round-2 tool).

What was wrong in round 1: evaluate.py read torchvision ImageFolder's label indices, which
follow alphabetical directory order (black_a=0 ... red_R=13), as if they followed
class_map.json (R N B A K C P r n b a k c p). Every per-class number was therefore attached
to the wrong class. It was never used for the round-1 results.

Fix: labels are built with the same make_dataset() the trainer uses, so label i always means
classes[i], and the class list is taken from class_map.json.

Getting the probabilities: only from a file that train.py saved (test_probs.npz). This tool never
runs the model, so analysing a result again can never become a second pass over the test set.

Metrics are plain numpy: confusion matrix, per-class precision / recall / F1 / support,
top-1, top-2, confidence buckets per class, a reject curve, the confusions that matter for
this project (R<->N, r<->n, red<->black of the same piece) and the list of errors.

Usage:
  python evaluate.py --probs outputs/test_probs.npz --class_map class_map.json --out outputs
"""
import argparse
import csv
import json
from pathlib import Path

import numpy as np

HERE = Path(__file__).resolve().parent


def confusion(y, pred, k):
    cm = np.zeros((k, k), dtype=np.int64)
    np.add.at(cm, (np.asarray(y), np.asarray(pred)), 1)
    return cm


def per_class(cm, classes):
    rows = []
    for i, c in enumerate(classes):
        tp = int(cm[i, i]); fp = int(cm[:, i].sum()) - tp; fn = int(cm[i, :].sum()) - tp
        p = tp / (tp + fp) if tp + fp else 0.0
        r = tp / (tp + fn) if tp + fn else 0.0
        rows.append({'class': c, 'support': int(cm[i].sum()), 'correct': tp, 'precision': p, 'recall': r,
                     'f1': 2 * p * r / (p + r) if p + r else 0.0})
    return rows


def averages(rows):
    """Macro averages over every class (as sklearn's classification_report does with an explicit label list);
    weighted averages by support."""
    out = {}
    for key in ('precision', 'recall', 'f1'):
        out['macro_' + key] = float(np.mean([r[key] for r in rows])) if rows else 0.0
        sup = sum(r['support'] for r in rows)
        out['weighted_' + key] = float(sum(r[key] * r['support'] for r in rows) / sup) if sup else 0.0
    return out


def analyze(probs, y, classes, paths=None):
    probs = np.asarray(probs, dtype=np.float64)
    y = np.asarray(y, dtype=np.int64)
    k = len(classes)
    if probs.ndim != 2 or probs.shape[1] != k:
        raise SystemExit('probabilities must be [n, %d], got %r' % (k, probs.shape))
    if len(y) != len(probs) or (len(y) and (y.min() < 0 or y.max() >= k)):
        raise SystemExit('labels do not match the probabilities')
    if not np.isfinite(probs).all() or np.abs(probs.sum(1) - 1).max() > 1e-3:
        raise SystemExit('probabilities must be finite and sum to 1 per row')
    order = np.argsort(-probs, axis=1, kind='stable')
    pred = order[:, 0]
    conf = probs.max(1)
    gap = np.sort(probs, axis=1)[:, -1] - np.sort(probs, axis=1)[:, -2]
    cm = confusion(y, pred, k)
    rows = per_class(cm, classes)
    ix = {c: i for i, c in enumerate(classes)}
    pairs = [('%s->%s' % (a, b), int(cm[ix[a], ix[b]])) for a, b in
             [('R', 'N'), ('N', 'R'), ('r', 'n'), ('n', 'r')]]
    same_piece = {a + b: int(cm[ix[a], ix[b]] + cm[ix[b], ix[a]]) for a, b in
                  [('R', 'r'), ('N', 'n'), ('B', 'b'), ('A', 'a'), ('K', 'k'), ('C', 'c'), ('P', 'p')]}
    red = np.array([c.isupper() for c in classes])
    wrong = pred != y
    off = [[classes[i], classes[j], int(cm[i, j])] for i in range(k) for j in range(k) if i != j and cm[i, j]]
    buckets = []
    for i, c in enumerate(classes):
        m = y == i
        cf = conf[m]
        buckets.append({'class': c, 'support': int(m.sum()),
                        'conf_mean': float(cf.mean()) if m.any() else None, 'conf_median': float(np.median(cf)) if m.any() else None,
                        'conf_min': float(cf.min()) if m.any() else None,
                        'ge_0.99': int((cf >= .99).sum()), '0.90-0.99': int(((cf >= .9) & (cf < .99)).sum()),
                        '0.80-0.90': int(((cf >= .8) & (cf < .9)).sum()), '0.50-0.80': int(((cf >= .5) & (cf < .8)).sum()),
                        'lt_0.50': int((cf < .5).sum())})
    reject = [{'threshold': t, 'accepted': int((conf >= t).sum()), 'coverage': float((conf >= t).mean()),
               'wrong_accepted': int((wrong & (conf >= t)).sum()),
               'error_rate_accepted': float((wrong & (conf >= t)).sum() / max(int((conf >= t).sum()), 1)),
               'errors_rejected': int((wrong & (conf < t)).sum())} for t in (.5, .6, .7, .8, .9, .95, .99)]
    errors = [{'row': int(i), 'path': str(paths[i]) if paths is not None else '', 'true': classes[y[i]], 'pred': classes[pred[i]],
               'conf': float(conf[i]), 'gap': float(gap[i]),
               'top3': [{'class': classes[j], 'prob': float(probs[i, j])} for j in order[i, :3]],
               'high_confidence_ge_0.80': bool(conf[i] >= .8)} for i in np.where(wrong)[0]]
    per_sample = [{'row': int(i), 'path': str(paths[i]) if paths is not None else '', 'true': classes[y[i]],
                   'pred': classes[pred[i]], 'correct': bool(pred[i] == y[i]), 'conf': float(conf[i]), 'gap': float(gap[i])}
                  for i in range(len(y))]
    summary = {'n': int(len(y)), 'top1_accuracy': float((~wrong).mean()), 'errors': int(wrong.sum()),
               'top2_accuracy': float((order[:, :2] == y[:, None]).any(1).mean()),
               'high_confidence_errors_ge_0.80': int((wrong & (conf >= .8)).sum()),
               'cross_side_errors_red_black': int((red[pred] != red[y])[wrong].sum()),
               **averages(rows)}
    return {'summary': summary, 'per_class': rows, 'confusion_matrix': cm.tolist(), 'classes': list(classes),
            'off_diagonal': off, 'targeted_confusions': dict(pairs), 'same_piece_red_black': same_piece,
            'confidence_by_class': buckets, 'reject_curve': reject, 'errors': errors, 'per_sample': per_sample,
            'confidence_percentiles_all': [float(v) for v in np.percentile(conf, [0, 5, 25, 50, 75, 95, 100])],
            'gap_percentiles_all': [float(v) for v in np.percentile(gap, [0, 5, 25, 50, 75, 95, 100])]}


def write_reports(res, out, paths):
    out.mkdir(parents=True, exist_ok=True)
    (out / 'evaluation.json').write_text(json.dumps(res, ensure_ascii=False, indent=1), encoding='utf-8')
    with open(out / 'class_metrics.csv', 'w', newline='', encoding='utf-8-sig') as fh:
        w = csv.writer(fh)
        w.writerow(['class', 'support', 'correct', 'precision', 'recall', 'f1'])
        for r in res['per_class']:
            w.writerow([r['class'], r['support'], r['correct'], '%.6f' % r['precision'], '%.6f' % r['recall'], '%.6f' % r['f1']])
    with open(out / 'confusion_matrix.csv', 'w', newline='', encoding='utf-8-sig') as fh:
        w = csv.writer(fh); w.writerow(['true\\pred'] + res['classes'])
        for c, row in zip(res['classes'], res['confusion_matrix']):
            w.writerow([c] + row)
    with open(out / 'errors.csv', 'w', newline='', encoding='utf-8-sig') as fh:
        w = csv.writer(fh)
        w.writerow(['row', 'path', 'true', 'pred', 'conf', 'gap', 'top3', 'high_confidence_ge_0.80'])
        for e in res['errors']:
            w.writerow([e['row'], e['path'], e['true'], e['pred'], '%.6f' % e['conf'], '%.6f' % e['gap'],
                        ' '.join('%s:%.4f' % (t['class'], t['prob']) for t in e['top3']), int(e['high_confidence_ge_0.80'])])
    with open(out / 'per_sample.csv', 'w', newline='', encoding='utf-8-sig') as fh:
        w = csv.writer(fh); w.writerow(['row', 'path', 'true', 'pred', 'correct', 'conf', 'gap'])
        for e in res['per_sample']:
            w.writerow([e['row'], e['path'], e['true'], e['pred'], int(e['correct']), '%.6f' % e['conf'], '%.6f' % e['gap']])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--probs', required=True, help='npz saved by train.py (probs, labels, paths, classes)')
    ap.add_argument('--class_map', help='class_map.json; checked against the class list stored in the npz')
    ap.add_argument('--out', required=True)
    a = ap.parse_args()
    classes = json.load(open(a.class_map, encoding='utf-8'))['classes'] if a.class_map else None
    z = np.load(a.probs, allow_pickle=False)
    saved = [str(c) for c in z['classes']] if 'classes' in z.files else None
    if classes is None:
        classes = saved
    elif saved is not None and saved != classes:
        raise SystemExit('class order in %s is %s, class_map says %s' % (a.probs, saved, classes))
    if classes is None:
        raise SystemExit('cannot determine the class order: give --class_map')
    paths = z['paths'] if 'paths' in z.files else None
    res = analyze(z['probs'], z['labels'], classes, paths)
    write_reports(res, Path(a.out), paths)
    s = res['summary']
    print('n=%d  top1=%.6f  top2=%.6f  errors=%d  high-confidence errors (>=0.80)=%d' % (
        s['n'], s['top1_accuracy'], s['top2_accuracy'], s['errors'], s['high_confidence_errors_ge_0.80']))
    print('macro precision=%.6f recall=%.6f f1=%.6f' % (s['macro_precision'], s['macro_recall'], s['macro_f1']))
    print('targeted confusions:', res['targeted_confusions'], '| same piece red<->black:', res['same_piece_red_black'])


if __name__ == '__main__':
    main()
