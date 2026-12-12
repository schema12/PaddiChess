# 14 类揭棋棋子分类器 — 数据集准备与 Colab 训练环境报告

生成日期：2026-12-12
分支：`research/jieqi-14class-piece-classifier`（基于 `feature/jieqi-external-takeover`）
研究 worktree：`F:/work-ai/zcode/PaddiChess-piece-classifier`
数据/项目根目录：`F:/dev/PaddiChess/05_14类棋子分类`、`F:/dev/jieqi-piece-classifier`

**本阶段只做数据准备与训练环境搭建；未启动正式训练，未下载权重，未修改 Web16，未接入生产流程。**

---

## 0. 任务书修订执行说明（字形 vs FEN）

原任务书将红车/红马描述为「俥/傌」，经实际截图核验，与天天象棋显示不符。按修订指令：

- **FEN 类别标签是唯一标准**：`R N B A K C P r n b a k c p`，大小写/红黑映射不变。
- **实际显示字形单独记录**（见 `class_map.json` 的 `observed_glyph`/`observed_color`，以及 `samples.csv` 的 `fen_label`/`piece_name`/`observed_glyph`/`observed_color` 四列）。
- 已确认实际显示：
  - 红方：R=红色「車」，N=红色「馬」，B=红色「相」，A=红色「仕」，K=红色「帥」，C=红色「炮」，P=红色「兵」。
  - 黑方：r=黑色「車」，n=黑色「馬」，b=黑色「象」，a=黑色「士」，k=黑色「將」，c=黑色「砲」，p=黑色「卒」。
  - **车/马字形不因阵营改变，红黑靠颜色区分。**
- 未修改任何截图、FEN 标签映射，未伪造字形。核验图见 `reports/contact_sheets/observed_glyph_verification.png`。

## 1. 使用的数据来源

| 来源 | 说明 |
|---|---|
| `F:/work-ai/zcode/PaddiChess-plus/测试图/`（含 2026-12-02、2026-12-02b 子目录） | 原始截图，按文件名定位到 144 帧已标注 + 6 帧 holdout |
| `F:/dev/PaddiChess/02_Web16模型与训练数据/jieqi_bundle_16_data.zip` | `orientation_audit.json`（game/top_side） |
| `F:/dev/PaddiChess/03_Web16训练结果/reports/16类专项审计/frames.json` | 人工确认的 90 格真值（cells，模型顺序），含 144 标注帧 + 6 holdout；未使用 Web16 预测作真值 |
| `F:/dev/PaddiChess/02_Web16模型与训练数据/web16_precheck/{full_out,holdout_out}/*.geom.json` | 真实 BoardLocator 几何 `{left,top,right,bottom,redAtTop,width,height}` |
| `docs/jieqi-web16-dataset-audit.md` | 历史划分核对报告 |

原始数据划分核对：27 局（25 已标注 + B012/B015 保留），Train 20 局 117 帧、Val 2 局 6 帧、Test 3 局 21 帧、保留 2 局 7 帧（实际人工确认 6 帧）。

## 2. 实际处理规模

- 处理对局：25 局已标注（A/B/C 三批）+ 2 局保留（B012/B015）。
- 处理截图：144 帧已标注 + 6 帧 holdout = 150 帧。
- 裁剪的 14 类明子原始样本：**1971** 个（空位 `.` 与暗子 `x` 不裁剪）。
- 去重后（同 split 内相同像素哈希保留一张）：1684 个。
- 质量审计排除：5 个（见第 6 节）。
- 最终 Colab 数据集：**Train 1432 / Val 74 / Test 176**。

## 3. 裁剪尺寸与坐标计算

- 坐标映射（源自 C# `LocalBoardClassifier` + `BoardCalibration`）：
  - 模型格索引 i（0–89）：`r=i//9, c=i%9`；显示序 `disp = (89-i) if redAtTop else i`（方向取人工确认 `top_side`，与 Web16 tensor 生成一致，0 处不一致）。
  - 屏幕交叉点：`x = left + disp_c*(right-left)/8`，`y = top + disp_r*(bottom-top)/9`。
- 棋盘交叉点经预览图人工核对（红帅在顶中、黑将在底中、车马在角点），正确。
- 裁剪半径：棋盘间距 × 0.52（`full_v1`），完整保留棋子圆盘且少含相邻线；另生成 `compact_v1`(0.44)、`glyph_v1`(0.34) 对比方案（见 `F:/dev/PaddiChess/05_14类棋子分类/crop_compare.png`），主训练使用 `full_v1`。
- 保留原始分辨率裁剪（`dataset/raw_crops/`），并生成统一 64×64 RGB 模型输入版本（`dataset/model_input/`）。
- 模型输入目录 `F:/dev/jieqi-piece-classifier/dataset/{split}/red_X|black_x/`，使用 `red_/black_` 前缀规避 Windows 文件系统大小写不敏感导致 `R/` 与 `r/` 目录合并的严重问题（该问题已发现并修复，校验通过）。

