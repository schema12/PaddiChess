# 揭棋状态转换层重构实施报告
> **研究记录**：本文描述当时的攻关状态，部分表述（如"普通象棋基线"）是历史语境。当前代码已移除普通象棋，以 [工程架构](../architecture.md) 为准。

基线：`5b109be`（分支 `research/jieqi-auto-takeover-reliability`，其祖先 `7d28fd2`）
范围：仅揭棋模式；普通象棋、Web16 模型、ONNX、阵营/棋种识别、30 秒预算常量未改。

---

## A. Git 信息

- 最终分支：`research/jieqi-auto-takeover-reliability`
- 基线 HEAD：`5b109be`
- 实施 commit：
  - `7fcac7d feat(jieqi): simulate candidate lines from the authoritative game`（代码、测试与本报告）
  - 报告链接更新提交见本节末尾
- 工作区：提交后干净
- 推送：已推送到 `origin/research/jieqi-auto-takeover-reliability`
- 未合并 main，未改写远端历史。

## B. 核心架构改动

### B.1 新模拟器

新增 `PaddiChess/External/JieqiLineSimulator.cs`：

- `Simulate(game, candidates, observedBoard, baseline, frame, ...)` → `JieqiSimulationResult`；
- `SimulateRoute(replay, route, observed, ...)` → `JieqiSimulatedLine`；
- `Clone(game)` 通过 `StartFen + UciMoveList` 重放得到独立副本；
- `CheckContinuity(saved, read, baseline, frame, marker)` 在精确连续性失败后用同一模拟器复核。

每条路径都在独立 `JieqiGame` 副本上顺序执行真实 `TryMove`，因此棋盘、身份池、吃子账本、
历史与行棋方都来自同一个位置；模拟结束用 `GoToPly(startPly)` 还原，绝不修改调用方棋局。

### B.2 Reconcile / ResolveLines / ResolvePair 的去向

- `JieqiBoardTracker.Reconcile` 已删除。像素差分只剩 `JieqiLineSimulator.ChangedCells`，
  用于判断“哪些格在屏幕上变化”和“目的地是否可见”，不再决定某格取旧棋盘还是模型读数。
- `ResolveLines` / `ResolvePair` 的整盘 `SameBoard` 比较已删除；`ResolveLines` 现在只是
  模拟器的薄委托，`LinesTo` 直接由模拟器生成路径。
- `RuleFixedCells`（仅坐标集合）删除；规则固定格改为 `JieqiSimulatedLine.RuleFixed`
  的身份映射，真正参与最终候选结果。

### B.3 RuleFixed / EvidenceRequired / NoiseIgnored

- `RuleFixed`：路径未被占用的格，其最终内容由模拟棋盘决定。模型读数不同：
  - 占位相同、身份不同 → 记为 `NoiseIgnored`；
  - 占位不同、该格像素未变化 → 记为 `NoiseIgnored`（162735 的 `e3=X`）；
  - 占位不同、该格像素确实变化 → 占位冲突，整条路径拒绝。
- `EvidenceRequired`：暗子落点。只有这些格进入 `PendingDecision` 和候选面板。
- `NoiseIgnored`：只写诊断日志与诊断包，不否决路径、不写回棋局。

### B.4 权威状态与视觉基线

- `JieqiGame _game` 是唯一权威局面；`JieqiBoardTracker` 只保留像素基线与候选缓存。
- `JieqiLineSimulator.Clone` 生成事务副本；提交时才替换 `_game`。
- `JieqiLogicalBaseline` 新增 `RootKind`（`Original` / `Rebuilt`），随基线持久化。
- 重新定位只重建视觉基线，不替换权威棋局。

### B.5 原子提交

`JieqiTakeoverSession.Commit`：

1. `next = JieqiLineSimulator.Clone(_game)`；
2. 在 `next` 上顺序 `TryMove` 整条路径；
3. `next.ValidateIdentityBookkeeping()`；
4. 全部通过后一次性 `_game = next`，再更新 tracker 基线、票据、日志与阶段；
5. 任一步失败：`_game` 未变、票据未确认、`_unresolved` 未清空。

## C. 原审计问题修复对照

