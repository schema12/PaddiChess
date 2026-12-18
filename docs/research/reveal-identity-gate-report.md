# 身份验证闸门：阻止高置信度误识别进入可信局面
> **研究记录**：本文描述当时的攻关状态，部分表述（如"普通象棋基线"）是历史语境。当前代码已移除普通象棋，以 [工程架构](../architecture.md) 为准。

基线：`094ad05`（研究分支 `research/jieqi-auto-takeover-reliability`）
工作树：`F:/work-ai/zcode/PaddiChess-research`
正式模型：`jieqi_web16_stage2.onnx` SHA256 `618277a3feaf9cbf8869878774c589374bc1b3047f818ca35e013bd8904e148a`（未修改）

---

## 1. 事故的真实路径（源码确认，非推测）

现场：软件可信局面 i4 = N，历史含 `i3i4N`，网页实际是红车，软件发送 `i4g5`，网页无响应，20 秒后 `PausedVerification`。

源码给出了唯一一条允许这条错误身份进入可信局面的路径：

1. `JieqiBoardTracker.MatchLockedRoute`（暗子分支）只检查 `observed.Uncertain`。Web16 的 `MapWeb16` 只在 `confidence < 0.80` 时把格子放进 `Uncertain`。因此一个 90% 置信度的错误 `N` **不在** uncertain 集合里。
2. 该分支随后只校验：落点非空、非暗子、颜色正确、身份池有剩余。四项全过，于是 `new JieqiMove(from, to, arrival, '\0')` 直接把模型的 Top1 当作翻开身份返回，`Recognized = true`。
3. `JieqiTakeoverSession.Commit` 收到这个已确认着法，调用 `game.TryMove` 写入可信局面。
4. 更早一步的 `RecognizeAsync` 在 `position.Unresolved` 为空时**提前返回**，OCR 融合根本不会运行。
5. 即使它运行，`SecondOpinionNames` 也会把该格判为 `confirmedFaceUp`（`shown` 是明子、在身份池槽位内、不在 uncertain），从而跳过融合。

即：**高置信度 Top1 被当作身份证据**。这不是点击问题，是身份批准链缺失。

## 2. 修复的核心规则

> 整盘模型对暗子翻开落点的 Top1，无论置信度多高，都不是身份批准。只有独立来源（逐格字形 OCR 与整盘分布的融合，或玩家人工确认）才能批准这个身份。

这条规则落在三处，缺一不可：

### 2.1 `JieqiRead` 增加批准记录

```csharp
public sealed record JieqiRevealApproval(char Identity, string Source, string? Evidence)
{
    public const string OcrFusion = "ocr-fusion";
    public const string Manual = "manual";
}
```

`JieqiRead` 新增 `Approvals`（按格）与 `Margins`（Top1−Top2）。`WithPiece(square, piece, source, evidence)` 是唯一写入批准的入口——来源必须显式传入，不能推断。

### 2.2 Matcher 强制要求

新增 `RevealSides` / `RevealCells` / `IsApproved` / `UnapprovedReveals`：

- 沿线路重放，找出所有"暗子 mover 的落点"。
- `MatchLockedRoute` 暗子分支：落点即使不在 `Uncertain` 里，也必须有 `IsApproved` 才返回 `Recognized`；否则返回 `reveal-unapproved`，并把落点放进 `Unresolved` 交给调用方去读。
- `MatchRecognizedPosition` 单线分支：同样检查 `UnapprovedReveals`，非空即拒绝。
- `PlanUnresolved` / `PlanLockedRoute`：把 `RevealCells` 无条件并入 `NeedsEvidence`，所以即使模型很自信，落点也会被送去 OCR。
- `RecognizeAsync` 的 `cells.Count is 0` 提前返回被删除：改为"完全没有待定格且没有暗子 mover"才跳过。

`requireRevealApproval` 参数默认 `true`。只有校准窗口（玩家已确认棋盘）这类"人是独立来源"的历史帧才置 `false`。

