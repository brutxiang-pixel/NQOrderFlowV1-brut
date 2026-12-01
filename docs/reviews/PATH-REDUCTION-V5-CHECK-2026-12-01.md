# NQOrderFlowV1 路径减法 V5 独立复检报告（2026-12-01）

检查角色：独立检查员，未参与 V5 写作，以挑错态度检查，不默认 V5 正确。
检查对象：`PATH-REDUCTION-V5-2026-12-01.md`（下称 V5；名单：保留 2 条 BreakawayFvg_Qualified、ESResponseAlignedBreakout；备选 3 条 ESWallRejectionReversal、ESExpectedMoveExpansion、ESGammaConcentrationResponse；影子 2 条 FailureReverse_RetestFailed、CrossMarketIcebergOrderFlowReaction；停单转半自动 1 条 IcebergAbsorptionScalp）。
对照材料：`V5-ES-DEPENDENCY-2026-12-01.md`、`V5-EVIDENCE-EXTRACT-2026-12-01.md`、`PATH-REDUCTION-V4-2026-12-01.md`、`PATH-REDUCTION-V4-CHECK-2026-12-01.md`、`FABIO-REVIEW-2026-12-01.md`，及 GitHub 分支 `codex/atas-x-3.0` 经连接器实读（`list_commits` 复核 HEAD 仍为 `4b8d14f00a92e05cbf4a09ffd842979289d7f5d0`，父提交 `d3e6cf4`，与 V5 卷首声明一致）：`OptionsProxyEntryGate.cs`（全文）、`EsCrossMarketPaths.cs`、`EsOptionsProxyContext.cs`、`OptionsProxySnapshotStore.cs`、`IntradayEntryPolicy.cs`、`OpeningPullbackFailureStrategy.cs`（608KB 全文）、`OpeningPullbackFailureStrategy.Intraday.cs`、`OpeningPullbackFailureStrategy.NativeIceberg.cs`。未用本地旧 clone 作现行口径。用户约束（最终 2 条不依赖 ES 期权、ES 期权路径转备选不执行继续实盘采集、采集期 60 个实盘交易日、V4 第 5 节阈值数值已确认预注册、稳定优先盈利第二、MNQ 1 手唯一裁决口径）按任务背景采信。

**总评：V5 的地基（ES 依赖分类）经代码实读成立，新名单在「不读 ES 期权字段」读法下与用户约束自洽，阈值处置覆盖完整、乘数改写不冲突，勘误四项对应无误，绩效门数值正确标为待确认。无 P0。剩余 P1 五条均为规格层问题（Breakaway 的 ES 方向否决漏述致 §10.1 提问不完整、ZeroGamma 距离字段不可计算、步骤 4 三路径同版且 collect-only 切点未写死、EM 备选恢复门逻辑冲突、CrossMarket 砍除标准缺失），不推翻名单与框架，但其中两条（§10.1 提问范围、ZeroGamma 字段）须在用户裁决与步骤 0 冻结前先修正文本。用户裁决第 10 节事项后 V5 可交 Codex；步骤 0 可在裁决前先行（条件见第 4 节）。**

---

## 1. 逐项检查结论（对应检查清单 7 项）

### 第 1 项 ES 依赖分类一致性与代码抽查

**结论：V5 第 1 节分类表与 `V5-ES-DEPENDENCY` 报告逐条一致；抽查代码事实全部属实（实查六处，超出要求的三处）。仅一处漏述：Breakaway 的 ES 方向否决未写入 V5 第 1 节（见 P1-1）。**

