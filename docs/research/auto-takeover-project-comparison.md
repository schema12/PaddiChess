# 四个开源象棋自动接管项目的真实源码对比
> **研究记录**：本文描述当时的攻关状态，部分表述（如"普通象棋基线"）是历史语境。当前代码已移除普通象棋，以 [工程架构](../architecture.md) 为准。

审计基线：各仓库浅克隆的最新提交（2026-12-11 获取）。所有结论均基于源码，不引用 README 宣传。

| 项目 | 提交 | 关键文件 |
| --- | --- | --- |
| diyishaoshuai/xiangqi-ai-assistant | `8b7222e` | `tracking.py`、`recognition.py`、`autoplay_state.py`、`screen_cache.py` |
| tzq-debug/xiangqi-vision-assistant | `4ffb5c0` | `xiangqi/tracking.py`、`xiangqi/recognize.py`、`xiangqi/occupancy.py` |
| yingwang/xiangqi-bot | `8eaeee6` | `xiangqi_cnn.py`、`xiangqi_bot.py`、`continuous_play.py` |
| XYuki-cloud/xiangqi-assistant | `1be5d81` | `NeuralRecognizer.java`、`AutoMoveController.java`、`PositionHistory.java` |

---

## 1. diyishaoshuai/xiangqi-ai-assistant

### 1.1 保留完整概率分布，而不是只留 argmax

`cchess_onnx/full_classifier.py:135-147`：

```python
assert labels.shape[1:] == (90, 16)
first_batch_labels = labels[0]
# Autoplay consumes the complete distribution to separate occupancy,
# side and glyph certainty.  Keeping only argmax made one highlighted
# square capable of invalidating an otherwise explainable move.
self.last_scores = np.array(first_batch_labels, dtype=np.float32, copy=True)
label_indexes = np.argmax(first_batch_labels, axis=-1).tolist()
```

这是四个项目中最成熟的做法：显示层仍用 argmax，自动接管层拿到 `90×16` 全分布。

### 1.2 每格证据结构

`tracking.py:27-48`：

```python
@dataclass(frozen=True, slots=True)
class SquareEvidence:
    empty: float
    red: float
    black: float
    pieces: dict[str, float]
    occluded: float = 0.0
    motion: float = 0.0

    def probability(self, piece):
        if piece is None:
            return max(1e-6, self.empty)
        type_probability = self.pieces.get(piece, 0.0)
        side_probability = self.red if piece.isupper() else self.black
        return max(1e-6, type_probability * 0.68 + side_probability * 0.32)
```

它把"空/红/黑/具体棋子/遮挡/运动"分开表达。对揭棋的启示是：暗子需要独立于"具体身份"的占格证据，不能把 `x` 当成某个固定棋子。

### 1.3 合法后继 + 视觉评分 + 歧义拒绝

`tracking.py:235-303` 的 `LegalStateEstimator`：

- 候选集合 = `same` + `legal_successors(current, side)` + pending 的 `expected`/`fast_reply`；
- 评分：逐格 `log(evidence.probability(piece))`，变化端点权重 3.0，其余 1.0，再按遮挡/运动衰减（`tracking.py:244-257`）；
- 接受条件：`margin >= minimum_margin`（默认 0.05）且同一 `(kind, moves)` 连续 `required_frames`（默认 2）帧（`tracking.py:295-300`）；
- 歧义不猜：`automation.py:441-446` 的 `project_legal_path` 在并列最优时 `return best[0] if len(best) == 1 else None`。

### 1.4 操作事务与防重复点击

`tracking.py:310-363`：

```python
class TransactionState(str, Enum):
    PREPARED / SOURCE_SENT / DESTINATION_SENT / OBSERVING /
    COMMITTED / TERMINAL / UNCERTAIN
```

- `source_sent()` 抛 `"source click cannot be sent twice"`；
- `destination_sent()` 用 `destination_send_count` 保证终点只点一次；`commit()` 要求 `destination_send_count == 1`；
- 已发送后看到 `UNCHANGED` 只置 `uncertain()`，**永不重发**（`app.py:3567-3575, 3682-3710`）；
- 3 秒未确认 → `uncertain()` + 保存最多 12 帧诊断（`app.py:2469-2519`、`tracking.py:511-549`），8 秒 → 低频安全观察；
- 已发送点击后的超时最终 `FatalAutomationError` 停止接管，绝不重复点击（`app.py:3660-3664`）。

### 1.5 旧截图/旧局面隔离

