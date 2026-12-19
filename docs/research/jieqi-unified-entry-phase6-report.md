# 揭棋接管 Phase 6 实施报告：统一启动与恢复入口、精简操作按钮、暂停恢复闭环

分支：`research/jieqi-auto-takeover-reliability`
实施前基线：`d64c2e5`
实施日期：2026-12-19
本轮未合并 main，未修改普通象棋模式、识别模型、训练数据与置信度阈值。

## 1. HEAD / 基线 / 提交 / 工作区

- 实施前 HEAD：`d64c2e5`
- 本轮提交：`6e5c543`（提交后工作区干净）
- 工作区：仅改动本分支；`AGENTS.md` 分支约束继续生效。

## 2. 最终按钮集合（实际 XAML 与绑定）

主操作行（`PaddiChess/Views/JieqiTakeoverView.axaml`）：
- `开始接管`（`StartButton`）→ `JieqiViewCommand.Start` → `StartOrResumeJieqiAsync`
- `暂停并校正`（`PauseButton`）→ `PauseAndCalibrate`
- `结束`（`StopButton`，原“停止”改名）→ `Stop` → `EndJieqiGameAsync`
- `连接并同步`（`ConnectButton`，去掉“①”前缀）→ `Connect`
- `新局`（`NewGameButton`）→ `NewGame`
- 高级 `重新定位`（`RelocateButton`）→ `Relocate` → `RelocateJieqiGeometryAsync`

已删除的独立按钮/命令：
- `恢复接管`（`ResumeButton` / `JieqiViewCommand.ResumeTakeover` / `ResumeJieqiTakeoverAsync`）
- `重新识别`（`RetryRecognitionButton` / `JieqiViewCommand.RetryRecognition` / `RetryJieqiRecognitionAsync`）
- `以当前画面重建新根`（`RebuildRootButton` / `JieqiViewCommand.RebuildRoot` / `RebuildJieqiRootAsync`）
- `JieqiTakeoverView.axaml.cs` 的 `Raise()` 不再有 `_rebuildArmed` 分支。

校正页动作栏复用统一入口：
- `开始接管（不采用草稿）`（`ResumeInCalibrationButton`）绑定 `Start_Click` → `JieqiViewCommand.Start`
- `应用校正并开始接管`（`ApplyCalibrationButton`）→ `ApplyCalibration`
- `放弃修改`（`DiscardCalibrationButton`）→ `CancelCalibration`

## 3. 开始接管 = 统一启动 + 恢复（唯一入口）

`MainWindow.ExternalJieqi.cs` 中 `StartOrResumeJieqiAsync()` 是唯一入口：
- 已有会话：进入 `ResumeBoundJieqiAsync(session)`：
  1. 关闭草稿（草稿中补充的吃子只作为引擎知识 `ApplyCaptureKnowledge`，不改棋盘/历史/票据）；
  2. 若 `_jieqiRunning` 为陈旧 true，先 `StopJieqiAsync()` 取消并等待旧循环（不再静默 return）；
  3. `session.Resume()` 清除用户暂停（`Phase==Connected` 且未用户暂停时直接进入启动，避免无谓重读）；
  4. 新截图 + Web16 完整识别 + `CheckResumeContinuityAsync`（与历史视觉基线/逻辑基线比较）；
  5. 若有活动票据（`HasActiveInputTicket`），先用当前画面 `TryConfirmActiveTicketFromBoard` 验证；
  6. 可证明连续且无未决票据 → `AdoptResumeContinuity` 保留旧根，持久化并启动；
  7. 不能证明连续或票据仍未确认 → `ResyncFromCurrentBoardAsync` 以当前真实棋盘建立新根（历史缺口、旧票据退役、不伪造中间着法），持久化新 baseline/session；
  8. 新根建立后，若 `AwaitingSideConfirmation`，本次点击即确认页面显示的「轮到」；
  9. `StartJieqiAsync()` 启动循环。
- 无会话：走 `ConnectJieqiExternalAsync(target, autoStart: true)`，与「连接并同步」共用同一底层同步流程（重连、截图、定位、定向、识别、连续性、新根、建立会话），建立后按 `autoStart` 启动；若行棋方未证明则不自动启动，提示确认「轮到」。

`StartJieqiAsync()` 修复：
- 陈旧 `_jieqiRunning` 不再 `if (_jieqiRunning) return;` 静默失败，而是先 `StopJieqiAsync()`；
- 若 `AwaitingSideConfirmation`，不会自动启动，转为暂停并提示确认「轮到」；
- 启动前清除残留用户暂停。

