# PaddiChess Web16 Beta 最终发布报告
> **历史记录**：本文是当时的过程/验收记录，其中提到的旧模型、旧引擎、旧 UI 流程或旧测试数据只对应写作时的版本，不代表当前揭棋专用代码。当前以 [README](../README.md) 与 [揭棋接管文档](jieqi-takeover.md) 为准。

日期：2026-12-03
任务：推送功能分支、Release 分发模型、Windows Beta 构建与缓存、Beta 发布
结果：**全部完成**

---

## 一、Git 推送

| 项 | 内容 |
|---|---|
| 推送分支 | `feature/jieqi-external-takeover` |
| 推送前远程 | `f982995` |
| 最终本地/远程 HEAD | `7eb977e784f04c21ce84638ff00711585ae01090` |
| 本次新增提交数 | 2（`ebf8377` 主交付 + `7eb977e` CI 修复），相对原远程共领先 4 个提交 |
| Tag | `v1.0.19-beta.1`，指向 `7eb977e` |
| 约束遵守 | 未合并 main、未发布 Stable、未强制推送、未改写历史 |

推送认证：使用用户重新登录后的 `gh`（schema12，scopes repo/workflow）；Git 推送经 `gh auth setup-git`，因环境代理 SSL 问题使用 `http.sslBackend=openssl` 完成。全程未输出 Token、未终止凭证进程。

### 提交内容（38 个文件，ebf8377）
- Web16：`PaddiChess/External/JieqiBoardClassifierWeb16.cs`、暗子规则映射、配置/UI、`runtime-assets.json`、csproj 递归打包
- Web16 资产（仅文档，不含模型）：`Assets/Recognition/web16/{SHA256.json,SOURCE.md,evaluation_report.md,training_history.json}`
- CI：新构建工作流、缓存、Release 下载校验
- 版本：`Directory.Build.props` → `1.0.19-beta.1` 及 8 个 lock 文件同步
- 测试/文档：`JieqiTakeoverTests.cs`、`evaluate_web16_holdout.py`、人工真值与独立评测报告等

**未提交**：ONNX（112.9MB）、`.pth`、295MB 训练包、原始截图、Notebook、HTML 对照页、`.zcode/`、缓存/临时文件。暂存区已验证无 `.onnx`/`.pth`。

---

## 二、模型 Release 分发

| 项 | 内容 |
|---|---|
| Release 地址 | https://github.com/schema12/PaddiChess/releases/tag/v1.0.19-beta.1 |
| Tag | `v1.0.19-beta.1`（固定引用，不用 latest） |
| 状态 | Pre-release（draft=false, prerelease=true） |
| 模型资产 | `jieqi_web16_stage2.onnx`，112,897,910 字节 |
| 校验文件 | `jieqi_web16_stage2.sha256`，90 字节 |
| 完整 SHA256 | `618277a3feaf9cbf8869878774c589374bc1b3047f818ca35e013bd8904e148a`（从本地实际模型重算，已上传校验文件） |
| 存储方式 | GitHub Release 资产，不进 Git、不用 LFS |

Release 中另有 Windows 安装包与 `.sha256`（见第五节）。

---

## 三、Windows 构建

| 项 | 内容 |
|---|---|
| 工作流 | `Build Windows x64 artifact (jieqi Web16 Beta)` |
| 运行地址 | https://github.com/schema12/PaddiChess/actions/runs/47091535595 |
| 结果 | **success**（head `7eb977e`） |
| 触发 | push 到 feature 分支自动触发；tag push 重新指向后第二次构建成功 |

关键步骤结果：
- Zig 0.13.0 安装/校验：成功（缓存首次 miss，构建后已保存）
- Web16 ONNX 从 Release 下载 + SHA256 校验：成功（首构建从 Release 下载，日志显示 `Web16 ONNX verified: 618277a3...e148a`，size 112897910）
- `verify-dependency-inventory.py`：成功（含 ONNX 资源哈希校验）
- source 审计：findings 空（已修正为下载前执行，避免把运行时模型当源码）
- release 审计：findings 空（333 文件）
- 自包含发布 + 资源清单校验：成功
- 工件上传并追加到 Release：成功

修复记录：首构建 `ebf8377` 失败于 `audit-publication.py` source 模式把下载到源码树的 ONNX 判为超限源文件的误报；用最小修复 `7eb977e`（将 source 审计移到模型下载前、保留 release 审计）后成功。未扩大修改范围。

