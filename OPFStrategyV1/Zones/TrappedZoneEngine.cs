#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace OPFStrategyV1.Zones;

// 显著区 V2 聚合 + 记录层纯逻辑引擎（2026-12-14 Qian 拍板，规格草案
// SIGNIFICANT-ZONE-V2-SPEC-DRAFT-2026-12-14.md）。
//
// 候选来源（2.33 起替代 2.30–2.32 的 session 累计密度找区）：单根 M5 bar
// 收盘时同时满足 (a) 单侧量大：ask 或 bid 量 ≥ 品种倍数 × 同 session 前 12 根
// M5 该侧量中位数；(b) delta 大：|delta|/总量 ≥ 品种比率门槛且
// |delta| ≥ 品种倍数 × 前 12 根 |delta| 中位数；(c) 总量 ≥ 0.7×前 12 根总量
// 中位数（相对地板，2.36 起替代绝对量下限，适配亚欧美盘与换月量级差）且
// ≥ 品种小绝对噪声地板。
// 四象限互斥：A 纯买方主导 / D 激战偏买 / B 纯卖方主导 / C 激战偏卖。
// 区带以该 bar POC 为中心，带宽 clamp(0.15×M5 ATR14, 品种下限, 品种上限)。
// 生命周期沿用旧引擎：离开确认成立（方向由离开侧定，delta 符号定被套/成本性质）、
// 回区反应 12 根 M5、有效期形成 session + 下一 session、最多 3 次回测、
// 活跃候选上限 12、对照带 ×3。
//
// 代理变量声明：带内净主动成交方向只是库存方向的代理变量，不是库存实测；
// 做市、对冲、平仓单都会产生主动成交。本文件只记录该代理量及其派生统计。
// 2.34 增补（Qian 批准）：MES 纳入参数表（MGC 不含）；吸收标签（盘中 pace
// 预提示 + 收盘确认，只有收盘确认进日志统计）；衰竭标签（仅收盘确认）。
// 2.36 校准（Qian 确认 A–D，依据 2.35 首日 bar_stats 实证）：量能地板改相对值
// + 小噪声地板；GC/ES delta 比率门槛下调、NQ 倍数/比率收紧；吸收标签加位置门
// （贴近 session 顶底或已确立区带才标，bar_stats 仍记原始方向 + 位置门结果）。
// 2.38（Qian 确认 A–C）：吸收改努力-结果背离定义（旧位移/波幅条件与强 delta
// 几乎不共存，实证原始吸收≈0）；区聚合绘制（集成层，聚类逻辑在本文件静态类）；
// 已关闭区同价位登记冷却 24 根 M5，压同簇连环登记。
// 2.42（Qian 确认 LVP 蒸馏提案 1/2/4/5/6/7，提案 3 离线重判不动门槛）：
// 前高前低结构位层 + 共振、吸收启动确认、衰竭序列、4H/1H 背景字段（只记录）、
// 动能突破/被套延续标签、区强度分三档。bar_stats schema v7 尾部追加七列。
// 只记录、不干预交易。区判定与标签确认锁定 M5 bar 收盘，吸收预提示为唯一盘中量。
// 本文件不引用任何 ATAS 类型，可独立编译测试。
// 2.77 准确性第二批（record-only，bar_stats schema v9 尾部追加）：
// ②吸收后 1–3 根过程（进攻量变化 + 反向 delta 连续值，记在后续 bar 行）；
// ④②关键位三件套分层（session 成交量分布 POC / 价值区边缘 / 低量缺口，
//   口径为暂定值待 Qian 定，见 Profile* 常数注释）；
// ⑤假突破三特征计数（delta 反转 + 反向大气泡 + 攻守易手）。
// 三组字段只落日志供离线分层，不进任何信号/阈值/显示判定。

/// <summary>区作用方向。Candidate 阶段未定型为 Pending，成立时按离开侧定型。</summary>
public enum TzKind
{
    Pending,
    Resistance,
    Support,
}

/// <summary>生命周期状态。</summary>
public enum TzState
{
    Candidate,
    Established,
    Retesting,
    Expired,
    Invalidated,
    Exhausted,
}

/// <summary>区来源：实时生成或启动回扫历史重演生成。</summary>
public enum TzOrigin
{
    Live,
    Backfill,
}

/// <summary>逐笔主动方向分类：Ask=主动买入量，Bid=主动卖出量，Unknown=方向未知。</summary>
public enum TzTradeDirection
{
    Ask,
    Bid,
    Unknown,
}

/// <summary>
/// 分品种参数（2026-12-14 Qian 确认先验值；2.36 按 2.35 首日 bar_stats 实证校准）。
/// MES 2.34 纳入（散户量占比高于 ES，门槛略严于 ES）；MGC 不含，根代码不在
/// 表内时集成层禁用记录并写一行 info 日志。
/// NoiseVolumeFloor 为小绝对噪声地板（2.36 起）：候选总量另须 ≥0.7×前 12 根
/// 总量中位数（相对地板，引擎常数），绝对地板只防极薄 bar 噪声，不再承担
/// 时段量级过滤（旧 ES1500/NQ400 等地板把亚欧盘整段封死，2.35 实证 ES/NQ 零区）。
/// 2.36 门槛调整：GC delta 比率分布压缩（p90≈0.247）30%→20%；ES 25%→20%；
/// NQ 比率分布宽（p50≈0.172）倍数 1.5→1.8、比率 30%→35%；MNQ/MES 不变。
/// AbsorptionVolumeMultiple / AbsorptionDeltaRatioThreshold 为吸收专用门槛
/// （2.38 与显著区门槛解耦：吸收是努力-结果背离事件，倍数/比率要求低于区候选；
/// ES 1.4/20%、NQ 1.5/30%、GC 1.5/18% 为 Qian 确认值，MNQ 1.6/32%、MES 1.4/20%
/// 为按品种噪声插值先验，待 bar_stats 校准）。
/// ExhaustionVolumeMultipleCap / ExhaustionDeltaRatioCap 为衰竭标签上限：
/// 总量倍数与 |delta| 比率双双萎缩才算衰竭，ES 双边对敲比率天然低故上限最严，
/// MNQ 散户单边比率天然高故上限最宽。
/// 2.39 校准（Qian 确认，基于 2.38 首日 bar_stats）：NQ 区比率 35%→30%、
/// 噪声地板 60→30（候选 7→约 13/session）；MNQ 区倍数 1.7→1.5、噪声地板
/// 300→150（候选 4→约 13）；ES 区比率 20%→22%（候选 18→约 12，少而精）；
/// GC 区倍数 1.6→1.7、比率 20%→22%（候选约 14）；MES 不变。吸收门槛不变。
/// 衰竭全品种放宽一档（总量倍数上限 +0.10、|delta| 比率上限 +2pp）：
/// 2.38 实证 ES/GC 衰竭零触发，先让它能触发再谈准确率。
/// </summary>
public sealed record TzInstrumentParams(
    string Root,
    decimal VolumeMultiple,
    decimal DeltaRatioThreshold,
    decimal DeltaMultiple,
    decimal NoiseVolumeFloor,
    decimal BandWidthMin,
    decimal BandWidthMax,
    decimal BinSize,
    decimal TickSize,
    decimal ExhaustionVolumeMultipleCap,
    decimal ExhaustionDeltaRatioCap,
    decimal AbsorptionVolumeMultiple,
    decimal AbsorptionDeltaRatioThreshold)
{
    private static readonly Dictionary<string, TzInstrumentParams> Table = new()
    {
        ["ES"] = new("ES", 1.4m, 0.22m, 1.4m, 120m, 1.0m, 2.5m, 0.25m, 0.25m, 0.85m, 0.10m, 1.5m, 0.20m),
        ["MES"] = new("MES", 1.5m, 0.30m, 1.5m, 600m, 1.0m, 2.5m, 0.25m, 0.25m, 0.80m, 0.12m, 1.5m, 0.20m),
        ["NQ"] = new("NQ", 1.8m, 0.30m, 1.5m, 30m, 3m, 6m, 1.00m, 0.25m, 0.80m, 0.12m, 1.5m, 0.30m),
        ["MNQ"] = new("MNQ", 1.5m, 0.35m, 1.7m, 150m, 3m, 6m, 1.00m, 0.25m, 0.75m, 0.14m, 1.5m, 0.32m),
        ["GC"] = new("GC", 1.7m, 0.22m, 1.6m, 150m, 0.8m, 2.0m, 0.20m, 0.10m, 0.80m, 0.12m, 1.5m, 0.18m),
    };

    private const string MonthCodes = "FGHJKMNQUVXZ";

    /// <summary>
    /// 由合约代码解析品种根并查参数表：NQH7→NQ、MNQH7→MNQ、GCZ6→GC；
    /// 纯根代码（NQ）直接匹配。未知根返回 null（集成层禁用记录）。
    /// </summary>
    public static TzInstrumentParams? ForSymbol(string? symbol, out string root)
    {
        root = ParseRoot(symbol);
        return root.Length > 0 && Table.TryGetValue(root, out TzInstrumentParams? p) ? p : null;
    }

    public static string ParseRoot(string? symbol)
    {
        if (string.IsNullOrWhiteSpace(symbol))
            return string.Empty;
        string s = symbol.Trim().ToUpperInvariant();
        int i = 0;
        while (i < s.Length && !char.IsLetter(s[i]))
            i++;
        int j = i;
        while (j < s.Length && char.IsLetter(s[j]))
            j++;
        string letters = s[i..j];
        // 字母段后跟数字且末字母为月份码 → 末字母是合约月份，剥掉。
        if (letters.Length >= 2 && j < s.Length && char.IsDigit(s[j]) &&
            MonthCodes.Contains(letters[^1]))
            letters = letters[..^1];
        return letters;
    }
}

/// <summary>
/// 一根 M5 bar 收盘输入。SessionDate 为所属交易日（集成层按 Globex 日切换口径给出，
/// GC 同口径）；Atr14 为 M5 ATR14（集成层计算）；Time 约定为 UTC（图表时区 UTC）。
/// </summary>
public sealed record TzBarInput(
    int Bar,
    DateTime Time,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    decimal Atr14,
    DateTime SessionDate);

/// <summary>
/// 每根 M5 bar 的统计行（bar_stats 日志口径）：双侧量、delta、POC 及相对
/// 同 session 前 12 / 48 根基准中位数的倍数。倍数在基准不足或中位数为 0 时记 0。
/// 候选判定只用 12 根基准；48 根倍数仅供离线校准对比。
/// </summary>
public sealed record TzBarStats(
    int Bar,
    DateTime Time,
    DateTime SessionDate,
    string Phase,
    decimal Open,
    decimal High,
    decimal Low,
    decimal Close,
    decimal AskVolume,
    decimal BidVolume,
    decimal UnknownVolume,
    decimal TotalVolume,
    decimal Delta,
    decimal DeltaRatio,
    decimal PocPrice,
    int Baseline12Bars,
    decimal AskMultiple12,
    decimal BidMultiple12,
    decimal TotalMultiple12,
    decimal DeltaMultiple12,
    int Baseline48Bars,
    decimal AskMultiple48,
    decimal BidMultiple48,
    decimal TotalMultiple48,
    decimal DeltaMultiple48,
    decimal Atr14,
    // 2.34 标签（收盘确认）：吸收方向 Buy=delta>0 强侧主动买 / Sell=delta<0 强侧
    // 主动卖 / 空串=无；衰竭方向 Top/Bottom/Both/空串。盘中预提示只记是否触发过
    // 与 pace 倍数峰值（≥50% 进度后评估），供误报率离线评估，不作事件。
    // 2.36 吸收位置门：AbsorptionDirection 仍记原始量价判定（全量入日志防选择
    // 偏差），AbsorptionLocationOk 表示是否贴近 session 顶底（Buy 贴高/Sell 贴低，
    // ≤1.5×ATR）或落在已确立区带内——只有过位置门才画标签。
    // AbsorptionExtremeDistanceAtr 为相关极值距离（ATR 倍数），无吸收记 -1。
    string AbsorptionDirection,
    string ExhaustionDirection,
    bool IntrabarPreAlertFired,
    decimal IntrabarPeakPaceMultiple,
    bool AbsorptionLocationOk,
    decimal AbsorptionExtremeDistanceAtr,
    // 2.40 高潮（Qian 确认 1）：双边巨量对轰、delta 近平衡的反转极值 bar，
    // Top/Bottom/空串；已过位置门才记（与吸收标签同口径，原始量价条件可由
    // TotalMultiple12/DeltaRatio 离线重判）。ClimaxExtremeDistanceAtr 为相关
    // 极值距离（ATR 倍数），无高潮记 -1。bar_stats schema v6 尾部追加两列。
    string ClimaxDirection,
    decimal ClimaxExtremeDistanceAtr,
    // 2.42 schema v7 尾部追加（Qian 确认 LVP 提案 1/2/4/5/6/7）：
    // AbsorptionLaunched 记在「启动 bar」行（append-only 日志不回改吸收行）：
    // 吸收后 1–3 根内反向 delta 比率 ≥25% 且反向侧倍数 ≥1.3 的那根 bar 记 1，
    // AbsorptionLaunchOfBar 为被启动的吸收 bar 索引（无启动 -1）。离线统计按
    // AbsorptionLaunchOfBar 回连吸收行分启动/未启动两组。
    // ExhaustionSeqDirection 衰竭序列 Top/Bottom/空串（与单根衰竭分开记）。
    // H4Direction/H1Rhythm 背景层只记录不拦截（M5 聚合近似，见 BackgroundOf）。
    // BreakoutDirection/ContinuationDirection 动能突破/被套延续 Up/Down/空串。
    bool AbsorptionLaunched,
    int AbsorptionLaunchOfBar,
    string ExhaustionSeqDirection,
    string H4Direction,
    string H1Rhythm,
    string BreakoutDirection,
    string ContinuationDirection,
    // 2.59 schema v8 (Qian confirmed batch1 proposals 1+7+3, record-only):
    // launch strength = reverse-side multiple on launch bar, grade
    // Weak<1.8/Medium<2.6/Strong>=2.6; RegimeState Trend/Range/Transition
    // from 24-bar displacement in ATR; FalseBreakout Up/Down + type
    // SweepReturn/Distribution when price closes back through breakout
    // bar within 3 bars with opposite delta.
    decimal AbsorptionLaunchStrength,
    string AbsorptionLaunchGrade,
    string RegimeState,
    string FalseBreakoutDirection,
    string FalseBreakoutType,
    // 2.77 schema v9 尾部追加（准确性第二批，record-only，不改信号/阈值/显示）：
    // ②吸收过程：记在过位置门吸收后同 session 第 1–3 根 bar 行（多根吸收重叠
    // 取最近一根，AbsorptionProcessOfBar 回连吸收行）。进攻侧 = 吸收强侧
    // （Buy 吸收看 Ask 进攻量 / Sell 吸收看 Bid 进攻量）；
    // AttackVolumeRatioToAbsorption = 本根进攻量 / 吸收根进攻量，
    // AttackVolumeRatioPrev = 本根进攻量 / 前一根进攻量（lag1 前根即吸收根）。
    // 反向 delta 取朝反转方向为正（Buy 吸收记 -Delta / Sell 吸收记 +Delta）：
    // ReverseDelta 本根值、ReverseDeltaRatio 本根反向 delta / 本根总量（带符号）、
    // ReverseDeltaStreak 截至本根连续反向 delta 根数（本根不反向记 0）、
    // ReverseDeltaCumRatio lag1..本根累计反向 delta / 累计总量。
    // 无过程（非吸收后 1–3 根）OfBar=-1、Lag=0、Direction=空串、数值 0。
    int AbsorptionProcessOfBar,
    int AbsorptionProcessLag,
    string AbsorptionProcessDirection,
    decimal AbsorptionAttackVolumeRatioToAbsorption,
    decimal AbsorptionAttackVolumeRatioPrev,
    decimal AbsorptionAttackMultiple12,
    decimal AbsorptionReverseDelta,
    decimal AbsorptionReverseDeltaRatio,
    int AbsorptionReverseDeltaStreak,
    decimal AbsorptionReverseDeltaCumRatio,
    decimal AbsorptionReverseSideMultiple12,
    // ④②关键位三件套分层：同 session 此前已收盘 bar 的成交量分布
    // （不含本根，bar 开始时已知、无前视；bin = 品种 BinSize，量含 Unknown）。
    // ProfilePocPrice 分布 POC（最大量 bin 中心）；价值区为暂定口径
    // （待 Qian 定）：自 POC bin 向相邻量大侧逐 bin 扩张至累计 ≥70% 分布量，
    // VAH/VAL 取纳入 bin 外缘。PocLayer NearPoc（|距|≤0.25ATR 暂定）/
    // AbovePoc/BelowPoc；ValueAreaLayer Above/Inside/BelowValueArea。
    // 距离均为带符号 (Close-价位)/ATR。低量缺口 = 分布范围内量 ≤20% POC bin
    // 量（暂定）的 bin（含零量 bin），取距 Close 最近者；
    // LowVolumeGapLayer NearLowVolumeGap（≤0.25ATR）/Above/Below/None
    // （有分布但无低量 bin）。无同 session 先前分布时 ProfileBars=0、
    // 价位/距离 0、分层 Unknown。以上暂定参数只影响记录分层，待 Qian 定后校准。
    int ProfileBars,
    decimal ProfilePocPrice,
    decimal ProfileValueAreaHigh,
    decimal ProfileValueAreaLow,
    decimal ProfilePocDistanceAtr,
    string ProfilePocLayer,
    string ProfileValueAreaLayer,
    decimal ProfileVahDistanceAtr,
    decimal ProfileValDistanceAtr,
    decimal LowVolumeGapPrice,
    decimal LowVolumeGapDistanceAtr,
    decimal LowVolumeGapVolumeShare,
    decimal LowVolumeGapPocRatio,
    string LowVolumeGapLayer,
    // ⑤假突破三特征：同 session 突破后 1–3 根内每根评估（多根突破取最近一根，
    // FeatureOfBar 回连突破行；与既有 FalseBreakoutDirection/Type 判定互不影响）。
    // DeltaReversal = delta 逆突破方向；ReverseBubble = 反向侧倍数 ≥1.5
    // （暂定，原始倍数同记 ReverseSideMultiple12 供离线重设门槛）；
    // ControlFlip 攻守易手代理 = 收盘收回突破根反向极值内侧
    // （Up 突破 Close<突破根 Low / Down 突破 Close>突破根 High）。
    // FeatureCount 0–3；无候选突破 OfBar=-1、Lag=0、Count=0。
    int FalseBreakoutFeatureOfBar,
    int FalseBreakoutFeatureLag,
    bool FalseBreakoutDeltaReversal,
    bool FalseBreakoutReverseBubble,
    decimal FalseBreakoutReverseSideMultiple12,
    bool FalseBreakoutControlFlip,
    int FalseBreakoutFeatureCount,
    // 2.92 schema v10 (Qian确认1-5一版): 关键位/发财线逐根记录 + 多根累积区record-only
    decimal KeyAbovePrice = 0m, string KeyAboveSource = "", int KeyAboveStars = 0,
    decimal KeyBelowPrice = 0m, string KeyBelowSource = "", int KeyBelowStars = 0,
    decimal FortunePrice = 0m, string FortuneSource = "", int FortuneStars = 0,
    bool FortuneResonant = false, int ResonanceCount = 0,
    int AccumWindowBars = 0, decimal AccumTotMultiple = 0m,
    decimal AccumBandLow = 0m, decimal AccumBandHigh = 0m, string AccumDirection = "");