## 4. 14 类原始样本数 / 去重数 / 车马四类

| FEN | 语义 | 原始裁剪 | 去重后(train+val+test) | 对局数 | 截图数 |
|---|---|---:|---:|---:|---:|
| R | 红车 | 104 | 72+3+14 | 21 | — |
| N | 红马 | 99 | 85+5+1 | 21 | — |
| B | 红相 | 136 | 95+4+9 | 20 | — |
| A | 红仕 | 120 | 88+3+20 | 20 | — |
| K | 红帅 | 150 | 95+6+13 | 27 | — |
| C | 红炮 | 91 | 78+6+0 | 20 | — |
| P | 红兵 | 279 | 202+7+23 | 26 | — |
| r | 黑车 | 95 | 69+0+17 | 19 | — |
| n | 黑马 | 107 | 82+6+9 | 19 | — |
| b | 黑象 | 128 | 100+6+10 | 22 | — |
| a | 黑士 | 114 | 80+6+9 | 21 | — |
| k | 黑将 | 150 | 99+6+11 | 27 | — |
| c | 黑炮 | 84 | 70+3+2 | 19 | — |
| p | 黑卒 | 314 | 218+13+38 | 27 | — |

车马四类：R 71（去重+质检后 train）、r 69、N 85、n 82，数量尚可；但 **Val 中 r=0、Test 中 N=1、C=0**，样本不足，已在第 8 节如实报告。

完整统计见 `reports/class_distribution.csv`、`reports/duplicate_summary.json`。

## 5. 重复样本与跨集合泄漏

- 完全相同像素哈希组：133 组（358 个样本）。
- dHash 距离 ≤3 的近似对：2078 对（主要为同一印刷棋子在多帧重复出现）。
- 跨划分相同哈希：25 组；跨对局相同哈希：36 组。
- **核查结论**：全部为"同一标准化棋子在不同对局/截图中外观完全相同"，**不是同一截图被拆进两个划分**。按 FrameId 核查，同帧跨划分重复 = 0；划分始终以 GameId 为边界，无真实泄漏。
- 处理：同 split 内按像素哈希去重；跨 split 的相同外观保留但记入 `reports/split_leakage.csv`、`reports/cross_game_duplicates.csv`、`reports/duplicate_report.csv`。

## 6. 异常样本与质量审计（修订指令重点）

逐样本计算圆盘中心区的红色/黑色墨迹占比与字形密度，并人工回查原始截图：

| 异常类型 | 数量 | 处理 |
|---|---:|---|
| 空白格误标（裁剪区无棋子） | 3 | 排除 |
| 标签错误（黑类位置实际为红子） | 2 | 排除（不自动改标签） |
| 半遮挡/动画帧（棋子只露边缘） | 3（与上述重叠计） | 排除 |
| **合计排除** | **5** | 隔离至 `rejected_or_review/`，记录于 `reports/anomaly_samples.csv` |

典型证据：
- `train_B001_..._s49_c`：裁剪为空棋盘格 → 排除。
- `train_B001_013015_s49_c`：标注黑砲 c，裁剪实际为红色「車」→ 排除（标签错误，回查原图确认）。
- `train_A009_..._s22_n`、`train_C002_..._s43_R`：半遮挡棋子 → 排除。
- 另 3 个低质量样本（半遮挡）在早期检测中已记录于 `reports/low_quality_suspects.csv`。

颜色一致性审计（14 类）：红类平均 red∈[0.31,0.39]、black≈0；黑类平均 black∈[0.21,0.28]、red≈0.006。**类别 FEN 大小写与棋子颜色 100% 对应，无系统性阵营错分。** 详见 `reports/glyph_color_audit.csv`。

修正前后类别分布：Train 1434→1432、类别变化 R 72→71、n 83→82、c 71→70（Val/Test 不变）。见 `reports/quality_audit_v2_summary.json`。

## 7. 人工真值校验

- 真值来自人工确认的 `frames.json`（cells 为 Web16 模型顺序），非 Web16 预测。
- holdout B012/B015 使用用户人工确认文档 `docs/jieqi-web16-human-truth-b012-b015.json`，仅作独立验收，**未进入训练包**（已校验 ZIP 内无 g012/g015/holdout 文件）。
- 方向取人工确认 `top_side`，与几何 `redAtTop` 核对 150/150 一致。

