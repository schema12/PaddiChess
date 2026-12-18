# 已吃掉的棋子未计入身份池：根因与修复
> **研究记录**：本文描述当时的攻关状态，部分表述（如"普通象棋基线"）是历史语境。当前代码已移除普通象棋，以 [工程架构](../architecture.md) 为准。

基线：`936cee1`（研究分支 `research/jieqi-auto-takeover-reliability`）
工作树：`F:/work-ai/zcode/PaddiChess-research`
现场日志：用户提供的日志目录（`936cee1` 场景，含主 jsonl 与两个诊断包）
Web16 生产模型未修改：`jieqi_web16_stage2.onnx` SHA256 `618277a3feaf9cbf8869878774c589374bc1b3047f818ca35e013bd8904e148a`

---

## 1. 结论先说：这是两个不同的缺陷

用户的假设是"此前被吃掉的黑士没有正确扣减身份池，或本次手动确认没有沿用正确的扣减逻辑"。
**用代码和日志验证的结果是：扣减逻辑本身是对的，两处缺陷都在别的地方。**

| # | 缺陷 | 表现 | 位置 |
| --- | --- | --- | --- |
| 1 | 手动确认用"起始棋盘 + 当前身份池"重建历史局面 | 这个组合不是一个真实存在过的局面，`LoadFen` 直接拒绝，与玩家选了哪个身份无关 | `JieqiTakeoverSession.ApplyManualIdentitiesAsync` |
| 2 | 连续性恢复把吃子记录写成全零并持久化 | 下一次连接据此重建身份池，已吃掉的子"回到"池中 | `MainWindow.ExternalJieqi.ResumeFromContinuityAsync` |

两者都会导致"再次确认黑士时报数量错误"，但触发路径不同，必须分别修。

## 2. 现场账本：内部确实只记了 1 枚黑士

先把日志里 51 手完整棋谱重放，逐手核对身份池与吃子记录：

```
第 34 手  c9e7a   暗子翻开为 a（黑士）；黑方 A 池 2 → 1
第 44 手  e5g3    吃掉一枚身份未知的暗子（victim=X, CapturedIdentity=空）
```

重放到第 51 手（日志末尾）后：

| 计数 | 值 |
| --- | --- |
| 棋盘上的黑士 `a` | 1 |
| 红方已知吃子 `CapturedBy(red)` | `'p r n n r'`，无 `a` |
| 红方未知吃子 | 1 |
| 黑方 A 池剩余 | 1 |
| `ValidateIdentityBookkeeping()` | ok |

不变式成立：`2 = 1（棋盘）+ 0（已知捕获）+ 1（池）`。

**关键事实**：引擎的吃子记录里从来没有一枚"已确认的黑士"。第 44 手吃掉的是一枚**暗子**，
它的身份从未被揭示，所以引擎按规则用四字符 token 记录、**不动身份池**（
`JieqiCaptureReconciliation` 的注释明确写了："Unknown face-down captures are deliberately
not deducted"）。吃子区里那一枚士是网页的展示，不是引擎账本里的记录——
用户提示"不能只根据吃子区看到了黑士，就假设内部账本必然已经记录了它"，这一点被现场数据证实了。

所以缺陷 1 的拒绝**不是因为池算错了**，而是因为它根本没走到比较身份那一步。

## 3. 缺陷 1：历史局面重建不合法

### 3.1 源码（修复前）

`PaddiChess/Sessions/JieqiTakeoverSession.cs`：

```csharp
var historyGame = new JieqiGame();
try
{
    historyGame.LoadFen($"{sourceFen.Split(' ')[0]} {(sourceRed ? 'w' : 'b')} {sourcePool} 0 1");
}
catch (FormatException ex) { return $"历史局面无法恢复：{ex.Message}"; }
```

`sourceFen` 是 `TrackUnresolved` 冻结的 `_game.StartFen`（棋局起始局面）；
`sourcePool` 是同一时刻的 `_game.Pool.Serialize()`（**当前**池）。

