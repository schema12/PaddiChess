# 揭棋识别架构调整：`7e29264` 实战问题专项修复
> **研究记录**：本文描述当时的攻关状态，部分表述（如"普通象棋基线"）是历史语境。当前代码已移除普通象棋，以 [工程架构](../architecture.md) 为准。

基线：`7e29264`（分支 `research/jieqi-auto-takeover-reliability`）
日志：用户提供的 `7e29264` 目录（两局 `20261214-102520-204-…` 与 `20261214-103259-127-…`）
模型：未修改，未重训，未更换 ONNX

---

## 1. 当前分支、HEAD 与工作区

- 分支：`research/jieqi-auto-takeover-reliability`
- 审计时 HEAD：`306cf78`（其上是 `7e29264` 的修复与报告）
- 工作区：审计开始时干净；远端 `ls-remote` 与本地 HEAD 一致（`origin/` 跟踪引用陈旧，以 `ls-remote` 为准）
- 本轮未合并 main，未触碰普通象棋、新局规则、身份池约束

## 2. 第一局：黑士被按红仕处理的真实根因

**重放结论（与最初描述不同）**：争议格 `g4` **不是已确认的明子黑士**，而是我方红方暗子 `g3` 走 `g3g4` 后被对方吃掉的落点。

从 `startFen` 与 16 手 history 重放，`g3g4` 前：

```
xxxxkxx1x/9/8p/2x5x/b8/ACB1N1p2/6Xa1/1X2P2X1/9/XX1XKX1XX w ...
g3 = X（红方暗子）   g4 = p（黑卒）   h3 = a（黑士，h7h3a 已确认）
```

诊断截图显示：`g4` 是**黑墨的「士」**，`g3` 与 `h3` 均已空。因此真实走法是：

```
g3g4（红暗子翻开）+ h3xg4（黑士同帧回吃）
```

我用引擎逐一验证：红方暗子**不可能**翻出黑士（`TryMove(g3,g4,'a')` 被拒），`g4` 上的黑士只能来自 `h3`。`g3g4R/C/P/N + h3g4` 四种揭示都能复现屏幕局面——这正是翻开身份不可判定的情形。

**误判机制**：`SecondOpinionNames` 把阵营与棋种混在一起。它先做 `Fuse(glyph, probs, red:true/false)`，再比较：

```
黑方 Fuse = ...  ，红方 Fuse = 0.8603
最终日志："融合 士 97%：红方 86% / 黑方 100%，取红方"
```

而真实代码是：

```csharp
if (redProb > blackProb * 1.05) sides = [true];
else if (blackProb > redProb * 1.05) sides = [false];
// 两者都不满足时 sides 保持 [true,false]，sides.First() => true => 红方
```

**红黑分数接近（相差不到 5%）时无条件落回红方**。两次取色实测都证明 `g4` 是黑墨（63 黑像素 / 4 红像素）。这是真实缺陷：`Route=None` 时不得默认红方。

## 3. 第二局：`f7f0` 后身份没有继承的真实根因

从 history 重放并验证：

```
f7f0 提交后：x1xxk3P/9/1A7/4x3x/6p2/2r5P/X3X1X2/4N4/4P2b1/X1XK1r1Xb
f0 = r（黑车）；诊断包 CurrentFen 与它逐字符相同
```

用 tracker 检查该帧：`recognized=True`，`outcome=unchanged`，`changedCells=0`。即 **f0 的黑车本来就是权威局面的一部分**，并不存在“黑马 58% / 黑车 32%”的身份冲突需要裁决。

真实缺陷是：`f7f0` 虽已由票据与棋谱双重确认，但**已确认着法的落点身份没有被记录为长期状态**。下一帧的模型读数仍把 `f0` 标为 `Unresolved`，`TrackUnresolved` 于是把它重新放进待确认集合，玩家被要求重复猜一个已经确定的棋子。这是 `Unresolved` 生命周期缺陷，不是模型精度问题。

## 4. 三次暂停逐项分析