| 编号 | 实际修改 | 位置 | 验证 |
| --- | --- | --- | --- |
| R1 混合棋盘 | 删除 `Reconcile`，候选棋盘只由完整模拟产生；像素只判断变化与目的地可见性 | `JieqiLineSimulator.Simulate/SimulateRoute` | `AStaleSourcePixelDoesNotKeepTheOldPieceAndTheBoardStaysLegal`（162735 两手指路、红方 16 子） |
| R2 规则固定格误读否决 | `RuleFixed` 身份映射参与结果；目的地可见但身份不同的规则固定格记为噪声 | `SimulateRoute` 规则格扫描 | `TheRuleFixedCaptureSquareIsNotVetoedByAModelMisread`（163246 `i4=b` 仍得 `h0g2B g5i4`、`i4=n`） |
| R3 `_inherited` 按格缓存 | 删除 `_inherited/_inheritedGeneration/InheritedIdentity/RememberInherited/CheckInheritedIdentity` 及两处调用 | `JieqiTakeoverSession` | `AnIdentityMovesWithThePieceAndTheOldSquareIsEmpty`、`ACapturedIdentityNeverComesBackToItsOldSquare` |
| R4 Unresolved 来源错误 | `TrackUnresolved` 输入改为模拟器 `EvidenceRequired`；模型未决但规则已定的格不再进面板 | `TrackUnresolved` + `MatchRecognizedPosition` | `OnlyTheRevealSquareNeedsEvidence` |
| R5 人工确认重复旧棋盘、UI 吞错 | `TrySimulateManual` 从冻结 `SourceGame` 重放完整路径；`ApplyCandidates` 走 `RunJieqiCommand` 单飞；失败保留待确认与已选；`_operationFeedback` 优先显示失败层 | `TrySimulateManual`、`ApplyManualIdentitiesAsync`、`ApplyJieqiCandidatesAsync`、`PauseLine/RenderStatusLine` | `ACorrectManualIdentityCommitsAndAWrongOneLeavesTheGameUntouched`、`ASameStepRefreshKeepsThePlayersPickAndANewStepClearsIt` |
| R6 自动重建新根、票据遗留、恢复覆盖暂停 | `ConnectJieqiExternalAsync` 拆成 A 重新定位 / B 连续性恢复 / C 显式重建；C 需二次点击并退役旧票据；`ResumeFromContinuityAsync` 检测 `ConnectAsync` 的暂停并保留 | `ConnectJieqiExternalAsync`、`RebuildJieqiRootAsync`、`RetireJieqiTicketForRebuild`、`ResumeFromContinuityAsync` | 连续性/票据/UI 组 129 项通过；`RootKind` 持久化 |
| R7 新局忽略控制方 | `freshGame` 使用 `controllerRedOverride ?? SelectedControllerRed`；方向不再决定控制方；黑方先走明确拒绝 | `ConnectJieqiExternalAsync` freshGame 分支 | 代码路径 + 日志 `controllerRed=` 取用户值；手工验证项见 F |
| R8 账本失败不回滚 | `Commit` 改为副本提交，账本失败时权威棋局不变 | `Commit` | 交易式路径；人工错误身份测试验证失败不改棋局 |
| R9 重复状态 | `_inherited` 删除；未决集合、候选面板、日志统一用 `EvidenceRequired`；`RootKind` 区分原局/重建 | 多处 | 上述测试 |

## D. 测试结果

新增测试：

- `PaddiChess.Tests/JieqiSimulationArchitectureTests.cs`（9 项）：162735 陈旧源、163246 规则固定捕获、身份随子移动、吃子不复活、连续性扩展、模拟器不改调用方棋局等。
- `PaddiChess.Tests/JieqiManualConfirmationTests.cs`（2 项）：同一步刷新保留已选、错误身份不修改棋局且保留待确认、正确身份提交成功。

运行结果（本地 Debug）：

