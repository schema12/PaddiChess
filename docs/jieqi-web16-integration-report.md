# PaddiChess 电脑版 Web16 揭棋模型集成 · 最终交付报告
> **历史记录**：本文是当时的过程/验收记录，其中提到的旧模型、旧引擎、旧 UI 流程或旧测试数据只对应写作时的版本，不代表当前揭棋专用代码。当前以 [README](../README.md) 与 [揭棋接管文档](jieqi-takeover.md) 为准。

日期：2026-12-03
分支：`feature/jieqi-external-takeover`（未推送、未合并、未创建 Release/Tag）

---

## 一、Stage2 模型资产核验

### 1.1 哈希核查结果（重要更正）

用户提示中列出的前缀 `a2559137...` / `1d38e566...` 与本地重算值不符。已查明原因：

- `a255913788f6cea3393077d2b9607fb0870210e962a2fc08b2f80ea61e4f92fa`
  是 **Stage1 checkpoint** 的 SHA256，见 `training_history.json` 的 `stage1_best_sha256` 字段；
  不是 Stage2。上一阶段报告误用了它。
- `1d38e566...` 在训练包任何文件中都不存在，属于报告记录错误。

**实测值（重新计算，与包内 SHA256.json 完全一致）：**

| 文件 | 实测 SHA256 | 大小 |
|---|---|---|
| `jieqi_web16_stage2.onnx` | `618277a3feaf9cbf8869878774c589374bc1b3047f818ca35e013bd8904e148a` | 112,897,910 B |
| `jieqi_web16_stage2_best.pth` | `478236d4b34c1f3660008271468e75c7ac579347cdb91852bda6894dfcd27ace` | 111,262,793 B |
| `jieqi_web16_stage2_last.pth` | `fa51b5996d58f0f0f01e60c2826b4f0c3d4d5a969137928b54c4eefc6e584bbd` | 111,262,793 B |

### 1.2 版本来源验证

- ONNX 输入：`input` `[1,3,315,280]` float32；输出：`output` `[1,90,16]` float32（原始 logits，非 softmax）。
- ONNX 的 **227 个权重张量** 与 `best.pth` 逐元素完全一致（max diff = **0**）；与 `last.pth` 有差异（max diff = 4.72e-3）。
  → 确认 ONNX 确实由 **Stage2 best（epoch 12）** 导出，不是 Stage1，也不是 Stage2 last。
- `training_history.json`：`from = stage1 jieqi_web16_best.pth ep24`，`best_epoch = 12`，`epochs_run = 18`，`best_rev_macro_f1 = 0.9414`，`phone_used = false`。
- 本地复现 21 帧测试集：单格 99.26%、整盘 9/21、暗子 P/R/F1 均 100%、明子身份 94.62% —— 与 Stage2 报告完全一致。

---

## 二、集成实现

### 2.1 独立路径隔离

新增组件 `PaddiChess/External/JieqiBoardClassifierWeb16.cs`，与另两条路径完全隔离：

| 路径 | 模型文件 | 类别 | 语义 |
|---|---|---|---|
| 普通象棋 | `xiangqi-nano-v3.onnx` | 16 | `x` = other 杂项 |
| 17 类实验揭棋 | `jieqi17-v2.onnx` | 17 | `X/x` 由视觉区分 |
| **新 Web16** | `web16/jieqi_web16_stage2.onnx` | 16 | `x` = 通用暗子（红黑由规则定） |

独立的 SHA256、独立的 `Lazy<InferenceModel>`、独立的门控、独立的解码器、独立配置开关。

关键防护：
- Web16 模型缺失/哈希不匹配 → 明确抛 `IOException`，**不静默回退**到普通象棋模型。
- `JieqiUseWeb16Model` 默认 `false`；普通象棋和 17 类路径代码体未改动。
- `MapWeb16` 只接受 Web16 的 16 类输出，不复用普通象棋的 `x` 语义。

### 2.2 暗子红黑归属（规则代码，不是视觉）

`JieqiBoardClassifier.MapWeb16()` 对每个统一暗子 `x` 调用 `JieqiGame.DarkRole(square, true/false)`：

- 仅当**恰好一方**的起始格匹配时，才确定性地转成 `X`（红）或 `x`（黑）。
- 规则冲突/非起始格 → 置空 + 加入 `Uncertain` + 加入 `Rejected`，**绝不猜测、绝不静默导入**。
- 验证：21 帧测试集 345 个暗子格，规则解析 345/345（100%），与原 17 类真值逐格一致；拒识 0。

之前 `DarkRuleRef` C# 工具（调用真实 AB-JChess `DarkRole`）在独立样本上得到 342/344 = 99.42%，拒识 3.37%；本轮集成后的规则调用与此一致。

### 2.3 预处理一致性

