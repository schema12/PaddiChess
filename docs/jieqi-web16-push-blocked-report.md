# PaddiChess 功能分支推送与 Windows 构建尝试报告
> **历史记录**：本文是当时的过程/验收记录，其中提到的旧模型、旧引擎、旧 UI 流程或旧测试数据只对应写作时的版本，不代表当前揭棋专用代码。当前以 [README](../README.md) 与 [揭棋接管文档](jieqi-takeover.md) 为准。

日期：2026-12-03
任务：推送 `feature/jieqi-external-takeover` 并触发 GitHub Actions Windows 构建（已获明确授权）
结论：**未执行推送、未触发构建**。存在两个阻塞（一为硬性技术限制，一为本次操作导致的认证异常）。

---

## 一、推送前检查结果（已完成）

| 检查项 | 结果 |
|---|---|
| 当前分支 | `feature/jieqi-external-takeover` ✓ |
| 本地 HEAD | `56e6c5a0eed7f726302e6c9573bc7fabd9aeae27` |
| 远程分支 | 会话开头经 gh API 确认停在 `f982995a0c03745648f49bec9ada55a6021cabd3` |
| 提交关系 | 本地领先远程 2 个提交（`772f2b7`、`56e6c5a`）+ 大量未提交工作区修改；无反向远程提交 |
| 工作区修改 | 14 个已跟踪文件修改 + 若干未跟踪目录/文件（详见第三节） |
| 对应工作流 | `build-windows-artifact.yml`（active，会自动在 feature 分支 push 时触发，自包含 win-x64，含 Zig 安装、ONNX 入包校验、资源审计） |
| 敏感信息扫描 | 对 Web16 新增/修改源码、文档、真值、脚本扫描 `ghp_`/`github_pat_`/私钥/password/token/api-key，**未发现**敏感信息 |

fetch 远程失败：`remote: invalid credentials` / 后续 `could not read Username`。未能完成 fetch 同步确认（见第四节认证异常）。

---

## 二、ONNX 大文件处理检查（决定性阻塞）

| 检查项 | 结果 |
|---|---|
| ONNX 实际大小 | `112,897,910` 字节 = **107.67 MiB** |
| GitHub 普通 Git 单文件硬限制 | 100 MiB = 104,857,600 字节；本文件**超限 8,040,310 字节** |
| `.gitattributes` | 仅含 ThirdParty `-text` 规则，**无任何 LFS filter** |
| `git lfs ls-files` | 空 — **没有任何文件由 LFS 管理** |
| `git check-attr filter` ONNX | `filter: unspecified` — 未被 LFS 跟踪 |
| 本地 LFS 配置 | 仅 `lfs.repositoryformatversion=0`，无 LFS 存储配置 |
| 仓库现有大文件处理方式 | 开放书籍 `guagudao-20261118.xqb.gz` 91 MiB、NNUE 24/48 MiB 均为**普通 git 跟踪**，全部压在 100 MiB 以下；全仓无 LFS 先例 |
| GitHub LFS 配额/上传能力 | 因认证异常未能查询（但即便有 LFS，也需用户批准引入，用户明确禁止擅自引入新存储方案） |
| Actions checkout | 所有工作流均为 `actions/checkout@v4`，**无 `lfs: true`** — 即便文件进了 LFS，CI 也不会拉取实体 |
| 模型下载/CI 资源获取机制 | **不存在**：无 `releases/download` URL、无 CI 下载步骤；`runtime-assets.json` 仅声明仓库内相对路径 |

**结论**：按照任务约束「没有配置 LFS 时不得用普通 Git 推送该大文件，不得擅自修改历史或引入新的付费存储方案；先检查是否有可用的模型下载或 CI 资源获取机制；没有可行方案时集中报告具体阻塞，不得构建缺少模型的假完整安装包」——不存在可行方案，因此**不推送、不触发会产生缺模型假包的构建**。

即便绕过认证问题强行 `git push`，GitHub 会以 `File ... is 112.9 MB; this exceeds GitHub's file size limit of 100 MB` 拒绝；即便改用 LFS，也还需：用户批准 LFS 配额方案、创建 LFS 跟踪规则并重追踪文件、为所有工作流 checkout 增加 `lfs: true`、重新验证资源清单哈希。这超出本次授权范围（用户明确禁止改历史/引入付费方案）。

---

## 三、待提交文件清单（已整理，未提交）

