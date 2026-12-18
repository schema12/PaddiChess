# 揭棋接管可靠性 Phase 4 实施报告

分支：`research/jieqi-auto-takeover-reliability`
实施前 HEAD：`1343b449b24cf6ea4c3b9773e7649dea8c722994`（本轮未从 main 合并，未修改普通象棋模式）
实施日期：2026-12-18

> **持久化分支约束（用户 2026-12-18 明确要求）**：
> 后续如果没有特别指明其它分支，就都在 `research/jieqi-auto-takeover-reliability`
> 分支上改动；不要自行切换分支，也不要改动其它分支的内容。
> 适用范围：仅当 agent 本身正在本分支工作时生效；其它 agent 若不处在本分支则无需遵守。
> 该约束已写入仓库根目录 `AGENTS.md`。

---

## 1. 提交前后 HEAD 与新增提交

- 实施前 HEAD：`1343b449b24cf6ea4c3b9773e7649dea8c722994`
- 本轮新增提交：`61bdaac90f3a0a04602bd57059a6668e316c000c`（`feat(jieqi): decouple board facts from engine urn, add pause/resume and current-board resync`）
- 远端：`origin/research/jieqi-auto-takeover-reliability` 已推送至 `61bdaac`（`1343b44..61bdaac`），未合并 main。
- 本报告的文件已包含在 `61bdaac` 提交中。

工作树包含上一阶段「仅揭棋化」的全部未提交改动（约 500 个文件，主要为删除无关象棋/模型/引擎代码），
本轮在这些改动之上继续实施，并在同一研究分支一次性提交。

## 2. 修改文件与解决的问题

### 引擎搜索根（新增模块）
- `PaddiChess/Engine/EngineSearchSnapshot.cs`（新增）：独立的引擎搜索快照。
- `PaddiChess.Tests/EngineSearchSnapshotTests.cs`（新增，4 项测试）。

### 棋盘事实 / Engine Urn 解耦
- `PaddiChess/Core/JieqiGame.cs`：`LoadFen` 对 urn 不足不再抛异常，改为按暗子角色补齐并写 `UrnDiagnostic`；
  `TryMove` 接受 urn 槽位为 0 的真实揭示/吃子身份（保留颜色/合法性/物理上限校验）；
  `AllLegalMoves` 在 urn 为空时以 `DarkRole` 兜底；新增 `ValidateBoardStructure()`（纯棋盘结构硬门禁）；
  `ValidateIdentityBookkeeping()` 降级为诊断；新增补充吃子记录 API（含未知吃子数量的正确保存）。
- `PaddiChess/External/JieqiRevealIdentity.cs`：`FromGlyph` / `FusedCandidate` / `Usable` 不再以 urn 槽位为 0 否决真实字形。
- `PaddiChess/External/JieqiBoardTracker.cs`：`MatchLockedRoute` / `IsSelectedSubmission` 中 urn 空槽只作诊断，不再否决真实移动/选子。
- `PaddiChess/External/JieqiLineSimulator.cs`：`SimulateRoute` 匹配模式接受 urn 空槽的彩色揭示（规划模式仍走 stand-in 并交由屏幕确认）；
  连续性检查以棋盘结构为硬门禁，urn 不一致只写入原因文本。
- `PaddiChess/External/JieqiContinuity.cs`：`RevealFor` 接受 urn 空槽的彩色揭示。
- `PaddiChess.Tests/BoardFactVersusEngineUrnTests.cs`（新增，5 项）、`JieqiGameTests.cs`、`JieqiRevealIdentityTests.cs`、
  `JieqiSoftEvidenceFusionTests.cs`、`JieqiTwoPlyReplyEvidenceTests.cs`：更新为新的「棋盘事实优先」语义。

### Urn 分项诊断
- `PaddiChess/Core/JieqiUrnDiagnostics.cs`（新增）：`JieqiUrnAudit`（初始、棋盘揭示扣减、已知吃子、未知保留、原始剩余、最终、截断数、异常来源）。
- `PaddiChess/Core/JieqiCaptureReconciliation.cs`：新增 `ComputePoolAudited`。
- `PaddiChess/Core/JieqiPoolReconciliation.cs`：`Choose` 把 urn 明细附加到原因文本；超扣截断仍存在但不再静默。

