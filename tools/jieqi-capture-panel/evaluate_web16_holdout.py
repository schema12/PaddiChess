"""Final independent Web16 evaluation for B012/B015.

Truth comes ONLY from docs/jieqi-web16-human-truth-b012-b015.json (human-confirmed).
Predictions come from a FRESH ONNX Runtime run on the C#-generated tensors in
F:/dev/web16_precheck/holdout_out, with the canonical cell-order mapping verified
against the comparison HTML. No training, no parameter changes.
"""
import json
from collections import defaultdict
from pathlib import Path

import numpy as np
import onnxruntime as ort

ROOT = Path(__file__).resolve().parents[2]
MODEL = ROOT / "PaddiChess/Assets/Recognition/web16/jieqi_web16_stage2.onnx"
TRUTH = ROOT / "docs/jieqi-web16-human-truth-b012-b015.json"
TENSORS = Path("F:/dev/web16_precheck/holdout_out")
CLASSES = ".xKABNRCPkabnrcp"
CONF_GATE = 0.80

# Start-square role table from JieqiGame.DarkRole(): rank 0 = black back rank,
# rank 9 = red back rank, matching the tensor/annotation index order (index 0 = rank 0).
START_ROLE = [
    "RNBAKABNR",  # black back (K square cannot host a dark)
    ".........",
    ".c.....c.",
    "p.p.p.p.p",
    ".........",
    ".........",
    "P.P.P.P.P",
    ".C.....C.",
    ".........",
    "RNBAKABNR",  # red back
]


def dark_role(rank, file, red):
    role = START_ROLE[rank][file]
    if role == ".":
        return "\0"
    if role.upper() == "K":
        return "\0"
    expected = role.isupper()
    return role.upper() if expected == red else "\0"


def canonical_cells(raw, red_at_top):
    """Map ONNX output cell order to the human-confirmed string order.

    Verified exactly against B012_B015_预测对照.html for all six frames:
    red-at-top  -> reverse each row (horizontal mirror)
    black-at-top -> reverse row order (vertical flip)
    """
    rows = [raw[9 * k : 9 * (k + 1)] for k in range(10)]
    if red_at_top:
        return "".join(r[::-1] for r in rows)
    return "".join(rows[9 - k] for k in range(10))


def score_board(truth, pred, conf, rejected):
    dt = [i for i, c in enumerate(truth) if c in "x"]  # unified dark truth
    dp = [i for i, c in enumerate(pred) if c in "x"]
    ot = [i for i, c in enumerate(truth) if c not in ".x"]
    et = [i for i, c in enumerate(truth) if c == "."]

    tp = len([i for i in dt if i in dp])
    fp = len([i for i in dp if i not in dt])
    fn = len([i for i in dt if i not in dp])
    prec = tp / (tp + fp) if tp + fp else None
    rec = tp / (tp + fn) if tp + fn else None
    f1 = 2 * prec * rec / (prec + rec) if prec is not None and rec is not None and prec + rec else None

    open_id = sum(1 for i in ot if pred[i].lower() == truth[i].lower())
    open_col = sum(1 for i in ot if pred[i] == truth[i])
    empty_ok = sum(1 for i in et if pred[i] == ".")
    cell_ok = sum(1 for a, b in zip(truth, pred) if a == b)
    low_conf = sum(1 for c in conf if c < CONF_GATE)

    # DarkRole() side assignment: count dark cells whose visual dark is on a
    # uniquely determined start square and whose mapped side matches the truth.
    dark_role_ok = 0
    dark_role_total = 0
    for i in dt:
        r, f = divmod(i, 9)
        rr, br = dark_role(r, f, True), dark_role(r, f, False)
        if (rr != "\0") != (br != "\0"):
            dark_role_total += 1
            if pred[i] == "x":  # unified dark; side is rule-derived, not visual
                dark_role_ok += 1

    return {
        "dark_tp": tp, "dark_fp": fp, "dark_fn": fn,
        "dark_precision": prec, "dark_recall": rec, "dark_f1": f1,
        "dark_role_ok": dark_role_ok, "dark_role_total": dark_role_total,
        "open_total": len(ot), "open_id": open_id, "open_color": open_col,
        "empty_total": len(et), "empty_ok": empty_ok,
        "cell_ok": cell_ok, "perfect": truth == pred,
        "low_conf": low_conf, "rejected": len(rejected),
    }


