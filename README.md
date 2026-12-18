# Paddi象棋 · PaddiChess

> [!IMPORTANT]
> **Paddi象棋永久免费。作者不销售付费版，谨防冒充官方的收费版本。**
>
> 如果你觉得好用，可以 **[❤️ 给作者一点小小的赞助心意](https://paddisoft.com/creators/paddi#creator-support-title)**。
>
> 赞助完全自愿，不影响功能使用。

**Paddi象棋是一个只做揭棋（暗棋）自动接管的桌面客户端**，基于 .NET 10 + Avalonia。它定位电脑端棋牌窗口，在本机识别揭棋局面并用随包的 AB-JChess 引擎思考，经你确认后自动落子；识别、引擎与输入全部在本机完成，不上传截图，也没有模型 API。

[发行版本](https://github.com/PaddiSoft/PaddiChess/releases) · [使用与文档](docs/README.md) · [构建与测试](docs/development.md) · [问题反馈](https://github.com/PaddiSoft/PaddiChess/issues) · [参与贡献](CONTRIBUTING.md)

> 本项目当前只面向 **Windows x64** 交付与验证。macOS 的平台桥接源码仍保留，但随包揭棋引擎仅支持 Windows x64，当前界面也没有指定外部引擎路径的入口。

## 可以做什么

- **只做揭棋接管**：主界面就是一页揭棋接管工作台——选窗口、连接并同步、开始/停止接管、暂停并校正、开新局。
- **本机识别**：电脑版 Web16 揭棋模型整盘判读 90 格；低置信或翻开的暗子用随包中文 OCR 复核。识别固定在 CPU 上运行，追求结果可复现。
- **身份池与暗子规则**：暗子按所在起始格角色走子；翻开后的身份只来自画面识别，不由程序猜测。吃掉的暗子身份不明时按"未知吃子"处理。
- **证据驱动的接管**：只有静止画面上唯一确认的合法着法才提交；动画、揭示特效、读不出的格子都记为"待定"而不猜、不暂停到人工介入。30 秒回合预算贯穿截图、识别、搜索、输入与确认各阶段。
- **本地历史与样本**：每局保存棋谱、身份池、识别候选与输入/确认事件；人工纠正的识别结果作为失败样本留在本机，用于后续模型改进。

本分支已经把普通象棋、多引擎插件、模型 API、开局库、音效、皮肤等与揭棋无关的功能、代码、模型与引擎全部移除。

## 下载与安装

从 [GitHub Releases](https://github.com/PaddiSoft/PaddiChess/releases) 下载 Windows x64 便携包，完整解压后运行 `Paddi象棋.exe`。发布包自带 .NET 运行时、AB-JChess 引擎与 NNUE、OCR 模型，无须另装 .NET。

- **电脑版揭棋识别模型（Web16 ONNX）是本机运行资源**，因体积较大不随仓库或安装包分发。请把它放到安装目录的 `Assets/Recognition/web16/jieqi_web16_stage2.onnx`；缺失时连接会明确报错，不会静默改用其他模型。
- 保留包内 `Engine`、`Assets` 与同目录 DLL，不要只复制可执行文件。
- 外部接管需要屏幕录制与辅助功能/输入权限；授权、更新与目录说明见[安装指南](docs/installation.md)。

## 第一次使用

1. 打开应用，顶部若出现权限门，按提示完成屏幕录制与辅助功能授权，返回后会自动重新检测。
2. 在"目标"下拉里刷新并选择揭棋窗口，点 **① 连接并同步**。程序定位棋盘、等待画面落定并读取当前局面；朝向无法判定时会提示用"暂停并校正"确认。
3. 核对接管方、轮到哪方、局面摘要与身份池。识别有误就用 **暂停并校正** 在页内草稿里逐格修正、调整吃子信息，再点"应用校正并继续"。
4. 点 **开始接管** 后程序持续观察、在你方回合请求引擎并自动落子；**暂停并校正 / 停止** 可随时接管回来。
5. 新的一局用 **新局**；局面需要整体重来时用 **以当前画面重建新根**（需两次点击确认）。

完整操作与故障处理见[揭棋接管](docs/jieqi-takeover.md)与[排查指南](docs/troubleshooting.md)。

## 如何避免在错误局面上落子

- **暗子身份只来自画面**：移动后翻开的身份必须由整盘 Web16 或单字 OCR 读出，并构成唯一的合法着法；读不出时该帧记为"待定"，继续观察，5 秒后只请人校正那一格，绝不按规则补一个身份。
- **提交靠两帧静止画面**：同一步着法要在两帧静止画面上一致、且整盘身份唯一对应，才会写入棋谱、扣减身份池并换基准帧。
- **发前再核验**：发送输入前会重新取帧、核对最新棋子与轮次；部分已发送的输入不会盲目重发。
- **30 秒单一预算**：所有阶段共用一条单调时钟，重新识别、重新定位或人工校正都从同一回合剩余时间扣减，不会各自加总超时。

这些核验覆盖已知回归场景，不能保证任意字体、特效、模糊画面或第三方输入方式都兼容。详见[已知限制与排查](docs/troubleshooting.md)。

## 引擎、模型与数据

- **引擎**：随包 AB-JChess（Windows x64，独立 UCI 进程），FEN 携带棋盘、行棋方、身份池与计数，并回放已确认着法；来源与许可见 `Engine/AB-JChess/`。
- **识别**：Web16 Stage2 16 类揭棋模型（本地 CPU 运行，SHA256 固定），单字 OCR 用 PP-OCRv5 mobile（随包）。模型与预处理细节见[棋盘识别](docs/recognition.md)。
- **数据**：设置、会话、身份池基线、视觉基线、输入事务、事件日志与失败样本都保存在本机用户数据目录，不上传。位置与内容见[数据与隐私](docs/privacy-and-data.md)。

## 从源码运行

需要 `global.json` 指定的 .NET 10 SDK；Windows 还需 PowerShell。仓库内随附 OCR 模型、CI 构建清单与固定资源；Web16 ONNX 为本地运行资源，不随仓库分发。

```bash
git clone https://github.com/PaddiSoft/PaddiChess.git
cd PaddiChess
bash scripts/verify.sh
dotnet run --project PaddiChess/PaddiChess.csproj --configuration Release --no-restore
```

`verify.sh` 执行资源/哈希检查、锁定依赖还原、Release 构建和完整测试，并保存日志与 TRX。通过数量、平台跳过项与发布包验收以对应 Release 的实际记录为准；交叉编译成功不等于实机对局通过。

工程分为 `Core / Engine / External / Services / Sessions / UI`，业务程序集不引用 Avalonia。架构、线程与取消约定见[工程架构](docs/architecture.md)，环境与测试见[开发指南](docs/development.md)。

## 文档导航

| 文档 | 内容 |
| --- | --- |
| [安装指南](docs/installation.md) | 下载、权限、目录、Web16 模型放置与更新 |
| [揭棋接管](docs/jieqi-takeover.md) | 当前接管流程、三态观察、暗子身份与测试 |
| [棋盘识别](docs/recognition.md) | Web16 + OCR、CPU 固定、置信度与实测范围 |
| [数据与隐私](docs/privacy-and-data.md) | 本机文件、事件日志与失败样本 |
| [工程架构](docs/architecture.md) | 模块边界、数据流、状态与生命周期 |
| [开发指南](docs/development.md) | 资源、构建、测试、锁文件与打包 |
| [排查指南](docs/troubleshooting.md) | 识别、输入、权限与引擎常见问题 |
| [历史模型与研究报告](docs/README.md#历史模型与研究报告) | Web16 训练/评测与揭棋接管可靠性研究的存档 |

## 许可与致谢

Paddi象棋应用代码采用 [AGPL-3.0](LICENSE)。第三方引擎、权重、OCR 模型和其他组件保留各自许可与来源说明；项目许可证不替代这些许可。

- AB-JChess（揭棋引擎）：随包 exe、NNUE 与许可/来源见 `AB-JChess.20261127/`，发布包内位于 `Engine/AB-JChess/`。引擎派生自 Pikafish/Stockfish，按其 GPLv3 与第三方声明使用。
- Web16 揭棋模型：来源、SHA256 与许可见 [模型来源](PaddiChess/Assets/Recognition/web16/SOURCE.md)；训练/评测见[评估报告](PaddiChess/Assets/Recognition/web16/evaluation_report.md)。
- PaddleOCR / RapidOCR：[中文 OCR 来源](PaddiChess/Assets/Ocr/SOURCE.md)与随包 Apache-2.0 声明。
- Avalonia、SkiaSharp、ONNX Runtime 及其他依赖：版本由项目文件、锁文件与[第三方声明](PaddiChess/Packaging/ThirdParty/README.md)固定。
- [品牌资源](PaddiChess/Assets/Brand/README.md)另有来源说明。

缺陷和建议请提交 [Issue](https://github.com/PaddiSoft/PaddiChess/issues)。安全问题先阅读 [SECURITY.md](SECURITY.md)，不要在公开 Issue 中粘贴凭据或含个人数据的日志。