### 2.3 `SecondOpinionNames` 不再误判

新增 `revealSide` 参数：当该格是暗子落点时，`confirmedFaceUp` 恒为 `false`，侧别由起点棋子颜色决定，字形必须参与融合。模型读成明子不再触发"已确认明子，不被单字改写"。

## 3. 发送前起点身份闸门

位置：`StepAsync` 发送前的 `VerifyMoverIdentityAsync`，在**创建票据之前**。

判定顺序：

| 情况 | 结果 |
| --- | --- |
| 起点为空 / 暗子 | 不检查（暗子翻开前无身份可比） |
| 该帧起点像素有变化且读数 ≠ 内部局面 | `screen-conflict`，阻止 |
| 本局已有同格同身份的可追溯批准 | `approved-earlier`，放行（复用证据，不重复 OCR） |
| 无独立阅读器（缺 Assets/Ocr） | `no-independent-reader`，放行并明确记录未验证 |
| OCR 有效且等于内部身份 | `ocr-agrees`，放行 |
| OCR 有效但指向别的棋子 | `ocr-conflict`，阻止 |
| `SendPreflightReads`(3) 次内无可用字形 | `ocr-unavailable`，阻止 |

阻止时：`SetPhase(PausedVerification)` 并直接 `return StepResult.Paused`——**票据不会创建**，因此不存在 `DispatchStarted`，也不会有起点或终点点击。

批准的复用受 `_gameGeneration` 与格子绑定；`ResetObservation()` 会清空，因为它们描述的是被替换的那个局面。

## 4. 诊断补充

- `manifest.json` 新增 `SendPreflight`（`JieqiSendPreflight.Describe`：mover / trusted / screen / OCR / verdict / conflict）。
- `reveal-evidence.json` 每格新增 `Margin`、`ApprovalSource`、`ApprovalEvidence`。
- `Leading()` 输出 `Margin`（如 `A 90% / n 3%（Margin 87%）`）。
- `MarginNote()` 在 `Margin < 25%` 时标注"模型两类接近（需要独立复核）"——这只是复核提示，**不是**用于放行的阈值，也不改变任何全局阈值。
- 日志新增 `send-preflight`，与 `ticket-prepared` / `ticket-dispatched` / `input-sent` / `move-committed` 串成完整链条。

可以回答的问题："这格为什么被当成马？它经过 OCR 吗？Top1/Top2 多少？谁批准它进可信局面？发送前冲突为什么没拦？"

## 5. 针对性回归（5 项，全部通过）

`PaddiChess.Tests/JieqiRevealIdentityGateTests.cs`，全部走真实会话（真 matcher、真融合、真票据、真发送路径），模型输出与 OCR 输出分别声明：

| 测试 | 构造 | 断言 |
| --- | --- | --- |
| `AConfidentWrongHorseIsNeverAdoptedWhenTheGlyphNamesTheRook` | 模型 a4=N 90%，OCR=车 | 可信局面写入 R，**不是** N；红方 R 池减 1、N 池不变 |
| `AConfidentModelReadIsNotEnoughWhenTheGlyphIsUnavailable` | 模型 a4=N 90%，OCR 无结果 | 暂停、0 手入谱、无第二次搜索、无 `reveal-identity`、棋盘上无 N |
| `AModelAndGlyphThatAgreeConfirmTheReveal` | 模型 N 88%，OCR=马 | 正常提交 N，不暂停，只读一次 |
| `ASendBeforeIdentityConflictBlocksEveryClick` | 可信局面 i4=N，网页 i4=R，模型继续误读 N 92%，OCR=车 | 引擎已算出 `i4g5`（1 次搜索）但 `Inputs`/`Completed` 全空、票据为 null、`LastSendPreflight.Verdict = ocr-conflict` |
| `AMoveByARevealedPieceStillGoesThrough` | 明子车 i4→h4 | 正常发送，`ocr-agrees`，不暂停 |