## 4. 暂停后任意原因均可点击（无 Phase 白名单）

- `JieqiTakeoverSession.Project()`：`CanStart: _tracker is not null && Phase is not (Idle or Finished)`。
- `JieqiTakeoverView.RefreshCalibrationState()`：`canStart = _model.IsConnected && !_model.IsRunning`，不按 Phase 枚举判断。
- 验证覆盖：`Connected`、`PausedAmbiguity`、`PausedVerification` 全部 `StartButton.IsEnabled == true`；运行中（Observing/Thinking/InputPending）`StartButton` 禁用；`Finished` 视为已结束，`StartButton` 禁用、`ConnectButton` 可用。
- 会话层测试 `B_CanStartIsARunningStateDecisionNotAPhaseWhitelist` 验证 `Project().CanStart` 在 `PausedVerification` 仍为 true。

## 5. 连接并同步（保留，不自动启动）

- `ConnectJieqiExternalAsync` 增加 `autoStart=false` 参数；`Connect` 命令始终传默认 `false`，只在 `StartOrResumeJieqiAsync` 传 `true`。
- 首次连接/无活动会话/结束后使用。
- 中局连接：不假设新局、不重放标准 FEN；读取当前棋盘为初始根（历史缺口允许），旧 baseline 参与连续性判定，连续性不成立时直接以当前棋盘建新根（`rebuildFromCurrentBoard`、`RetireJieqiTicketForRebuild`、`rootGenerationOverride` 递增）。
- 标准开局 `freshGame` 分支仍走 `JieqiGame.InitialFen` 快路径。
- 默认接管方改为截图下方一方：`JieqiOrientationPolicy.DefaultControllerRed(redAtTop) => !redAtTop`；未触碰选择器时用该默认值；行棋方在无棋谱证明时由 `AwaitingSideConfirmation` 要求用户确认。

## 6. 重新定位仅修几何

- `RelocateJieqiGeometryAsync()`：
  - 先取消陈旧循环，关闭草稿；
  - 按稳定身份（HWND+PID）重枚举目标窗口并刷新矩形；
  - 重新 `BoardLocator.Locate` + `ReadSettledJieqiFrameAsync`；
  - 调 `session.RelocateGeometry(settled.Geometry, refreshed)`。
- `JieqiTakeoverSession.RelocateGeometry` 只更新 `_calibration`、`_reader`、`_target` 并 `ResetObservation` 清帧缓存，**不**重建 `_game`、不清棋谱、不改行棋方、不重置吃子、不退役票据、不新建根；方向保留已确认的 `RedAtTop`（`geometry with { RedAtTop = _calibration.RedAtTop }`）。
- 测试 `F_RelocateGeometryUpdatesOnlyTheGridAndPreservesGameHistorySideCapturesAndTickets` 与 `F_RelocateGeometryKeepsTheConfirmedOrientationUnlessNoOrientationWasSet` 验证。

## 7. 重新识别内部化

- 主界面不再有独立按钮；`RetryRecognitionAsync` 仅保留为会话内部/校正页可用的新鲜识别步骤（丢弃 `_readFrame/_readObservation/_readResult/_unresolved` 缓存，重新截图识别），注释已更新，不进入主命令枚举。
- 统一恢复流程通过 `CheckResumeContinuityAsync` 每次新截图 + 新读取，不冻结旧 `open.Read`。

## 8. 以当前画面重建新根内部化

- 删除独立按钮与命令；统一恢复在连续性不成立时自动走 `ResyncFromCurrentBoardAsync`（`AdoptNewRoot` 原子事务）。
- `ConnectJieqiExternalAsync` 中 `forceRebuildRoot` 参数移除，连续性不成立直接采用当前画面新根（历史缺口、旧票据退役、`root-generation` 递增）。
- 不再出现 `ManualResyncRequired` 暂停循环。

## 9. 接管方与行棋方统一配置

- 页面头部「接管」「轮到」与校正页编辑器共用一套配置：
  - 绑定会话时 `Render()` 调 `ShowSelection(state.ControllerRed, state.RedToMove)`（不触发命令）；
  - 打开草稿时 `BeginCalibration` 让草稿棋盘按接管方在下方翻转（`draftFlipped = !controllerRed`），并同步头部「轮到」；
  - 草稿打开时修改头部「接管」会同步 `Editor.SetFlipped`，修改「轮到」同步 `Editor.SetRedToMove`；
  - `SetControllerSide` / `SetTurn` 在 `_userPaused` 或暂停阶段保持暂停并更新状态文本（`SetActiveOrPausedStatus`），不再被用户暂停门吞掉、也不假装进入 Observing；Connected 空闲态保持 Connected，使「开始接管」仍是唯一启动入口。