def main():
    truth_doc = json.loads(TRUTH.read_text(encoding="utf-8"))
    sess = ort.InferenceSession(str(MODEL), providers=["CPUExecutionProvider"])
    rows = []
    per_frame = []
    for frame in truth_doc["frames"]:
        name = Path(frame["file"]).stem
        truth = frame["cells"]
        red_at_top = frame["red_at_top"]
        tensor = np.fromfile(TENSORS / f"{name}.tensor.bin", dtype=np.float32).reshape(1, 3, 315, 280)
        logits = sess.run(None, {"input": tensor})[0].reshape(90, 16)
        e = np.exp(logits - logits.max(axis=1, keepdims=True))
        prob = e / e.sum(axis=1, keepdims=True)
        raw = "".join(CLASSES[i] for i in prob.argmax(axis=1))
        pred = canonical_cells(raw, red_at_top)
        conf_canon = canonical_cells_order(prob.max(axis=1), red_at_top)

        # Rule rejections: a unified dark predicted off every legal start square.
        rejected = []
        for i in range(90):
            if pred[i] != "x":
                continue
            r, f = divmod(i, 9)
            if dark_role(r, f, True) == "\0" and dark_role(r, f, False) == "\0":
                rejected.append(i)

        s = score_board(truth, pred, conf_canon, rejected)
        rows.append(s)
        per_frame.append({"file": frame["file"], "game_id": frame["game_id"], **s,
                          "diff": [i for i, (a, b) in enumerate(zip(truth, pred)) if a != b]})

    agg = defaultdict(int)
    for s in rows:
        for k, v in s.items():
            if isinstance(v, int):
                agg[k] += v
            elif isinstance(v, bool):
                agg[k] += int(v)
            elif v is not None:
                agg[k + "_float"] += v
    n = len(rows)
    print(json.dumps({"per_frame": per_frame, "aggregate": dict(agg), "frames": n},
                     indent=2, ensure_ascii=False))

    def rate(num, den):
        return f"{num}/{den} = {100 * num / den:.2f}%" if den else "n/a"

    print("\n=== FINAL B012/B015 INDEPENDENT EVALUATION ===")
    print("frames:", n, "cells:", n * 90)
    for f in per_frame:
        print(f["file"], f["game_id"], "cell", rate(f["cell_ok"], 90),
              "perfect", f["perfect"], "low_conf", f["low_conf"],
              "rejected", f["rejected"], "diff", f["diff"])
    print("cell accuracy:", rate(agg["cell_ok"], n * 90))
    print("board perfect:", rate(agg["perfect"], n))
    print("open identity:", rate(agg["open_id"], agg["open_total"]))
    print("open color:", rate(agg["open_color"], agg["open_total"]))
    tp, fp, fn = agg["dark_tp"], agg["dark_fp"], agg["dark_fn"]
    p = tp / (tp + fp) if tp + fp else 0
    r = tp / (tp + fn) if tp + fn else 0
    print(f"dark P/R/F1: {p:.4%} / {r:.4%} / {2*p*r/(p+r):.4%}" if p + r else "dark n/a")
    print("empty:", rate(agg["empty_ok"], agg["empty_total"]))
    print("DarkRole side:", rate(agg["dark_role_ok"], agg["dark_role_total"]))
    print("rule rejections:", agg["rejected"])
    print("low-confidence (0.80 gate):", agg["low_conf"])


def canonical_cells_order(values, red_at_top):
    """Apply the same canonical cell permutation to a numeric vector."""
    rows = [values[9 * k : 9 * (k + 1)] for k in range(10)]
    if red_at_top:
        return [x for r in rows for x in r[::-1]]
    return [x for k in range(10) for x in rows[9 - k]]


if __name__ == "__main__":
    main()
