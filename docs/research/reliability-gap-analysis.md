# 揭棋自动接管可靠性差距分析

基于四项目源码审计（见 `auto-takeover-project-comparison.md`）、PaddiChess 当前代码审计（见 `current-architecture-audit.md`）与真实日志 20261211-124804。

严重度：P0 = 会造成局面错乱或重复操作；P1 = 会阻断恢复或产生不可解释状态；P2 = 诊断/可维护性。

---

## P0-1 同格即时吃回被规则层误判为不可证明

**证据**

- 代码：`PaddiChess/External/JieqiBoardTracker.cs:507`（基线）`if (second.To == first.To) return null;`
- 日志：`12:51:55` 发送 `c5g5`；`12:51:56` "有 8 个格子同时变化，无法唯一确定落点"；随后 `g4g5` 从未进入棋谱。
- 局面（Ply 29）：黑车 `c5`、红车 `g5`、红兵 `g4`。合法序列 `c5g5`（吃红车）+ `g4g5`（吃回黑车），两步落点同为 `g5`。

**根因**：`ResolvePair` 用"落点相同"作为"第一步被吃"的充分条件，但没有区分第一步是明子还是暗子。明子的身份在走之前就已知，第二步吃它完全可证明；只有暗子翻开后被吃才缺少 reveal 证据。

**影响**：合法两步被拒绝 → 连续性搜索 → 预算耗尽 → 中局重建，棋谱断链。

**修复（已完成）**：按 `darkFirst && sameTo` 拒绝；明子同格回收允许，第二手 victim 从重放棋盘读取。`PaddiChess.Tests/JieqiFieldRecaptureRegressionTests.cs` 用真实 Ply-29 FEN 复现并通过。

**对开源项目的对照**：tzq-debug `tracking.py:334-338` 明确允许"兑子吃过去再被吃回"两手落点同格；diyishaoshuai 的候选评分也以合法后继为准，不禁止同格。

---

## P0-2 连续性搜索剪枝过弱，合法短链被预算拒绝

**证据**

- 代码：`PaddiChess/External/JieqiContinuity.cs:169-176`（基线）只统计"当前有子、目标为空"的格数。
- 日志：`explored=4097`，`MaximumNodes=4096`，`verdict=ManualResyncRequired`。
- 该局面与保存局面仅差 8 格左右，存在 2 手合法解释。

**根因**：一手最多改变 2 格（起点清空、终点落子），所以"当前局面与目标局面的差异格数"是剩余手数的可采纳下界。基线只数"多余棋子"，漏掉了"目标有子而当前为空"和"棋子身份不同"的差异，导致几乎所有分支都存活。

**影响**：可证明的恢复被误判为不可恢复；每次重新定位都退化为中局重建，丢掉已确认棋谱。

**修复（已完成）**：`CanStillReach` 改为差异格数 ≤ 2×remaining。纯剪枝，不改变最终判定。`JieqiFieldContinuityRegressionTests` 验证真实 Ply-29 两步链在预算内证明且 `Explored < MaximumNodes`。

---

## P0-3 重新定位在验证前摧毁旧会话

**证据**

- 代码：`MainWindow.ExternalJieqi.cs:753-754`（基线）先 `StopJieqiAsync()` + `UnbindJieqiSession()`，之后才截图/识别/连续性检查。
- 日志：`12:52:15` PausedVerification；`12:52:23` relocate；`12:52:31` continuity 失败；`12:53:23` 与 `12:53:33` 再次 relocate 后 `reject`（缺将帅）。此时页面已无旧会话。

**根因**：把"重新定位"当成"重新连接"，先销毁再重建，没有两阶段替换。

**影响**：一次失败的重新定位会让用户失去暂停/校正/重试入口，只能反复点重新定位；旧棋谱虽然写盘保留，但当前会话不可继续。

**修复（已完成）**：验证阶段不 detach；`StartJieqiSessionAsync` / `ResumeFromContinuityAsync` 在替换会话建成时才调用 `DetachJieqiForReplacementAsync()`。连续性重建的旧 baseline/persistence 清理也推迟到新会话保存后。

---

## P1-1 重新定位盲目复用旧方向

**证据**

- 代码：`MainWindow.ExternalJieqi.cs:868-876`（基线）：`sameGame` 时 `reuseOrientation ? _jieqiOrientation!.RedAtTop : DetectOrientation(...)`。
- 日志：`12:53:23` 与 `12:53:33` 两次 relocate 后都 `problem=识别结果缺少明置的帅/将`，`geometryDrift=0,0,0,0`。几何没变，方向/读取变了。

**根因**：方向记忆被当作权威，而不是"先验/平票裁决"。Windows 缩放、网页布局变化、棋盘内部偏移都可能使旧方向失效；此时将帅读不到，质量门直接拒绝，且不尝试反方向。

**影响**：重新定位反复失败，用户无法通过自动流程恢复。

