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
| 交付 Commit | `e50058890925a3536bcbf25c43f66c72b185d2ef` |
| 分支 | `feature/jieqi-external-takeover` |
| Verify Run ID | `47604041214` |
| Windows 正式构建 Run ID | `47604041152`（success） |
| 依赖/资产审计 Run ID | `47604041154`（success） |
| Windows 全量测试 | 849 通过 / 3 失败 / 14 跳过（共 866） |
| 失败项 | 仅 3 个基线布局测试：`FlatWorkspaceLayoutTests(1200×700)` 与 `ExternalWorkspaceLayoutTests(1200×700 / 1360×880)`，与基线失败消息一致，非本次回归 |
| Windows 快速组 / 识别组 | 均 success |
| macOS / Linux | 因既有 NU1004 锁文件不一致（`Microsoft.ML.OnnxRuntime` 条件引用）在 restore 阶段失败，与本次改动无关，基线运行同样失败 |

正式 Windows 构建包为此前约定的产物，不覆盖 `F:\deveta_verify` 等历史验证材料。
