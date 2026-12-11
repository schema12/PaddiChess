# PaddiChess 揭棋自动接管：当前架构只读审计

审计基线：分支 `research/jieqi-auto-takeover-reliability`，起点 `f5733a2`（正式基线）。所有行号对应该提交的真实源码；未修改任何被审计代码，除非文末"研究分支改动"明确列出。

---

## 1. 棋盘定位与 90 格坐标映射

`PaddiChess/External/BoardRecognition.cs:7-22`

```csharp
public sealed record BoardCalibration(double Left, double Top, double Right, double Bottom, bool RedAtTop)
{
    public (double X, double Y) Point(Square square)
    {
        var file = RedAtTop ? 8 - square.File : square.File;
        var rank = RedAtTop ? 9 - square.Rank : square.Rank;
        return (Left + file * (Right - Left) / 8, Top + rank * (Bottom - Top) / 9);
    }
```

- 四角是"最外侧交叉点中心"，不是棋盘外框；`RedAtTop` 对 file/rank 做 180° 镜像。
- `Validate`（`:16-22`）要求格距 ≥12px、宽高比 0.65–1.5、四边各留 0.35 格余量。
- 采样：`BoardObservation.Read`（`:105-143`）每格 24×24、半径²≤121 圆形核心，直接读 BGRA/RGBA；`Cells[r*9+f]`。
- 定位：`BoardLocator.Locate` 缩放到 ≤800px，两种对比假设（暗线/彩色），`GridContinuity` 选胜，`FitLines` 加权最小二乘 + 6 轮细分，`Validate` 兜底（`BoardLocator.cs:40-88,261-334`）。
- 方向：`DetectOrientation`（`BoardLocator.cs:16-38`）先用内置皮肤按将帅合法性判定，失败才退回红色像素统计。

**审计结论**：几何层是严格且可校验的；但"方向判定"是独立启发式，失败时返回 null，调用方可能沿用旧方向（见第 7 节）。

---

## 2. Web16 推理与概率输出

`PaddiChess/External/JieqiBoardClassifierWeb16.cs`

- 类别：`.xKABNRCPkabnrcp`（`:28`），`x` 是统一暗子，红黑由起始格规则决定；
- `MinimumConfidence = .80`（`:31`）；
- `Prediction` 同时给出 `Pieces[]`（argmax）、`Confidence[]`（top1 softmax）、`Margins[]`（top1-top2）、`AllProbabilities[][]`（`:62-89`）；
- `Infer`（`:143-176`）：逐格求 max、softmax、top2，`scores[i]=probs[best]/sum`，`allProbabilities[i]` 保留全分布；
- `ReadAsync`（`:91-106`）：`detectOrientation` 时先按原方向推理，若将帅不规范再翻转推理一次，取满足"黑将上三横、红帅下三横"者，否则回退第一次。

`PaddiChess/External/JieqiRecognition.cs:115-168` 的 `MapWeb16`：

- `piece == 'x'` 时用 `JieqiGame.DarkRole(square, red/black)` 唯一确定阵营；歧义/不可能格 → 空格 + uncertain + `RejectedDarks`（`:129-149`）；
- `uncertain` = top1 < 0.80 或非法值（`:126-127,160`）；
- `problem` = `ValidateBoard`：缺明将帅、暗子非起始格、实体超数、一方 >16（`:262-294`）；
- `Error = 1 - 全盘最小置信度`（`:164`）；
- `ClassProbabilities = prediction.AllProbabilities`（`:167`）。

**审计结论**：模型输出是"证据 + 分布"，不是单一事实；揭棋暗子阵营由规则而非视觉决定，这一点是正确的。风险在于"方向"与"将帅缺失"两个上游问题会污染整盘读取。

---

## 3. OCR 补充与模型/OCR 冲突融合

`PaddiChess/External/JieqiRevealIdentity.cs`

