# 揭棋接管：棋局正确性修复与 30 秒棋钟改造
> **研究记录**：本文描述当时的攻关状态，部分表述（如"普通象棋基线"）是历史语境。当前代码已移除普通象棋，以 [工程架构](../architecture.md) 为准。

基线：`7df1795`（研究分支 `research/jieqi-auto-takeover-reliability`）
现场日志：用户提供的 `7df1795` / `936cee1` 日志目录（第 1、2 局 `1,2/`，第 3 局 `3/`）
Web16 生产模型：`jieqi_web16_stage2.onnx` SHA256 `618277a3feaf9cbf8869878774c589374bc1b3047f818ca35e013bd8904e148a`（未修改）

| 阶段 | 提交 |
| --- | --- |
| 第一阶段：棋局正确性与自动恢复 | `6bf86fb` |
| 第二阶段：30 秒统一预算与全链路耗时 | `cb8ace7` |

---

# A. 第一阶段：棋局正确性修复

## A.1 三局故障的共同形态

三局的日志形态完全一致，不是三次偶发：

| 局 | 我方走法 | 当时的 `route-pending` | 结果 |
| --- | --- | --- | --- |
| 1-2 | `e4e5`（09:54:53） | 无标记 → 标记移到 `f9` → "标记格 f9 的棋子不属于行棋方" | 20 s 超时 |
| 1-2 | `f2e3`（09:56:47） | 同上 | 20 s 超时 |
| 3 | `g5e6`（10:03:12） | "没有可信的起点标记" | 20 s 超时 |

而网页其实**已经执行了我方走棋**：

```
09:55:23.197 continuity | verdict=MultiPlyUnique
  reason=当前局面可由 2 手唯一合法路径解释：e4e5 f9e8c
```

即：连续性算法**已经找到唯一的两步路径** `e4e5 f9e8c`，路径的第一手就是我方那一步。
但 0.3 秒后仍然报：

```
09:55:23.492 PausedVerification | 上次发送的着法 e4e5 无法由当前局面确认。
```

第 3 局同理：`10:04:31.834 continuity | verdict=ManualResyncRequired`，随后
`10:04:32.126 PausedVerification | 上次发送的着法 g5e6 无法由当前局面确认`。

## A.2 根因一：确认只认“最新走棋标记”

`JieqiRouteLocker.TryLock`（`PaddiChess/External/JieqiRouteLock.cs:71-74`）要求标记格的棋子属于当前行棋方：

```csharp
var piece = game.Board[from.Rank, from.File];
if (piece == '\0') return (null, $"标记格 {from.Uci} 上没有棋子");
if (JieqiGame.IsRed(piece) != game.RedToMove)
    return (null, $"标记格 {from.Uci} 的棋子不属于行棋方");
```

网页的标记画在**任意一方**最近一步的起点上。对方一回应，标记就落到对方棋子上，
这条硬条件立刻成立——于是 `e4e5` 的路线永远锁不上，`_route` 一直为 null。

而 `SubmittedMoveLanded` 修复前不存在：确认完全依赖标记。日志里的 `f9` 就是对方的起点。

**修复**：新增 `JieqiBoardTracker.SubmittedMoveLanded(before, move, board)`，
从**棋盘**回答“这一手是否已经发生”——发送前局面出发、第一手就是我方着法的**唯一**合法路径：

```csharp
var lines = LinesTo(before, board);
if (lines.Count != 1) return null;
var line = lines[0];
if (line.Length < 1 || line.Length > 2) return null;
if (line[0].From.Uci + line[0].To.Uci != move) return null;
return line;
```

一手路径 = 只有我方走棋落地；两手路径 = 我方走棋 + 对方回应。标记完全不参与。

同时 `TryLockRoute` 在我方待确认期间**不再尝试锁路线**——否则会把对方的回应锁成我方那一步。

## A.3 根因二：证据规划器漏掉对方回应里的翻开

这是“连 OCR 都没跑”的原因。`PlanUnresolved` 原本：

```csharp
var anyReveal = Candidates(game, pendingBaseMove, recoverMissedPair: false, startFilter)
    .Any(m => m.Length == 1 && JieqiGame.IsDark(game.Board[m[0].From.Rank, m[0].From.File]));
if (unresolved.Length == 0 && !anyReveal) return [];
```