- **ES 突破不读墙位/gamma/EM 锚点：属实。** `EsCrossMarketPaths.cs` 突破候选（第 113–118 行）只用 `esMove`（ES 期货 5 分钟价差）对 `responseThreshold`（第 83 行 `Max(0.5, ExpectedMoveProxy×5%)`）＋本地 K 线实体 ≥35%＋收盘破近 3 根结构；`OptionsProxyEntryGate.cs` 第 54–58 行对 `ESResponseAlignedBreakout` 只查 `|esMove|` 与方向一致。两处均不读 `CallWallProxy/PutWallProxy/GammaConcentration*/ExpectedMoveAnchor`。唯一期权派生字段为 `ExpectedMoveProxy` 缩放阈值，缺失退化 0.5 点。PriceReady 快照（`ObserveEsUnderlying` 在报价超 90 秒或 Rithmic 期权断开时以 Unavailable 为基底降级，墙位/EM/gamma 为空）下候选与门禁仍可成立。「软依赖」定性成立。
- **OptionsGate 为硬门：属实（双层）。** `OptionsProxyEntryGate.Evaluate` 返回非空字符串即拒绝：`SubmitEsCrossMarketCandidate`（`EsCrossMarketPaths.cs` 第 165 行起）门禁非空即记 `ES_CROSS_MARKET_REJECT` 并 return，不生成信号；中央漏斗 `TrySubmitReplayExecution`（`OpeningPullbackFailureStrategy.cs` 第 3292 行起）第 3315 行调 `OptionsEntryGateReason`，非空即 `AppendExecutionDecision(..., "Skip", ...)` 并 return，不提交订单。`OptionsEntryGateReason`（`EsOptionsProxyContext.cs` 第 632 行）对冰山三路径直接放行（`IsIcebergExecutionPath`，集合见 `NativeIceberg.cs` 第 783 行：NativeIcebergReaction、CrossMarketIcebergOrderFlowReaction、IcebergAbsorptionScalpPath），对 structureOnly 路径（Breakaway/FR）只要求快照 ModelReady/PriceReady＋ES 价格 ≤90 秒＋5 分钟参考 295–315 秒，不要求期权报价新鲜（`OptionsProxyEntryGate.cs` 第 21–24 行条件）。V5「硬门 fail-closed」表述准确。
- **ZeroGamma 恒 null：属实。** `EsOptionsProxyContext.cs` 的 `RecalculateEsOptionsProxy` 中 `decimal? zeroGamma = null; // A balanced net exposure is not a spatial gamma flip.`、`normalizedGamma = 0m`、`regime = "DealerGammaUnknown"`；快照 record（`OptionsProxySnapshotStore.cs` 第 5 行）无 VolatilityTrigger 字段；所读文件中 ZeroGamma 仅出现在 HUD 显示与变更检测，无任何入场门禁读取。V5 第 9 节对 V4 的修正属实。
- **附带核实三处，均与依赖报告一致**：①`EvidenceScore` 全仓仅一处调用（`NativeIceberg.cs` 第 469 行，冰山路径），手数唯一取面板 `ConfiguredExecutionQuantity`（`OpeningPullbackFailureStrategy.cs` 第 354 行），ScoreBreakdown 的 Passed 恒为 true——Breakaway 评分核清属实（见第 6 项）。②CrossMarket 冰山 fail-open：`ReadEsOptionsProxyAsOf` 历史语境读归档失败返回 Unavailable，`optionContext=false` 流程继续，证据分只写 HUD/日志。③剥头皮 Replay 禁用：`EvaluateIcebergAbsorptionScalp` 首行（`NativeIceberg.cs` 第 138 行）历史时间直接 return false；`SetEsOptionsProxy` 发布条件排除历史 Replay 时间、`ObserveEsUnderlying` 历史时间直接 return，Replay 下 ES 期权快照不产生新数据——V5 第 1 节公共机制两条属实。
- **漏述一处**：`OptionsProxyEntryGate.cs` 第 103–108 行对 Breakaway 另有 ES 响应对齐否决（`|esMove| ≥ responseThreshold` 且 ES 方向与下单方向相反 → `OptionsGate:ESResponseDisagreesWithBreakout`）。依赖报告 §1a 明示此条，V5 第 1 节 Breakaway 行只写「门禁只要求 ES 价格快照（PriceReady 可过），EM 仅缩放 ES 响应对齐阈值」，未写方向否决本身。分类结论（不读期权字段）不受影响，但 Breakaway 的执行结果依赖 ES 价格方向，不只是快照存在性——此点直接影响第 10 节读法提问的范围（P1-1）。

### 第 2 项 新名单证据强度与速率算术

