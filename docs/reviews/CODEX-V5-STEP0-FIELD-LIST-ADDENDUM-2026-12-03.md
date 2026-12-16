# NQOrderFlowV1 V5 步骤 0 字段清单补页（2026-12-03）

用途：关闭 2026-12-03 实施核查的 P1-2（V4 步骤 0 完整字段清单未进仓库）与 P2-1（Zero Gamma 距离字段取消落字），并把 P1-1 的修复要求写成 Codex 可直接执行的评审指令。本页只做文档交接，不改 V5 原文档、不写策略代码。依据：`PATH-REDUCTION-V4-2026-12-01.md` 第 5.1、6、8 节；`PATH-REDUCTION-V5-2026-12-01.md` 第 6 节；`CODEX-V5-IMPLEMENTATION-CHECK-2026-12-03.md` P1-1/P1-2/P2-1。

## 一、V4 步骤 0 完整字段清单（原文摘录，Codex 对照验收以此为准）

V4 第 6 节步骤 0「日志开发版」原文：只加记录字段（**候选/漏斗/拒绝原因枚举、同事件键字段、结构止损价字段、入场价＋数据源标志、独有候选标记、价值区标签＋完整性标志、冰山位置分/跟随度、FVG 位移跟随、FR 努力无结果评分字段、剥头皮四标签、状态机字段**），不改下单集合；观察期 ≥5 个交易日；字段完整率达标（缺失率 <1%，分母 = 应落字段的候选记录数）才进下一步。

V4 第 8 节④补充：采集阶段产出 = 第 6 节步骤 0 字段清单全部（含同事件键字段、结构止损价字段、入场价＋数据源标志、拒绝原因枚举表）。

V4 第 5.1 节补充（结构止损推导）：步骤 0 字段清单写死——**每个候选（含被拒候选）必须落结构止损价字段；无止损字段的候选只计候选数、不计影子模拟成交。**逐路径推导与真实执行同源（FVG/FR/ES 突破/Wall/EM/CrossMarket 各口径见 V4 第 5.1 节，FR 与 FVG 两处已由 V5 勘误①修正，以 V5 勘误为准）。

V4 第 5.2 节补充（Gamma 检验 A）：拒绝原因取值集合写死三类——**ES 响应门、风险门、报价新鲜度**（具体枚举值以步骤 0 字段清单冻结时的枚举表为准，冻结后不得改；物理锁原因不计）；Gamma 先认领物理锁、Wall 候选因此不生成的事件记「独有机会（不可观测）」单独计数，不计入检验 A 样本。

## 二、V5 勘误④六项与本批实现对照（验收口径）

V5 第 6 节勘误④要求补列六项。2026-12-03 核查对照结果：

| 勘误④要求 | 2026-12-03 实现 | 验收处理 |
|---|---|---|
| 当日已实现 PnL 符号 | 已记录 `DailyRealizedNetPnlSign` | 按实盘同 Globex 日口径验收 |
| 价格距 Zero Gamma 距离 | 未记录（`ZeroGammaProxy` 恒 null） | **正式取消**：数据源恒空，字段取消，不计缺失（关闭 P2-1）。验收分母不含此项 |
| 距显著区距离 | 已记录 `NearestSignificantZoneDistance` | 正常验收 |
| Gamma 集中度及分母快照合计 | 已记录 `GammaConcentrationShare` + `GammaConcentrationTotalExposure` | 旧归档快照无总暴露量字段，验收只对新快照 |
| 距集中位距离 | 已记录 `GammaConcentrationDistanceEsPoints` | 正常验收 |
| EM 扩张倍数 | 已记录 `ExpectedMoveExpansion`（另记 `ExpectedMoveProxy`） | 仅 ModelReady 且锚点有效时有值，其余按「不适用」计，不算缺失 |

同事件键字段（`TradingDay`、`EasternDate`、`EasternFiveMinuteWindow`、`ProductGroup`、`PhysicalEvent`、`StructurePrice`）已记录，与 V5 勘误②③一致。

**验收前须先闭环的口径**：步骤 0 的 ≥5 日观察期验收（缺失率 <1%）以本页第一节清单 + 本节六项（扣除已取消的 Zero Gamma 距离）为完整分母；Codex 步骤 0 文档自述「完整范围仍须按原清单复核」以本页为准复核，不再缺原文。

## 三、P1-1 修复要求（评审指令，Codex 落地后再进观察期验收）

问题：`CaptureV5PathAudit` 在 `AppendExecutionDecision` 内、于 `CaptureDecisionInput` 之前调用；catch 只覆盖 `IOException / UnauthorizedAccessException / JsonException / InvalidOperationException / OverflowException`；EM 扩张倍数除法在锚点值为 0 时抛 `DivideByZeroException`，不在捕获名单内，会穿透决策链、跳过其后决策日志与影子输入缓冲。

要求（二选一或并用，Codex 定实现，评审只验结果）：
1. 审计函数改为全捕获（`catch (Exception)`）或除法前判零，确保审计代码在任何输入下不抛异常穿透执行链；
2. 调用点移到决策日志之后，使审计失败不影响决策日志与影子输入缓冲的落盘。

验收：构造锚点为 0 的用例，审计行可缺失或记空，但决策日志与影子输入必须完整落盘。

## 四、仍待用户一句话确认（不阻塞本页推送，阻塞步骤 1 启动时点）

- 基线口径（核查 P2-4）：Codex 步骤 0 文档称「2026-12-02 按用户确认，V5 实施与实盘观察以 ATAS 经典版 2.28 为交易规则基线」，构建标识 `OPF_INTRADAY_2.29`；V5 正文写「版本口径以 3.0 为准，2.28 不作前置」。评审侧无 12-02 确认记录，请用户确认经典版 2.28/2.29 基线是否成立。两条版本线（经典版与 ATAS X preview.26）采集数据须按构建标识区分，勿混池。
- 步骤 1 启动时点与观察期是否压缩（核查 P1-3）：步骤 1–4 串行约 40+ 个交易日，期间八路径仍全下单。是否在步骤 0 验收通过后立即启动步骤 1、观察期是否压缩，由用户裁决，评审不自行改步骤表。
