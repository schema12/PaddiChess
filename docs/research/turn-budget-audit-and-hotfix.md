# 30 秒预算独立审计与热修复

审计对象：`research/jieqi-auto-takeover-reliability` @ `f9f35d3`（`cb8ace7` 的预算实现）
热修复提交：`6a86e16`
Windows 构建：GitHub Actions Run `49101045967`（成功）

---

## A. 独立审计结论

| 审计项目 | 结论 | 代码证据 | 实际影响 |
| --- | --- | --- | --- |
| Stopwatch 是否启动 | **确认存在** | `JieqiTurnBudget.cs:34` `private readonly Stopwatch _clock = new();`，`Begin()` 只读 `_clock.Elapsed`，全类无 `Start()` | 预算恒定 30 s，永不递减 |
| Budget 起点是否过晚 | **部分成立** | `JieqiTakeoverSession.cs:1080` 截图 → `:1101` 读帧 → `:1110` 稳定观测 → `:1113` `ObserveAsync`（含整盘识别）→ `:1296` 才 `Begin()` | 识别耗时全部不计入己方 30 s |
| 自动恢复是否重置预算 | **确认存在** | 每处恢复都 `new JieqiTakeoverSession`（`MainWindow.ExternalJieqi.cs:1287`、`:1345`），`_budget` 是实例字段 `new()` | 恢复后重新获得 30 s |
| Remaining 与 elapsed 比较 | **确认存在** | `JieqiTakeoverSession.cs:1200` `_clock.Elapsed - _pendingSentAt > waitLimit`，其中 `waitLimit = _budget.Remaining` | 剩余一半预算时就判超时 |
| 画面稳定等待旁路 | **部分成立** | `:1350` `_stability.TimedOut(_clock.Elapsed)` 用的是 `JieqiFrameStability.UnsettledLimit = 5 s`，与预算无关 | 剩 2 s 仍可能等满 5 s |
| 暗子身份等待 | **部分成立** | `:1142` `_clock.Elapsed - open.Since >= RevealIdentityGrace`（5 s），不查预算 | 预算启动前已可等满 5 s |
| 输入后确认等待 | **确认存在** | 同「Remaining 与 elapsed 比较」 | 见下 |
| 引擎搜索截止 | **确认存在** | `JieqiEngineClient.cs:74` `Math.Max(45, MoveTimeMs/1000 + 25)` 秒 | 引擎超时与 30 s 预算无关 |
| EngineFloor 语义 | **确认存在** | `JieqiTurnBudget.cs:102` `return usable < EngineFloor ? usable : usable;`；调用方 `:1298` 比较 200 ms | Floor 完全无效，且 200 ms ≠ 2 s |
| turn-total 日志完整性 | **部分成立** | `:2547` 仅在 `Commit` 内记录 | 暂停/超时回合无最终预算日志 |

### A.1 Stopwatch 是否启动 —— 独立实测

不读代码猜，直接跑一个引用项目源文件的临时程序：

```
before Begin: running=False remaining=30.000s
t=0.0s  elapsed=0.000s remaining=30.000s exhausted=False
t=1.0s  elapsed=0.000s remaining=30.000s
t=3.0s  elapsed=0.000s remaining=30.000s allow(20s)=20.000s engineShare=8.000s
t=5.0s  elapsed=0.000s remaining=30.000s
```

等待 5 秒后 `elapsed` 仍为 `0.000s`。**`cb8ace7` 交付的 30 秒预算是一个不会递减的静态数值。**

现有 `JieqiTurnBudgetTests` 为何没发现：全部 7 项都只断言常量运算（`Allow` 的夹紧、
`EngineShare` 与 `EngineCeiling` 的关系），唯一涉及时间的 `Thread.Sleep(80)` 断言的是
`EngineShare() < 8s`——这个结果来自 `12s - 6s = 6s`，与时间流逝无关。
**一个从不等待的时钟测试，无法失败。**

### A.2 Remaining 与 elapsed 的坐标错误（推导）

设回合已进行 `t` 秒，输入在 `t_s` 时刻发出。原条件：

```
elapsed_since_send > remaining   →   (t - t_s) > (30 - t)
```

解得 `t > (30 + t_s) / 2`。若 `t_s = 5`，则在 `t = 17.5` 秒就判超时——**还剩 12.5 秒**。
两个量一个以「发送」为原点，一个以「回合开始」为原点，减法本身没有意义。

### A.3 已证明不成立的疑点

