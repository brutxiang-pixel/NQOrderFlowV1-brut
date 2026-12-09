# TrappedZone 聚合 + 记录 + 可视化规格（定稿，可交 Codex 开工）

- 日期：2026-12-09
- 状态：**定稿规格。Qian 已确认：独立命名 `TrappedZone`、先做聚合 + 记录层；2026-12-09 补充目标：基于当前运行的 2.29 版本优化，新版本须能在图上画出 TrappedZone 区域，且启动后先回扫历史 K 线划出显著区（历史回填）。**
- 基线版本：2.29（分支 codex/atas-x-3.0 当前运行版）。本规格为 2.29 之上的增量，不回退 V5 step-0 已完成项。
- 输入：`SIGNIFICANT-ZONE-DEF-DRAFT-2026-12-09.md`（定义草案）+ `SIGNIFICANT-ZONE-DEF-CHECK-2026-12-09.md`（独立复检，P0×0 / P1×8 / P2×7）。本文吸收复检全部 P1 口径修正；与草案冲突处以本文为准。
- 定义方向（Qian 已确认）：**成交密集 + 套牢方向**。TrappedZone = 套牢单最密集的价格带，画在套牢者成本簇上而非极值点；阻力型（带内主动买入主导、价格向下离开、多单被套）在上方，支撑型（带内主动卖出主导、价格向上离开、空单被套）在下方。
- 代理变量声明（复检 P2-3）：带内净主动成交方向是套牢库存的**代理变量**，不是库存实测。做市、对冲、平仓单都会产生主动成交。本规格采集的数据正是用来验证该代理是否有效，不得在代码注释或日志中把代理叙事写成机制事实。

---

## 1. 范围（写死）

### 1.1 本规格做四层（聚合 + 记录 + 历史回填 + 可视化）

1. **聚合层**：新建 session 级逐价位成交聚合状态（当日 + 前一交易日），按价格 bin 累计量与方向量。现有 footprint 仅 15 分钟滚动窗且挂研究日志开关（复检 P1-8），本层为新建，不复用其窗口状态，只复用逐笔入口与分组写法。
2. **记录层**：TrappedZone 候选区生成、成立判定、生命周期管理、回区事件与随机对照组事件的日志记录。
3. **历史回填层（2026-12-09 Qian 补充）**：策略/指标启动时，先回扫启动时点之前的历史 K 线（初始口径：当日 session 已走完部分 + 前一完整交易日；可配置回扫天数，默认 2 个 session），用与实时完全相同的生成/成立/生命周期规则重演，划出启动时点仍有效的 TrappedZone。回填区必须标注来源 `TzOrigin=Backfill`（实时区 `TzOrigin=Live`），样本统计时可分开；回填重演只能用每个历史时点之前的数据，禁止用全段分布事后挑区（防事后画线，见 §4.8）。
4. **可视化层（2026-12-09 Qian 补充）**：在图表上以矩形带绘制 TrappedZone 区域（阻力型/支撑型不同颜色，Candidate 与 Established 不同透明度/边框，失效/注销后淡出或移除可配置），带标签显示 TZ ID 与类型。绘制只读记录层状态，不得反向影响判定与交易（见 §4.9）。

### 1.2 明确不做（硬边界）

- **不改** `BreakawayFvg_Qualified`、`ESResponseAlignedBreakout` 两条保留路径（及分支当前其余实际路径）的下单、止盈、止损、门禁逻辑；
- **不拦截、不否决、不加分**任何信号；TrappedZone 数据不得进入 `SetupQualityScore` 或任何现有评分/门禁；
- 不做执行参照层（止盈上限参照、失效参照、假突破拦截、止损噪声缓冲）——全部列入 §9 后续阶段，须样本验证 + Qian 另行确认后才立项；
- 不新增下单路径，不做「到区反手」；
- 记录层异常必须全捕获隔离（同 V5 step-0 P1-1 标准）：聚合/记录代码任何异常不得穿透执行链、不得影响下单与持仓管理。

### 1.3 开关