/// <summary>
/// 吸收盘中预提示的当前评估结果（实时逐笔路径）。Active 为当前是否满足预提示条件
/// （条件破裂即消失，防 repaint 污染判断）；PaceMultiple 为强侧量按已走进度折算的
/// 全 bar 投影倍数；Bucket 为所属 M5 桶起始时刻。
/// </summary>
public sealed record TzIntrabarAbsorption(
    bool Active,
    string Direction,
    decimal PaceMultiple,
    DateTime Bucket);

/// <summary>
/// 一个显著区（真实区或随机对照带，靠 TzIsControl 区分）。字段 Tz 前缀隔离；
/// 形成 bar 分量在登记时冻结，成立后不再更新（状态/回测/关闭字段除外）。
/// </summary>
public sealed class TrappedZone
{
    /// <summary>SZ-{seq}，seq 为 session 内递增序号（真实区与对照带共用同一序号流）。</summary>
    public string TzZoneId { get; internal set; } = string.Empty;

    /// <summary>形成所属交易日。</summary>
    public DateTime TzSessionDate { get; internal set; }

    public string TzSymbol { get; internal set; } = string.Empty;

    public TzKind TzKind { get; internal set; } = TzKind.Pending;

    /// <summary>带下沿（点，按 tick 对齐）。</summary>
    public decimal TzBandLow { get; internal set; }

    /// <summary>带上沿（点）= TzBandLow + TzBandWidthPoints。</summary>
    public decimal TzBandHigh { get; internal set; }

    /// <summary>带宽（点）= clamp(0.15×ATR14, 品种下限, 品种上限) 按 tick 取整。</summary>
    public decimal TzBandWidthPoints { get; internal set; }

    /// <summary>四象限：A 纯买方主导 / D 激战偏买 / B 纯卖方主导 / C 激战偏卖；对照带为 Control。</summary>
    public string TzQuadrant { get; internal set; } = string.Empty;

    /// <summary>形成 bar 时间（量大 bar 本身）。对照带取其生成（真实区成立）时点。</summary>
    public DateTime TzFormationTime { get; internal set; }

    public int TzFormationBar { get; internal set; }

    /// <summary>形成 bar 所属时段（亚盘/欧盘/美盘前/美盘，UTC 粗分）。</summary>
    public string TzSessionPhase { get; internal set; } = string.Empty;

    /// <summary>候选登记时点（= 形成 bar 收盘判定点，与 TzFormationTime 同值，保留旧字段名兼容绘图/日志习惯）。</summary>
    public DateTime TzCandidateTime { get; internal set; }

    public int TzCandidateBar { get; internal set; }

    /// <summary>成立时点，未成立为空。对照带生成即成立。</summary>
    public DateTime? TzEstablishedTime { get; internal set; }

    public int? TzEstablishedBar { get; internal set; }

    /// <summary>成立性质：Trapped（价格逆 delta 方向离开，主动方被套）/ Cost（价格顺 delta 方向离开，成本区）。</summary>
    public string TzEstablishType { get; internal set; } = string.Empty;

    /// <summary>形成 bar POC 价（最大量 bin 中心）。对照带为所选历史 bar 的 POC。</summary>
    public decimal TzPocPrice { get; internal set; }

    /// <summary>形成 bar 总成交量（登记时冻结）。</summary>
    public decimal TzBandVolume { get; internal set; }

    public decimal TzBandAskVolume { get; internal set; }

    public decimal TzBandBidVolume { get; internal set; }

    public decimal TzBandUnknownVolume { get; internal set; }

    /// <summary>形成 bar Ask − Bid。</summary>
    public decimal TzNetDelta { get; internal set; }

    /// <summary>形成 bar |delta| / 总量。</summary>
    public decimal TzDeltaRatio { get; internal set; }

    /// <summary>强侧（delta 方向侧）量倍数（相对前 12 根同侧中位数）。</summary>
    public decimal TzVolumeMultiple { get; internal set; }

    /// <summary>弱侧量倍数（C/D 象限弱侧亦放量，记录其倍数供校准）。</summary>
    public decimal TzWeakSideMultiple { get; internal set; }

    /// <summary>总量倍数（相对前 12 根总量中位数，培训口径对照）。</summary>
    public decimal TzTotalVolumeMultiple { get; internal set; }

    /// <summary>|delta| 倍数（相对前 12 根 |delta| 中位数）。</summary>
    public decimal TzDeltaMultiple { get; internal set; }

    /// <summary>判定实际使用的基准 bar 数（同 session 前 12 根，不足时为可用数，≥6 才登记）。</summary>
    public int TzBaselineBars { get; internal set; }

    /// <summary>UnknownVolume / BandVolume，评估方向分类质量用。</summary>
    public decimal TzUnknownShare { get; internal set; }

    /// <summary>成立时收盘价自带近沿离开距离（点）。</summary>
    public decimal TzDeparturePoints { get; internal set; }

    public decimal TzDepartureBandWidths { get; internal set; }

    public decimal TzDepartureAtrMultiple { get; internal set; }

    /// <summary>形成 bar 的 M5 ATR14 原值。</summary>
    public decimal TzAtr14M5 { get; internal set; }

    public TzState TzState { get; internal set; } = TzState.Candidate;

    /// <summary>回测次数：收盘入带记 1 次，须先有 ≥1 根收盘在带外才记下一次。</summary>
    public int TzRetestCount { get; internal set; }

    public DateTime? TzClosedTime { get; internal set; }

    /// <summary>
    /// 注销原因代码：CandidateStale（候选 96 根 M5 未成立）/ SessionEnded（候选
    /// session 结束未成立）/ CrossedFarEdge（收盘穿越远沿）/ ValidityEnded（有效期
    /// 届满：形成 session + 下一 session）/ RetestLimitReached（回测 ≥3 次）。
    /// </summary>
    public string TzCloseReason { get; internal set; } = string.Empty;

    /// <summary>随机对照带标记；对照带 TzKind 与真实区同构，靠本字段区分。</summary>
    public bool TzIsControl { get; internal set; }

    /// <summary>对照带关联的真实区 TzZoneId；真实区为空串。</summary>
    public string TzControlOfZoneId { get; internal set; } = string.Empty;

    /// <summary>对照带抽样种子（十六进制串，可复现）；真实区为空串。</summary>
    public string TzControlSeed { get; internal set; } = string.Empty;

    public TzOrigin TzOrigin { get; internal set; } = TzOrigin.Live;

    /// <summary>回填保真度标注（Tick / BarApprox），由集成层传入透传。</summary>
    public string TzBackfillFidelity { get; internal set; } = string.Empty;

    /// <summary>本阶段评分即强侧量倍数原值，不合成总分。</summary>
    public decimal TrappedZoneScore { get; internal set; }

    // ---- 引擎内部运行态（非日志字段） ----

    /// <summary>当前是否处于一次回区 episode 内。</summary>
    internal bool InRetestEpisode;

    internal decimal EpisodeEntryClose;
    internal int EpisodeBarsSinceEntry;
    internal decimal EpisodeBestReactionPoints;
    internal int EpisodeBarsToReaction;

    /// <summary>回测次数已达上限，本次 episode 正常退出后转 Exhausted。</summary>
    internal bool PendingExhaustion;

    /// <summary>候选已存活的 bar 收盘数（形成 bar 本身为 0），超 CandidateMaxAgeBars 注销。</summary>
    internal int CandidateAgeBars;

    /// <summary>关闭 bar 索引（登记冷却用，2.38）；未关闭为 null。</summary>
    internal int? ClosedBarIndex;
}

/// <summary>
/// 区事件流水。TzEventType ∈ CandidateCreated / Established / RetestEnter /
/// RetestExit / Invalidated / Expired / Exhausted。
/// 回区反应统计在 RetestExit（及 episode 内发生的终端事件）上给出：
/// 入区后 12 根 M5 内、收盘口径、自入区收盘价起向区作用反方向的最大移动，
/// 穿区为止；episode 以穿区/注销结束时先发 RetestExit 再发终端事件。
/// </summary>
public sealed record TzZoneEvent(
    TrappedZone Zone,
    string TzEventType,
    DateTime TzEventTime,
    decimal TzEventClose,
    int? TzRetestIndex,
    decimal TzReactionPoints,
    decimal TzReactionBandWidths,
    bool TzCrossedFarEdge,
    int TzBarsToReaction,
    string TzSessionPhase);

/// <summary>2.92 近门槛被拒候选记录(record-only):冷却/近门槛可证伪。</summary>
public sealed record TzZoneReject(
    int Bar, DateTime Time, DateTime SessionDate, decimal BandLow, decimal BandHigh,
    decimal TotalMultiple, decimal StrongMultiple, string Reason,
    int CooldownUntilBar, string RefZoneId);

/// <summary>
/// 显著区 V2 引擎。维护逐 bar 量价累积（形成中 bar）、BarStats 历史环
/// （基准中位数与对照带选位用）与区登记表。阈值按品种参数注入。
/// </summary>
public sealed class TrappedZoneEngine
{
    // ---- 生命周期常数（沿用 2.30–2.32 口径） ----
    private const decimal DepartureBandWidths = 1.5m;   // 离开 ≥ max(1.5 带宽, 0.35 ATR14)
    private const decimal DepartureAtrMultiple = 0.35m;
    private const decimal BandWidthAtrShare = 0.15m;   // 带宽 = clamp(0.15×ATR14, 品种下限, 上限)
    private const int MaxRetests = 3;
    private const int ReactionWindowBars = 12;          // 回区反应窗：入区后 12 根 M5
    private const decimal ControlDistanceTolerance = 0.20m;
    private const decimal ControlOverlapLimit = 0.5m;   // 对照带与已成立区重叠率上限
    private const decimal CandidateOverlapLimit = 0.5m; // 新候选与活跃区重叠 >50% 不登记
    private const int MaxActiveCandidates = 12;         // 同 session 活跃候选上限
    private const int ControlsPerZone = 3;
    private const int BaselineBars = 12;                // 候选基准：同 session 前 12 根 M5（1 小时）
    private const int BaselineMinBars = 6;              // session 初期基准不足 12 根时可用数下限
    private const int Baseline48Bars = 48;              // 校准对照基准（4 小时）
    private const int Baseline48MinBars = 12;
    private const int CandidateMaxAgeBars = 96;         // 候选 96 根 M5（8 小时）未成立注销（2.41 由 48 放宽，Qian 确认 2）
    private const int BarHistoryCap = 1500;             // BarStats 历史环上限（约 5 个 session）
    // ---- 吸收/衰竭标签常数（2.34，Qian 批准；品种差异在参数表） ----
    private const decimal AbsorptionRangeAtrShare = 1.2m;         // 波幅 ≤ 1.2×ATR，排除高潮 bar（2.38）
    private const decimal AbsorptionClosePositionLimit = 0.5m;    // 收盘位置逆 delta：Buy 收下半部 / Sell 收上半部（2.38）
    private const decimal AbsorptionRelativeFloorShare = 0.5m;
    private const decimal AbsorptionTotalMultipleMin = 1.5m; // 2.58    // 总量 ≥ 0.5×前 12 根总量中位数（2.38，替代绝对噪声地板）
    private const int ClosedZoneCooldownBars = 24;                // 已关闭真实区同价位登记冷却（2.38，Qian 确认 C）
    private const decimal ExhaustionRangeAtrShare = 0.8m;         // 波幅 ≤ 0.8×ATR（2.40 由 0.5 放宽，Qian 确认 2：低量衰竭型反转点波幅多在 0.6–1.26 ATR）
    private const decimal ClimaxTotalMultipleMin = 2.0m;         // 高潮：总量倍数 ≥ 2.0（2.40，全品种同值待校准）
    private const decimal ClimaxDeltaRatioCap = 0.15m;          // 高潮：|delta| 比率 ≤ 15%（双边对轰近平衡，与吸收互斥）
    private const decimal ClimaxRangeAtrShare = 2.0m;            // 高潮：波幅 ≤ 2.0×ATR
    private const decimal ExhaustionFloorShare = 0.25m;          // 总量 ≥ 0.25×噪声地板，防死盘噪声（2.36 随地板改小）
    private const decimal IntrabarMinElapsedShare = 0.5m;         // 盘中预提示：bar 进度 ≥50% 才评估
    // ---- 2.36 校准常数（Qian 确认 A/C） ----
    private const decimal RelativeVolumeFloorShare = 0.7m;
    private const decimal ZoneCandidateTotalMultipleMin = 1.9m; // 2.80 Qian确认回调: tot≥1.9(2.79的2.2区太少)
    private const int ZoneCandidateSameBandCooldownBars = 12;    // 2.79 同价带12根冷却        // 候选总量 ≥ 0.7×前 12 根总量中位数
    private const decimal AbsorptionLocationAtrShare = 1.5m;      // 吸收标签位置门：距 session 极值 ≤1.5×ATR
    private const decimal AbsorptionZoneToleranceAtrShare = 0.25m; // 区带相交容差：带外扩 0.25×ATR
    // ---- 2.42 LVP 提案常数（Qian 确认） ----
    private const int SwingConfirmBars = 6;                       // 结构位 swing 左右各 6 根确认
    private const int AbsorptionLaunchWindowBars = 3;             // 吸收后 1–3 根内反向启动
    // 2.79 Launch校准(Qian确认): 反向倍数≥1.3且revRatio>0(净反向delta为正),
    // 离线触发46% win79% vs 旧25%门触发10%; ratio不再设下限。
    private const decimal AbsorptionLaunchSideMultiple = 1.3m;    // 启动反向侧倍数 ≥1.3
    private const decimal ExhaustionSeqDisplacementAtrShare = 0.5m; // 衰竭序列 3 根净位移 ≤0.5×ATR
    private const decimal BreakoutTotalMultipleMin = 1.8m;        // 动能突破总量倍数 ≥1.8（老师爆量下限）
    private const decimal BreakoutBeyondBandAtrShare = 0.2m;      // 突破收盘越区 ≥0.2×ATR
    private const int ContinuationWindowBars = 12;                // 被套延续回踩窗 12 根
    // ---- 2.77 record-only 暂定口径（只影响日志分层，待 Qian 定/样本校准） ----
    private const int AbsorptionProcessWindowBars = 3;            // 吸收后过程记录 1–3 根
    private const int FalseBreakoutFeatureWindowBars = 3;         // 假突破三特征评估窗：突破后 1–3 根
    private const decimal FalseBreakoutReverseBubbleMultipleMin = 1.5m; // 反向大气泡：反向侧倍数暂定门槛
    private const decimal ProfileValueAreaShare = 0.70m;          // 价值区累计量占比暂定 70%（待 Qian 定）
    private const decimal LowVolumeGapPocRatioMax = 0.20m;       // 低量缺口：bin 量 ≤20% POC bin 量（暂定）
    private const decimal KeyLevelNearAtrShare = 0.25m;          // 关键位「贴近」分层距离暂定 0.25×ATR

    private sealed class BarAccum
    {
        public decimal Ask;
        public decimal Bid;
        public decimal Unknown;
        public long TradeCount;
        public decimal FirstPrice; // 桶内首笔价，盘中预提示的开盘价近似（中途启动时为接入后首笔）
        public bool HasFirstPrice;
        public decimal HighPrice; // 桶内最高/最低成交价，盘中预提示位置门用（2.36）
        public decimal LowPrice;
        public readonly Dictionary<decimal, decimal> BinVolumes = new();
    }

