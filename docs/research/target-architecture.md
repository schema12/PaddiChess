# 揭棋自动接管目标架构

本文件描述"识别可以有不确定性，但可信局面不能有未经验证的猜测；自动操作可以失败，但不能因为失败而污染局面或重复执行"的目标状态机。现有 PaddiChess 已具备大部分组件，目标架构强调**边界与证据流**，不是重写。

---

## 1. 五层数据模型

```text
RawObservation        一帧截图 + 几何 + 时间 + 帧身份
      │  (Web16/OCR/差分)
      ▼
SquareEvidence        每格：空/暗/明身份分布 + OCR + 运动/遮挡 + 置信
      │  (规则生成候选)
      ▼
CandidatePosition     上一可信局面的合法后继（含揭示身份候选）
      │  (整盘证据评分 + 歧义拒绝)
      ▼
ConfirmedPosition     已提交的 JieqiGame + 棋谱 + 身份池 + 消费标记
      ▲
      │  (操作事务)
PendingMove           已发送、等待网页确认的着法（票据身份）
```

### 1.1 RawObservation

- 必须携带 `FrameId`、`SessionId`、`GameEpoch`、`RecoveryEpoch`、截图 SHA256、窗口身份（HWND+PID）、几何（含 `RedAtTop`）、采样时间。
- 禁止跨帧复用：同一 SHA256 才能复用读取结果；几何/窗口身份变化必须重新定位。

### 1.2 SquareEvidence

每格至少保存：

- `Empty / Dark / Revealed` 三类概率（揭棋专属，不能只有 16 类 argmax）；
- 明子身份分布（Top-N）、OCR 文本/置信/阵营/有效性；
- 运动强度、遮挡/高亮比例；
- 该格是否属于"变化端点"（差分权重更高）。

**关键**：暗子是独立状态，不是"某个具体棋子读错"。`x` 的阵营仅由本方起始格规则唯一确定；歧义格必须留空 + uncertain + rejected，不能猜。

### 1.3 CandidatePosition

候选来自：

1. 上一 `ConfirmedPosition` 的 `same`；
2. 全部合法一手（含暗子翻开的身份候选，身份从目标格实际读取）；
3. 若存在 `PendingMove`：其 `expected` 局面 + 对手一步合法应手。

每个候选用整盘证据评分：变化端点权重更高，遮挡/运动衰减，暗子未知身份不强行填。评分差距 `margin` 不足或并列最优 → 拒绝，不更新可信局面。

### 1.4 ConfirmedPosition

- 只能由"候选通过整盘规则验证 + 身份池记账 + 帧证据绑定"产生；
- 人工校正/当前帧重建是显式权威覆盖，必须记录来源帧与理由，不能伪装成自动推断；
- 每次提交递增 `Ply`，并写入逻辑基线（可重放）。

### 1.5 PendingMove（操作事务）

目标结构：

```csharp
sealed record JieqiInputTicket(
    long Id, long Generation, string Move, string BeforeFen, string ExpectedFen,
    BoardCalibration Geometry, TimeSpan SentAt, int SourceFrameId);
```

- `Generation` 在 New Game / Stop / Relocate / 恢复时递增；
- 同一时刻最多一个 `Pending`；
- 重发/补发前必须 `ticket.Generation == current` 且独立读取证明 `BeforeFen` 或 `ExpectedFen`；
- 网页确认（棋盘到达 `ExpectedFen` 或合法后继）才 `Commit`；
- 超时只进入 `Uncertain/PausedVerification`，**永不自动重发整步**；
- 恢复证据（Ticket）跨越暂停/重定位仍保留，直到棋盘证明或人工清除。

---

## 2. 状态机