- 独立开关 `EnableTrappedZoneRecording`，**不继承** `EnableResearchLogging`（复检 §2.2：现有 SZ 与 footprint 采集挂在该开关下，TrappedZone 须解耦）；可视化另设开关 `ShowTrappedZones`（默认开），回扫天数参数 `TzBackfillSessions`（默认 2）；
- 开关关闭时聚合与记录全部停跑，零行为变化；开启时只写日志，交易行为与关闭时逐笔一致（验收项，见 §8）。

---

## 2. 命名隔离清单（字段级，零共享）

现有 `SignificantZone`（SZ）本体是 FVG 低成交缺口带，与 TrappedZone 成交密集带生成逻辑反义、方向语义可反转（同一带可同时是 BullFVG 支撑区与阻力型套牢区）。隔离为必需项，逐条落地：

| 项 | TrappedZone（本规格） | 禁止复用 |
|---|---|---|
| 类型名 | `TrappedZone` 独立 record | 不得继承/嵌套 `DetectedZone`、`SignificantZone` |
| ID 前缀 | `TZ-{seq}`（seq 为 session 内递增序号，跨 session 以 `TzSessionDate` 区分） | 不得用 `SZ-` 前缀或裸 `ZoneId` |
| 类型枚举 | `TzKind ∈ {Resistance, Support}`（指区的作用方向：上方阻力 / 下方支撑） | 不得复用 Bull/Bear、BullFVG/BearFVG 枚举值 |
| 评分名 | `TrappedZoneScore`（本阶段可只记录原始分量，不合成总分；如合成须用此名） | 不得复用 `ZoneQualityScore`（其 ZoneType 分只认 Bull/BearFVG，套牢区恒失该项） |
| 日志文件 | 新文件 `trapped_zones.csv`（区登记）+ `trapped_zone_events.csv`（事件流水），各带 `TzSchemaVersion=1` | 不得写 `zones.csv`（出生登记、表头仅文件不存在时写、加列错位）；不得塞进 V5 step-0 `path_reduction_v5` Schema=1 冻结字段集 |
| 日志 kind | `trapped_zone` / `trapped_zone_event` / `trapped_zone_control` | 不得复用现有 zone/signal kind |
| 距离字段名 | `NearestTrappedZoneDistance`（如需记录） | 不得复用 `NearestSignificantZoneDistance` |
| 字段前缀 | 全部字段 `Tz` 前缀（见 §7 字段表） | 不得与 SZ 的 ZoneType/ZoneFreshness/TouchCount/Mitigated 同名混用；回测计数用 `TzRetestCount`，与 SZ TestedOnce/Twice 口径独立 |
| 生命周期状态 | `TzState ∈ {Candidate, Established, Retesting, Expired, Invalidated, Exhausted}` | 不得复用 SZ 的 Observed/Active/TestedOnce/TestedTwice/Consumed |

分支内 `trapped` 零占用（复检已核），以上命名无冲突。

---

## 3. 聚合层规格

### 3.1 Session 口径

- Session 边界与分支现有 Globex 日切换口径一致（与 SZ Expired 的日切换同源），`TzSessionDate` 记录所属 Globex 交易日；
- 同时维护**当前 session** 与**前一 session** 两套聚合状态；session 切换时当前转前一、再前一丢弃，自定义状态在 `OnRecalculate` 中自行重置（全量重算不清自定义字段，复检 D6）；
- 夜盘成交计入所属 Globex session（草案 Q6 建议口径，初始采用，待样本后确认）。

### 3.2 价格 bin 与聚合量

| 项 | 初始口径 |
|---|---|
| bin 粒度 | 1 点（4 tick），bin 边界对齐整数点；NQ/MNQ 同口径（Q2 粒度对照 0.5/1/2 点列入后续分层，本阶段只采 1 点，但日志保留逐价位原始量以便离线重切——见下） |
| 每 bin 聚合量 | `TzBinVolume`（总成交量）、`TzBinAskVolume`（主动买入量）、`TzBinBidVolume`（主动卖出量）、`TzBinUnknownVolume`（方向未知量）、`TzBinFirstTradeTime`、`TzBinLastTradeTime`、`TzBinTradeCount` |
| 数据入口 | 逐笔入口同时挂 `OnNewTrade` 与 `OnNewTrades`（复检 P1-1：批量回调不进现有 footprint 聚合，聚合入口必须双挂，防 Replay 批量投递时静默缺数据） |
| 方向分类 | 沿主链 `trade.Direction`（Buy→Ask 量、Sell→Bid 量、其他→Unknown 量）。语义依据：PriceVolumeInfo Ask/Bid 为主动买卖成交量（官方确认，证据引 Cluster Search + IndicatorCandle 两页，绕开 PriceVolumeInfo 本页含糊定义，复检 P2-7） |
| 性能 | 增量聚合，禁止每 tick 全量重扫价位格；候选区评估只在 M5 bar 收盘时触发（§4.4 判定点口径），OnCalculate 当前 bar 每 tick 调用且慢时平台跳过，不得依赖逐 tick 回调完整性做判定 |