    private readonly string _symbol;
    private readonly TzInstrumentParams _params;
    private readonly List<TrappedZone> _zones = new();
    private readonly List<TzBarStats> _barHistory = new();
    private readonly Dictionary<DateTime, BarAccum> _accums = new();
    private readonly List<DateTime> _knownSessions = new();
    private readonly Dictionary<DateTime, int> _seqBySession = new();
    private DateTime? _lastBarSessionDate;
    private DateTime? _lastFinalizedBucket;
    // 吸收盘中预提示运行态（当前形成桶）：是否触发过、pace 倍数峰值；
    // 基准中位数按桶缓存（桶内历史不变，逐笔评估 O(1)）。
    private DateTime? _intrabarBucket;
    private bool _intrabarFired;
    private decimal _intrabarPeakPace;
    // 2.42 运行态：待启动吸收（过位置门者）、已启动吸收 bar 集合（绘图 ▶ 用）、
    // 待延续突破（区已失效但回踩窗未关）。
    private readonly List<(int Bar, string Direction)> _pendingAbsorptions = new();
    private readonly HashSet<int> _launchedAbsorptionBars = new();
    // 2.77 record-only 运行态：吸收过程跟踪（独立于启动待表，启动消费不截断
    // 过程记录）+ 同 session 成交量分布（先前已收盘 bar 累计，关键位分层用）。
    private sealed class AbsorptionProcessTracker
    {
        public int Bar;
        public DateTime SessionDate;
        public string Direction = string.Empty;
        public decimal AttackVolumeAtAbsorption;
        public decimal PrevAttackVolume;
        public int ReverseDeltaStreak;
        public decimal CumReverseDelta;
        public decimal CumTotalVolume;
    }
    private readonly List<AbsorptionProcessTracker> _absorptionProcessTrackers = new();
    private readonly Dictionary<decimal, decimal> _sessionProfileBins = new();
    private DateTime? _sessionProfileDate;
    private int _sessionProfileBars;
    private decimal _sessionProfileTotalVolume;
    private readonly List<(decimal BandLow, decimal BandHigh, string Direction, int BreakoutBar)> _pendingBreakouts = new();
    private DateTime? _intrabarCacheBucket;
    private int _intrabarBaselineBars;
    private decimal _intrabarAskMedian;
    private decimal _intrabarBidMedian;
    private decimal _intrabarTotalMedian;

    public TrappedZoneEngine(string symbol, TzInstrumentParams instrumentParams)
    {
        _symbol = symbol ?? string.Empty;
        _params = instrumentParams ?? throw new ArgumentNullException(nameof(instrumentParams));
    }

    public TzInstrumentParams Params => _params;

    /// <summary>全部已登记区（含已注销、含对照带），按登记顺序。</summary>
    public IReadOnlyList<TrappedZone> Zones => _zones;

    /// <summary>最近一根已收盘 bar 的统计行（集成层写 bar_stats 用）；尚无收盘 bar 时为空。</summary>
    public TzBarStats? LastBarStats { get; private set; }
    private readonly List<TzZoneReject> _lastRejects = new();
    public IReadOnlyList<TzZoneReject> LastRejects => _lastRejects;

    /// <summary>迟到逐笔（所属 M5 桶已收盘判定）丢弃计数，防实时/回填口径漂移时静默吞量。</summary>
    public long DroppedLateTrades { get; private set; }

    /// <summary>全量重置（集成层 OnRecalculate 时调用）。</summary>
    public void Reset()
    {
        _zones.Clear();
        _barHistory.Clear();
        _accums.Clear();
        _knownSessions.Clear();
        _seqBySession.Clear();
        _lastBarSessionDate = null;
        _lastFinalizedBucket = null;
        LastBarStats = null;
        _lastRejects.Clear();
        DroppedLateTrades = 0;
        _intrabarBucket = null;
        _intrabarFired = false;
        _intrabarPeakPace = 0m;
        _intrabarCacheBucket = null;
        _pendingAbsorptions.Clear();
        _launchedAbsorptionBars.Clear();
        _pendingBreakouts.Clear();
        _absorptionProcessTrackers.Clear();
        _sessionProfileBins.Clear();
        _sessionProfileDate = null;
        _sessionProfileBars = 0;
        _sessionProfileTotalVolume = 0m;
    }

    /// <summary>已确认启动的吸收 bar 索引集合（集成层绘图 ▶/加深色用）。</summary>
    public IReadOnlyCollection<int> LaunchedAbsorptionBars => _launchedAbsorptionBars;

    /// <summary>实时逐笔入口：按成交时刻落入 M5 桶累积双侧量与 bin 量（POC 用）。</summary>
    public void AddTrade(DateTime sessionDate, DateTime time, decimal price, decimal volume, TzTradeDirection direction)
    {
        if (volume <= 0m || price <= 0m)
            return;
        BarAccum? accum = AccumFor(FloorToM5(time));
        if (accum is null)
        {
            DroppedLateTrades++;
            return;
        }
        switch (direction)
        {
            case TzTradeDirection.Ask: accum.Ask += volume; break;
            case TzTradeDirection.Bid: accum.Bid += volume; break;
            default: accum.Unknown += volume; break;
        }
        if (!accum.HasFirstPrice)
        {
            accum.FirstPrice = price;
            accum.HighPrice = price;
            accum.LowPrice = price;
            accum.HasFirstPrice = true;
        }
        else
        {
            if (price > accum.HighPrice) accum.HighPrice = price;
            if (price < accum.LowPrice) accum.LowPrice = price;
        }
        AddBinVolume(accum, price, volume);
        accum.TradeCount += 1;
    }

    /// <summary>
    /// 回填用 bar 级聚合量注入同一累积口径：price 为该 bar 内某个价位
    /// （footprint 逐价位行），ask/bid/unknown 为该价位双侧量。
    /// 与逐笔路径产出一致的 BarStats（同桶求和、同 bin 口径）。
    /// </summary>
    public void AddBarLevel(
        DateTime sessionDate,
        DateTime barTime,
        decimal price,
        decimal volume,
        decimal askVolume,
        decimal bidVolume,
        decimal unknownVolume,
        long ticks)
    {
        decimal effectiveVolume = volume > 0m ? volume : askVolume + bidVolume + unknownVolume;
        if (effectiveVolume <= 0m || price <= 0m)
            return;
        BarAccum? accum = AccumFor(FloorToM5(barTime));
        if (accum is null)
        {
            DroppedLateTrades++;
            return;
        }
        accum.Ask += askVolume;
        accum.Bid += bidVolume;
        accum.Unknown += unknownVolume;
        if (!accum.HasFirstPrice)
        {
            accum.FirstPrice = price;
            accum.HighPrice = price;
            accum.LowPrice = price;
            accum.HasFirstPrice = true;
        }
        else
        {
            if (price > accum.HighPrice) accum.HighPrice = price;
            if (price < accum.LowPrice) accum.LowPrice = price;
        }
        AddBinVolume(accum, price, effectiveVolume);
        accum.TradeCount += ticks;
    }

    /// <summary>
    /// M5 bar 收盘判定入口：定型本 bar 统计 → session 切换注销 → 已成立区
    /// 生命周期 → 本 bar 候选登记 → 候选成立/过期（新候选同 bar 可成立）。
    /// origin/fidelity 标注本 bar 新登记候选来源；已登记区保留登记时来源。
    /// </summary>
    public IReadOnlyList<TzZoneEvent> OnBarClose(TzBarInput bar, TzOrigin origin, string fidelity)
    {
        var events = new List<TzZoneEvent>();
        _lastRejects.Clear();
        DateTime sessionDate = bar.SessionDate.Date;
        RegisterSession(sessionDate);

        TzBarStats stats = FinalizeBarStats(bar, sessionDate);
        // 2.42 动能突破/被套延续：在已成立区生命周期处理（打穿即失效）之前判定，
        // 结果回填本 bar 统计行（bar_stats append-only，行尚未落盘）。
        var (breakoutDirection, continuationDirection) = BreakoutContinuationOf(bar, stats);
        if (breakoutDirection.Length > 0 || continuationDirection.Length > 0)
            stats = stats with
            {
                BreakoutDirection = breakoutDirection,
                ContinuationDirection = continuationDirection,
            };
        LastBarStats = stats;

        ExpireOnSessionAdvance(bar, sessionDate, events);
        if (_lastBarSessionDate is null || sessionDate > _lastBarSessionDate.Value)
            _lastBarSessionDate = sessionDate;

        foreach (TrappedZone zone in _zones.ToList())
        {
            if (zone.TzState is TzState.Established or TzState.Retesting)
                ProcessEstablishedBar(zone, bar, events);
        }

        TryRegisterCandidate(bar, sessionDate, stats, origin, fidelity ?? string.Empty, events);

        foreach (TrappedZone zone in _zones.ToList())
        {
            if (zone.TzState == TzState.Candidate && zone.TzSessionDate == sessionDate)
                ProcessCandidateBar(zone, bar, events);
        }

        stats = EnrichKeyAndAccum(bar, sessionDate, stats);
        LastBarStats = stats;
        _barHistory.Add(stats);
        if (_barHistory.Count > BarHistoryCap)
            _barHistory.RemoveRange(0, _barHistory.Count - BarHistoryCap);

        return events;
    }


    // 2.92: 关键位/发财线逐根记录(用此前bar历史的结构位+本根收盘选最近/发财线;
    // 共振=与已确立/回测区带距离<=0.25ATR) + 多根累积区record-only
    // (3-5根同session窗口, sum总量/前12中位数>=3.5, 单根max tot<1.9,
    // POC极差<=0.35ATR, delta方向至少window-1根一致; 只记录不画不登记)。
    private TzBarStats EnrichKeyAndAccum(TzBarInput bar, DateTime sessionDate, TzBarStats stats)
    {
        try
        {
            var levels = StructuralLevels;
            var liveBands = _zones.Where(z => !z.TzIsControl &&
                z.TzState is TzState.Established or TzState.Retesting)
                .Select(z => (z.TzBandLow, z.TzBandHigh, z.TzAtr14M5)).ToList();
            bool Resonant(TzStructuralLevel l) => TzZoneDisplayFilter.IsResonantLevel(l, liveBands);
            int Stars(TzStructuralLevel l) => TzZoneDisplayFilter.StructuralTier(l, Resonant(l), bar.Atr14);
            var eligible = TzZoneDisplayFilter.SelectStructuralLevels(levels, bar.Close, bar.Atr14, 2);
            var above = eligible.Where(l => l.Price >= bar.Close).OrderBy(l => l.Price).FirstOrDefault();
            var below = eligible.Where(l => l.Price < bar.Close).OrderByDescending(l => l.Price).FirstOrDefault();
            var fortune = TzFortuneLine.SelectSessionFortune(
                levels.Select(l => (l, Resonant(l))).ToList(), sessionDate, bar.Close);
            int resonanceCount = levels.Count(Resonant);
            // accum
            int bestWindow = 0; decimal bestMult = 0m, bestLow = 0m, bestHigh = 0m; string bestDir = "";
            var hist = _barHistory.Where(b => b.SessionDate == sessionDate).ToList();
            // median total of prior 12 (excluding window approx: use stats baseline via TotalVolume/TotalMultiple)
            decimal medianTotal = stats.TotalMultiple12 > 0m ? stats.TotalVolume / stats.TotalMultiple12 : 0m;
            if (medianTotal > 0m && bar.Atr14 > 0m)
            {
                for (int w = 3; w <= 5; w++)
                {
                    if (hist.Count < w - 1) continue;
                    var win = hist.Skip(hist.Count - (w - 1)).Concat(new[]{stats}).ToList();
                    if (win.Any(b => b.TotalMultiple12 >= ZoneCandidateTotalMultipleMin)) continue;
                    decimal sumMult = win.Sum(b => b.TotalVolume) / medianTotal;
                    if (sumMult < 3.5m) continue;
                    var pocs = win.Where(b => b.PocPrice > 0m).Select(b => b.PocPrice).ToList();
                    if (pocs.Count < w || pocs.Max() - pocs.Min() > 0.35m * bar.Atr14) continue;
                    int pos = win.Count(b => b.Delta > 0m), neg = win.Count(b => b.Delta < 0m);
                    if (Math.Max(pos, neg) < w - 1) continue;
                    if (sumMult > bestMult)
                    {
                        bestMult = sumMult; bestWindow = w;
                        decimal width = BandWidthFor(bar.Atr14);
                        decimal center = pocs.Average();
                        bestLow = RoundToTick(center - width / 2m); bestHigh = bestLow + width;
                        bestDir = pos >= neg ? "Buy" : "Sell";
                    }
                }
            }
            return stats with
            {
                KeyAbovePrice = above?.Price ?? 0m, KeyAboveSource = above?.Source ?? "",
                KeyAboveStars = above is null ? 0 : Stars(above),
                KeyBelowPrice = below?.Price ?? 0m, KeyBelowSource = below?.Source ?? "",
                KeyBelowStars = below is null ? 0 : Stars(below),
                FortunePrice = fortune?.Level.Price ?? 0m,
                FortuneSource = fortune?.Level.Source ?? "",
                FortuneStars = fortune is null ? 0 : Stars(fortune.Value.Level),
                FortuneResonant = fortune?.Resonant ?? false,
                ResonanceCount = resonanceCount,
                AccumWindowBars = bestWindow, AccumTotMultiple = bestMult,
                AccumBandLow = bestLow, AccumBandHigh = bestHigh, AccumDirection = bestDir,
            };
        }
        catch { return stats; }
    }

    private void RecordReject(TzBarInput bar, DateTime sessionDate, TzBarStats stats,
        string reason, int cooldownUntil = 0, string refZone = "")
    {
        decimal strong = Math.Max(stats.AskMultiple12, stats.BidMultiple12);
        if (stats.TotalMultiple12 < 1.5m && strong < 1.2m) return; // 只记近门槛防洪水
        decimal width = BandWidthFor(bar.Atr14);
        decimal center = stats.PocPrice > 0m ? stats.PocPrice : bar.Close;
        decimal low = RoundToTick(center - width / 2m);
        _lastRejects.Add(new TzZoneReject(bar.Bar, bar.Time, sessionDate, low, low + width,
            stats.TotalMultiple12, strong, reason, cooldownUntil, refZone));
    }

    /// <summary>
    /// 距最近有效真实区（Established/Retesting，不含候选与对照带）的距离（点）：
    /// 带内为 0，带外为到近沿距离；无有效区返回 null。
    /// </summary>
    public decimal? NearestTrappedZoneDistance(decimal price)
    {
        decimal? best = null;
        foreach (TrappedZone zone in _zones)
        {
            if (zone.TzIsControl || zone.TzState is not (TzState.Established or TzState.Retesting))
                continue;
            decimal distance = price < zone.TzBandLow
                ? zone.TzBandLow - price
                : price > zone.TzBandHigh
                    ? price - zone.TzBandHigh
                    : 0m;
            if (best is null || distance < best.Value)
                best = distance;
        }
        return best;
    }

    // ================= bar 统计定型 =================

    private BarAccum? AccumFor(DateTime bucket)
    {
        if (_lastFinalizedBucket.HasValue && bucket <= _lastFinalizedBucket.Value)
            return null; // 该桶已收盘判定，迟到量不再入账（防与已发统计双口径）
        if (!_accums.TryGetValue(bucket, out BarAccum? accum))
        {
            accum = new BarAccum();
            _accums[bucket] = accum;
        }
        return accum;
    }

    private void AddBinVolume(BarAccum accum, decimal price, decimal volume)
    {
        decimal binLow = BinLowOf(price);
        accum.BinVolumes.TryGetValue(binLow, out decimal existing);
        accum.BinVolumes[binLow] = existing + volume;
    }