- `screen_cache.py:11-46` 逐字节保存棋盘区，并在点击前要求"期望局面相等 + 裁剪像素逐字节相同"，不做近似哈希；
- `app.py:3422-3425` 明确"Never authorize input from the decoded-frame cache"，真正点击前重新截图全盘确认；
- `autoplay_state.py:16-17` 有 `STATE_SCHEMA_VERSION=1`、`STATE_MAX_AGE_SECONDS=6h`；
- `autoplay_state.py:111-133` 重新加载时校验 schema、时效、side、board 与 history 重放一致、pending expected 与 pending 历史一致；失败即清空；
- `save_autoplay_state()` 用 pid+thread 临时文件 + `os.replace()` 原子落盘（`autoplay_state.py:177-187`）。

**缺失**：没有会话级 epoch/generation。防污染靠"内容寻址 + 历史重放 + 平台名 + 时效"，而不是版本号。

### 1.6 与 TheOne1006 模型的关系（源码所述）

`cchess_onnx/__init__.py:1-4`：

```python
"""Vendored inference runtime for the pretrained Chinese Chess Recognition models.
Upstream: https://github.com/TheOne1006/chinese-chess-recognition
Model space: https://huggingface.co/spaces/yolo12138/Chinese_Chess_Recognition
"""
```

`vision_models/MODEL_CARD.md:8-10` 说明 90 交叉点 × 16 类。其可靠性机制位于模型之外的状态估计/事务/缓存层，模型准确率不能代表系统可靠性。

### 1.7 对揭棋不可复用的部分

- 16 类固定身份（14 个具名红黑子 + `.` + `x`）；`SquareEvidence.probability` 依赖"大写=红、小写=黑"的固定身份，暗子会让类型概率退化；
- `recognition.py:434-446` 强制 1 个 K、1 个 k 及各类数量上限；
- `legal_successors`、`position_is_terminal`、`make_fen/parse_fen` 全部是普通象棋规则，暗子翻明/随机身份不在状态空间；
- 没有"占格确定但身份未知"的证据表达方式。

**可迁移**：全分布保留、端点加权的合法后继评分、margin+连续帧歧义拒绝、事务闸门与持久化 pending、逐字节缓存双条件、原子持久化与时效校验。

---

## 2. tzq-debug/xiangqi-vision-assistant

### 2.1 占空是自适应硬阈值，不是分类概率

`occupancy.py:86-108`：

```python
def occupancy_threshold(flat, tol=OCCUPANCY_TOL):
    t = float(np.median(flat))
    for _ in range(20):
        lo, hi = flat[flat <= t], flat[flat > t]
        ...
        nt = (lo.mean() + hi.mean()) / 2.0
        ...
    return t + tol
```

`occupancy.py:143-169` 在亮度与暖度两路中选可分度更大的一路，并强制"多数簇判空"（棋子最多 32 个 < 90 格）。它没有概率输出，全部是硬阈值比较。

### 2.2 差分推断起止点

`tracking.py:164-178`：

```python
if was_occ and not now_occ: srcs.append(...)      # 离格 = 走子来源
elif not was_occ and now_occ: arrived.append(...) # 凭空多出
elif was_occ and now_occ: gone.append(...)        # 仍有子（吃子落点/未变）
```

`_infer_moves` 回溯搜索（`tracking.py:325-401`）：每个来源枚举伪合法走法，要求落点确实有子且 `moves.is_legal` 通过；无法解释的"多出格"使整解作废；允许落点重复（兑子"吃过去再被吃回"两手落点同格，`tracking.py:334-338`）。**这一点与 PaddiChess 的 `ResolvePair` 缺陷直接对应**：它明确承认同格回收是合法序列。

### 2.3 多帧确认与动画/标记排除

- `STABLE_POLLS=2`（`tracking.py:58`）：同一占/空模式连续 2 帧才采纳；`RESYNC_POLLS=6` 连续无法解析则重同步；
- 无计时器，全部按 `update()` 调用帧数；
- 动画/提示标记：高亮/光点不会让棋子消失，因此不产生 `srcs`；只"多出"不"少掉"被视为异常并累积重同步（`tracking.py:198-208`）；
- 识别侧有外环亮度、过白比例、模板最低分等三道防线（`occupancy.py:44-83`、`recognize.py:231-238`）；
- `board.py:113-142` 用帅/士/象合法落点清理幻觉。

### 2.4 歧义即拒绝

`tracking.py:356-358, 392-401`：多解或搜索预算（`MAX_INFER_NODES=20000`）耗尽立即放弃；仅 `len(results)==1`（或吃子可见性筛到唯一）才返回；`seq is None` 连续 6 帧 → `need_resync`，由调用方重新识别，**永不任意更新盘面**。

### 2.5 陈旧防护

- 基准帧 shape 不符直接作废（`tracking.py:140-141`）；
- 每次采纳/重同步后刷新 `stable_rect`；
- 重同步前做字符 sanity 与"恰好一个 K/k"校验（`tracking.py:302-313`）；
- `main.py:917-921` 用 `material_jump` + 连续确认拒绝糊帧导致的子力突变；
- `main.py:693-721` 每次出建议前独立重识别复核。