| 疑点 | 结论 | 理由 |
| --- | --- | --- |
| 会话主时钟也不走 | 不成立 | `JieqiTakeoverSession.cs:53` 是 `Stopwatch.StartNew()`，实测正常 |
| `Begin()` 有外部启动路径 | 不成立 | `_clock` 是 private，全项目无 `Start()`/`StartNew()` 作用于它 |
| 多个预算对象混用 | 不成立 | 只有 `JieqiTakeoverSession._budget` 一处实例化，无静态共享 |

---

## B. 修复及验证结果

### B.1 时钟不运行 → 进程级单调时间轴

**修复前**：`Elapsed` 恒为 0。
**根因**：`Stopwatch` 未 `Start()`。
**修复后**：改为静态 epoch + `Stopwatch.GetTimestamp()`：

```csharp
private static readonly long Epoch = Stopwatch.GetTimestamp();
private static readonly double TicksPerSecond = Stopwatch.Frequency;
private static TimeSpan Clock => TimeSpan.FromSeconds(
    (Stopwatch.GetTimestamp() - Epoch) / TicksPerSecond);
```

选择静态 epoch 而非实例 `Stopwatch`，是因为**跨对象传递**需要同一坐标（见 B.2）。
第一版修复用实例 `Stopwatch` 时，`Adopt` 打印出 `elapsed=-0.00s`——新对象自己的计时器
还没走到旧对象的 anchor，这正是两个独立原点造成的。

**实测验证**（同一临时程序）：

```
t=0.0  elapsed=0.000 remaining=30.000
t=1.0  elapsed=1.009 remaining=28.991
t=5.0  elapsed=5.011 remaining=24.989 engineShare=8.00
```

### B.2 自动恢复重置预算 → `InheritedBudget` + `Adopt`

**修复前**：`new JieqiTakeoverSession` 得到全新 `_budget`。
**修复后**：

```csharp
public JieqiTurnBudget? InheritedBudget { get; init; }
// ConnectAsync:
if (!newGame && InheritedBudget is { Running: true } inherited) _budget.Adopt(inherited);
```

View 侧在自动恢复时传 `carriedBudget: session.TurnBudget`，两处 session 构造都带
`{ InheritedBudget = carriedBudget }`。`newGame` 路径不受影响——只有真正的新对局才重新计时。

**实测**：

```
original:  elapsed=5.01 remaining=24.99
adopted:   elapsed=5.01 remaining=24.99 basis=audit
```

### B.3 跨坐标比较 → 绝对截止时间

新增 `Deadline` / `Now` / `DeadlineFor` / `DeadlineForSince` / `Past`。
阶段自身上限与回合截止时间都变成**同一时间轴上的绝对时刻**，取较早者。

输入确认改为：

```csharp
var sentDeadline = _budget.Running
    ? _budget.DeadlineForSince(_clock.Elapsed - _pendingSentAt, PendingInputLimit)
    : _pendingSentAt + PendingInputLimit;
if (_budget.Past(sentDeadline) || _budget.Exhausted)
```

`DeadlineForSince` 存在的原因：`_pendingSentAt` 由会话自己的 stopwatch 打戳，与预算的
静态 epoch 不同源。直接相加会错，所以先把「已经等了多久」换算到预算时间轴。

### B.4 起点过晚 → 回溯到截图时刻

`StepAsync` 入口记录 `frameCapturedAt`，`Begin` 时回退：

```csharp
var capturedAgo = _clock.Elapsed - frameCapturedAt;
_budget.Begin(..., startedAt: _budget.Now - capturedAgo);
```

`Begin` 内部做了夹紧：不能晚于现在（未来时刻），也不能早于「现在 - 预算上限」
（否则一个报告了一小时前工作的时钟会让回合一开局就已耗尽）。

### B.5 EngineFloor 语义

**修复前**：`usable < EngineFloor ? usable : usable` 两分支相同；调用方用 200 ms。
**修复后**：
- `EngineFloor` 明确定义为**停止阈值**（`CanSearch`），不是把短预算补足到 2 s；
- 调用方改用 `!_budget.CanSearch`；
- 秒数转换由 `Math.Ceiling` 改为向下取整，避免 1.2 s 份额派出 2 s 搜索。

### B.6 turn-total 只在 Commit → 暂停也记录

```csharp
if (phase is JieqiPhase.PausedAmbiguity or JieqiPhase.PausedVerification)
{
    if (_budget.Running)
    {
        Log("turn-total", $"turn={_turnId} paused={phase} {_budget.Describe()}");
        _budget.End();
    }
    ...
}
```