    private TzBarStats FinalizeBarStats(TzBarInput bar, DateTime sessionDate)
    {
        DateTime bucket = FloorToM5(bar.Time);
        _accums.TryGetValue(bucket, out BarAccum? accum);
        decimal ask = accum?.Ask ?? 0m;
        decimal bid = accum?.Bid ?? 0m;
        decimal unknown = accum?.Unknown ?? 0m;
        decimal total = ask + bid + unknown;
        decimal delta = ask - bid;
        decimal poc = accum is null ? 0m : PocOf(accum, bar.Close);

        // 2.77④② 关键位分层：先用同 session 先前已收盘 bar 的成交量分布
        // 算本根分层（不含本根量，无前视），再把本根 bin 量并入分布供后续 bar。
        var keyLevels = KeyLevelRecordOf(bar, sessionDate);
        MergeSessionProfile(sessionDate, accum);

        // 清理已定型及更早的累积桶。
        foreach (DateTime stale in _accums.Keys.Where(k => k <= bucket).ToList())
            _accums.Remove(stale);
        _lastFinalizedBucket = bucket;

        var prior12 = PriorBars(sessionDate, BaselineBars);
        var prior48 = PriorBars(sessionDate, Baseline48Bars);
        decimal deltaRatio = total > 0m ? Math.Abs(delta) / total : 0m;
        decimal askMultiple12 = Multiple(ask, Median(prior12.Select(b => b.AskVolume)));
        decimal bidMultiple12 = Multiple(bid, Median(prior12.Select(b => b.BidVolume)));
        decimal totalMultiple12 = Multiple(total, Median(prior12.Select(b => b.TotalVolume)));

        string absorption = AbsorptionDirectionOf(
            bar, totalMultiple12, delta, deltaRatio, askMultiple12, bidMultiple12, prior12.Count);
        // 2.36 吸收位置门：原始方向全量记录，位置门决定是否画标签。
        // session 极值含当前 bar；区带取当前已确立真实区（本 bar 新候选尚未登记）。
        bool absorptionLocationOk = false;
        decimal absorptionExtremeDistanceAtr = -1m;
        if (absorption.Length > 0)
        {
            (absorptionLocationOk, absorptionExtremeDistanceAtr) = AbsorptionLocationOf(
                absorption, sessionDate, bar.High, bar.Low, bar.Atr14);
        }
        string exhaustion = ExhaustionDirectionOf(
            bar, sessionDate, total, deltaRatio, totalMultiple12, prior12.Count);
        // 2.40 高潮：与吸收靠 delta 比率互斥；万一同 bar 双触发吸收优先（高潮让位）。
        var (climax, climaxExtremeDistanceAtr) = ClimaxDirectionOf(
            bar, sessionDate, totalMultiple12, deltaRatio, prior12.Count, absorption);

        // 盘中预提示运行态归属本桶才入账（回填 bar 从未评估，恒为未触发/0）。
        bool preAlertFired = _intrabarBucket.HasValue && _intrabarBucket.Value == bucket && _intrabarFired;
        decimal peakPace = _intrabarBucket.HasValue && _intrabarBucket.Value == bucket ? _intrabarPeakPace : 0m;
        if (_intrabarBucket.HasValue && _intrabarBucket.Value <= bucket)
        {
            _intrabarBucket = null;
            _intrabarFired = false;
            _intrabarPeakPace = 0m;
        }

        // 2.42 吸收启动：先判本 bar 是否启动了此前 1–3 根的过门吸收，再把本 bar
        // 新吸收（过位置门者）登记待启动。启动记在本 bar 行（见 TzBarStats 注释）。
        int launchOfBar = AbsorptionLaunchOf(bar, delta, deltaRatio, askMultiple12, bidMultiple12);
        if (absorption.Length > 0 && absorptionLocationOk)
            _pendingAbsorptions.Add((bar.Bar, absorption));
        _pendingAbsorptions.RemoveAll(x => bar.Bar - x.Bar > AbsorptionLaunchWindowBars);
        string exhaustionSeq = ExhaustionSeqDirectionOf(bar, sessionDate, total);
        var (h4Direction, h1Rhythm) = BackgroundOf(bar);
        decimal launchStrength = launchOfBar >= 0
            ? (delta < 0m ? bidMultiple12 : askMultiple12) : 0m;
        string launchGrade = launchOfBar < 0 ? string.Empty
            : launchStrength >= 2.6m ? "Strong"
            : launchStrength >= 1.8m ? "Medium" : "Weak";
        string regime = RegimeStateOf(bar, sessionDate);
        var (falseBreakout, falseBreakoutType) = FalseBreakoutOf(bar, delta);
        // 2.77②⑤ record-only：先算本根相对此前吸收/突破的过程与三特征，
        // 再登记本根新吸收的过程跟踪（lag 自下一根起记 1）。
        var absorptionProcess = AbsorptionProcessRecordOf(
            bar, sessionDate, ask, bid, total, delta, askMultiple12, bidMultiple12);
        if (absorption.Length > 0 && absorptionLocationOk)
        {
            decimal attackVolume = absorption == "Buy" ? ask : bid;
            _absorptionProcessTrackers.Add(new AbsorptionProcessTracker
            {
                Bar = bar.Bar,
                SessionDate = sessionDate,
                Direction = absorption,
                AttackVolumeAtAbsorption = attackVolume,
                PrevAttackVolume = attackVolume,
            });
        }
        var falseBreakoutFeatures = FalseBreakoutFeatureRecordOf(
            bar, sessionDate, delta, askMultiple12, bidMultiple12);

        return new TzBarStats(
            bar.Bar, bar.Time, sessionDate, SessionPhaseOf(bar.Time),
            bar.Open, bar.High, bar.Low, bar.Close,
            ask, bid, unknown, total, delta,
            deltaRatio,
            poc,
            prior12.Count,
            askMultiple12,
            bidMultiple12,
            totalMultiple12,
            Multiple(Math.Abs(delta), Median(prior12.Select(b => Math.Abs(b.Delta)))),
            prior48.Count,
            Multiple(ask, Median(prior48.Select(b => b.AskVolume))),
            Multiple(bid, Median(prior48.Select(b => b.BidVolume))),
            Multiple(total, Median(prior48.Select(b => b.TotalVolume))),
            Multiple(Math.Abs(delta), Median(prior48.Select(b => Math.Abs(b.Delta)))),
            bar.Atr14,
            absorption,
            exhaustion,
            preAlertFired,
            peakPace,
            absorptionLocationOk,
            absorptionExtremeDistanceAtr,
            climax,
            climaxExtremeDistanceAtr,
            launchOfBar >= 0,
            launchOfBar,
            exhaustionSeq,
            h4Direction,
            h1Rhythm,
            string.Empty,
            string.Empty,
            launchStrength,
            launchGrade,
            regime,
            falseBreakout,
            falseBreakoutType,
            absorptionProcess.OfBar,
            absorptionProcess.Lag,
            absorptionProcess.Direction,
            absorptionProcess.AttackVolumeRatioToAbsorption,
            absorptionProcess.AttackVolumeRatioPrev,
            absorptionProcess.AttackMultiple12,
            absorptionProcess.ReverseDelta,
            absorptionProcess.ReverseDeltaRatio,
            absorptionProcess.ReverseDeltaStreak,
            absorptionProcess.ReverseDeltaCumRatio,
            absorptionProcess.ReverseSideMultiple12,
            keyLevels.ProfileBars,
            keyLevels.PocPrice,
            keyLevels.ValueAreaHigh,
            keyLevels.ValueAreaLow,
            keyLevels.PocDistanceAtr,
            keyLevels.PocLayer,
            keyLevels.ValueAreaLayer,
            keyLevels.VahDistanceAtr,
            keyLevels.ValDistanceAtr,
            keyLevels.LowVolumeGapPrice,
            keyLevels.LowVolumeGapDistanceAtr,
            keyLevels.LowVolumeGapVolumeShare,
            keyLevels.LowVolumeGapPocRatio,
            keyLevels.LowVolumeGapLayer,
            falseBreakoutFeatures.OfBar,
            falseBreakoutFeatures.Lag,
            falseBreakoutFeatures.DeltaReversal,
            falseBreakoutFeatures.ReverseBubble,
            falseBreakoutFeatures.ReverseSideMultiple12,
            falseBreakoutFeatures.ControlFlip,
            falseBreakoutFeatures.FeatureCount);
    }

    private string RegimeStateOf(TzBarInput bar, DateTime sessionDate)
    {
        var prior = PriorBars(sessionDate, 24);
        if (prior.Count < 12 || bar.Atr14 <= 0m) return "Unknown";
        decimal displacement = Math.Abs(bar.Close - prior[0].Close) / bar.Atr14;
        return displacement >= 3m ? "Trend" : displacement <= 1m ? "Range" : "Transition";
    }

    private (string, string) FalseBreakoutOf(TzBarInput bar, decimal delta)
    {
        for (int i = _barHistory.Count - 1; i >= 0 && bar.Bar - _barHistory[i].Bar <= 3; i--)
        {
            var b = _barHistory[i];
            if (b.BreakoutDirection == "Up" && delta < 0m && bar.Close < b.Low)
                return ("Up", b.TotalMultiple12 >= 2m ? "Distribution" : "SweepReturn");
            if (b.BreakoutDirection == "Down" && delta > 0m && bar.Close > b.High)
                return ("Down", b.TotalMultiple12 >= 2m ? "Distribution" : "SweepReturn");
        }
        return (string.Empty, string.Empty);
    }

    // ================= 2.77 record-only（schema v9） =================
    // 以下三组只产出 bar_stats 记录字段，不被任何信号/阈值/显示路径读取。

    private sealed record TzAbsorptionProcessRecord(
        int OfBar, int Lag, string Direction,
        decimal AttackVolumeRatioToAbsorption, decimal AttackVolumeRatioPrev,
        decimal AttackMultiple12, decimal ReverseDelta, decimal ReverseDeltaRatio,
        int ReverseDeltaStreak, decimal ReverseDeltaCumRatio,
        decimal ReverseSideMultiple12)
    {
        public static readonly TzAbsorptionProcessRecord Empty =
            new(-1, 0, string.Empty, 0m, 0m, 0m, 0m, 0m, 0, 0m, 0m);
    }

    /// <summary>
    /// ②吸收后 1–3 根过程：更新全部同 session 跟踪器（连续/累计口径完整），
    /// 记录字段取最近一根吸收的过程值。进攻侧为吸收强侧，反向 delta 朝
    /// 反转方向为正。跨 session 不记（隔夜间隔过程无意义），跟踪器即清。
    /// </summary>
    private TzAbsorptionProcessRecord AbsorptionProcessRecordOf(
        TzBarInput bar, DateTime sessionDate, decimal ask, decimal bid,
        decimal total, decimal delta, decimal askMultiple12, decimal bidMultiple12)
    {
        _absorptionProcessTrackers.RemoveAll(t =>
            t.SessionDate != sessionDate ||
            bar.Bar - t.Bar < 1 ||
            bar.Bar - t.Bar > AbsorptionProcessWindowBars);
        if (_absorptionProcessTrackers.Count == 0)
            return TzAbsorptionProcessRecord.Empty;

        AbsorptionProcessTracker selected = _absorptionProcessTrackers[0];
        foreach (AbsorptionProcessTracker tracker in _absorptionProcessTrackers)
            if (tracker.Bar > selected.Bar)
                selected = tracker;

        TzAbsorptionProcessRecord result = TzAbsorptionProcessRecord.Empty;
        foreach (AbsorptionProcessTracker tracker in _absorptionProcessTrackers)
        {
            bool buyAbsorption = tracker.Direction == "Buy";
            decimal attackVolume = buyAbsorption ? ask : bid;
            decimal reverseDelta = buyAbsorption ? -delta : delta;
            decimal ratioPrev = tracker.PrevAttackVolume > 0m
                ? attackVolume / tracker.PrevAttackVolume : 0m;
            tracker.ReverseDeltaStreak = reverseDelta > 0m
                ? tracker.ReverseDeltaStreak + 1 : 0;
            tracker.CumReverseDelta += reverseDelta;
            tracker.CumTotalVolume += total;
            tracker.PrevAttackVolume = attackVolume;
            if (!ReferenceEquals(tracker, selected))
                continue;
            result = new TzAbsorptionProcessRecord(
                tracker.Bar,
                bar.Bar - tracker.Bar,
                tracker.Direction,
                tracker.AttackVolumeAtAbsorption > 0m
                    ? attackVolume / tracker.AttackVolumeAtAbsorption : 0m,
                ratioPrev,
                buyAbsorption ? askMultiple12 : bidMultiple12,
                reverseDelta,
                total > 0m ? reverseDelta / total : 0m,
                tracker.ReverseDeltaStreak,
                tracker.CumTotalVolume > 0m
                    ? tracker.CumReverseDelta / tracker.CumTotalVolume : 0m,
                buyAbsorption ? bidMultiple12 : askMultiple12);
        }
        return result;
    }

    private sealed record TzKeyLevelRecord(
        int ProfileBars, decimal PocPrice, decimal ValueAreaHigh,
        decimal ValueAreaLow, decimal PocDistanceAtr, string PocLayer,
        string ValueAreaLayer, decimal VahDistanceAtr, decimal ValDistanceAtr,
        decimal LowVolumeGapPrice, decimal LowVolumeGapDistanceAtr,
        decimal LowVolumeGapVolumeShare, decimal LowVolumeGapPocRatio,
        string LowVolumeGapLayer)
    {
        public static readonly TzKeyLevelRecord Unknown =
            new(0, 0m, 0m, 0m, 0m, "Unknown", "Unknown", 0m, 0m,
                0m, 0m, 0m, 0m, "Unknown");
    }

    // 本根 bin 量并入同 session 成交量分布（分层计算之后调用，本根不入自身分布）。
    private void MergeSessionProfile(DateTime sessionDate, BarAccum? accum)
    {
        if (_sessionProfileDate != sessionDate)
        {
            _sessionProfileBins.Clear();
            _sessionProfileDate = sessionDate;
            _sessionProfileBars = 0;
            _sessionProfileTotalVolume = 0m;
        }
        _sessionProfileBars++;
        if (accum is null)
            return;
        foreach (var (binLow, volume) in accum.BinVolumes)
        {
            _sessionProfileBins.TryGetValue(binLow, out decimal existing);
            _sessionProfileBins[binLow] = existing + volume;
            _sessionProfileTotalVolume += volume;
        }
    }

    /// <summary>
    /// ④②关键位三件套分层（暂定口径待 Qian 定）：同 session 先前已收盘 bar
    /// 成交量分布的 POC / 价值区边缘 / 低量缺口，及本根收盘相对三者的分层。
    /// 价值区自 POC bin 向相邻量大侧逐 bin 扩张至累计 ≥70% 分布量
    /// （单 bin 相邻比较，非 TPO 双行口径）；低量缺口为分布范围内量
    /// ≤20% POC bin 量的最近 bin（含零量 bin）。
    /// </summary>
    private TzKeyLevelRecord KeyLevelRecordOf(TzBarInput bar, DateTime sessionDate)
    {
        if (_sessionProfileDate != sessionDate ||
            _sessionProfileTotalVolume <= 0m || _sessionProfileBins.Count == 0)
        {
            return TzKeyLevelRecord.Unknown with
            {
                ProfileBars = _sessionProfileDate == sessionDate ? _sessionProfileBars : 0,
            };
        }

        decimal binSize = _params.BinSize;
        // POC bin：最大量，并列取价低者（确定性，不向本根收盘价偏置）。
        var pocEntry = _sessionProfileBins
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key)
            .First();
        decimal pocBinLow = pocEntry.Key;
        decimal pocBinVolume = pocEntry.Value;
        decimal pocPrice = pocBinLow + binSize / 2m;
        decimal minBinLow = _sessionProfileBins.Keys.Min();
        decimal maxBinLow = _sessionProfileBins.Keys.Max();

        // 价值区扩张（迭代上限防异常价位 bin 拉出超大范围时逐 bin 空转）。
        decimal includedLow = pocBinLow;
        decimal includedHigh = pocBinLow;
        decimal includedVolume = pocBinVolume;
        decimal targetVolume = ProfileValueAreaShare * _sessionProfileTotalVolume;
        for (int step = 0; step < 20000 && includedVolume < targetVolume; step++)
        {
            bool canUp = includedHigh < maxBinLow;
            bool canDown = includedLow > minBinLow;
            if (!canUp && !canDown)
                break;
            decimal upVolume = canUp
                ? _sessionProfileBins.GetValueOrDefault(includedHigh + binSize) : -1m;
            decimal downVolume = canDown
                ? _sessionProfileBins.GetValueOrDefault(includedLow - binSize) : -1m;
            if (upVolume >= downVolume)
            {
                includedHigh += binSize;
                includedVolume += upVolume;
            }
            else
            {
                includedLow -= binSize;
                includedVolume += downVolume;
            }
        }
        decimal valueAreaHigh = includedHigh + binSize;
        decimal valueAreaLow = includedLow;

