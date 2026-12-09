#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace OPFStrategyV1.Zones;

// TrappedZone 聚合 + 记录层纯逻辑引擎（规格 TRAPPED-ZONE-AGGREGATION-SPEC-2026-12-09）。
//
// 代理变量声明（规格 §0 / 复检 P2-3）：带内净主动成交方向只是库存方向的代理变量，
// 不是库存实测；做市、对冲、平仓单都会产生主动成交。本文件只记录该代理量及其
// 派生统计，不把代理叙事写成机制事实。采集目的正是验证该代理是否有效。
//
// 本文件不引用任何 ATAS 类型，可独立编译测试；集成层负责把逐笔 / bar 级量 /
// M5 bar 收盘喂进来，并负责日志与绘制。全部判定锁定 M5 bar 收盘（规格 §4.4）。

/// <summary>区作用方向。Candidate 阶段未定型为 Pending，成立时定型（规格 §7.1）。</summary>
public enum TzKind
{
    Pending,
    Resistance,
    Support,
}

/// <summary>生命周期状态（规格 §2 / §4.5），与现有 SignificantZone 状态零共享。</summary>
public enum TzState
{
    Candidate,
    Established,
    Retesting,
    Expired,
    Invalidated,
    Exhausted,
}

/// <summary>区来源：实时生成或启动回扫历史重演生成（规格 §4.8）。</summary>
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
/// 一根 M5 bar 收盘输入。SessionDate 为所属 Globex 交易日（集成层按现有日切换口径给出）；
/// Atr14 为 M5 ATR14（规格 §4.3，复用分支 CalculateAtr14 口径，由集成层计算）。
/// Time 约定为 UTC（图表时区 UTC），SessionPhase 分层按 UTC 小时粗分，见 SessionPhaseOf。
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
/// 一个 TrappedZone 区（真实区或随机对照带，靠 TzIsControl 区分）。
/// 字段全部 Tz 前缀（规格 §2 命名隔离）；分量在成立时点冻结，成立后不再更新
/// （TzState / TzRetestCount / TzClosedTime / TzCloseReason 除外）。
/// Candidate 阶段分量随每根 bar 收盘更新为 session 累计口径的当前值。
/// </summary>
public sealed class TrappedZone
{
    /// <summary>TZ-{seq}，seq 为 session 内递增序号（真实区与对照带共用同一序号流）。</summary>
    public string TzZoneId { get; internal set; } = string.Empty;

    /// <summary>形成所属 Globex 交易日。</summary>
    public DateTime TzSessionDate { get; internal set; }

    public string TzSymbol { get; internal set; } = string.Empty;

    public TzKind TzKind { get; internal set; } = TzKind.Pending;

    /// <summary>带下沿（点，整数点对齐）。</summary>
    public decimal TzBandLow { get; internal set; }

    /// <summary>带上沿（点）= TzBandLow + TzBandWidthPoints。</summary>
    public decimal TzBandHigh { get; internal set; }

    /// <summary>带宽（点），3–6（2.31 起下限 3，首日实证 2 点窗过碎）。</summary>
    public decimal TzBandWidthPoints { get; internal set; }

    /// <summary>首次达标候选时点（M5 bar 收盘时间）。对照带取其生成（真实区成立）时点。</summary>
    public DateTime TzCandidateTime { get; internal set; }

    public int TzCandidateBar { get; internal set; }

    /// <summary>成立时点，未成立为空。对照带生成即成立。</summary>
    public DateTime? TzEstablishedTime { get; internal set; }

    public int? TzEstablishedBar { get; internal set; }

    /// <summary>带总成交量（session 累计至判定 bar，成立时冻结）。</summary>
    public decimal TzBandVolume { get; internal set; }

    public decimal TzBandAskVolume { get; internal set; }

    public decimal TzBandBidVolume { get; internal set; }

    public decimal TzBandUnknownVolume { get; internal set; }

    /// <summary>Ask − Bid（规格 §3.3）。</summary>
    public decimal TzNetDelta { get; internal set; }

    /// <summary>
    /// 后段口径主导强度（2.31）：带内最近 50% 成交量（Ask+Bid 口径，按 M5 桶
    /// 自新向旧累积至达全程 Ask+Bid 的 50%，跨界桶整桶计入）的
    /// |Ask−Bid| / (Ask+Bid)。首日实证全程口径中位仅 4.8%（双向换手稀释），
    /// 故成立判定改用后段口径；全程口径保留在 TzDeltaRatioFull 供对照。
    /// </summary>
    public decimal TzDeltaRatio { get; internal set; }

    /// <summary>全程口径 |NetDelta| / (Ask + Bid)（2.30 口径，保留对照）。</summary>
    public decimal TzDeltaRatioFull { get; internal set; }

    /// <summary>后段（最近 50% 量）净 delta Ask−Bid，成立方向判定用此符号。</summary>
    public decimal TzNetDeltaLate { get; internal set; }

    /// <summary>UnknownVolume / BandVolume，评估方向分类质量用。</summary>
    public decimal TzUnknownShare { get; internal set; }

    /// <summary>带平均 bin 量 / 当日 92 分位 bin 量（2.31 起 92 分位）。</summary>
    public decimal TzDensityRatio { get; internal set; }

