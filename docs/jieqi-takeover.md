# 揭棋模式外部接管

[文档目录](README.md) · [外部接管](external-takeover.md)

「外部接管」页新增模式选择：**普通象棋 / 揭棋（暗棋）**。揭棋模式复用普通模式的窗口定位、
截图捕获与鼠标输入体系，但走法搜索、局面状态与规则校验完全独立，普通模式的行为不受影响。

## 引擎与识别

- 引擎：随包 **AB-JChess**（Windows x64，独立 UCI 进程，见 `Engine/AB-JChess/SOURCE.md`）。
  揭棋模式固定使用该引擎；当前版本不提供在设置中指定其它 AB-JChess 路径的入口
  （`JieqiEngineClient.OverridePath` 尚未接入偏好界面）。
- 识别：固定使用电脑版 **Web16 Stage2** 16 类揭棋模型（`Assets/Recognition/web16/`），
  不会静默回退到普通象棋模型（其 `x` 语义不同）。Web16 ONNX 是本机运行时资产，
  不随 Windows 安装包分发；安装后需把该文件放到安装目录的对应位置，连接时会校验其存在。
  - 模型输出统一的暗子类别 `x`；由揭棋规则按所在格判定红黑（起始格双方互斥），
    不在本方起始格的暗子视为拒识并进入人工校对。
  - 低置信格标记"待确认"；连接时开启朝向检测，校对窗口可手动翻转红上黑下的目标窗口。
  - 明子按 Web16 类别识别；揭棋允许揭示后的仕/象出现在宫外（暗子按起始格角色走子），
    因此不做普通摆放校验。

## 连接与校对（① 连接并同步）

选择揭棋模式后点击连接：程序定位棋盘、读取揭棋局面，然后打开**揭棋校对窗口**：

- 左侧为棋盘编辑器：暗子只能放在本方起始格；明子、空位可自由修正；橙色圈为待确认格。
- 右侧为吃子信息编辑：按棋子类别记录双方已吃数量，另有"未知暗子被吃"计数
  （身份未知的被吃暗子只记数量，不指定身份）。
- 身份池由"初始配置 − 棋盘明子 − 已吃明子"实时推导并校验；池少于当面暗子数时无法确认。
- 可设置当前行棋方、接管方与引擎思考时间。

确认后程序以「棋盘 + 身份池」构建揭棋局面（AB-JChess FEN），可以从中局接管，不依赖接入前的走棋历史。

## 接管运行（② 开始接管）

- 引擎收到的局面始终是**接管方视角的可知信息**：棋盘可见棋子 + 身份池 + 已确认事件回放。
- 暗子按其所在起始格的角色走子；**移动后揭示的身份一律来自真实画面识别**，不由程序猜测。
- 吃掉身份未知的暗子时，引擎使用"未知吃子"机制（身份池不扣减）；吃掉明子或已知身份暗子则按真实信息更新。
- 每一帧截图只有三种结论——**没有变化 / 待定 / 已确认着法**（见下文《观察的三种结果》）。
  只有"已确认着法"会改动局面、棋谱和身份池，只有"没有变化"且轮到接管方时才会请求引擎；
  "待定"是落子动画、揭示特效、某格读不出期间的正常状态，不报错也不暂停。
- 只有等下去不会有结果时才停下来请人：某格身份两个识别器都读不出、静止画面上的变化
  对应不上任何合法着法、画面一直不停变化、已发送的着法始终没有出现在棋盘上。
- 「重新定位」会重新走一遍连接与校对流程，并**接续已记录的棋谱**（局面等于棋谱终局、
  或再多一步、或再多一步加对方应手时）；「停止」暂停输出并保留棋谱。

## 已知边界（实测）

以下结果来自 12 张真实天天象棋（手机端）揭棋对局截图的逐格真值对比
（`PaddiChess.Tests/Fixtures/jieqi-board-source.md`），使用与发布版一致的预处理与路由：

| 指标 | 实测值 |
| --- | --- |
| 明子身份+阵营正确率 | 约 49%（66/134） |
| 暗子经规则路由识别 | 约 9–11%（15–19/167） |
| 暗子被误读为明子 | 约 55%（92–90/167） |
| 空位正确率 | 约 90%（699/779） |
| 整盘完全正确 | 0/12 |