        // 低量缺口：分布范围内最近的低量/零量 bin（范围异常大时不扫，记 None）。
        decimal gapPrice = 0m;
        decimal gapVolume = 0m;
        bool gapFound = false;
        decimal binCount = (maxBinLow - minBinLow) / binSize + 1m;
        if (binCount <= 20000m)
        {
            decimal bestDistance = decimal.MaxValue;
            for (decimal binLow = minBinLow; binLow <= maxBinLow; binLow += binSize)
            {
                decimal volume = _sessionProfileBins.GetValueOrDefault(binLow);
                if (volume > LowVolumeGapPocRatioMax * pocBinVolume)
                    continue;
                decimal center = binLow + binSize / 2m;
                decimal distance = Math.Abs(bar.Close - center);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    gapPrice = center;
                    gapVolume = volume;
                    gapFound = true;
                }
            }
        }

        decimal DistanceAtr(decimal price) =>
            bar.Atr14 > 0m ? (bar.Close - price) / bar.Atr14 : 0m;
        bool Near(decimal price) =>
            Math.Abs(bar.Close - price) <= KeyLevelNearAtrShare * bar.Atr14;

        return new TzKeyLevelRecord(
            _sessionProfileBars,
            pocPrice,
            valueAreaHigh,
            valueAreaLow,
            DistanceAtr(pocPrice),
            Near(pocPrice) ? "NearPoc" : bar.Close > pocPrice ? "AbovePoc" : "BelowPoc",
            bar.Close > valueAreaHigh ? "AboveValueArea"
                : bar.Close < valueAreaLow ? "BelowValueArea" : "InsideValueArea",
            DistanceAtr(valueAreaHigh),
            DistanceAtr(valueAreaLow),
            gapFound ? gapPrice : 0m,
            gapFound ? DistanceAtr(gapPrice) : 0m,
            gapFound ? gapVolume / _sessionProfileTotalVolume : 0m,
            gapFound && pocBinVolume > 0m ? gapVolume / pocBinVolume : 0m,
            !gapFound ? "None"
                : Near(gapPrice) ? "NearLowVolumeGap"
                : bar.Close > gapPrice ? "AboveLowVolumeGap" : "BelowLowVolumeGap");
    }

    private sealed record TzFalseBreakoutFeatureRecord(
        int OfBar, int Lag, bool DeltaReversal, bool ReverseBubble,
        decimal ReverseSideMultiple12, bool ControlFlip, int FeatureCount)
    {
        public static readonly TzFalseBreakoutFeatureRecord Empty =
            new(-1, 0, false, false, 0m, false, 0);
    }

    /// <summary>
    /// ⑤假突破三特征计数：同 session 最近突破后 1–3 根逐根评估
    /// delta 反转 / 反向大气泡 / 攻守易手（收盘收回突破根反向极值内侧）。
    /// 与既有 FalseBreakoutOf 判定独立，既有方向/类型字段口径不变。
    /// </summary>
    private TzFalseBreakoutFeatureRecord FalseBreakoutFeatureRecordOf(
        TzBarInput bar, DateTime sessionDate, decimal delta,
        decimal askMultiple12, decimal bidMultiple12)
    {
        for (int i = _barHistory.Count - 1; i >= 0; i--)
        {
            TzBarStats b = _barHistory[i];
            int lag = bar.Bar - b.Bar;
            if (lag > FalseBreakoutFeatureWindowBars)
                break;
            if (lag < 1 || b.SessionDate != sessionDate ||
                b.BreakoutDirection.Length == 0)
                continue;
            bool upBreakout = b.BreakoutDirection == "Up";
            bool deltaReversal = upBreakout ? delta < 0m : delta > 0m;
            decimal reverseSideMultiple = upBreakout ? bidMultiple12 : askMultiple12;
            bool reverseBubble =
                reverseSideMultiple >= FalseBreakoutReverseBubbleMultipleMin;
            bool controlFlip = upBreakout ? bar.Close < b.Low : bar.Close > b.High;
            int featureCount = (deltaReversal ? 1 : 0) +
                               (reverseBubble ? 1 : 0) +
                               (controlFlip ? 1 : 0);
            return new TzFalseBreakoutFeatureRecord(
                b.Bar, lag, deltaReversal, reverseBubble,
                reverseSideMultiple, controlFlip, featureCount);
        }
        return TzFalseBreakoutFeatureRecord.Empty;
    }

    /// <summary>
    /// 吸收（收盘确认，2.38 努力-结果背离定义，Qian 确认 A）：强侧量倍数与
    /// |delta| 比率达吸收专用门槛（努力大，参数表 Absorption* 字段，与显著区
    /// 门槛解耦），但收盘位置逆 delta 方向（结果失败）：Buy（delta&gt;0，
    /// 主动买被被动卖吸收）收盘在 bar 下半部，Sell 收盘在上半部。波幅
    /// ≤1.2×ATR 排除高潮 bar；总量 ≥0.5×前 12 根总量中位数（相对地板，
    /// TotalMultiple12≥0.5；中位数为 0 时倍数记 0 自然拒绝）。
    /// 旧定义（|收-开|≤0.25×ATR 且波幅≤0.6×ATR）与强 delta 几乎不共存
    /// （强 delta bar 中位位移 0.54–1.11 ATR），2.37 实证原始吸收≈0，故废弃。
    /// 标签位置语境见 AbsorptionLocationOf（位置门不变）。
    /// 基准不足 6 根不判定（与候选登记同口径）。
    /// </summary>
    private string AbsorptionDirectionOf(
        TzBarInput bar, decimal totalMultiple12, decimal delta, decimal deltaRatio,
        decimal askMultiple12, decimal bidMultiple12, int baselineBars)
    {
        if (baselineBars < BaselineMinBars || bar.Atr14 <= 0m || delta == 0m)
            return string.Empty;
        // 2.58 (Qian confirmed 2026-12-15, LVP distillation): teacher's
        // absorption has NO delta-ratio gate - volume expansion vs
        // prior 12 bars with no price result. Ratio gate calibrated on
        // low-volume data blocked US-session signals after rollover.
        // Now: total multiple >=1.5 AND strong-side multiple >=1.5.
        if (totalMultiple12 < AbsorptionTotalMultipleMin)
            return string.Empty;
        decimal strongMultiple = delta > 0m ? askMultiple12 : bidMultiple12;
        if (strongMultiple < _params.AbsorptionVolumeMultiple)
            return string.Empty;
        decimal range = bar.High - bar.Low;
        if (range <= 0m || range > AbsorptionRangeAtrShare * bar.Atr14)
            return string.Empty;
        decimal closePosition = (bar.Close - bar.Low) / range;
        bool resultFailed = delta > 0m
            ? closePosition <= AbsorptionClosePositionLimit
            : closePosition >= 1m - AbsorptionClosePositionLimit;
        if (!resultFailed)
            return string.Empty;
        return delta > 0m ? "Buy" : "Sell";
    }

    /// <summary>
    /// 吸收位置门（2.36 引入，2.37 按物理语义翻转，Qian 确认）：主动买被被动卖
    /// 吸收（Buy，delta 大正）发生在顶部、为见顶信号；主动卖被被动买吸收
    /// （Sell，delta 大负）发生在底部、为见底信号。吸收的价值在区域顶底，
    /// 趋势中段的量价吸收不标。Buy 须 bar 高点距 session 高点 ≤1.5×ATR，
    /// Sell 须 bar 低点距 session 低点 ≤1.5×ATR（session 极值含当前 bar，
    /// 创 session 新极值距离为 0）；
    /// 或 bar 区间与任一活跃已确立真实区带（外扩 0.25×ATR 容差）相交。
    /// 返回 (是否过门, 相关极值距离/ATR)。盘中预提示共用本门（传入形成中 bar 高低）。
    /// </summary>
    private (bool Ok, decimal ExtremeDistanceAtr) AbsorptionLocationOf(
        string direction, DateTime sessionDate, decimal barHigh, decimal barLow, decimal atr14)
    {
        if (atr14 <= 0m)
            return (false, -1m);
        var (sessionHigh, sessionLow) = SessionExtremesOf(sessionDate, barHigh, barLow);
        decimal distance = direction == "Buy"
            ? sessionHigh - barHigh
            : barLow - sessionLow;
        decimal distanceAtr = distance / atr14;
        if (distanceAtr <= AbsorptionLocationAtrShare)
            return (true, distanceAtr);
        return (IntersectsEstablishedZone(barHigh, barLow, atr14), distanceAtr);
    }

    // session 极值含当前（或形成中）bar 高低。
    private (decimal High, decimal Low) SessionExtremesOf(
        DateTime sessionDate, decimal barHigh, decimal barLow)
    {
        decimal sessionHigh = barHigh;
        decimal sessionLow = barLow;
        foreach (TzBarStats prior in _barHistory)
        {
            if (prior.SessionDate != sessionDate)
                continue;
            if (prior.High > sessionHigh) sessionHigh = prior.High;
            if (prior.Low < sessionLow) sessionLow = prior.Low;
        }
        return (sessionHigh, sessionLow);
    }

    // bar 区间与任一活跃已确立真实区带（外扩 0.25×ATR 容差）相交。
    private bool IntersectsEstablishedZone(decimal barHigh, decimal barLow, decimal atr14)
    {
        decimal tolerance = AbsorptionZoneToleranceAtrShare * atr14;
        return _zones.Any(z =>
            !z.TzIsControl &&
            z.TzState is TzState.Established or TzState.Retesting &&
            barLow <= z.TzBandHigh + tolerance &&
            barHigh >= z.TzBandLow - tolerance);
    }

    /// <summary>
    /// 高潮（仅收盘确认，2.40 Qian 确认 1）：Qian 圈出的 NQ 反转极值多为双边
    /// 巨量对轰、delta 近平衡（总量倍数 2–4、|delta| 比率 0.08–0.11），不是
    /// 单边吸收，定义上不该出吸收标签，故新增本型：总量倍数 ≥2.0、
    /// |delta| 比率 ≤15%、波幅 ≤2.0×ATR，位置门与吸收同口径（贴 session
    /// 极值 ≤1.5×ATR 或落在已确立区带内），收盘位置逆极值方向（Top 收下半部 /
    /// Bottom 收上半部）。方向由过位置门的一侧决定，双侧都过（或仅区带过门）
    /// 取距极值较近侧，收盘位置不合再试另一侧。与吸收靠比率互斥；同 bar
    /// 双触发时吸收优先。基准不足 6 根不判定。
    /// 返回 (方向 Top/Bottom/空串, 相关极值距离/ATR，无高潮 -1)。
    /// </summary>
    private (string Direction, decimal ExtremeDistanceAtr) ClimaxDirectionOf(
        TzBarInput bar, DateTime sessionDate, decimal totalMultiple12, decimal deltaRatio,
        int baselineBars, string absorption)
    {
        if (absorption.Length > 0 || baselineBars < BaselineMinBars || bar.Atr14 <= 0m)
            return (string.Empty, -1m);
        if (totalMultiple12 < ClimaxTotalMultipleMin || deltaRatio > ClimaxDeltaRatioCap)
            return (string.Empty, -1m);
        decimal range = bar.High - bar.Low;
        if (range <= 0m || range > ClimaxRangeAtrShare * bar.Atr14)
            return (string.Empty, -1m);

        var (sessionHigh, sessionLow) = SessionExtremesOf(sessionDate, bar.High, bar.Low);
        decimal topDistanceAtr = (sessionHigh - bar.High) / bar.Atr14;
        decimal bottomDistanceAtr = (bar.Low - sessionLow) / bar.Atr14;
        bool inZone = IntersectsEstablishedZone(bar.High, bar.Low, bar.Atr14);
        bool topPass = topDistanceAtr <= AbsorptionLocationAtrShare || inZone;
        bool bottomPass = bottomDistanceAtr <= AbsorptionLocationAtrShare || inZone;
        if (!topPass && !bottomPass)
            return (string.Empty, -1m);

        decimal closePosition = (bar.Close - bar.Low) / range;
        // 近极值侧优先；收盘位置逆极值才成立，不合试另一过门侧。
        var sides = topDistanceAtr <= bottomDistanceAtr
            ? new[] { ("Top", topPass, topDistanceAtr, closePosition <= AbsorptionClosePositionLimit),
                      ("Bottom", bottomPass, bottomDistanceAtr, closePosition >= 1m - AbsorptionClosePositionLimit) }
            : new[] { ("Bottom", bottomPass, bottomDistanceAtr, closePosition >= 1m - AbsorptionClosePositionLimit),
                      ("Top", topPass, topDistanceAtr, closePosition <= AbsorptionClosePositionLimit) };
        foreach (var (direction, pass, distanceAtr, closeOk) in sides)
        {
            if (pass && closeOk)
                return (direction, distanceAtr);
        }
        return (string.Empty, -1m);
    }

    /// <summary>
    /// 衰竭（仅收盘确认）：创同 session 新极值（高 ≥ 此前 session 高 / 低 ≤ 此前
    /// session 低），但总量倍数 ≤ 品种上限、|delta| 比率 ≤ 品种上限、波幅 ≤
    /// 0.8×ATR（2.40 由 0.5 放宽），且总量 ≥ 0.25×品种噪声地板（防死盘噪声；2.36 地板改小后
    /// 该下限同步变小，ES 375→30/NQ 100→15/GC 100→37.5，量级过滤主要靠
    /// 总量倍数上限）。双向同创极值记 Both。
    /// 注：与吸收的 delta 比率条件互斥（吸收 ≥20–35%，衰竭 ≤8–12%），
    /// 同 bar 不会双标；绘图层仍按双标可叠加实现。
    /// </summary>
    private string ExhaustionDirectionOf(
        TzBarInput bar, DateTime sessionDate, decimal total, decimal deltaRatio,
        decimal totalMultiple12, int baselineBars)
    {
        if (baselineBars < BaselineMinBars || bar.Atr14 <= 0m)
            return string.Empty;
        if (totalMultiple12 > _params.ExhaustionVolumeMultipleCap ||
            deltaRatio > _params.ExhaustionDeltaRatioCap ||
            bar.High - bar.Low > ExhaustionRangeAtrShare * bar.Atr14 ||
            total < ExhaustionFloorShare * _params.NoiseVolumeFloor)
            return string.Empty;
        var prior = _barHistory.Where(b => b.SessionDate == sessionDate).ToList();
        if (prior.Count == 0)
            return string.Empty;
        bool top = bar.High >= prior.Max(b => b.High);
        bool bottom = bar.Low <= prior.Min(b => b.Low);
        return (top, bottom) switch
        {
            (true, true) => "Both",
            (true, false) => "Top",
            (false, true) => "Bottom",
            _ => string.Empty,
        };
    }

    /// <summary>
    /// 吸收盘中预提示评估（实时逐笔路径调用，回填不调用）：bar 进度 ≥50% 后，
    /// 强侧量按已走进度折算全 bar 投影倍数（pace）达吸收专用门槛、当前 |delta|
    /// 比率达吸收门槛、现价在形成中 bar 区间位置逆 delta（Buy 现价在下半部 /
    /// Sell 在上半部）、形成中波幅 ≤1.2×ATR、总量投影 ≥0.5×前 12 根总量中位数
    /// 时 Active（2.38 与收盘确认同口径）；
    /// atr14 由集成层传入最近已收盘 bar 的 ATR14。触发过与 pace 峰值记入本桶
    /// 运行态，收盘时写入 bar_stats 供误报评估；预提示本身不作事件落日志。
    /// </summary>
    public TzIntrabarAbsorption EvaluateIntrabarAbsorption(
        DateTime sessionDate, DateTime tradeTime, decimal currentPrice, decimal atr14)
    {
        DateTime bucket = FloorToM5(tradeTime);
        var inactive = new TzIntrabarAbsorption(false, string.Empty, 0m, bucket);
        if (atr14 <= 0m || currentPrice <= 0m)
            return inactive;
        if (!_accums.TryGetValue(bucket, out BarAccum? accum) || !accum.HasFirstPrice)
            return inactive;

        decimal elapsedShare = (decimal)(tradeTime - bucket).Ticks / (5m * TimeSpan.TicksPerMinute);
        if (elapsedShare < IntrabarMinElapsedShare)
            return inactive;
        if (elapsedShare > 1m)
            elapsedShare = 1m;

        if (_intrabarBucket != bucket)
        {
            _intrabarBucket = bucket;
            _intrabarFired = false;
            _intrabarPeakPace = 0m;
        }
        if (_intrabarCacheBucket != bucket)
        {
            var prior12 = PriorBars(sessionDate.Date, BaselineBars);
            _intrabarCacheBucket = bucket;
            _intrabarBaselineBars = prior12.Count;
            _intrabarAskMedian = Median(prior12.Select(b => b.AskVolume));
            _intrabarBidMedian = Median(prior12.Select(b => b.BidVolume));
            _intrabarTotalMedian = Median(prior12.Select(b => b.TotalVolume));
        }
        if (_intrabarBaselineBars < BaselineMinBars)
            return inactive;

        decimal total = accum.Ask + accum.Bid + accum.Unknown;
        decimal delta = accum.Ask - accum.Bid;
        if (total <= 0m || delta == 0m)
            return inactive;
        decimal strongVolume = delta > 0m ? accum.Ask : accum.Bid;
        decimal strongMedian = delta > 0m ? _intrabarAskMedian : _intrabarBidMedian;
        decimal paceMultiple = Multiple(strongVolume / elapsedShare, strongMedian);
        if (paceMultiple > _intrabarPeakPace)
            _intrabarPeakPace = paceMultiple;

        string direction = delta > 0m ? "Buy" : "Sell";
        // 2.38：预提示与收盘确认同口径——吸收专用门槛、现价位置逆 delta
        // （形成中 bar 高低取桶内成交价极值）、波幅上限、相对量能地板
        // （总量按进度投影的倍数）、位置门（session 极值含形成中 bar）。
        decimal formingRange = accum.HighPrice - accum.LowPrice;
        decimal pricePosition = formingRange > 0m
            ? (currentPrice - accum.LowPrice) / formingRange
            : 0.5m;
        bool resultFailed = delta > 0m
            ? pricePosition <= AbsorptionClosePositionLimit
            : pricePosition >= 1m - AbsorptionClosePositionLimit;
        bool active = paceMultiple >= _params.AbsorptionVolumeMultiple &&
                      formingRange > 0m &&
                      formingRange <= AbsorptionRangeAtrShare * atr14 &&
                      resultFailed &&
                      Multiple(total / elapsedShare, _intrabarTotalMedian) >= AbsorptionTotalMultipleMin &&
                      AbsorptionLocationOf(direction, sessionDate.Date,
                          accum.HighPrice, accum.LowPrice, atr14).Ok;
        if (active)
            _intrabarFired = true;
        return new TzIntrabarAbsorption(active, direction, paceMultiple, bucket);
    }

    /// <summary>同 session 此前最近 count 根已定型 bar（时间升序）。基准只取同 session：
    /// 跨 session 基准会被亚盘尾巴污染美盘判定；session 初期不足 12 根时用可用数
    /// （候选登记另要求 ≥6 根，见 TryRegisterCandidate）。</summary>
    private List<TzBarStats> PriorBars(DateTime sessionDate, int count) =>
        _barHistory.Where(b => b.SessionDate == sessionDate).TakeLast(count).ToList();

    private decimal PocOf(BarAccum accum, decimal close)
    {
        if (accum.BinVolumes.Count == 0)
            return 0m;
        // 最大量 bin；并列时取距收盘价最近者，再并列取价低者（确定性）。
        decimal bestBin = accum.BinVolumes
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => Math.Abs(kv.Key + _params.BinSize / 2m - close))
            .ThenBy(kv => kv.Key)
            .First().Key;
        return bestBin + _params.BinSize / 2m;
    }

    private static decimal Multiple(decimal value, decimal median) =>
        median > 0m ? value / median : 0m;

    private static decimal Median(IEnumerable<decimal> values)
    {
        var sorted = values.OrderBy(v => v).ToList();
        if (sorted.Count == 0)
            return 0m;
        int mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2m;
    }

    // ================= 2.42 LVP 提案判定 =================

    /// <summary>
    /// 吸收启动（提案 2）：过位置门的吸收后 1–3 根内，反向 delta 主动进攻
    /// （反向 delta 比率 ≥25% 且反向侧倍数 ≥1.3）确认反转启动。Buy 吸收
    /// （顶部）等 delta 转负启动，Sell 吸收（底部）等 delta 转正启动。
    /// 返回被启动的吸收 bar 索引（多根待启动取最近一根），无启动 -1；
    /// 启动后该吸收移出待启动表，bar 索引记入 LaunchedAbsorptionBars。
    /// </summary>
    private int AbsorptionLaunchOf(
        TzBarInput bar, decimal delta, decimal deltaRatio,
        decimal askMultiple12, decimal bidMultiple12)
    {
        for (int i = _pendingAbsorptions.Count - 1; i >= 0; i--)
        {
            var (absorptionBar, direction) = _pendingAbsorptions[i];
            int gap = bar.Bar - absorptionBar;
            if (gap < 1 || gap > AbsorptionLaunchWindowBars)
                continue;
            bool launched = direction == "Buy"
                ? delta < 0m && bidMultiple12 >= AbsorptionLaunchSideMultiple
                : delta > 0m && askMultiple12 >= AbsorptionLaunchSideMultiple;
            if (!launched)
                continue;
            _pendingAbsorptions.RemoveAt(i);
            _launchedAbsorptionBars.Add(absorptionBar);
            return absorptionBar;
        }
        return -1;
    }

    /// <summary>
    /// 衰竭序列（提案 4）：连续 3 根同 session bar 总量严格递减 + 3 根净位移
    /// |本根收盘 − 3 根窗口首根开盘| ≤0.5×ATR（斜率走平）+ 贴 session 极值
    /// （位置门口径同吸收：距极值 ≤1.5×ATR 或落在已确立区带内）。
    /// 方向由近极值侧定（双侧过门取近侧）。与单根衰竭分开记录对照，
    /// 不要求新极值（序列语义是推进萎缩，非单根创极值无量）。
    /// </summary>
    private string ExhaustionSeqDirectionOf(TzBarInput bar, DateTime sessionDate, decimal total)
    {
        if (bar.Atr14 <= 0m)
            return string.Empty;
        var prior = _barHistory.Where(b => b.SessionDate == sessionDate).TakeLast(2).ToList();
        if (prior.Count < 2)
            return string.Empty;
        if (!(prior[0].TotalVolume > prior[1].TotalVolume && prior[1].TotalVolume > total))
            return string.Empty;
        if (Math.Abs(bar.Close - prior[0].Open) > ExhaustionSeqDisplacementAtrShare * bar.Atr14)
            return string.Empty;
        var (sessionHigh, sessionLow) = SessionExtremesOf(sessionDate, bar.High, bar.Low);
        decimal topDistanceAtr = (sessionHigh - bar.High) / bar.Atr14;
        decimal bottomDistanceAtr = (bar.Low - sessionLow) / bar.Atr14;
        bool inZone = IntersectsEstablishedZone(bar.High, bar.Low, bar.Atr14);
        bool topPass = topDistanceAtr <= AbsorptionLocationAtrShare || inZone;
        bool bottomPass = bottomDistanceAtr <= AbsorptionLocationAtrShare || inZone;
        if (!topPass && !bottomPass)
            return string.Empty;
        return topDistanceAtr <= bottomDistanceAtr
            ? topPass ? "Top" : "Bottom"
            : bottomPass ? "Bottom" : "Top";
    }

    /// <summary>
    /// 背景层（提案 5，只记录不拦截）：无额外数据源，由 M5 bar 历史聚合近似。
    /// 4H 方向：当前收盘 vs 4H MA20 近似——每 48 根 M5 取一个 4H 收盘样本
    /// （当前及此前 19 个样本，跨 session 连续取样，与真实 4H K 线边界不对齐，
    /// 为滚动近似）；|差| ≤0.25×ATR14 记 Flat。样本不足（历史 &lt; 912 根）记 Unknown。
    /// 1H 节奏：1H MA5 近似 = 每 12 根取样本的 5 个 1H 收盘均值，斜率 =
    /// 当前 MA5 − 12 根前 MA5；|斜率| ≤0.1×ATR14 记 Flat。历史不足记 Unknown。
    /// </summary>
    private (string H4Direction, string H1Rhythm) BackgroundOf(TzBarInput bar)
    {
        string h4 = "Unknown";
        string h1 = "Unknown";
        if (bar.Atr14 <= 0m)
            return (h4, h1);
        // _barHistory 为此前已定型 bar（不含当前）；closes[0]=当前收盘，closes[k]=k 根前收盘。
        decimal CloseAgo(int barsAgo) =>
            barsAgo == 0 ? bar.Close : _barHistory[_barHistory.Count - barsAgo].Close;
        if (_barHistory.Count >= 48 * 19)
        {
            decimal ma20 = Enumerable.Range(0, 20).Average(k => CloseAgo(48 * k));
            decimal diff = bar.Close - ma20;
            h4 = Math.Abs(diff) <= 0.25m * bar.Atr14 ? "Flat" : diff > 0m ? "Up" : "Down";
        }
        if (_barHistory.Count >= 12 * 5)
        {
            decimal Ma5(int offset) => Enumerable.Range(0, 5).Average(k => CloseAgo(offset + 12 * k));
            decimal slope = Ma5(0) - Ma5(12);
            h1 = Math.Abs(slope) <= 0.1m * bar.Atr14 ? "Flat" : slope > 0m ? "Up" : "Down";
        }
        return (h4, h1);
    }

    /// <summary>
    /// 动能突破/被套延续（提案 6）：已成立真实区被收盘打穿远沿、收盘越区
    /// ≥0.2×ATR 且总量倍数 ≥1.8 标「突破」（Up=向上打穿阻力区，Down=向下
    /// 打穿支撑区；同 bar 多区取越区距离最大者）。突破后 12 根内价格回踩
    /// 区带（bar 区间与带相交）且收盘仍在突破侧带外标「延续」，一次即消费。
    /// 区本身仍按既有生命周期失效注销，本判定只加标签记录。
    /// </summary>
    private (string Breakout, string Continuation) BreakoutContinuationOf(TzBarInput bar, TzBarStats stats)
    {
        string breakout = string.Empty;
        if (bar.Atr14 > 0m && stats.TotalMultiple12 >= BreakoutTotalMultipleMin)
        {
            decimal bestBeyond = BreakoutBeyondBandAtrShare * bar.Atr14;
            (decimal Low, decimal High, string Direction)? best = null;
            foreach (TrappedZone zone in _zones)
            {
                if (zone.TzIsControl ||
                    zone.TzState is not (TzState.Established or TzState.Retesting))
                    continue;
                if (zone.TzKind == TzKind.Resistance && bar.Close - zone.TzBandHigh >= bestBeyond)
                {
                    bestBeyond = bar.Close - zone.TzBandHigh;
                    best = (zone.TzBandLow, zone.TzBandHigh, "Up");
                }
                else if (zone.TzKind == TzKind.Support && zone.TzBandLow - bar.Close >= bestBeyond)
                {
                    bestBeyond = zone.TzBandLow - bar.Close;
                    best = (zone.TzBandLow, zone.TzBandHigh, "Down");
                }
            }
            if (best.HasValue)
            {
                breakout = best.Value.Direction;
                _pendingBreakouts.Add((best.Value.Low, best.Value.High, best.Value.Direction, bar.Bar));
            }
        }

        string continuation = string.Empty;
        for (int i = _pendingBreakouts.Count - 1; i >= 0; i--)
        {
            var pending = _pendingBreakouts[i];
            int gap = bar.Bar - pending.BreakoutBar;
            if (gap > ContinuationWindowBars)
            {
                _pendingBreakouts.RemoveAt(i);
                continue;
            }
            if (gap < 1 || continuation.Length > 0)
                continue;
            bool touchesBand = bar.Low <= pending.BandHigh && bar.High >= pending.BandLow;
            bool closesOutside = pending.Direction == "Up"
                ? bar.Close > pending.BandHigh
                : bar.Close < pending.BandLow;
            if (touchesBand && closesOutside)
            {
                continuation = pending.Direction;
                _pendingBreakouts.RemoveAt(i);
            }
        }
        return (breakout, continuation);
    }

    /// <summary>
    /// 结构位层（提案 1）：回填窗口（bar 历史环，约 5 session）内 swing 高低
    /// （左右各 6 根确认：高点 ≥ 左侧 6 根且 &gt; 右侧 6 根，平台取首根防重复）
    /// + 每 session 高低（当前 session 为迄今极值，随 bar 更新）。
    /// 集成层画细淡线（高点橙/低点青）自 swing bar 延伸至右缘。
    /// </summary>
    public IReadOnlyList<TzStructuralLevel> StructuralLevels
    {
        get
        {
            var levels = new List<TzStructuralLevel>();
            var bars = _barHistory;
            for (int i = SwingConfirmBars; i + SwingConfirmBars < bars.Count; i++)
            {
                bool isSwingHigh = true;
                bool isSwingLow = true;
                for (int k = 1; k <= SwingConfirmBars; k++)
                {
                    if (bars[i].High < bars[i - k].High || bars[i].High <= bars[i + k].High)
                        isSwingHigh = false;
                    if (bars[i].Low > bars[i - k].Low || bars[i].Low >= bars[i + k].Low)
                        isSwingLow = false;
                }
                // 2.46 突出度（prominence，纯绘制筛选口径，不影响共振判定）：
                // swing 高突出度 = 高点 − max(左侧 6 根最低, 右侧 6 根最低)，
                // swing 低镜像 = min(左侧 6 根最高, 右侧 6 根最高) − 低点。
                if (isSwingHigh)
                {
                    decimal leftLow = decimal.MaxValue, rightLow = decimal.MaxValue;
                    for (int k = 0; k <= SwingConfirmBars; k++)
                    {
                        leftLow = Math.Min(leftLow, bars[i - k].Low);
                        rightLow = Math.Min(rightLow, bars[i + k].Low);
                    }
                    levels.Add(new TzStructuralLevel(bars[i].High, true, bars[i].Bar, bars[i].SessionDate, false,
                        bars[i].High - Math.Max(leftLow, rightLow), "M5高", 1));
                }
                if (isSwingLow)
                {
                    decimal leftHigh = decimal.MinValue, rightHigh = decimal.MinValue;
                    for (int k = 0; k <= SwingConfirmBars; k++)
                    {
                        leftHigh = Math.Max(leftHigh, bars[i - k].High);
                        rightHigh = Math.Max(rightHigh, bars[i + k].High);
                    }
                    levels.Add(new TzStructuralLevel(bars[i].Low, false, bars[i].Bar, bars[i].SessionDate, false,
                        Math.Min(leftHigh, rightHigh) - bars[i].Low, "M5低", 1));
                }
            }
            // 2.79 关键位(Qian确认): 前高前低含昨/前天, 按session新旧标注来源。
            var sessions = bars.GroupBy(b => b.SessionDate).OrderBy(g => g.Key).ToList();
            for (int si = 0; si < sessions.Count; si++)
            {
                var session = sessions[si];
                int age = sessions.Count - 1 - si;
                string tag = age switch { 0 => "今日", 1 => "昨", 2 => "前天", _ => "session" };
                var highBar = session.OrderByDescending(b => b.High).First();
                var lowBar = session.OrderBy(b => b.Low).First();
                levels.Add(new TzStructuralLevel(highBar.High, true, highBar.Bar, session.Key, true,
                    0m, tag + "高", age <= 2 ? 3 : 2));
                levels.Add(new TzStructuralLevel(lowBar.Low, false, lowBar.Bar, session.Key, true,
                    0m, tag + "低", age <= 2 ? 3 : 2));
            }
            // 2.79 H1/H4周期swing: M5聚合12/48根成桶, 桶swing左右各2桶确认。
            AddCycleSwings(levels, bars, 12, "H1", 2);
            AddCycleSwings(levels, bars, 48, "H4", 3);
            // 2.79 POC/价值区边缘关键位(本session分布, 取最近bar记录)。
            var last = bars.LastOrDefault();
            if (last is not null && last.ProfilePocPrice > 0m)
            {
                levels.Add(new TzStructuralLevel(last.ProfilePocPrice, last.ProfilePocPrice >= last.Close,
                    last.Bar, last.SessionDate, false, 0m, "POC", 3));
                if (last.ProfileValueAreaHigh > 0m)
                    levels.Add(new TzStructuralLevel(last.ProfileValueAreaHigh, true,
                        last.Bar, last.SessionDate, false, 0m, "VAH", 2));
                if (last.ProfileValueAreaLow > 0m)
                    levels.Add(new TzStructuralLevel(last.ProfileValueAreaLow, false,
                        last.Bar, last.SessionDate, false, 0m, "VAL", 2));
            }
            return levels;
        }
    }

    private static void AddCycleSwings(
        List<TzStructuralLevel> levels, List<TzBarStats> bars,
        int bucketBars, string source, int cycleWeight)
    {
        var buckets = new List<(decimal High, decimal Low, int HighBar, int LowBar, DateTime Session)>();
        for (int i = 0; i + bucketBars <= bars.Count; i += bucketBars)
        {
            var slice = bars.Skip(i).Take(bucketBars).ToList();
            var hb = slice.OrderByDescending(b => b.High).First();
            var lb = slice.OrderBy(b => b.Low).First();
            buckets.Add((hb.High, lb.Low, hb.Bar, lb.Bar, hb.SessionDate));
        }
        for (int i = 2; i + 2 < buckets.Count; i++)
        {
            bool hi = true, lo = true;
            for (int k = 1; k <= 2; k++)
            {
                if (buckets[i].High < buckets[i - k].High || buckets[i].High <= buckets[i + k].High) hi = false;
                if (buckets[i].Low > buckets[i - k].Low || buckets[i].Low >= buckets[i + k].Low) lo = false;
            }
            if (hi)
                levels.Add(new TzStructuralLevel(buckets[i].High, true, buckets[i].HighBar,
                    buckets[i].Session, false,
                    buckets[i].High - Math.Max(
                        Math.Min(buckets[i - 1].Low, buckets[i - 2].Low),
                        Math.Min(buckets[i + 1].Low, buckets[i + 2].Low)),
                    source + "高", cycleWeight));
            if (lo)
                levels.Add(new TzStructuralLevel(buckets[i].Low, false, buckets[i].LowBar,
                    buckets[i].Session, false,
                    Math.Min(
                        Math.Max(buckets[i - 1].High, buckets[i - 2].High),
                        Math.Max(buckets[i + 1].High, buckets[i + 2].High)) - buckets[i].Low,
                    source + "低", cycleWeight));
        }
    }

    /// <summary>
    /// 共振（提案 1）：区带与任一结构位距离 ≤0.25×ATR（区形成时 ATR）——
    /// 量累积区与前高前低拐点重叠，老师口径强度最高。距离为带外到位的间隙，
    /// 位在带内距离 0。
    /// </summary>
    public bool IsResonant(TrappedZone zone) =>
        StructuralLevels.Any(level => TzZoneDisplayFilter.LevelResonates(
            level, zone.TzBandLow, zone.TzBandHigh, zone.TzAtr14M5));

    // ================= session 管理 =================

    private void RegisterSession(DateTime sessionDate)
    {
        if (_knownSessions.Contains(sessionDate))
            return;
        int idx = _knownSessions.BinarySearch(sessionDate);
        _knownSessions.Insert(idx < 0 ? ~idx : idx, sessionDate);
    }

    /// <summary>
    /// session 推进注销：更早 session 未成立候选 Expired（SessionEnded）；
    /// 已成立区有效期为形成 session + 后 2 个 session（2.41 由 +1 延长，Qian 确认 3），超出 Expired（ValidityEnded）。
    /// </summary>
    private void ExpireOnSessionAdvance(TzBarInput bar, DateTime sessionDate, List<TzZoneEvent> events)
    {
        int currentIdx = _knownSessions.IndexOf(sessionDate);
        foreach (TrappedZone zone in _zones.ToList())
        {
            if (zone.TzState == TzState.Candidate && zone.TzSessionDate < sessionDate)
            {
                CloseZone(zone, TzState.Expired, "SessionEnded", bar);
                events.Add(MakeEvent(zone, "Expired", bar, null, 0m, false, 0));
            }
            else if (zone.TzState is TzState.Established or TzState.Retesting)
            {
                int formedIdx = _knownSessions.IndexOf(zone.TzSessionDate);
                if (formedIdx >= 0 && currentIdx > formedIdx + 2)
                {
                    bool wasInEpisode = zone.InRetestEpisode;
                    if (wasInEpisode)
                    {
                        AdvanceEpisodeReaction(zone, bar.Close);
                        events.Add(MakeEpisodeExitEvent(zone, bar, crossedFarEdge: false));
                        zone.InRetestEpisode = false;
                    }
                    CloseZone(zone, TzState.Expired, "ValidityEnded", bar);
                    events.Add(MakeEvent(zone, "Expired", bar,
                        wasInEpisode ? zone.TzRetestCount : null,
                        wasInEpisode ? zone.EpisodeBestReactionPoints : 0m,
                        false, wasInEpisode ? zone.EpisodeBarsToReaction : 0));
                }
            }
        }
    }

    // ================= 已成立区生命周期 =================

    private void ProcessEstablishedBar(TrappedZone zone, TzBarInput bar, List<TzZoneEvent> events)
    {
        decimal close = bar.Close;
        bool inside = close >= zone.TzBandLow && close <= zone.TzBandHigh;
        bool crossedFarEdge = zone.TzKind == TzKind.Resistance
            ? close > zone.TzBandHigh
            : close < zone.TzBandLow;

        if (crossedFarEdge)
        {
            bool wasInEpisode = zone.InRetestEpisode;
            if (wasInEpisode)
            {
                AdvanceEpisodeReaction(zone, close);
                events.Add(MakeEpisodeExitEvent(zone, bar, crossedFarEdge: true));
                zone.InRetestEpisode = false;
            }
            CloseZone(zone, TzState.Invalidated, "CrossedFarEdge", bar);
            events.Add(MakeEvent(zone, "Invalidated", bar,
                wasInEpisode ? zone.TzRetestCount : null,
                wasInEpisode ? zone.EpisodeBestReactionPoints : 0m,
                true, wasInEpisode ? zone.EpisodeBarsToReaction : 0));
            return;
        }

        if (inside)
        {
            if (!zone.InRetestEpisode)
            {
                zone.TzRetestCount += 1;
                zone.InRetestEpisode = true;
                zone.EpisodeEntryClose = close;
                zone.EpisodeBarsSinceEntry = 0;
                zone.EpisodeBestReactionPoints = 0m;
                zone.EpisodeBarsToReaction = 0;
                zone.PendingExhaustion = zone.TzRetestCount >= MaxRetests;
                zone.TzState = TzState.Retesting;
                events.Add(MakeEvent(zone, "RetestEnter", bar, zone.TzRetestCount, 0m, false, 0));
            }
            else
            {
                AdvanceEpisodeReaction(zone, close);
            }
            return;
        }

        if (zone.InRetestEpisode)
        {
            AdvanceEpisodeReaction(zone, close);
            events.Add(MakeEpisodeExitEvent(zone, bar, crossedFarEdge: false));
            zone.InRetestEpisode = false;
            if (zone.PendingExhaustion)
            {
                zone.PendingExhaustion = false;
                CloseZone(zone, TzState.Exhausted, "RetestLimitReached", bar);
                events.Add(MakeEvent(zone, "Exhausted", bar, zone.TzRetestCount,
                    zone.EpisodeBestReactionPoints, false, zone.EpisodeBarsToReaction));
            }
            else
            {
                zone.TzState = TzState.Established;
            }
        }
    }

    /// <summary>
    /// 回区反应：入区后 12 根 M5 内（入区 bar 为第 0 根），收盘口径，
    /// 自入区收盘价起向区作用反方向的最大移动。Resistance 向下，Support 向上。
    /// </summary>
    private static void AdvanceEpisodeReaction(TrappedZone zone, decimal close)
    {
        zone.EpisodeBarsSinceEntry += 1;
        if (zone.EpisodeBarsSinceEntry > ReactionWindowBars)
            return;
        decimal reaction = zone.TzKind == TzKind.Resistance
            ? zone.EpisodeEntryClose - close
            : close - zone.EpisodeEntryClose;
        if (reaction > zone.EpisodeBestReactionPoints)
        {
            zone.EpisodeBestReactionPoints = reaction;
            zone.EpisodeBarsToReaction = zone.EpisodeBarsSinceEntry;
        }
    }

    private TzZoneEvent MakeEpisodeExitEvent(TrappedZone zone, TzBarInput bar, bool crossedFarEdge) =>
        MakeEvent(zone, "RetestExit", bar, zone.TzRetestCount,
            zone.EpisodeBestReactionPoints, crossedFarEdge, zone.EpisodeBarsToReaction);

    // ================= 候选登记（单 bar 事件） =================

    private void TryRegisterCandidate(
        TzBarInput bar, DateTime sessionDate, TzBarStats stats,
        TzOrigin origin, string fidelity, List<TzZoneEvent> events)
    {
        // 基准不足（session 头 30 分钟内可用 bar <6）不登记：中位数样本太小，
        // 倍数读数不可信。6–11 根时用可用数判定并记录 TzBaselineBars。
        if (stats.Baseline12Bars < BaselineMinBars)
            return;
        // 2.36 量能地板：相对地板（总量 ≥0.7×前 12 根总量中位数，即
        // TotalMultiple12 ≥0.7；中位数为 0 时倍数记 0，自然拒绝）+ 小绝对
        // 噪声地板。旧绝对地板（ES1500/NQ400…）对亚欧盘与远月回填量级过高。
        if (stats.TotalMultiple12 < ZoneCandidateTotalMultipleMin ||
            stats.TotalVolume < _params.NoiseVolumeFloor ||
            stats.PocPrice <= 0m)
        {
            RecordReject(bar, sessionDate, stats,
                stats.TotalVolume < _params.NoiseVolumeFloor ? "floor" : "near_tot");
            return;
        }

        bool askLarge = stats.AskMultiple12 >= _params.VolumeMultiple;
        bool bidLarge = stats.BidMultiple12 >= _params.VolumeMultiple;
        // 2.58: zone candidate ratio gate dropped (same US-session
        // ratio dilution); delta multiple kept.
        bool deltaLarge = stats.DeltaMultiple12 >= _params.DeltaMultiple;
        if (!deltaLarge || stats.Delta == 0m)
        {
            RecordReject(bar, sessionDate, stats, "near_delta");
            return;
        }

        // 强侧（delta 方向侧）必须放量；仅弱侧放量而 delta 反向的 bar
        // 四象限无定义（基准偏斜产物），不登记。
        string quadrant;
        decimal strongMultiple, weakMultiple;
        if (stats.Delta > 0m)
        {
            if (!askLarge)
            {
                RecordReject(bar, sessionDate, stats, "near_strong");
                return;
            }
            quadrant = bidLarge ? "D" : "A";
            strongMultiple = stats.AskMultiple12;
            weakMultiple = stats.BidMultiple12;
        }
        else
        {
            if (!bidLarge)
            {
                RecordReject(bar, sessionDate, stats, "near_strong");
                return;
            }
            quadrant = askLarge ? "C" : "B";
            strongMultiple = stats.BidMultiple12;
            weakMultiple = stats.AskMultiple12;
        }

        decimal width = BandWidthFor(bar.Atr14);
        decimal low = RoundToTick(stats.PocPrice - width / 2m);
        decimal high = low + width;

        // 2.79 同价带冷却: 12根内已登记真实区带重叠或POC差≤0.5ATR不重复登记。
        var sameBandZone = _zones.FirstOrDefault(z =>
            !z.TzIsControl && bar.Bar - z.TzFormationBar <= ZoneCandidateSameBandCooldownBars &&
            bar.Bar >= z.TzFormationBar &&
            (OverlapRatio(low, high, z.TzBandLow, z.TzBandHigh) > 0m ||
             (bar.Atr14 > 0m && Math.Abs(stats.PocPrice - z.TzPocPrice) <= 0.5m * bar.Atr14)));
        if (sameBandZone is not null)
        {
            RecordReject(bar, sessionDate, stats, "cooldown",
                sameBandZone.TzFormationBar + ZoneCandidateSameBandCooldownBars, sameBandZone.TzZoneId);
            return;
        }

        int activeCandidates = _zones.Count(z =>
            z.TzState == TzState.Candidate && !z.TzIsControl && z.TzSessionDate == sessionDate);
        if (activeCandidates >= MaxActiveCandidates)
        {
            RecordReject(bar, sessionDate, stats, "active_cap");
            return;
        }

        // 与活跃真实区（候选/已成立/回测中）重叠 >50% 不登记，防同簇连环登记；
        // 已注销区不阻挡，同价位后续新事件可重新登记。
        var blockedZone = _zones.FirstOrDefault(z =>
            !z.TzIsControl &&
            z.TzState is TzState.Candidate or TzState.Established or TzState.Retesting &&
            OverlapRatio(low, high, z.TzBandLow, z.TzBandHigh) > CandidateOverlapLimit);
        if (blockedZone is not null)
        {
            RecordReject(bar, sessionDate, stats, "overlap", 0, blockedZone.TzZoneId);
            return;
        }

        // 2.38 登记冷却（Qian 确认 C）：真实区关闭后 24 根 M5 内，与其带重叠
        // >50% 的新候选不登记，压同价位簇连环登记（ES/GC 实证同簇 6–8 区）。
        // 对照带关闭不触发冷却（对照带镜像真实区，非市场事件）。
        var coolingZone = _zones.FirstOrDefault(z =>
            !z.TzIsControl &&
            z.TzState is TzState.Expired or TzState.Invalidated or TzState.Exhausted &&
            z.ClosedBarIndex.HasValue &&
            bar.Bar - z.ClosedBarIndex.Value <= ClosedZoneCooldownBars &&
            OverlapRatio(low, high, z.TzBandLow, z.TzBandHigh) > CandidateOverlapLimit);
        if (coolingZone is not null)
        {
            RecordReject(bar, sessionDate, stats, "cooldown",
                (coolingZone.ClosedBarIndex ?? bar.Bar) + ClosedZoneCooldownBars, coolingZone.TzZoneId);
            return;
        }

        var zone = new TrappedZone
        {
            TzZoneId = NextZoneId(sessionDate),
            TzSessionDate = sessionDate,
            TzSymbol = _symbol,
            TzKind = TzKind.Pending,
            TzBandLow = low,
            TzBandHigh = high,
            TzBandWidthPoints = width,
            TzQuadrant = quadrant,
            TzFormationTime = bar.Time,
            TzFormationBar = bar.Bar,
            TzSessionPhase = stats.Phase,
            TzCandidateTime = bar.Time,
            TzCandidateBar = bar.Bar,
            TzPocPrice = stats.PocPrice,
            TzBandVolume = stats.TotalVolume,
            TzBandAskVolume = stats.AskVolume,
            TzBandBidVolume = stats.BidVolume,
            TzBandUnknownVolume = stats.UnknownVolume,
            TzNetDelta = stats.Delta,
            TzDeltaRatio = stats.DeltaRatio,
            TzVolumeMultiple = strongMultiple,
            TzWeakSideMultiple = weakMultiple,
            TzTotalVolumeMultiple = stats.TotalMultiple12,
            TzDeltaMultiple = stats.DeltaMultiple12,
            TzBaselineBars = stats.Baseline12Bars,
            TzUnknownShare = stats.TotalVolume > 0m ? stats.UnknownVolume / stats.TotalVolume : 0m,
            TzAtr14M5 = bar.Atr14,
            TzState = TzState.Candidate,
            TzOrigin = origin,
            TzBackfillFidelity = fidelity,
            TrappedZoneScore = strongMultiple,
        };
        _zones.Add(zone);
        events.Add(MakeEvent(zone, "CandidateCreated", bar, null, 0m, false, 0));
    }

    private decimal BandWidthFor(decimal atr14)
    {
        decimal raw = Math.Clamp(BandWidthAtrShare * atr14, _params.BandWidthMin, _params.BandWidthMax);
        return Math.Max(_params.TickSize, RoundToTick(raw));
    }

    private decimal RoundToTick(decimal price) =>
        Math.Round(price / _params.TickSize, MidpointRounding.AwayFromZero) * _params.TickSize;

    // ================= 候选成立 / 过期 =================

    private void ProcessCandidateBar(TrappedZone zone, TzBarInput bar, List<TzZoneEvent> events)
    {
        if (bar.Bar != zone.TzFormationBar)
            zone.CandidateAgeBars += 1;

        decimal close = bar.Close;
        decimal threshold = Math.Max(
            DepartureBandWidths * zone.TzBandWidthPoints,
            DepartureAtrMultiple * bar.Atr14);

        TzKind? kind = null;
        decimal departure = 0m;
        if (close > zone.TzBandHigh && close - zone.TzBandHigh >= threshold)
        {
            kind = TzKind.Support; // 价格向上离开，区在下方作支撑
            departure = close - zone.TzBandHigh;
        }
        else if (close < zone.TzBandLow && zone.TzBandLow - close >= threshold)
        {
            kind = TzKind.Resistance; // 价格向下离开，区在上方作阻力
            departure = zone.TzBandLow - close;
        }

        if (kind is null)
        {
            if (zone.CandidateAgeBars > CandidateMaxAgeBars)
            {
                CloseZone(zone, TzState.Expired, "CandidateStale", bar);
                events.Add(MakeEvent(zone, "Expired", bar, null, 0m, false, 0));
            }
            return;
        }

        zone.TzKind = kind.Value;
        zone.TzState = TzState.Established;
        zone.TzEstablishedTime = bar.Time;
        zone.TzEstablishedBar = bar.Bar;
        // 顺 delta 方向离开 = 主动方成本区；逆 delta 方向离开 = 主动方被套。
        bool withDelta = (zone.TzNetDelta > 0m && kind.Value == TzKind.Support) ||
                         (zone.TzNetDelta < 0m && kind.Value == TzKind.Resistance);
        zone.TzEstablishType = withDelta ? "Cost" : "Trapped";
        SetDeparture(zone, departure, bar.Atr14);
        events.Add(MakeEvent(zone, "Established", bar, null, 0m, false, 0));

        for (int drawIndex = 0; drawIndex < ControlsPerZone; drawIndex++)
        {
            TrappedZone? control = TryCreateControl(zone, bar, drawIndex);
            if (control is null)
                break;
            _zones.Add(control);
            events.Add(MakeEvent(control, "Established", bar, null, 0m, false, 0));
        }
    }

    // ================= 随机对照组 =================

    /// <summary>
    /// 对照带新口径（旧 P92 密度口径随密度找区一并失效）：同 session 历史 bar 中
    /// 总量倍数（12 根基准）在 (0, 1.0) 的非放量 bar，以其 POC 为中心、同带宽、
    /// 同侧、距成立收盘价距离偏差 ≤20% 的带为合格对照位；排除与任一已成立区
    /// （含已生成对照带）重叠 >50% 者。确定性种子随机取一。无合格位不生成，不放宽。
    /// </summary>
    private TrappedZone? TryCreateControl(TrappedZone real, TzBarInput bar, int drawIndex)
    {
        decimal width = real.TzBandWidthPoints;
        decimal distance = real.TzDeparturePoints;
        if (distance <= 0m)
            return null;
        decimal minDistance = distance * (1m - ControlDistanceTolerance);
        decimal maxDistance = distance * (1m + ControlDistanceTolerance);

        var eligible = new List<(decimal Low, TzBarStats Source)>();
        foreach (TzBarStats source in _barHistory
                     .Where(b => b.SessionDate == real.TzSessionDate &&
                                 b.TotalMultiple12 > 0m && b.TotalMultiple12 < 1.0m &&
                                 b.PocPrice > 0m)
                     .OrderBy(b => b.Time).ThenBy(b => b.PocPrice))
        {
            decimal low = RoundToTick(source.PocPrice - width / 2m);
            decimal high = low + width;
            decimal actualDistance = real.TzKind == TzKind.Resistance
                ? low - bar.Close
                : bar.Close - high;
            if (actualDistance < minDistance || actualDistance > maxDistance)
                continue;
            bool overlapsEstablished = _zones.Any(z =>
                z.TzState is TzState.Established or TzState.Retesting &&
                OverlapRatio(low, high, z.TzBandLow, z.TzBandHigh) > ControlOverlapLimit);
            if (overlapsEstablished)
                continue;
            if (eligible.Any(e => e.Low == low))
                continue;
            eligible.Add((low, source));
        }

        if (eligible.Count == 0)
            return null;

        ulong seed = Fnv1a64($"{_symbol}|{real.TzSessionDate:yyyy-MM-dd}|{real.TzZoneId}|{drawIndex}");
        ulong draw = SplitMix64(seed);
        (decimal chosenLow, TzBarStats chosenSource) = eligible[(int)(draw % (ulong)eligible.Count)];
        decimal chosenHigh = chosenLow + width;
        decimal chosenDistance = real.TzKind == TzKind.Resistance
            ? chosenLow - bar.Close
            : bar.Close - chosenHigh;

        var control = new TrappedZone
        {
            TzZoneId = NextZoneId(real.TzSessionDate),
            TzSessionDate = real.TzSessionDate,
            TzSymbol = _symbol,
            TzKind = real.TzKind,
            TzBandLow = chosenLow,
            TzBandHigh = chosenHigh,
            TzBandWidthPoints = width,
            TzQuadrant = "Control",
            TzFormationTime = bar.Time,
            TzFormationBar = bar.Bar,
            TzSessionPhase = SessionPhaseOf(bar.Time),
            TzCandidateTime = bar.Time,
            TzCandidateBar = bar.Bar,
            TzEstablishedTime = bar.Time,
            TzEstablishedBar = bar.Bar,
            TzEstablishType = real.TzEstablishType,
            TzPocPrice = chosenSource.PocPrice,
            TzBandVolume = chosenSource.TotalVolume,
            TzBandAskVolume = chosenSource.AskVolume,
            TzBandBidVolume = chosenSource.BidVolume,
            TzBandUnknownVolume = chosenSource.UnknownVolume,
            TzNetDelta = chosenSource.Delta,
            TzDeltaRatio = chosenSource.DeltaRatio,
            TzTotalVolumeMultiple = chosenSource.TotalMultiple12,
            TzBaselineBars = chosenSource.Baseline12Bars,
            TzUnknownShare = chosenSource.TotalVolume > 0m
                ? chosenSource.UnknownVolume / chosenSource.TotalVolume
                : 0m,
            TzState = TzState.Established,
            TzIsControl = true,
            TzControlOfZoneId = real.TzZoneId,
            TzControlSeed = $"0x{seed:X16}",
            TzOrigin = real.TzOrigin,
            TzBackfillFidelity = real.TzBackfillFidelity,
        };
        SetDeparture(control, chosenDistance, bar.Atr14);
        return control;
    }

    // ================= 工具 =================

    private static void SetDeparture(TrappedZone zone, decimal departurePoints, decimal atr14)
    {
        zone.TzDeparturePoints = departurePoints;
        zone.TzDepartureBandWidths = zone.TzBandWidthPoints > 0m
            ? departurePoints / zone.TzBandWidthPoints
            : 0m;
        zone.TzDepartureAtrMultiple = atr14 > 0m ? departurePoints / atr14 : 0m;
    }

    /// <summary>重叠率 = 重叠宽度 / 两带中较窄者宽度。</summary>
    private static decimal OverlapRatio(decimal low1, decimal high1, decimal low2, decimal high2)
    {
        decimal overlap = Math.Min(high1, high2) - Math.Max(low1, low2);
        if (overlap <= 0m)
            return 0m;
        decimal narrower = Math.Min(high1 - low1, high2 - low2);
        return narrower > 0m ? overlap / narrower : 0m;
    }

    private string NextZoneId(DateTime sessionDate)
    {
        _seqBySession.TryGetValue(sessionDate, out int seq);
        seq += 1;
        _seqBySession[sessionDate] = seq;
        return $"SZ-{seq}";
    }

    private static void CloseZone(TrappedZone zone, TzState state, string reason, TzBarInput bar)
    {
        zone.TzState = state;
        zone.TzClosedTime = bar.Time;
        zone.TzCloseReason = reason;
        zone.ClosedBarIndex = bar.Bar;
    }

    private TzZoneEvent MakeEvent(
        TrappedZone zone, string eventType, TzBarInput bar,
        int? retestIndex, decimal reactionPoints, bool crossedFarEdge, int barsToReaction) =>
        new(
            zone,
            eventType,
            bar.Time,
            bar.Close,
            retestIndex,
            reactionPoints,
            zone.TzBandWidthPoints > 0m ? reactionPoints / zone.TzBandWidthPoints : 0m,
            crossedFarEdge,
            barsToReaction,
            SessionPhaseOf(bar.Time));

    /// <summary>
    /// 时段分层：按 UTC 小时粗分（亚盘/欧盘/美盘前/美盘），不处理夏令时 1 小时漂移，
    /// 仅作日志分层标签。美股开盘 09:30 ET ≈ 13:30/14:30 UTC，收盘 16:00 ET
    /// ≈ 20:00/21:00 UTC；GC 常规时段 08:20–13:30 ET 大致落入美盘前/美盘段。
    /// </summary>
    public static string SessionPhaseOf(DateTime timeUtc) => timeUtc.Hour switch
    {
        >= 0 and < 7 => "亚盘",
        >= 7 and < 12 => "欧盘",
        >= 12 and < 14 => "美盘前",
        >= 14 and < 21 => "美盘",
        _ => "亚盘",
    };

    private decimal BinLowOf(decimal price) =>
        Math.Floor(price / _params.BinSize) * _params.BinSize;

    private static DateTime FloorToM5(DateTime time)
    {
        long bucketTicks = 5L * TimeSpan.TicksPerMinute;
        return new DateTime(time.Ticks - time.Ticks % bucketTicks, time.Kind);
    }

    /// <summary>FNV-1a 64 位哈希，对照组确定性种子。</summary>
    private static ulong Fnv1a64(string text)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offsetBasis;
        foreach (char c in text)
        {
            hash ^= c;
            hash *= prime;
        }
        return hash;
    }

    /// <summary>SplitMix64 确定性抽样一步，无外部依赖、跨运行可复现。</summary>
    private static ulong SplitMix64(ulong seed)
    {
        ulong z = seed + 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}