- `SetTurn` 不重放旧棋谱：同侧视为确认（置 `SideToMoveProven`、`AwaitingSideConfirmation=false`，不改局面）；异侧从 `CurrentFen()` 取当前棋盘/身份池只改行棋方，`LoadFen` 后经 `AdoptNewRoot` 建立新根（空历史，旧棋谱归档为历史段）。
- 默认接管方为截图下方一方（`DefaultControllerRed`），不再固定红方。

## 10. 行棋方未证明时要求确认

- `JieqiTakeoverSession.SideToMoveProven` / `AwaitingSideConfirmation`：
  - 标准开局、接续棋谱、adoptGame、显式 `sideToMoveProven`、用户触碰「轮到」或草稿校正后为已证明；
  - 普通中局当前棋盘根（`ConnectAsync` 未带证明）为未证明，进入 `AwaitingSideConfirmation`；
  - `StartJieqiAsync` 遇未证明不会自动启动，调用 `RequireSideConfirmation` 暂停并提示确认；
  - 用户点「开始接管」即 `ConfirmSideToMove()` 确认当前显示的「轮到」（`ResumeBoundJieqiAsync` 在连续恢复/新根建立后执行确认）；改「轮到」经 `SetTurn` 确认。
- `Project()` 暴露 `SideToMoveProven`，`JieqiTakeoverViewModel` 提供 `SideToMoveProven`。

## 11. 人工身份确认持久化（Phase 5 延续）

- `TrySimulateManual` Stage A 仍以 `ManualIdentities` 持久化身份事实并重建 `_revealEvidence`（`ApprovalSource=Manual`），Stage B 仅处理棋路；本轮未破坏。
- `ApplyJieqiCandidatesAsync` 成功同步后仍 `StartJieqiAsync()` 恢复；错误文案不再引用已删除按钮。
- 相关测试：`JieqiStateOwnershipTests`（Scenario A/B/C/D/E）与 `JieqiManualConfirmationTests` 全部通过。

## 12. Urn / 棋盘解耦延续

- `ValidateBoardStructure` 按方计数（Ax3/Bx3 修复保留）；urn 只作引擎知识诊断（`engine-urn-diagnostic`），不否决真实/人工翻开、不阻塞连续性或新根。
- `ResyncFromCurrentBoardAsync` 仍用 `CoverDarksWithUrn` 补齐引擎搜索池，结构检查是唯一硬门。

## 13. 旧票据不阻塞恢复、不伪造结果

- `JieqiInputTicket.RootGeneration` / `RetiredSupersededByRootReset` / `IsActiveForCurrentRoot` 保留。
- `AdoptNewRoot` 退役旧活动票据且保留 `Status`（Uncertain 仍为 Uncertain）。
- `ConnectAsync` 只恢复 `IsActiveForCurrentRoot(RootGeneration)` 的票据，其余记 `ticket-stale-root`。
- `EndGame()` 结束时先 `RetireForRootReset()` 保存审计，再清空活动票据与 `_ticketStore.Clear()`，同时写 `session-ended` 日志保留审计事件。
- `HasActiveInputTicket` / `TryConfirmActiveTicketFromBoard` 仅针对活动票据；旧票据不拦截、不确认、不重发。
- 新根可产生新决策：同一着法几何在新根上是合法的新票据（测试 `D_OldUncertainTicketIsRetiredAndNeverBlocksTheUnifiedResume` 验证 `RootGeneration==2` 且旧票据退役）。

## 14. 新根原子事务

- `AdoptNewRoot`（Phase 5 引入）继续作为唯一事务：安装新 `JieqiGame`、`RootGeneration++` / `RootId=rN`、重建视觉基线、重置 tracker/未决/待发送/marker/稳定性/观察缓存、`_pauseGeneration++` 并取消 `_loopCts`、旧票据退役、写 `root-established`、`StateChanged` 触发持久化。
- 统一恢复在 `ResyncFromCurrentBoardAsync` 后同步更新 `_jieqiLastSetup` 并保存 `jieqi-session` / `jieqi-baseline` / `jieqi-visual`（temp+move 原子写）。

## 15. 结束 vs 新局