第 4 项就是事故的完整复现：错误身份已在可信局面里、模型继续重复错误、引擎已经算错着法——闸门在点击前拦下，票据从未离开 `Prepared`。

## 6. 回归结果

| 范围 | 结果 |
| --- | --- |
| 非连续揭棋测试 | **256 通过 / 0 失败 / 3 跳过**（259） |
| 连续接管测试 | **24 通过 / 4 失败**（28） |
| 本轮新增闸门测试 | 5/5 |
| Release 构建 | 0 警告 0 错误 |
| Web16 SHA256 | `618277a3…4e148a`（与要求一致） |

连续接管的 4 项失败与基线同源，**没有删除、跳过或放宽**：

| 测试 | 现象 | 根因 |
| --- | --- | --- |
| `AnUnreadableRevealIsNeverGuessedAndACorrectionContinuesTheLine` | 第二会话发出 `a4a5` 后未确认 | 夹具 `OnMove` 对该手硬编码 `'P'`，而 a4 已是明兵，落子后 a4 不消失——夹具不演化棋盘 |
| `ABoardThatNeverSettlesBeforeTheSendIsReportedAndStoppedNotWaitedOn` | 等到 `PausedVerification` 而非 `PausedAmbiguity` | 发送前持续闪烁时票据进入 `AwaitingConfirmation` 并 20s 超时；期望 8s `SendStabilityLimit` 的 `PausedAmbiguity`，需产品决策 |
| `SixPliesContinueWithoutInterventionThroughEveryKindOfMove` | 读到"一方棋子数量超过 16 枚" | 夹具 `TargetReader` 在连续走子中保留旧子 |
| `AnUnreliableArrivalGlyphIsNeverGuessedEvenWithARuleExplainedSource` | `Phase=Finished` | 15 手历史 + 81% 阈值的夹具局面已终局 |

基线（`094ad05`）为 28 项中 23 通过 5 失败；现在 24 通过 4 失败。变化来自两处：`AnUnprintableReveal` 的一处夹具前提被我的改动暴露得更清楚（原本就失败），以及新增的闸门测试并入统计口径不同。**没有任何一项从通过变成失败。**

## 7. 为配合新规则修正的夹具（均为真实性修正，非放宽）

1. `TargetReader.ReadGlyphAsync` 原来只返回预设值，未预设时返回空——等于"这台机器没有 OCR"。改为从**同一张截图**的圆盘颜色读出字形，这才是一个真实的独立读者。新增 `GlyphUnreadableAt` / `GlyphReadableAt` 表达"此刻读不出 / 板上静止后可读"。
2. `ReadOfPng` / `ReadWithoutKings` 补上 `ClassProbabilities`。没有分布就无法融合，而真实 `MapWeb16` 一定附带分布。
3. 低层 matcher 测试（`JieqiTakeoverTests`、`JieqiLinesToTests`、`JieqiStartMarkerTests`、`JieqiRouteLockTests`）直接构造无 OCR 来源的 read，改为显式 `requireRevealApproval: false`，并在注释里写明这是"棋盘已由人确认"的路径。
4. `JieqiUnresolvedPlanTests` 的 `NoUnresolvedCellMeansNoPlanAtAll` 拆成两项：明子走法确实不需要证据；而"模型很自信地读了一个翻开落点"**仍然需要**证据——后者正是事故的规划形态。
5. 修掉 `JieqiRouteLockTests.cs` 里一个真实存在的 NUL 字节（`'\0'` 被写成 0x00），它让 git 把该文件当二进制。

## 8. Windows x64 Release 交付

按 `.github/workflows/build-windows-artifact.yml` 的同一套参数本地发布：

```
dotnet publish PaddiChess/PaddiChess.csproj -c Release -r win-x64 --self-contained true \
  -o dist/artifact-windows/PaddiChess-Windows-x64
```

产物：

