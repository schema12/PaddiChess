# 电脑版（Web16）揭棋识别模型 · 来源与校验

本目录是**电脑版天天象棋网页专用揭棋模型**，与手机端揭棋模型、普通象棋识别模型完全独立。

## 文件

- `jieqi_web16_stage2.onnx`：可部署的推理模型（本目录唯一参与运行的模型）。
- `jieqi_web16_stage2_best.pth`：Stage2 最佳 epoch 12 的训练 checkpoint，**不参与运行**，仅归档。
- `SHA256.json`：训练包内原始哈希清单。
- `training_history.json`：训练记录。
- `evaluation_report.md`：评估报告。

## 校验值（2026-12-03 本地重算，与包内 SHA256.json 一致）

| 文件 | SHA256 | 大小 |
|---|---|---|
| `jieqi_web16_stage2.onnx` | `618277a3feaf9cbf8869878774c589374bc1b3047f818ca35e013bd8904e148a` | 112,897,910 B |
| `jieqi_web16_stage2_best.pth` | `478236d4b34c1f3660008271468e75c7ac579347cdb91852bda6894dfcd27ace` | 111,262,793 B |

**注意**：上一阶段报告中引用的 `a2559137...` 是 Stage1 checkpoint 的 SHA256（见
`training_history.json` 的 `stage1_best_sha256`），不是 Stage2。Stage2 best 的真实前缀是
`478236d4...`。`1d38e566...` 在训练包内不存在，属于报告记录错误。

## 模型来源

- Backbone：官方 `timm swinv2_tiny_window16_256`，ImageNet-1K 预训练权重。
  4 阶段，embed dim 96，depths `[2,2,6,2]`，Stage4 输出 `(B,10,9,768)` 天然对齐 10×9 棋盘。
- Neck/Head：`CChessNeck` 768→256→64→16（1×1 conv + GroupNorm + GELU），16 类头从零初始化。
- 训练数据：仅电脑版网页截图，由真实 PaddiChess C# `BoardLocator.Locate` +
  `LocalBoardClassifier.Preprocess` 生成张量。20 局训练 / 2 局验证 / 3 局测试。
- **未使用任何手机端模型、手机端训练图片、手机端验证集或防遗忘流程。**
- Stage2：从 Stage1 ep24 出发，冻结 SwinV2 stage 0–1，解冻 stage 2–3 + Neck + 头，
  差分 LR backbone 1e-4 / Neck+头 5e-4，18 epoch 早停，best = epoch 12。

## ONNX 验证

- IR version 8，opset 17。
- 输入：`input` `[1,3,315,280]` float32，RGB、NCHW，ImageNet mean/std。
- 输出：`output` `[1,90,16]` float32。
  **输出是原始 logits，不是 softmax 概率**；解码器必须先做 softmax 再取置信度。
- 已验证 ONNX 全部 227 个权重张量与 `jieqi_web16_stage2_best.pth` 逐元素完全一致
  （max diff = 0），与 `last.pth` 存在差异（max diff = 4.72e-3），
  因此 ONNX 确实由 Stage2 **best（epoch 12）** 导出，而不是 Stage1 或 Stage2 last。
- ONNX↔PyTorch 单张推理 max|diff| = 5.722e-05（PASS）。

## 类别索引（索引顺序必须严格匹配）

`.` `x` `K` `A` `B` `N` `R` `C` `P` `k` `a` `b` `n` `r` `c` `p`

- 索引 1 的 `x` 是**通用暗子**，不区分红黑；红黑由 AB-JChess
  `JieqiGame.DarkRole(square, red)` 规则代码唯一确定，冲突时拒识并转人工校对。
- 严禁与普通象棋 16 类模型混用：普通象棋原来的 `x` 表示 other（杂项），语义不同。

## 性能（本地 CPU，仅供参考）

- 文件大小 107.67 MiB；ORT CPU 加载约 1.17 s。
- 单张推理：1 线程均值 474 ms，默认线程均值 331 ms（测试机，非目标机基准）。

## 许可与归属

Backbone 权重来自 ImageNet-1K 预训练（Apache-2.0 / timm 项目）；训练权重为本项目自训。
不修改、不覆盖手机端模型或普通象棋模型。