- `结束` → `EndJieqiGameAsync`：
  - `StopJieqiAsync()` 取消并等待循环/引擎；
  - `session.EndGame()`：`_pauseGeneration++`、`Stop()`、清 `_prepared/_pending*/_route/_unresolved/_identityAnswer/_read*/_approved*/引擎吃子/补充吃子`、退役活动票据并 `Clear` 存储、重置 `_game = new JieqiGame()`、清 `_tracker/_lastFrame/_lastStable/_visualBaseline/marker/稳定性/变化跟踪/预算`，写 `session-ended`，审计事件保留；
  - `UnbindJieqiSession()`、`DisposeAsync()`；
  - 清 `jieqi-baseline` / `jieqi-visual` / `jieqi-session`，并 `RetireJieqiTicketForRebuild` 退役持久化票据；
  - 清 `_jieqiLastSetup/_jieqiOrientation/_jieqiPageSelectionTouched`；不自动新局、不自动启动。
- `新局` → `NewJieqiGameAsync`：
  - 先 `StopJieqiAsync`（陈旧标志不再拒绝）、`EndJieqiGameAsync`；
  - 固定标准初始局面：`redFirst=true`（同步页面「轮到」为红），`ConnectJieqiExternalAsync(freshGame: true, ...)`；
  - `ConnectAsync(newGame:true)` 将 `RootGeneration=1`、`RootId="r1"`、`RootKind="Original"`、推进 `_gameGeneration`、清空票据，不继承旧票据/baseline/历史；
  - 成功建立后 `StartJieqiAsync()` 自动进入观察（已证明行棋方，无额外确认）。

## 16. 暂停立即生效、陈旧回调不覆盖

- `RequestUserPause` 保留同步取消循环、冻结回合时钟、`_prepared=null`；本轮新增：若暂停时 `_pendingBaseMove` 非空，调用 `ProtectPausedTicket()` 并清 `_pendingBaseMove/_pendingFrame/_pendingSentAt`，避免恢复后立即超时形成暂停循环。
- `SetPhase` 用户暂停门保留（暂停中不允许后台切到 Observing/Thinking/InputPending/Connected）。
- `_pauseGeneration` / `IsCurrent` 保留；新增 `GenerationToken` / `IsCurrentGeneration` 供统一恢复使用。
- `StartJieqiAsync` / `ResumeBoundJieqiAsync` / `RelocateJieqiGeometryAsync` / `NewJieqiGameAsync` 都会先取消并等待陈旧 `_jieqiRunning`。

## 17. 30 秒预算保留

- `RevealIdentityGrace=5s`、`UnsettledPictureGrace=JieqiFrameStability.UnsettledLimit`、`UnexplainedChangeGrace=30s`、`PendingInputLimit=20s`、`SendStabilityLimit=8s`、`JieqiContinuity.MaximumPlies=4 / MaximumNodes=4096` 均未改动；统一恢复只做一次截图+识别+一次连续性检查（有界），不引入无界等待/搜索。

## 18. 验收测试与全量结果

新增 `PaddiChess.Tests/JieqiUnifiedEntryPhase6Tests.cs`（13 项，全部通过）：
- A：按钮精简与各暂停态可点、校正动作栏复用 Start
- B：`CanStart` 按运行态而非 Phase 白名单
- C：暂停后画面未变保留旧根；多步变化走当前棋盘新根（历史缺口）
- D：旧 Uncertain 票据退役、不阻塞、不重发
- E：默认接管方为截图下方；行棋方未证明需确认；暂停中改判行棋方保持暂停
- F：重新定位仅更新几何，保留棋局/棋谱/行棋方/吃子/票据/根代次/方向
- G：结束清空活动状态并保留审计、退役票据；新局 `InitialFen` + 新根 + 无继承票据

更新既有测试：
- `JieqiTakeoverViewTests`：连接按钮文案改为“连接并同步”
- `JieqiReliabilityPhase4Tests`：暂停/恢复测试改为统一 Start 入口（无 `ResumeButton`）
- `JieqiPauseNoticeTests`：暂停提示指向「开始接管」，暂停态 Start 可点
- `JieqiTargetedDefectTests`：原“重建按钮首次点击警告”改为“重建按钮已移除且开始接管为统一入口”

全量测试：**508 通过 / 4 失败 / 0 跳过（共 512）**。4 项失败为实施前已存在的 `JieqiContinuousTakeoverTests` 历史夹具问题
（`AnUnreadableReveal…`、`ABoardThatNeverSettles…`、`SixPlies…`、`AnUnreliableArrivalGlyph…`），与 Phase 5 基线一致，非本轮引入。
定向回归（Phase6 + StateOwnership + ManualConfirmation + TakeoverView + PauseNotice + ReliabilityPhase4 + TargetedDefect）：68/68 通过；
扩展 UI/会话子集 76/76 通过。