### B.7 新增测试（16 项，全部基于真实时间）

`PaddiChess.Tests/JieqiTurnBudgetTests.cs`，原 7 项替换为 16 项：

| 类别 | 测试 |
| --- | --- |
| 时钟真实运行 | `ElapsedGrowsAndRemainingShrinksWithRealTime`（等 3 s，断言两段增量）<br>`RemainingReachesZeroAndTheTurnBecomesExhausted` |
| 幂等与重开 | `ASecondBeginDoesNotRestartTheTurn`、`EndThenBeginStartsAFreshTurn` |
| 起点 | `ABackdatedAnchorCountsTheTimeAlreadySpent`、`ABackdatedAnchorCannotPredateTheWholeTurn` |
| 跨 session | `AReplacementSessionInheritsTheTurnInsteadOfRestartingIt`、`AdoptingAnIdleBudgetLeavesTheReplacementIdle` |
| 绝对截止 | `AStagesDeadlineIsTheEarlierOfItsOwnLimitAndTheTurnDeadline`、`AReserveIsSubtractedFromTheTurnDeadline`、`AStageStampedOnAnotherClockIsRebasedOntoTheTurnTimeline` |
| 引擎份额 | `TheEngineShareLeavesRoomForInputAndConfirmation`、`TheEngineShareShrinksAsTheTurnIsSpent`、`AShortTurnIsNotPaddedUpToTheEngineFloor`、`AHealthyTurnAllowsASearch` |
| 空闲 | `AnIdleBudgetNeverRestrictsAStage` |

### B.8 测试与构建

| 范围 | 结果 |
| --- | --- |
| 预算测试（真实时间） | **16 / 16** |
| 非连续揭棋 | **285 通过 / 0 失败 / 3 跳过**（288） |
| 连续接管 | **24 / 28**（4 项既有夹具失败，无新增） |
| 第一阶段确认/账本/闸门 | **19 / 19**（未被破坏） |
| 发布审计 | 0 findings |
| Windows x64 本地构建 | 成功 |
| GitHub Actions | [Run 49101045967](https://github.com/schema12/PaddiChess/actions/runs/49101045967) 成功 |

### B.9 明确保持原样的疑点

- **`RevealIdentityGrace = 5 s` 未接入预算**。它等待的是「动画/模型/OCR 需要多久」，
  压缩会把「还没看清」变成「放弃」，违反「不为速度牺牲正确性」。审计确认它确实可以
  在预算启动前消耗最多 5 s，但这是有意的产品语义，不是缺陷。
- **`JieqiFrameStability.UnsettledLimit = 5 s` 未改**。它是「画面真的在动」的判据，
  不是己方思考预算的一部分；已在发送路径额外加了 `_budget.Remaining <= EngineFloor`
  的硬停，但底层 5 s 判据本身保持原值。
- **引擎内部超时 `max(45, ...)` 未改**。这是引擎进程的最后防线，不是调度预算；
  真正的预算约束在上层 `ThinkSeconds`。两者职责不同，不应合并。

---

## C. 尚未验证事项

1. **没有采集真实对局的 30 秒预算日志**。本轮验证是单元级（真实时间流逝）+ 本地构建，
   尚未在真实对局中观察 `turn-budget` / `engine-search` / `turn-total` 的实际输出。
2. **没有 p50 / p95 / 最大耗时统计**。缺少真实样本，任何数字都会是编造。
3. **自动重新定位后预算不重置，仅在单元级验证**（`AReplacementSessionInheritsTheTurn…`
   + 独立程序的 `Adopt` 实测），未在真实恢复流程中端到端验证。
4. **暗子身份确认消耗预算，未验证**。`RevealIdentityGrace` 有意不接入预算，其实际
   耗时占比需要真实样本才能判断是否需要重新设计。
5. **引擎真实搜索不会超过分配时间，未验证**。`ThinkSeconds` 向下取整已保证不超过份额，
   但引擎是否严格在该时间内返回，取决于 AB-JChess 对 `go` 限制的执行，本轮未实测。
6. **操作系统调度误差**。`Thread.Sleep` 与 `Stopwatch` 都有毫秒级误差，测试断言全部
   使用区间（如「≥ 0.85 s」）而非精确值。真实对局中的截止时间同样存在这个量级的误差，
   不能宣称零误差。
