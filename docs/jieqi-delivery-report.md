# 揭棋模式自动接管 — 交付报告
> **历史记录**：本文是当时的过程/验收记录，其中提到的旧模型、旧引擎、旧 UI 流程或旧测试数据只对应写作时的版本，不代表当前揭棋专用代码。当前以 [README](../README.md) 与 [揭棋接管文档](jieqi-takeover.md) 为准。

分支:`feature/jieqi-external-takeover`(fork:schema12/PaddiChess,保留与上游 PaddiSoft/PaddiChess 的 fork 关系)
基线:upstream/main · 分支提交数:29 · 最终提交:`904bc2c`
日期:2026-11-30 · 本报告未创建任何官方 GitHub Release 或 Tag(按任务书要求)

## 一、功能完成情况

按任务书逐项对照(全部在分支上实现,未经人工确认不合并 main):

| 任务书要求 | 状态 | 落点 |
| --- | --- | --- |
| AB-JChess 作为唯一揭棋搜索引擎(独立进程,非 Pikafish) | ✅ | `Engine/JieqiEngineClient.cs`(UCI 客户端)、`AB-JChess.20261127/`(随包) |
| 复用既有外接接管能力(截屏/识别/鼠标),不改写既有模块 | ✅ | `External/` 仅新增文件;普通象棋路径未改动(回归全绿) |
| 揭棋 FEN 状态层(暗子、身份池、亮子扣减) | ✅ | `Core/JieqiGame.cs`(`JieqiIdentityPool`、`JieqiMove`、TryMove/TryMoveToken/ValidateIdentityBookkeeping) |
| 暗子识别 + 身份池维护;未知身份吃子不猜测 | ✅ | `External/JieqiRecognition.cs`;未知暗子被吃只记数量,不扣身份池 |
| 中途接管 + 被吃信息修正 UI(分型 known + 未知数量) | ✅ | `Views/JieqiSetupWindow`(棋盘逐格校对 + 吃子输入 + 身份池推导 + 一致性校验) |
| 接管会话循环(等待→确认→读盘→决策→落子→复核) | ✅ | `Sessions/JieqiTakeoverSession.cs`(两帧稳定确认、发送前复核、20 秒未确认即暂停) |
| 人工重同步/校对,不确定状态暂停,绝不盲发点击 | ✅ | 暂停相位 `PausedVerification/PausedAmbiguity`;Escape 按下即中断 |
| 失败样本收集(仅本地、可关闭、有上限) | ✅ | `Services/JieqiSampleStore.cs`(上限 200,`AppPreferences.JieqiSampleCollection`) |
| 云端构建(无本地 .NET SDK) | ✅ | GitHub Actions(见下) |
| Windows x64 产物 + SHA256 | ✅ | artifact `PaddiChess-Windows-x64-jieqi`(见第四节) |
| 不创建 Release/Tag、不自动合并 | ✅ | 构建工作流仅上传 artifact,无 release 步骤 |

会话安全语义(与任务书"所有不确定状态暂停"对应):
- 每个变化需两次稳定观察(动画保护)才提交;
- 引擎落子前重新截屏确认画面稳定,不稳定则延后发送;
- 已发送着法 20 秒未在棋盘确认 → 暂停,不重复点击;
- 识别出"轮到接管方时的外部落子"或"待确认期间的其他变化" → 暂停人工核对;
- 揭棋着法与身份池不一致的变化一律不提交。

## 二、识别效果(实测,非估计)

12 张真实天天象棋(手机端)揭棋对局截图、逐格真值对比(夹具与来源记录在
`PaddiChess.Tests/Fixtures/jieqi-board-source.md`),使用与发布版一致的预处理与路由:

| 指标 | 实测值 |
| --- | --- |
| 明子身份+阵营正确率 | 约 49%(66/134) |
| 暗子经规则路由识别 | 约 9–11%(15–19/167) |
| 暗子被误读为明子 | 约 55% |
| 空位正确率 | 约 90%(699/779) |
| 整盘完全正确 | 0/12 |

同一识别模型在桌面端普通象棋对照集上为 15/16 整盘正确,说明测量管线无误;
差距来自模型从未见过揭棋暗子背面(带色环图案),且天天象棋手机端棋盘风格偏离训练分布。
因此 v1 的安全设计是:**连接后的校对窗口必须逐格人工确认(含全部暗子候选)才能开始接管**;
接管中的识别错误会被"合法着法匹配"拦截并暂停,不会直接产生错误落子。
彻底解决需用真实揭棋数据重训识别模型,`JieqiSamples` 本地样本机制为此积累数据。