起始棋盘有 15 枚红暗子 + 15 枚黑暗子；当前池已经为开局以来每一次翻开付过账，
只剩 7 个左右。于是 `LoadFen` 在 `JieqiGame.cs:291` 抛出：

```
身份池总数必须不少于该方面上的暗子数。
```

### 3.2 日志证据

第 338 条（00:54:44.560）连续性恢复：

```
saved = x1xxkx3/9/4n4/xB6x/3Nb1p2/5r2P/6X2/3NP4/7c1/X1XXKX1XX w R1A2C1P2B1a2c1p3b1 1 16
read  = x2xkx3/9/4a4/xB6x/4brp2/8P/6X2/3NP4/4C2c1/X1XXK2XX   （视觉识别结果，非内部保存）
verdict = MultiPlyUnique：d5e7 f4f5 f0e1C c9e7a
```

第 341 条恢复后的 FEN：

```
x2xkx3/9/4a4/xB6x/4brp2/8P/6X2/3NP4/4C2c1/X1XXK2XX w R1A2P2B1a1c1p3b1 0 18
```

注意池 `a1`：一名黑士已被翻开（`c9e7a`），棋盘上有 1 枚 `a`，池剩 1——
此时池和棋盘是自洽的。**此前被吃掉的那枚士并不在这个账本里**，它是以"未知暗子"形式被吃掉的。

用真实棋谱复现：`StartFen` + 完整 34 手重放，得到与第 341 条完全一致的
`... a1 c1 p3 b1 0 18`；而"起始棋盘 + 当前池"这个组合在任何一手都会抛
`FormatException`。**因此确认黑士在任何身份被检查之前就已经被判死**，
这与"玩家选得对不对"无关——和用户回忆的"我的选择没有问题"完全吻合。

### 3.3 修复

新增公开缝 `JieqiTakeoverSession.RebuildHistoricalPosition`，用**棋局自己的起始 FEN**重放整条棋谱：

```csharp
public static bool RebuildHistoricalPosition(string startFen, string moveTokens,
    string expectedPool, bool expectedRedToMove, out JieqiGame game, out string? problem)
```

- `LoadFen(startFen)` —— 起始 FEN 自带**起始池**，不再与当前池混搭。
- 逐 token `TryMoveToken` —— 翻开、吃子的扣减随重放自然发生，吃子记录一并重建。
- 重放结果必须与待确认截图当时的 `RedToMove` + 池完全一致，否则返回可读原因并请玩家重新定位。

`ApplyManualIdentitiesAsync` 改为调用它。这是最小改动：规则、池算法、合法性检查一律未动。

## 4. 缺陷 2：恢复时把吃子记录清零

### 4.1 源码（修复前）

`PaddiChess/Views/MainWindow.ExternalJieqi.cs:1363`：

```csharp
_jieqiLastSetup = new JieqiSetupResult(recovered.CurrentFen(),
    JieqiPage.SelectedControllerRed, 3, false, "按连续性验证恢复",
    new JieqiCaptureState(0, 0, 0, 0, 0, 0, 0), new JieqiCaptureState(0, 0, 0, 0, 0, 0, 0),
    calibration.RedAtTop);
SaveJieqiPersistence(target.Id, target.Title, _jieqiLastSetup, session.Game);
```

这一行把吃子记录写成两个全零常量，然后**持久化到磁盘**。而
`SaveJieqiPersistence` 存的就是这份 `JieqiSetupResult`；下一次连接时
`ConnectJieqiExternalAsync` 用 `restored?.RedCaptures` 作为 `JieqiPoolReconciliation.Choose`
的输入重建身份池（`MainWindow.ExternalJieqi.cs:1169`、`:1181`）。