## 8. 样本不足与未解决问题

- **Val 中 `r`（黑车）= 0**：验证阶段无法监测红/黑车召回，模型选择存在盲区。
- **Test 中 `N`（红马）= 1、`C`（红炮）= 0**：这两类最终测试统计可信度低。
- Test 中 `c`（黑炮）= 2，同样偏少。
- 上述问题如实报告，**未复制图片、未强制增强、未降低质量标准补数量**。
- 马类图册见 `class_N_horse_red_verified.png`、`class_n_horse_black_verified.png`（含 GameId/FrameId/棋盘坐标/FEN 标签对应），人工抽查字形颜色与 FEN 一致。

## 9. 可视化图册位置

`F:/dev/PaddiChess/05_14类棋子分类/reports/contact_sheets/`：
- `all_classes_contact_sheet.png`：14 类总览。
- `class_<X>_<中文>.png`：各类完整样本图册（14 张）。
- `class_N_horse_red_verified.png`、`class_n_horse_black_verified.png`：马类专项（含溯源）。
- `observed_glyph_verification.png`：实际字形核验。
- `crop_quality_examples.png`、`dataset_split_overview.png`：裁剪质量与划分概览。
- 异常证据：`reports/anomaly_crops.png`、`reports/audit_*.png`、`reports/low_quality_suspects.png`。

## 10. Colab Notebook 与训练项目

- Notebook：`F:/dev/jieqi-piece-classifier/notebooks/train_jieqi_piece14_colab.ipynb`（23 单元格，默认不自动训练；单元格 6 才启动优化）。
- 训练项目：`F:/dev/jieqi-piece-classifier/`（class_map.json、dataset_config.json、dataset/、scripts/、README.md、requirements-colab.txt）。
- 脚本：`prepare_dataset.py`、`verify_dataset.py`、`train.py`、`evaluate.py`、`export_onnx.py`、`verify_onnx.py`。均通过语法编译；模型结构小规模前向检查通过（MobileNetV3-Small，1,532,206 参数，输出 [1,14]）。
- 训练方案：MobileNetV3-Small + ImageNet 预训练，类别加权 CrossEntropy + label smoothing，AdamW + 余弦调度 + early stopping，按验证集最佳准确率保存；评估含每类 P/R/F1、Top1/Top2、混淆矩阵、车马四类专项、置信度分桶。
- 增强仅小幅平移/缩放/4° 旋转/亮度对比度/轻模糊；**禁止翻转、大角度旋转、色相/颜色反转**，保护红黑颜色关系与字形（已写入 train.py）。训练/验证/测试统一 64×64 RGB + 均值方差归一化。

## 11. 训练包

- 路径：`F:/dev/jieqi-piece-classifier/packages/jieqi_piece14_colab_bundle.zip`
- SHA256：`a39e8538f2d324dfe3a54038466c285389dacba55964f67f9a909718236bc7a3`
- 大小：14,767,797 字节。
- 内容：README、class_map、dataset_config、requirements、train/val/test 图片（1432/74/176）、scripts、Notebook。**不含 B012/B015、不含 reports、不含 large raw crops。**

## 12. Web16 模型对照

- 实际工作区 Web16 ONNX SHA256：`618277a3feaf9cbf8869878774c589374bc1b3047f818ca35e013bd8904e148a`（与要求一致，未改动）。
- research worktree 的 Git HEAD 中 Web16 ONNX 文件本身未被跟踪（仅元数据文件被跟踪），实际模型文件位于客户端工作区并通过发布流程分发，属正常状态。

## 13. 最终检查清单

- [x] 数据集生成成功（1971 裁剪 → 去重 1684 → 质检排除 5 → 1432/74/176）。
- [x] 每张裁剪图片可追溯（`samples.csv`/`samples.jsonl` 含截图 SHA256、GameId、FrameId、坐标、CropBox、CropSHA256）。
- [x] 14 类映射正确，FEN 与视觉字形分列，红黑车/马语义与颜色一致。
- [x] 训练划分无对局泄漏；B012/B015 完整保留且未入包。
- [x] Colab Notebook 可打开（有效 ipynb，23 单元格）。
- [x] 训练脚本可加载数据（verify_dataset 通过）、模型可前向。
- [x] 正式训练未执行。
- [x] 研究分支已提交并推送：`research/jieqi-14class-piece-classifier` @ `cf4fad5` → `origin`。

本阶段到此，**未开始训练，等待用户在 Colab 手动启动**。
