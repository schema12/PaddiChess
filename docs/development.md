# 构建、测试与打包

[文档目录](README.md) · [工程架构](architecture.md) · [贡献指南](../CONTRIBUTING.md)

## 工具与平台

- .NET 10 SDK：`global.json` 以 `10.0.100` 为基准，允许兼容的后续 feature band，不使用预览版。
- Windows x64：.NET 10 SDK、PowerShell 5 或更新版本、Python 3、Bash。随包揭棋引擎 AB-JChess 为预构建二进制，不需要编译本机规则组件。
- 本项目当前以 **Windows x64 桌面端为唯一开发与交付目标**；macOS / Linux 不作为当前交付阻塞，不为跨平台构建修改依赖、锁文件或架构。

## 获取源码与资源

```bash
git clone https://github.com/PaddiSoft/PaddiChess.git
cd PaddiChess
```

| 资源 | 路径 | 来源/校验 |
| --- | --- | --- |
| AB-JChess 引擎 + NNUE | `AB-JChess.20261127/`（发布时链接为 `Engine/AB-JChess/`） | [来源与许可](../AB-JChess.20261127/SOURCE.md)，SHA-256 见 `Packaging/runtime-assets.json` |
| OCR 模型 | `PaddiChess/Assets/Ocr/ch_PP-OCRv5_rec_mobile.onnx` | [来源与许可](../PaddiChess/Assets/Ocr/SOURCE.md) |
| Web16 揭棋模型 | 本地放置于安装目录 `Assets/Recognition/web16/jieqi_web16_stage2.onnx` | [来源、SHA-256 与许可](../PaddiChess/Assets/Recognition/web16/SOURCE.md)；**不随仓库分发** |
| 测试样本 | `PaddiChess.Tests/Fixtures/` | 12 张真实揭棋截图及来源说明，`*.png` 随仓库提供 |

发布按目标 RID 选择资源；Windows 包必须包含 AB-JChess 与 OCR，且不得混入其他平台二进制或旧模型。资源版本与清单哈希匹配，不能用"最新"模型/权重随意替代。应用代码许可不覆盖资源许可：引擎按 GPLv3 及随附声明使用，OCR 按 Apache-2.0 使用。

## 本地验证

```bash
# 资源/哈希/依赖清单检查 + 还原 + Release 构建 + 完整测试（需要相应平台）
bash scripts/verify.sh

# 快速逻辑组（规则、状态、ViewModel；约 2 分钟）
bash scripts/test-fast.sh
```

`scripts/verify.sh` 依次执行：

1. 检查 `dotnet`、Python、Clang 及宿主工具（脚本按自身平台判断执行范围）。
2. 校验 OCR 与 AB-JChess 的 SHA-256、关键夹具存在，运行 `verify-dependency-inventory.py`。
3. `dotnet restore PaddiChess.slnx --locked-mode`。
4. Release 构建，`-warnaserror`。
5. 在该构建上运行完整测试，保存 TRX 于 `artifacts/verification/<运行标识>/`。

默认不向真实游戏发送输入；CI 设置 `PADDI_TEST_NATIVE_INPUT=1` 时仅操控测试自建窗口。通过数、跳过数和运行平台应一起记录；交叉编译不等于实机通过。

```bash
# 运行
dotnet run --project PaddiChess/PaddiChess.csproj --configuration Release --no-restore

# 单独页面预览（不启动 MainWindow/引擎/会话）
Paddi象棋.exe --ui-preview jieqi --state observing --size 1360x880 --shot out.png
Paddi象棋.exe --ui-preview jieqi-setup --shot setup.png
```

## CI 验证范围

[`.github/workflows/verify.yml`](../.github/workflows/verify.yml) 全部在 windows-latest 运行，按风险拆分并保存日志/TRX：

| Job | 范围 |
| --- | --- |
| `windows-fast` | 纯规则/状态/ViewModel/输入坐标，与 `scripts/test-fast.sh` 一致 |
| `windows-sessions` | 会话、捕获、输入、Headless UI，独立 Job + mini dump + `--blame-hang-timeout` |
| `windows-recognition` | ONNX/OCR 与真实识别样本，固定 CPU 设备 |
| `windows-full` | 全量测试，权威结果，防止分组清单遗漏 |

测试工作流与 Windows 打包工作流（`build-windows-artifact.yml`、`package-windows-release.yml`）分离；运行测试不生成安装包。Web16 ONNX 不随包分发：打包时若发现会删除并断言不存在；OCR 必须存在。

UI 调度测试用 `AwaitedUiSession` 显式等待 `Func<Task>`，避免 Avalonia Headless 把未解包 Task 当普通结果。测试可通过 `PADDI_SETTINGS_PATH` 隔离偏好与历史，不影响个人配置。

## 锁文件

[`Directory.Build.props`](../Directory.Build.props) 启用 nullable、分析器、确定性构建与 NuGet 锁文件。常规构建使用 `packages.lock.json`，跨平台发布使用 `packages.<RID>.lock.json`。有意升级依赖时检查项目引用与锁文件差异，再完整验证；常规验证与打包不自动改写依赖锁。

## 打包

桌面端包由 Windows 工作流产出（也保留 `PaddiChess/Packaging/package.sh` 的多目标脚本，但当前交付目标为 Windows x64）：

```bash
PADDI_SIGN_IDENTITY=- bash PaddiChess/Packaging/package.sh windows
```

`PADDI_SIGN_IDENTITY=-` 为 ad hoc 签名；正式签名与公证由发布环境提供，不要把私人证书提交仓库。Windows ZIP 需保持 UTF-8 文件名与完整目录；发布前核对可执行文件架构、内置资源与许可，不混入其他平台程序、个人设置或棋谱。

Web16 ONNX 由使用者放到安装目录，覆盖解压不会删除；`使用说明与推荐设置.txt` 随包说明这一要求。

## 发布前检查

```bash
python3 scripts/audit-publication.py
python3 scripts/verify-dependency-inventory.py
python3 scripts/audit-publication.py --release dist/Paddi象棋-Windows-x64.zip
```

检查仅打印相对路径与问题类别，不回显凭据。第三方包许可正文与 notices 位于 `Packaging/ThirdParty`，随发布复制；更新依赖后运行 `python3 scripts/collect-dependency-licenses.py` 并审核来源变化。发布文件默认不含模型、API 地址或个人设置。