    /// <summary>判定 bar 的 92 分位分母原值（2.31 起，2.30 为 90 分位）。</summary>
    public decimal TzP92BinVolume { get; internal set; }

    /// <summary>强度分级：DensityRatio ≥ 1.5 为 A，否则 B（规格 §4.5，仅记录分层）。</summary>
    public string TzGrade { get; internal set; } = string.Empty;

    /// <summary>成立时收盘价自带近沿离开距离（点）。Candidate 阶段为当前暂定值。</summary>
    public decimal TzDeparturePoints { get; internal set; }

    /// <summary>离开距离的带宽倍数口径。</summary>
    public decimal TzDepartureBandWidths { get; internal set; }

    /// <summary>离开距离的 M5 ATR14 倍数口径（ATR 为 0 时记 0）。</summary>
    public decimal TzDepartureAtrMultiple { get; internal set; }

    /// <summary>判定 bar 的 M5 ATR14 原值。</summary>
    public decimal TzAtr14M5 { get; internal set; }

    public TzState TzState { get; internal set; } = TzState.Candidate;

    /// <summary>回测次数：收盘入带记 1 次，须先有 ≥1 根收盘在带外才记下一次（规格 §4.5）。</summary>
    public int TzRetestCount { get; internal set; }

    public DateTime? TzClosedTime { get; internal set; }

    /// <summary>
    /// 注销原因代码：CrossedBand（候选收盘穿越带体至另一侧）/ SessionEnded（候选
    /// session 结束未成立）/ CrossedFarEdge（收盘穿越远沿）/ ValidityEnded（有效期
    /// 届满：成立 session + 下一 session）/ RetestLimitReached（回测 ≥3 次）。
    /// </summary>
    public string TzCloseReason { get; internal set; } = string.Empty;

    /// <summary>随机对照带标记（规格 §6）；对照带 TzKind 与真实区同构，靠本字段区分。</summary>
    public bool TzIsControl { get; internal set; }

    /// <summary>对照带关联的真实区 TzZoneId；真实区为空串。</summary>
    public string TzControlOfZoneId { get; internal set; } = string.Empty;

    /// <summary>对照带抽样种子（十六进制串，可复现）；真实区为空串。</summary>
    public string TzControlSeed { get; internal set; } = string.Empty;

    public TzOrigin TzOrigin { get; internal set; } = TzOrigin.Live;

    /// <summary>回填保真度标注（如 Tick / BarApprox，规格 §4.8），由集成层传入透传。</summary>
    public string TzBackfillFidelity { get; internal set; } = string.Empty;

    /// <summary>本阶段评分即密度比原值，不合成总分（规格 §2）。</summary>
    public decimal TrappedZoneScore { get; internal set; }

    // ---- 引擎内部运行态（非日志字段） ----

    /// <summary>候选阶段价格所在侧：-1 带下方，0 带内（尚未离开），+1 带上方。</summary>
    internal int ApproachSide;

    /// <summary>当前是否处于一次回区 episode 内（已收盘入带、尚未收盘出带/穿区/注销）。</summary>
    internal bool InRetestEpisode;

    /// <summary>本次回区入区 bar 收盘价，反应统计基线。</summary>
    internal decimal EpisodeEntryClose;

    /// <summary>入区后已观察 bar 数（入区 bar 本身为 0）。</summary>
    internal int EpisodeBarsSinceEntry;

    /// <summary>反应窗内向代理反方向最大移动（点，自入区收盘价起算，下限 0）。</summary>
    internal decimal EpisodeBestReactionPoints;

    /// <summary>反应极值出现的入区后 bar 数。</summary>
    internal int EpisodeBarsToReaction;

    /// <summary>回测次数已达上限，本次 episode 正常退出后转 Exhausted。</summary>
    internal bool PendingExhaustion;
}

/// <summary>
/// 区事件流水（规格 §7.2，另加 CandidateCreated 供日志）。
/// TzEventType ∈ CandidateCreated / Established / RetestEnter / RetestExit /
/// Invalidated / Expired / Exhausted。
/// 回区反应统计在 RetestExit（及 episode 内发生的终端事件）上给出：
/// 入区后 12 根 M5 内、收盘口径、自入区收盘价起向代理反方向的最大移动，
/// 穿区为止；RetestEnter 本身反应字段为 0（入区时点尚不可知）。
/// episode 以穿区/注销结束时，先发 RetestExit 再发终端事件，进出配对完整。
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

/// <summary>session 级逐 bin 分布快照行（规格 §3.2，支撑离线改阈值重算）。</summary>
public sealed record TzBinSnapshot(
    DateTime TzSessionDate,
    decimal TzBinLow,
    decimal TzBinVolume,
    decimal TzBinAskVolume,
    decimal TzBinBidVolume,
    decimal TzBinUnknownVolume,
    DateTime? TzBinFirstTradeTime,
    DateTime? TzBinLastTradeTime,
    long TzBinTradeCount);

