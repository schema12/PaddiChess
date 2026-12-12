# 14 类棋子数据集 v2 新划分准备报告

生成日期：2026-12-12
性质：按用户批准的新 GameId 划分重新生成数据与训练包。**v1 数据与训练包完整保留，未覆盖。**

---

## 1. 新划分定义与前置核对

- **Val**：C001、C002（10 帧）
- **Test**：B013、B014、C003（15 帧）
- **Train**：其余 20 局（119 帧），即原 20 局 Train 减去 C001/C002/B013/B014/C003，加上原 Val/Test 的 A008/B007/A002/A006/A007（新划分只指定 5 局为 Val/Test，其余全部归 Train）。

执行前逐项核对（全部通过）：
1. **GameId 无交叉**：Val∩Test=∅，且新 Val/Test 与 Train 无交叉；逐样本 GameId→Split 映射检查，`game cross-split leaks = {}`。
2. **14 类在 Val/Test 均有样本**：`missing_val = []`、`missing_test = []`。
3. **类别数与原始 FEN、裁剪清单一致**：见第 3 节逐类表；裁剪无复制、无跨局复用。
4. **去重与质量过滤规则不变**：同 split 内相同 CropSHA256 保留一张；v1 的 5 个异常（3 空白/遮挡、2 颜色标签冲突）继续排除；规则代码未改。
5. **未使用 holdout 补数量**：holdout 为 `g012/g015`（注意框架内 GameId 是小写 g，非 B012/B015 字符串），已完全排除；训练包内 `g012/g015/holdout` 文件数 = 0（已校验）。曾发现一次 holdout ID 写成 B012/B015 的脚本 bug，已修复并重建，v2 包最终校验无 holdout。

## 2. 新划分样本统计（去重与质检后）

| 类 | Train | Val | Test | 合计 |
|---|---:|---:|---:|---:|
| R 红车 | 70 | 4 | 14 | 88 |
| N 红马 | 72 | 8 | 11 | 91 |
| B 红相 | 91 | 7 | 11 | 109 |
| A 红仕 | 99 | 8 | 4 | 111 |
| C 红炮 | 63 | 5 | 16 | 84 |
| K 红帅 | 92 | 5 | 14 | 111 |
| P 红兵 | 187 | 12 | 32 | 231 |
| r 黑车 | 74 | **1** | 9 | 84 |
| n 黑马 | 76 | 4 | 17 | 97 |
| b 黑象 | 91 | 8 | 16 | 115 |
| a 黑士 | 76 | 7 | 12 | 95 |
| k 黑将 | 89 | 9 | 15 | 113 |
| c 黑炮 | 69 | 2 | 4 | 75 |
| p 黑卒 | 211 | 18 | 38 | 267 |
| **合计** | **1360** | **98** | **213** | **1671** |

帧数：Train 119 / Val 10 / Test 15。
GameId：见 `F:/dev/PaddiChess/05_14类棋子分类/reports/v2_split_summary.json`。

## 3. 与原 FEN、裁剪清单一致性

- 原始裁剪 1971（覆盖率 100%，见补充审计）；v2 纳入 1671，其余为重复裁剪、5 个质检异常及完全隔离的 84 个 holdout 样本（按新 split 重新计算去重）。逐类数量与新划分下原始 FEN 及裁剪清单一致（`build_manifest_v2.py` 从 `samples.csv` 直接按 GameId 重映射，不引入新裁剪）。
- 具体逐类原始 FEN→v2 最终数可复核：Test 红炮 0→16 的提升来自 B013/B014/C003 局中含红炮（原 Test 局完全没有）。

## 4. 评估局限（必须明确）

- **Val 黑车 `r` 仅 1 个样本**（C001 中 1 枚）。这是 C001/C002 两局棋本身的内容所限，非提取错误；Val 对黑车的召回/准确率评估统计意义弱，属于已知评估局限。
- 其余 13 类在 Val 均有 ≥2 个样本，Test 14 类均有 ≥4 个样本。

## 5. 数据与产物

- 新 manifest：`F:/dev/PaddiChess/05_14类棋子分类/dataset/dataset_manifest_v2.csv`（旧 `dataset_manifest.csv` 保留未动）。
- 新数据集目录：`F:/dev/jieqi-piece-classifier_v2/dataset/`（v1 `F:/dev/jieqi-piece-classifier/dataset/` 保留未动）。
- 训练脚本/Notebook：复制自 v1（相对路径一致，Notebook 单元格 6 才启动训练）。
- **v2 训练包**：`F:/dev/jieqi-piece-classifier_v2/packages/jieqi_piece14_colab_bundle_v2.zip`
  - SHA256：`60e685659089ca8591cbb4b40ab2c019e3bf801e3aa2964eea4d2455681e03d3`
  - 大小：14,674,002 字节；含 1682 条目；无 holdout。
- **v1 训练包保留**：`F:/dev/jieqi-piece-classifier/packages/jieqi_piece14_colab_bundle.zip`，SHA256 仍为 `a39e8538f2d324dfe3a54038466c285389dacba55964f67f9a909718236bc7a3`。

## 6. 保护对象核对

- Web16 正式模型 SHA256：`618277a3feaf9cbf8869878774c589374bc1b3047f818ca35e013bd8904e148a`（未改动）。
- 生产代码未修改。
- holdout B012/B015（`g012/g015`）仍完全隔离：不参与训练、验证、模型选择，未进入任何训练包。
- 本阶段未启动训练，未下载权重。

## 7. Git

- research 分支：`research/jieqi-14class-piece-classifier`。
- 本次提交包含 v2 生成脚本（build_manifest_v2.py、prepare_dataset_v2.py、make_bundle_v2.py），报告随脚本提交。
- 提交哈希与推送状态见最终输出。

本阶段到此，等待用户在 Colab 手动启动训练。