| 时间/格 | 类型 | 证据 | 修复 |
| --- | --- | --- | --- |
| 10:33:19 a2 | OCR **NoText** | `OcrTraceStatus=executed-no-result`，模型红仕 89% | OCR 状态枚举区分 `NotRun/NoText/InvalidCharacter/Recognized/Error`；诊断显示真实状态 |
| 10:34:49 b9 | OCR **InvalidCharacter** | OCR 输出 `(` 5%，`OcrStatus=executed` | 无效字符不再与“未执行”混为一谈，也不当棋种证据 |
| 10:37:07 f0 | **历史身份未继承** | 读帧与权威局面完全相同，`changedCells=0` | 已确认着法落点写入 `_inherited`；`TrackUnresolved` 排除已继承格 |

## 5. 新的阵营/棋种识别架构

- **阵营 `PieceSide`**：`Unknown / Red / Black`，由 `JieqiSideReader` 只从像素判断。
  - 主判据：墨色极性（红墨暖且饱和、黑墨暗且中性），排除暖色木质。
  - 辅判据：以权威局面已知颜色的棋子样本学出色板，只在主判据模糊时做决胜；色板不能区分双方时拒绝表态。
  - 真实截图验证：32 个明子，**0 错判**，2 个返回 Unknown（其中 `h3` 正是画面已空、FEN 仍旧的情况）。
- **棋种**：`JieqiRevealIdentity.FuseType` 把 `士/仕 → A`、`車/车 → R`、`馬/马 → N` 等统一为类型，模型两类概率相加得 `P(type)`，OCR 只参与棋种融合。
- **组合**：`JieqiSideReader.Compose(side, type)`；任一维度 Unknown 就返回 `\0`，不生成完整身份。
- **顺序**：规则固定阵营 → 独立颜色证据 → 棋种融合 → 组合 → 池/棋谱一致性核验。

## 6. `SideResult` / `PieceTypeResult` 数据结构与完整调用链

- `SideEvidence(PieceSide, Confidence, Evidence)`（External/JieqiSideReader.cs）
- `OcrAttempt(OcrStatus, RawText, Confidence, PieceType, Note)`（External/OcrAttempt.cs）
- `MergeTypeProbabilities()`：`P(type)=P(RedType)+P(BlackType)`，落在大写类、小写清零，保概率总和
- 调用链：
  `ObserveAsync → RecognizeAsync → NamesFor → SecondOpinionNames`
  → ① 规则（`route.MoverWasDark`）或 `MeasureSide()` 定阵营
  → ② `MergeTypeProbabilities` + `FuseType` 定棋种
  → ③ `Compose` → ④ `WithPiece` → `MatchRecognizedPosition` 整盘核验

## 7. OCR 在新架构中的作用与状态记录

OCR **只提供棋种证据**，通过 `GlyphTypeOf` 归一化。`OcrAttempt` 记录五态及原始文字、置信度、归一化棋种；`NotRun` 写明不执行原因。暂停文案与诊断清单都输出 OCR 状态，不再统一显示 `none`。

## 8. 14 分类概率合并与独立阵营识别

`MergeTypeProbabilities` 遍历 Web16 的 16 类（`. x` + 7 类 × 2 色），按大写类型求和并归一化到同一 16 槽表。它**只回答棋种**，绝不反推阵营；阵营完全由 `JieqiSideReader` 的像素颜色给出。

## 9. 身份池与历史棋谱的角色

只做一致性核验：`Compose` 出的身份必须过 `_game.Pool[...] > 0`，`TryMove` 再校验池与规则；`ValidateIdentityBookkeeping()` 保证账本一致。冲突时暂停并保留视觉结果、历史身份与池状态，**不选最容易通过的一方**。

## 10. 坐标、UCI 与高亮验证

`JieqiBoardTracker.Describe` 现在输出 `g4（第6行第7列）` 形式。`JieqiTakeoverView.RenderCandidates` 把激活候选格同步到 `BoardView.Selected` 并高亮；切换候选芯片时高亮一起移动，隐藏候选时清除。红黑视角下 UCI 不变、行列按显示方向换算（测试覆盖 `f0` 在两方向的行号 10/1）。

