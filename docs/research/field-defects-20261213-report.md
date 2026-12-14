# 揭棋实战遗留问题专项修复报告

基线：`f9f35d3`（分支 `research/jieqi-auto-takeover-reliability`）
修复提交：`7e29264`
现场日志：`jieqi-20261213-182113-780-091d6c7e82f74719b7dcbab1602f2a1a.jsonl`
诊断包：`182118`、`182229`、`182313`、`182403`、`182418`、`182604`
日志镜像：`https://github.com/schema12/test/tree/main/log/f9f35d3`
Web16 生产模型：SHA256 `618277a3feaf9cbf8869878774c589374bc1b3047f818ca35e013bd8904e148a`（未修改、未重训）

---

## 1. 四个问题的审计结论

| 问题 | 用户观察 | 日志/代码能否证明 | 真实根因 | 结论 |
| --- | --- | --- | --- | --- |
| 一 | 黑仕身份不确定，手动确认后恢复 | 能 | `manual-rebuild` 只比身份池**总数**，不查每类是否与棋盘一致 | **确认存在，已修复** |
| 二 | 我方走完立刻被吃，软件无法确认 | 部分能 | `Commit` 无条件确认票据，第一手守卫只在 `_pendingBaseMove` 非空时执行 | **确认存在，已修复** |
| 三 | 模型 74% 黑车 / OCR 車 75%，`PoolReason=无候选` | 能 | **不是身份池缺陷**：规划器把"明子回应的落点"也当成需要屏幕给身份的格子，真正该问的揭示格从未被问 | **确认存在，已修复（两层）** |
| 四 | 提示可开始接管，但开始按钮是灰的 | 能 | 底部文案是一次性 notice，不随 `Phase` 重算 | **确认存在，已修复** |

### 1.1 问题二必须先澄清的一点

用户描述的"刚走完就被吃掉"是**实战观察**。日志能证明的是：

```
18:25:33.384 ticket-prepared  g2-s1-0003 g3g4
18:25:33.883 input-sent       g3g4 输入事件已发送
18:25:53.967 ticket-uncertain g2-s1-0003 g3g4 超时未确认
18:26:04.556 continuity       verdict=ManualResyncRequired
```

即：**输入确实发出去了，但没有任何一帧被提交**。日志本身不能证明对方在那一时刻完成了吃子；
能证明的是"我方这一手从未被确认"。真正把这件事变成事实的是 182418 诊断包里的那一帧截图：
`c4` 上是黑车、`d4` 与 `g3` 已空、`g4` 上是我方暗子翻开的棋子。这与"我方 `g3g4` 落子、
黑方 `d4xc4` 应手"在几何上完全吻合（§4.3 用真实局面重放验证）。所以"被吃"这个结论来自
**帧 + 棋谱 + 唯一合法路径**，不是来自用户描述，也不是来自单一日志行。
（§4 用该局面的真实棋谱重放验证了这条两手路径。）

---

## 2. 问题一：重建局面时把"够用"当成了"一致"

### 2.1 代码位置与真实逻辑

`PaddiChess/Sessions/JieqiTakeoverSession.cs`，`ApplyManualIdentitiesAsync` 的
`manual-rebuild` 分支（修复前）：

```csharp
var pool = historyGame.Pool.Copy();
if (pool.Total(true) < JieqiGame.CountDark(currentRead.ToBoard(), true) ||
    pool.Total(false) < JieqiGame.CountDark(currentRead.ToBoard(), false))
    pool = JieqiPoolReconciliation.Choose(...).Pool;
```

`JieqiIdentityPool.Total(side)` 返回的是该方**所有类型身份池数量之和**。这个条件问的是
"池子里的身份够不够覆盖盘上的暗子"，而真正要问的是"池子描述的局面是不是就是盘上这个局面"。

### 2.2 用 18:22 的真实数据复现

```
manual-rebuild 以当前帧重建：
  xxxxkxx1x/9/1x4nx1/2x1x1x2/a7p/R5R2/2X1X1X2/1X5X1/9/XXXXKXXXX
  身份池：R1A2C2P5N1B2r2a1c2p4n1b2
```

