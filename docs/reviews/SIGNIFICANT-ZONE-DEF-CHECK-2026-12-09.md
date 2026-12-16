# 显著区（套牢成本簇）定义草案 — 独立复检报告

- 日期：2026-12-09
- 复检对象：`SIGNIFICANT-ZONE-DEF-DRAFT-2026-12-09.md`（Qian 已确认方向：成交密集 + 套牢方向）
- 复检范围：① ATAS 官方 API 数据可得性 D1–D7（含 Q3 delta 语义）② 分支 `codex/atas-x-3.0`（HEAD `6e67feb`）代码对齐 ③ 规则逻辑与验证方案审查
- 纪律：只写本复检文档，未改代码、未改草案原文；分支只读 fetch，未切换工作区

## 总判定

**P0 × 0，P1 × 8，P2 × 7。可以交 Qian 确认，但确认的是「方向 + 命名 + 待实证清单」，不是直接交 Codex 实现。**

- 定义在数据层面成立：Q3 语义核实通过（Bid/Ask 是主动成交量），D1–D7 实盘全部可得，Replay 在 Ticks 模式下基本可得。
- 命名 Q1 结论：**独立命名 `TrappedZone` 并存为必需，非可选**（分支内零占用；现有显著区与套牢区生成逻辑反义、方向语义可反转）。
- 草案有三处口径错误须修正（SL 基座、binding 约束、ES 软依赖表述），阈值有一处量级问题（0.5×日 ATR 离开距离），验证方案有两处可执行性缺口（对照组匹配、样本量功效）。
- 两项实证前置（Replay 逐笔投递方式、Replay 前日 bar 加载）未做之前，§5 Replay 统计的前提不成立——这是 P1，不是 P0，因为都有明确的实测方法与绕法。

---

## 1. 数据可得性 D1–D7（ATAS 官方文档核查）

三桶标注：ATAS 官方文档原文；官方文档查不到明确说法；非官方来源（本报告基本未采用）。

### Q3 专项：PriceVolumeInfo.Bid/Ask 语义 — 成立

**Bid/Ask 是主动买卖成交量，不是挂单量。** Ask = 在 Ask 价成交的量（主动买入），Bid = 在 Bid 价成交的量（主动卖出），逐价位 delta = Ask − Bid。套牢方向判定在数据层面成立。

证据链（须三处交叉，PriceVolumeInfo 本页定义含糊）：
1. PriceVolumeInfo 本页仅写 "Gets or sets the ask/bid data."，单看无法判定——文档缺陷，定义文档引用时须绕开此页。https://docs.atas.net/api/ATAS.Indicators.PriceVolumeInfo.html
2. Cluster Search 官方帮助页："Bid — volume traded at Bid."、"Ask — volume traded at Ask."、"Delta — Ask volume minus Bid volume." https://help.atas.net/en/support/solutions/articles/72000602240-cluster-search
3. IndicatorCandle 官方 API 页：Ask = "The number of traded lots at the best offer price in the candle."，Delta = "The difference between the number of buys and the number of sales in the candle." https://docs.atas.net/api/ATAS.Indicators.IndicatorCandle.html
4. 官方 footprint 示例代码 `var delta = level.Ask - level.Bid;` 与 K 线级 Delta 同号。https://docs.atas.net/en/chart-indicators/market-data/candles-and-footprint.html

附带注意：另有 `Between` 字段（价差内成交不计入 Bid/Ask），Volume 可能大于 Bid+Ask。草案 §2.2 的 |净delta|/总成交量，分母须写明用 Bid+Ask 还是 Volume（见 P1-5）。`IsBidAskVolumeMissing` 检测属性标注下一版本才有，当前不可依赖。

**代码侧旁注**：分支主链 delta 不走 PriceVolumeInfo，走 `OnNewTrade` 的 `trade.Direction`（Buy→+Volume，Sell→−Volume，其他→0）。若 TrappedZone 沿主链逐笔路线实现，Q3 问题转为 Direction 分类准确性 + unknown 占比（unknown 计入总量不进 delta，会稀释主导强度）+ Replay 投递方式（见 P1-1）。旧链 `OrderFlowEngine.cs` 用 Bid/Ask 且语义假设与官方一致，但代码内未验证。

### D1–D7 逐条