`recoverMissedPair: false` 只枚举**单步**。待确认期间单步候选只有我方那一步（`e4e5` 是明车，
`anyReveal = false`），而模型对对方落点 e8 读得很自信（`unresolved` 为空）——两者一叠加，
直接返回空计划，**OCR 从不执行**，匹配器随即以 `reveal-unapproved` 拒绝。

日志佐证：`e4e5` 之后**没有任何 `reveal-identity` 记录**，只有 20 秒后的超时。

**修复**：枚举配对，并只在“暗子真的翻成了明子”时才算需要证据：

```csharp
var anyReveal = Candidates(game, pendingBaseMove, recoverMissedPair: true, startFilter)
    .Any(m => m.Any(move => JieqiGame.IsDark(game.Board[move.From.Rank, move.From.File]) &&
        !JieqiGame.IsDark(board[move.To.Rank, move.To.File])));
```

用现场真实局面验证，修复后规划器输出：

```
plan line=e4e5 f9e8c needs=e8 ruleExplained=
```

修复前这里是空计划。

## A.4 根因三：票据恢复比对错了路径元素

`ConnectAsync` 的恢复分支：

```csharp
landedByLine = JieqiBoardTracker.LinesTo(before, _game.Board) is { Count: 1 } lines &&
    lines[0].Length > 0 &&
    lines[0][^1].From.Uci + lines[0][^1].To.Uci == restored.Move;   // 最后一步
```

用路径的**最后一步**和我方着法比较。两步路径的最后一步是**对方的回应**，所以
“我方走棋已落地”被判定为假。修复为 `SubmittedMoveLanded`（比对第一手），
并额外接受“恢复棋谱里已含该着”。

## A.5 一着 / 两着连续性确认

`StepAsync` 在待确认期间每帧尝试，先于 20 秒超时：

```csharp
if (change.Settled && TryConfirmSubmissionFromBoard(observation, ct))
    return StepResult.Progressed;
```

`TryConfirmSubmissionFromBoard` 只在**路径唯一、且每个翻开身份都已被独立批准**时提交，
并且走正常 `Commit` 路径，因此票据、账本、棋谱各更新一次（幂等，不重复扣减）。

## A.6 自动重新定位

`StartJieqiAsync` 在循环结束后判断：暂停原因是“位置问题”还是“需要人命名身份”。

```csharp
if (session.PendingRevealCells is { Count: > 0 }) break;  // 只能由人确认
recoveries++;
await ConnectJieqiExternalAsync(session.Target);
```

- 上限 `AutomaticRecoveryLimit = 2`，写入日志。
- 走的是 `ConnectJieqiExternalAsync`：**保留棋谱、身份池、吃子账本**，不是 New Game。
- `PendingRevealCells` 非空（暗子身份无人能读）时不重试，直接交给人。

## A.7 第一阶段验收对照

| 项目 | 状态 | 证据 |
| --- | --- | --- |
| 己方单步确认 | 已修复 | `ASubmittedMoveAloneIsStillConfirmed` |
| 对方立即回应 | 已修复 | `ASubmittedMoveIsConfirmedWhenTheReplyArrivedFirst` |
| 最新标记属于对方 | 已修复 | 同上（标记完全不参与） |
| 连续性唯一 → 自动提交 | 已修复 | `ThePairMatchesOnlyWithAnIndependentApproval` |
| 连续性不唯一 → 重新定位 | 已修复 | `StartJieqiAsync` 有界重试 |
| 自动重新定位无需点击 | 已修复 | 同上 |
| 中途局面重建 | 沿用既有 `ConnectJieqiExternalAsync` 路径 | 未改动 |
| 暗子人工确认 | 上一轮 `7df1795` 已修 | `JieqiCapturedIdentityLedgerTests` 7/7 |
| 身份池不重复扣减 | 沿用 `JieqiGame.TryMove` 快照扣减 | 未改动 |
| 不确定身份只问必要项 | 已修复 | `PendingRevealCells` 闸门 |

---

# B. 第二阶段：30 秒性能改造

## B.1 预算起点