- 棋盘上有 **两辆红车**（`R5R2` 与 `R5R2`）
- 身份池 `R1...` 里**还有一辆红车**
- 红方暗子 13 个，红方池总数 13 → 旧条件 `13 >= 13` 成立，**非法池被保留**
- `LoadFen` 成功（它不校验每类与棋盘的一致性）
- 8 秒后在**下一手内部**炸出 `红方R的已揭示数量超过初始数减去身份池`

临时验证程序（引用 `PaddiChess.Core`，未进仓库）的输出：

```
history pool R=1 total red=13
board red dark=13 black dark=8
Problem(board, historyPool) = 红方R的已揭示数量超过初始数减去身份池。
old 'reuse historyPool' condition = True   (true means the illegal pool was kept)
Choose -> A2C2P5N2B2r2a1c2p4n1b2
bookkeeping on chosen = ok
```

### 2.3 修复

重建一律走 `JieqiPoolReconciliation.Choose(...)`——它内部先调 `Problem()` 判断"这个池子是否
仍然描述这个棋盘"，不描述就按"棋盘已揭示棋子 + 双方吃子记录"重算。随后增加一道**采用前硬闸门**：

```csharp
if (adopted.ValidateIdentityBookkeeping() is { } rebuildProblem)
{
    SetPhase(JieqiPhase.PausedAmbiguity, ...);
    Log("manual-rebuild-conflict", ...);
    return conflict;   // 不采用、不进入自动接管
}
```

闸门的意义：不一致的重建局面**不会在这里失败，而是在很多帧之后、在一次无关的走法内部失败**，
并且报出一个玩家从未碰过的棋子。现在它在采用前就停下，并说明是哪条关系破了。

未做：没有增加池中数量、没有放宽上限、没有忽略超额错误。

### 2.4 测试

`PaddiChess.Tests/JieqiPoolReconciliationTests.cs` 新增 4 项：

- `ATotalCountIsNotAConsistencyCheck` — 总数满足但池子非法（旧条件 `True`）
- `TheRebuiltRootFromThatRunIsConsistentAndRefusesTheIllegalPool` — 重算后 `红R=0` 且账本 ok
- `AnInconsistentRebuildIsRefusedRatherThanAdopted` — `LoadFen` 接受非法池，闸门必须拦住
- 既有 5 项保持通过

---

## 3. 问题二：票据被一次无关提交确认

### 3.1 代码位置与真实逻辑

`Commit(...)`（修复前）在提交成功后**无条件**把 `_inputTicket` 改成 `Confirmed`：

```csharp
if (_inputTicket is { } confirmedTicket)
{
    _inputTicket = confirmedTicket with { Status = JieqiInputTicketStatus.Confirmed, ... };
    _ticketStore?.Save(_inputTicket);
    Log("ticket-confirmed", ...);
}
```

而本该拦住它的第一手比较在另一个分支里：

```csharp
if (_pendingBaseMove is not null && line[0] != _pendingBaseMove) { ... PausedVerification ... }
```

`ResetObservation()` 会清 `_pendingBaseMove` 但**故意不清票据**（票据是持久化的）。于是
"重新定位 → `_pendingBaseMove` 为空 → 出现一次外部提交"这条路完全绕过了守卫。

### 3.2 日志证据

```
18:23:51.474 ticket-confirmed | g2-s1-0004 b2b9 已由棋盘确认 [gameGeneration=2]
18:23:51.474 move-committed | g0e2P c9e7r ... external=true
```

票据是 `b2b9`，提交的是 `g0e2P c9e7r`。两个不同的着法。

### 3.3 修复：`ProvenByCommit`

```csharp
internal static bool ProvenByCommit(JieqiInputTicket ticket, IReadOnlyList<string> line,
    string baseFen, long gameGeneration)
{
    if (ticket.Status is not (DispatchStarted or AwaitingConfirmation or Uncertain)) return false;
    if (ticket.GameGeneration != gameGeneration) return false;
    if (line.Count == 0) return false;
    if (!string.Equals(line[0], ticket.Move, StringComparison.Ordinal)) return false;
    return Key(ticket.BeforeFen) == Key(baseFen);   // 只比棋盘部分与行棋方
}
```

四个条件各自排除一种冒充者：