逐价位原始量保留：日志层除区级汇总外，须能导出 session 级 bin 分布快照（成立时点与 session 结束各一份，或等价的可重建记录），支撑离线改阈值重算，避免阈值一改就重跑 Replay。

### 3.3 Delta 分母口径（复检 P1-5 落地）

- 带内净 delta `TzNetDelta = TzAskVolume − TzBidVolume`；
- 主导强度 `TzDeltaRatio = |TzNetDelta| / (TzAskVolume + TzBidVolume)`，**分母只用 Ask+Bid**；
- `Between` 量（价差内成交）与 unknown 方向量**不进 delta、也不进分母**，但单独记录 `TzUnknownShare = TzUnknownVolume / TzVolume`，用于评估分类质量（实证任务 E3）；
- `IsBidAskVolumeMissing` 当前版本不可依赖（复检已核），不得引用。

---

## 4. 记录层规格：候选区生成与生命周期

> 以下全部为**初始口径，待样本后由 Qian 确认阈值数值**。口径（怎么算）本规格写死，数值（算到多少算成立）是验证起点，日志须记录原始分量以便离线改数值重判。

### 4.1 候选带搜索算法（复检 P1-5 落地）

每根 M5 bar 收盘时，对当前 session 聚合状态执行：

1. **分母定义**：取当前 session 已成交时段内 `TzBinVolume > 0` 的全部 bin（零成交 bin 不进分母），bin 量分布的 90 分位记 `TzP90BinVolume`。有效 bin 数 < 30 时本 bar 不生成候选（开盘初期样本不足，防伪区）。
2. **滑动窗搜索**：窗宽 w ∈ {2,3,4,5,6} 点（连续 bin），步长 1 点，逐窗计算带内 bin 平均量 `TzBandAvgBinVolume`。达标条件：`TzBandAvgBinVolume ≥ TzP90BinVolume`。
3. **非极大抑制**：达标窗按 `TzBandAvgBinVolume / TzP90BinVolume`（记 `TzDensityRatio`）降序，重叠率 > 50% 的窗只保留最高者，防滑动窗多重比较批量造区。
4. **形成时长过滤**：带内首末成交时间跨度 ≥ 10 分钟，且成交分布于 ≥ 3 根不同 M5 bar，防单根爆量 K 瞬间造区。
5. **绝对量下限**（草案 Q7）：带总成交量 ≥ 当日已成交时段总量的 1%（初始值），防低量时段 90 分位过松。
6. 通过以上者登记为 `Candidate`；同带（上下沿完全相同）重复达标只更新分量不重复登记；与已成立区重叠 > 50% 的候选不再登记（成立区优先）。

### 4.2 套牢确认（Candidate → Established）

M5 bar 收盘时判定，三条件同时满足即成立，成立时点冻结、边界冻结，此后不得重画：

1. **离开距离**：收盘价自带远沿单边离开 ≥ `max(1.5 × 带宽, 1.0 × M5 ATR14)`。口径说明见 §4.3。日志同时记录离开距离的点数、带宽倍数、ATR 倍数三口径。
2. **方向相反**：离开方向与带内主导 delta 方向相反。带内 delta 计算窗 = **当前 session 累计至判定 bar** 的带内 Ask/Bid 量（初始口径；形成时段窗作为离线对照口径保留原始数据）。净 delta > 0 且价格向下离开 → `Resistance` 型；净 delta < 0 且价格向上离开 → `Support` 型。
3. **主导强度**：`TzDeltaRatio ≥ 15%`（初始值）。