**建议修复（未完成）**：重新定位时对两个方向各做一次识别，综合"将帅宫区结构 + 低置信数 + 误差 + 与保存局面的连续性"评分，旧方向只作平票 tie-break；两方向都无完整将帅时返回 null 并显式进入暂停/校正，而不是继续用旧方向识别后拒绝。

---

## P1-2 操作事务只有字符串身份，没有票据/代际

**证据**

- 代码：`JieqiTakeoverSession.cs:64-69` 只有 `_pendingBaseMove`、`_pendingFrom`、`_pendingFrame`、`_pendingSentAt`。
- 比对：diyishaoshuai `MoveTransaction`（`tracking.py:310-363`）有 `destination_send_count`；XYuki `Ticket`（`AutoMoveController.java:12-33`）有 `id + generation`，且 `isCurrent()` 同时校验对象与代际。
- PaddiChess 虽有 `GameEpoch/RecoveryEpoch/FrameId/ReadId/MoveStepId`（`JieqiTakeoverSession.cs:429-434`），但待确认输入不携带这些身份。

**影响**：Relocate/恢复后，旧票据是否会误判"已发送"缺少形式化依据；超时、重发、补发终点三条路径的幂等性依赖布尔字段和时序，难以证明。

**建议修复（未完成）**：引入 `JieqiInputTicket(Id, Generation, Move, BeforeFen, ExpectedFen, SentAt)`；每次新局/重定位 generation++；所有"是否可重发"的判断必须 `ticket.Generation == current`，且棋盘必须证明 `before` 或 `expected`。

---

## P1-3 生产 Deep 诊断缺少 OCR trace

**证据**

- `MainWindow.ExternalJieqi.cs:1241-1245` 传入 `detailedGlyphReader: JieqiRevealIdentity.OcrDetailed`，但没有 `tracedGlyphReader`；
- 真实 bundle `LastOcrCell=null`，`ocr-raw-trace.json` 不存在；
- manifest 却声明该文件存在（见 P2-1）。

**影响**：模型与 OCR 冲突时，诊断包无法说明 OCR 看到了什么、融合为什么这样判；只能看到最终 `FusionTrace`，缺少原始变体。

**建议修复（未完成）**：把 `tracedGlyphReader` 接到 `LocalGlyphOcr.ReadCellsTracedAsync`（参考 `LocalGlyphOcr.cs:94,158`），并仅在 `IsDeep` 时保留 trace，避免常态开销。

---

## P2-1 manifest 声明不存在的文件

**证据**

- `JieqiTakeoverSession.cs:386`（基线）固定列出 6 个文件；真实 bundle 只有 3 个。
- 采集端会把"缺失"误判为文件损坏/传输失败。

**修复（已完成）**：`Files[]` 按实际写入动态构造。

---

## P2-2 跨帧身份证据丢失

**证据**

- `BeginFrameEvidence`（`:436-447`）每帧清空 `_fusionTraces/_matcherTraces/LastOcrTrace`；
- `Unresolved` 只保留 `Observation/Read/Route/CellEvidence`，没有截图哈希与 Top5；
- 玩家在数秒后确认身份时，原帧的模型分布已不可见。

**影响**：无法区分"模型稳定读错"与"这一帧裁剪/遮挡异常"；也无法在事后复核人工确认依据。

**修复（已完成）**：新增 `JieqiRevealEvidence`，在 `TrackUnresolved` 时冻结来源帧/截图 SHA256/路线/待确认着法/每格 Top5/OCR/融合/matcher，并写入 `reveal-evidence.json`。

---

## P2-3 重新定位失败缺少显式暂停状态

**证据**：基线在质量门 `return` 前只 `JieqiNotice`，没有 `SetPhase(Paused...)`；旧会话已 Unbind，页面呈 Idle。

**影响**：用户看到"连接失败"，但不知道应该校正还是重试；与"失败保留旧会话"的目标不一致。

**建议修复（未完成）**：两阶段替换完成后，失败分支应显式保持/进入 `PausedVerification` 或 `PausedAmbiguity`，并提示"旧会话仍保留，可校正或重试"。

---

## 优先级排序

1. **P0-1 同格回收**（已完成，真实日志复现）
2. **P0-2 连续性剪枝**（已完成，真实局面复现）
3. **P0-3 两阶段重新定位**（已完成）
4. **P1-1 双方向独立评估**（最高剩余价值；直接对应两次 relocate 失败）
5. **P1-2 输入票据 + 代际**（防重复操作的形式化基础）
6. **P1-3 Deep OCR trace 接线**（诊断可解释性）
7. **P2-3 失败暂停提示**（交互一致性）

---

## 验证边界说明

- 本次研究使用真实日志与真实 FEN 做回放，不依赖新训练模型；
- 连续接管测试中有 9 项在基线即为不稳定项（超时/重复点击/稳定时长预期），研究分支未新增失败，也未删除这些测试；
- 未做真实网页实战点击验证（需要用户的运行环境）；所有"已修复"均指源码 + 单元/回放测试层面的证明。