| 条件 | 排除的冒充 |
| --- | --- |
| 状态必须是已派发 | `Prepared` 票据从未点击，棋盘出现同一着法不能算它落定 |
| `GameGeneration` 相同 | 上一局的票据 |
| 首手就是票据着法 | 无关提交（18:23 的形态） |
| 票据 `BeforeFen` 是提交的基准局面 | 同一 from/to 但棋局已推进——那不是同一手 |

`Commit` 顶部先取 `commitBaseFen = game.CurrentFen()`，再调用它。

无关提交的处置：

```csharp
else if (status is AwaitingConfirmation or DispatchStarted)
{
    Status = Uncertain;
    UncertaintyReason = "待确认着法 {move} 未被本次提交（{line}）证明，输入可能仍在网页上";
    Log("ticket-unrelated-commit", ...);
}
```

即：**既不确定，也不静默清除**，而是进入唯一禁止自动重发的状态并写明原因。

### 3.4 边界核对

| 边界 | 处理 |
| --- | --- |
| `_pendingBaseMove` 已清、票据仍在 | 由 `ProvenByCommit` 独立判断，不再依赖该字段 |
| 外部两手提交 | 首手是票据着法即确认；第二手照常记录 |
| 首手不同 | 转 `Uncertain`，保留 |
| 同 from/to 但身份/版本不同 | 由 `BeforeFen` 基准比对拦下 |
| 局面已不是票据基准 | 同上 |
| 恢复历史中含该着法 | 首手比对即可确认 |
| 完全无关的外部提交 | 转 `Uncertain` + 日志 |

### 3.5 测试

`PaddiChess.Tests/JieqiTicketCommitProofTests.cs`，10 项，覆盖上表全部行，另加
`TerminalTicketsAreNotConfirmedAgain`、`AnEmptyCommitProvesNothing`、
`MoveCountersDoNotMakeTheSamePositionDifferent`。

其中 `APreparedTicketIsNotConfirmedByABoard` 在写测试时**发现了实现里的一个真实漏洞**：
最初把 `Prepared` 也列进了可确认状态。一个从未派发的票据被棋盘"确认"，等于把一个还必须
发送的输入悄悄丢掉。已改为只接受三种已派发状态。

---

## 4. 问题三：`PoolReason=无候选` 的真正原因

### 4.1 用户观察与诊断包内容

182418 的 `fusion-trace.json`：

```
Cell=c4  OcrText=車  OcrConfidence=0.752  EnterFusionReason=...；身份池无此棋子
BlackFusedScore=0.9924  ChosenSide=黑  ReachedThreshold=True
PoolAccepted=False  PoolReason=无候选  FinalDecision=未产生身份候选
```

`manifest.json` 同时记录 `LastOcrCell = c4/display47`、`OcrTraceStatus = executed`。

### 4.2 先排除的三种猜测

| 猜测 | 验证 | 结论 |
| --- | --- | --- |
| 身份池算错了 | 该局面 `poolBlackR=0`，棋盘上黑车 `c6`、`b7` 两辆都在 | **池子正确** |
| 模型/OCR 读错了 | 截图 `c4` 实为黑车（`車`），但**这不是揭示格** | 模型对、位置错 |
| 该放行第二辆黑车 | 黑车初始 2 辆，棋盘已有 2 辆 | **严禁放行**，池子拒绝是对的 |

### 4.3 用真实棋谱复现

从日志的 `startFen` 与 8 手历史重放，得到确认局面：

```
pool  = R1A1C2P4N1c1p4n1b2
board = 1a2kxx1x/9/1x2r1nx1/2x3RN1/a3c3p/B1Br5/4X1X2/A3P4/9/XX1XKX1XX
bookkeeping = ok
```

诊断包里的那一帧（帧 18）读成：

```
1a2kxx1x/9/1x2r1nx1/2x3RN1/a3c3p/B1r3B2/4X4/A3P4/9/XX1XKX1XX
```

四个格子变了：

```
c4: B -> r      d4: r -> .      g4: . -> B      g3: X -> .
```

即 `g3g4`（我方暗子）+ `d4xc4`（黑方明车吃红相）。用程序验证这条两手路径：

```
g3g4R + d4c4 reproduces the read board = True
```

### 4.4 真正的缺陷（第一层）：明子回应的落点被当成需要屏幕给身份