成立时同步生成随机对照组（§6）。Candidate 若在成立前价格收盘穿越带体至另一侧、或 session 结束仍未成立，记 `Expired` 注销并留痕（候选转化率本身是诊断数据）。

### 4.3 ATR 口径（复检 P1-4 落地）

- **废弃草案「0.5 × 当日 ATR」**：日线级 ATR 量级下 0.5 倍为数十至上百点，区成立极晚、当日回区样本枯竭，量级错误。
- **初始选择：复用分支现有 `CalculateAtr14`（M5 简单平均 TR）**，离开距离阈值取 `max(1.5 × 带宽, 1.0 × M5 ATR14)`。理由：① 与分支现有波动口径同物、可复用、Replay/实盘一致；② 量级与带宽（≤6 点）可比，区能在当日成立并留下回区观察窗；③ 开盘即有值（前序 bar 递推），无盘中分母漂移。
- 日志记录判定 bar 的 M5 ATR14 原值，离线可换算其他倍数重判；倍数数值（1.5 / 1.0）为初始值，待样本后 Qian 确认。

### 4.4 判定点口径（复检 P1-6 落地）

- **全部判定锁定 M5 bar 收盘**：候选生成、成立、回区进入/离开、穿区失效、注销，均以 M5 收盘价与收盘时点聚合状态为准；
- 理由：历史 footprint 是 bar 最终聚合、bar 内分布不可还原，盘中实时判定会使 Replay 样本与实盘触发不可比；
- 盘中影线穿刺不触发任何状态变化（与现有路径收盘口径一致）。

### 4.5 生命周期与注销

| 规则 | 初始口径 |
|---|---|
| 有效期 | 成立当日 session + 下一 session；跨 session 区在新 session 开盘首根 M5 收盘时复核：隔夜跳空收盘已穿远沿 → `Invalidated` 注销 |
| 回测计数 | `TzRetestCount`：成立后价格收盘进入带内记 1 次回区事件；须先有 ≥1 根 M5 收盘在带外，再次收盘入带才记下一次（同一次回区内多次进出不重复计数，复检 P2-4） |
| 强度分级 | 初始按 `TzDensityRatio` 分 A（≥1.5）/ B（<1.5）两级记录，不影响任何行为；衰减只体现在日志分层，不做执行干预 |
| 注销 | 回测 ≥ 3 次 → `Exhausted`；收盘穿越远沿 → `Invalidated`；有效期届满 → `Expired`。注销时点与原因全部留痕 |

### 4.6 方向不对称明示（复检 P2-2）

本阶段只记录不执行，区生成对阻力/支撑两型对称采集。但须知保留集方向不对称（Breakaway 仅 Long；ESResponse MNQ 双向、NQ 仅 Long），后续执行参照层若立项，用途表述须按此收窄，不得沿用草案对称表述。ESResponse 软依赖 ES 期权（阈值 EM 代理缩放 + OptionsGate 硬门，复检 P2-1）：TrappedZone 层本身不依赖 ES 期权数据成立，但联测 Replay 仍需 PriceReady 归档行——记录层独立跑 Replay 不受此限，与路径联跑时注意。

### 4.7 草案口径错误修正备忘（复检 P1-3，本阶段不执行但定稿留痕）

草案 §4.3 两处错误**作废**，后续执行参照层立项时以此为准：① ESResponse 的 0.5 点是候选 K 线极值外缓冲、回踩锚点冻结，与区域无关；Breakaway 的 0.5 点才是 FVG 下沿外缓冲——噪声缓冲须按路径分别定义基座。② binding 约束是 Breakaway 生成风险 ≤ 8.5 点、ESResponse-MNQ 初始风险 ≤ 15 点、RR ≥ 1.0，**不是 50 点**；草案「超 50 点硬上限弃单」口径删除。

---

### 4.8 历史回填（启动回扫）