同一模型在桌面端普通象棋截图对照集上为 15/16 整盘正确，说明测量管线无误，
差距来自模型从未见过揭棋暗子背面（带色环与图案），天天象棋手机端棋盘也与训练分布差异较大。
因此 v1 的安全设计是：**连接后的校对窗口必须逐格人工确认（含全部暗子候选）才能开始接管**；
接管中识别错误会被合法着法匹配拦截并暂停，不会直接产生错误落子。
彻底解决需要用真实揭棋数据重训识别模型（本机已有 1 epoch 的实验，暗子 33/34，见
`xiangqi-vision` 研究记录）；`JieqiSamples` 失败样本机制为此积累数据。

- 被吃暗子的身份显示因平台而异：若目标界面不公开该信息，程序按未知身份处理，不会猜测。
- 本机数据：`JieqiSamples` 目录会保存"识别被人工纠正"时的截图与识别结果（默认开启，可关闭，
  上限 200 份，仅存本机不上传），用于后续识别改进。

## 测试

- `JieqiGameTests`：身份池、暗子走法、揭示扣减、未知吃子、FEN 往返等状态机测试。
- `JieqiRecognitionMappingTests` / `JieqiBoardTrackerTests`：识别映射与像素/整盘匹配。
- `JieqiSessionLoopTests`：假窗口+假引擎的完整接管闭环（对方暗子→引擎走法→输入→确认）。
- `JieqiSideToMoveTests`：轮次修正的历史一致性（回放验证、拒绝不一致修正、Undo/FEN）。
- `JieqiCaptureReconciliationTests` / `JieqiInputPlumbingTests`：身份池计算与输入坐标/重基/重试。
- `JieqiTakeoverViewModelTests` / `JieqiTakeoverViewTests` / `MainWindowJieqiModeTests`：
  状态投影、独立 UI 截图（1200×700 与 1360×880）、主窗口模式切换与状态隔离。
- `JieqiHistoryStoreTests`：揭棋事件与身份池 FEN 的落盘回放。
- `JieqiEngineTests`：随包 AB-JChess 引擎的 UCI、回放与合法性（仅 Windows 运行）。
- `BoardChangeConfirmationTests`：与棋种无关的三态门——静止门槛、同一候选两次目击、
  己方着法 16 ms / 对方着法 75 ms、待定计时、不接受未被核验的像素。
- `JieqiRevealIdentityTests`：第二读者的采信条件（实测的"馬：r 56% / n 30%"用例、排第三不采信、
  不可靠或无关字形不采信、身份池、颜色、朝向）。
- `JieqiLinesToTests`：到观察局面的合法着法序列——一步、一步加应手、应手吃掉刚翻开的子则
  不提供、非法棋盘不接续、暗子像素评分要求其余格子未变。
- `JieqiContinuousTakeoverTests`：多回合连续接管（见下文"多回合测试"）。
- `JieqiLastMoveMarkerDiagnostics`：按需运行的实机帧诊断（设 `PADDI_JIEQI_FIELD_FRAMES`）。

## UI 开发与预览

揭棋页面是独立的 `JieqiTakeoverView`，只读 `JieqiTakeoverState` 投影；预览和 Headless
截图使用固定 fixture，**不启动 MainWindow、引擎、捕获或权限检查**：

```
Paddi象棋.exe --ui-preview jieqi --state observing --size 1360x880 --shot out.png
Paddi象棋.exe --ui-preview jieqi-setup --shot setup.png
```

不带 `--shot` 时打开可交互预览窗口。`scripts/test-fast.sh` 运行纯逻辑/状态/UI 快速组；
会话、OCR/ONNX、原生组件、Headless UI 与完整回归由 `verify.yml` 的 Windows Runner 执行
（`windows-fast` / `windows-sessions` / `windows-recognition` / `windows-full`）。
- 识别夹具：12 张真实揭棋对局截图（含暗子真值标注），见 `Fixtures/jieqi-board-source.md`。


## 重构交付验证记录（2026-12-06）

| 项 | 值 |
| --- | --- |
| 交付 Commit | `973ef7a`（含揭棋页窗口选择器修复） |
| 分支 | `feature/jieqi-external-takeover` |
| Verify Run ID | `47610266893` |
| Windows 正式构建 Run ID | `47610266873`（success） |
| 依赖/资产审计 Run ID | `47610266914`（success） |
| Windows 全量测试 | 852 通过 / 3 失败 / 14 跳过（共 869） |
| 失败项 | 仅 3 个基线布局测试：`FlatWorkspaceLayoutTests(1200×700)` 与 `ExternalWorkspaceLayoutTests(1200×700 / 1360×880)`，与基线失败消息一致，非本次回归 |
| Windows 快速组 / 识别组 | 均 success |
| macOS / Linux | 按平台策略已从 `verify.yml` 移除，不作为交付阻塞 |