**结论：保留 2 条的论证未以弱充强（负向先验、暂定集、绩效待采集裁决均明示）；V5 §2.3 四条理由与 V4 §3.5/§5.3 及证据抽取一致；速率算术全部复算成立。两处论证口径偏重（观察指标作选型理由、FR 先验乐观方向未注），记 P2。**

- **ES 突破以 B1 负向先验入选**：33 笔 MNQ 毛 −$111（净约 −$150）为收紧 `3de03c11` 前口径，V5 明示「保留是给收紧后规则一个采集裁决机会，不是绩效结论」、名单为暂定集、过样本门后绩效门不过则降级（第 7 节）。沿用 V4 §3.5「可测/不可测」尺子（有 33 笔基线可测收紧效果），该尺子本身在 V4 即自标 C 级框架推论，V5 未将其冒充统计证据。不构成以弱充强。
- **§2.3 四条理由逐条核对**：①FR 的 MNQ 专属样本为零（V4 §3.4、证据抽取 §4.1），收紧效果无 MNQ 基线可测——与 V4 §3.5 第 2 项一致（FR 的 Long 禁用本身是收紧记录，V4 已述，V5 未否认）。②样本门不可达：0.09×60≈5.4 < 门 ≥10——算术成立（见下）；V4 §5.3 按 120 日设门（0.09×120≈10.8≈11 勉强可达），120 日已被用户否决，V5 的推论成立。③单量下限：Breakaway 0.4＋FR 0.09≈0.49≈0.5 笔/日，Breakaway＋ES 突破 0.4＋3.3＝3.7 笔/日——算术成立；但 ≥2 笔/日 在 V4 §5.5 与 V5 第 4 节均为「观察指标非硬门」，V5 §2.3 将其用作落选理由之一、§10.1 备选方案又称改 FR 时「单量下限改为观察不裁决」，口径偏重（P2-1）。④时长 36 根最长、无品种级风险 cap——与 V4 §3.5 第 1 项、证据抽取 §4.4 一致。
- **速率复算**：0.09×60＝5.4、0.4×60＝24（门 ≥20 勉强）、3.3×60＝198（门 ≥30 约 9.1 日）、Wall 0.3×60＝18（门 ≥15）、EM 1.1×60＝66（门 ≥30）、Gamma 0.2×60＝12（门 ≥10）、单量期望 3.7 vs 0.5——全部成立，与 V4 §5.3 先验表一致。须注：FR 先验 0.09 为品种未拆口径且 V4 明示「先验偏乐观」，MNQ 单独速率只会更低，5.4 为乐观上限，V5 未注此方向（P2-2，不影响结论）。
- Breakaway 保留（B2，9 笔 3 手不可换算＋H1 5 笔一负一正）与 CrossMarket 落选（C 级零 PnL、去重速率未知）均与证据抽取汇总 A 一致，未高估。

### 第 3 项 阈值处置完整性

**结论：V5 第 4 节覆盖检查清单所列全部已确认数值，逐条处置与 V4 §5 对得上；乘数 120→60 改写与「已确认数值」不冲突（系数与上下限确未动），且 V5 已将其列入待确认，未冒充已确认。**

逐条核对（V4 §5 → V5 第 4 节）：影子折扣 0.05R/笔保留；合并容差 0.05R 保留（备选检验用）；FR 门 ≥10 保留数值、60 日未达报未裁决不降门；候选门公式改乘数（见下）；贴近 ≤5 ES 点保留；Gamma 分箱 [18–25/25–35/>35%] 与距集中位 [0–10/10–20/>20%]、EM 分箱 [75–85/85–100/100–110%] 与 >110% 单独成箱保留；单量下限 ≥2 笔/日保留为观察指标；逐路径样本门（ES 突破 ≥30、Breakaway ≥20、Wall ≥15、Gamma ≥10、EM ≥30、CrossMarket 模拟 ≥30、剥头皮标签 ≥500/模拟 ≥100）保留数值；bootstrap（Globex 日 block、10,000 次、种子 20261201）与 Wilson 95% 保留；价值区（70%、POC 并列、完整性 95%）保留；同事件键（5 分钟窗、NQ/MNQ 折叠）保留＋勘误。无遗漏。