`JieqiBoardTracker.ExplainedByRules`（修复前）只承认三种"规则已定"的格子：走子方离开的格、
明子走子方到达的格、以及**落在第一手落点上的回吃**：

```csharp
if (line.Count == 2 && line[1].To == from && line[1].From == mover.To)
    return ...;
```

普通回应（`d4xc4` 落在 `c4`，而 `c4` 不是第一手的落点 `g4`）因此返回 `false` —— 被判定为
"需要屏幕给身份"。

而 `c4` 恰好是整盘模型标为不确定的那一格（`LastOcrCell=c4`）。于是：

1. 规划器把 `c4` 列进 `NeedsEvidence`
2. OCR 被问到 `c4`，融合出"黑车 99%"——但黑车池为 0，池子拒绝（**正确**）
3. `names.Count == 0` → `possible = false` → 该 plan 被跳过
4. `accepted` 为空 → 整帧未识别
5. **`g4`（我方暗子的真正揭示格）从未被问过**

用修复前的代码 + 真实帧复现：

```
plans: 1
  line g3g4R d4c4
    ruleExplained:
    needsEvidence: c4        ← 修复前
```

用修复后的代码：

```
plans: 1
  line g3g4R d4c4
    ruleExplained: c4
    needsEvidence: g4        ← 修复后
```

### 4.5 修复（第一层）

`ExplainedByRules` 换成按整条线一次性计算 `RuleFixedCells`：

```csharp
private static HashSet<int> RuleFixedCells(JieqiGame game, IReadOnlyList<JieqiMove> line)
{
    var fixedCells = new HashSet<int>();
    var replay = ReplayOf(game);
    foreach (var move in line)
    {
        fixedCells.Add(move.From.Rank * 9 + move.From.File);
        var mover = replay.Board[move.From.Rank, move.From.File];
        if (mover == '\0') break;
        var dark = JieqiGame.IsDark(mover);
        if (!dark) fixedCells.Add(move.To.Rank * 9 + move.To.File);
        if (!replay.TryMove(move.From, move.To, dark ? RevealFor(move, replay) : null, null, out _))
            break;
    }
    return fixedCells;
}
```

关键点：

- **逐手在重放局面上判断**，所以第二手的"明子/暗子"是第二手所在局面的性质，不是起始局面的
- 回吃的特殊情形被自然涵盖（第一手落点上的回吃，第二手是明子时该格仍被豁免）
- 暗子的到达格**永远不豁免**——那正是揭示，仍然只能由屏幕给
- 每次调用只重放一遍线（放在 90 格扫描之外），避免按格重放造成的平方级开销

`RevealFor` 只用"该方池里还有的任一合法身份"来推进重放，因为这条线问的是"哪些格子换了手"，
与翻出什么无关。

### 4.6 真正的缺陷（第二层）：自动核验失败时没有把格子报给玩家

第一层修好后，`g4` 会被问。但实测：模型在 `g4` 的分布 + OCR「車」75% 融合后只有 **75%**，
低于 80% 阈值：

```
fuse(車 75%, red) -> 融合后 R 75%（最终排名 1，最终阈值 80%）
fused score 75% vs threshold 80% -> below threshold
red R in pool = 1  -> pool can supply it
```

`accepted` 仍为空。而修复前的 `RecognizeAsync` 在这种情况下返回的是**原始的 `position`**，
它的 `Unresolved` 为空：

```
planner needs evidence at: [g4]
frame reports unresolved:   []
-> the player is offered a candidate panel for: []
```

也就是说：**规划器知道该问 `g4`，但玩家从来不会被告知**。玩家看到的只有 20 秒票据超时，
然后连续性失败、暂停。

修复：`RecognizeAsync` 在"没有任何组合被接受、且只有一条候选线、且该线恰好有 1–2 个需证据格"
时，把这些格子作为未解决格报出：

```csharp
if (accepted.Count == 0 && plans.Count == 1 &&
    plans[0].NeedsEvidence.Count is > 0 and <= SecondOpinionLimit && !position.Recognized)
{
    cells = plans[0].NeedsEvidence;
    position = position with { Unresolved = cells,
        Failure = JieqiMatchFailure.UnresolvedPieceIdentity, Message = ... };
}
```