| 组 | 结果 |
| --- | --- |
| 追踪器/模拟/现场回归（含新 9 项、人工确认 2 项） | 76 / 76 |
| 预算、票证、UI、连续性、阵营分离、身份门（含 `JieqiTurnBudgetTests` 16 项） | 129 / 129 |
| 连续接管套件（排除 4 项历史失败） | 23 / 23（`TheProductionDeepPathRecordsAnOcrTraceForTheSameScreenshot` 单独运行通过，属套件内干扰） |
| 历史连续接管基线 | 24 / 28，与 `7d28fd2` 基线一致：`AnUnreadableRevealIsNeverGuessedAndACorrectionContinuesTheLine`、`ABoardThatNeverSettlesBeforeTheSendIsReportedAndStoppedNotWaitedOn`、`SixPliesContinueWithoutInterventionThroughEveryKindOfMove`、`AnUnreliableArrivalGlyphIsNeverGuessedEvenWithARuleExplainedSource` 仍失败 |

未修改任何断言、未跳过测试、未放宽阈值。已确认低置信字形仍会因融合达到阈值而被接受（`AnUnreliableArrivalGlyph…` 的既有行为），本轮未调整阈值。

未能自动化的项目：

- “新局控制方不被几何方向覆盖”需要 MainWindow + 窗口捕获，未建立端到端 UI 自动化；代码路径已改为用户选择优先，需人工实战确认日志 `controllerRed`。
- “重新定位失败不重建新根”“显式重建新根二次确认”“应用按钮单飞”属交互流程，已通过代码路径与状态投影验证，建议人工点测。

## E. 构建结果