| # | 需求 | 实盘 | Replay | 备注 |
|---|---|---|---|---|
| D1 | 逐价位成交量分布 | `GetAllPriceLevels()` 逐格 PriceVolumeInfo；逐笔 `OnNewTrade` 含方向 | 须选 **Ticks**（或 Ticks and DOM）模式；Candles 模式 footprint 不保证 | https://help.atas.net/en/support/solutions/articles/72000662219-replay-trading-simulator-in-atas |
| D2 | delta | K 线级与逐价位均可得 | 可得，但官方注明 Replay 中 best bid/ask 为近似计算，**Replay delta 与实盘一致性** | 建议同日实盘 vs Replay 逐价位对账一次 |
| D3 | 当日 bin 分位数滚动 | 机制可得，但 OnCalculate 当前 bar 每 tick 调用、慢时平台跳过调用、遍历价位格昂贵 | 同左，高倍速下逐 tick 回调无官方保证 | 必须增量聚合 + bar 收盘节流，不能每 tick 全量重扫；无官方分位数 API，自实现 |
| D4 | ATR | `ATAS.Indicators.Technical.ATR` 存在 | 同左 | 嵌套指标逐 bar 取值官方无示例；分支现有 `CalculateAtr14` 是 M5 简单平均 TR，与草案「当日 ATR」不同物（P1-4） |
| D5 | 收盘价序列 | `GetCandle(bar).Close` | Candles 模式即可 | — |
| D6 | 前日分布跨日 | 加载天数可设、IsNewSession、历史 bar 逐根重走可重建；全量重算不清自定义字段，须 OnRecalculate 自行重置 | **** Select date/period 模式下回放段之前的前日 bar 是否加载进图表，官方未明说 | 实证或规定回放段至少提前一个交易日开始（P1-2） |
| D7 | 影线/实体 | OHLC 齐全 | | 当前 bar 为未收盘值，判定口径须区分 |

### Replay / DOM / MBO 专项

- Ticks 模式逐笔重演；Ticks and DOM 给全盘口但高倍速变慢、快进不可用；Replay 订单理想成交，官方明说结果不应视为盈利证据；dxFeed 图表不能 Replay。
- DOM 深度 API 为当前状态型（快照+变化推送），**无历史 DOM 查询 API**。显著区定义不依赖 DOM，不构成阻塞。
- MBO 实盘需 Rithmic/dxFeed/Plus500 且第三方代码受 Ultra 套餐限制；**MBO 在 Replay 是否可用**。定义不依赖 MBO 即可，不得假设 Replay 能采集 MBO。
- 历史 footprint 是 bar 最终聚合，bar 内时刻分布不可还原——判定点口径（bar 收盘 vs 盘中实时）须锁定，否则实盘与回放样本不可比（P1-6）。

---

## 2. 分支代码对齐（`codex/atas-x-3.0` HEAD `6e67feb`）

### 2.1 现有显著区是两层，草案文首并成了一层

- **层 A `DetectedZone`（Bull/Bear 区）**：纯 K 线几何，三根 M5 的 FVG 缺口，ZoneType 只有 BullFVG/BearFVG，无成交量/delta 参与生成。字段含 Freshness/TouchCount/Mitigated（Mitigated = 触及区中点）。
- **层 B `SignificantZone`（SZ）**：由层 A 派生，`SZ-{ZoneId}`，强度分 = Displacement + Participation（含近 60 秒 delta 失衡绝对值）+ Concentration + Structure，A≥70。生命周期 Observed→Active→TestedOnce→TestedTwice→Consumed，Invalidated 要求收盘**且开盘**都在外沿外（比草案严一档），Globex 日切换即 Expired 不跨日。
- `SignificantZoneFirstTouchLong/Short` 是研究路径，不在当前 7 条实际下单配置内。

**冲突程度：高，方向语义可能反转。** 现有 SZ 本体是 FVG 低成交带、出生当根成立、Bull 区在下方作支撑；TrappedZone 是成交密集带、离开确认后成立、买入主导带被向下离开后在上方作阻力。同一价格带可同时是 BullFVG 支撑区和阻力型套牢区，side 相反。共用 Direction/Side、ZoneType 或 `NearestSignificantZoneDistance` 必然串扰样本口径。

### 2.2 Q1 命名结论：成立且必需

`git grep -i trapped` 分支内零命中。建议 Qian 确认时连同隔离清单一并定死：独立 record、ID 前缀 `TZ-`、类型枚举 Resistance/Support（或 TrappedLong/TrappedShort 指被套方，不复用 Bull/Bear）、独立 ScoreName、独立日志 kind/文件、距离字段名 `NearestTrappedZoneDistance`。附带：现有 SZ 与 footprint 采集挂在 `EnableResearchLogging` 门下，TrappedZone 进执行参照层时不能继承此开关。

### 2.3 两条保留路径口径核查