### 任意时机暂停 / 恢复 + 票据安全
- `PaddiChess/Sessions/JieqiTakeoverSession.cs`：
  - `RequestUserPause()` / `Resume()` / `UserPaused` / `TicketStatus` / `HasUncertainTicket` / `PauseGeneration`；
  - `IsCurrent(generation)` 在截图、读盘、Observe、引擎搜索、核验、preflight、识别、发送各异步阶段之后检查，代次失效即丢弃结果；
  - 用户暂停时冻结回合钟（`JieqiTurnBudget.Pause/ResumePaused`，新增 `_pausedRemaining`），
    `SetPhase` 在用户暂停时不结束该预算（暂停不消耗棋钟）；
  - 发送途中暂停：票据 `ProtectPausedTicket()` 转为 `Uncertain` 并记录原因，`OperationCanceledException when (_userPaused)` 也走该路径，永不重发；
  - `Uncertain` 票据在决策前强制暂停等人工核对；`TryConfirmUncertainTicketFromBoard` / `RetireUncertainTicketAfterUserConfirmation` 提供确认/退役路径。
- `PaddiChess/Sessions/JieqiTurnBudget.cs`：暂停/恢复冻结剩余时间。
- `PaddiChess.Tests/JieqiReliabilityPhase4Tests.cs`（新增，9 项生产路径测试）：覆盖引擎搜索中暂停、观察中暂停、发送中暂停、棋钟冻结、捕获增补、快速重同步、票据保护与 UI 按钮。

### 捕获资料分批增补（仅引擎知识）
- `JieqiTakeoverSession.ApplyCaptureKnowledge` / `ClearCaptureKnowledge` / `EngineUrn`：
  更新引擎 urn，不触碰棋盘、棋谱、行棋方、基线、运行态、相位、票据；
  重复同一总数不重复计数；未知吃子保留不推断、不扣减。修复了 `Delta` 丢弃未知计数与 `JieqiGame` 未保存未知补充计数的缺陷。
- `PaddiChess/Views/MainWindow.ExternalJieqi.cs`：暂停校正草稿中的吃子 chips 在恢复/应用时通过 `ApplyCaptureKnowledge` 下发；
  应用校正时 `RetireUncertainTicketAfterUserConfirmation()` 退役旧票据。

### 中断快速重新同步（当前局面新根）
- `JieqiTakeoverSession.ResyncFromCurrentBoardAsync`：重新截图/读盘、应用人工修正、结构检查、原子采用为新根，
  `RootKind="Rebuilt"` / `HistoryGap=true`，原棋谱只在日志中保留（不伪造中间着法），票据按可达性转为 `Uncertain`/`Rejected`。
- `ApplyManualIdentitiesAsync` 在连续性不可证明时改走 `AdoptManualIdentityCurrentBoardRootAsync`，不再无限停在 `PausedAmbiguity`/`PausedVerification`。
- `MainWindow.ExternalJieqi.cs` 的 `ResumeJieqiTakeoverAsync` 选择安全路径：直接恢复 / 连续性可证恢复 / 当前局面快速重同步 / 不确定票据人工确认。

### UI 任一时机暂停/恢复
- `JieqiTakeoverView.axaml(.cs)`：新增 `ResumeButton`、`ResumeInCalibrationButton`、`JieqiViewCommand.ResumeTakeover`；
  `PauseAndCalibrate` 与 `ResumeTakeover` 命令绕过 `RunJieqiCommand` 互斥；
  `RefreshCalibrationState` 中暂停/恢复按钮只受「是否绑定会话 + 会话状态」约束，不受 busy 标志置灰；
  `CalibrationCaptures()` 暴露草稿吃子 chips。
- `JieqiTakeoverViewModel.IsRunning` 新增；`Project()` 输出 `CanStart/CanStop/CanCorrectTurn`。

## 3. 棋盘事实与 Engine Urn 如何隔离

- 权威棋盘、棋谱、行棋方与票据由 `JieqiGame` 管理；urn 仅作为传给 AB-JChess 的概率知识。
- 硬门禁只有 `ValidateBoardStructure()`（王数量、棋子编码、暗子起始格、实体数量上限）。
- `ValidateIdentityBookkeeping()` / `UrnDiagnostic` / `JieqiUrnAudit` 一律只写诊断日志，不再阻断棋盘提交、人工确认或接管。
- 物理上限在 `TryMove` 中按棋盘事实校验（例如翻出第三枚红相会被拒绝），与 urn 槽位无关。

