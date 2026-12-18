# 揭棋自动接管

[文档目录](README.md) · [安装指南](installation.md) · [棋盘识别](recognition.md) · [排查指南](troubleshooting.md)

Paddi象棋只做揭棋（暗棋）窗口的自动接管。主界面就是一页 `JieqiTakeoverView`，没有普通象棋模式、模式切换或独立校对弹窗；校正直接在页面内的草稿工作区完成。

## 界面与操作

顶部：品牌、屏幕录制/辅助功能授权按钮；权限未就绪时显示权限门。主页面分区：

- **目标行**：窗口下拉、刷新、① 连接并同步、重新定位、新局、以当前画面重建新根。
- **参数行**：接管方（红/黑）、轮到（红/黑）、翻转显示、重新识别。
- **左侧**：棋盘与候选格；校正时切换为页内草稿编辑器。
- **右侧**：局面摘要、身份池、待确认棋子、已确认着法与状态提示。

按钮含义：

| 按钮 | 行为 |
| --- | --- |
| ① 连接并同步 | 定位棋盘、等待落定、Web16 识别并自动采用局面；有错用"暂停并校正"改 |
| 重新定位 | 重新捕获并识别当前棋盘，验证朝向与连续性，尽量接续已记录棋谱 |
| 开始接管 / 停止 | 只授权发送落子 / 暂停输出并保留棋谱 |
| 暂停并校正 | 停止循环，把当前局面作为草稿逐格修正、调整吃子信息；应用后从校正局面继续 |
| 新局 | 按标准揭棋初始局面开新局，按页面选择的接管方与先手直接进入观察 |
| 以当前画面重建新根 | 两次确认后丢弃原棋谱，以当前画面为新根（唯一自动路径之外的新根来源） |
| 重新识别 | 停循环后重截图并完整识别当前局面，成功后自动恢复 |
| 翻转显示 | 仅改变显示朝向，不影响采样顺序、引擎 FEN 或棋谱 |

## 引擎与识别

- **引擎**：随包 AB-JChess（Windows x64，独立 UCI 进程），`JieqiEngineClient` 以串行门维持常驻进程，FEN 携带棋盘、行棋方、身份池与计数，并回放已确认着法令牌。当前无指定外部引擎的界面。
- **识别**：电脑版 Web16 Stage2 16 类揭棋模型固定 CPU 推理；单字 OCR（PP-OCRv5 mobile）复核翻开的暗子与低置信格。见[棋盘识别](recognition.md)。
- Web16 因硬件后端会静默输出错误结果而锁在 CPU；正确性优先。模型 SHA-256 在加载时校验，缺失明确报错，不回退其他模型。

## 连接与校正

连接流程（`ConnectJieqiExternalAsync`）：检查权限 → 重新枚举并解析目标窗口（HWND+PID，防旧窗口快照）→ 捕获并等待两帧落定 → `BoardLocator` 定位与朝向判定 → Web16 识别 → 身份池按"初始配置 − 棋盘明子 − 已吃明子"推导并与当前局面协调 → 构建 AB-JChess FEN → 建立会话并绑定页面。识别结果直接采用，有错用页内"暂停并校正"修正。

校正：`PauseJieqiForCalibrationAsync` 先停循环并把当前局面的行棋方与双方吃子记录带入 `JieqiPositionEditorPanel` 草稿；`ApplyJieqiCalibrationAsync` 释放旧会话、用校正后的 FEN/身份池重新连接，棋谱能接续则保留、否则从校正局面重新开始，并自动恢复接管。改为页内草稿是为避免旧弹窗的陈旧截图与闭包导致"重新定位显示旧局面"。

## 接管运行

- 引擎收到的局面始终是**接管方视角的可知信息**：可见棋子 + 身份池 + 已确认事件回放。
- 暗子按所在起始格角色走子；**移动后揭示的身份只来自画面**，不由程序猜测。
- 吃身份未知的暗子按"未知吃子"处理（身份池不扣减）；吃明子或已知身份暗子按真实信息更新。
- 30 秒单一预算覆盖截图、稳定、识别、OCR、搜索、发前核验、输入与确认；所有阶段从同一单调时钟扣减，重新定位/校正不重置。

### 观察的三种结果