| 草案说法 | 核查 | 结论 |
|---|---|---|
| 止盈约 1.5R | 两条路径代码均为 1.5R | ✅ 一致 |
| SL 区域外 0.5 点 | Breakaway 是 FVG 下沿外 0.5 ✅；ESResponse 是**候选 K 线极值外 0.5**、回踩锚点冻结，与区域无关 | ⚠️ 半对，§4.3 须按路径分别定义缓冲基座（P1-3） |
| 结构风险硬上限 50 点 | 数值对，但 binding 约束是 Breakaway 生成风险 ≤8.5 点、ESResponse-MNQ 初始风险 ≤15 点、RR≥1.0 | ⚠️ 约束错位，缓冲放大与目标下修先撞这些（P1-3） |
| ESResponse 不依赖 ES 期权 | 信号不读墙/Gamma/EM 锚点 ✅，但阈值被 EM 代理缩放、执行依赖快照 ModelReady/PriceReady 与 OptionsGate 硬门，V5 定性**软依赖**；Breakaway 亦受 ES 五分钟方向否决 | ⚠️ 路径级表述过强；显著区层本身不依赖成立，联测 Replay 仍需 PriceReady 归档行 |
| §4 对称表述 | Breakaway 仅 Long；ESResponse MNQ 双向、NQ 仅 Long | ⚠️ 落到保留集不对称，须明示收窄 |

注：V5 保留 2 条是计划口径，分支代码当前仍 7 条实际路径（steps 1–4 未落地），草案引用时应注明。

### 2.4 可复用结构（比草案预期少）

- OPF 主链**无 session 级 Volume Profile**，footprint 只有 15 分钟滚动窗（逐笔队列 + M5 分桶价位字典），有单根 M5 POC、区内密度/参与度捕获。§2.1 当日 bin 分位 + §2.3 跨日区需**新建 session 级聚合状态**，只能复用逐笔入口与分组写法。
- 旧链 `HigherTimeframeAggregator` 的 POC + 70% ValueArea 算法可作参考，非主链。
- `ZoneQualityScore` 不可直接复用：ZoneType 分只认 Bull/BearFVG，套牢区恒失该项，且它进 SetupQualityScore 门禁。新建 `TrappedZoneScore`，只借 ScoreBreakdown 结构。
- 日志：zones.csv 是出生登记非状态流水，`EnsureHeader` 仅文件不存在时写表头，加列会与旧文件错位。新记录必须新 kind/新文件，且不得塞进 V5 step-0 的 `path_reduction_v5` Schema=1 字段集（验收分母已冻结）。审计异常隔离须同 step-0 P1-1 标准全捕获。

---

## 3. 规则逻辑审查

### 3.1 阈值自洽性

1. **离开距离 0.5×当日 ATR 量级问题（P1-4）**：若「当日 ATR」指日线级 ATR，NQ 日 ATR 量级下 0.5 倍是数十至上百点，区成立极晚、当日回区率必然极低，§5 样本量凑不齐；若指 M5 ATR14（分支现有），量级小一个数量级，含义完全不同。草案 Q4 二选一漏了第三个实际选项，且未写死口径名称。须先定口径再谈数值，建议离开距离改为与带宽和 M5 ATR14 挂钩的组合并在验证中分层。
2. **90 分位分母未定义（P1-5）**：当日 bin 分布是否含零成交 bin、价格范围取已成交全程还是固定窗、候选带如何搜索（滑动窗多重比较会批量造区）、带平均量达标是否等于成本簇——均未定义。低量时段（午盘/夜盘）90 分位过松问题草案 Q7 已自知，但绝对量下限未给。
3. **delta 主导强度 15% 的计算窗未定义（P1-5）**：带内 delta 按形成时段还是当日累计？形成时段如何界定（成本簇是滚动识别的）？分母用 Bid+Ask 还是含 Between 的 Volume？unknown 方向量如何处理？不写死则同一带在不同实现下类型可翻转。
4. **套牢推断的代理性质未声明（P2）**：净主动买入主导 ≠ 多单库存沉淀，做市/对冲/平仓单都会产生主动成交。定义文档应明示这是代理变量，验证方案测的正是代理是否有效，避免把叙事当机制。
5. **回测计数与衰减细则缺失（P2）**：一次回区内多次进出算几次、A/B 分级标准、强度衰减如何影响用法，均待定；与现有 SZ 的 TestedOnce/Twice 口径不同，日志字段须分开。
6. bin 1 点、带宽 ≤6 点本身无明显自相矛盾，但高波日 6 点带可能过窄、低波日过宽，草案 Q2 已列 bin 对照，同意纳入分层。

### 3.2 验证方案可执行性

