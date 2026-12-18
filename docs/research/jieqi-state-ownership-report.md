# 揭棋接管可靠性 Phase 5 实施报告：状态所有权纠正

分支：`research/jieqi-auto-takeover-reliability`
实施前基线：`b25140b`（本轮未合并 main，仅本分支）
实施日期：2026-12-18

## 1. HEAD / 基线 / 提交 / 工作区

- 实施前 HEAD：`b25140b`
- 新增提交：见下方提交记录（提交后工作区干净）
- 工作区：本轮所有改动均已提交；未触碰其它分支。

原始故障日志：`C:\Users\Jdh_Dick\AppData\Local\Paddi象棋\jieqi-history`（`jieqi-20261218-152510-…jsonl`
及 4 个诊断包）。关键证据：`i5i2` 人工确认红兵被二次否决、`g2-s1-0006` 票据跨重连拦截、
`jieqi-baseline-9570646.json` 旧基线参与连续性判断、`g3g4N` 改判行棋方重放失败。

## 2. ApprovalSource=null 的真实原因与修复

诊断包 `reveal-evidence.json` 里 `ApprovalSource: null` 的根因是两层：

1. `BuildRevealEvidence()` 在 `TrackUnresolved()` 里**首次检测到未确定格时调用一次**，
   那时玩家还没回答，当然没有 approval；此后从不重建。
2. `TrySimulateManual()` 里的 `candidate.WithPiece(...)` 只在**局部副本**上写 approval，
   从不写回 `_unresolved.Read` 或 `_revealEvidence`，所以即使玩家确认了，冻结的证据仍是 null。

修复：`Unresolved` 增加 `ManualIdentities` 字段；`TrySimulateManual` 接受身份后用
`open with { ManualIdentities = ... }` 持久化，并立即用带 Manual approval 的
`candidate` 重建 `_revealEvidence`。现在 `ApprovalSource=Manual` 会随确认落到证据与日志。

## 3. 身份确认与棋路唯一性分离

原来 `TrySimulateManual` 把整盘匹配 `MatchRecognizedPosition` 的失败一律当成“人工确认失败”。
现场 `i5i2` 有两条候选（本方着法单独 / 本方着法+对方应手），两条候选使某一格在最终棋盘上
呈现的是对方的棋子，导致 `approval.Identity != observed`，于是明明确认了红兵仍报
“仍有格缺少有效证据”。

现在分两阶段：

- **A 身份事实**：玩家确认的格子只校验有效性（棋子代码/阵营、翻牌落点非空），
  不再让自动证据门、OCR 低置信或候选不唯一反向否决。空 urn 只写诊断。
- **B 棋路/局面**：先尝试整盘匹配；若失败仅因这些人工格上的证据/plies 歧义，
  则保留身份事实，用 `BindPendingMoveForManual` 只绑定本方着法（`manual-identity-ply-deferred`），
  把“是否还有对方应手”交给随后的当前局面重新同步判定。棋盘结构、移动规则、
  棋子代码等真实失败仍然拒绝。

人工确认不会替用户确认对方未知应手，也不会跳过真实合法性检查。

## 4. 新根事务包含的状态

新增 `JieqiTakeoverSession.AdoptNewRoot()` 作为唯一的新根事务入口。一次逻辑事务内：

- 安装新权威 `JieqiGame`；
- `RootGeneration++` 与 `RootId = rN`（当前活动根标识）；
- 用采用的当前观察重建视觉 baseline；
- 重置 `tracker / _unresolved / _prepared / 待发送输入 / marker / 稳定性 / 观察缓存`；
- 递增 `_pauseGeneration` 并取消 `_loopCts`，旧代次异步任务不得再提交或输入；
- 旧棋谱只在 `root-established` 事件里归档为历史段（`原棋谱=…（历史缺口）`）；
- 旧活动票据退役（见第 5 节）；
- `StateChanged` 触发持久化：逻辑 baseline（含 RootGeneration/RootId）、视觉 baseline、
  会话 persistence 全部原子写入（temp+move），不让崩溃把新旧代次混在一起。