后果：只要中间发生过一次连续性恢复，之后所有"已吃掉棋子"的身份信息就永久丢了。
池会把这些身份当成"还没翻开"，于是玩家再确认同种棋子时被当成超量。
这正是用户描述的"已吃掉的黑士未正确计入身份池"——**缺陷确实存在，只是位置在恢复路径的持久化，不在池算法。**

### 4.2 修复

```csharp
var (recoveredRed, recoveredBlack) = session.CurrentCaptures();
_jieqiLastSetup = new JieqiSetupResult(recovered.CurrentFen(),
    JieqiPage.SelectedControllerRed, 3, false, "按连续性验证恢复",
    recoveredRed, recoveredBlack,
    calibration.RedAtTop);
```

`CurrentCaptures()` 从被采用的那盘棋的 `_captures` 现算，覆盖它自己提交的和只观察到的每一手。

## 5. 两枚黑士的账目

场景：两枚黑士，一枚已被吃（红方吃子区 1 枚），棋盘上翻开另一枚，玩家选黑士。

| 时点 | 棋盘 `a` | 红方已知吃子 `a` | 黑方 A 池 | 合计 |
| --- | --- | --- | --- | --- |
| 起始 | 0 | 0 | 2 | 2 |
| 第 34 手 `c9e7a` 翻开后 | 1 | 0 | 1 | 2 |
| 玩家确认另一枚黑士后 | 2 | 0 | 0 | 2 |

修复后此路径成立：`RebuildHistoricalPosition` 重放出的历史局面池为 1，翻开第二枚士
消耗最后 1 个槽位，`ValidateIdentityBookkeeping()` 通过。真正的库存不足（两枚都已计入后再来第三枚）
仍然被 `JieqiIdentityPool.Deduct` 与 `JieqiGame.TryMove` 的 `Pool[...] <= 0` 拒绝——
数量校验没有被删除，也没有被放宽。

关于现场那种"吃子区有 1 枚已知士"的情形：引擎账本里它是**未知暗子**，
不变式按 `2 = 1（棋盘）+ 0（已知）+ 1（池）` 成立，不需要（也不应该）额外扣减。
`JieqiCaptureReconciliation` 刻意不对未知暗子扣减，否则我们的 FEN 会与引擎自己的重放不一致。

## 6. 回归（7 项，全部通过）

`PaddiChess.Tests/JieqiCapturedIdentityLedgerTests.cs`，复用现有 `JieqiGame` / `JieqiContinuity` /
`JieqiCaptureReconciliation` 结构，未引入新框架。

| 测试 | 覆盖 | 断言 |
| --- | --- | --- |
| `TheManualPathRebuildThatCausedTheRefusalIsNotAPosition` | 缺陷 1 本体，现场数据 | 旧构造抛 `FormatException`，消息含"身份池总数必须不少于"与"暗子" |
| `TheFixedRebuildReproducesTheFieldPosition` | 缺陷 1 修复，现场数据 | 重放后 FEN 与第 341 条逐字符相同；`(0,0,2)` |
| `OneCapturedAdvisorPlusOneRevealedAdvisorAccountForBoth` | 场景 1 | 走完 4 手恢复路径后 FEN = `RecoveredFen`，`(1,0,1)`，`1+0+1=2`，bookkeeping ok |
| `AThirdAdvisorIsStillRefusedWhenBothAreAccountedFor` | 场景 3 真实库存不足 | 第 3 次 `Deduct` 返回 false，池仍为 0 |
| `TheAutomaticAndManualRevealPathsSpendExactlyOneAdvisor` | 场景 2 自动/手动一致 | 同 FEN、同 `(1,0,1)`、不动吃子记录 |
| `ACapturedAdvisorStaysInTheCaptureRecordAndNeverReturnsToThePool` | 场景 4 捕获 | 翻开后 `(1,0,1)`；吃掉后 `(0,1,1)`；Undo/Redo 各回一步不失账；`2=0+1+1` |
| `ARecoveredGameCarriesItsCaptureRecordAndThePersistedCountsMatch` | 缺陷 2 本体 | 恢复采用的棋局 `(0,1,1)`、`TotalPly=3`；`CapturesBy().A=1`；据此重建池仍为 1 |

