# 揭棋识别

[文档目录](README.md) · [揭棋接管](jieqi-takeover.md) · [数据与隐私](privacy-and-data.md)

当前应用只用一个整盘揭棋模型加一个单字 OCR 复核器，全部在本机 **CPU** 上运行，固定后端以保证结果可复现。

## 模型

| 组件 | 文件 | 用途 | 运行方式 |
| --- | --- | --- | --- |
| 整盘揭棋模型 | `Assets/Recognition/web16/jieqi_web16_stage2.onnx`（本地放置，SHA256 `618277a3…e148a`） | 一次判读 90 格：类别 `. x K A B N R C P k a b n r c p`，16 类原始 logits，解码先 softmax | CPU 固定，batch=1，串行门 |
| 单字 OCR | `Assets/Ocr/ch_PP-OCRv5_rec_mobile.onnx`（随包，SHA256 `5825fc7e…42c5`） | 复核翻开的暗子身份、低置信格的第二意见 | CPU，多视图，有界缓存 |

- 类别索引 1 的 `x` 是**通用暗子**，不区分红黑；红黑由 `JieqiGame.DarkRole` 按所在起始格唯一确定，冲突时拒识并转人工校正。
- `Softmax` 置信度低于 `0.80` 的格子标为"待确认"，不直接放行。
- 两个模型都有固定 SHA-256，加载时校验；损坏或缺失会明确报错，不静默回退到其他模型。

## 识别流程

1. 定位棋盘的 9 列 10 行交点（`BoardLocator.Locate`）；网格对齐与棋子识别是两个步骤。
2. 等待两帧落定的画面（`ReadSettledJieqiFrameAsync`），避免把平台捕获流回收的旧帧或动画帧当成当前局面。
3. 用与训练完全相同的 `BoardPreprocess.Preprocess` 把棋盘裁切/归一化成 `[1,3,315,280]`，Web16 一次推理输出 90×16 logits。
4. 解码为棋子类别与置信度；校验将帅、子数上限与暗子起始格角色。低置信或翻开的暗子交给单字 OCR 复核。
5. 连接后持续用增量观测、已确认样本与合法续着同步棋局；提交着法前用新帧重新核验变化格。

Web16 在硬件执行提供程序上曾出现"同输入、同几何却整盘低置信"的静默错误输出，因此通过 `InferenceModel.OpenCpu` 把整个模型锁在 CPU，不走 DirectML/NPU/CoreML。速度可接受，正确性优先。

## 预处理与已确认证据

- Web16 输入是 450×500 变形 → 居中 400×450 裁切 → 280×315 缩放，RGB/NCHW、ImageNet mean/std；`BoardPreprocess` 用纯 C# 双线性插值复现训练张量，不依赖 OpenCV 或 Python 进程。
- 一旦确认局面，会留下只属于该目标窗口、尺寸、朝向与网格的 90 格视觉基线（`jieqi-visual-*.json`）。未变化的格子一律沿用已确认身份；只有像素真正变化的格子才要求新的识别身份。
- 单字 OCR 对变化格给出第二意见：可靠（≥0.80）、在整盘模型该格概率排前二、且补上后恰好构成唯一合法着法时才采信。颜色不由 OCR 决定，由整盘模型与规则唯一性决定。读不出时该帧记为"待定"，5 秒后请人只校正那一格。
- OCR 缓存最多 256 份完成的归一化输入，超过软预算（800 ms）后在完成的批次之间让出执行，不中途丢弃已算出的结果；取消令牌仍可中断推理。

## 实测范围

Web16 Stage2 的来源、训练划分与评测记录见 [模型来源](../PaddiChess/Assets/Recognition/web16/SOURCE.md)、[评估报告](../PaddiChess/Assets/Recognition/web16/evaluation_report.md) 与文档目录下的历史评测存档（如 [B012/B015 独立评测](jieqi-web16-holdout-evaluation.md)：540 格中 539 正确，整盘 5/6，暗子 101/101）。这些是有限样本的模型指标，**不是整条接管链路的帧率**，也不代表任意字体、分辨率、动画或遮挡条件下的成功率。

仓库内 `PaddiChess.Tests/Fixtures/jieqi-ttxq-*.png` 是 12 张真实手机端揭棋截图（逐格真值见 [夹具来源](../PaddiChess.Tests/Fixtures/jieqi-board-source.md)），用于识别管线的机制回归：每张图都能跑通模型、路由与映射并产出合法的 90 格局面；它们**不是** Web16 的训练或评测数据。

## 本地运行与许可

识别不联网、不上传。会话停止与上层超时通过取消令牌中断推理。运行时校验模型 SHA-256；文件损坏或不可加载时明确报错，请重新安装/放置完整资源。

- [Web16 模型来源、固定哈希与许可](../PaddiChess/Assets/Recognition/web16/SOURCE.md)
- [中文 OCR 来源与 Apache-2.0 声明](../PaddiChess/Assets/Ocr/SOURCE.md)
- [数据与隐私](privacy-and-data.md)