## 三、引擎效果

- AB-JChess 20261127 Windows x64 随包:exe SHA256 `bd89336a25c51b79fff7cdbfe82f8026526a6e22df2e5867ca1f322e6760e0da`,
  NNUE SHA256 `26f4fc895f20f2fd76a0965118782298246fbe0ba70b996badb1b58cffeb6040`
  (来源与验证记录:`AB-JChess.20261127/SOURCE.md`,GPL-3.0,合规随包许可与声明文件)。
- 引擎语义经真实 UCI 会话验证:4–6 字段揭棋 FEN、`position fen … moves …` 回放、
  暗子着法返回 4 字符坐标(身份由外部解析)、身份后缀与吃子后缀格式、池顺序 RACPNB。
- 会话内引擎着法先经 `JieqiGame.IsMoveReachable` 本地合法性校验再发送,不符即暂停。
- CI 中两个真实引擎集成测试(Windows,`WindowsRuntimeFact`)通过:初始局面暗子搜索返回合法着法、
  中途局面带身份回放后搜索与局面一致。

## 四、云端构建与最终成品

| 工作流 | 结果 | 链接 |
| --- | --- | --- |
| Verify(Windows/macOS/Linux,`-warnaserror` 构建 + 全量回归) | ✅ success | https://github.com/schema12/PaddiChess/actions/runs/46318541039 |
| Dependency and asset audit(依赖清单 SHA256 强制校验) | ✅ success | https://github.com/schema12/PaddiChess/actions/runs/46318540974 |
| Build Windows x64 artifact (jieqi feature) | ✅ success | https://github.com/schema12/PaddiChess/actions/runs/46318540963 |

测试统计(Verify 最终提交 `904bc2c`,0 失败):

| 平台 | 通过 | 跳过(平台条件) | 失败 | 总计 |
| --- | --- | --- | --- | --- |
| Windows x64(全量) | 801 | 14 | 0 | 815 |
| Windows x64(推理设备套件) | 56 | 0 | 0 | 56 |
| macOS arm64 | 798 | 9 | 0 | 807 |
| Linux X11 | 796 | 11 | 0 | 807 |

新增揭棋测试:`JieqiGameTests`(18 项)、`JieqiTakeoverTests`(映射/追踪器/会话循环)、
`JieqiEngineTests`(真实引擎 2 项 + 样本库)、`JieqiFixtureRecognitionTests`(12 张真实截图管线测试);
既有普通象棋测试全量保留并通过(回归未破坏)。

构建产物(Actions artifact,需登录 GitHub 下载):

- 名称:`PaddiChess-Windows-x64-jieqi`
- 内容:自包含 win-x64 目录压缩包(内含 `Engine/AB-JChess/` 引擎、NNUE、LICENSE、
  THIRD_PARTY_NOTICES.md、SOURCE.md、使用说明)+ `.sha256` 校验文件
- 大小:282,414,869 字节(约 269 MB)
- zip SHA256:`91837e2d5af66455d57dd04c18c812b1008434ad61609f4bac2b1ea989f4fdf9`
  (工作流内生成,下载后本地重算一致)

## 五、诚实限制与后续建议

1. **识别模型是当前最大短板**(见第二节实测):暗子背面分类缺失导致整盘正确率 0/12。
   当前设计把风险压在"人工逐格校对 + 合法性拦截"上,可用但每局首次连接需要人工核对全部暗子。
   建议下一步:收集 `JieqiSamples` 后重训识别模型(暗子背面类)。
2. 引擎强度未做等级分评测;AB-JChess 为 GPL-3.0,与 PaddiChess(AGPL-3.0)的合规方式为
   独立进程 + 随包独立许可文件(已按此实现)。
3. 仅支持 Windows x64 随包引擎;其他平台需在设置中指定 AB-JChess 程序路径。
4. 被吃暗子的身份可见性取决于目标平台界面;不可见时按未知身份处理,不猜测(任务书要求)。
5. 本报告所有数字来自 CI 实测与本地夹具测量;未做真人实机对局测试(任务书允许
   "不编造实机测试结果"),实机验证建议按 `docs/jieqi-takeover.md` 的接管流程在
   天天象棋/真实对局中逐步进行。