## 11. 修改文件与关键方法

| 文件 | 关键改动 |
| --- | --- |
| `External/JieqiSideReader.cs`（新增） | `PieceSide`、`SideEvidence`、`Read`、`Compose` |
| `External/OcrAttempt.cs`（新增） | `OcrStatus`、`OcrAttempt.FromGlyph` |
| `External/JieqiRevealIdentity.cs` | `GlyphTypeOf`、`FuseType` |
| `External/JieqiBoardTracker.cs` | `Describe` 带 UCI |
| `Sessions/JieqiTakeoverSession.cs` | `SecondOpinionNames` 重写、`MeasureSide`、`MergeTypeProbabilities`、`UnresolvedSummary`、`_inherited`/`RememberInherited`、`TrackUnresolved` 过滤已继承格 |
| `Views/JieqiTakeoverView.axaml.cs` | 候选格与棋盘高亮联动 |
| 4 个新测试文件 | 分离架构、身份继承、OCR 状态、诊断坐标 |

## 12. 测试统计

| 范围 | 结果 |
| --- | --- |
| 新增 `JieqiSideTypeSeparationTests` | 24 / 24 |
| 新增 `JieqiIdentityInheritanceTests` | 9 / 9 |
| 新增 `JieqiDiagnosticCoordinateTests` | 4 / 4 |
| `JieqiTurnBudgetTests`（预算未破坏） | 16 / 16 |
| 揭棋全量 | 370 通过 / 4 失败 / 3 跳过（另一次套件运行中 `AnAutomaticPauseWritesADiagnosticBundle…` 出现1次失败，单独运行通过，属套件内干扰） |

## 13. 334 项既有测试与 4 项连续夹具失败复核

连续接管子集在与本轮代码**相同状态下**为 `24/28`，与本轮改动前、以及上一轮 `7e29264` 报告记录的基线完全一致。这 4 项（`AnUnreadableRevealIsNeverGuessedAndACorrectionContinuesTheLine`、`ABoardThatNeverSettlesBeforeTheSendIsReportedAndStoppedNotWaitedOn`、`SixPliesContinueWithoutInterventionThroughEveryKindOfMove`、`AnUnreliableArrivalGlyphIsNeverGuessedEvenWithARuleExplainedSource`）属于历史夹具问题，未通过改断言或放宽门槛制造通过。

## 14. 构建与提交

- 本地 Windows x64 Release：成功，0 警告 0 错误
- GitHub Actions：[Run 49241323485](https://github.com/schema12/PaddiChess/actions/runs/49241323485) **成功**（构建 `7d28fd2`，产物 `PaddiChess-Windows-x64-full`；首次 Run 49240888049 因报告中的绝对路径被发布审计拒绝，修正后重跑通过）

## 15. 提交 hash

- 代码提交：`7d28fd2`；报告路径修正：`4fb72d7`

## 16. 仍存在的风险与下一轮实战验证项

1. **第一局的真实走法是同帧回吃**：红暗子 `g3g4` 翻开身份被黑士 `h3xg4` 吃掉，四种揭示都能复现屏幕，翻开身份**不可判定**。正确的安全结果应是暂停并给出候选格，而不是拒绝整条线。当前 `ResolvePair` 对 `darkFirst && sameTo` 仍返回 null；本轮未放宽它，以免把不满足条件的身份写进棋谱。
2. **`Route=None` 时不再默认红方**，但颜色通道在极少数棋子（刚移动、只剩网格）返回 Unknown；这些格会保留维度级不确定，需要真人确认。
3. **第二局 f0 帧“棋盘已一致但仍产生 Unresolved”**：本轮用 `_inherited` 过滤已确认落点，但尚未在真实对局中验证新会话重建后继承是否全部保留。
4. **30 秒预算与 Session 继承未做真实对局端到端复测**；单元级 16/16 通过。
5. 连续接管的 4 项历史夹具失败未修，且与本轮架构无直接关系。