第 7 项就是缺陷 2 的直接复现：修复前它拿到的是零，重建出的池为 2，与"已吃掉 1 枚"矛盾。

### 回归结果

| 范围 | 结果 |
| --- | --- |
| 非连续揭棋测试 | **262 通过 / 0 失败 / 3 跳过**（265） |
| 连续接管测试 | **24 通过 / 4 失败**（28，与基线 `094ad05`/`936cee1` 同源，本轮未新增失败） |
| 本轮新增账本测试 | 7/7 |
| Release 构建 | 0 错误 |

连续接管那 4 项失败是基线遗留的夹具问题（夹具不演化棋盘、`OnMove` 硬编码 `'P'`、
15 手历史已终局、发送前闪烁超时的产品决策），本轮没有删除、跳过或放宽任何一项。

## 7. Windows x64 Release 交付

```
dotnet publish PaddiChess/PaddiChess.csproj -c Release -r win-x64 --self-contained true \
  -o dist/artifact-windows/PaddiChess-Windows-x64
```

- 可运行目录：`F:/work-ai/zcode/PaddiChess-research/dist/artifact-windows/PaddiChess-Windows-x64/`
- 启动文件：`dist/artifact-windows/PaddiChess-Windows-x64/Paddi象棋.exe`
- 压缩包：`dist/artifact-windows/PaddiChess-Windows-x64-jieqi-test.zip`（282,590,262 字节）
- 校验：`PaddiChess-Windows-x64-jieqi-test.zip.sha256`
  `16f41396fc1df1f119dadf567a4b5d51938e37ed56c7ab0219decf601127bc02`

包内含 `Engine/AB-JChess/*`、`Assets/Ocr/ch_PP-OCRv5_rec_mobile.onnx`、`Native/PaddiRules.exe`。
Web16 ONNX 按项目既定规则不随包（本地运行时资产，覆盖解压不会删除）。

## 8. 修改文件

- `PaddiChess/Sessions/JieqiTakeoverSession.cs`（新增 `RebuildHistoricalPosition`；
  `ApplyManualIdentitiesAsync` 改用它，删除"起始棋盘 + 当前池"的非法构造）
- `PaddiChess/Views/MainWindow.ExternalJieqi.cs`（`ResumeFromContinuityAsync`
  改用 `session.CurrentCaptures()`，不再持久化全零吃子记录）
- `PaddiChess.Tests/JieqiCapturedIdentityLedgerTests.cs`（新增，7 项）
- `docs/research/captured-identity-ledger-report.md`（本文件）

未修改：Web16 / ONNX 模型 / OCR 模型 / 置信度阈值 / 融合算法 / 引擎搜索 / 走棋路线逻辑 /
整体合法性检查。

## 9. 已知限制

1. **未知暗子的身份永久不可恢复**。引擎按规则不为它扣减池，因此"吃子区看起来少了一枚"是正确行为，
   不是缺陷。若产品希望把网页吃子区的已知身份也并入账本，需要一个"由玩家声明被吃暗子身份"的独立流程，
   并且必须同时改动引擎重放（否则 FEN 与重放不一致）。这超出本轮最小修复范围。
2. **缺陷 2 的修复依赖 `session.CurrentCaptures()` 在恢复完成之后才被调用**。当前代码就在
   `AdoptContinuity` 之后，顺序正确；若将来把这段持久化挪到 adopt 之前，会退化成零。
3. **恢复后的 `StartFen` 仍是那盘棋的真实起始 FEN**，所以 `RebuildHistoricalPosition` 能正确重放。
   若某条路径以"恢复出的局面"作为新的 `StartFen`（历史上曾如此），重放会失败并给出可读提示，
   而不是静默算出错误身份。