1. **防事后画线原则成立**，但判定点口径未锁定（bar 收盘 vs 盘中实时，见 D3 历史 footprint 限制），不锁则 Replay 样本与实盘触发不可比（P1-6）。
2. **对照组匹配不足（P1-7）**：「同宽度随机带」若不匹配距现价距离、形成时段与波动状态，反应率差可能只是距离效应。对照组须同日、同宽、同距现价距离带、同回区定义抽样。
3. **样本量功效不足（P1-7）**：40 次回区事件下 55% vs 对照差 10pp 的检验功效很低，结论大概率落在灰区。建议样本量按功效倒推（或把过关线改成置信区间下限表述），且分层统计（A/B×类型×时段）在 60 区样本下每格个位数，只能作探索不能作裁决。
4. **反应定义不对称（P2）**：反应 = 向套牢反方向移动 ≥1 倍带宽，带宽本身可变（≤6 点），宽带反应门槛更高，与强度分级耦合。建议反应幅度同时报固定点数口径。
5. 阈值源于视频案例的过拟合风险草案 Q8 已自知，对照组 + 样本外日期段复测方向正确；补一条：阈值调整后须用新日期段重测，不得在同一批 Replay 日期上调参后报同一批结果。

---

## 4. P0 / P1 / P2 清单

### P0（定义不成立或数据拿不到）：无

Q3 语义成立，D1–D7 实盘全可得，Replay Ticks 模式基本可得。定义不因数据问题被推翻。

### P1（须改规则或先实证，共 8 项）

| # | 问题 | 处置 |
|---|---|---|
| P1-1 | Replay 逐笔投递方式未实证：分支 `OnNewTrades` 批量回调不进 footprint 聚合，若 Replay 批量投递，套牢区聚合静默缺数据 | 实现前实测 Replay 回调形式；聚合入口须同时挂 OnNewTrade 与 OnNewTrades |
| P1-2 | D6 Replay 前日 bar 加载，跨日区在 Replay 当日开盘可能无前日分布 | 实证 CurrentBar/首根 bar 时间，或规定回放段提前一个交易日 |
| P1-3 | 草案 §4.3 口径错误：ESResponse 的 0.5 是 K 线极值外缓冲非区域外；binding 约束是 8.5/15 点与 RR≥1.0 非 50 点 | 草案修正：噪声缓冲按路径分别定义基座，超限判定改对 binding 约束 |
| P1-4 | 离开距离 0.5×当日 ATR 口径未定且量级可致区成立过晚、样本枯竭；与分支 M5 ATR14 不同物 | 写死 ATR 口径名称，数值随口径重定，验证分层 |
| P1-5 | 90 分位分母、候选带搜索算法、delta 计算窗与分母（Bid+Ask/Volume/unknown）未定义，类型判定可翻转 | 定义文档补齐四项口径后才可实现 |
| P1-6 | 判定点口径未锁定（bar 收盘 vs 盘中实时），历史 footprint 不可还原 bar 内分布 | 锁定 bar 收盘判定，或明示接受实盘/回放口径差 |
| P1-7 | 验证对照组未匹配距离/时段/波动；40 次回区样本对 55%/10pp 过关线功效不足 | 对照组匹配设计 + 样本量按功效倒推或改置信区间表述 |
| P1-8 | session 级聚合层不存在，footprint 仅 15 分钟窗且挂研究日志开关 | 新建当日+前一日 bin 量/delta 聚合状态，开关与研究日志解耦 |

### P2（建议，共 7 项）

| # | 建议 |
|---|---|
| P2-1 | 「不依赖 ES 期权」改软依赖准确表述；联测 Replay 备 PriceReady 归档行 |
| P2-2 | §1.3/§4 对称用途按保留集方向收窄明示（Breakaway 仅 Long 等） |
| P2-3 | 定义文档明示 delta 套牢为代理变量，非库存实测 |
| P2-4 | 回测计数、A/B 分级、衰减用法细则补齐，字段与 SZ 分开 |
| P2-5 | 反应幅度同时报固定点数口径，消除带宽耦合 |
| P2-6 | 阈值调整后用新日期段复测，禁止同批调参同批报告 |
| P2-7 | 草案层 A/层 B 混述修正；引用 PriceVolumeInfo 语义时绕开本页、引 Cluster Search + IndicatorCandle |

---

## 5. 能否交 Qian 确认

**能。** 建议确认范围：

1. **方向**：成交密集 + 套牢方向，数据层面成立（Q3 通过），无 P0。
2. **命名 Q1**：`TrappedZone` 独立命名并存，连同字段级隔离清单一并定死。
3. **阈值**：暂不确认数值——P1-4/P1-5 口径未定之前数值无意义。先定 ATR 口径、90 分位分母、delta 计算窗，再确认数值。
4. **前置实证**：P1-1/P1-2 两项 Replay 实测做完之前，不进 §5 批量统计，更不交 Codex 实现执行参照层；可先交 Codex 的仅限聚合层与记录层（不进执行链）。

草案其余未决问题 Q2/Q5/Q6/Q9/Q10 复检无异议，按草案建议处置即可，其中 Q5「先只记录」与 RR 门禁证据相容，建议采纳。