- 触发时点：指标/策略加载完成、首根实时 bar 判定之前，一次性回扫；回扫期间不下单、不改现有路径状态。
- 数据来源优先级：① ATAS 历史逐笔/footprint 数据（若 API 可得，E2/E5 实证）；② 若逐笔历史不可得，退化为历史 K 线 + bar 级量/delta 近似（PriceVolumeInfo 历史 bar），并在日志标注 `TzBackfillFidelity=BarApprox`（逐笔为 `Tick`），两种保真度的区样本分开统计，不得混算反应率。
- 重演规则：按时间顺序逐 bar 推进，判定点仍为 M5 bar 收盘（§4.4），候选生成/套牢确认/衰减/注销与实时完全同代码路径；90 分位等分布量只用该时点之前已成交数据计算。
- 输出：启动时点仍处于 Candidate/Established/Retesting 的区进入实时状态机继续跟踪；已失效/注销的区只写日志不绘制（或按 §4.9 配置淡显）。
- 性能：回扫 2 个 session 须在可接受时间内完成（验收 §8.7），增量聚合禁止 O(n²) 全量重算；回扫失败/数据不足时降级为无回填启动并写日志告警，不得阻塞策略启动与交易。

### 4.9 图上绘制

- 绘制对象：每个有效 TrappedZone 一个矩形带，横向自区形成时点延伸至当前 bar（失效后延伸至失效时点并淡出/移除，配置项 `TzDrawExpired` 默认移除）。
- 样式：Resistance 与 Support 不同颜色；Established 实边框、Candidate 虚边框/低透明度；标签 `TZ-{seq} R/S`，可选显示带宽点数与回测次数。颜色/透明度做成参数，默认不遮挡 K 线与现有 SZ/FVG 绘制。
- 更新节流：随 M5 bar 收盘判定更新，不逐 tick 重绘；绘制异常全捕获隔离（同 §1.2 标准），绘图失败不得影响记录与交易。
- 隔离：绘图对象命名 `TZ-` 前缀，与现有 SZ/FVG 绘图对象零重名；`ShowTrappedZones` 关闭时清除全部 TZ 绘图对象且不影响记录层。

## 5. 实证任务清单（给 Codex，结果回填本文档附录）

实证未完成前，记录层数据不得进入批量反应率统计。共 **4 项**：

| # | 实证项 | 验证方法 | 通过标准 |
|---|---|---|---|
| E1 | Replay 逐笔投递方式（P1-1） | Ticks 模式 Replay 同一交易日，分别统计 `OnNewTrade` 与 `OnNewTrades` 回调次数/逐笔总量，与聚合层 session 总量对账 | 双入口合计逐笔量与图表成交量一致（误差 ≤ 0.1%）；确认批量回调是否出现、聚合双挂无重复计数（同一笔不得两入口各计一次，须有去重或互斥逻辑并写明） |
| E2 | Replay 前日数据加载（P1-2 / D6） | Select date/period 模式回放某交易日，记录首根 bar 时间与前一 session 聚合状态是否可用 | 明确结论二选一并回填：(a) 前日分布可直接重建；或 (b) 不可，则规格执行口径改为回放段至少提前一个完整交易日开始，跨日区样本只统计满足此条件的日子 |
| E3 | unknown 方向占比（Q3 延伸） | 实盘与 Replay 各采 ≥ 3 个交易日，统计 `TzUnknownShare` 分布（全 session 与带内分别报） | 给出占比数值与时段分布；若带内 unknown 占比中位数 > 20%，须回告评审重估 delta 主导强度口径（不自动改阈值） |
| E4 | Replay delta 与实盘一致性（D2） | 同一交易日实盘记录与 Ticks Replay 记录逐 bin 对账 Ask/Bid 量 | 逐 bin 量差异分布报告（中位数/95 分位相对误差）；官方注明 Replay best bid/ask 为近似计算，差异量级须量化后才可把 Replay 样本与实盘样本合并统计 |

回填格式：每项在附录 A 记日期、环境（模式/品种/日期段）、结果数值、结论。通过/不通过均须回填，不通过项由评审决定绕法，不得静默跳过。

---

## 6. 随机对照组生成（复检 P1-7 修正）

每个区成立时，同步生成 1 个对照带并按同一生命周期记录回区事件：