`JieqiBoardClassifierWeb16.Infer()` 复用 `LocalBoardClassifier.Preprocess()`（训练张量就是用这个真实 C# 例程生成的）。之前已完成 6 样本 Python/C# 逐像素对照（max diff = 0.000000）和逐格标签对齐验证。本轮未新增第二套预处理。

ONNX 输出为 logits，适配器先做数值稳定的 softmax，再以 0.80 阈值标记低置信格。

### 2.4 配置与界面

- `AppPreferences.JieqiUseWeb16Model`（bool，默认 false），沿用现有 `System.Text.Json` 设置持久化；旧用户设置缺字段时自动取默认值，不受影响。
- 设置页“外部棋盘 · 识别与维护”区新增复选框与状态文本，显示当前实际使用的模型名，模型文件缺失时显示明确错误。
- 模型选择优先级显式：**Web16 > V2 > 普通象棋**（`MainWindow.ExternalJieqi.cs` 与 `JieqiTakeoverSession` 一致）。
- 校对窗口 `JieqiSetupWindow` 显示模型名与规则拒识暗子数；现有 90 格点击编辑、明子/颜色/暗子/空位修改、吃子手动录入全部保留。
- AB-JChess 校验链（`ValidateBoard` → `LoadFen` → 身份池）未改动，非法局面仍会明确报错。

### 2.5 资源打包（发现并修复了一个真实打包缺陷）

原 `PaddiChess.csproj` 的 `Assets/Recognition/*` glob **不递归**，导致 web16 子目录不会进入发布包。已新增明确的 Content 项，且只发布 ONNX + 文档（`best.pth` 是归档文件，不进入 Windows 安装包）。

验证：`dotnet publish -r win-x64`（framework-dependent）后：
- `Assets/Recognition/web16/jieqi_web16_stage2.onnx` 112,897,910 B，SHA256 与源一致。
- `runtime-assets.json` 已加入新条目；`verify-dependency-inventory.py` 通过（79 个资产/声明哈希，4 个 RID 全部通过）。

---

## 三、回归与验证

### 3.1 编译

完整解决方案（Core/Engine/External/Services/Sessions/主程序/测试）编译成功：**0 警告、0 错误**。

> 说明：本机缺少 Zig 0.13.0，`PikafishRules` 原生组件无法构建。我用 gitignored 的临时占位文件跳过原生构建步骤完成了编译验证，随后已删除占位文件。未下载任何构建工具链。

### 3.2 测试结果

| 范围 | 结果 |
|---|---|
| 聚焦单元测试（Jieqi mapping / JieqiGame / Preferences / InferenceModel） | **47/47 通过** |
| CI 识别回归子集 | **111/111 通过** |
| 大范围回归（排除需真实 `PaddiRules.exe` 的原生引擎类） | **582/582 通过，7 跳过** |

修复了 3 个**既有** V2 测试夹具的坐标错误（它们把黑方 rank-0 起始格误标为红方起始格，与权威 `DarkRole` 源码冲突，在本轮之前就失败）；只改测试夹具，未改生产代码。

### 3.3 普通象棋 / 17 类路径回归

- 普通象棋 16 类模型文件、哈希、解码逻辑、默认流程均未改动；相关测试通过。
- 17 类模型文件、哈希、解码逻辑均未改动；相关映射测试通过。
- 两者与新 Web16 的常量互异（新增断言测试）。

### 3.4 多窗口尺寸验证

用真实 C# `BoardLocator.Locate` + `Preprocess` 对同一截图做 100%/80%/60% 缩放（模拟最大化/还原/缩小），三次都成功定位并输出 315×280 张量；Web16 预测逐格完全一致（0 格差异），方向检测均为 red-at-top。过小窗口若定位失败会明确提示，不会静默输出错误局面。

---

## 四、真实独立测试 B012/B015

两局共 6 帧（g012 2 帧、g015 4 帧）此前未标注真值、未参与训练/调参。本轮：

1. 用真实 C# 部署预处理生成了 6 个张量（自动方向检测：g012 两帧 red-at-top，g015 四帧 black-at-top）。
2. 用 Stage2 ONNX 推理生成预测，全部 540 格 softmax 置信度 > 0.9，无低置信格。
3. 生成了一次性集中人工确认页面：`F:/dev/web16_precheck/B012_B015_人工确认.html`（含 6 张带标注叠加图 + 预测字符串）。
4. **未把预测当真值，未加入训练集，未据此调模型。**

**状态：等待用户一次性人工确认。** 这 6 帧的正式独立验收指标须在真值确认后计算；在此之前，B012/B015 仍是“未完成独立真值验收”的保留集。

---

## 五、Windows 构建与部署成本

### 5.1 构建