- 本地 `dotnet build PaddiChess.slnx -c Release`：成功，0 错误；仅 2 条既有测试分析器警告。
- GitHub Actions Windows x64 构建：[Run 49586481712](https://github.com/schema12/PaddiChess/actions/runs/49586481712) 成功（`build-windows-artifact.yml`, `build_type=full`, 提交 `7fcac7d`）。
- 构建产物：`PaddiChess-Windows-x64-full`（含正式模型文件，模型 SHA256 未改变）。

## F. 未解决问题与人工验证项

1. 低置信字形与模型棋种融合后仍可能达到 80% 阈值（既有 `AnUnreliableArrivalGlyph…` 夹具），属识别策略问题，本轮按要求未调阈值。
2. 新局控制方修复需实战确认：选择“接管黑方 / 红方先走”时日志应为 `controllerRed=False redFirst=True`，且程序等待红方首手。
3. 自动恢复循环遇到连续性失败现在会暂停并保留原局；连续多次“重新定位”不会自动重建，需人工选择“以当前画面重建新根”。
4. 诊断包新增字段（模拟棋盘、RuleFixed、NoiseIgnored、RootKind）需在下一轮实战日志中确认落盘。
5. `AnUnreadableReveal…` 与 `ABoardThatNeverSettles…` 两项历史夹具的具体超时原因未在本轮修复范围内；未改断言。

---

## 定向缺陷修复（承接复核意见）

本轮起点 HEAD `faefa7a`，同一研究分支 `research/jieqi-auto-takeover-reliability`。仅揭棋模式；普通象棋、Web16 模型、阈值、30 秒预算常量未改。

### 1. 连续性基线错误（P0）

- 根因：`ConnectJieqiExternalAsync` 曾把当前帧 `BoardObservation.Read(frame, geometry)` 同时作为 `baseline` 与 `frame` 传入 `CheckContinuity`，`ChangedCells(baseline, frame)` 恒为 0，导致 `Unchanged` 提前短路候选模拟。
- 修复：
  - 新增 `PaddiChess/External/JieqiVisualBaseline.cs`：保存已接受帧的 90 格样本 + 来源证明（`FrameSequence`、`FrameSha256`、`CapturedAtUtc`、`SampleSha256`、`FrameId`、`SessionId`、`PositionFen`），JSON 持久化；`Restore()` 逐项校验长度、样本哈希、捕获时间，伪造/损坏返回 null。`JieqiObservationBatch` 表示当前新捕获帧及其来源。
  - `JieqiLineSimulator.CheckContinuity(saved, read, visualBaseline, observation, ...)` 重写：
    - `Unchanged` 只在存在有效历史视觉基线、且与当前观察不是同一次捕获（校验 `FrameSequence`+`FrameSha256`、`SessionId`+`FrameId`、`CapturedAtUtc`+`FrameSha256`）、基线位置等于待证明权威局面、且像素差分为 0 时返回；
    - 缺少/无效基线或基线属于不同局面时，进入候选模拟回退；模拟证明唯一合法路径（含身份证据、身份池、账本校验）才返回 `SinglePly/MultiPlyUnique`；
    - 无法证明时返回 `ManualResyncRequired`（新增 `JieqiContinuityFailure.NoVisualBaseline`），绝不伪装成 `Unchanged`。
  - `JieqiTakeoverSession` 记录 `VisualBaseline`（connect / commit / continuity-adopt / manual-sync / correct），`MainWindow.ExternalJieqi` 将其写入 `jieqi-visual-<windowId>.json`，重定位时读取历史基线并与新帧 batch 比较；`RebuildRoot` 与 `EndJieqiGameAsync` 清理视觉基线。
  - 人工确认：`Unresolved` 冻结待确认帧的视觉基线，`ApplyManualIdentitiesAsync` 将其 `PositionFen` 绑定到补全后的 `historyGame` 局面，再与新捕获帧 batch 比较，保证“同画面未变化”有历史依据而非自证。
- 验证测试（`PaddiChess.Tests/JieqiTargetedDefectTests.cs`）：
  `AMissingVisualBaselineIsUnprovableNotUnchanged`、`TheSameObservationCannotProveItselfUnchanged`、`ARealHistoricalBaselineEntersTheSimulationFallbackAndProvesAUniqueSuccessor`、`AnIdenticalFreshCaptureAgainstARealBaselineIsUnchanged`、`ATamperedVisualBaselineIsRejected`、`AVisualBaselineRoundTripsThroughJsonAndStillValidates`、`ManualConfirmationComparesTheFreshCaptureWithThePendingFramesBaseline`（真实会话调用链）。
- 既有连续性/恢复测试保持通过：`JieqiContinuityTests`、`JieqiRecoverySyncTests`、`JieqiFieldContinuityRegressionTests`、`JieqiFieldReplayTests`、`JieqiManualCatchUpTests`。

### 2. NoiseIgnored 豁免条件过宽（P0）

- 根因：`SimulateRoute` 只按“像素未变化”就忽略占位冲突，未与走子前状态核验，且只保留第一手前的 `preMove`。
- 修复（`JieqiLineSimulator.SimulateRoute`）：
  - 每一步都保存独立的 `preBoards[step]`（第二手使用第一手完成后的棋盘）并记录每格 `lastStep`；
  - `JieqiModelNoise` 增加 `Step` 与 `PreState` 诊断字段；
  - 允许记为噪声的条件收紧为：
    1. 路径触碰过的格：像素未变化且观察与“该格最后触碰步之前”的权威状态等价（`EquivalentIdentity`：相同或同色暗子等价）；或同占位仅身份不同（规则固定）；
    2. 路径从未触碰的静态格（像素未变化）：模型误读记为噪声，不构成移动；
    3. 像素发生变化且占位/身份不符 → `OccupancyConflicts`，整条路径拒绝。
  - 未降低 `ChangedCellDistance`、未放宽棋子身份池/16 子限制/棋盘合法性。
- 测试：`AStalePreMoveReadOnAnUnchangedPixelIsNoise`、`ADifferentNewPieceOnAnUnchangedPixelIsAConflict`、`AnOccupancyConflictOnAChangedPixelIsAConflict`、`AChangedPixelOccupancyConflictIsNeverNoise`、`AnUntouchedChangedCellWithADifferentPieceIsAConflict`、`ARuleFixedIdentityMisreadIsNoise`、`ATwoPlyRouteUsesTheFirstPlysResultAsTheSecondPlyPreMove`；162735、163246 回归仍通过。

### 3. ProvenByCommit 基准局面证明（P0）

- 根因：人工确认路径曾把 `ticket.BeforeFen` 作为 `baseFen` 传入，比较恒真；且用完整 token 与四字符票据着法做 `Contains`，暗子翻开 token（`a3a4P`）会误判失败。
- 修复（`JieqiTakeoverSession`）：
  - `ProvenByCommit` 增加 TicketId 非空、Move 长度、每步路径格式、BeforeFen/baseFen 非空校验，保留状态（Prepared/终态拒绝）、GameGeneration、首手 from/to 相等、位置键（忽略计数）相等；
  - 人工确认路径在应用模拟着法前从历史重放捕获 `proofBaseFen`，若冻结 `SourceGame` 存在则核验冻结局面与历史重放一致（`JieqiVisualBaseline.MatchesPosition`）并以其 `CurrentFen()` 作为证明基准，绝不再使用 `ticket.BeforeFen` 自证；
  - 票据确认只由 `ProvenByCommit` 决定；失败时保留/转为 `Uncertain`，不确认为成功。
- 测试：`AProvenTicketPassesAndEveryBrokenLinkFails`、`AFailedManualConfirmationLeavesTheTicketUnconfirmed`（失败不确认票据、正确身份以冻结基准证明并确认），既有 `JieqiTicketCommitProofTests` 10 项、`JieqiInputTicketTests`、`JieqiTicketCrashRecoveryTests` 保持通过。

### 4. UI 操作反馈未渲染（P1）

- 修复（`PaddiChess/Views/JieqiTakeoverView.axaml.cs`）：
  - `RenderStatusLine` 真正读取 `_operationFeedback`，优先级：当前操作反馈 > 暂停原因/动作 > 未连接提示/普通状态；
  - 同一 `MoveStepId` 刷新 `ShowCandidates` 保留反馈与已选；新步骤清除反馈；
  - `Raise` 非重建命令清除旧反馈；`UnbindJieqiSession` 清除反馈；
  - 新根二次确认第一次点击写入警告并立即渲染。
- 测试：`OperationFeedbackIsRenderedAndSurvivesSameStepRefresh`、`RebuildRootFirstClickShowsTheWarning`，既有 `JieqiPauseNoticeTests`、`JieqiManualConfirmationTests`、`JieqiDiagnosticCoordinateTests`、`JieqiDisplayAndCandidateTests` 通过。

### 5. Clone / ReplayOf 部分重放（P1）

- 修复：
  - `JieqiLineSimulator.Clone/TryClone`：拒绝重做尾；从 `source.StartFen`（保留中局重建根）完整重放 `UciMoveList`；任一步失败返回失败/抛出 `CloneException`，不返回部分棋局；重放后逐项核验根、历史长度/内容、棋盘、行棋方、身份池、吃子账本、`CurrentFen`（含计数）；
  - `JieqiBoardTracker.ReplayOf` 与 `JieqiContinuity.Clone` 改为委托 `JieqiLineSimulator.Clone`，消除不一致实现；
  - `Simulate`、`CheckContinuity`、`Commit`、`TrySimulateManual` 对 Clone 失败安全处理（返回冲突/暂停，不修改调用方棋局）。
- 测试：`ClonePreservesFullHistoryAndARebuiltMidgameRoot`、`CloneFailsFastWhenAReplayTokenIsInvalidAndLeavesTheSourceUntouched`、`CloneRefusesAGameWithARedoTail`、`ReplayOfUsesTheSameFailFastClone`、`CloneFailsWhenTheSourcePoolDoesNotMatchTheReplayedHistory`、`CloneFailsWhenTheSourceCaptureLedgerDoesNotMatchTheReplayedHistory`。

### 本轮测试与构建结果

- 新增定向测试：`PaddiChess.Tests/JieqiTargetedDefectTests.cs` 24 项（含 162735/163246 回归仍在 `JieqiSimulationArchitectureTests` 9 项内）。
- 非连续揭棋套件：382 通过 / 3 跳过（平台条件跳过，既有）/ 0 失败。
- `JieqiTurnBudgetTests`：16 / 16。
- 连续接管套件：24 / 28，与 `7d28fd2` 基线一致，4 项历史失败未改断言：
  `AnUnreadableRevealIsNeverGuessedAndACorrectionContinuesTheLine`、`ABoardThatNeverSettlesBeforeTheSendIsReportedAndStoppedNotWaitedOn`、`SixPliesContinueWithoutInterventionThroughEveryKindOfMove`、`AnUnreliableArrivalGlyphIsNeverGuessedEvenWithARuleExplainedSource`。
- 本地 `dotnet build PaddiChess.slnx -c Release`：成功，0 错误，2 条既有测试分析器警告。
- GitHub Actions Windows x64 构建：Run `49737569244`（`build-windows-artifact.yml`，`build_type=full`，分支 `research/jieqi-auto-takeover-reliability`，提交 `6e0d810`）。