正式 Windows 构建包为此前约定的产物，不覆盖 `F:\deveta_verify` 等历史验证材料。

## 连续接管故障专项修复（2026-12-06）

实际使用中发现三处故障，根因与修复如下：

### A/B 共同根因：将帅识别失败 + 每步重识覆盖人工修正

Web16 模型 SHA256 与验证模型一致（`618277a3...`），类别映射（`.xKABNRCPkabnrcp`）、
C# 与 Python 预处理（逐像素一致）、朝向判断逻辑均正确。诊断证据
（`JieqiKingRecognitionDiagnostics`，输出在 `artifacts/ui/web16-king-diagnostics.txt`）
显示：多数截图 K/k 置信度 0.87–0.96 且类别正确，但部分真实网页截图上模型把
K 判成 `k`、把 k 判成 `C` 或空，置信度低——属**模型对当前网页皮肤/分辨率的域外泛化不足**。
按本轮约束不重训模型。

真正的故障链是：`MatchRecognizedPosition` 过去只用 `observed.Uncertain` 决定哪些格
复用已确认身份；模型把将帅判成"空且高置信"时不在 Uncertain 中，于是每步完整识别都
覆盖人工修正的 K/k，`ValidateBoard` 报"缺少明置的帅/将"，连续第二步起必然暂停，
提示"走棋变化无法确认"。修复后改为**以画面像素变化为准**：未变化的格子一律沿用
已确认局面（含人工修正），只有真正变化的格子才要求新的识别身份。
`Session_WithBrokenKingRecognition_StillPlaysConsecutiveMoves` 强制每步都把 K/k
读成空，证明连续三手仍正常推进且将帅保留。

匹配失败时状态文本和事件日志现在包含：基准 FEN、识别 FEN、重识后 FEN、变化格数、
重识后不确定格数、合法后继候选数、pending 着法与结果，而非一句笼统提示。

### C：重新定位显示旧局面

调用链确实重新执行了捕获/Locate/Web16，但存在三处陈旧来源：
1. 连接前不停止旧会话，旧循环可能与校对窗口并存；
2. 单次 `CaptureAsync` 可能返回平台捕获流的回收旧帧；
3. 校对窗口用持久化的旧吃子计数预填，且 `StateChanged` 闭包永久捕获第一次的校对结果。

修复：连接/重新定位前先停止并释放旧会话；新增 `ReadSettledJieqiFrameAsync` 等待两帧
稳定画面，确保校对窗口基于当前棋盘（失败则明确报错，不用旧局面冒充）；重新定位不再
恢复上一次的吃子计数；校对结果改用字段保存，避免旧闭包写回陈旧元数据。

### 补充：两次连接同一局面却得到完全不同识别结果

用户实测：冷启动后第一次连接校对正确；取消后第二次连接同一窗口，校对窗口几乎全暗、
将帅为空、90 格全低置信，但左侧原图看起来相同。这不是"默认错误图"，而是两处导致的：

1. **朝向由 Web16 自己猜不稳定**：`detectOrientation: true` 在 K/k 识别失败时会翻转
   geometry 再推理一次，并可能选中翻转后的结果——朝向错则整盘错乱，表现为全暗。
   现改为用 `BoardLocator.DetectOrientation`（与普通模式一致，依据画面红色分布）决定
   朝向，再以 `detectOrientation: false` 推理；geometry 朝向为权威，`read.RedAtTop`
   不得反向覆盖。
2. **稳定帧的几何被丢弃**：`ReadSettledJieqiFrameAsync` 曾只返回帧、不返回重基后的
   geometry；若两帧间发生 DPI/backing-scale 变化，用旧几何对新帧采样会整盘错位。
   现返回 `(Frame, Geometry)` 并用新几何做 Web16 推理。