```text
                 ┌──────────────┐
                 │    Idle      │
                 └──────┬───────┘
                        │ Connect / NewGame
                        ▼
                 ┌──────────────┐
        ┌───────▶│  Connected   │◀──────────┐
        │        └──────┬───────┘           │
        │               │ Start             │ Relocate success
        │               ▼                   │
        │        ┌──────────────┐           │
        │        │  Observing   │───────────┘
        │        └──┬────┬───┬──┘
        │           │    │   │ 我方回合
        │  画面变化 │    │   ▼
        │           │    │ ┌──────────┐
        │           │    │ │ Thinking │
        │           │    │ └────┬─────┘
        │           │    │      │ 发送
        │           │    │      ▼
        │           │    │ ┌──────────────┐
        │           │    └▶│ InputPending │
        │           │      └──┬────┬──────┘
        │           │         │    │ 超时/无法证明
        │           │         │    ▼
        │           │         │ ┌──────────────────┐
        │           │         │ │ PausedVerification│
        │           │         │ └────────┬─────────┘
        │           │         │          │ 校正/重试/Relocate
        │           │         │          └──────────▶ Observing
        │           │         │ 确认
        │           │         ▼
        │           │      Commit ──▶ Observing
        │           │
        │   身份不明/画面不静
        │           ▼
        │   ┌──────────────────┐
        └───│ PausedAmbiguity  │
            └──────────────────┘

终局：Observing/InputPending → Finished（引擎 0000 + 本地 Result 双确认）
```

### 2.1 New Game

- 创建新 `GameEpoch`，清除旧 baseline/persistence/orientation；
- 标准开局：直接采用固定初始 FEN，不做全盘识别；
- 已走首手：只允许"从标准开局唯一恢复一手"，否则转中局重建；
- 任何失败都不得把初始 FEN 强加到非初始画面。

### 2.2 Stop

- 取消循环、等待退出、释放引擎；
- 不自动重连；旧票据保留但 generation 失效。

### 2.3 Relocate

**两阶段**：

1. **验证阶段**（旧会话仍存活、仍可暂停/校正）：
   - 重新枚举窗口，按 HWND+PID 刷新几何；
   - 截图 + 定位 + 稳定等待；
   - 双方向独立识别与评分；
   - 与保存逻辑基线做连续性证明（Unchanged/SinglePly/MultiPlyUnique）。
2. **替换阶段**（仅在验证成功后）：
   - 停止旧循环并 Unbind；
   - 建立新会话；
   - 失败则保留旧会话并显式 `PausedVerification`，提示"可校正或重试"。

**禁止**：先 Unbind 再验证；方向盲目复用；连续性失败时把当前误读直接固化为新根而不记录来源。

### 2.4 Pause

- 暂停只停止发送，不修改已确认局面；
- 待确认票据保留；
- 恢复时先证明网页状态，再决定"票据已完成/需补发终点/需人工"。

---

## 3. 方向判定目标流程

```text
候选方向 = {RedAtTop=false, RedAtTop=true}
for each direction:
    read = Web16(pixels, geometry with RedAtTop=direction)
    score = 结构（将帅宫区）
          + 低置信格数
          + 误差
          + 与保存局面的连续性（若可证明）
旧方向仅作平票 tie-break
若两个方向都无完整将帅：
    不替换会话；显式 PausedVerification；提示人工确认方向
```

这条流程直接对应 20261211-124804 中两次 relocate 都读成"缺少明置的帅/将"的问题：几何未漂移，方向/读取失效，却没有任何反方向尝试。

---

## 4. 跨帧身份证据目标流程

```text
TrackUnresolved(第一次看到待确认格):
    evidence = freeze(
        FrameId, ReadId, MoveStepId, GameEpoch, RecoveryEpoch,
        ScreenshotSha256,
        SourceFen/SourcePool/SourceRedToMove,
        Route, PendingMove,
        per-cell: ReadPiece, OCR(text,confidence,note),
                  model Top5, fused identity/score/reason,
        OcrRawTrace (Deep only),
        FusionTraces, MatcherTraces)
    persist to reveal-evidence.json + history

玩家确认时:
    用 evidence 证明"确认的是哪一帧、哪一步、哪个候选"
    再用新截图证明当前网页状态
    两者都通过才 Commit；否则 ManualResync
```