| 结论 | 条件 | 后果 |
| --- | --- | --- |
| 没有变化 | 画面与已确认局面一致且静止 | 局面不变；轮到接管方时才请求引擎 |
| 待定 | 看到变化但不能确认是哪一步合法着法：动画、揭示特效、某格读不出、对应不上 | 局面/棋谱/身份池/引擎都不动，状态栏写明在等什么，继续看下一帧 |
| 已确认着法 | 同一步合法着法在两帧静止画面上出现，整盘身份唯一对应 | 追加棋谱、扣减身份池、换视觉基准 |

只有"已确认着法"会提交。等待期间不重复搜索/发送，决策按 FEN 缓存，补发按原版顺序（先看起点选中证据，再用事务补发终点，至多两次）。

### 翻子身份的第二意见

变化格整盘置信时直接用 Web16；低置信则该帧待定，把这一格交给单字 OCR。只有两者一致、该身份在整盘模型该格概率排前二、补上后整盘恰好构成唯一合法着法序列时才采信；颜色不由 OCR 决定。仍不一致就记录两个读取器的证据，5 秒后请人只校正这一格。第二读者缺失或出错时只当"没认出"，循环不中断、不猜身份。

### 接续棋谱

我方着法未被读到、对方就已应手（同一帧领先两手）时，整盘读必须唯一对应"该着法 + 一个合法应手"才一起确认；应手吃掉刚翻开的暗子时画面已无从得知身份，这种组合不提供（转待定）。重新定位时把已记录棋谱交给新会话（`TryContinueLine`）：校正后的棋盘等于棋谱终局、或多一步、或多一步加对方应手则接续；否则视为另一局。行棋方以棋谱为准，与页面选择不一致时只提示、不丢弃棋谱。

## 已知边界

- 单张截图不能独立证明轮次，也不能恢复接入前的走棋历史；中途接入需等待可确认的合法走子或用户指定。
- 读取器都读不出的格子、静止画面上对应不上合法着法的变化、持续变化的画面、已发送却始终未出现的着法，都会到时如实暂停/停止并保留证据，不用启发式猜测。
- Windows 后台输入可能被目标拒绝；系统鼠标模式共享光标，会受遮挡与焦点切换影响。
- 覆盖解压更新不会删除本地放置的 Web16 模型，但更换机器/安装目录需重新放置。

## 测试

逻辑/状态/UI 快速组见 `scripts/test-fast.sh`；CI 分组见[开发指南](development.md)。主要类：

- `JieqiGameTests`、`JieqiSideToMoveTests`、`JieqiCaptureReconciliationTests`、`JieqiPoolReconciliationTests`：规则、身份池、暗子走法与 FEN 往返。
- `JieqiBoardTrackerTests`、`JieqiRecognitionMappingTests`、`JieqiFixtureRecognitionTests`：变化格匹配、Web16 映射与真实截图管线机制。
- `JieqiSessionLoopTests`、`JieqiContinuousTakeoverTests`、`JieqiTargetedDefectTests`：假窗口/假引擎下的完整接管闭环、多回合连续接管、专项回归。
- `JieqiRevealIdentityTests`、`JieqiRevealIdentityGateTests`、`JieqiLinesToTests`：翻子身份第二意见、证据闸门与合法线路。
- `JieqiInputTicketTests`、`JieqiTurnBudgetTests`、`JieqiFrameStabilityTests`：输入事务、30 秒预算与画面稳定性。
- `JieqiTakeoverViewModelTests`、`JieqiTakeoverViewTests`、`MainWindowJieqiModeTests`、`JieqiSetupPreviewTests`：状态投影、页面渲染与预览、主窗口只有揭棋页。
- `JieqiEngineTests`：随包 AB-JChess 的 UCI/搜索（仅 Windows）。
- 诊断类 `JieqiLastMoveMarkerDiagnostics`、`JieqiRepeatRecognitionDiagnostics` 等按需运行，见各自文件头的环境变量说明。

## UI 预览

独立预览只渲染固定 fixture，不构造 MainWindow、引擎、捕获或会话：

```bash
Paddi象棋.exe --ui-preview jieqi --state observing --size 1360x880 --shot out.png
Paddi象棋.exe --ui-preview jieqi-setup --shot setup.png
```

不带 `--shot` 打开可交互预览窗口。Headless 截图测试在测试项目中完成。

## 历史记录

本主题的攻关过程（根因分析、现场日志、逐项修复）保留在 [研究文档存档](README.md#历史模型与研究报告)；其中描述的旧模型与旧 UI 流程不代表当前代码。当前流程以本文为准。