/// <summary>
/// 区聚合聚类（2.38，Qian 确认 B；纯绘制层逻辑，引擎区/日志/回测追踪不变）。
/// 活跃已确立真实区（Established/Retesting，不含候选与对照带）按方向
/// （Support/Resistance）分组，带内按带下沿排序，带重叠或间距
/// ≤0.5×两带平均带宽者链式合并为一簇。集成层把多成员簇画为并集区域、
/// 单成员窄带画线、宽带画区域。放在引擎文件以便合成测试覆盖。
/// </summary>
public static class TzZoneAggregation
{
    public static List<List<TrappedZone>> Cluster(IReadOnlyList<TrappedZone> zones)
    {
        var clusters = new List<List<TrappedZone>>();
        foreach (TzKind kind in new[] { TzKind.Support, TzKind.Resistance })
        {
            var sorted = zones
                .Where(z => !z.TzIsControl && z.TzKind == kind &&
                            z.TzState is TzState.Established or TzState.Retesting)
                .OrderBy(z => z.TzBandLow)
                .ThenBy(z => z.TzBandHigh)
                .ToList();
            List<TrappedZone>? current = null;
            decimal currentHigh = 0m;
            foreach (TrappedZone zone in sorted)
            {
                if (current is null)
                {
                    current = new List<TrappedZone> { zone };
                    currentHigh = zone.TzBandHigh;
                    clusters.Add(current);
                    continue;
                }
                TrappedZone last = current[^1];
                decimal gap = zone.TzBandLow - currentHigh;
                decimal avgWidth = (last.TzBandWidthPoints + zone.TzBandWidthPoints) / 2m;
                if (gap <= 0.5m * avgWidth)
                {
                    current.Add(zone);
                    if (zone.TzBandHigh > currentHigh)
                        currentHigh = zone.TzBandHigh;
                }
                else
                {
                    current = new List<TrappedZone> { zone };
                    currentHigh = zone.TzBandHigh;
                    clusters.Add(current);
                }
            }
        }
        return clusters;
    }
}