## 4. urn=0 时的真实揭示 / 人工确认

- `TryMove`、`JieqiRevealIdentity`、`JieqiLineSimulator`、`JieqiBoardTracker`、`JieqiContinuity` 均不再以 urn 槽位为 0 否决真实身份；
  仅当身份颜色/类别合法、证据门通过时接受，并写 `UrnDiagnostic` / `engine-urn-diagnostic` 日志表明引擎知识不完整。
- 人工确认路径把「身份池无此棋子」失败改为诊断日志；物理结构检查仍保留。

## 5. 捕获资料如何分批增补并更新引擎搜索状态

- 暂停校正界面可修改吃子 chips，点「恢复接管（不采用草稿）」时把 chips 传给 `ApplyCaptureKnowledge`，不重建 `JieqiGame`、不清棋谱/基线/运行态/票据、不强制暂停。
- `ApplyCaptureKnowledge` 把玩家完整吃子记录作为 ENGINE 知识保存，重建 `EngineUrn()` 并使 `_prepared` 失效；
  下一次搜索通过 `EngineSearchSnapshot.FromGame(game, EngineUrn())` 获得更新后的 urn。
- 未知暗子吃子只保留数量，不推断身份、不扣减 urn；重复相同总数不重复计数。

## 6. 原始历史重放 vs 当前局面新搜索根

- `EngineSearchSnapshot.Build()` 先在私有副本上重放 `StartFen + MoveTokens`，用 `JieqiVisualKey`（棋盘+行棋方+urn）比对当前 FEN；
  一致则 `RecordedHistory`（原 FEN + 原着法表）；不一致则 `CurrentBoard`（当前 FEN + 空历史），并记录 `Note`。
- 根切换不改动权威 `JieqiGame`，不删除已确认棋谱，不伪造中间着法；urn 不完整仅标记 `UrnIncomplete`，仍可搜索。
- `JieqiEngineClient.SearchAsync` 使用 `position fen <StartFen> moves <MoveTokens>`，当前局面根时 `MoveTokens` 为空，避免双重扣减。

## 7. 任意时机暂停的真实实现

- `RequestUserPause()` 同步设置 `_userPaused`、递增代次、取消 `_loopCts`、冻结棋钟、清空 `_prepared`，并立即切到 `PausedVerification`；
  `RunAsync` 与 `StepAsync` 在入口与各异步阶段后检查 `_userPaused`/代次，旧结果一律丢弃（`engine-search-discarded`、`send-cancelled-paused`）。
- 输入发送中暂停：`ProtectPausedTicket()` 把票据置为 `Uncertain`（含取消异常路径），永不重发；已确认的票据保持 `Confirmed`。
- 用户暂停后后台/自动恢复循环不得重新进入（`RunAsync` 直接返回）；恢复仅能由显式 `Resume()` 触发。

## 8. 当前局面快速重同步完整流程

1. 重新捕获当前网页帧并完整读盘（可复用刚捕获的帧，节省棋钟）。
2. 应用玩家在校正面板确认的格子修正（若有）。
3. 由当前棋盘 + 当前吃子记录重建 urn（不足则按暗子角色补齐用于引擎），`ValidateBoardStructure` 为硬门禁。
4. 原子替换为新根：`StartFen = CurrentFen`、`MoveTokens = ""`、`RootKind="Rebuilt"`、`HistoryGap=true`；
   原棋谱与原因写入 `current-board-resync` 日志。
5. 票据保护：可能已到网页 → `Uncertain`；未发送 → `Rejected`；均为持久状态并附证据。
6. 若不确定票据可被当前棋盘唯一证明（票据着法出现在合法路径首位）则确认；否则保持不确定并要求人工核对。
7. 直接恢复接管，不要求补齐中间着法，不重复等待稳定性；引擎搜索使用当前局面根。

## 9. 测试状态与剩余问题

- 全量：`dotnet test PaddiChess.Tests/PaddiChess.Tests.csproj -p:RuntimeIdentifier=win-x64 --no-restore`
  → **484 通过 / 4 失败 / 0 跳过（共 488）**。
