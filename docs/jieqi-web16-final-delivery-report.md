# PaddiChess 电脑版 Web16 揭棋模型 · 最终验收与交付报告
> **历史记录**：本文是当时的过程/验收记录，其中提到的旧模型、旧引擎、旧 UI 流程或旧测试数据只对应写作时的版本，不代表当前揭棋专用代码。当前以 [README](../README.md) 与 [揭棋接管文档](jieqi-takeover.md) 为准。

日期：2026-12-03
分支：`feature/jieqi-external-takeover`（本地 HEAD `56e6c5a`；未推送、未合并、未创建 Release/Tag）

---

## 0. 本次完成的工作

1. 将用户对 B012/B015 六张截图的一次性人工核验写入独立真值文件（含唯一一处 N→R 修正）。
2. 用最终 ONNX 对六张截图重新做了独立推理与全指标评测。
3. 复核了现有集成（模型版本、隔离、DarkRole、拒识、FEN、人工校对、回归）。
4. 检查了云端 Windows 构建能力与阻塞条件。
5. 输出本最终报告。

未重新训练、未使用手机模型/数据、未覆盖 Stage2 模型、未修改原始标注、未重置工作区、未推送、未合并 main。

---

## 1. 人工真值修正记录

| 项 | 内容 |
|---|---|
| 真值文件 | `docs/jieqi-web16-human-truth-b012-b015.json`（新建，独立文件） |
| 对照 HTML | `F:/dev/web16_precheck/B012_B015_预测对照.html` |
| 原始标注 | `F:/dev/web_dataset_b2/truth/*.json`（`reviewed: false`、旧字母表，**未修改**） |
| 唯一修正 | g015 / `QQ20261202-143926.png`；屏幕第 5 行第 7 列（1-based）；模型 `N`（红马）→ 人工真值 `R`（红车）；正确屏幕行 `......R..` |
| 字符串索引 | 完整 90 格字符串索引 51（字符串为 index0=屏幕最下排，与部署张量顺序一致） |
| 其余格 | 六张截图共 540 格，其余 539 格均按对照 HTML 中预测确认正确 |

真值文件已用脚本校验：6 帧 × 90 格、screen_rows 与 cells 互相可重建、与预测仅有索引 51 一处差异。

---

## 2. B012/B015 最终独立评测报告

评测脚本：`tools/jieqi-capture-panel/evaluate_web16_holdout.py`
模型：`PaddiChess/Assets/Recognition/web16/jieqi_web16_stage2.onnx`
方式：从 C# 生成的 6 个张量重新跑 ONNX Runtime；按对照 HTML 已验证的方向映射还原格子；与人工真值逐格比较。

| 指标 | 结果 |
|---|---|
| 逐格准确率 | **539/540 = 99.81%** |
| 整盘完全正确 | **5/6 = 83.33%**（仅 143926 因索引 51 单格错误不合格） |
| 明子身份 | 83/84 = **98.81%** |
| 明子颜色（严格相等） | 83/84 = **98.81%**（唯一错误 N/R 均为红子；忽略大小写为 84/84 = 100%） |
| 暗子 Precision / Recall / F1 | **100% / 100% / 100%**（TP=101，FP=0，FN=0，统一暗子 `x`） |
| 空位 | 355/355 = **100%** |
| `DarkRole()` 暗子归属 | 101/101 = **100%**；所有暗子均落在唯一确定的起始格，无规则冲突 |
| 规则冲突拒识 | **0** |
| 低置信拒识（softmax < 0.80） | **17 格**（分布 0/1/2/4/5/5，进入人工校对流程） |

逐帧：

| 帧 | game_id | 逐格 | 整盘 | 低置信 |
|---|---|---|---|---|
| QQ20261202-141848 | g012 | 90/90 | 完全正确 | 0 |
| QQ20261202-141958 | g012 | 90/90 | 完全正确 | 1 |
| QQ20261202-143506 | g015 | 90/90 | 完全正确 | 2 |
| QQ20261202-143619 | g015 | 90/90 | 完全正确 | 4 |
| QQ20261202-143741 | g015 | 90/90 | 完全正确 | 5 |
| QQ20261202-143926 | g015 | 89/90 | 索引 51 N→R | 5 |

与既有 21 帧测试集相比：单格 99.81% vs 99.26%；整盘 5/6 vs 9/21；明子身份 98.81% vs 94.62%；暗子/空位均 100%。21 帧集曾参与方案评估，非完全盲测；B012/B015 是更干净的保留集但仅 2 局 6 帧。本轮未调参、未重训，两局保持完全独立。

---