- **乘数改写**：用户已确认的是系数 0.8 与上下限 30/100（CrossMarket 200），乘数 120 本是采集期参数。×60 后门值＝ceil（日均×48）夹 [30,100]，60 日累积量＝日均×60，门/累积＝0.8（未触上下限时），构造可达；×120 则门为累积量 1.6 倍，构造不可达（V4 复检 P1-4）。改写必要且不动已确认数值，V5 §10.2 仍列待确认，处置正确。
- 小瑕疵：V5 第 4 节逐路径行只列样本门数值，未带「且候选过公式门」限定语（V4 §5.3 对 Wall/Gamma/FVG/FR/CrossMarket 均有此限定；V5 第 3 节恢复门对 Wall/Gamma 补了此语，第 4 节未补），两处口径不一致（P2-3）；候选门计数窗（首月定门后计数是否含首月候选）未重述（P2-4）。V4 §5.1 的其余机制（入场价数据源、锁盈阶梯、平局/连亏/等分口径等）由 V5 卷首「量化门框架继续沿用」与第 3 节「与 V4 §5.1 一致」继承，未逐条重述，可接受；其中入场价回退前视问题（V4 复检 P2-4）继承未处理（P2-9）。

### 第 4 项 步骤与勘误

**结论：步骤 0–3、5–8 为单变量或采集/裁决阶段，成立；步骤 4 三条路径同版转备选，不符合 V5 自称的「真单变量」，且「只停订单提交」在代码上的切点未写死、存在早退陷阱（P1-3）。勘误四项与 V4 复检 P1-1/2/3/6 逐项对应无误，但勘误④继承的「距 Zero Gamma 距离」字段不可计算（P1-2）。**

- **步骤 4 切点实查**：ES 路径的候选生成与订单提交在代码上可分离，但切点位置决定采集存亡。`SubmitEsCrossMarketCandidate` 首行即查 `IsReplayExecutionPathEnabled(path)`（`EsCrossMarketPaths.cs` 第 167 行），不通过直接 return——信号、研究跟踪、门禁包一律不产生。中央漏斗 `TrySubmitReplayExecution` 则在 OptionsGate 之后才查同一开关并 Skip（`OpeningPullbackFailureStrategy.cs` 第 3383 行附近），且 `TryIntradayReaction` 在调中央漏斗之前已完成 `AppendSignal`＋`AddResearchTracker(submitReplayExecution: false)`＋`StartPathOpportunity`（`OpeningPullbackFailureStrategy.Intraday.cs`）；物理事件锁 `TryClaim` 在更后（第 3591 行），PathDisabled 的 Skip 不占锁。故：若 Codex 以「从 ReplayExecutionPath 配置移除备选 3 条」的朴素方式实现停单，ES 层早退将静默杀死备选采集，与 V5「继续采集」目的直接冲突；正确实现须新增 collect-only 标志、在中央漏斗层（或改 ES 层早退条件）断提交。V5 第 3 节只写「实现方式由 Codex 定，须保证研究跟踪与影子模拟口径与 V4 §5.1 一致」，未警告此陷阱、未写死切点与锁/attempts 语义。步骤 4 的观察判据（候选量与研究跟踪完整率）能事后发现误伤，故不至静默致命，记 P1。
- **步骤 4 非单变量**：V4 步骤 1–3 各只动一条路径，V5 步骤 4 一版同时停 Wall/EM/Gamma 三条并引入新 collect-only 机制，候选量变化无法归因到单条路径，与 V5 第 6 节表头「真单变量」自述不符（P1-3 同条）。
- **勘误四项对应核对**：①FR 止损改「回测确认结构与原区域上沿（以策略自身落的结构止损价字段为准）」删 0.5 点、Gamma 补「候选 K 线结构（同 EM）」、FVG 删 Short 对称或注外推——与 V4 复检 P1-1 及 §3 建议 1 一致。②窗号基准写死（美东自然日零时起分钟数、Globex 日＋窗号联合键）并删「与代码冻结同源」、改「钟表窗为统计配对口径，与代码墙位冻结有效期（触达锚定最多 5 分钟）是两回事」——与 P1-2 一致，且代码 `ValidLevelEvent` 确为触达后 5 分钟有效（`OptionsProxyEntryGate.cs` 第 112–115 行），表述属实。③EM 无锚点回退（无突破候选即独有、键仅配对）——与 P1-3 一致。④步骤 0 字段补列（PnL 符号、距 Zero Gamma/显著区距离、集中度与分母快照、距集中位距离、扩张倍数）——与 P1-6 清单一致，但其中「距 Zero Gamma 距离」在 ZeroGamma 恒 null 下不可计算（P1-2）。