### 2.6 对揭棋不可复用

全仓库无暗子/揭棋概念（grep 0 命中）。`LEGAL_CELL_CHARS`、`MAX_PIECES`、`moves.py` 全部是普通象棋；暗子会被计数纠错清空或误改，翻子不在合法走法集合，会被判歧义直至无限重同步。

**可迁移**：端点差分的"离格/多出"分类、同格回收的合法性、连续帧计数拒绝、独立重识别复核、shape/结构 sanity 作废。

---

## 3. yingwang/xiangqi-bot

### 3.1 相对窗口标定 + 运行期刷新窗口

- 标定保存相对窗口比例 `rx1/ry1/rx2/ry2`，加载时按当前窗口尺寸还原（`xiangqi_bot.py:275-281`）；
- 点击前反复 `find_window()` 刷新 `win_x/win_y`（`continuous_play.py:333,503,572,606`）；
- 90 交点由两角点推导（`xiangqi_bot.py:194-197,227-231`）。

**局限**：运行期从不重新标定"棋盘在窗口内的漂移/缩放"，只抗窗口整体平移。

### 3.2 argmax + 低置信二次截图 + 概率平均

- `xiangqi_cnn.py:300-312`：softmax 后 `argmax`，同时保留 `probs`；
- `LOW_CONF=0.90`：任一非空格 top1 < 0.90 才触发二次截图（`xiangqi_bot.py:1632-1645`）；
- 对低置信格平均两帧分布再 argmax（`xiangqi_bot.py:1669-1677`）；
- 启动阶段连续 20 次重解析直到相邻两帧 FEN 相同（`xiangqi_bot.py:1934-1961`）。

**评价**：二次截图存在，但不是"所有格双帧 argmax 一致"的严格门；概率平均在两帧 argmax 不同但概率接近时可能摇摆。

### 3.3 棋子数量约束（有效）

`xiangqi_cnn.py:38-42, 361-409`：`PIECE_LIMITS` 对超限类别按置信度保留前 N 个，其余在当前格分布中找未超限替代类；替代不了则清空。这是真实有效的后处理约束，但不校验将帅照面/缺子等完整合法性。

### 3.4 鼠标操作验证（弱）

`xiangqi_bot.py:2091-2108`：点击后最多重试 3 次，`images_changed()` 以 `absdiff>30` 像素占比 >0.5% 判"有变化"（`:1863-1876`）。这只能证明"画面动了"，不能证明"正确的子落在正确的点"；动画/高亮/弹窗都会误触发。

### 3.5 明确不可照搬的部分

- 所有 `detect_move_*` 是死代码（无调用）：`detect_move_v2:898`、`detect_move:1457`、`detect_move_perft:1238`、`detect_move_highlight:1304`、`detect_move_occupancy:1376`；
- `BLIND_CLICKS` 硬编码相对坐标（`continuous_play.py:71-82`），无视觉校验；
- 稳定等待失败仍继续（`xiangqi_bot.py:1960-1961`）；
- `OPPONENT_STUCK_S=150` 纯计时判终局（`continuous_play.py:57,416-428`）；
- `detect_orientation` 硬编码红色像素阈值（`xiangqi_bot.py:300-314`）。

**可迁移**：相对标定 + 窗口身份刷新、低置信重拍、棋子数量上限约束、启动 FEN 稳定等待、点击前激活窗口。

---

## 4. XYuki-cloud/xiangqi-assistant（Android）

### 4.1 识别/候选/可信状态三层分离

- `NeuralRecognizer.Result` 明确注明只是 detection/grid evidence，不是已确认棋盘（`NeuralRecognizer.java:55-95`）；
- `CaptureService.java:1266-1273` 构造 `BoardPosition candidate` 写入 `SessionState.observed`，只是候选；
- 通过稳定门与历史推断后才写回 `SessionState.position`（`CaptureService.java:1364-1380`）；
- 几何也分层：`BoardTracking.locate()` 只选 ROI，`confirm()` 才升级为 anchor（`BoardTracking.java:15-42`）。

### 4.2 集中式稳定门

`StabilityGate.java:3-38`：需要 `count >= frames` 且 `time - since >= millis`；配置 `new StabilityGate(3, 240)`（`CaptureService.java:71`）。不可信时 key=null 并 reset；几何确认失败也 reset（`CaptureService.java:1324-1329`）。未通过门控不更新任何可信状态（`CaptureService.java:1319-1322`）。

### 4.3 操作事务：唯一票据 + 代际 + 多层防重