`ResyncFromCurrentBoardAsync`、`AdoptManualIdentityCurrentBoardRootAsync`、
`SetTurn` 全部改用这个事务，不再各自拼装状态。

## 5. 票据：执行结果与生命周期分离

`JieqiInputTicket` 新增两个字段：

- `RootGeneration`：票据所属根代次（新票据取当前 `RootGeneration`）；
- `RetiredSupersededByRootReset`：因新根建立而退役。

`Status` 仍只表示执行结果（Confirmed / Uncertain / Rejected 等），退役**不改写**结果：
Uncertain 仍是 Uncertain 供审计，但 `IsActiveForCurrentRoot()` 为 false，退出活动集合。

- `AdoptNewRoot` / `RetireJieqiTicketForRebuild` 用 `RetireForRootReset()` 退役旧票据；
- `ConnectAsync` 只恢复 `IsActiveForCurrentRoot(RootGeneration)` 的票据，其余记
  `ticket-stale-root`，不再复活为拦截；
- `HasUncertainTicket` / `TryConfirmUncertainTicketFromBoard` / StepAsync 的暂停判断
  全部按活动集合语义判定；退役票据既不拦截新根，也永不重新发送或伪造确认。

## 6. 旧 baseline / 旧棋谱退出权威

- `JieqiLogicalBaseline` 增加 `RootGeneration` / `RootId`；
- `LogicalBaseline()` 输出当前根代次；持久化原子写入；
- 替换会话通过 `InheritedRoot`（生成+id）恢复当前根，不再默认 r1 去恢复被取代的票据；
- 重建路径清空并重写 baseline/visual/session 文件；resync 的新根 baseline 由
  `StateChanged` 立即覆盖写入；
- 旧棋谱只作历史段记录，不参与新根重放；连续性恢复失败后走 resync 而非反复证明旧状态。

## 7. 改判行棋方

`SetTurn()` 不再调用 `TrySetSideToMove()`（翻转 StartFen 并重放带颜色后缀的旧 token，
`g3g4N` 由此失败并暂停）。现在从 `CurrentFen()` 取当前棋盘/身份池，只把行棋方字段改成
用户选择，用 `LoadFen` 建立**新的当前根**（空历史），经 `AdoptNewRoot` 原子提交。
棋盘棋子与身份不变，旧棋谱归档为历史段，引擎快照基于新当前 FEN（空 token），
不受旧重放失败影响。

## 8. 按钮实际路径

- 暂停：`Pause_Click → PauseAndCalibrate → PauseJieqiForCalibrationAsync`（同步置暂停+取消循环，
  立即打开校正）；
- 恢复：`Resume_Click → ResumeTakeover → ResumeJieqiTakeoverAsync`——先取消陈旧 `_jieqiRunning`，
  再按当前画面选择直接恢复 / 连续性恢复 / 当前局面 resync；退役票据不再拦截；
- 重新定位：`Relocate_Click → ConnectJieqiExternalAsync`——普通重连仍先验原根，
  新根代次通过 `InheritedRoot` 传递；
- 重新识别：`RetryRecognition_Click → RetryJieqiRecognitionAsync`——取消陈旧循环后重新截图完整识别，
  绑定当前观察代次，不再冻结旧 `open.Read`；
- 重建：`RebuildRoot_Click → RebuildJieqiRootAsync`——不再因陈旧 `_jieqiRunning` 拒绝，
  而是先取消旧循环，退役旧票据并走 `forceRebuildRoot` 新根事务。

`_jieqiRunning` 的陈旧布尔：重建/恢复/重新识别三处都改为“先 `StopJieqiAsync()` 取消并等待旧循环”，
而不是直接 return；旧任务的代次已失效，无法覆盖新根。

## 9. 五场景验证（生产路径，非孤立 helper）

新增 `PaddiChess.Tests/JieqiStateOwnershipTests.cs`（6 项，全部通过）：