- 新增 Phase 4 生产路径测试 9 项全部通过；BoardFact/EngineSearchSnapshot/UI/票据/回合预算等相关测试全部通过。
- 4 项失败为 `JieqiContinuousTakeoverTests` 的历史夹具问题：
  `AnUnreadableRevealIsNeverGuessedAndACorrectionContinuesTheLine`、`ABoardThatNeverSettlesBeforeTheSendIsReportedAndStoppedNotWaitedOn`、
  `SixPliesContinueWithoutInterventionThroughEveryKindOfMove`、`AnUnreliableArrivalGlyphIsNeverGuessedEvenWithARuleExplainedSource`。
  已在**实施前 HEAD 的干净 worktree** 上以相同代码状态运行确认：同样的 4 项在基线也失败（基线 24/28）。
  它们与本次改动无关，未通过改断言或放宽门槛制造通过。
  - 具体原因/位置见 `docs/research/input-ticket-and-replay-report.md` 与 `docs/research/reveal-identity-gate-report.md`：
    夹具 `TargetReader`/`OnMove` 在连续走子或多会话场景中不演化棋盘；`AnUnreliableArrivalGlyph` 的低置信字形与模型融合后仍达到 80% 阈值（既有策略，本任务明确不调整阈值）。
  - 影响：仅限测试夹具的连续走子场景，不影响生产路径；真实接管由生产路径测试与手工步骤验证。
- 环境说明：`JieqiFixtureRecognitionTests` 等需要 Web16 ONNX 的测试，其 bin 目录需放置
  `F:\work-ai\zcode\_web16-runtime\jieqi_web16_stage2.onnx`（SHA256 `618277a3feaf9cbf8869878774c589374bc1b3047f818ca35e013bd8904e148a`），
  复制后相关测试全部通过。

## 10. Windows x64 Release 构建

- 命令：`dotnet build PaddiChess/PaddiChess.csproj -c Release -r win-x64 --no-restore -warnaserror`
- 结果：**已成功生成，0 警告，0 错误**（用时 7.62s）。
- 产物：`PaddiChess/bin/Release/net10.0/win-x64/Paddi象棋.dll`；
  Web16 ONNX 已在 `Assets/Recognition/web16/` 输出目录（112,897,910 字节，SHA256 校验通过）。
- CI：未在此环境触发远程 CI；构建与测试均为本地验证。

## 11. 手工测试关键步骤

1. 连接目标网页棋盘，完成校对后点「开始接管」，确认引擎搜索日志中的 `engine-search-root` 记录所用根类型。
2. 在观察、思考、落子待确认任一阶段点「暂停并校正」：界面立即进入校正布局，棋钟冻结，无自动落子。
3. 在校正面板修改吃子 chips，点「恢复接管（不采用草稿）」：观察日志 `capture-knowledge`；棋盘与棋谱未变。
4. 恢复后若网页已被人走了多步：点「重新定位」/恢复流程触发 `current-board-resync` 日志；
   确认棋谱从新根重新开始但旧棋谱在日志中保留，票据被保护为 `Uncertain`/`Rejected`。
5. 若上一手输入不确定：恢复后不应自动重发；核对网页局面后点「暂停并校正」→「应用校正并继续」退役旧票据。

---

## 结论

- **任意阶段都可以点击暂停**：暂停按钮在观察、思考、落子待确认、校正中均保持可点击（不被 busy 置灰），
  点击后立即冻结棋钟、取消可取消的后台任务、阻止新的自动落子；暂停期间可检查/修正棋盘与吃子信息；
  恢复按钮仅在暂停/需核对状态可用且始终可点击，恢复只由玩家显式触发。已由 Phase 4 生产路径测试与 UI 测试验证。
- **网页在多步移动后能从当前局面重新同步**：当连续性无法证明时，程序通过当前局面快速重同步建立新根
  （`RootKind="Rebuilt"`、历史缺口明确记录、票据保护、不伪造中间着法），然后继续接管，
  不会卡在「重新定位—等待稳定—连续性失败—再重新定位」的循环。已由 Phase 4 快速重同步测试验证。
- 未处理的边界情况只有上述 4 项历史测试夹具问题（具体位置/触发条件/影响见第 9 节），均为测试夹具行为，不影响生产路径。