应包含（Web16 最终交付必要项）：
- 已跟踪修改 14 项：`PaddiChess.Tests/JieqiTakeoverTests.cs`、`PaddiChess/External/JieqiRecognition.cs`、`PaddiChess/Packaging/runtime-assets.json`、`PaddiChess/PaddiChess.csproj`、`PaddiChess/Services/AppPreferences.cs`、`PaddiChess/Sessions/JieqiTakeoverSession.cs`、`PaddiChess/Views/` 下 5 个文件、`PaddiChess/packages.lock.json`、`docs/jieqi-v2-web-evaluation.md`
- 新增：`PaddiChess/External/JieqiBoardClassifierWeb16.cs`、`PaddiChess/Assets/Recognition/web16/`（ONNX + SOURCE.md + SHA256.json + evaluation_report.md + training_history.json；**不含 `.pth`**）、`docs/jieqi-web16-{human-truth,holdout-evaluation,final-delivery-report,integration-report,dataset-audit}.md`、`docs/jieqi-{dataset-inventory,web-stage-report}.md`、`tools/jieqi-capture-panel/evaluate_web16_holdout.py`

**明确排除**：`.pth` checkpoint（111 MB ×2）、295 MB 训练包、原始训练图片/数据集（`测试图` 108 MB、`揭棋识别模型` 30 MB）、Colab Notebook、Python 缓存、临时输出、HTML 对照页、`.zcode/`。

注：`web16/` 目录当前含 best.pth 与 last.pth，提交时必须按前述清单仅添加 ONNX 与文档，不能 `git add -A` 整个目录。

---

## 四、认证异常说明（本次操作失误）

- 会话开头：`git credential fill` 可返回 `username=x-access-token` / 有效 password，`GH_TOKEN` 经 `gh api user` 认证为 `schema12`。
- 排查 fetch 认证失败时，为清理卡住的 `git-credential-manager.exe` 与 `git.exe` 进程，我执行了 `taskkill /F`，导致 GCM 内存缓存的 token 丢失。
- 此后 `git credential fill` / `gh api` 均返回空；GCM trace 明确显示 `Found 0 accounts in the store for service=https://github.com`，`No existing credentials found`。
- 环境存在 HTTP 代理 `http://127.0.0.1:10808`（端口可达），但不影响 token 缺失的结论。
- 这是我在本次任务中的操作失误；修复需要用户重新提供 GitHub 凭证（`gh auth login` 或重新配置 credential helper），我不会擅自引入新的认证材料。

---

## 五、未执行事项及原因

| 事项 | 状态 | 原因 |
|---|---|---|
| fetch 远程确认同步 | 未完成 | 认证失效 |
| 整理并提交必要变更 | 未提交 | 前置阻塞未解决（避免产生无法推送的孤立提交） |
| 推送 feature 分支 | 未执行 | ONNX 超限且无 LFS + 认证失效 |
| 触发 GitHub Actions Windows 构建 | 未执行 | 无法推送当前代码；触发只会产出不含 Web16 的旧包 |
| 下载/验收 Windows 工件 | 未执行 | 无构建产物 |
| 建立构建缓存、发布 beta（改版本号） | 未执行 | 依赖构建流程，前置阻塞未解决 |

---

## 六、解除阻塞的建议路径（需用户决策）

1. **模型分发方案**（必须先定）：
   - 方案 A：项目启用 Git LFS 并确认配额（用户需批准付费/配额），配置 `.gitattributes`、重追踪 ONNX、所有工作流 checkout 加 `lfs: true`，并重新校验 `runtime-assets.json` 哈希。
   - 方案 B：模型不放 Git，改由 CI 从可信外部地址下载（需要可用的下载源与完整性校验），工作流增加下载步骤。
   - 方案 C：接受框架依赖发布（模型随包体但走其它分发渠道），Windows 自包含工件不含 Web16 ONNX —— 这与「不得构建缺模型假包」冲突，不推荐。
2. **恢复认证**：重新 `gh auth login` 或恢复 credential helper 中的 GitHub token。
3. 上述完成后，方可执行：整理提交 → 推送 feature 分支 → 触发 `build-windows-artifact.yml` → 下载工件 → 校验 ONNX SHA256 `618277a3...e148a` → 加构建缓存 → 改 beta 版本号。

在阻塞解除前，本地代码、模型、真值与文档均保持完好，未推送、未合并、未创建 Release/Tag、未改写历史。