`JieqiTurnBudget` 在第一帧**证明轮到接管方**时启动，而不是识别结束后：

```csharp
if (!_budget.Running)
{
    _turnId = $"t{++_turnSequence}-{game.TotalPly}";
    _budget.Begin($"轮到接管方（{game.CurrentFen().Split(' ')[1]}）且棋盘已确认");
}
```

理由：识别本身就在消耗这一手的时间，等识别结束再计时会人为漏掉已花掉的部分。

## B.2 预算与截止

| 项 | 值 | 说明 |
| --- | --- | --- |
| 总预算 | 30 s | `TurnLimit` |
| 输入/确认预留 | 6 s | `InputReserve` |
| 引擎上限 | 8 s | `EngineCeiling`，不是固定等待 |
| 引擎下限 | 2 s | 低于此值不再发送，直接暂停 |

所有等待统一走 `Allow(wanted, reserve)`，永不超出剩余时间。
`Begin` 是幂等的：重新识别、重新定位、连续性恢复、人工确认都不会重置预算。

## B.3 各阶段改造前后

| 阶段 | 改造前 | 改造后 |
| --- | --- | --- |
| 输入后确认 | 固定 20 s | `min(20 s, 剩余预算)` |
| 无法解释的稳定变化 | 固定 30 s | 已稳定：`min(3 s, 剩余-6 s)`；仍在动：沿用较长上限 |
| 发送前画面稳定 | 定义 8 s 但从未被读取 | 真正生效，且受预算夹紧；剩余不足引擎下限即停 |
| 引擎 | 固定 `ThinkSeconds` | `min(8 s, 剩余-6 s)`，实测搜索耗时单独记录 |
| 暗子身份等待 | 固定 5 s | 未改动（动画与识别性质不同，见 B.5） |

**这是本次最关键的一处**：改造前一个回合可能同时消耗 20 s 确认 + 30 s 变化等待 = 50 s 墙钟时间，
两个独立计时器叠加，且最终什么都没提交。改造后所有阶段共享一个时钟。

## B.4 全链路计时

新增日志（均带 `turn={id}`、`elapsed`、`remaining`）：

- `turn-budget`：预算起点与依据
- `engine-budget`：引擎分到的份额与 `think` 值
- `engine-search`：`engineMs`（纯搜索，不含前后识别/核验）
- `send-preflight`：`preflightMs`
- `turn-total`：本回合总耗时，提交时输出
- `stage-timing`：初始化分阶段耗时

**修复 `total=0ms`**：`Mark()` 每次 `stage.Restart()`，而结束行读的是同一个 stopwatch，
所以永远接近 0。现在总计时是独立 stopwatch，方法入口启动一次：

```csharp
var total = System.Diagnostics.Stopwatch.StartNew();
var stage = System.Diagnostics.Stopwatch.StartNew();
```

## B.5 暗子身份等待（`RevealIdentityGrace = 5 s`）

**未改动**，理由：它区分的是“动画没结束”“模型置信不足”“OCR 冲突”“池校验失败”，
与输入确认的时间语义不同。压缩它会直接把“还没看清”变成“放弃”，违反“不为速度牺牲正确性”。
本轮只做了 OCR 缓存（见 B.6），减少这段窗口里的重复计算。

## B.6 重复计算

| 项 | 改造前 | 改造后 |
| --- | --- | --- |
| 整盘识别 | 已按帧 + 同画面缓存 | 未改动（已正确） |
| 单字 OCR | 每次调用都重跑模型 | 按 `(帧, 格子)` 缓存，换帧即失效 |

规划器、融合、发送前闸门可能问同一个格子，重跑模型在同一像素上是纯浪费。

## B.7 安全行为

| 情形 | 行为 |
| --- | --- |
| 时间不足，尚未发送 | 不跳过核验、不强行发送，暂停并说明剩余时间 |
| 已发送但未确认 | 不重发，保留票据，用剩余时间观察；耗尽则标 `Uncertain` |
| 自动恢复 | 不获得新预算，在当前预算内完成；完不成就暂停 |

---

# C. 安全性说明

