# AB-JChess 引擎来源 / Engine Source

## 上游来源

- 项目: https://github.com/lxsgx23/AB-JChess
- 发布版本: `AB-JChess-20261127`（"AB JChess 2"，2026-11-27 发布）
- 下载地址: https://github.com/lxsgx23/AB-JChess/releases/download/AB-JChess-20261127/AB-JChess-20261127.zip
- 用途: 揭棋（Jieqi）UCI 引擎，独立进程运行，仅用于揭棋模式的搜索与走法生成。不用于普通象棋。

## 随包文件与校验

| 文件 | SHA-256 | 说明 |
| --- | --- | --- |
| `abjchess-windows-x86-64.exe` | `bd89336a25c51b79fff7cdbfe82f8026526a6e22df2e5867ca1f322e6760e0da` | Windows x64 引擎（发布包原文件，未重新编译） |
| `abjchess-20261127.nnue` | `26f4fc895f20f2fd76a0965118782298246fbe0ba70b996badb1b58cffeb6040` | 配套网络文件，由引擎 `EvalFile` 选项默认声明 |
| `LICENSE` | — | 上游 GNU GPL v3.0 全文 |
| `THIRD_PARTY_NOTICES.md` | — | 上游第三方声明（Stockfish/Pikafish GPLv3、jqe MIT 等） |
| `Contributors.txt` | — | 上游贡献者名单 |

## 引擎验证记录（本仓库接入前实测）

- UCI 握手: `id name AB JChess 2`，`uciok` 正常；`isready` → `readyok`。
- NNUE: 启动时按 `EvalFile` 默认值从引擎工作目录自动加载 `abjchess-20261127.nnue`（raw 25804928 bytes）。
- `bench`（默认 5 个揭棋局面，depth 7）: `Nodes searched: 38074`（该数值对应本版本，与上游 README 面向 AB-JChess-20261031 的 `43125` 不同）。
- 暗子（`X`/`x`）FEN、身份池字段、`moves` 回放（含暗子揭示后缀与已知身份吃子后缀）、池一致性拒绝（`pool smaller than face-down count` / `pool count too large` / `reveal not in pool`）均实测通过。
- 引擎选项: `Hash`、`Threads`、`EvalFile`、`Clear Hash`、`ChaseRule`（none/default/skyrule）。

## FEN 与协议要点（实现依据，源码 position.cpp / uci.cpp）

- FEN: `<棋盘> <w|b> <身份池|-> [半回合计数] [回合数]`，支持 5 或 6 字段。
- 棋盘中 `X`/`x` 表示未揭示暗子（大写红/小写黑），只能位于本方起始格；`K`/`k` 开局即明置。
- 身份池字母顺序 `R A C P N B`（Pikafish 顺序，任意顺序可解析），字母后数字为剩余未揭示数量，无数字视为 1；每类上限为初始配置（R2 A2 C2 P5 N2 B2），池总数必须 ≥ 当面暗子数。
- 起始局面: `xxxxkxxxx/9/1x5x1/x1x1x1x1x/9/9/X1X1X1X1X/1X5X1/9/XXXXKXXXX w R2A2C2P5N2B2r2a2c2p5n2b2 0 1`。
- `position fen <FEN> moves <着法...>` 回放历史；暗子移动的着法 token 为 `<起点><终点><揭示身份>`，若同时吃掉身份可见的暗子再加第 6 字符 `<被吃身份>`；身份未知的吃子只写 4 字符，引擎不从未知吃子中扣除身份池。
- 暗子按所在起始格的角色走子（`apparent_type` = `darkRole`），移动后揭示真实身份，身份必须仍在池中。

## 许可证与集成边界

- 引擎整体 GPLv3。PaddiChess (AGPL-3.0) 通过独立进程 (UCI stdio) 调用，不将引擎源码并入主程序；保持许可文件与来源说明随包分发。
- NNUE 权重文件随引擎发布包分发，其使用条件以上游发布说明为准；本仓库不修改、不再训练该文件。
- 引擎可执行文件为上游正式 Release 原始文件，本仓库不做任何重编译或修改。