- **匹配条件**：同 session、同带宽、同侧（同为价格上方或下方）、距成立时点收盘价的距离与真实区距离偏差 ≤ 20%（距离带匹配，防距离效应冒充反应率差）；
- **抽样**：在满足匹配的价位中以确定性种子（区 ID 哈希）随机取一带，种子与抽样范围写入日志，保证可复现；
- **排除**：对照带不得与任一已成立 TrappedZone 重叠 > 50%，不得落在当日 bin 量 90 分位以上的密集带上（对照组须是「非成本簇」带）；
- **记录**：对照带事件写入同一事件文件，kind = `trapped_zone_control`，字段与真实区同构（§7），`TzIsControl=1`，关联 `TzControlOfZoneId`；
- 对照组只记录，不产生任何交易行为（与真实区同等隔离）。

---

## 7. 日志字段表（TZ 隔离命名）

### 7.1 `trapped_zones.csv`（区登记，一区一行，状态变更追加新行或更新行须二选一并在表头注释写明；建议追加行保审计）

| 字段 | 说明 |
|---|---|
| `TzSchemaVersion` | 固定 1 |
| `TzZoneId` | `TZ-{seq}` |
| `TzSessionDate` | 形成所属 Globex 交易日 |
| `TzSymbol` | NQ / MNQ |
| `TzKind` | Resistance / Support（Candidate 阶段未定型时记 Pending，成立时定型） |
| `TzBandLow` / `TzBandHigh` | 带下沿 / 上沿（点） |
| `TzBandWidthPoints` | 带宽（点） |
| `TzCandidateTime` | 首次达标候选时点（M5 bar 收盘时间） |
| `TzEstablishedTime` | 成立时点（未成立为空） |
| `TzBandVolume` | 成立时点带总成交量（session 累计口径） |
| `TzBandAskVolume` / `TzBandBidVolume` / `TzBandUnknownVolume` | 带内方向量分解 |
| `TzNetDelta` / `TzDeltaRatio` / `TzUnknownShare` | §3.3 口径 |
| `TzDensityRatio` | 带平均 bin 量 / 当日 90 分位 bin 量 |
| `TzP90BinVolume` | 判定 bar 的 90 分位分母原值 |
| `TzGrade` | A / B（§4.5） |
| `TzDeparturePoints` / `TzDepartureBandWidths` / `TzDepartureAtrMultiple` | 离开距离三口径 |
| `TzAtr14M5` | 判定 bar 的 M5 ATR14 原值 |
| `TzState` | Candidate / Established / Retesting / Expired / Invalidated / Exhausted |
| `TzRetestCount` | 回测次数 |
| `TzClosedTime` / `TzCloseReason` | 注销时点与原因 |
| `TzIsControl` / `TzControlOfZoneId` | 对照组标记与关联真实区 |
| `TzControlSeed` | 对照组抽样种子（真实区为空） |

### 7.2 `trapped_zone_events.csv`（事件流水）

| 字段 | 说明 |
|---|---|
| `TzSchemaVersion` / `TzZoneId` / `TzIsControl` | 同上 |
| `TzEventType` | Established / RetestEnter / RetestExit / Invalidated / Expired / Exhausted |
| `TzEventTime` | M5 bar 收盘时间 |
| `TzEventClose` | 事件 bar 收盘价 |
| `TzRetestIndex` | 第几次回区（RetestEnter 时填） |
| `TzReactionPoints` | 回区后向套牢反方向最大移动（固定点数口径，复检 P2-5；统计窗 = 入区后 12 根 M5 bar 或穿区为止，取先到） |
| `TzReactionBandWidths` | 同上，带宽倍数口径 |
| `TzCrossedFarEdge` | 是否收盘穿越远沿（0/1） |
| `TzBarsToReaction` | 入区至反应极值的 bar 数 |
| `TzSessionPhase` | 形成/回区时段分层（开盘/午盘/尾盘，边界按现有路径时段口径并在表头注释写明） |

字段只增不改：Schema 升级须升 `TzSchemaVersion` 并保留旧文件，不得原地改列（zones.csv 加列错位教训）。

---

## 8. 验收标准

