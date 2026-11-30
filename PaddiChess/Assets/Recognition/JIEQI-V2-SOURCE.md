# Jieqi (揭棋) recognition model v2 (C1)

Model: 17-class jieqi cell classifier `jieqi17_v2.onnx`, fine-tuned from the
ordinary xiangqi Swin-V2-nano classifier used by the Android project
(https://github.com/schema12/xiangqi-scan). It is the model the phone app ships
for jieqi mode; this client uses the same file unchanged, with no re-training
and no weight edits.

- Local filename: `jieqi17-v2.onnx`
- Size: 31,335,984 bytes
- SHA-256: `e1b3c6dd70d18568eb7f8b13ed53cf51bb9e39f2da108b5271ce4ff746f2834a`
- Producer: PyTorch 2.14.1, ONNX IR 7, graph `main_graph`, 4332 nodes
- Input: `input` [1, 3, 315, 280] float32, RGB, ImageNet mean/std on the 0-255 scale
- Output: `output` [1, 90, 17] float32, per-cell softmax probabilities,
  row-major over the black-at-top canonical board
- Classes (index order):
  `.` empty, `X` red face-down, `x` black face-down, `K` `A` `B` `N` `R` `C` `P`
  red revealed, `k` `a` `b` `n` `r` `c` `p` black revealed

## Provenance

The file was trained in the phone project's Colab pipeline
(`colab_jieqi_v3.tar.gz`: `jieqi_model.py`, `train_jieqi.py`, `export_onnx.py`)
from 4,000 synthetic boards composited from real sprites plus eight real phone
screenshots, with three further phone screenshots held out for test. Validation
on the twelve labelled phone screenshots reproduces the recorded figures:

| metric | this file | recorded for v2 (C1) |
| --- | --- | --- |
| dark detected | 142/167 = 85.0% | 85.0% |
| revealed identity | 115/134 = 85.8% | 87.7% |
| revealed colour | 117/134 = 87.3% | 89.3% |
| empty | 756/779 = 97.1% | 97.7% |
| board perfect | 1/12 | 1/11 |

The match confirms this is the v2 (C1) model, not an earlier A-series
checkpoint. The base 16-class weights are MIT-licensed
(https://github.com/TheOne1006/chinese-chess-recognition); the jieqi head is
project-trained.

## Preprocessing

Identical to the ordinary classifier, which is why this model reuses
`LocalBoardClassifier.Preprocess` unchanged: orient the four grid corners with
black at the top, warp to 450x500, centre crop to 400x450, resize to 280x315,
then normalize RGB with means 123.675/116.28/103.53 and standard deviations
58.395/57.12/57.375.

## Measured behaviour on Tiantian web screenshots

The model is trained on phone captures, where face-down backs carry coloured
rings (red for red, green for black) that encode the side. The web client draws
plain wood discs with no ring, so the model has to guess the side and often
reads a face-down piece as the revealed role of its start square. See
`docs/jieqi-v2-web-evaluation.md` for the full web measurement.