### 第 5 项 绩效门补定（V4 复检 P1-5）

**结论：V5 第 7 节基本解决了 P1-5——执行集降级、影子恢复、备选恢复各有可执行标准，影子折扣适用范围已写明，新数值正确标为待确认、未误标已确认。两处残余：CrossMarket 砍除标准缺失（P1-5 本条），EM 备选恢复门与 V4 §5.2 合并门逻辑冲突（P1-4）。**

- 覆盖范围：P1-5 涉及 FR 恢复、CrossMarket 恢复/砍除、保留三条降级。V5 对应为影子恢复门（FR、CrossMarket）、执行集降级门（Breakaway、ES 突破）、备选恢复门（Wall/EM/Gamma，Wall 由保留降级转为备选恢复）。除 CrossMarket 砍除外均有标准：降级门三分支（下界<0 且点估计<0→降级；下界≥0→保留；区间含 0 但点估计≥0→维持续采）构成完备划分（点估计<0 时下界必<0），可执行。
- **CrossMarket 砍除缺失**：V4 处置表为「过绩效门恢复评审；未过绩效门正式砍除；未达样本门续采」，V5 第 7 节只有「下界>0→可恢复；下界≤0→维持影子」，第 6 节步骤 6 虽提「影子恢复/砍除」，但砍除的触发条件（达样本门未过绩效门即砍除，还是永不砍除）全篇未写。P1-5 对此条只解决了一半。
- **EM 恢复门冲突**：V5 第 3 节要求备选恢复另过「V4 §5.2 增量检验（EM 独有候选三条件）」，其中条件②为独有候选每笔平均 R 的 bootstrap 95% **下界 ≤0**（不能证明正增量才并入标签化）；而第 7 节备选恢复门要求下界 **>0**。同一批独有候选样本不可能同时满足两条。根源是 V4 §5.2 三条件是「合并门」（并入 ES 突破作标签），V5 第 3 节将其原样搬作「恢复独立执行门」，未做映射。Gamma 检验 A/B 同理：V4 的三 outcome（保留独立/标签化/砍除）向备选恢复的映射未写，且 V4 复检 P1-8（检验 A「样本过 5.3 门」指代不明、与 Gamma 样本门循环引用）未修（P1-4）。
- 数值标注：第 7 节明示「数值为新提议，列入第 10 节待用户确认；确认后才称预注册，确认前步骤 5 采集不得开始」，§10.3 重复此口径，未误标。影子折扣适用范围（FR、CrossMarket、备选 3 条一切影子裁决）已写明，消除 V4 复检的未明点。残余小项：「续采一期」时长未定、CrossMarket「位置分/跟随度单调性成立」无量化标准（P2-5）。

### 第 6 项 偏离重审与差异表

**结论：第 8 节四条偏离重审属实（尤其「ES 中断两条同时被拦」与代码一致）；第 9 节差异表与 V4 原文逐条对得上，三处事实修正（Zero Gamma、OptionsGate 语义、Breakaway 评分核清）均经代码实读确认。**