/// <summary>
/// 结构位（2.42 提案 1）：前高前低 swing 拐点或 session 极值。
/// IsHigh=true 为阻力侧（画橙），false 为支撑侧（画青）。
/// </summary>
public sealed record TzStructuralLevel(
    decimal Price, bool IsHigh, int Bar, DateTime SessionDate, bool IsSessionExtreme,
    decimal ProminencePoints = 0m, string Source = "", int CycleWeight = 1);

/// <summary>
/// 区强度分（2.42 提案 7）：强度 = 强侧量倍数 × (1 + 共振 0.5)
/// × (1 + 0.2×(聚合簇成员数−1))。三档切分：&lt;1.8 一星 / 1.8–2.6 二星 /
/// &gt;2.6 三星（先三档，老师五星内部参数未公开，待回测反应率校准）。
/// 集成层强区加粗实线、弱区淡化，标签带星。
/// </summary>
public static class TzZoneStrength
{
    public static decimal Strength(decimal volumeMultiple, bool resonance, int clusterCount) =>
        volumeMultiple * (resonance ? 1.5m : 1m) * (1m + 0.2m * Math.Max(0, clusterCount - 1));

    public static int Tier(decimal strength) => strength switch
    {
        > 2.6m => 3,
        >= 1.8m => 2,
        _ => 1,
    };