1. **聚合对账**：抽样 ≥ 3 个交易日，聚合层 session 总量、逐 bin 量与 ATAS footprint / Cluster 视图抽样对账一致（逐 bin 相对误差中位数 ≤ 0.1%，差异须有解释：Between/unknown 口径等）。
2. **Replay 跑通**：Ticks 模式 Replay ≥ 10 个交易日无异常、无静默缺数据（E1 双入口对账通过为前提），区生成/成立/回区/注销事件日志完整，字段无空缺异常（未成立区 `TzEstablishedTime` 为空属正常）。
3. **零干预验证**：同一 Replay 日期段开关开/关各跑一遍，两条保留路径信号与订单逐笔一致。
4. **统计可支撑**：日志可离线算出回区率、反应率（固定点数与带宽倍数双口径）、穿区率，且真实区与对照组可同口径对比（距离/时段已匹配）；原始分量齐全，改阈值可离线重判、不必重跑 Replay。
5. **实证回填**：E1–E5 全部回填附录 A，结论明确；未通过项有评审处置记录。
6. **性能**：聚合增量实现，Replay 高倍速下无明显卡顿/回调丢失（以 E1 对账结果为据，不接受「感觉不卡」）。
7. **历史回填**：冷启动后回扫默认 2 个 session，启动时点有效区与「从回扫起点连续运行到启动时点」得到的区集合一致（同 ID 口径外，带上下沿/类型/状态一致）；回填保真度标注正确；回扫耗时记录在日志。
8. **可视化**：图上矩形带与日志中有效区一一对应（数量、上下沿、类型、状态样式）；开关关闭后绘图对象清零、记录与交易不受影响；与现有 SZ/FVG 绘制同图共存无重名覆盖。

---

## 9. 未决 / 后续（不在本规格内）

| # | 事项 | 前置条件 |
|---|---|---|
| F1 | 阈值数值确认（90 分位、15% delta 强度、离开倍数、回测上限、bin 粒度对照 0.5/1/2 点） | 本规格采集样本后，Muse 提修订值、Qian 确认；阈值调整后须用新日期段复测，禁止同批调参同批报告（复检 P2-6） |
| F2 | 反应率过关线与样本量 | 草案 ≥60 区/≥40 回区、55%/对照差 10pp 功效不足（复检 P1-7）；样本量按功效倒推或改置信区间下限表述，采集一轮基线后定线，定线后不得因结果不好看下调（草案 Q9） |
| F3 | 执行参照层（止盈上限、失效参照、假突破拦截、止损噪声缓冲） | F1+F2 过关且 Qian 另行裁决；基座与 binding 约束按 §4.7 修正口径；止盈干预方式（目标下修 vs 减仓推保护，草案 Q5）届时定 |
| F4 | 跨日区正式启用（执行层） | E2 实证结论 + 跨日样本单独统计达标；注：历史回填绘制已在本规格内（§4.8），F4 指跨日区进入执行参照 |
| F5 | 与现有 SZ 的关系演进（长期并存/合并/替代） | 本阶段并存隔离已定死；演进须样本证据 + Qian 裁决 |

---

## 附录 A：实证结果回填（Codex 填写）

| # | 日期 | 环境（模式/品种/日期段） | 结果数值 | 结论 |
|---|---|---|---|---|
| E1 | | | | |
| E2 | | | | |
| E3 | | | | |
| E4 | | | | |
| E5 历史逐笔/footprint 可得性（回填保真度） | | | | |

## 附录 B：口径决策速查（初始口径一览）

| 口径 | 初始定义 | 来源 |
|---|---|---|
| bin / 带宽 | 1 点 bin 对齐整数点，带宽 2–6 点滑动窗 | 草案 §2.1 + §4.1 搜索算法补齐 |
| 90 分位分母 | 当前 session 已成交时段非零 bin 量分布，有效 bin <30 不生成 | P1-5 落地 |
| delta 计算窗 | session 累计至判定 bar | P1-5 落地 |
| delta 分母 | Ask+Bid，Between/unknown 不进 delta 与分母 | P1-5 / Q3 |
| 离开距离 | ≥ max(1.5×带宽, 1.0×M5 ATR14)，废弃 0.5×日 ATR | P1-4 落地 |
| 判定点 | M5 bar 收盘 | P1-6 落地 |
| 对照组 | 同 session/同宽/同侧/距离 ±20% 匹配，确定性种子 | P1-7 落地 |
| ESResponse 约束 | 8.5/15 点与 RR≥1.0，删 50 点口径 | P1-3 落地 |