- ES 中断形态：Breakaway 经中央漏斗 OptionsGate Skip、ES 突破经 `EvaluateEsCrossMarketPaths` DataBlocked＋门禁双层拦截，快照 Unavailable/过期时两条同时被拦，覆盖为零。V5 表述精确到「ES 价格快照中断」——期权报价单独中断只降级 PriceReady，两条仍可过，不误报。`EnableEsOptionsEntryGate=false` 同时关闭 ES 四条候选生成（`EsCrossMarketPaths.cs` 第 57 行），与保留 ES 突破不兼容，V5 §2.4 判断正确。
- 差异表逐条核对无误：名单 3→2、ES 突破定性修正、Wall/EM/Gamma 转备选、FR/CrossMarket/剥头皮处置、采集期 60 日、乘数 ×60、步骤新增第 4 步、勘误纳入、绩效门补定、两条偏离处置——均与 V4 原文及第 1–5 项核查一致。剥头皮「Replay 下标签采集不可行」经代码确认（第 1 项）。
- 未沿用两处（记 P2-7）：V4 第 4 节 ES 中断降级量化口径（中断频率、FVG 中断日触发率、期望单量）与 V4 §5.5 恢复挤掉选择规则（被挤者＝下界最低者），V5 均未交代去向；§10.4 只问挤掉还是扩集，若选挤掉则挤谁无规则。

### 第 7 项 待裁决项完整性

**结论：V5 第 10 节对 V4 第 8 节①四项的去向基本交代清楚（已裁决/改写/作废逐项可辨），真本机余项沿用完整。两处不完整：§10.1 读法提问漏了 Breakaway（P1-1），§10.6 的 NQ 下单「已裁决」在所给材料中不可核（P2-8）。**

- V4 ①四项去向：①NQ 下单——V5 卷首与 §10.6 称已裁决可下单、NQ 只作对照（出处不可核，见下）。②阈值确认——已确认数值列卷首，新数值（乘数 ×60、第 7 节绩效门）列 §10.2/§10.3 待确认。③120 日延长——已否决，改 60 个实盘交易日，未达门报未裁决（卷首、§5、§9 一致）。④偏离接受——第 8 节逐条重审，EM/Gamma 继续下单作废，ES 中断新形态列 §10.5 知悉项。均有交代。
- **§10.1 提问不完整**：V5 只问 ES 突破的读法（读 ES 期权字段 vs 含 ES 价格输入）。但 Breakaway 同样依赖 ES 价格（快照存在性＋方向否决，见第 1 项），FR 亦依赖快照存在性。若用户按严格读法（ES 价格输入亦算依赖）裁决，则保留集两条均不合格、备选替换方案 Breakaway＋FR 亦不合格；且现行代码下能完全脱离 ES 快照的只有 CrossMarket（fail-open）与剥头皮（Replay 禁用、不可全自动），「最终 2 条」在严格读法下无解，须先做 structureOnly 与快照存在性解耦的代码改动。V5 §10.5 提及解耦仅作中断情形的另行立项，未指出其为严格读法下的前置条件。用户须在知悉此全景后裁决 §10.1，V5 现提问不足以支撑该裁决。
- **§10.6 出处**：V4 第 8 节①1 将 NQ 下单列为待裁决 A/B 两案（处置表默认影子对照），V5 改称「用户已裁决可下单（沿用）」。检查材料（任务背景、V4、V4 复检）中无此裁决记录，检查员无法核实，提请父级向用户确认该裁决是否已作出；若未作出，§10.6 应恢复为待裁决项。
- 真本机余项（活动配置、Rithmic 续期、时段封控、DataDictionary/README、回踩量化、preview.24 头部 20% 与代码 NQ 10% 不一致）沿用完整，OptionsGate 语义已核清并自清单删除，正确。

---

## 2. 问题清单（按严重程度排序，每条注明出处）

### P0（不可执行或逻辑矛盾，会误导落地）

无。名单、分类、阈值与步骤框架均可执行；下列 P1 均为规格冻结前可修正的文本/定义问题，不改变名单与已确认数值。

### P1（证据强度/口径/规格问题，影响裁决可信度或字段正确性）