    public static string Stars(int tier) => tier switch
    {
        3 => "★★★",
        2 => "★★",
        _ => "★",
    };
}

/// <summary>
/// 显示定版（2.46，Qian 确认；纯绘制层逻辑，引擎判定/记录/日志口径
/// 不变）。背景：2.45 失效区淡灰截断 + 结构线全画仍满屏（结构线
/// ES 44 条/NQ 86 条）；2.43/2.44 藏失效区又图近空。2.46 定版
/// （onlyImportant=true）：失效/过期/耗尽区不画（TzDrawExpired 默认
/// 关，手动开则淡灰截断至关闭 bar）；已确立实线、候选虚线淡色全画；
/// 结构位线只画现价上方最近 2 条 + 下方最近 2 条骨架（2.50 Qian 改，原各 4 条）（swing 突出度
/// ≥1.0×ATR14 或 session 极值才有资格，同侧 0.25×ATR 内去重保留
/// 最近/最强者），与已画活区共振者稍亮，随现价移动重选。
/// onlyImportant=false 恢复 2.42 画法（一切画满全宽至右缘、结构线
/// 全画，失效区仍看 TzDrawExpired）。
/// </summary>
public static class TzZoneDisplayFilter
{
    /// <summary>共振容差：区带距结构位 ≤0.25×ATR（区形成时 ATR）。</summary>
    public const decimal ResonanceAtrShare = 0.25m;

    /// <summary>结构线骨架：现价上下各保留条数（2.46）。</summary>
    public const int StructuralLevelsPerSide = 2; // 2.50 Qian: 上下各 4 条太多，改各 2 条

    /// <summary>swing 结构线资格：突出度 ≥1.0×ATR14（session 极值免检）。</summary>
    public const decimal StructuralProminenceAtrShare = 1.0m;

    /// <summary>结构线同侧去重距离：0.25×ATR14 内只留一条。</summary>
    public const decimal StructuralDedupAtrShare = 0.25m;

    public static bool LevelResonates(
        TzStructuralLevel level, decimal bandLow, decimal bandHigh, decimal atr14) =>
        atr14 > 0m &&
        level.Price >= bandLow - ResonanceAtrShare * atr14 &&
        level.Price <= bandHigh + ResonanceAtrShare * atr14;

    public static bool IsClosed(TzState state) =>
        state is TzState.Expired or TzState.Invalidated or TzState.Exhausted;

    // 2.46 定版：活区（已确立/回踩中/候选）全画，层次靠线型区分；
    // 关闭区仅 drawExpired 手动开时画（2.46 默认关 = 不画）。
    // resonance/strengthTier/retestCount/onlyImportant 保留参数兼容
    // 调用方，不再参与判定（2.42 模式下关闭区同样看 drawExpired）。
    public static bool ShouldDraw(
        bool resonance, int strengthTier, TzState state, int retestCount,
        bool onlyImportant, bool drawExpired) =>
        !IsClosed(state) || drawExpired;

    /// <summary>
    /// 区横向右端 bar：null = 画至图表右缘。分层模式下关闭区（手动开
    /// TzDrawExpired 时）截断在关闭 bar（未知关闭 bar 时退回形成 bar，
    /// 至少留一小段历史痕迹）；活跃区与 2.42 模式一律至右缘。
    /// </summary>
    public static int? DrawEndBar(
        TzState state, int formationBar, int? closedBar, bool onlyImportant)
    {
        if (!onlyImportant || !IsClosed(state))
            return null;
        return Math.Max(formationBar, closedBar ?? formationBar);
    }

    /// <summary>
    /// 结构位线是否与任一已画区共振（2.46：入选骨架线共振者稍亮；
    /// drawnZones 为已画区的（带下沿, 带上沿, 形成时 ATR）清单，
    /// 聚合簇逐成员传入）。
    /// </summary>
    public static bool IsResonantLevel(
        TzStructuralLevel level,
        IReadOnlyList<(decimal BandLow, decimal BandHigh, decimal Atr14)> drawnZones) =>
        drawnZones.Any(z => LevelResonates(level, z.BandLow, z.BandHigh, z.Atr14));

    /// <summary>
    /// 2.46 结构线骨架选择：现价上方最近 perSide 条 + 下方最近
    /// perSide 条。资格：session 极值，或 swing 突出度 ≥1.0×ATR14
    /// （atr14≤0 时无从判定突出度，仅 session 极值入选）。同侧
    /// 0.25×ATR 内去重：按距现价由近及远取，近重复者跳过；但若
    /// 后来者更强（session 极值，或突出度更大）则替换已留的近者，
    /// 保证骨架既近又强。价格恰等于现价者归上方。随现价移动重选，
    /// 集成层每次渲染调用。
    /// </summary>
    public static IReadOnlyList<TzStructuralLevel> SelectStructuralLevels(
        IReadOnlyList<TzStructuralLevel> levels, decimal currentPrice,
        decimal atr14, int perSide = StructuralLevelsPerSide)
    {
        bool Eligible(TzStructuralLevel l) =>
            l.IsSessionExtreme || l.Source is "POC" or "VAH" or "VAL" ||
            (atr14 > 0m && l.ProminencePoints >=
                (l.CycleWeight >= 2 ? 0.5m : StructuralProminenceAtrShare) * atr14);
        decimal Strength(TzStructuralLevel l) =>
            (l.IsSessionExtreme ? 1_000_000m : 0m) + l.CycleWeight * 1000m + l.ProminencePoints;

        var selected = new List<TzStructuralLevel>();
        foreach (bool above in new[] { true, false })
        {
            var candidates = levels
                .Where(l => Eligible(l) && (above ? l.Price >= currentPrice : l.Price < currentPrice))
                .OrderBy(l => Math.Abs(l.Price - currentPrice))
                .ThenByDescending(l => Strength(l))
                .ToList();
            var kept = new List<TzStructuralLevel>();
            foreach (var candidate in candidates)
            {
                // 同侧（同为现价上方或下方）0.25×ATR 内视为近重复，
                // 不分 swing 高低，防两线贴在一起糊成一片。
                int clash = kept.FindIndex(k =>
                    Math.Abs(k.Price - candidate.Price) < StructuralDedupAtrShare * atr14);
                if (clash >= 0)
                {
                    if (Strength(candidate) > Strength(kept[clash]))
                        kept[clash] = candidate;
                    continue;
                }
                if (kept.Count < perSide)
                    kept.Add(candidate);
            }
            selected.AddRange(kept);
        }
        return selected;
    }

    // 兼容旧调用：2.46 起结构线入选由 SelectStructuralLevels 决定，
    // 2.42 模式（onlyImportant=false）全画。
    public static bool ShouldDrawStructuralLevel(
        TzStructuralLevel level,
        IReadOnlyList<(decimal BandLow, decimal BandHigh, decimal Atr14)> drawnZones,
        bool onlyImportant) => !onlyImportant;

    /// <summary>结构线三级切分（2.47）：突出度 ≥2.0×ATR 或共振 = 三星；
    /// session 极值或突出度 1.5–2.0×ATR = 二星；其余（1.0–1.5）= 一星。</summary>
    public const decimal StructuralTier3ProminenceAtrShare = 2.0m;
    public const decimal StructuralTier2ProminenceAtrShare = 1.5m;

    public static int StructuralTier(
        TzStructuralLevel level, bool resonant, decimal atr14,
        bool profileOverlap = false)
    {
        // 2.79: 重叠升星——结构位与POC/价值区边缘重叠、或与显著区共振、
        // 或H4/昨前天极值 = 三星; H1/session极值/POC = 二星起。
        if (resonant || profileOverlap || level.CycleWeight >= 3 ||
            (atr14 > 0m && level.ProminencePoints >=
                StructuralTier3ProminenceAtrShare * atr14))
            return 3;
        if (level.IsSessionExtreme || level.CycleWeight >= 2 ||
            (atr14 > 0m && level.ProminencePoints >=
                StructuralTier2ProminenceAtrShare * atr14))
            return 2;
        return 1;
    }
}

/// <summary>
/// 发财线（2.49 Qian 确认关键位紫色横线；2.50 只一条；2.51 Qian
/// 定版定义）：本 session 最重要的结构位——候选池仅限当前
/// session 的结构位（session 高低 + 本 session 形成的 swing，
/// SessionDate 归属），重要性排序：与已画活区共振优先，其次
/// 突出度（ProminencePoints）降序，同等取离现价最近。选中者
/// 即使不在上下各 2 条骨架内也单独画紫色宽 3 横线（集成层）；
/// 其余结构线一律宽 1，层级只靠 alpha 与星标（Qian 2.51）。
/// 纯绘制选择，不改记录/信号。
/// </summary>
public static class TzFortuneLine
{
    // 2.79 Qian定版: 发财线=当天离现价最近的共振关键位(紫线一条);
    // 候选池含昨/前天/H1/H4/POC等关键位, 共振优先, 其次周期权重, 再取最近;
    // 无共振时取最近高权重关键位兜底。
    public static (TzStructuralLevel Level, bool Resonant)? SelectSessionFortune(
        IReadOnlyList<(TzStructuralLevel Level, bool Resonant)> candidates,
        DateTime currentSession, decimal currentPrice)
    {
        (TzStructuralLevel Level, bool Resonant)? best = null;
        foreach (var c in candidates)
        {
            if (best is null ||
                (c.Resonant && !best.Value.Resonant) ||
                (c.Resonant == best.Value.Resonant &&
                 Math.Abs(c.Level.Price - currentPrice) <
                 Math.Abs(best.Value.Level.Price - currentPrice)))
                best = c;
        }
        return best;
    }
}

/// <summary>
/// 信号标签归属布局（2.52 Qian 确认）：标签横向居中于所属 bar，
/// 竖引线连 bar 极值与标签；相邻同侧标签横向重叠时沿远离 bar
/// 方向错开（顶标上移、底标下移），引线仍指向正确 bar。
/// 纯绘制布局，不改记录/信号。
/// </summary>
public static class TzLabelLayout
{
    /// <summary>标签左缘：以 bar 中心 x 居中。</summary>
    public static int CenteredLeft(int barCenterX, int textWidth) =>
        barCenterX - textWidth / 2;

    /// <summary>
    /// 同侧错开：items 按 bar 中心 x 升序（同 x 保持输入序）逐个放置；
    /// 与已放置同侧标签矩形重叠（横向交叠且纵向间距 &lt; rowHeight）
    /// 时沿远离 bar 方向步进 rowHeight 直至不重叠。
    /// 返回与输入同序的最终标签顶 Y。
    /// </summary>
    public static int[] StaggerYs(
        IReadOnlyList<(int CenterX, int Width, int BaseY, bool IsTop)> items,
        int rowHeight)
    {
        var result = new int[items.Count];
        var placed = new List<(int Left, int Right, int Y, bool IsTop)>();
        var order = Enumerable.Range(0, items.Count)
            .OrderBy(i => items[i].CenterX).ThenBy(i => i);
        foreach (var i in order)
        {
            var (cx, width, baseY, isTop) = items[i];
            var left = CenteredLeft(cx, width);
            var right = left + width;
            var y = baseY;
            var moved = true;
            while (moved)
            {
                moved = false;
                foreach (var p in placed)
                {
                    if (p.IsTop != isTop)
                        continue;
                    if (left >= p.Right || p.Left >= right)
                        continue;
                    if (Math.Abs(y - p.Y) >= rowHeight)
                        continue;
                    y = isTop ? p.Y - rowHeight : p.Y + rowHeight;
                    moved = true;
                }
            }
            result[i] = y;
            placed.Add((left, right, y, isTop));
        }
        return result;
    }
}