| 项目 | 是否改变 |
| --- | --- |
| 棋盘识别规则 | 否 |
| 明暗棋子身份规则 | 否 |
| 红黑身份池 | 否 |
| 走棋合法性检查 | 否（`TryMove` 未改） |
| 吃子账本 | 否 |
| 历史局面重建 | 否（沿用 `RebuildHistoricalPosition`） |
| 输入重复发送保护 | 否（票据状态机未放宽） |
| 连续性恢复规则 | 否（`JieqiContinuity` 未改） |
| 自动重新定位规则 | 是：新增有界自动重试（上限 2 次） |

新增的 `SubmittedMoveLanded` **不批准任何身份**——它只回答“这条路径是否唯一”。
身份仍必须由独立来源（OCR 融合或人工）批准，`reveal-unapproved` 规则没有被放宽：
`ThePairMatchesOnlyWithAnIndependentApproval` 明确断言未批准时匹配器拒绝。

---

# D. 交付信息

## 提交

| 阶段 | Commit |
| --- | --- |
| 第一阶段 | `6bf86fb` fix(jieqi): settle a submitted move from the board, not from the last-move marker |
| 第二阶段 | `cb8ace7` perf(jieqi): one 30 s turn clock for every stage, and real stage timings |

分支：`research/jieqi-auto-takeover-reliability`，已推送（`7df1795..cb8ace7`）。

## 构建

- 本地 Release：`dist/stage2-windows/PaddiChess-Windows-x64/Paddi象棋.exe`
- 压缩包：`dist/stage2-windows/PaddiChess-Windows-x64-stage2.zip`（282,594,870 字节）
- SHA256：`8febeae2d79779545e647ed7f924628ebb882ee96473b5d024f1fc0f2b489e53`
- 包内含 `Engine/AB-JChess/*`、`Assets/Ocr/ch_PP-OCRv5_rec_mobile.onnx`、`Native/PaddiRules.exe`
- Web16 ONNX 按既定规则不随包（本地运行时资产）

## GitHub Actions

- Run：https://github.com/schema12/PaddiChess/actions/runs/49092455736
- 分支 `research/jieqi-auto-takeover-reliability`，`build_type=jieqi-test`

## 测试

| 范围 | 结果 |
| --- | --- |
| 非连续揭棋 | **276 通过 / 0 失败 / 3 跳过**（279） |
| 连续接管 | **24 通过 / 4 失败**（28） |
| 第一阶段新增 | `JieqiSubmittedMoveConfirmationTests` 7/7 |
| 第二阶段新增 | `JieqiTurnBudgetTests` 7/7 |

连续接管的 4 项失败与基线 `7df1795` 同源（夹具不演化棋盘、`OnMove` 硬编码 `'P'`、
15 手历史已终局、发送前闪烁超时的产品决策），**本轮没有删除、跳过或放宽任何一项，
也没有任何一项从通过变成失败**。

## 新增性能日志位置

`%AppData%/PaddiChess/jieqi-history/*.jsonl`，事件名：
`turn-budget`、`engine-budget`、`engine-search`、`send-preflight`（含 `preflightMs`）、
`turn-total`、`continuity-confirmed`、`stage-timing`。

## 尚未解决 / 需要说明

1. **`g5e6` 的原始棋形仍无法用当前引擎重放**。日志第 3 局重放出的局面里 `g5` 是暗马、
   `e6` 为空，`g5e6` 在引擎中是非法落点（实际落到 `e4`）。这说明网页执行了一步
   当前规则判定为非法的着法，属于**独立问题**，不在本轮两个修复范围内，也没有被掩盖。
   本轮的 `ASubmissionWithNoMarkerAtAllIsStillProvenByTheBoard` 用 `e4e5` 的已验证数据
   覆盖“无标记”形态。
2. **性能数据尚未实测**。本轮只建立了预算机制与计时日志，没有真实对局样本，
   因此没有 p50/p95/最大值。需要一次实战采集后才能给出统计。
3. **连续接管夹具的 4 项失败仍会掩盖真实回归**。建议下一阶段专门修夹具，优先用真实截图回放。
4. **`RevealIdentityGrace = 5 s` 保持原值**。若要按剩余预算收紧，需要先证明动画时长分布，
   否则会把“还没看清”变成“放弃”。
