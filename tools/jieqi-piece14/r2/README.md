# 第二轮（R2）工具

本目录是第二轮会用到的脚本。**第二轮没有开始，这里没有任何训练结果。**
第一轮是固定基线，它的脚本原样保存在 Google Drive 的 `jieqi_piece14/shared_code/r1_as_run/` 和
`exp_r1/record/`，本目录不替换、不覆盖它们。

## 文件

| 文件 | 作用 | 本机验证状态 |
|---|---|---|
| `train.py` | R2 训练脚本，由 `build_r2_train.py` 生成 | 已验证预处理与标签；**没有训练过** |
| `build_r2_train.py` | 从 R1 实跑脚本生成 `train.py`，并输出差异 | 生成结果逐字节可复现 |
| `train_r1_as_run.py` | R1 实际运行的脚本（原样保留，对照用） | SHA256 与 Drive 归档一致 |
| `train_r1_to_r2.diff` | R1 → R2 的全部差异：只删了一行 | — |
| `evaluate.py` | 从保存的概率文件计算指标，不运行模型 | 已用 R1 真实结果复算验证 |
| `verify_dataset.py` | 训练前校验数据集目录 | 已验证（3 项基础检查 + 10 个场景） |
| `assemble_dataset.py` | 从清单生成数据集目录，文件名在此处定稿 | 已验证（指纹与 Drive 记录一致） |
| `export_onnx.py` | 导出单文件 ONNX 并自检 | **未运行**，见下文 |
| `verify_onnx.py` | 不依赖权重检查 ONNX 文件 | **未运行**，见下文 |
| `infer_piece14.py` | 独立推理脚本，与 R1 归档的同一份 | R1 已验证；本目录未改 |
| `requirements-colab.txt` | Colab 缺的三个包 | R1 运行时装过同样版本 |
| `test_r2_tools.py` | 以上各项的独立验证 | 见文末 |

## 相对 R1 改了什么

**1. `train.py`：去掉训练增强里的 ±4° 随机旋转（只删这一行）。**

R1 的训练增强含 `RandomRotation(4)`，只在训练时使用，验证、测试、推理都没有。它不是翻转，
R1 的结果不受影响。第二轮的输入规则是“只从原始截图裁剪，不做任何方向翻转或旋转；训练与
推理用完全一致的原始方向预处理”，所以默认脚本把它去掉了。要恢复 R1 的行为，把这一行加回去即可。

没有加入任何翻转、镜像增强。棋盘坐标的翻转（红方在上时模型格点与屏幕位置互换）是棋盘管线的
逻辑，不作用于棋子图像：本脚本只读 64×64 的棋子小图，不知道棋盘坐标。

**2. `evaluate.py`：类别顺序。**

R1 的版本把 ImageFolder 的目录序号（按字母序，`black_a`=0 … `red_R`=13）当作 class_map 的顺序
（`R N B A K C P r n b a k c p`）来读，每个“按类”的数字都会挂到错误的类上。R1 的结果没有用它计算。

现在的版本只读 `train.py` 保存的 `test_probs.npz`，类别顺序取文件里存的 `classes` 并与
`class_map.json` 核对，不一致就拒绝运行。它不运行模型，所以重新分析一个结果不会变成第二次跑测试集。

**3. `verify_dataset.py`：不再依赖清单文件。**

R1 的版本读 `cfg['source_manifest']`。v2 的 `dataset_config.json` 没有这个键，那也是一个只存在于
某台电脑上的路径，所以它以 KeyError 崩溃，没有走到对局隔离检查。

现在的版本只看数据集目录和 `class_map.json`；`dataset_config.json` 是可选的，只用来核对数量
（以及棋局名单，如果配置里有 `games`）。检查项：

- 失败（退出码 1）：类目录集合不对；图片打不开、不是 RGB、尺寸不对；文件名里的类别与所在目录不符；
  数量与配置不符；同一棋局出现在多个划分；同一（棋局、帧、格点）出现在两个划分；出现了 `--forbid-games`
  里的棋局；Val/Test 棋局与 `--val-games` / `--test-games` 不符；文件名里划分名出现两次；
  棋局名单与配置里的 `games` 不符。
- 警告：文件名前缀与所在目录的划分不一致（加 `--strict-names` 则变为失败）；某类没有图片
  （加 `--require-all-classes` 则变为失败）；同一划分内有字节完全相同的图片。

**4. `assemble_dataset.py`：文件名在组装时定稿。**

R1 的数据在裁剪时就按当时的划分命名，后来换了划分没有改名，于是 v2 里有 539 个文件的前缀
（train_/val_/test_）说的是旧划分。R1 是按目录训练的，结果不受影响，但文件名会误导人。

现在的流程：裁剪出来的图不携带划分信息 → 清单里记录每个样本属于哪个划分 → 本工具按清单生成
数据集目录，文件名为 `<划分>_<棋局>_<帧>_s<格点>_<类别>.png`，第一个词永远是它所在的目录。
同时输出 `manifest.csv`（旧名、旧划分、新文件、SHA256）、`dataset_config.json`（含量量和棋局名单）、
`IMAGE_SHA256SUMS.txt`。图片只复制，不改内容。

两个容易出错的地方，工具会拦住：

- **划分列必须显式指定，没有默认值。** `dataset_manifest_v2.csv` 里有两列划分：`Split` 是旧的 v1 划分，
  `Split_v2` 才是实际划分。读错一列会悄悄重建旧划分，所以清单里还有别的划分列时，必须用
  `--ignore-split-col` 逐一指明哪一列不是目标，否则拒绝运行。