- `AutoMoveController.java:12-33`：`Ticket(id, generation, move, geometry, before(), expected())`，不可变 + 防御性拷贝；
- `ticket.generation == generation` 同时校验对象身份与代际（`:92-94`）；
- 单一在途：`if (!armed || pending != null) return null;`（`:62`）；
- 同一 FEN 抑制：`beforeFen.equals(lastAttemptedFen)` → disarm（`:10,77-81`）；
- 执行侧再校验：`CaptureService.java:2070-2076`；
- 手势回调明确"只是传输证据，从不重置确认截止时间"（`AutoMoveController.java:96`）；
- `MoveAccessibilityService.begin` 拒绝第二个并发，`finish()` 一次性（`:322-325,405-417`）。

### 4.4 已发送着法的恢复

`AutoMoveRecovery.java`：保留"不确定但已派发"的着法跨越采集暂停与控制器过期；**不因时间过期，不能发输入、不能改控制器状态**（`:6-9`）。只在棋盘证明时消解：仅"预期布局"或"恰好一步合法对方应手"（`:33-41`）。测试覆盖控制器 6 秒超时后证据仍存活（`tools/AutoMoveRecoveryTests.java:38-49`）。

### 4.5 陈旧帧防护

- `RecognitionFrameKey` 精确匹配 `(frameId, contextId, 尺寸, ROI, 朝向, fixedGeometry)`（`RecognitionFrameKey.java:13-84`）；
- 生命周期/失效检查反复校验 `closed/paused/resizing/capturedVisible/life`（`CaptureService.java:1216-1242`）；
- 截图新鲜度：`timestamp < startedAt` 判过期，`SCREENSHOT_TIMEOUT_MILLIS=3000`（`MoveAccessibilityService.java:48,192`）；
- 手势代际与单飞：`cancelPending()` generation++，`dispatchTap()` 在锁内二次校验（`:252-263,380-381`）；
- 目标窗口 mismatch/环境错误逐次校验（`:93-104,419-476`）；
- 几何 1200ms 租约过期（`BoardTracking.java:57-63`）。

### 4.6 缺失项

题目所列 `unsent/sent/awaiting/confirmed/uncertain/failed/needs-resync` 七态枚举在源码中**不存在**，只有 `armed/pending/confirmed` 字段 + 中文状态字符串。暗子/揭棋支持完全缺失（`BoardPosition` 强制普通象棋 90 格与 FEN 字符集）。

**可迁移**：票据 id+generation、单一在途、同 FEN 抑制、恢复证据不因超时消失、仅在合法解释下消解、帧 key 精确匹配、租约过期。

---

## 5. 横向结论

| 机制 | diyishaoshuai | tzq-debug | yingwang | XYuki | PaddiChess 现状 |
| --- | --- | --- | --- | --- | --- |
| 保留全分布 | 是（90×16） | 否（硬阈值占空） | 是（softmax 保留） | 部分（Result 暴露） | 是（`ClassProbabilities`） |
| 合法后继评分 | 是（端点加权+margin） | 是（唯一解） | 弱（diff+引擎兜底） | 是（历史+稳定门） | 是（`MatchLockedRoute`/`LinesTo`） |
| 多帧稳定门 | 2 帧 + margin | 2/6 帧计数 | 低置信补拍 + 启动 FEN 稳定 | 3 帧+240ms+几何 | `JieqiFrameStability` 5s 真实变化 |
| 事务唯一身份 | `destination_send_count` | 无 | 无 | `Ticket.id/generation` | 仅 `_pendingBaseMove` 字符串 |
| 超时恢复不重发 | 是（UNCERTAIN/停止） | 无 | 弱 | 是（AutoMoveRecovery） | 是（20s PausedVerification） |
| 会话 epoch | 无（schema+内容） | 无 | 无 | generation（操作级） | 有（game/recovery/frame/read/moveStep） |
| 暗子/身份未知 | 无 | 无 | 无 | 无 | 有（`X/x` + 身份池） |

最重要的可迁移机制按价值排序：

1. **"已发送即不可重发"的强事务闸门**（diyishaoshuai 的 `destination_send_count`、XYuki 的 `Ticket.id/generation`）：PaddiChess 只有字符串 `_pendingBaseMove`，超时后靠人工重新定位，缺少"操作票据 + 代际"的形式化身份。
2. **同格回收是合法序列**（tzq-debug `tracking.py:334-338`）：直接对应 PaddiChess `ResolvePair` 的 `second.To == first.To` 无条件拒绝缺陷。
3. **占格证据与身份证据分离**（diyishaoshuai `SquareEvidence`）：揭棋尤其需要"有暗子但身份未知"这一独立状态，而不是把 `x` 当某个棋子。
4. **歧义拒绝而非猜一个**（tzq-debug 唯一解、diyishaoshuai margin）：PaddiChess 已有，但连续性搜索的剪枝过弱会让"可证明的两步"退化成预算耗尽。
5. **逐字节缓存 + 期望局面双条件**（diyishaoshuai `screen_cache`）：比近似哈希更严格，适合点击前复核。
