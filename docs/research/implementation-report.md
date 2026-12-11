# 揭棋自动接管可靠性研究：实施报告

基线：`f5733a2`（`feature/jieqi-external-takeover` 正式基线）
研究分支：`research/jieqi-auto-takeover-reliability`
隔离 worktree：`F:/work-ai/zcode/PaddiChess-research`（原工作区未改动）

---

## 1. 实际修改

### 1.1 `PaddiChess/External/JieqiBoardTracker.cs` — `ResolvePair`

**问题**：基线无条件拒绝 `second.To == first.To`，合法"明子到达后被同格吃回"不可证明。

**修改**：按第一步是否暗子区分。

```csharp
var darkFirst = JieqiGame.IsDark(firstMover);
var sameTo = second.To == first.To;
if (darkFirst && sameTo)
{
    // The first mover turned up on first.To and was taken there in the same settled
    // frame. Neither its reveal nor the capture event is observable; return null.
    return null;
}
char? firstReveal = darkFirst ? board[first.To.Rank, first.To.File] : null;
if (!replay.TryMove(first.From, first.To, firstReveal, null, out var a)) return null;
var secondMover = replay.Board[second.From.Rank, second.From.File];
char? secondReveal = JieqiGame.IsDark(secondMover) ? board[second.To.Rank, second.To.File] : null;
var victimAtTarget = replay.Board[second.To.Rank, second.To.File];
char? captured = sameTo && JieqiGame.IsDark(victimAtTarget) ? board[second.To.Rank, second.To.File] : null;
if (replay.TryMove(second.From, second.To, secondReveal, captured, out var b))
{
    if (SameBoard(replay.Board, board)) line = [a, b];
    replay.Undo();
}
replay.Undo();
```

**解决**：现实现场 `c5g5` + `g4g5` 可被证明；暗子同格被吃仍拒绝（不猜 reveal）。

**验证**：`PaddiChess.Tests/JieqiFieldRecaptureRegressionTests.cs`，使用真实 Ply-29 FEN：
`A1x1kx2x/9/2p1p1n2/4x4/a1r3R1b/1r2P1P2/9/4C3B/9/1C1XKXXB1 b R1A1P2N1c2p2n1b1 2 15`

### 1.2 `PaddiChess/External/JieqiContinuity.cs` — `CanStillReach`

**问题**：基线只统计"当前有子、目标为空"的格数，4 层搜索分支几乎全部存活；真实日志 `explored=4097` 预算耗尽。

**修改**：

```csharp
private static bool CanStillReach(char[,] board, char[,] observed, int remaining)
{
    var differences = 0;
    for (var r = 0; r < 10; r++)
    for (var f = 0; f < 9; f++)
        if (board[r, f] != observed[r, f] && ++differences > remaining * 2) return false;
    return true;
}
```

**原理**：一手最多改变 2 格（起点清空、终点落子），差异格数 > 2×剩余手数必然不可达。纯剪枝，不改变判定。

**验证**：`JieqiFieldContinuityRegressionTests` 证明真实 Ply-29 两步链在预算内、`Path="c5g5 g4g5"`、`Explored < 4096`。

### 1.3 `PaddiChess/Sessions/JieqiRevealEvidence.cs`（新增）

冻结一帧的身份证据：`SessionId/FrameId/ReadId/MoveStepId/GameEpoch/RecoveryEpoch/截图 SHA256/SourceFen/SourcePool/行棋方/Route/PendingMove/每格 ReadPiece+OCR+Top5+融合结果/OCR trace/融合 trace/matcher trace`。

**解决**：`BeginFrameEvidence` 每帧清空 trace，玩家数秒后确认时原帧依据已丢失；现在可以回答"这个确认对应哪一帧、哪一步、哪些候选"。

### 1.4 `PaddiChess/Sessions/JieqiTakeoverSession.cs`

- `TrackUnresolved` 末尾生成 `_revealEvidence = BuildRevealEvidence(...)`；
- `WriteBundleAsync` 的 `Files[]` 改为只列实际写入文件，加入 `MoveStepId`，新增 `reveal-evidence.json`；
- 新增 `PauseForVerification(string)` 公共入口，供重新定位失败时显式暂停旧会话。

### 1.5 `PaddiChess/Sessions/JieqiOrientationPolicy.cs`

新增 `HasCanonicalKings(char[,] board)`：黑将恰一枚且在上三横、红帅恰一枚且在下三横。用于重新定位双方向评分。

### 1.6 `PaddiChess/Views/MainWindow.ExternalJieqi.cs`

- **两阶段替换**：`ConnectJieqiExternalAsync` 不再在验证前 `StopJieqiAsync()+UnbindJieqiSession()`；新增 `DetachJieqiForReplacementAsync()`，仅在 `StartJieqiSessionAsync` / `ResumeFromContinuityAsync` 建成替代会话时调用。
- **连续性失败不再提前清盘**：`ClearJieqiBaseline/ClearJieqiPersistence` 移到新会话保存之后（`clearSupersededState` 参数）。
- **双方向独立评分**：新增 `ChooseRelocationOrientationAsync`，re-locate 时对 `RedAtTop=false/true` 各读一次，按将帅结构 + 低置信数 + 误差 + 连续性评分，旧方向只作 tie-break；两方向都无完整将帅返回 null。
- **显式失败暂停**：方向不可证明时调用 `PauseForVerification`，保留旧会话与校正入口。
- 修正基线源码中的裸 NUL 字符（`RevealedIdentity == '\0'`）。