- **未知情况一律停止，不悄悄丢行。** 划分值不在 `train/val/test` 里也不是 `holdout/excluded/none`，
  或类别不在 class_map 里，都会报错退出。

清单里有 `GameId` / `FrameId` / `ModelCellIndex` 列时，它们必须与从旧文件名解析出的标识一致。
汇总里会打印每个划分的棋局名单，训练前先和预期对一眼。

**5. `export_onnx.py` / `verify_onnx.py`。**

R1 的导出脚本有三个问题，都出在过程上，不影响 R1 模型的数字：要的是 opset 13，但 torch 2.14 的
导出器最低只能到 18，它降级失败、打印了回溯，仍然以退出码 0 结束并留下一个 opset 18 的模型；
第一次导出把权重存成了附属文件 `<模型>.onnx.data`，不是单文件；它依赖的 `onnxscript` 不在依赖清单里。
R1 最终的 ONNX 是另外单独处理成单文件的。

现在的 `export_onnx.py` 一次做完并自检：按请求的 opset 导出 → 把外部权重并回模型文件并删除附属文件
→ 把部署约定（类别顺序、RGB、尺寸、归一化、输出是原始 logits）写进 ONNX 元数据 → ONNX checker
→ onnxruntime 重新打开 → 32 个随机输入上比较 PyTorch 与 ONNX → opset、形状、一致性任何一项不对
都以退出码 1 结束。`verify_onnx.py` 只凭 ONNX 文件和 `class_map.json` 检查：自包含、元数据与
class_map 一致、能加载、输出是有限的 `[batch, 14]`。

**关于 opset：没有为了降到 13 而改动任何版本。** 默认导出 opset 18，这是 torch 2.14 导出器的原生版本。
按版本表，opset 18 / IR 10 需要 ONNX Runtime 1.16 或更新；项目的 `Microsoft.ML.OnnxRuntime` 是 1.24.4，
高于这个版本。但这个模型**没有在项目的 Windows 环境里加载过**，接入之前必须先做这一步。

**6. `requirements-colab.txt`** 只补 `onnxscript`、`onnx`、`onnxruntime` 三个包，版本是 R1 运行时装到的。
不重装 torch / torchvision / numpy。

## 验证状态

**已在本机验证（`test_r2_tools.py`，42 项全部通过，不训练任何模型）：**

- `train.py`：训练增强在 200 张图上 0 次旋转，没有任何翻转、镜像、90° 旋转、色相调用；验证/测试
  预处理只有 resize + to_tensor + normalize；送进模型的批是 3×64×64；1671 个样本的标签索引与
  class_map 一致。反向对照：同一个测试在 R1 脚本上检出 200 次 ±4° 旋转，说明测试本身有效。
- `evaluate.py`：用 R1 真实的 `test_probs.npz` 复算，top-1 0.9812、宏平均 P 0.9900 / R 0.9756 /
  F1 0.9812，以及逐类的 P / R / F1，都与 R1 报告里的数字一致；类别顺序不对时拒绝运行。
- `verify_dataset.py`：v2 数据集通过（不需要任何清单文件；一条警告：539 个陈旧前缀）；对局泄漏、
  改类不改名、截断的 PNG、保留局、缺类、Val 棋局不对、划分名重复、与配置的棋局名单不符，全部拦截；
  字节相同的副本只给警告。
- `assemble_dataset.py`：从 v2 清单重新组装到临时目录，得到 1671 张、1360 / 98 / 213，三个划分的
  内容指纹与 Drive 上记录的一致，棋局名单正确，539 个改名样本逐一有记录，复制后的字节与源文件相同，
  严格校验零警告。临时目录在测试结束后删除，v2 数据集本身没有被改动。

**没有验证的：**

- `export_onnx.py` 和 `verify_onnx.py` **一次都没有运行过。** 本机的 `onnx` 与 numpy 版本不匹配，
  也没有 `onnxscript`。我核对过的只有：导出调用的参数与 R1 实际跑通的那次相同；读取的 class_map
  字段存在；`best.pth` 的格式（裸 state_dict）与 `train.py` 的保存方式一致。这是读代码级别的确认，
  不能代替运行。
- R2 `train.py` 的完整训练流程没有在 GPU 上跑过（本轮禁止训练）。除删掉的一行外，它与 R1 实跑脚本相同。

**下次有运行时，先做这一步（不训练）：** 用 R1 的 `best.pth`（Drive `exp_r1/outputs/`，只读）在临时目录
导出一次，跑 `verify_onnx.py`，再和归档的 R1 ONNX 在同一批输入上比较输出。同样的权重，输出应当逐样本
一致。这一步不写入 R1 归档。通过之后，这两个脚本才算验证过。

## 还没有做的（等新数据到位）

裁剪与清单生成脚本（`tools/jieqi-piece14/build_crops.py`、`build_manifest_v2.py` 等）还是 R1 时期的写法：
裁剪时就按当时的划分命名，清单里同时保留新旧两列划分。给新数据用之前需要改成上面的新流程
（裁剪时不带划分、清单只留一列划分、由 `assemble_dataset.py` 定稿文件名）。新截图的真值怎么产生
也还没有定。

## 运行验证

```
python test_r2_tools.py --dataset <v2 数据集目录> --class_map <class_map.json> --config <dataset_config.json>
                        --manifest <dataset_manifest_v2.csv>
```

只读源文件，临时目录建在系统临时目录下并在结束后删除，整轮约 13 分钟。任何一项失败时退出码为 1。