- 框架依赖发布（`dotnet publish -r win-x64 --self-contained false`）成功，模型资源已验证入包。
- **自包含 Windows 构建未完成**：本机缺少 Zig 0.13.0 与 `Microsoft.NETCore.App.Runtime.win-x64` 运行时包，且按用户要求不额外下载构建环境。GitHub Actions 的 `build-windows-artifact.yml` 具备完整 Zig 安装与打包流程，可在 CI 上产出正式 Windows 工件（本轮未触发）。

### 5.2 实测成本（本地 CPU，Python ONNX Runtime 1.23.2）

| 指标 | 数值 |
|---|---|
| 模型文件 | 107.67 MiB |
| 加载耗时 | ~1.17 s |
| 单张推理（默认线程） | 均值 ~208 ms，中位 ~208 ms，p95 ~234 ms |
| 单张推理（1 线程） | 均值 ~474 ms |
| 进程 RSS（加载后） | ~207 MB |
| 进程 RSS（推理后稳定） | ~434 MB |

对普通 PC 用户：模型体积比普通象棋模型（31 MB）大约 3.5 倍，首次连接有明显加载成本；CPU 单张 ~0.2–0.5 s 在人工校对场景下可接受，但不适合高频实时逐帧推理。未提供 GPU 加速假设。

---

## 六、最终验收问题逐项回答

1. **Stage2 ONNX 真实 SHA256 是否与训练包一致？** 是。`618277a3...e148a`，与包内 `SHA256.json` 逐字符一致。用户提示的 `a2559137...` 是 Stage1 哈希，`1d38e566...` 不存在。
2. **是否确认集成的是 epoch12 最佳模型？** 是。ONNX 全部 227 个权重与 `best.pth` 完全一致，与 `last.pth` 不同；训练记录 best_epoch=12。
3. **Web16 是否与普通象棋 16 类模型完全隔离？** 是。独立文件、独立哈希、独立解码器、独立配置开关；普通象棋路径未改动。
4. **暗子 X/x 是否通过 `DarkRole()` 正确解析？** 是，且仅在规则唯一确定时解析；21 帧测试 345/345 与原真值一致。
5. **不确定暗子是否会被正确拒识？** 是。规则冲突/非起始格 → 置空 + uncertain + rejected，绝不猜测；低置信格同样进入人工校对。
6. **B012/B015 是否完成独立真值验收？** **否**。已生成一次性人工确认页，等待用户确认真值后才能计算正式独立指标。
7. **Stage2 原有 21 张测试集结果能否复现？** 能。本地复现：单格 99.26%、整盘 9/21、暗子 P/R/F1=100%、明子身份 94.62%。
8. **普通象棋回归是否全部通过？** 是（含在 582 通过项中）。
9. **17 类揭棋旧路径是否没有回归？** 是；另修复了 3 个既有坐标错误的测试夹具。
10. **不同浏览器窗口尺寸能否正常识别？** 是。100%/80%/60% 三档几何重定位与预处理均成功，预测 0 格差异。
11. **Windows 构建是否成功？** 框架依赖发布成功并验证资源入包；**自包含 Windows 构建未完成**（缺 Zig 与运行时包，按要求未下载工具链），CI 流程具备完整构建能力。
12. **CPU 推理速度、加载时间、内存？** 加载 ~1.17 s；单张 ~208 ms（默认线程）/ ~474 ms（单线程）；稳定 RSS ~434 MB；模型 107.67 MiB。
13. **实际如何启用 Web16？** 设置 → 外部棋盘 → 勾选“揭棋模式使用电脑版网页专用 16 类模型”；开启后在揭棋接管连接时即使用该模型，校对窗口显示模型名与拒识格，确认局面后照常导入 AB-JChess。默认关闭。
14. **当前是否达到可实际使用标准？** 达到**可选的人工校对辅助**标准：视觉单格 99.26%、暗子规则 100%、能恢复合法中盘局面；但**整盘完全正确仅 9/21**，且 B012/B015 独立真值验收未完成，因此**不设置为默认模式**，保持人工校对，不能宣称“免校对可用”。

---

## 七、交付物清单

- 模型资产：`PaddiChess/Assets/Recognition/web16/`（ONNX + 来源文档 + SHA256 + 评估报告 + 归档 checkpoint/训练记录）
- 新适配器：`PaddiChess/External/JieqiBoardClassifierWeb16.cs`
- 改动文件：见 `git status`（12 个修改 + 2 个新增源文件/资源目录）
- B012/B015 集中确认页：`F:/dev/web16_precheck/B012_B015_人工确认.html`
- 报告：`docs/jieqi-web16-integration-report.md`（本文件）

约束遵守：未推送、未合并、未创建 Release/Tag；未使用手机模型/数据/验证集/防遗忘；未修改原始标注；未修改普通象棋和 17 类模型资产。