/// <summary>
/// TrappedZone 聚合 + 记录引擎。维护当前 + 前一 session 两套 1 点 bin 聚合状态，
/// session 切换丢弃更早的 bin 状态（区登记保留在 Zones 中供日志审计）。
/// 阈值均为规格初始口径，待样本后确认；原始分量全部记录以便离线重判。
/// </summary>
public sealed class TrappedZoneEngine
{
    // ---- 规格初始口径常数（§4 / 附录 B） ----
    private const int MinValidBins = 30;              // 有效 bin < 30 不生成候选
    private const int MinBandWidth = 3;               // 滑动窗宽 3–6 点（2.31：首日 94% 为 2 点过碎）
    private const int MaxBandWidth = 6;
    private const double FormationMinMinutes = 10.0;  // 形成时长 ≥ 10 分钟
    private const int FormationMinM5Bars = 3;         // 成交分布于 ≥ 3 根不同 M5 bar
    private const decimal MinBandVolumeShare = 0.01m; // 带量 ≥ 当日已成交总量 1%
    private const decimal ControlOverlapLimit = 0.5m; // 对照带与已成立区重叠率上限（规格 §6：>50% 排除）
    private const decimal DepartureBandWidths = 1.5m; // 离开 ≥ max(1.5 带宽, 0.35 ATR14)
    private const decimal DepartureAtrMultiple = 0.35m; // 2.31：1.0×ATR 首日达 30–45 点过严
    private const decimal MinDeltaRatio = 0.08m;      // 后段主导强度 ≥ 8%（2.31：全程 15% 仅 5% 达标）
    private const decimal LateDeltaVolumeShare = 0.5m; // 后段口径取带内最近 50% 成交量
    private const decimal GradeADensity = 1.5m;       // DensityRatio ≥ 1.5 为 A 级
    private const int MaxRetests = 3;                 // 回测 ≥ 3 次 Exhausted
    private const int ReactionWindowBars = 12;        // 回区反应统计窗：入区后 12 根 M5
    private const decimal ControlDistanceTolerance = 0.20m; // 对照组距离偏差 ≤ 20%

    private sealed class BinState
    {
        public decimal Volume;
        public decimal AskVolume;
        public decimal BidVolume;
        public decimal UnknownVolume;
        public DateTime? FirstTradeTime;
        public DateTime? LastTradeTime;
        public long TradeCount;

        /// <summary>该 bin 有成交的不同 M5 bar 起点集合（形成跨 bar 数口径）。</summary>
        public readonly HashSet<DateTime> M5Bars = new();

        /// <summary>
        /// 按 M5 桶的 Ask/Bid 量（[0]=Ask, [1]=Bid），供后段 delta 口径
        /// （最近 50% 量）计算；session 保留窗丢弃时随 bin 一并释放。
        /// </summary>
        public readonly Dictionary<DateTime, decimal[]> Buckets = new();
    }

    private sealed class SessionState
    {
        public readonly Dictionary<decimal, BinState> Bins = new();
        public decimal TotalVolume;
    }

    private readonly string _symbol;
    private readonly List<TrappedZone> _zones = new();

    /// <summary>bin 聚合状态，只保留最近两个 session（当前 + 前一）。</summary>
    private readonly Dictionary<DateTime, SessionState> _sessions = new();

    /// <summary>已见 session 日期（升序），用于有效期“成立 session + 下一 session”判定。</summary>
    private readonly List<DateTime> _knownSessions = new();

    private readonly Dictionary<DateTime, int> _seqBySession = new();
    private DateTime? _lastBarSessionDate;

    public TrappedZoneEngine(string symbol)
    {
        _symbol = symbol ?? string.Empty;
    }

    /// <summary>全部已登记区（含已注销、含对照带），按登记顺序。</summary>
    public IReadOnlyList<TrappedZone> Zones => _zones;

    /// <summary>全量重置（集成层 OnRecalculate 时调用，规格 §3.1）。</summary>
    public void Reset()
    {
        _zones.Clear();
        _sessions.Clear();
        _knownSessions.Clear();
        _seqBySession.Clear();
        _lastBarSessionDate = null;
    }

    /// <summary>实时逐笔入口。price 落入 floor(price) 的 1 点 bin（边界对齐整数点）。</summary>
    public void AddTrade(DateTime sessionDate, DateTime time, decimal price, decimal volume, TzTradeDirection direction)
    {
        if (volume <= 0m)
            return;
        SessionState? session = RegisterSession(sessionDate.Date);
        if (session is null)
            return; // 早于保留窗（当前+前一）的 session 数据已丢弃，不复活

        BinState bin = GetOrAddBin(session, BinLowOf(price));
        bin.Volume += volume;
        switch (direction)
        {
            case TzTradeDirection.Ask: bin.AskVolume += volume; break;
            case TzTradeDirection.Bid: bin.BidVolume += volume; break;
            default: bin.UnknownVolume += volume; break;
        }
        TouchBin(bin, time);
        AddToBucket(bin, time,
            direction == TzTradeDirection.Ask ? volume : 0m,
            direction == TzTradeDirection.Bid ? volume : 0m);
        bin.TradeCount += 1;
        session.TotalVolume += volume;
    }

    /// <summary>
    /// 回填用 bar 级聚合量注入同一 bin 状态（规格 §4.8 BarApprox 路径）：
    /// 首末成交时间记 barTime，形成时长/跨 bar 数按 barTime 的 M5 桶去重计。
    /// price 为该 bar 内某个价位（footprint 逐价位行），同样落入 1 点 bin。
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
        if (effectiveVolume <= 0m)
            return;
        SessionState? session = RegisterSession(sessionDate.Date);
        if (session is null)
            return;