1. **Breakaway 的 ES 方向否决漏述，§10.1 读法提问不完整**：V5 第 1 节称 Breakaway「门禁只要求 ES 价格快照」，漏 `OptionsProxyEntryGate.cs` 第 103–108 行的方向否决（ES 5 分钟方向与下单方向相反且达阈值即拒）。连带 §10.1 只问 ES 突破读法；严格读法下保留 2 条与备选替换方案（Breakaway＋FR）均不合格且现行代码无解（须先解耦），V5 未明示。出自：V5 §1、§2.4、§10.1、§10.5；依赖报告 §1a。
2. **「距 Zero Gamma 距离」字段不可计算，与第 9 节修正自相矛盾**：V5 第 9 节已修正 ZeroGamma 恒 null、无门禁读取，但第 6 节勘误④与第 8 节 Wall 行仍要求记录「价格距 Zero Gamma 距离」并分箱。恒 null 无距离可算，Codex 无从落字段。出自：V5 §6、§8、§9；代码 `EsOptionsProxyContext.cs`（zeroGamma 恒 null）。
3. **步骤 4 三路径同版违反真单变量，且 collect-only 切点未写死（ES 层早退陷阱）**：一版同时停 Wall/EM/Gamma 并引入新机制，无法单变量归因；「只停订单提交」若以移除 ReplayExecutionPath 配置实现，`SubmitEsCrossMarketCandidate` 首行早退（`EsCrossMarketPaths.cs` 第 167 行）将杀死备选候选/研究跟踪/门禁包采集。正确切点（中央漏斗 PathDisabled 层之后断提交、不占物理锁）未写。出自：V5 §3、§6 步骤 4；代码 `EsCrossMarketPaths.cs` 第 167 行、`OpeningPullbackFailureStrategy.cs` 第 3383/3591 行。
4. **EM 备选恢复门逻辑冲突，Gamma 检验映射未写**：第 3 节要求 EM 恢复过 V4 §5.2 三条件（含下界 ≤0），第 7 节要求下界 >0，不可同满足；Gamma 检验 A/B 三 outcome 向「恢复执行/只作标签/砍除」的映射未写，V4 复检 P1-8 的指代不明与循环引用未修。出自：V5 §3、§7；V4 §5.2、§5.3。
5. **CrossMarket 影子砍除标准缺失**：第 7 节只有恢复（下界>0）与维持影子（下界≤0），V4 处置表的「未过绩效门正式砍除」在 V5 无对应触发条件，步骤 6 的「砍除」无据可依。P1-5 对此条只解决一半。出自：V5 §6 步骤 6、§7；V4 §6 处置表。

### P2（表述与完整性问题）

1. **单量下限以观察指标作选型理由**：≥2 笔/日为观察指标非硬门，§2.3 理由 3 将其作 FR 落选理由、§10.1 又称改 FR 时「改为观察不裁决」，口径偏重。出自：V5 §2.3、§4、§10.1；V4 §5.5。
2. **FR 速率先验乐观方向未注**：0.09 为品种未拆且 V4 明示偏乐观，0.09×60≈5.4 为 MNQ 期望的乐观上限，V5 未注（结论方向不变）。出自：V5 §2.3、§4；V4 §5.3。
3. **第 4 节逐路径行漏「且候选过公式门」限定语**：与第 3 节恢复门表述不一致。出自：V5 §3、§4；V4 §5.3。
4. **候选门计数窗未重述**：首月定门后，候选计数是否含首月未写。出自：V5 §5；V4 §5.3。
5. **绩效门细节未定**：「续采一期」时长未定；CrossMarket「位置分/跟随度单调性成立」无量化标准。出自：V5 §7。
6. **总时长估算缺失，步骤 8 替代方式未写**：V4 §7 的时长会计未沿用；Replay 确认对备选无效后，备选恢复时的前向确认以何替代未写。出自：V5 §6 步骤 8；V4 §7。
7. **两处 V4 规则未交代去向**：第 4 节中断量化口径、§5.5 挤掉选择规则（下界最低者）均未沿用或声明作废。出自：V5 §8、§10.4；V4 §4、§5.5。
8. **NQ 下单「已裁决」出处不可核**：V4 列为待裁决，V5 称已裁决可下单，检查材料中无记录，须父级确认。出自：V5 卷首、§10.6；V4 §8①1。
9. **继承项未处理**：剥头皮标签采集的开关状态（`EnableMnqIcebergAbsorptionScalp` 关则无标签）未写明；入场价回退前视（V4 复检 P2-4）随 §5.1 继承未处理。出自：V5 §5、§6 步骤 1；V4 §5.1。

---

## 3. 修改建议（只建议，不改 V5 原文档）

