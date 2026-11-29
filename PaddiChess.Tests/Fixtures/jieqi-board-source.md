# 揭棋识别夹具来源 / Jieqi Recognition Fixture Source

12 张真实天天象棋（手机端）揭棋对局截图，由本机使用者自行截取并逐格人工标注（含暗子位置与颜色环），
用于揭棋识别回归测试。原始标注文件 `truth_jieqi_shots.json` 保存在识别研究工作区
（`F:/work-ai/zcode/xiangqi-vision`），仓库内 `jieqi-recognition-cases.json` 为其副本。

- 'X' = 红方暗子（红环，已人工核验）；'x' = 黑方暗子（绿环，已人工核验）；'D' = 暗子颜色未人工核验，
  按起始格归属（红方起始格→X，黑方起始格→x）落定，与识别端的位置先验一致。
- 网格矩形来自识别研究区 `out/diag/*/diag.json` 的 `best_corners` 外接框（透视偏差约 1-3px，
  属于既有"微小网格偏移"测试范围）。
- 截图仅作测试输入，不作为产品预置皮肤或运行时模板；仅供回归测试使用。

## 文件清单

- jieqi-ttxq-01: Screenshot_2026-11-22-17-11-44-14_dcf753f0d016006ba1b7457de356b2bc.jpg (grid [73, 670, 999, 1714])
- jieqi-ttxq-02: Screenshot_2026-11-22-17-11-55-30_dcf753f0d016006ba1b7457de356b2bc.jpg (grid [76, 678, 999, 1712])
- jieqi-ttxq-03: Screenshot_2026-11-22-17-15-21-22_dcf753f0d016006ba1b7457de356b2bc.jpg (grid [76, 681, 1001, 1712])
- jieqi-ttxq-04: Screenshot_2026-11-22-17-16-17-96_dcf753f0d016006ba1b7457de356b2bc.jpg (grid [76, 681, 1001, 1712])
- jieqi-ttxq-05: Screenshot_2026-11-22-17-17-15-47_dcf753f0d016006ba1b7457de356b2bc.jpg (grid [79, 681, 999, 1709])
- jieqi-ttxq-06: Screenshot_2026-11-22-17-19-53-53_dcf753f0d016006ba1b7457de356b2bc.jpg (grid [76, 670, 999, 1709])
- jieqi-ttxq-07: Screenshot_2026-11-22-17-21-09-38_dcf753f0d016006ba1b7457de356b2bc.jpg (grid [76, 673, 996, 1709])
- jieqi-ttxq-08: Screenshot_2026-11-22-17-22-34-35_dcf753f0d016006ba1b7457de356b2bc.jpg (grid [76, 675, 996, 1706])
- jieqi-ttxq-09: Screenshot_2026-11-22-17-29-20-38_dcf753f0d016006ba1b7457de356b2bc.jpg (grid [79, 681, 1001, 1712])
- jieqi-ttxq-10: Screenshot_2026-11-22-17-33-49-85_dcf753f0d016006ba1b7457de356b2bc.jpg (grid [79, 675, 999, 1706])
- jieqi-ttxq-11: Screenshot_2026-11-22-17-36-21-36_dcf753f0d016006ba1b7457de356b2bc.jpg (grid [84, 686, 996, 1706])
- jieqi-ttxq-12: Screenshot_2026-11-22-17-36-32-95_dcf753f0d016006ba1b7457de356b2bc.jpg (grid [86, 686, 996, 1704])