        BinState bin = GetOrAddBin(session, BinLowOf(price));
        bin.Volume += effectiveVolume;
        bin.AskVolume += askVolume;
        bin.BidVolume += bidVolume;
        bin.UnknownVolume += unknownVolume;
        TouchBin(bin, barTime);
        AddToBucket(bin, barTime, askVolume, bidVolume);
        bin.TradeCount += ticks;
        session.TotalVolume += effectiveVolume;
    }

    /// <summary>
    /// M5 bar 收盘判定入口：session 切换注销 → 已成立区生命周期（回区/穿区）→
    /// 候选搜索 → 候选成立/穿越注销（新候选同 bar 可成立）。返回本 bar 事件列表。
    /// origin/fidelity 标注本 bar 新登记候选的来源；已登记区保留其登记时来源，
    /// 故回填候选在实时段成立时仍记 Backfill。
    /// </summary>
    public IReadOnlyList<TzZoneEvent> OnBarClose(TzBarInput bar, TzOrigin origin, string fidelity)
    {
        var events = new List<TzZoneEvent>();
        DateTime sessionDate = bar.SessionDate.Date;
        RegisterSession(sessionDate);

        ExpireOnSessionAdvance(bar, sessionDate, events);
        if (_lastBarSessionDate is null || sessionDate > _lastBarSessionDate.Value)
            _lastBarSessionDate = sessionDate;

        // 已成立区（含对照带）生命周期：回区计数、反应统计、穿远沿注销。
        // 跨 session 跳空穿远沿在此以新 session 首根 bar 收盘判定（规格 §4.5）。
        foreach (TrappedZone zone in _zones.ToList())
        {
            if (zone.TzState is TzState.Established or TzState.Retesting)
                ProcessEstablishedBar(zone, bar, events);
        }

        // 候选搜索（当前 session 聚合状态）。
        SearchCandidates(bar, sessionDate, origin, fidelity ?? string.Empty, events);

        // 候选成立 / 穿越注销（只处理当前 session 候选；更早 session 候选已在切换时注销）。
        foreach (TrappedZone zone in _zones.ToList())
        {
            if (zone.TzState == TzState.Candidate && zone.TzSessionDate == sessionDate)
                ProcessCandidateBar(zone, bar, events);
        }

        return events;
    }

    /// <summary>指定 session 的 bin 分布快照（按价升序）；该 session 已丢弃则返回空。</summary>
    public IReadOnlyList<TzBinSnapshot> GetBinSnapshot(DateTime sessionDate)
    {
        DateTime date = sessionDate.Date;
        if (!_sessions.TryGetValue(date, out SessionState? session))
            return Array.Empty<TzBinSnapshot>();

        return session.Bins
            .OrderBy(kv => kv.Key)
            .Select(kv => new TzBinSnapshot(
                date,
                kv.Key,
                kv.Value.Volume,
                kv.Value.AskVolume,
                kv.Value.BidVolume,
                kv.Value.UnknownVolume,
                kv.Value.FirstTradeTime,
                kv.Value.LastTradeTime,
                kv.Value.TradeCount))
            .ToList();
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

    // ================= session 管理 =================

    /// <summary>
    /// 登记 session 日期并维护“当前 + 前一”保留窗：只保留最近两个 session 的
    /// bin 状态，更早的丢弃。返回该 session 的聚合状态；若传入 session 早于保留窗
    /// 返回 null（数据忽略）。回填按时间顺序推进时先前一、后当前，均在窗内。
    /// </summary>
    private SessionState? RegisterSession(DateTime sessionDate)
    {
        if (!_knownSessions.Contains(sessionDate))
        {
            int idx = _knownSessions.BinarySearch(sessionDate);
            _knownSessions.Insert(idx < 0 ? ~idx : idx, sessionDate);
        }

        // 保留最近两个已知 session 的 bin 状态。
        var retained = new HashSet<DateTime>(_knownSessions.Skip(Math.Max(0, _knownSessions.Count - 2)));
        foreach (DateTime stale in _sessions.Keys.Where(d => !retained.Contains(d)).ToList())
            _sessions.Remove(stale);

        if (!retained.Contains(sessionDate))
            return null;
        if (!_sessions.TryGetValue(sessionDate, out SessionState? session))
        {
            session = new SessionState();
            _sessions[sessionDate] = session;
        }
        return session;
    }

    /// <summary>
    /// session 推进时的注销：更早 session 未成立候选 Expired（SessionEnded）；
    /// 已成立区有效期为成立 session + 下一 session，超出则 Expired（ValidityEnded）。
    /// 有效期判定优先于跳空穿远沿（区已过期时不再记 Invalidated）。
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
                int establishedIdx = _knownSessions.IndexOf(zone.TzSessionDate);
                if (establishedIdx >= 0 && currentIdx > establishedIdx + 1)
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
        // 远沿：Resistance 在上方，远沿为上沿，收盘向上穿出即穿越；
        // Support 在下方，远沿为下沿，收盘向下穿出即穿越。近沿侧出带为正常回区退出。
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
                // 收盘入带记一次回区。上一次 episode 的退出 bar 收盘在带外，
                // 已满足“先有 ≥1 根收盘在带外”才记下一次（规格 §4.5）。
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

        // 收盘在带外近沿侧。
        if (zone.InRetestEpisode)
        {
            AdvanceEpisodeReaction(zone, close);
            events.Add(MakeEpisodeExitEvent(zone, bar, crossedFarEdge: false));
            zone.InRetestEpisode = false;
            if (zone.PendingExhaustion)
            {
                // 第 3 次回区正常退出后转 Exhausted（episode 内不提前注销，
                // 保证第 3 次回区的反应统计完整；穿区则 Invalidated 优先）。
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
    /// 推进回区反应统计：入区后 12 根 M5 内（入区 bar 为第 0 根），收盘口径，
    /// 自入区收盘价起向代理反方向的最大移动。Resistance 反应方向向下，
    /// Support 向上。窗外 bar 不再更新（episode 可继续，统计冻结）。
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

    // ================= 候选搜索（规格 §4.1） =================

    private sealed record CandidateWindow(
        decimal Low,
        int Width,
        decimal BandVolume,
        decimal DensityRatio);

    private void SearchCandidates(
        TzBarInput bar, DateTime sessionDate, TzOrigin origin, string fidelity, List<TzZoneEvent> events)
    {
        if (!_sessions.TryGetValue(sessionDate, out SessionState? session) || session.TotalVolume <= 0m)
            return;

        var nonzeroBins = session.Bins.Where(kv => kv.Value.Volume > 0m).ToList();
        if (nonzeroBins.Count < MinValidBins)
            return; // 开盘初期样本不足，本 bar 不生成候选

        decimal p92 = Percentile92(nonzeroBins.Select(kv => kv.Value.Volume));
        if (p92 <= 0m)
            return;

        decimal minBin = nonzeroBins.Min(kv => kv.Key);
        decimal maxBin = nonzeroBins.Max(kv => kv.Key);
        decimal minBandVolume = session.TotalVolume * MinBandVolumeShare;

        var qualifying = new List<CandidateWindow>();
        for (int width = MinBandWidth; width <= MaxBandWidth; width++)
        {
            // 窗起点取能覆盖至少一个非零 bin 的整数点，且窗整体落在已成交价位跨度内。
            var starts = new HashSet<decimal>();
            foreach ((decimal binLow, _) in nonzeroBins)
            {
                for (int offset = 0; offset < width; offset++)
                {
                    decimal start = binLow - offset;
                    if (start >= minBin && start + width - 1m <= maxBin)
                        starts.Add(start);
                }
            }

            foreach (decimal start in starts)
            {
                decimal bandVolume = 0m;
                DateTime? first = null;
                DateTime? last = null;
                var m5Bars = new HashSet<DateTime>();
                for (int i = 0; i < width; i++)
                {
                    if (!session.Bins.TryGetValue(start + i, out BinState? bin) || bin.Volume <= 0m)
                        continue;
                    bandVolume += bin.Volume;
                    if (bin.FirstTradeTime is { } f && (first is null || f < first.Value)) first = f;
                    if (bin.LastTradeTime is { } l && (last is null || l > last.Value)) last = l;
                    m5Bars.UnionWith(bin.M5Bars);
                }

                decimal avgBinVolume = bandVolume / width;
                if (avgBinVolume < p92)
                    continue;
                if (bandVolume < minBandVolume)
                    continue;
                if (first is null || last is null ||
                    (last.Value - first.Value).TotalMinutes < FormationMinMinutes)
                    continue;
                if (m5Bars.Count < FormationMinM5Bars)
                    continue;

                qualifying.Add(new CandidateWindow(start, width, bandVolume, avgBinVolume / p92));
            }
        }

        // 非极大抑制：密度降序贪心保留，与已保留窗有任意重叠的窗丢弃。
        // 偏差说明：规格 §4.1.3 原文为重叠率 >50% 只保留最高者；但含单个
        // 极端 bin 的偏移窗（如主窗 [130,133] 旁的 [128,131]）重叠率仅 33%
        // 却同样达标，按 >50% 会同簇批量造近重复区且样本不独立，违背本条
        // 防滑动窗多重比较造区的意图，故收紧为任意重叠即抑制（一簇一区）。
        var kept = new List<CandidateWindow>();
        foreach (CandidateWindow window in qualifying
                     .OrderByDescending(w => w.DensityRatio)
                     .ThenByDescending(w => w.BandVolume)
                     .ThenByDescending(w => w.Width)
                     .ThenBy(w => w.Low))
        {
            bool suppressed = kept.Any(k =>
                OverlapRatio(window.Low, window.Low + window.Width, k.Low, k.Low + k.Width) > 0m);
            if (!suppressed)
                kept.Add(window);
        }

        foreach (CandidateWindow window in kept)
        {
            decimal low = window.Low;
            decimal high = window.Low + window.Width;

            // 同带（上下沿完全相同）已有活跃候选：只更新分量，不重复登记。
            TrappedZone? sameBand = _zones.FirstOrDefault(z =>
                z.TzState == TzState.Candidate && !z.TzIsControl &&
                z.TzSessionDate == sessionDate &&
                z.TzBandLow == low && z.TzBandHigh == high);
            if (sameBand is not null)
            {
                RefreshBandStats(sameBand, session, p92, bar);
                continue;
            }

            // 与已成立真实区有任意重叠不登记（成立区优先，规格 §4.1.6 的
            // >50% 同理收紧，理由同上）；与已有活跃候选重叠亦不登记，
            // 避免密度峰逐 bar 漂移批量造
            // 近重复候选（非极大抑制的跨 bar 延伸）。同 session 已注销的真实区
            // 同样阻挡：同一价格簇在一个 session 内只登记一次，防区注销后同带
            // 立即重登记、再注销的 churn 污染候选转化率；下一 session 可重新登记。
            // 对照带不阻挡候选生成。
            bool blocked = _zones.Any(z =>
                !z.TzIsControl &&
                (z.TzSessionDate == sessionDate ||
                 z.TzState is TzState.Established or TzState.Retesting) &&
                OverlapRatio(low, high, z.TzBandLow, z.TzBandHigh) > 0m);
            if (blocked)
                continue;

            var zone = new TrappedZone
            {
                TzZoneId = NextZoneId(sessionDate),
                TzSessionDate = sessionDate,
                TzSymbol = _symbol,
                TzKind = TzKind.Pending,
                TzBandLow = low,
                TzBandHigh = high,
                TzBandWidthPoints = window.Width,
                TzCandidateTime = bar.Time,
                TzCandidateBar = bar.Bar,
                TzState = TzState.Candidate,
                TzOrigin = origin,
                TzBackfillFidelity = fidelity,
                ApproachSide = bar.Close < low ? -1 : bar.Close > high ? 1 : 0,
            };
            RefreshBandStats(zone, session, p92, bar);
            _zones.Add(zone);
            events.Add(MakeEvent(zone, "CandidateCreated", bar, null, 0m, false, 0));
        }
    }

    // ================= 候选成立 / 穿越注销（规格 §4.2） =================

    private void ProcessCandidateBar(TrappedZone zone, TzBarInput bar, List<TzZoneEvent> events)
    {
        if (!_sessions.TryGetValue(zone.TzSessionDate, out SessionState? session))
            return;

        // 带内量为 session 累计至判定 bar（规格 §4.2 初始口径），每 bar 刷新分量。
        decimal p92 = CurrentP92(session);
        RefreshBandStats(zone, session, p92, bar);

        decimal close = bar.Close;

        // 收盘穿越带体至另一侧（相对候选登记时/首次离开时价格所在侧）→ Expired。
        // 登记时价格在带内则以首次收盘离开的一侧为参照侧。
        if ((zone.ApproachSide < 0 && close > zone.TzBandHigh) ||
            (zone.ApproachSide > 0 && close < zone.TzBandLow))
        {
            CloseZone(zone, TzState.Expired, "CrossedBand", bar);
            events.Add(MakeEvent(zone, "Expired", bar, null, 0m, false, 0));
            return;
        }
        if (zone.ApproachSide == 0)
            zone.ApproachSide = close < zone.TzBandLow ? -1 : close > zone.TzBandHigh ? 1 : 0;

        // 套牢确认三条件：离开距离、方向与带内后段主导 delta 相反、后段主导强度 ≥ 8%（2.31）。
        if (zone.TzDeltaRatio < MinDeltaRatio || zone.TzNetDeltaLate == 0m)
            return;

        TzKind kind;
        decimal departure;
        if (zone.TzNetDeltaLate > 0m && close < zone.TzBandLow)
        {
            kind = TzKind.Resistance; // 后段主动买入主导、价格向下离开
            departure = zone.TzBandLow - close;
        }
        else if (zone.TzNetDeltaLate < 0m && close > zone.TzBandHigh)
        {
            kind = TzKind.Support; // 后段主动卖出主导、价格向上离开
            departure = close - zone.TzBandHigh;
        }
        else
        {
            return;
        }

        decimal threshold = Math.Max(
            DepartureBandWidths * zone.TzBandWidthPoints,
            DepartureAtrMultiple * bar.Atr14);
        if (departure < threshold)
            return;

        // 成立：冻结边界与分量（此后 RefreshBandStats 不再作用于本区）。
        zone.TzKind = kind;
        zone.TzState = TzState.Established;
        zone.TzEstablishedTime = bar.Time;
        zone.TzEstablishedBar = bar.Bar;
        SetDeparture(zone, departure, bar.Atr14);
        events.Add(MakeEvent(zone, "Established", bar, null, 0m, false, 0));

        // 成立时同步生成随机对照带（规格 §6），按同一生命周期记录。
        TrappedZone? control = TryCreateControl(zone, session, p92, bar);
        if (control is not null)
        {
            _zones.Add(control);
            events.Add(MakeEvent(control, "Established", bar, null, 0m, false, 0));
        }
    }

    // ================= 随机对照组（规格 §6） =================

    /// <summary>
    /// 同 session、同带宽、同侧、距成立收盘价距离偏差 ≤ 20% 的整数点对齐带中，
    /// 以确定性种子（区 ID 哈希，含 symbol/session 上下文防跨 session 同 ID 撞种子）
    /// 随机取一带。排除与任一已成立真实区（及活跃对照带）重叠 &gt; 50% 者，
    /// 排除带平均 bin 量 ≥ 92 分位的密集带。无合格带时不生成对照（不放宽匹配条件）。
    /// </summary>
    private TrappedZone? TryCreateControl(TrappedZone real, SessionState session, decimal p92, TzBarInput bar)
    {
        decimal width = real.TzBandWidthPoints;
        decimal distance = real.TzDeparturePoints;
        if (distance <= 0m)
            return null;

        decimal minDistance = distance * (1m - ControlDistanceTolerance);
        decimal maxDistance = distance * (1m + ControlDistanceTolerance);

        // 候选带下沿的整数点范围（同侧约束已含在距离定义里）。
        decimal lowMin, lowMax;
        if (real.TzKind == TzKind.Resistance)
        {
            // 对照带在价格上方：Low = Close + d'，d' ∈ [0.8d, 1.2d]
            lowMin = bar.Close + minDistance;
            lowMax = bar.Close + maxDistance;
        }
        else
        {
            // 对照带在价格下方：High = Close − d'，Low = High − width
            lowMin = bar.Close - maxDistance - width;
            lowMax = bar.Close - minDistance - width;
        }

        var eligible = new List<decimal>();
        for (decimal low = Math.Ceiling(lowMin); low <= Math.Floor(lowMax); low += 1m)
        {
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

            // 密集带排除：带平均 bin 量 ≥ 当日 92 分位者不作对照（须为非密集带）。
            if (p92 > 0m && BandVolume(session, low, width) / width >= p92)
                continue;

            eligible.Add(low);
        }

        if (eligible.Count == 0)
            return null;

        ulong seed = Fnv1a64($"{_symbol}|{real.TzSessionDate:yyyy-MM-dd}|{real.TzZoneId}");
        ulong draw = SplitMix64(seed);
        decimal chosenLow = eligible[(int)(draw % (ulong)eligible.Count)];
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
            TzCandidateTime = bar.Time,
            TzCandidateBar = bar.Bar,
            TzEstablishedTime = bar.Time,
            TzEstablishedBar = bar.Bar,
            TzState = TzState.Established,
            TzIsControl = true,
            TzControlOfZoneId = real.TzZoneId,
            TzControlSeed = $"0x{seed:X16}",
            TzOrigin = real.TzOrigin,
            TzBackfillFidelity = real.TzBackfillFidelity,
        };
        RefreshBandStats(control, session, p92, bar);
        SetDeparture(control, chosenDistance, bar.Atr14);
        return control;
    }

    // ================= 分量刷新与工具 =================

    /// <summary>
    /// 按 session 累计口径刷新带分量（量、方向量、delta、密度、等级、暂定离开距离）。
    /// 只作用于 Candidate 与刚生成的对照带；成立区调用前已冻结，不再刷新。
    /// </summary>
    private static void RefreshBandStats(TrappedZone zone, SessionState session, decimal p92, TzBarInput bar)
    {
        decimal volume = 0m, ask = 0m, bid = 0m, unknown = 0m;
        for (decimal p = zone.TzBandLow; p < zone.TzBandHigh; p += 1m)
        {
            if (!session.Bins.TryGetValue(p, out BinState? bin))
                continue;
            volume += bin.Volume;
            ask += bin.AskVolume;
            bid += bin.BidVolume;
            unknown += bin.UnknownVolume;
        }

        zone.TzBandVolume = volume;
        zone.TzBandAskVolume = ask;
        zone.TzBandBidVolume = bid;
        zone.TzBandUnknownVolume = unknown;
        zone.TzNetDelta = ask - bid;
        decimal deltaDenominator = ask + bid;
        zone.TzDeltaRatioFull = deltaDenominator > 0m ? Math.Abs(zone.TzNetDelta) / deltaDenominator : 0m;

        // 后段口径（2.31）：带内各 bin 的 M5 桶 Ask/Bid 按桶时刻聚合，
        // 自新向旧累积至达全程 Ask+Bid 的 50%（跨界桶整桶计入），
        // 该切片的净 delta 与占比即 TzNetDeltaLate / TzDeltaRatio。
        // 候选登记后新增成交自然落在最新桶、优先进入后段切片，
        // 等价于“形成期后段”而无需单独基线快照，且回填重演口径一致。
        decimal lateAsk = 0m, lateBid = 0m;
        if (deltaDenominator > 0m)
        {
            var byBucket = new Dictionary<DateTime, decimal[]>();
            for (decimal p = zone.TzBandLow; p < zone.TzBandHigh; p += 1m)
            {
                if (!session.Bins.TryGetValue(p, out BinState? bin))
                    continue;
                foreach (KeyValuePair<DateTime, decimal[]> kv in bin.Buckets)
                {
                    if (!byBucket.TryGetValue(kv.Key, out decimal[]? agg))
                    {
                        agg = new decimal[2];
                        byBucket[kv.Key] = agg;
                    }
                    agg[0] += kv.Value[0];
                    agg[1] += kv.Value[1];
                }
            }
            decimal lateTarget = deltaDenominator * LateDeltaVolumeShare;
            foreach (KeyValuePair<DateTime, decimal[]> kv in byBucket.OrderByDescending(x => x.Key))
            {
                lateAsk += kv.Value[0];
                lateBid += kv.Value[1];
                if (lateAsk + lateBid >= lateTarget)
                    break;
            }
        }
        zone.TzNetDeltaLate = lateAsk - lateBid;
        decimal lateDenominator = lateAsk + lateBid;
        zone.TzDeltaRatio = lateDenominator > 0m ? Math.Abs(zone.TzNetDeltaLate) / lateDenominator : 0m;
        zone.TzUnknownShare = volume > 0m ? unknown / volume : 0m;
        zone.TzP92BinVolume = p92;
        zone.TzDensityRatio = p92 > 0m && zone.TzBandWidthPoints > 0m
            ? volume / zone.TzBandWidthPoints / p92
            : 0m;
        zone.TrappedZoneScore = zone.TzDensityRatio;
        zone.TzGrade = zone.TzDensityRatio >= GradeADensity ? "A" : "B";
        zone.TzAtr14M5 = bar.Atr14;

        // 暂定离开距离（按后段主导 delta 方向判定离开侧，未离开记 0）；
        // 成立时由 SetDeparture 以成立口径覆盖并冻结。
        decimal departure = 0m;
        if (zone.TzNetDeltaLate > 0m && bar.Close < zone.TzBandLow)
            departure = zone.TzBandLow - bar.Close;
        else if (zone.TzNetDeltaLate < 0m && bar.Close > zone.TzBandHigh)
            departure = bar.Close - zone.TzBandHigh;
        SetDeparture(zone, departure, bar.Atr14);
    }

    private static void SetDeparture(TrappedZone zone, decimal departurePoints, decimal atr14)
    {
        zone.TzDeparturePoints = departurePoints;
        zone.TzDepartureBandWidths = zone.TzBandWidthPoints > 0m
            ? departurePoints / zone.TzBandWidthPoints
            : 0m;
        zone.TzDepartureAtrMultiple = atr14 > 0m ? departurePoints / atr14 : 0m;
        zone.TzAtr14M5 = atr14;
    }

    private static decimal BandVolume(SessionState session, decimal low, decimal width)
    {
        decimal volume = 0m;
        for (decimal p = low; p < low + width; p += 1m)
        {
            if (session.Bins.TryGetValue(p, out BinState? bin))
                volume += bin.Volume;
        }
        return volume;
    }

    private static decimal CurrentP92(SessionState session)
    {
        var volumes = session.Bins.Values.Where(b => b.Volume > 0m).Select(b => b.Volume).ToList();
        return volumes.Count == 0 ? 0m : Percentile92(volumes);
    }

    /// <summary>92 分位（nearest-rank：升序后取 ceil(0.92n) 位），分母只含非零 bin。2.31 起由 90 升 92。</summary>
    private static decimal Percentile92(IEnumerable<decimal> volumes)
    {
        var sorted = volumes.OrderBy(v => v).ToList();
        if (sorted.Count == 0)
            return 0m;
        int rank = (int)Math.Ceiling(0.92 * sorted.Count);
        return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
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
        return $"TZ-{seq}";
    }

    private static void CloseZone(TrappedZone zone, TzState state, string reason, TzBarInput bar)
    {
        zone.TzState = state;
        zone.TzClosedTime = bar.Time;
        zone.TzCloseReason = reason;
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
    /// 时段分层（规格 §7.2）：按 UTC 小时粗分，不处理夏令时切换的 1 小时漂移，
    /// 仅作日志分层标签。美股开盘 09:30 ET ≈ 13:30/14:30 UTC，收盘 16:00 ET
    /// ≈ 20:00/21:00 UTC，Globex 重开 18:00 ET ≈ 22:00/23:00 UTC。
    /// </summary>
    private static string SessionPhaseOf(DateTime timeUtc) => timeUtc.Hour switch
    {
        >= 13 and < 16 => "Open",
        >= 16 and < 19 => "Midday",
        >= 19 and < 21 => "Close",
        >= 21 or < 1 => "Evening",
        >= 1 and < 8 => "Asia",
        _ => "EuropePreOpen",
    };

    private static decimal BinLowOf(decimal price) => Math.Floor(price);

    private static BinState GetOrAddBin(SessionState session, decimal binLow)
    {
        if (!session.Bins.TryGetValue(binLow, out BinState? bin))
        {
            bin = new BinState();
            session.Bins[binLow] = bin;
        }
        return bin;
    }

    private static void AddToBucket(BinState bin, DateTime time, decimal askVolume, decimal bidVolume)
    {
        if (askVolume <= 0m && bidVolume <= 0m)
            return;
        DateTime bucket = FloorToM5(time);
        if (!bin.Buckets.TryGetValue(bucket, out decimal[]? agg))
        {
            agg = new decimal[2];
            bin.Buckets[bucket] = agg;
        }
        agg[0] += askVolume;
        agg[1] += bidVolume;
    }

    private static void TouchBin(BinState bin, DateTime time)
    {
        if (bin.FirstTradeTime is null || time < bin.FirstTradeTime.Value)
            bin.FirstTradeTime = time;
        if (bin.LastTradeTime is null || time > bin.LastTradeTime.Value)
            bin.LastTradeTime = time;
        bin.M5Bars.Add(FloorToM5(time));
    }

    private static DateTime FloorToM5(DateTime time)
    {
        long bucketTicks = 5L * TimeSpan.TicksPerMinute;
        return new DateTime(time.Ticks - time.Ticks % bucketTicks, time.Kind);
    }

    /// <summary>FNV-1a 64 位哈希，对照组确定性种子（规格 §6：区 ID 哈希）。</summary>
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