1. **扩写 §10.1 提问并补第 1 节漏述**（对应 P1-1）：第 1 节 Breakaway 行补 ES 方向否决一句；§10.1 改为对保留集整体的读法确认，并明示严格读法下现行代码无 2 条可选、须先立项解耦 structureOnly 与快照存在性，请用户在知悉后裁决。
2. **修正 ZeroGamma 字段**（对应 P1-2）：勘误④与第 8 节删除「距 Zero Gamma 距离」分箱，或改记为「ZeroGamma 恒缺失（null），不分箱」，与第 9 节修正对齐。
3. **写死步骤 4 切点并拆单变量**（对应 P1-3）：规格写明 collect-only 标志在中央漏斗层断提交（信号/研究跟踪/门禁包照常、物理锁不占、attempts 语义），禁止以移除 ReplayExecutionPath 配置实现；三条路径分三版或至少分开观察窗。
4. **重写 EM/Gamma 备选恢复门映射**（对应 P1-4）：EM 恢复独立执行只取三条件中可迁移部分（独有候选样本门＋下界>0），合并门（下界≤0＋容差）仅用于「并入标签化」分支并写明二选一；Gamma 写明 A/B outcome 到恢复/标签/砍除的映射，并按 V4 复检建议修检验 A 指代。
5. **补 CrossMarket 砍除标准**（对应 P1-5）：如达样本门且下界≤0 → 砍除（或明示永不自动砍除、由用户在裁决时定），与 FR/备选口径统一表述。
6. **P2 逐项收紧**：单量下限理由降格为观察提示；FR 先验注乐观方向；第 4 节补公式门限定语与计数窗；「续采一期」定时长、单调性给定量标准（如分箱单调＋区间不含 0）；补总时长估算与备选前向确认替代（实盘前向）；中断量化与挤掉选择规则声明沿用或作废；NQ 裁决出处确认后补记；剥头皮标签开关状态写明。

---

## 4. 明确回答：V5 在用户裁决第 10 节事项后能否交 Codex（含步骤 0 能否先行）

**能。用户裁决第 10 节事项后，V5 可交 Codex 按第 6 节步骤排期；步骤 0 可在裁决前先行。**

理由与条件：

- 与 V4 复检结论同理，V5 的地基（ES 分类、名单逻辑、阈值框架）经实读成立，无 P0；P1 五条均为规格冻结时可修正的定义/文本问题，不改变名单（在「不读期权字段」读法下）与已确认数值。
- **裁决前须先修正 §10.1 提问范围**（P1-1）：现提问只覆盖 ES 突破，用户若按严格读法裁决将无名单可用。建议 V5 作者先按修改建议 1 扩写提问（含 Breakaway 否决事实与严格读法无解的明示），再请用户裁决；此为文本修正，不必等裁决。
- **步骤 0 先行条件**：步骤 0 只加记录字段，不依赖 §10 的名单与绩效门裁决，可先行；但字段清单冻结前须先修正「距 Zero Gamma 距离」一项（P1-2），否则 Codex 将为恒 null 字段返工。勘误其余三项照 V5 第 6 节执行。
- **步骤 1（剥头皮停单）**不依赖名单裁决，可在步骤 0 后先行；**步骤 2 起**（FR 降影子、CrossMarket 转影子、备选转停）依赖 §10.1 名单裁决（若改 FR 为保留，步骤 2 不成立），须等裁决。步骤 4 另须先写死 collect-only 切点规格（P1-3）再开工。
- **步骤 5 采集开始前**须完成 §10.2（乘数）与 §10.3（绩效门数值）确认，并补 EM/Gamma 恢复门映射与 CrossMarket 砍除标准（P1-4、P1-5）；V5 本身已写明确认前采集不开始，与此一致。
- §10.6 的 NQ 下单裁决出处请父级先向用户确认（P2-8）；若未裁决，恢复为待裁决项，不阻塞步骤 0–1。

---

*本报告只做检查与建议，不改 PATH-REDUCTION-V5 原文档，不写策略代码，不改 ~/workspace/nq-orderflow/ 任何文件，不提交 GitHub，不联系 Codex。*