---

## 四、构建缓存

| 缓存 | 路径 | Key | 本次状态 | 失效条件 |
|---|---|---|---|---|
| NuGet | `~/.nuget/packages`、`~/.local/share/NuGet/http-cache` | `Windows-nuget-<hashFiles: global.json, Directory.Build.props, Directory.Packages.props, **/*.csproj, **/packages.*.lock.json>` | 首次 miss → 已保存 | 依赖/SDK/项目文件变化 |
| Zig 0.13.0 | `${{ runner.temp }}/zig` | `Windows-zig-0.13.0` | 首次 miss → 已保存 | Zig 版本变化 |
| Web16 ONNX | `${{ runner.temp }}/web16-model` | `web16-onnx-618277a3...e148a`（完整 SHA256） | 首次 miss → 已保存 | 模型 SHA256 变化 |

三个缓存均在本次成功保存（日志 `Cache saved with key: ...`）。下次同依赖构建应命中，省去 NuGet 还原、Zig 下载与 108MB 模型下载。缓存仅加速，模型权威来源始终是 Release 资产；即使缓存丢失也会重新从 Release 下载并校验 SHA256。

---

## 五、Windows 工件验收

| 项 | 内容 |
|---|---|
| 工件 | `PaddiChess-Windows-x64-jieqi.zip`，414,034,707 字节 |
| 下载链接 | Release 资产页（同上） |
| ZIP 完整性 | `testzip()` = None，344 个文件 |
| 包内 Web16 ONNX | `PaddiChess-Windows-x64/Assets/Recognition/web16/jieqi_web16_stage2.onnx`，112,897,910 字节 |
| **包内 ONNX SHA256** | `618277a3feaf9cbf8869878774c589374bc1b3047f818ca35e013bd8904e148a` — **与 Release 资产完全一致** |
| 普通象棋模型 | `xiangqi-nano-v3.onnx` 31,101,356 B，SHA256 `da66ba98...471298`（未变） |
| 17 类揭棋模型 | `jieqi17-v2.onnx` 31,335,984 B，SHA256 `e1b3c6dd...2834a`（未覆盖） |
| `.pth` 检查 | 包内 0 个 `.pth` 文件 |
| 揭棋引擎 | `Engine/AB-JChess/` 含 exe + NNUE + 许可证，CI 校验通过 |
| Web16 默认 | `JieqiUseWeb16Model` 无默认 true（默认关闭），保留人工校对 |

### Windows 模型加载验证
从下载的安装包中提取 ONNX，在 Windows 上用 ONNX Runtime 1.23.2 实测：
- 加载：成功，约 1.42 s
- 输入 `[1,3,315,280]`、输出 `[1,90,16]`，与集成预期一致
- 单张推理：成功，约 0.27 s（零输入张量）

说明：已完成"包内模型可在 Windows 上加载并推理"验证；未运行完整 GUI 启动流程（本机缺少 Zig 原生组件与图形交互环境），此点如实说明。

---

## 六、功能状态

- Web16 适配器、暗子 `DarkRole()` 映射、规则/低置信拒识、配置 UI 均已随代码推送并在 CI 编译通过。
- 普通象棋 16 类与 17 类揭棋路径未改动，模型哈希与包内文件均未变。
- Web16 默认关闭（`JieqiUseWeb16Model` 默认 false）。
- 此前聚焦回归 55/55 通过的结果保留；本轮 CI 未重复跑测试子集（构建工作流只做发布构建，verify 工作流独立）。
- B012/B015 独立评测（539/540、整盘 5/6、暗子规则 101/101）为最终模型结果，本轮未改模型。

## 七、Release 资产总览

`https://github.com/schema12/PaddiChess/releases/tag/v1.0.19-beta.1`

| 资产 | 大小 |
|---|---|
| `jieqi_web16_stage2.onnx` | 112,897,910 B |
| `jieqi_web16_stage2.sha256` | 90 B |
| `PaddiChess-Windows-x64-jieqi.zip` | 414,034,707 B |
| `PaddiChess-Windows-x64-jieqi.zip.sha256` | 100 B |

用户下载 Windows Beta 安装包即可使用，Web16 ONNX 已置于正确运行时目录，无需额外下载模型。
