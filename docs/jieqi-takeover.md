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
- 任何暗子揭示、吃子信息、行棋方或棋盘变化都会经过两帧稳定确认与整盘身份核验后才提交；
  出现无法唯一对应的变化、输入长时间未确认或轮次冲突时自动暂停，等待人工校对。
- 「重新同步」会重新走一遍连接与校对流程；「停止」暂停输出并保留棋谱。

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

trace 显示：`发送着法 a3a4` 后识别读到目标格 `C`（揭示身份），但该格被标为低置信，
`MatchRecognizedPosition` 以 `changed-uncertain` 直接暂停。根因是把"单格 softmax 置信度"
当成了暗子揭示身份的判据；实际上暗子移动后的揭示身份应由"哪个合法后继能解释整盘变化"
决定，`ExpectedBoard` 已经校验了颜色与身份池。

修复：当变化的格子是本次 pending 着法的目标格（即揭示格）时，即使低置信也不加入
`remaining`，交给规则匹配裁决。新增 `PendingDarkMove_ResolvesRevealDespiteLowConfidenceAtDestination`
覆盖此场景。揭棋测试 104/104，快速组 289 通过。

### 第二步：棋子凭空消失的识别噪声（2026-12-06 深夜续）

trace：`g3g4P` 成功后，readFen 显示 b2 暗子消失但没有任何格子出现新棋子
（`changedCells=2, candidates=44, outcome=no-legal-successor`）。任何合法着法都会在
目标格产生棋子，这种"只减不增"不是着法，而是静态目标上的光标/高亮/局部重绘噪声。
过去它会被当成无法确认的着法而暂停。现改为：当 `pending` 为空且识别结果出现
"有格子清空、但没有任何格子出现新棋子"时，按画面噪声忽略，继续等待下一稳定帧。
真实吃子/移动必有新增格，不会被此规则吞掉（有测试覆盖）。

揭棋测试 106/106，快速组 291 通过。