```csharp
// log P(class|both) = logit(model) + logit(ocr) - logit(prior).
var logOdds = Math.Log(model / (1 - model)) + Math.Log(ocr / (1 - ocr)) -
              Math.Log(Prior / (1 - Prior));
var boosted = 1 / (1 + Math.Exp(-logOdds));
boosted = Math.Max(boosted, model); // glyph may agree but never weaken the model
```

（`:132-139`，`Prior = 1/16` 于 `:98`）

- 融合是 log-odds，不是置信度求和；
- 其余 15 类按 `scale` 等比缩放（`:141-143`）；
- `FusedAcceptance = Web16.MinimumConfidence = .80`（`:96`）；
- `FusedCandidate` 只以融合分判定，并再校验身份池（`:159-182`）。

`JieqiTakeoverSession.SecondOpinionNames`（`:1445-1479`）：

- 路线锁定 `MoverWasDark` 时阵营由规则固定，字形自称相反则拒绝（`:1458-1463`）；
- 已确认明子不被 OCR 改写（`:1445-1446,1478-1479`）；
- 阵营未定时按融合分差 `redProb > blackProb*1.05` 决定（`:1465-1470`）。

**审计结论**：OCR 只作补充，不能削弱模型；这是正确的。缺口是 OCR trace 在生产 Deep 配置下可能为空（`MainWindow.ExternalJieqi.cs:1241-1245` 未传 `tracedGlyphReader`），导致诊断包无法解释融合来源。

---

## 4. 可信局面与提交路径

`PaddiChess/Sessions/JieqiTakeoverSession.cs`

- `Commit`（`:1773-1856`）：要求 `_identityAnswer` 与当前帧 `ReferenceEquals` 且走法序列一致；逐手 `game.TryMove(...)`；随后 `ValidateIdentityBookkeeping()`；
- 提交失败 → `PausedVerification`，`game.Undo()`，不改棋谱（`:1812-1818`）；
- `AdoptContinuity`（`:220-237`）：用 `JieqiContinuity.Check` 证明过的 `reached` 原子替换 `_game`。

非规则核验的直接替换只有两处，均为人工/纠错路径：

1. `AdoptCorrectedState`（`:753-760`）直接 `LoadFen(jieqiFen)`，人工局面权威；
2. `ApplyManualIdentitiesAsync` 的回退重建（`:2174-2195`）在连续性无法证明时，用当前帧 `currentRead.ToBoard()` 直接 `LoadFen` 构造新根。它只经过 `ValidateBoard`（结构层），无着法合法性核验。

**审计结论**：自动观测回路没有"单次读取直接改可信棋盘"的绕过；人工重建路径是设计允许的权威覆盖，但必须以"当前帧已稳定 + 结构合法"为前提，否则会把一次误读固化成新根。

---

## 5. 路线锁定与合法线匹配

`PaddiChess/External/JieqiRouteLock.cs:20-39`

```csharp
public sealed record JieqiRouteLock(
    Square From, Square To, bool MoverWasDark, bool MoverRed, char MoverRole,
    string GameVersion, string Source)
```

- `JieqiRouteLocker.TryLock`（`:61-108`）：两个独立信号（起点标记 + 像素差分），阈值 `ChangedCell=.03`、`UnchangedCell=.05`；
- 路线只锁几何，身份留待后续（文档注释 `:8-13`）。

`PaddiChess/External/JieqiBoardTracker.cs`

- `MatchLockedRoute`（`:367-447`）：`reveal-unresolved`/`reveal-missing`/`reveal-pool-empty`/`matched-reveal`；
- `LinesTo`（`:352-353`）→ `ResolveLines`（`:460-498`）→ `ResolvePair`（`:503-521`）；
- `MatchRecognizedPosition`（`:277-344`）返回 `Recognized/Moves/Unresolved/Diagnostics/Failure`。

**已证实缺陷（基线）**：`ResolvePair` 无条件 `if (second.To == first.To) return null;`。这会把"明子走到 g5 吃掉红车，红兵立即 g4g5 吃回"这种完全合法的同格回收判为不可证明。真实日志 20261211-124804 的 `c5g5` + `g4g5` 正是此形态。