### 1.7 新增测试

- `PaddiChess.Tests/JieqiFieldRecaptureRegressionTests.cs`：真实 Ply-29 两步回收。
- `PaddiChess.Tests/JieqiFieldContinuityRegressionTests.cs`：真实 Ply-29 连续性预算内证明；真实误读帧的双红帅结构记录。
- `PaddiChess.Tests/JieqiReliabilityResearchTests.cs`：证据哈希/帧谱系/Top5；将帅结构；方向记忆作用域。

---

## 2. 验证结果

### 2.1 构建

```text
dotnet build PaddiChess/PaddiChess.csproj -c Release
已成功生成。0 个警告，0 个错误。
```

### 2.2 Jieqi 回归（排除基线即不稳定的 continuous 类）

```text
dotnet test --filter "FullyQualifiedName~Jieqi&FullyQualifiedName!~JieqiContinuousTakeoverTests"
已通过! 失败: 0，通过: 235，已跳过: 3，总计: 238
```

### 2.3 连续接管类（如实报告）

27 项中 18 通过、9 失败。9 项与基线完全同一组（超时/重复点击/稳定时长预期），研究分支未新增失败，也未删除或跳过这些测试。它们属于既有不稳定项，需要真实网页时序或测试夹具修复，不适合在本次可靠性研究里用放宽断言的方式"变绿"。

### 2.4 真实日志回放

| 场景 | 证据 | 结果 |
| --- | --- | --- |
| Ply-29 同格回收 | 真实 FEN + `c5g5`/`g4g5` | 修复前 `LinesTo` 返回空；修复后有唯一两步线 |
| Ply-29 连续性 | 保存局面 + 合法两步结果 | 修复前预算耗尽；修复后 `Explored < 4096` 且 `Path=c5g5 g4g5` |
| 真实误读帧 | `A1x1kx2x/.../4C3K/...` | 记录到"双红帅"结构错误，属于读取失败而非连续性失败 |
| 诊断 manifest | 真实 `20261211-124804` bundle | 声明 6 文件/实际 3 文件；研究分支改为动态 Files[] |

---

## 3. 未解决的问题

1. **P1-2 操作票据 + 代际**：当前仍是 `_pendingBaseMove` 字符串 + 时间戳；Relocate/恢复没有形式化 generation 校验。建议下一步实现 `JieqiInputTicket(Id, Generation, Move, BeforeFen, ExpectedFen, SentAt)`。
2. **P1-3 Deep OCR trace 未接线**：`StartJieqiSessionAsync` 未传 `tracedGlyphReader`，生产 Deep 包的 `ocr-raw-trace.json` 仍可能缺失；manifest 现在不会虚报，但诊断信息不完整。
3. **重新定位的连续性评分成本**：双方向各做一次 Web16 读取 + 连续性搜索，re-locate 延迟增加；目前只在 `baseline is not null` 时启用。若实测偏慢，可先做便宜的 `LinesTo` 预筛，再对候选做完整连续性。
4. **真实网页实战未验证**：本次没有用户的运行环境，所有结论是源码 + 单元/回放测试层面；下一阶段需要用户用真实对局验证 `c5g5`/`g4g5` 与两次 relocate 场景。
5. **终局/投降/新局的状态转换**：本次审计确认终局有引擎 `0000` 双确认、Stop 会等待循环退出；但"投降后旧状态残留"未在真实日志中找到可复现证据，未做改动。

---

## 4. 下一阶段最值得实施的工作

1. `JieqiInputTicket` + generation：把"已发送不重发"从时序约定升级为可证明的事务身份。
2. 生产 Deep OCR trace 接线：让每个诊断包都能解释"模型 vs OCR"冲突。
3. 用真实截图回放三组场景（正常连续、快速连走、Relocate 后恢复），输出原始截图/识别/候选/最终状态/拒绝原因。
4. 若用户提供新的实战日志，优先复核：`ResolvePair` 同格回收是否覆盖所有合法变体（如炮/马/兵的复合吃回）、双方向评分的延迟是否可接受。

---

## 5. 模型与分支完整性

- Web16 模型 `PaddiChess/Assets/Recognition/web16/jieqi_web16_stage2.onnx` SHA256：
  `618277a3feaf9cbf8869878774c589374bc1b3047f818ca35e013bd8904e148a`（与基线 `SHA256.json` 一致，未修改）。
- 未修改 `main`，未修改其他功能分支，未 force push。
- 原工作区 `F:/work-ai/zcode/PaddiChess-plus` 的未提交修改未被覆盖；研究全部在独立 worktree 完成。