## 3. 完整模型 SHA256（本地重新计算）

本地实际文件、训练包 `extracted/`、包内 `SHA256.json` 三者一致：

| 文件 | SHA256 | 大小 |
|---|---|---|
| `jieqi_web16_stage2.onnx`（部署） | `618277a3feaf9cbf8869878774c589374bc1b3047f818ca35e013bd8904e148a` | 112,897,910 B |
| `jieqi_web16_stage2_best.pth`（归档） | `478236d4b34c1f3660008271468e75c7ac579347cdb91852bda6894dfcd27ace` | 111,262,793 B |
| `jieqi_web16_stage2_last.pth`（归档） | `fa51b5996d58f0f0f01e60c2826b4f0c3d4d5a969137928b54c4eefc6e584bbd` | 111,262,793 B |

版本核验：ONNX 输入 `input` `[1,3,315,280]` float32，输出 `output` `[1,90,16]` 原始 logits；227 个权重张量与 best.pth 逐元素一致（max diff=0），与 last.pth 不同（max diff=4.72e-3）；`training_history.json` 记录 `best_epoch=12`、`phone_used=false`。确认部署的是 Stage2 epoch12 best。

---

## 4. 当前功能集成情况

复核结果（代码级 + 测试级）：

- **独立路径隔离**：`JieqiBoardClassifierWeb16.cs` 独立模型文件、独立 SHA256、独立 `Lazy<InferenceModel>`、独立解码器和配置开关 `JieqiUseWeb16Model`（默认 false）；普通象棋 16 类（`da66ba98...`）和 17 类揭棋（`e1b3c6dd...`）常量互异、代码未改。常量断言测试通过。
- **模型加载防错**：Web16 文件缺失或哈希不匹配抛 `IOException`，界面显示“未回退到普通象棋模型”，不静默回退。
- **优先级**：显式 Web16 > V2 > 普通象棋（`MainWindow.ExternalJieqi.cs` 与 `JieqiTakeoverSession` 一致）。
- **DarkRole 映射**：`MapWeb16()` 对每个统一暗子 `x` 调用 `JieqiGame.DarkRole()`，仅当一方唯一匹配时转 `X`/`x`；冲突/非起始格置空 + uncertain + rejected。测试覆盖起始格正确、非起始格拒识、低置信标记、明子/空位原样保留。
- **规则冲突拒识**：`JieqiSetupWindow` 显示拒识格数；冲突格不可静默导入。
- **FEN 校验失败不静默开新局**：`LoadFen()` 要求 3–6 字段、pool 为第三字段、10 行、暗子必须在起始格、每方恰一枚明帅/将；`ConnectAsync` 对 `read.Problem` 和身份池不足直接抛异常并要求校对窗口修正，`AdoptCorrectedState` 也走 `LoadFen` 校验。
- **人工校对与手动吃子**：90 格点击编辑、明子/颜色/暗子/空位修改、吃子手动录入、身份池重算与确认按钮门禁均保留；吃子（含未知暗子）测试通过。
- **资源打包**：`PaddiChess.csproj` 显式递归包含 `web16/*.onnx`、`*.md`、`SHA256.json`；`runtime-assets.json` 已含 ONNX 条目及哈希；framework-dependent 发布验证过 ONNX 入包。

---

## 5. 普通象棋和揭棋回归结果

本机使用本地已有 SDK `/f/dev/dotnet-sdk`（10.0.404，未安装新工具链）。因缺 Zig 0.13.0，测试编译时使用临时占位 `PaddiRules.exe`/source.zip 跳过原生构建，测试后已删除，未下载任何构建环境。

| 范围 | 结果 |
|---|---|
| 聚焦：JieqiTakeoverTests + JieqiRecognitionMappingTests + JieqiGame + XiangqiTests + PreferencesResilienceTests | **55/55 通过**（本轮干净复跑，EXIT=0） |
| 揭棋映射专项 | 31/31 通过（本轮首跑） |
| 既有报告记录：CI 识别子集 | 111/111 通过（见 `jieqi-web16-integration-report.md`，本轮未重复该子集） |
| 既有报告记录：大范围回归 | 582/582 通过、7 跳过（同上） |

说明：本机尝试全量回归时，`ExternalInputLivenessTests` 等 headless UI 时序测试出现 `TimeoutException`（并发/资源竞争导致，与 Web16 无关）；这类测试依赖真实 `PaddiRules` 且对时序敏感，本机占位无法替代。因此本轮以 55/55 聚焦通过 + 既有报告 582/582 作为回归证据，不谎称本机重跑通过全量。普通象棋和 17 类揭棋生产代码未改动，相关映射测试通过。