这不是放松：格子仍未提交，局面未改，任何人工选择仍要过 `TryMove` 与身份池。

### 4.7 身份池约束没有被放宽（验证）

用同一帧强行写入"红相"（不可能存在）：

```
forcing g4=B anyway: recognized=False  msg=当前棋子不能对应已记录局面的合法后继
forcing g4=R instead: recognized=True  msg=已按棋子身份核验合法揭棋变化
    tokens: g3g4R d4c4
```

即：**只有池子里确实还有的红车能通过；红相被规则层拒绝**。测试
`TheImpossibleRevealIsStillRefusedAndThePoolIsNeverLoosened` 固定了这个行为。

### 4.8 恢复是否过早结束确认 / 是否丢失后续两手

- 两手的归属：`SubmittedMoveLanded` 要求**唯一**合法线，且 `line[0]` 等于票据着法。
  测试 `RecoveryTiesTheFirstPlyToOurTicketAndTheSecondToTheOpponent` 断言
  `line[0]=g3g4`（我方）、`line[1]=d4c4`（对方）。
- 不会把别人的着法当我方的：同一测试断言 `SubmittedMoveLanded(before, "g4g6", board) == null`。
- 揭示身份不能凭空出现：测试 `AnImpossibleRevealOnTheBoardProvesNothing` 断言
  诊断包那一帧（`g4` 为红相、池中红相为 0）**无法被证明**，恢复必须继续等待身份而不是猜。

### 4.9 问题三的诚实结论

- `PoolReason=无候选` **不是身份池缺陷**，池子拒绝黑车是正确的（黑车已满）
- 真正的上游缺陷是**规划器问错了格子**，导致该问的揭示格从未被问
- 第二个缺陷是**自动核验失败后不告知玩家**，把一次可回答的提问变成一次 20 秒超时
- 两者都已修复，且没有放宽任何身份池约束

---

## 5. 问题四：暂停时底部文案与状态机矛盾

### 5.1 代码位置

- `JieqiNotice(...)` 在连接时把 `[揭棋] 已连接，可开始接管…` 直接写进 `ExternalStatusText.Text`，之后不再重算
- `JieqiTakeoverView.Render` 的旧逻辑：`_notice is not null && !_model.IsConnected ? _notice : ...`
  —— 暂停状态是 `IsConnected == true`，所以 notice 被跳过，但页面自身也可能停在旧文案

结果：徽标写"已暂停 · 需核对落子"、开始按钮禁用，底部却写"已连接，可开始接管"。

### 5.2 修复

页面侧：

```csharp
private string PauseLine(JieqiTakeoverViewModel model)
{
    var reason = string.IsNullOrWhiteSpace(model.StatusText) ? null : model.StatusText;
    var action = model.HasCandidateCells
        ? "请在下方候选格确认身份；确认后会自动重新同步网页局面。"
        : model.Phase == JieqiPhase.PausedAmbiguity
            ? "请点击「重新定位」重新读取棋盘，或点「暂停并校正」直接核对。"
            : "请点击「重新定位」重新读取棋盘后继续。";
    return reason is null ? action : reason + "\n" + action;
}
```

`HasCandidateCells` 由 `ShowCandidates`/`HideCandidates` 维护，所以"该点候选格"与"该重新定位"
是**互斥且真实可用**的两种动作。

宿主侧：暂停时用会话自己的原因覆盖：

```csharp
if (_jieqiSession.Phase is JieqiPhase.PausedVerification or JieqiPhase.PausedAmbiguity)
    ExternalStatusText.Text = "[揭棋] " + _jieqiSession.Status;
```

### 5.3 未改动的安全限制

- `CanStart` 在暂停状态仍为 `false`（测试 `APausedPageNeverAdvertisesThatTakeoverCanStart`
  同时断言文案不含"可开始接管"且开始按钮禁用）
- 所有安全暂停、`RevealIdentityGrace=5s`、`JieqiFrameStability.UnsettledLimit=5s`、
  引擎 `max(45, ...)` 均未改动

### 5.4 测试

`PaddiChess.Tests/JieqiPauseNoticeTests.cs`，4 项，覆盖：暂停两态都不出现连接提示、文案含真实原因
与可执行动作、候选面板存在时指向候选格、隐藏面板后回到重新定位、连接态仍显示连接提示。