## 19. Windows x64 Release 构建

`dotnet build PaddiChess/PaddiChess.csproj -c Release -r win-x64 --no-restore -warnaserror`：
**已成功生成，0 警告，0 错误**。

## 最终结论（逐条回应）

- **开始接管和恢复接管是否合并？** 是。只有 `StartButton` → `StartOrResumeJieqiAsync`；无 `ResumeButton` / `ResumeTakeover`。
- **所有暂停原因下开始接管是否始终可点？** 是。`canStart = IsConnected && !IsRunning`，不按 Phase 白名单；`CanStart` 仅在 Idle/Finished 为 false。
- **连接并同步是否保留？** 是。`ConnectButton` → `ConnectJieqiExternalAsync(autoStart:false)`，不自动启动；中局连接以当前棋盘为根，允许历史缺口。
- **重新识别是否合并？** 是。主界面无按钮；新鲜识别作为统一恢复/校正页内部步骤（`CheckResumeContinuityAsync` 每次新截图读取；`RetryRecognitionAsync` 仅内部保留）。
- **重新定位是否仅修几何？** 是。`RelocateGeometry` 只改 `_calibration/_reader/_target` 并清帧缓存，不动棋局/棋谱/行棋方/吃子/票据/根代次。
- **以当前画面重建新根按钮是否移除？** 是。按钮/命令/方法全部移除；统一恢复连续性失败自动走 `ResyncFromCurrentBoardAsync` 新根。
- **结束是否清理活动状态？** 是。`EndGame` 清空棋局/棋谱/吃子/引擎根/基线/缓存/输入队列并退役票据，保留审计日志；不自动新局/启动。
- **新局是否标准初始局面？** 是。`JieqiGame.InitialFen`、`RootGeneration=1`、`RootId="r1"`、`_gameGeneration++`、清票据、不继承旧 baseline/历史。
- **暂停后网页多步，是否直接 resync？** 是。统一恢复先做有界连续性检查；不能证明（多步/多解/无基线）直接 `ResyncFromCurrentBoardAsync` 以当前棋盘建新根，不再停在 ManualResyncRequired。
- **能保留旧历史时是否保留？** 是。连续性可证明（未变/单步/唯一多步）且无未决票据时 `AdoptResumeContinuity` 保留原根与棋谱。
- **不能证明时是否自动新根？** 是。`ResyncFromCurrentBoardAsync` → `AdoptNewRoot`（历史缺口、旧棋谱归档事件、旧票据退役）。
- **轮到我方是否立即计算？** 是。`RunAsync`/`StepAsync` 在本方回合且棋盘确认后立即搜索（30s 预算内），未改动。
- **轮到对方是否等待？** 是。`StepAsync` 在 `game.RedToMove != _controllerRed` 时返回 `WaitForFrame`，不搜索不落子。
- **旧票据是否不再阻塞？** 是。`AdoptNewRoot` 退役旧票据且保留结果；`ConnectAsync` 只恢复活动票据；`HasUncertainTicket`/`HasActiveInputTicket` 按根代次过滤；旧票据不确认不重发；新根可产生新票据。
- **旧 baseline/历史是否失效？** 是。`AdoptNewRoot` 重建视觉基线、`LogicalBaseline` 带 `RootGeneration/RootId`、旧棋谱只作历史段日志，不参与新根重放。
- **是否还会暂停循环？** 否。`RequestUserPause` 保护并清空待确认输入，避免恢复后立即超时；`ResumeBoundJieqiAsync` 对未决票据先按当前棋盘确认/退役，不再以旧票据反复暂停；连续性失败直接新根而非 ManualResyncRequired 循环。
- **人工测试结论（真实代码路径与日志，非理论）**：以生产路径驱动 `JieqiTakeoverSession` / `JieqiInputTicketMemoryStore` / `JieqiTakeoverView` / `MainWindow` 命令绑定完成上述 A–G 场景（13 项新测试 + 既有 68 项定向测试全部通过）；`JieqiTargetedDefectTests` 与 `JieqiTakeoverViewTests` 验证按钮集合与绑定；会话事件日志中可见 `resume-continuity`、`root-established`、`ticket-retired-root-reset`、`relocate-geometry`、`session-ended` 等真实记录。