- **A 人工确认红兵**：`ScenarioA_ManualIdentityIsAcceptedAsFactAndRecordedWithManualApproval`
  证明 `ApprovalSource=Manual`、身份写入、从 Uncertain 移除；
  `ScenarioA_ConfirmingIdentityWithAmbiguousPlyKeepsTheFactAndContinues` 用真实 session 走
  暗子翻牌→暂停→人工确认，确认不再被证据门二次否决，棋谱正确更新。
- **B 旧不确定票据**：`ScenarioB_ResyncRetiresUncertainTicketAndReconnectDoesNotRestoreIt`
  证明 resync 后票据结果仍 Uncertain、已被退役、新根 R2、替换会话记 `ticket-stale-root`、
  不重连拦截、不重复发送。
- **C 旧 baseline/旧棋谱**：`ScenarioC_ResyncBaselineCarriesNewRootGenerationAndOldLineIsArchived`
  证明新根 R2 的 baseline MoveTokens 为空、旧棋谱只在 `root-established` 事件归档。
- **D 改判行棋方**：`ScenarioD_TurnCorrectionBuildsCurrentRootWithoutReplayingColoredTokens`
  证明棋盘不变、旧 token 不再重放、新根 R2、引擎直接以当前 FEN 为根。
- **E 多按钮连续操作**：`ScenarioE_PauseThenResyncThenReconnectEndsWithOneSentMove`
  证明暂停→网页多步→resync→重连读取新根，无旧票据重发、无伪造历史。

全量测试：495 通过 / 4 失败 / 0 跳过（共 499）。4 项失败为 `JieqiContinuousTakeoverTests`
的已知历史夹具问题（实施前 `b25140b` 即失败，之前报告已确认基线 24/28），与本轮改动无关。

## 10. Windows x64 Release 构建

`dotnet build PaddiChess/PaddiChess.csproj -c Release -r win-x64 --no-restore -warnaserror`：
**已成功生成，0 警告，0 错误**。未触发远程 CI（环境不允许）。

## 11. 剩余问题与具体位置

- 4 项历史夹具失败仍在 `PaddiChess.Tests/JieqiContinuousTakeoverTests.cs`
  （`AnUnreadableReveal…`、`ABoardThatNeverSettles…`、`SixPlies…`、`AnUnreliableArrivalGlyph…`），
  触发条件为测试夹具不演化棋盘/低置信字形融合达阈值，影响仅限测试套件，非生产路径。
- 人工确认的 Manual approval 目前保存在会话内存（`Unresolved.ManualIdentities`）与诊断证据里；
  跨应用重启后不会作为 approval 恢复——但已提交的棋步和票据结果仍持久化，重启走棋盘连续性
  判断，不需要重新确认同一格。位置：`JieqiTakeoverSession.Unresolved` / `BuildRevealEvidence`。

## 最终结论（逐条回应）

- **人工确认身份后，是否还可能被原自动证据门二次否决？** 否。身份事实与棋路判定已分离，
  Manual approval 持久化并写回证据；唯一性歧义只保留棋路不确定性，不撤销身份。
- **用户选择当前画面重新同步后，旧票据是否还会拦截恢复？** 否。旧票据执行结果保留为
  Uncertain 审计，但 `RetiredSupersededByRootReset` 使其退出活动集合，重连不再恢复。
- **旧 baseline 和旧棋谱是否还会参与新根合法性判断？** 否。新根事务原子切换 baseline，
  逻辑 baseline 带 RootGeneration/RootId，旧棋谱只归档为历史段。
- **用户直接修改当前行棋方，是否还会因为旧棋谱重放失败而暂停？** 否。改判直接以当前 FEN
  建立新根，不重放带颜色后缀的旧 token。
- **用户暂停后，能否真正通过当前画面建立新根并恢复接管？** 能。暂停/恢复/重建/重新识别
  按钮都连到新根语义，陈旧 `_jieqiRunning` 不再阻止恢复，旧代次任务无法覆盖新根。