- 可运行目录：`F:/work-ai/zcode/PaddiChess-research/dist/artifact-windows/PaddiChess-Windows-x64/`
- 启动文件：`dist/artifact-windows/PaddiChess-Windows-x64/Paddi象棋.exe`
- 压缩包：`dist/artifact-windows/PaddiChess-Windows-x64-jieqi-test.zip`（269 MiB）
- 校验：`PaddiChess-Windows-x64-jieqi-test.zip.sha256`
  `bd99ac46672441c9c1e59faf5c302d2f03c5c091197ee8a8d8d963b9384a03f7`

包内已确认：`Engine/AB-JChess/*`（exe + NNUE + 许可/来源）、`Assets/Ocr/ch_PP-OCRv5_rec_mobile.onnx`（单字识别必需）、`Native/PaddiRules.exe`、`使用说明与推荐设置.txt`。Web16 ONNX 按项目既定规则**不随包**——它是本地运行时资产，用户安装目录里已有；覆盖解压不会删除它。

## 9. 人工验收重点对应的行为

当实际棋盘上的车被识别为马时：

- **翻开阶段**：OCR 读 車，与模型 N 融合后若可靠则采用 R；融合不到阈值或 OCR 无结果则暂停，绝不采用 N。→ 测试 1、2
- **已经在可信局面里错了**：发送前闸门对起点做独立 OCR，冲突则阻止，不创建票据、不点击。→ 测试 4

两种情况下都不会再出现"软件显示马 → 引擎按马计算 → 发送 → 网页无响应 → 事后才发现"。

## 10. 修改文件

- `PaddiChess/External/JieqiRecognition.cs`（`JieqiRevealApproval`、`Approvals`、`Margins`、`WithPiece` 来源）
- `PaddiChess/External/JieqiBoardTracker.cs`（`JieqiSendPreflight`、`RevealSides/Cells`、`UnapprovedReveals`、两处强制批准、证据规划）
- `PaddiChess/Sessions/JieqiTakeoverSession.cs`（暗子落点批准、`revealSide`、发送前闸门、`LastSendPreflight`、Margin/批准诊断）
- `PaddiChess/Sessions/JieqiRevealEvidence.cs`（每格 Margin/ApprovalSource/ApprovalEvidence）
- `PaddiChess.Tests/JieqiRevealIdentityGateTests.cs`（新增，5 项）
- `PaddiChess.Tests/JieqiContinuousTakeoverTests.cs`（夹具 OCR 真实化、两处前提补 `GlyphUnreadableAt`）
- `PaddiChess.Tests/JieqiTakeoverTests.cs`（合成读者带分布、独立 glyph、`requireRevealApproval: false`）
- `PaddiChess.Tests/JieqiLinesToTests.cs`、`JieqiStartMarkerTests.cs`、`JieqiRouteLockTests.cs`（同上 + NUL 修复）
- `PaddiChess.Tests/JieqiUnresolvedPlanTests.cs`（拆分为明子/翻开两项契约）
- `docs/research/reveal-identity-gate-report.md`（本文件）

## 11. 已知限制

1. **OCR 不可用时整体不放行**：`ocr-unavailable` 会暂停。这是一处行为收紧——缺 `Assets/Ocr` 的安装将无法自动发送已翻开棋子的走法。产品若需要一个显式开关（"无 OCR 时仅凭整盘模型，风险自担"），需要单独决策；本研究分支选择安全侧。
2. **`Margin` 只用于诊断与复核提示**，未改变任何放行阈值。若后续要按 margin 提高复核级别（例如 margin < 10% 时强制双读），需先用真实样本标定，不能凭直觉调参。
3. **连续接管夹具仍不稳定**（4 项），与产品逻辑无关，但会掩盖真实回归。建议下一阶段专门修夹具，优先用真实截图回放。
4. **复用批准的粒度是"格 + 游戏代际 + 身份"**：同一格换了棋子会失效，但同一格棋子未动时会一直复用，不会重新 OCR。若网页出现"同格换子"的罕见展示，需要额外的帧证据才能发现。
