> **历史工具**：本目录复现的是早期 `jieqi17_v2` 揭棋模型的网页实测（`docs/jieqi-v2-web-evaluation.md`），
> 该模型与脚本中的路径不属于当前代码。当前应用使用 Web16 模型，见 `docs/recognition.md`。

# Web evaluation tooling for the jieqi v2 model

Reproduces the measurement in `docs/jieqi-v2-web-evaluation.md`.

```bash
python -I eval_final.py \
  --images "PaddiChess-plus/测试图" \
  --model  "PaddiChess-plus/揭棋识别模型/jieqi17_v2.onnx" \
  --out    out/

python -I score.py out/predictions.json truth_web.json
```

`eval_final.py` detects the board rectangle, warps it to the classifier's
450x500 frame, flips it (the screenshots are red-at-top, the model expects
black-at-top), and writes `predictions.json` with the 90-cell grid, per-cell
confidence and margin.

`truth_web.json` is the hand truth. Structure (piece / dark / empty) was
cross-checked against two pixel features measured per cell — centre-glyph
darkness and disc-edge energy — which separate revealed pieces from face-down
pieces and empty intersections cleanly (revealed centres score > 0.32, darks and
empties <= 0.07; disc edges score > 26, empty intersections ~6). Dark side
follows from the start square. Five cells whose identity could not be settled
are marked `?` and excluded from scoring.

`predictions_v2.json` is the run that produced the documented figures.

Note: the ten screenshots are consecutive shots of one game, so they must stay
together in any future train/test split.