---

## 6. 明确未重复实现的部分

| 已有修复 | 提交 | 本轮处置 |
| --- | --- | --- |
| 路线锁定（`SubmittedMoveLanded`，标记不再是唯一证据） | `6bf86fb` | 未改，只在其上补规划器 |
| `PlanUnresolved` 的两手枚举 | `6bf86fb` | 未改，只改"哪些格算规则已定" |
| 票据恢复的首手比较 | `6bf86fb` | 未改；新增的是 `Commit` 侧的证据校验 |
| 30 秒预算体系（`JieqiTurnBudget`） | `6a86e16` | 未改 |

---

## 7. 测试结果

| 范围 | 结果 |
| --- | --- |
| 新增：问题一（`JieqiPoolReconciliationTests` +4） | **9 / 9** |
| 新增：问题二（`JieqiTicketCommitProofTests`） | **10 / 10** |
| 新增：问题三（`JieqiTwoPlyReplyEvidenceTests`） | **7 / 7** |
| 新增：问题四（`JieqiPauseNoticeTests`） | **4 / 4** |
| 揭棋全量 | **334 通过 / 4 失败 / 3 跳过**（341） |
| 连续接管子集 | **24 / 28** —— 与本轮改动前**完全一致** |
| 非揭棋（`RecognitionRefresh`、`EnginePhase`） | **24 / 24** |
| Windows x64 Release 本地构建 | 成功，0 警告 0 错误 |

### 7.1 那 4 项失败是既有的

`JieqiContinuousTakeoverTests` 的 4 项（`AnUnreadableRevealIsNeverGuessedAndACorrectionContinuesTheLine`、
`ABoardThatNeverSettlesBeforeTheSendIsReportedAndStoppedNotWaitedOn`、
`SixPliesContinueWithoutInterventionThroughEveryKindOfMove`、
`AnUnreliableArrivalGlyphIsNeverGuessedEvenWithARuleExplainedSource`）在**把本轮改动全部
stash 之后重跑仍是 24 / 28**，与上一轮审计记录的基线一致。它们不是本轮引入的。

### 7.2 非揭棋的两项失败是并行干扰

`RecognitionRefreshTests` 与 `EnginePhaseTests` 在完整套件并行运行时失败（随后测试主机崩溃），
单独运行时 **24 / 24 通过**。它们与揭棋代码无调用关系。

---

## 8. 构建与发布

| 项目 | 结果 |
| --- | --- |
| 本地 Windows x64 Release | 成功，0 警告 0 错误 |
| 提交 | `7e29264`（修复）、`8d29eca` / `c1059b4`（报告） |
| 推送 | `origin/research/jieqi-auto-takeover-reliability` |
| GitHub Actions | Run [49193793762](https://github.com/schema12/PaddiChess/actions/runs/49193793762) **成功** |
| 构建提交 | `7e29264`（与本地验证的代码一致） |
| 产物 | `PaddiChess-Windows-x64-full`（282,248,302 字节，自包含） |

---

## 9. 尚未验证的事项

1. **没有在真实对局中复跑这条链路**。所有结论来自诊断包的真实帧与真实棋谱重放，不是现场验证。
2. **`g4` 在真实对局中会不会被 OCR 问到、融合能否过 80%**，取决于真实帧的模型分布；
   本轮只证明了"现在会去问 `g4`"，没有证明"问了就一定能过阈值"。若仍不过阈值，
   第二层修复会让玩家看到候选面板并手动确认——这是可接受的降级，但不是自动恢复。
3. **`RuleFixedCells` 的性能影响未实测**。它每帧对每条候选线重放一次，比原来按格判断少了
   平方级开销，但绝对耗时未在真实 30 秒回合中测量。
4. **4 项既有的连续接管失败未修**。它们与本轮四个问题无关，但确实仍是失败。
5. **`JieqiTicketCommitProofTests` 依赖 `InternalsVisibleTo`**。这是为直接断言票据规则而加的，
   不改变生产可见性。
6. **未验证恢复后预算是否连续**（`6a86e16` 的 `InheritedBudget`）。本轮未触碰该路径。
