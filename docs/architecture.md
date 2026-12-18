# 工程架构

[文档目录](README.md) · [构建与测试](development.md) · [揭棋接管](jieqi-takeover.md)

## 总览

入口为 [`PaddiChess.slnx`](../PaddiChess.slnx)，C# 命名空间 `PaddiXiangqi`，应用名"Paddi象棋"。本分支已移除所有非揭棋代码，运行时只有一条路径：揭棋窗口自动接管。

```mermaid
flowchart TD
  UI["Avalonia UI（MainWindow + JieqiTakeoverView）"] --> Bridge["MainWindow 揭棋桥"]
  Bridge --> Session["Sessions：JieqiTakeoverSession"]
  Bridge --> Engine["Engine：JieqiEngineClient（AB-JChess UCI）"]
  Session --> Engine
  Session --> External["External：捕获 / 定位 / 识别 / 输入"]
  Session --> Core["Core：JieqiGame / 身份池 / 规则"]
  Bridge --> Services["Services：偏好 / 样本 / 数据目录"]
```

桌面 `.csproj` 用 `Compile Remove` 排除业务目录，再通过项目引用连接；业务程序集不引用 Avalonia。

| 目录 | 责任 | 边界 |
| --- | --- | --- |
| `Core` | `JieqiGame`、身份池、暗子规则、FEN、着法令牌、摆棋状态、共享 `Square`/`ChessMove`/`GameResult` | 无业务层与 Avalonia 依赖 |
| `Engine` | `JieqiEngineClient`（AB-JChess 常驻 UCI 进程）、`EngineSettings`、`UciEngineOption`、搜索结果 | 仅依赖 Core，不读控件 |
| `External` | 桌面捕获/输入（Windows、macOS 桥）、`BoardLocator`、Web16 分类、单字 OCR、帧评分、稳定落点确认、揭棋追踪/连续性/线路模拟 | 依赖 Core、SkiaSharp、ONNX Runtime，不引用 Avalonia |
| `Services` | `AppPreferences`、`AppDataPaths`、`JieqiSampleStore` | 不创建视图 |
| `Sessions` | `JieqiTakeoverSession` 状态机、`JieqiTakeoverViewModel` 投影、输入事务、诊断、历史、帧稳定性、回合预算、朝向策略 | 依赖 Core/Engine/External，不持有控件 |
| `Views` / `Controls` / `ViewModels` | AXAML 页面、自绘棋盘、展示模型 | UI 层；可复用状态优先放业务层 |
| `Native/PaddiBridge` | macOS 平台桥接（捕获/输入），当前交付目标为 Windows x64 | 独立进程，不嵌入 UI 状态 |

## 关键入口

| 文件／类型 | 用途 |
| --- | --- |
| `Program.cs` / `App.axaml.cs` | 桌面初始化、`--ui-preview` 独立预览分支、窗口生命周期 |
| `Views/MainWindow.axaml(.cs)` | 权限门 + 单页 `JieqiTakeoverView` |
| `Views/MainWindow.ExternalJieqi.cs` | **唯一的揭棋桥**：会话/引擎/取消/任务所有权、连接、校正、新局、重建根、自动恢复 |
| `Views/MainWindow.Lifetime.cs` | 关闭时取消并等待清理，释放引擎与捕获 |
| `Views/JieqiTakeoverView.axaml(.cs)` | 揭棋页面：命令枚举、状态投影绑定、候选确认、页内校准草稿 |
| `Views/JieqiPositionEditorPanel` | 共享摆棋工具（暗子、吃子计数、校验），页内校准与独立校对窗口共用 |
| `Core/JieqiGame.cs` | 活动局面、暗子走法与揭示、身份池、FEN、着法回放 |
| `Engine/JieqiEngineClient.cs` | UCI 进程、握手、EvalFile/NNUE、搜索预算、失败重建 |
| `External/JieqiBoardClassifierWeb16.cs` | Web16 CPU 固定推理、16 类解码、SHA 校验 |
| `External/BoardPreprocess.cs` | 与训练逐像素一致的棋盘预处理 |
| `External/LocalGlyphOcr.cs` | 单字 OCR、有界输入缓存、多视图复核 |
| `External/JieqiBoardTracker.cs` / `JieqiContinuity.cs` | 变化格匹配、合法后继（1–2 步）、跨重启连续性证明 |
| `External/JieqiRevealIdentity.cs` / `JieqiRouteLock.cs` | 翻子身份双读取采信、变化路线锁定 |
| `Sessions/JieqiTakeoverSession.cs` | 观察—思考—输入—确认状态机、30 秒预算、事务、诊断与事件 |
| `Sessions/JieqiTakeoverViewModel.cs` | 只读状态投影与预览 fixture |
| `Sessions/JieqiHistoryStore.cs` / `JieqiDiagnostics.cs` | 追加式事件日志与诊断包 |
| `UiPreview.cs` | `--ui-preview jieqi / jieqi-setup`，不构造 MainWindow/引擎/会话 |