---

## 6. 连续帧、画面稳定与待确认输入

`PaddiChess/Sessions/JieqiFrameStability.cs` + `BoardChangeConfirmation`

- 稳定计时只在相邻棋盘样本真实不一致时启动；不把 OCR/引擎耗时计入（`JieqiTakeoverSession.cs:896-899`）；
- `JieqiPhase`：`Idle/Connected/Observing/Thinking/InputPending/PausedAmbiguity/PausedVerification/Finished`（`:8-18`）；
- 待确认输入：`_pendingBaseMove`、`_pendingFrom`、`_pendingFrame`、`_pendingSentAt`（`:64-69`）；
- 发送后 1.5s 内不结论；`HasSelectionEvidence` 证明网页已选中起点 → `page-accepted`；`CompleteSelectedMoveAsync` 补发终点；`MaximumRetries` 次（`:1704-1768`）；
- 20s 未确认 → `PausedVerification`，不重发（`:972-978`）。

**审计结论**：已有"已发送不重复"的行为，但身份是字符串 `_pendingBaseMove`，没有形式化的 `Ticket(id, generation, move, expectedFen)`；Relocate/恢复路径也没有一个"操作代际"来判定旧票据是否仍有效。

---

## 7. 方向、重新定位与状态隔离

`PaddiChess/Views/MainWindow.ExternalJieqi.cs`

- `ConnectJieqiExternalAsync`（`:728-1224`）在基线中先 `StopJieqiAsync()` + `UnbindJieqiSession()`（`:753-754`），然后才截图/识别/连续性检查；
- 方向：`sameGame` 时 `JieqiOrientationPolicy.Reuse` 直接沿用旧 `RedAtTop`，否则 `BoardLocator.DetectOrientation`（`:868-876`）；
- 连续性失败 → `ClearJieqiBaseline`/`ClearJieqiPersistence` + `UnbindJieqiSession`（`:1087-1099`），再走中局重建；
- 质量门：`read.Uncertain.Count > 60 || read.Problem is not null` 直接 return（`:1007-1040`）。

**已证实缺陷（基线）**：

1. **两阶段替换缺失**：验证开始前旧会话已被释放。重新定位失败时，页面已 Idle，旧的暂停/校正/重试入口全部消失，违反"失败必须保留旧会话"。
2. **方向盲目复用**：same-game 时直接信任旧 `RedAtTop`；若 Windows 缩放/棋盘位置变化导致方向反转，将帅读缺失后被质量门拒绝，用户只能反复重试。
3. **连续性预算耗尽**：`JieqiContinuity.Check` 的 `CanStillReach` 只统计"多出的棋子"，4 层搜索分支几乎全部存活；真实日志 `explored=4097` 预算耗尽，无法证明一个只差 8 格的合法两步局面。

真实日志证据（`jieqi-20261211-124800-103-...jsonl`）：

```text
12:51:55.615 input-sent | c5g5 输入事件已发送，等待目标窗口响应
12:51:56.571 route-pending | 有 8 个格子同时变化，无法唯一确定落点
12:51:58.323 route-pending | 没有可信的起点标记
12:52:15.696 PausedVerification | 已发送的着法 c5g5 在 20 秒内未得到棋盘确认...
12:52:31.829 continuity | verdict=ManualResyncRequired reason=连续性搜索超出 4096 个局面预算，立即停止。 explored=4097
12:53:23.084 reject | 低置信 6/90, problem=识别结果缺少明置的帅/将。
```

诊断包 `20261211-124804-784-.../interruption-001` 的 manifest 声明 6 个文件，实际只有 `manifest.json`、`model-output.json`、`window-capture.png` 三个；`LastOcrCell=null`，说明生产 Deep 路径没有 OCR trace。

---

## 8. 终局、Stop、New Game

