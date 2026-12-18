# Paddi象棋文档

[返回项目首页](../README.md)

Paddi象棋只做一件事：**揭棋（暗棋）窗口的自动接管**。本页是当前代码的导航；历史模型训练与接管可靠性研究的存档报告列在末尾，描述的是当时状态，不代表当前代码。

## 使用

1. [安装指南](installation.md)：下载、权限、目录、Web16 模型放置与更新。
2. [揭棋接管](jieqi-takeover.md)：连接、三态观察、暗子身份、校正、新局与测试。
3. [棋盘识别](recognition.md)：Web16 + OCR、CPU 固定、置信度与实测范围。
4. [数据与隐私](privacy-and-data.md)：本机文件、事件日志与失败样本。
5. [排查指南](troubleshooting.md)：常见问题、恢复方法与有效的缺陷报告。

## 开发

- [工程架构](architecture.md)：模块依赖、关键源码、会话数据流和并发约定。
- [开发指南](development.md)：资源、构建、完整验证、打包与平台限制。
- [参与贡献](../CONTRIBUTING.md)：修改范围、测试、资源许可和提交说明。
- [安全报告](../SECURITY.md)：私密报告渠道及报告内容。

文档描述当前仓库代码。发行版的实际附件、验证结果及已知问题以该版本 [Release](https://github.com/PaddiSoft/PaddiChess/releases) 为准。

## 历史模型与研究报告

下列文档是模型训练、评测与接管可靠性攻关的过程记录，保留供追溯；其中提到的旧模型（手机端 `jieqi17`、普通象棋 `xiangqi-nano`）、旧引擎与旧 UI 流程**不属于当前代码**，数字与结论只对应当时版本。

### Web16 模型训练与评测

- [数据清单与训练包](jieqi-dataset-inventory.md)
- [数据划分核对](jieqi-web16-dataset-audit.md)、[模型内第二阶段微调与评估报告](../PaddiChess/Assets/Recognition/web16/evaluation_report.md)
- [B012/B015 独立评测](jieqi-web16-holdout-evaluation.md)，真值数据：[jieqi-web16-human-truth-b012-b015.json](jieqi-web16-human-truth-b012-b015.json)
- [集成交付报告](jieqi-web16-integration-report.md)、[最终交付报告](jieqi-web16-final-delivery-report.md)、[Beta 发布报告](jieqi-web16-beta-release-report.md)、[推送阻塞记录](jieqi-web16-push-blocked-report.md)
- 更早的实验：[揭棋网页阶段报告](jieqi-web-stage-report.md)、[手机端 v2 模型网页实测](jieqi-v2-web-evaluation.md)、[揭棋模式交付报告](jieqi-delivery-report.md)

### 接管可靠性研究

- [目标架构](research/target-architecture.md)、[当前架构审计](research/current-architecture-audit.md)、[四项目源码对比](research/auto-takeover-project-comparison.md)
- [可靠性差距分析](research/reliability-gap-analysis.md)、[实施报告](research/implementation-report.md)、[状态转换层重构](research/state-transition-reimplementation-report.md)
- [输入事务与回放](research/input-ticket-and-replay-report.md)、[已吃子身份池修复](research/captured-identity-ledger-report.md)、[身份验证闸门](research/reveal-identity-gate-report.md)
- [阵营/棋种拆分](research/side-type-separation-report.md)、[实战遗留问题](research/field-defects-20261213-report.md)、[30 秒预算审计](research/turn-budget-audit-and-hotfix.md)、[正确性与棋钟改造](research/takeover-correctness-and-30s-budget-report.md)