**目的**：区分"模型稳定读错"与"该帧图像异常"；让事后复核能看到原始 Top5/OCR，而不是只剩最终结论。

---

## 5. 诊断目标

每个诊断包必须自描述：

```text
manifest.json
  RunId, DiagnosticId, Time, AppVersion, ModelSha256
  GameEpoch, RecoveryEpoch, FrameId, ReadId, MoveStepId
  EvidenceChain, Ply, CurrentFen, StartFen, MoveTokens, RedToMove
  Calibration, Window, Screenshot, ScreenshotError
  Files[]  ← 只列实际存在文件
window-capture.png       原始截图（不重编码）
model-output.json        90 格 argmax + 全分布 + ValidateBoard 问题
reveal-evidence.json     跨帧身份证据（按需）
ocr-raw-trace.json       OCR 原始变体（Deep）
fusion-trace.json        每格模型/OCR/融合链（Detailed/Deep）
matcher-trace.json       每条候选线的规则解释与拒绝原因（Detailed/Deep）
exception.txt            仅异常时
```

**判定失败的分类字段**（建议加入）：

```text
FailureKind:
  CaptureInvalid | GeometryInvalid | OrientationAmbiguous |
  ReadLowConfidence | ReadStructurallyInvalid |
  NoLegalSuccessor | AmbiguousSuccessor | PoolMismatch |
  InputNotConfirmed | StaleEvidence | BudgetExhausted
```

这样日志能直接回答"是图像、几何、模型、规则、状态提交还是操作失败"。

---

## 6. 与现有代码的映射

| 目标组件 | 现有实现 | 差距 |
| --- | --- | --- |
| RawObservation | `BoardObservation` + `ExternalFrame` | 缺截图 SHA256、窗口身份快照（已在 evidence 部分补） |
| SquareEvidence | `JieqiRead.ClassProbabilities` + `CellFusionTrace` | 没有独立 Dark 概率；Top5 仅在诊断 |
| CandidatePosition | `LinesTo`/`MatchLockedRoute`/`PlanUnresolved` | `ResolvePair` 同格缺陷（已修）；连续性剪枝（已修） |
| ConfirmedPosition | `JieqiGame` + `JieqiLogicalBaseline` | 人工重建缺来源证据 |
| PendingMove | `_pendingBaseMove/_pendingSentAt` | 无 Ticket id/generation |
| 两阶段 Relocate | 已改为 deferred detach | 双方向评分、失败暂停提示未完成 |
| 诊断 | `JieqiDiagnosticSink` + bundle | manifest 已修；OCR trace 未接线；FailureKind 未统一 |

---

## 7. 实施顺序（剩余）

1. **P1-1 双方向独立评分**：在 `ConnectJieqiExternalAsync` 的 relocate 分支读取两个方向，用结构+置信+连续性评分，旧方向 tie-break；两方向都失败则保留旧会话并 `PausedVerification`。
2. **P1-2 输入票据 + generation**：替换 `_pendingBaseMove` 字符串为 `JieqiInputTicket`，New Game/Stop/Relocate/恢复递增 generation；所有重发判定加 generation。
3. **P1-3 Deep OCR trace 接线**：`StartJieqiSessionAsync` 传 `tracedGlyphReader`。
4. **P2-3 失败暂停提示**：relocate 失败分支显式 `SetPhase(PausedVerification, ...)` 并保留旧会话。
5. 用真实日志回放三组场景：正常连续、快速连走、Relocate 后恢复；输出原始截图/识别/候选/最终状态。

---

## 8. 非目标

- 不更换 Web16 模型、不训练、不改 SHA256；
- 不改普通象棋模式；
- 不把普通象棋规则校验直接用于揭棋；
- 不为通过单一案例放宽合法性检查或身份池；
- 不引入大型依赖。