用户使用的模型位于 `F:\dev\beta_verify\jieqi-test\...\Assets\Recognition\web16\`，
SHA256 = `618277a3...`，与验证模型一致，下载无误。

### 决定性根因：Web16 被后台切换到硬件推理后端（2026-12-06 晚）

同步 trace（`jieqi-capture-trace.log`）给出了决定性证据：成功与失败两次的
`frameSha=B9C6A8C96347867A`、`pngBytes=716574`、窗口矩形、几何、`redTop` **逐字节完全相同**，
但 uncertain 从 1/90 变成 90/90，result 从完整局面变成空将帅局面。输入相同而结果不同，
证明不是"第二次用了加工过的图"。

根因：`InferenceModel.Open` 会立即在后台 `PrepareAsync()`，把 `_active` 从 CPU session
交换到探测到的硬件执行提供程序（DirectML/NPU）。Web16 Stage2 ONNX 在硬件后端上会
**静默产生错误输出**（同输入全格低置信），而 CPU session 正确。第一次识别发生在后台
交换之前所以正确；之后交换完成，所有识别都错。本地诊断跑得快，交换尚未发生，所以
连续三次都正确——这也解释了为什么本地测不出来。

修复：新增 `InferenceModel.OpenCpu`，不给模型任何 accelerators，`PrepareCoreAsync` 无法
交换 `_active`；Web16 改用 OpenCpu，整个进程锁定 CPU。揭棋识别不依赖加速，CPU 推理
耗时可接受，正确性优先。

### 连续接管第二步失败：pending 暗子揭示被低置信误拦（2026-12-06 深夜）

> **已撤销（2026-12-07）。** 当时让 pending 着法目标格的低置信读数"交给规则裁决"，等于由规则
> 替画面决定暗子翻开的身份，违反"身份只能来自画面"。现行规则见下一节：目标格读不出时该帧为
> "待定"，不提交；先问单字 OCR，仍不行再请用户只校正这一格。

### 第二步：棋子凭空消失的识别噪声（2026-12-06 深夜续）

> **已撤销（2026-12-07）。** "有格子清空、没有新棋子出现就当噪声忽略"是一条可能吞掉真实暗子吃子的
> 启发式，而且判断本身是错的：那几次并不是噪声，而是对方的炮位暗子隔着红炮吃掉了角子（见下一节）。
> `JieqiBoardTracker` 中已不含任何按棋子数量、空位增减判断的规则。

## 连续接管卡在红方第二步：按原版机制重建观察与确认（2026-12-07）

### 现场证据与根因

三份现场记录（`jieqi-capture-trace.log`、`jieqi-history\*.jsonl`，20:44 / 22:35 / 23:02 三局）
停下来的位置一模一样：红方第一手 `a3a4`（翻开兵或相）确认无误，随后**对方的炮位暗子隔着红炮
吃掉角子并翻牌**（`h8xh1`、`b8xb1`，翻出馬或象），接管即暂停并报"走棋变化无法确认"。
对落定帧逐格取证（`JieqiLastMoveMarkerDiagnostics`，输出 `artifacts/ui/web16-last-move-markers.txt`）：

| 帧 | 起点格（带光晕）整盘 Web16 | 落点格（带圆环）整盘 Web16 | 同一格交给原版单字 OCR |
| --- | --- | --- | --- |
| `settled_2045_h8xh1_elephant` | `.`=0.890 | `b`=0.940（置信） | `象` 0.992 |
| `settled_2235_b8xb1_knight` | `.`=0.900 | `r`=0.611 / `n`=0.290（低置信，top-1 错） | `馬` 0.862 |
| `settled_2302_h8xh1_knight` | `.`=0.892 | `r`=0.558 / `n`=0.303（低置信，top-1 错） | `馬` 0.806 |

三帧中其余格子的整盘置信度最低也在 0.83 以上；单字 OCR 每格约 70–90 ms，读整盘 57–66 秒
（不能用于循环）；Web16 单帧 560–750 ms（首次 2.6 秒）。

由此确定的不是"模型漏识别一个明子"，也不是光标噪声，而是两件事叠加：

1. **流程**：旧会话没有原版的观察状态机。它在落子动画/揭示特效期间就读了一次整盘，单次识别
   对不上任何合法后继就立即硬暂停。日志里那条 `changedCells=2 | candidates=44 | outcome=no-legal-successor`
   来自这步吃子的一个中间帧，不是噪声（`jieqi-history` 22:35:26 的原始记录）：确认局面是
   `…/1x5x1/…/XXXXKXXXX`（对方炮位暗子在 b8，我方角子是暗子），识别局面是 `…/7x1/…/XXXXKXXXX`——
   对方暗子已经离开 b8（起点变空），落到角子位置时还没有翻面，模型按起始格颜色把它读成了我方暗子，
   于是看起来"少了一个子、没有新子"。两个变化格就是这步棋的起点与落点，两帧之间是真实的棋盘差异，
   不是光标或高亮；44 个候选里也包含这步暗子吃子。这一帧本该等下一帧（翻面后才读得出身份），
   而不是立即暂停。
2. **识别**：真正落定后，带"上一步"圆环的落点格整盘模型读得又低又错，而旧流程没有第二道读取。

**关于光标/高亮**：截图走 `PrintWindow(hwnd, dc, PW_RENDERFULLCONTENT)`，该 API 不绘制鼠标指针，
所以鼠标停在棋盘上不会改变截图像素；上面三帧的变化格也只有走法自身的起点与落点。页面自己画的
悬停高亮、游戏的圆环光晕属于页面内容，与动画、特效一样由"像素评分要求其余格子未变 + 整盘识别
按身份判断"处理，测试里用指针形状的叠加物复现（`NoiseOnAnUnchangedBoardIsNeitherAMoveNorSilence`）。

### 与普通象棋原版逐项对照

| 要点 | 普通象棋原版 | 揭棋现在 |
| --- | --- | --- |
| 光标/高亮/动画与真实走子 | `FrameScorer.Error = Σ/90 + max×0.6`（≤0.085，领先 ≥0.008）：别的格子被压住时像素匹配不成立；未静止的帧不算数 | 同一 `FrameScorer`；暗子走法用结构评分并带同样的 `max×0.6`；静止门槛 `BoardChangeConfirmation`（复用 `BoardObservation.SettledWith`） |
| 候选局面 | 一层合法着法；识别不出且无待确认输入时再试漏掉的两手 | 揭棋自己的合法后继（暗子按起始格走法、逐身份展开应手），`ResolveLines` 按身份解析 1–2 步；没有套用 `XiangqiGame` 的规则或着法生成器 |
| 视觉评分 | 同第一行 | 同第一行 |
| 多帧稳定确认 | `ExternalMoveConfirmation`：同一候选 + 受影响格两帧稳定 + ≥75 ms | 原类直接复用 |
| 识别错误、吃子、局面不匹配 | `MatchRecognizedPosition`：像素未变的格沿用已确认身份；置信整盘读与局面相同即无变化，否则必须唯一对应合法后继 | 同一规则；变化格读不出记为 `Unresolved`，不填不猜 |
| 不确定观察不提交 | `ExternalSynchronizationSession.Observe` 未确认即复位候选，主循环 `continue` | 三态门：待定不动局面/棋谱/身份池，不触发引擎，也不当成"没有变化" |
| 等待期间不重复搜索/发送 | `_externalPreparedDecision` 按 FEN 缓存；核验不过只重新核验；发送后 `ExternalInputRetry` | `PreparedDecision` 缓存；补发终点按原版顺序（先看像素选中证据，再读身份确认，至多两次） |
| 整盘读的复用 | 像素与上次读过的帧一致时复用识别结果 | `SamePicture`（逐格 <0.004）复用，静止棋盘的第二帧不再读 |

### 观察的三种结果

| 结论 | 条件 | 后果 |
| --- | --- | --- |
| 没有变化 | 画面与上一帧静止，像素与已确认局面一致 | 局面不变；轮到接管方时才请求引擎 |
| 待定 | 看到了变化但不能确认是哪一步合法着法：动画中、揭示特效、某格读不出、对应不上 | 局面、棋谱、身份池、引擎都不动；状态栏写明在等什么，事件日志带诊断串；继续看下一帧 |
| 已确认着法 | 同一步合法着法在两帧静止画面上出现，整盘身份读唯一对应 | 追加棋谱、扣减身份池、跟踪基准换成这一帧 |

等待期间的状态文字：`正在核对画面是否稳定…`、`检测到棋盘变化，等待画面稳定（落子动画中）…`、
`棋盘变化尚不能确认，正在继续核验：…`、`第N行第M列的棋子身份还在识别中…`、
`已发送着法 X，等待截图确认…`、`落子前画面仍在变化，延后发送`。每种文字只记一次 `pending` 事件，
附带诊断串（确认局面 FEN、原始读数 FEN、调和后 FEN、变化格、未解决格、候选数、pending、结果）。

只有等下去不会有结果时才暂停（行、列均自屏幕图像左上角数起）：

| 情形 | 等多久 | 提示与出路 |
| --- | --- | --- |
| 某格身份整盘模型与单字 OCR 都给不出 | 5 秒 | `第N行第M列的棋子身份无法确认（两个读取器的证据）`，请只校正这几格；棋谱保留并接续 |
| 静止画面上的变化对应不上任何合法着法 | 30 秒 | 已记录的局面未改动，请核对棋盘后重新定位 |
| 画面一直不停变化 | 30 秒 | 请检查目标窗口的动画、弹窗或遮挡 |
| 已发送的着法始终没有出现在棋盘上 | 20 秒 | 暂停以避免重复点击；期间只在起点可见地被选中时补发终点（至多两次） |

### 揭棋专有的三处

1. **暗子走法的像素评分。** 明子走法与原版完全相同（棋子贴片从起点移到终点）。暗子落点是什么字
   无法预测，所以按结构评分：起点已空、原本为空的目标格已被占住、其余格子未变，并带与原版同权的
   `max×0.6`——和明子一样不会被别处的高亮、特效、指针骗过；"刚离开原格还没落地"的飞行帧不是候选。
   像素只提出候选（四字符基础着法），永远不决定翻开的身份。
2. **翻开的身份只来自画面。**
   - 整盘 Web16 对变化格读得置信：用它。
   - 变化格低置信：该帧待定，并把这一格交给原版的单字 OCR（`LocalGlyphOcr`，只读这一格）。
     两者一致才采信——OCR 可靠（≥0.80），该身份在整盘模型该格概率排前二，补上后整盘恰好构成
     唯一的合法着法序列。颜色不由 OCR 决定：整盘模型的首选是明子时取其颜色，否则红黑各试一次，
     由规则与唯一性决定。
   - 仍不一致：记录两个读取器的证据，继续等更可靠的画面；5 秒后请用户只校正这一格。
     不按规则补身份，不伪造着法记号。
   - 第二读者是**可选**的意见：它的模型缺失或读取出错时，只当作"没认出"——格子保持未解决、
     循环照常运行，提示里写明原因。它依赖安装目录里的 `Assets/Ocr/ch_PP-OCRv5_rec_mobile.onnx`
     （原版单字 OCR 模型）。`jieqi-test` 轻量包原先把这个模型裁掉了，现在随包发布。
3. **漏掉的两手与校正接续。** 我方发送的着法还没被读到、对方就已应手时（同一帧领先两手），
   整盘读必须唯一对应"该着法 + 一个合法应手"才一起确认；应手吃掉了刚翻开的子时，画面已无从得知
   那个身份，这种组合不提供（转为待定，请人校正）。「重新定位」时带上已记录的棋谱
   （`JieqiMoveLine`）：校对后的棋盘等于棋谱终局、或再多一步、或再多一步加对方应手，就接续
   （`TryContinueLine`）；其余情况视为另一局。行棋方以棋谱为准，与校对窗口的选择不一致时只提示、
   不丢弃棋谱。

   实测意义：读不出的是**我方**暗子翻开的身份时，等用户校正时对方早已应手，画面比棋谱领先两手；
   只支持"补一手"的接续会把它当成另一局而重建棋谱，所以必须支持两手。

### 状态同步的变化

- `JieqiTakeoverSession.Events` 改为加锁快照：循环线程追加时，视图或测试同时枚举不再抛
  "Collection was modified"。
- 候选着法枚举不再在实时对局对象上试走/撤销（那会让 `History`、`TotalPly` 在有输入待确认期间
  短暂被污染）；两步候选在私有重放上展开，与原版一致。
- 新事件：`pending`（等待期间的状态与诊断串）、`reveal-identity`（第二读者的结论与证据）、
  `continue`（校正后接续棋谱，含补全的着法数与行棋方说明）。`confirmed` 事件始终记录从开局起的
  `startFen` 与累积 `history`，可直接核对"没有每轮重建"。
- `JieqiMoveLine`、`ConnectAsync(…, correctedFen, continueFrom)`、`TryContinueLine`：校正接续；
  `TryContinueLine` 的 `completed` 由 `bool` 变为补全的着法列表，且不再接收行棋方。

### 多回合测试（`JieqiContinuousTakeoverTests`）

假目标窗口按真实客户端的样子作画：棋子被拿起时先离开原格，翻子时棋盘中央有效果，
上一步的起点留光晕、落点留圆环，指针停在棋盘上，整盘模型读不准带圆环的落点。
断言的是原版的那条约定：棋谱只会因"静止画面上确认的着法"而增长，目标动画期间不暂停、不猜，
每个局面只问引擎一次。

| 测试 | 覆盖 |
| --- | --- |
| `SixPliesContinueWithoutInterventionThroughEveryKindOfMove` | 我方暗子翻兵 → 对方炮位暗子隔子吃角子翻马（实测的 `r 56% / n 30%` + 单字 OCR）+ 指针 → 我方明兵推进 → 对方暗子翻士 → 我方暗子翻马 → 对方明马走：6 手全程无人工介入，`startFen` 不变 |
| `APositionIsSearchedOnceWhileTheSendBeforeVerificationWaits` | 决策完成时棋盘闪烁、发送后继续闪烁：只搜一次、只发一次 |
| `AReplyThatLandsBeforeOurMoveCanBeReadIsConfirmedWithIt` | 两手一起确认（暗子吃子 / 两个明子），每个局面只请求一次 |
| `AnUnreadableRevealIsNeverGuessedAndACorrectionContinuesTheLine` | 两个读取器都读不出 → 等待期间如实汇报 → 只问那一格 → 校正补全两手（含对方应手）并继续对局；非法棋盘不接续 |
| `NoiseOnAnUnchangedBoardIsNeitherAMoveNorSilence` | 指针、"棋子已离开未落地"的静止帧：既不记着法也不当没变化 |
| `ASelectedPieceThatDidNotMoveGetsOnlyItsDestinationResent` | 第二下没点到：只补发终点，至多两次 |
| `ASubmittedMoveTheBoardNeverShowsIsReportedThenStoppedNotResent` | 已发送却始终不出现：如实汇报、到时停止、不重复点击 |
| `ABoardThatNeverComesToRestIsReportedAndStoppedNotGuessed` | 画面永不停歇：期间不读成任何局面，到时如实停止 |
| `ASecondReaderThatCannotRunOnlyCostsTheSecondOpinion` | 单字 OCR 的模型缺失而抛异常：循环不中断、不猜身份，等待期间与暂停提示写明原因，校正接续照常 |

### 变更文件（只动揭棋专用模块，普通象棋核心文件未改）

| 文件 | 变化 |
| --- | --- |
| `PaddiChess/Sessions/BoardChangeConfirmation.cs` | 新增。与棋种无关的三态门，内部复用 `ExternalMoveConfirmation` 与 `BoardObservation.SettledWith` |
| `PaddiChess/Sessions/JieqiTakeoverSession.cs` | 重写观察流程：三态门、身份通道、第二读者、决策缓存、补发终点顺序、校正接续、事件快照 |
| `PaddiChess/External/JieqiBoardTracker.cs` | 去掉全部启发式；`ResolveLines`/`LinesTo`（1–2 步按身份解析）；暗子结构评分补齐"其余格子未变""目标格已被占住"；候选在私有重放上枚举 |
| `PaddiChess/External/JieqiRevealIdentity.cs` | 新增。第二读者（单字 OCR）的采信条件 |
| `PaddiChess/External/JieqiRecognition.cs` | `JieqiRead` 保留整盘模型每格的类别分布（`ClassProbabilities`）、`WithPiece` |
| `PaddiChess/External/JieqiBoardClassifierWeb16.cs` | 公开 `ModelPath`（仅供测试判断模型是否安装） |
| `.github/workflows/build-windows-artifact.yml` | `jieqi-test` 包不再裁掉单字 OCR 模型，并断言它在包内 |
| `PaddiChess.Tests/Web16ModelFactAttribute.cs` | 新增。需要 Web16 模型的诊断在模型未安装处（CI）按"跳过"报告，而不是失败 |
| `PaddiChess/Views/MainWindow.ExternalJieqi.cs` | 「重新定位」把已记录棋谱交给新会话（接续而非重建） |
| `PaddiChess.Tests/JieqiContinuousTakeoverTests.cs`、`JieqiLinesToTests.cs`、`JieqiRevealIdentityTests.cs`、`BoardChangeConfirmationTests.cs`、`JieqiLastMoveMarkerDiagnostics.cs` | 新增测试与诊断 |
| `PaddiChess.Tests/JieqiTakeoverTests.cs` | 两条启发式测试改写为"读不出不采信""动画帧不是陈述" |