- 终局：`JieqiTakeoverSession.cs:995-1009` 在 `_pendingBaseMove is null` 且 `game.Result != Ongoing` 时请求引擎一次，`0000` 才确认结束；注释明确修复了"对方回合终局未检测"。
- Stop：`MainWindow.ExternalJieqi.cs:265` → `EndJieqiGameAsync()`，`StopJieqiAsync` 等待循环退出并释放引擎。
- New Game：`ConnectJieqiExternalAsync(freshGame: true)` 走 `JieqiOpeningCheck`，标准开局直接采用固定初始 FEN，不做全盘识别（`:879-985`）。

**审计结论**：终局和 Stop 路径基本完整；New Game 的"标准开局免识别"是正确的，但 `freshGame` 与重新定位共用同一方法，状态分支较多，是两阶段替换缺陷的温床。

---

## 9. 历史问题 → 源码证据对照

| 历史问题 | 源码/日志证据 | 性质 |
| --- | --- | --- |
| 重新定位后红相读成红炮 | Web16 `MapWeb16` 依赖 argmax；`ValidateBoard` 只查结构，不查"该格是否可能是相"；方向错误时整盘镜像 | 识别/方向 |
| 旧截图/旧帧污染 | `BeginFrameEvidence` 每帧清 trace（`:436-447`）；但 `_lastFrame`/`_readFrame` 复用仅在像素等价时 | 已修复 |
| OCR 与模型冲突 | log-odds 融合，OCR 不削弱模型（`JieqiRevealIdentity.cs:132-143`） | 已修复 |
| 模型/OCR 都高置信却无候选 | `MatchLockedRoute` 需要整盘 `SameBoard`；一个格误读即拒绝 | 匹配严格性 |
| 暗子翻开阵营不符 | `DarkRole` 只允许本方起始格；非同起始格直接拒绝 | 规则正确 |
| 已发送未确认 | 20s `PausedVerification`，不重发 | 已修复（但无票据） |
| 终局后继续发送 | `_pendingBaseMove is null && Result != Ongoing` + 引擎 `0000` 双确认 | 已修复 |
| 投降/新局旧状态残留 | New Game 走 `freshGame` 固定初始 FEN；但 `_jieqiLastSetup`/orientation 在失败路径可能残留 | 部分 |
| New Game 初始化慢 | 标准开局跳过全盘识别（`:879-985`） | 已修复 |
| Relocate 后控件异常 | 基线先 Unbind 再验证；失败后页面 Idle | **缺陷** |
| 中间是否发生其他走棋 | `JieqiContinuity` BFS；实战预算耗尽 | **缺陷** |

---

## 10. 研究分支已完成的改动（相对 f5733a2）

1. `JieqiBoardTracker.ResolvePair`：允许"明子到达后被同格吃回"，仍拒绝"暗子到达后被同格吃回"（reveal 不可观测）。
2. `JieqiContinuity.CanStillReach`：从"只数多出的棋子"改为"差异格数 ≤ 2×剩余手数"的可采纳下界，避免 4 层搜索无意义爆预算。
3. `JieqiRevealEvidence`：跨帧冻结 FrameId/ReadId/MoveStepId/截图 SHA256/路线/待确认着法/每格 Top5/OCR/融合/matcher；诊断包新增 `reveal-evidence.json`。
4. 诊断 manifest 的 `Files[]` 改为只列实际写入文件，并加入 `MoveStepId`。
5. `MainWindow.ExternalJieqi.cs`：重新定位改为两阶段替换（验证完成前不 detach 旧会话）；`DetachJieqiForReplacementAsync` 只在替换会话建成时调用。
6. 基线源码中的真实 NUL 字符（`RevealedIdentity == '\0'` 被写成裸 NUL）修正为转义。

**尚未修复、留待后续**：重新定位的双方向独立评分（当前仍复用旧方向）、Relocate 失败后的显式暂停提示、操作票据 id/generation、生产 Deep OCR trace 接线。