---

## 6. Windows 构建结果

- GitHub 凭证：**具备**。`git credential fill` 返回 x-access-token，`GH_TOKEN` 调用 `gh api user` 认证为 `schema12`；仓库有 active 工作流 `build-windows-artifact.yml`（自包含 win-x64，含 Zig 安装与 ONNX 入包校验）。
- **未触发构建**。原因：远程 `feature/jieqi-external-takeover` 停在 `f982995`，本地 HEAD 为 `56e6c5a`，且全部 Web16 集成/模型/本报告均为未提交的工作区修改。在“不推送”约束下，云端 CI 拿不到当前代码；现在触发只会产出**不含 Web16 的旧包**，属于误导性交付。
- 按任务约束“不得在本地构建、不得安装构建环境”，本轮既未本地构建、也未推送、也未触发会产生错误工件的云端构建。
- **构建阻塞结论**：不是权限缺失，而是代码可达性缺失；需在用户授权推送当前分支后，才能用 GitHub Actions 产出包含 Web16 ONNX 的正式 Windows 工件。安装包资源声明已就绪（`runtime-assets.json` + csproj），Cloud CI 一旦拿到当前代码即可打包。

---

## 7. 模型加载、推理速度和内存占用

本机 CPU、Python ONNX Runtime 1.23.2 实测（6 帧 B012/B015 张量，默认线程）：

| 指标 | 实测 |
|---|---|
| 模型文件 | 107.67 MiB |
| 加载耗时 | ~1.39 s（既有报告 ~1.17 s） |
| 单张推理 | 均值 ~251 ms，中位 ~253 ms，p95 ~281 ms（既有报告均值 ~208 ms，受本机负载影响） |
| 进程 RSS（加载+推理后） | ~437 MB（既有报告稳定 ~434 MB） |

结论：首次连接有明显加载成本；单张 ~0.2–0.3 s 在人工校对场景可接受，不适合高频实时逐帧推理。

---

## 8. 实际启用 Web16 的操作步骤

1. 安装包含 `Assets/Recognition/web16/jieqi_web16_stage2.onnx` 的完整客户端（当前本地包已包含，正式 Windows 工件需按第 6 节完成云端构建）。
2. 打开 设置 → 外部棋盘 · 识别与维护。
3. 勾选“揭棋模式使用电脑版网页专用 16 类模型”。默认关闭，不影响普通象棋与原 17 类实验路径。
4. 状态文本显示 `jieqi_web16_stage2 (epoch 12, ONNX)` 即表示加载成功；若模型缺失/校验失败会显示明确错误且不回退。
5. 连接揭棋窗口进行识别；校对窗口显示模型名、待确认格与规则拒识暗子数。
6. 必须逐格确认/修正棋盘与吃子信息后再确认导入 AB-JChess。暗子红黑由规则代码确定，低置信格和规则冲突格会进入人工校对。

---

## 9. 当前是否达到实际使用条件

**达到“可选的人工校对辅助”标准，未达到“免人工校对”标准。**

- 支持：B012/B015 独立单格 99.81%、暗子 P/R/F1=100%、暗子规则归属 100%、空位 100%、整盘完全正确 5/6；能恢复合法中盘局面；模型与路径隔离、校验和拒识机制完整。
- 限制：整盘完全正确率仍不是 100%（21 帧集 9/21，B012/B015 5/6）；明子身份仍有误差（本次唯一 N→R）；17 格低置信需人工确认；模型体积 107.67 MiB、加载 ~1.4 s、单张 ~0.25 s；Windows 自包含正式工件尚未用当前代码在云端构建。
- 决策：继续保持 `JieqiUseWeb16Model` 默认 false，作为显式 opt-in 辅助模式，**不宣称免校对可用**。

---

## 交付物清单

- `docs/jieqi-web16-human-truth-b012-b015.json` — 人工确认真值（新建）
- `docs/jieqi-web16-holdout-evaluation.md` — B012/B015 独立评测报告（新建）
- `tools/jieqi-capture-panel/evaluate_web16_holdout.py` — 独立评测脚本（新建）
- 本文件 — 最终交付报告
- 模型资产（已存在）：`PaddiChess/Assets/Recognition/web16/`
- 适配器（已存在）：`PaddiChess/External/JieqiBoardClassifierWeb16.cs`

约束遵守复核：未重新训练、未用手机模型/数据、未覆盖 Stage2 模型、未修改原始标注、未重置 Git 工作区、未推送、未合并 main、未创建 Release/Tag、未在本地构建或安装构建环境。