## 接管数据流

```mermaid
flowchart LR
  Target[目标窗口] --> Capture[捕获落定帧]
  Capture --> Locate[定位棋盘/朝向]
  Locate --> Read[Web16 整盘 + 必要 OCR]
  Read --> Match[变化格匹配合法后继]
  Match --> Commit[确认局面/棋谱/身份池]
  Commit --> Decide[AB-JChess 搜索（30s 预算）]
  Decide --> Verify[发前新帧核验]
  Verify --> Input[提交输入 + 事务确认]
  Input --> Target
  Commit --> History[本机事件日志]
```

连接即可观察和预计算；"开始接管"只授权发送。每帧只有三种结论：**没有变化 / 待定 / 已确认着法**。只有已确认着法改动局面；待定继续观察，不能触发引擎，也不当成"没变化"。详见[揭棋接管](jieqi-takeover.md)。

## 状态与不变量

1. **身份只来自画面**：翻开的暗子必须由 Web16 或 OCR 读出并构成唯一合法着法，不由规则猜测。
2. **轮次分开取证**：棋子布局不自动等于轮次确认；中途接入以可确认的合法走子或用户指定为准。
3. **中间落点不是最终落点**：稳定性、合法续着与身份识别共同约束动画帧。
4. **输入提交不等于成功**：事务持久化，已发出的部分输入不盲目重发。
5. **恢复不覆盖证据**：同局校正保留前后事件；替换新局面前保存旧记录。
6. **单一 30 秒预算**：截图、识别、搜索、输入、确认共用一条单调时钟；重定位/校正不重置。

## 持久化与生命周期

- `MainWindow.ExternalJieqi.cs` 按窗口 Id 持久化会话、逻辑基线、视觉基线与输入事务；事件日志写入 `jieqi-history/`，捕获追踪写入 `diagnostics/`。
- `JieqiHistoryStore` 以容量有界的单写入队列保持顺序，写前冻结快照；日志末行崩溃不完整时前面事件仍可读。
- 窗口关闭先设关闭标志并取消，等待清理任务释放引擎、会话与捕获，再真正退出；异步入口对重复点击、关闭期间返回和旧请求晚到都要处理。
- `JieqiTakeoverState` 是不可变投影，视图只读它；fixture 可在无会话/引擎/捕获的情况下渲染，供预览与截图测试使用。

## 识别运行时

`InferenceModel` 管理 CPU ONNX 会话、串行门与预热；Web16 通过 `OpenCpu` 固定 CPU（硬件后端曾静默输出错误结果），OCR 也只用 CPU。`OrtRecognitionSession` 管理输入形状与元数据。识别器不依赖 Avalonia，也不针对特定皮肤分支。

## 当前平台

交付与 CI 验证目标是 **Windows x64**：`verify.yml` 的 fast / sessions / recognition / full 四个 Job 均在 windows-latest 运行；随包 AB-JChess 仅 Windows x64。macOS 平台桥接源码保留但未作为当前交付阻塞。详见[开发指南](development.md)。
