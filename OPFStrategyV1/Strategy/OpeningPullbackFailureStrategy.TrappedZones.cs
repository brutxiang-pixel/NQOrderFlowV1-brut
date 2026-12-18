using ATAS.Indicators;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;
using OPFStrategyV1.Core.MarketData;
using OPFStrategyV1.Core.Versions;
using OPFStrategyV1.Zones;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text;

namespace OPFStrategyV1.Strategy;

// 显著区 V2 集成层（2026-12-14 Qian 拍板；2.33 起候选来源为单根 M5 量/delta
// 事件，替代 2.30–2.32 的 session 累计密度找区，旧 trapped_* 日志封存不动；
// 2.34 增 MES、吸收标签（盘中预提示 + 收盘确认）、衰竭标签（收盘确认）；
// 2.36 相对量能地板 + 门槛校准 + 吸收位置门 + 标签改版（两字/颜色/顶底位置/tooltip）；
// 2.37 吸收方向按物理语义翻转（Buy 贴高红/见顶，Sell 贴低绿/见底，Qian 确认）；
// 2.38 吸收改努力-结果背离定义 + 区聚合绘制（同方向重叠区合并区域/孤立窄带画线，
// 对照带只记录不绘制）+ 已关闭区登记冷却 24 根（引擎内）；
// 2.39 候选区象限着色虚线 + 区门槛校准 + 衰竭上限放宽一档；
// 2.40 新增「高潮」标签（双边巨量对轰 delta 近平衡的反转极值）+ 衰竭波幅
// 上限 0.5→0.8 ATR + 失效/过期区默认全画（灰色淡线至关闭 bar，标签带 ✗）；
// 2.41 显著区覆盖扩围（Qian 确认 1–4）：回填默认 2→5 session、候选过期
// 48→96 根、已成立区有效期形成 session + 后 2 个 session、失效/过期区
// 灰色淡线画满全宽至右缘（像手工历史线，标签仍带 ✗）；
// 2.42 LVP 蒸馏提案 1/2/4/5/6/7（Qian 确认，提案 3 离线重判不动门槛）：
// 前高前低结构位细线 + 共振★、吸收启动 ▶、衰竭序列标签、4H/1H 背景字段
// 只记录、动能突破/被套延续标签、区强度三档星级。判定全在引擎，本层记录+绘制；
// 2.43 显示精简（Qian 确认：图上太噪）：默认只画重要区（共振/★★+/已确立且
// 回踩过，TzShowOnlyImportant 默认开）、失效/过期/耗尽区默认不画
// （TzDrawExpired 默认关）、结构位线只画与已画区共振者。纯绘制过滤
// （TzZoneDisplayFilter），记录/门槛/信号零改动，隐藏区照常全记。
// 2.44 显示放宽（Qian 确认：2.43 过严图上近空）：已确立区全画（不限强度/
// 共振/回踩），候选仍需共振或 ★★+；失效区与结构线口径不变。
// 2.45 显示分层（Qian 确认）：多数区终失效（ES 10/12、NQ 12/14），
// 2.42 噪音源于失效灰区全宽、藏之则图空。改分层：已确立实线至右缘、
// 候选虚线淡色全画、失效/过期/耗尽淡灰截断至关闭 bar（TzDrawExpired
// 默认开）、结构线全画极淡共振稍亮。TzShowOnlyImportant 关=2.42 画法。
// 2.46 显示定版（Qian 确认）：失效/过期/耗尽不画（TzDrawExpired 默认关
// 回来）；已确立实线 + 候选虚线淡色全画；结构线只画现价上下各最近
// 4 条骨架（swing 突出度 ≥1 ATR 或 session 极值，同侧 0.25 ATR 去重，
// 共振稍亮），随现价重选。每图约 8–12 条，恒定量级。
// 2.47 结构线三级星标 + 紫色发财线（初版误作 MA60）；2.48 星标字体/
// 位置修复；2.49 发财线改关键位紫横线；2.50 发财线只一条 + 骨架
// 上下各 2；2.51 发财线定版=本 session 最重要结构位、非发财线不加粗。
// 2.52 标签归属（Qian 确认）：信号标签居中于所属 bar + 竖引线连极值，
// 相邻同侧标签错开。以上 2.47–2.52 均为纯绘制，记录/信号零改动。
// 2.75 标签显示过滤（Qian 确认）：参数面板 TzLabelFilter 可选
// 1星及以上/2星及以上（默认）/3星/所有指标；突破/延续视为 2 星级。
// 纯绘制过滤（DrawTzBarLabels 内），判定/阈值/日志零改动，隐藏照常全记。
// 2.77 准确性第二批（record-only）：bar_stats schema v9 尾部追加吸收后
// 1–3 根过程、关键位三件套（POC/价值区边缘/低量缺口，成交量分布暂定
// 口径待 Qian 定）分层、假突破三特征计数共 32 列；信号/阈值/显示零改动，
// 事件日志（sig_zone_events）结构不变。判定全在引擎，本层只落行。
//
// 硬边界（§1.2）：本文件只做聚合喂数 + 记录 + 历史回填 + 绘制。
// 不读、不写任何路径的下单/止盈/止损/门禁状态，不进入任何评分；
// 全部入口 try/catch 全捕获隔离，异常只计数 + 写日志，绝不穿透执行链。
// 开关 EnableTrappedZoneRecording 关闭时零行为（Initialize/Record/Update/Draw 直接返回）。
//
// 判定引擎在 OPFStrategyV1.Zones.TrappedZoneEngine（独立实现），本层只按契约调用：
// 逐笔 AddTrade、回填逐价位 AddBarLevel、M5 收盘 OnBarClose、每 bar 统计 LastBarStats。
// 带内净主动成交方向是套牢库存的代理变量，不是库存实测（规格代理变量声明）。
// 2.75 标签显示过滤（Qian 确认：收敛显示，参数面板可选，默认二星及以上）。
// 纯绘制过滤：信号判定/阈值/日志记录零改动，隐藏标签照常全记。
// 突破/延续视为 2 星级：一星及以上/二星及以上/所有指标显示，三星档不显示。
// 成员名用中文保证 ATAS 参数面板下拉直接显示中文（Description 为同义标注）。
public enum TzLabelDisplayFilter
{
    [Description("1星及以上")]
    一星及以上 = 1,
    [Description("2星及以上")]
    二星及以上 = 2,
    [Description("3星")]
    三星 = 3,
    [Description("所有指标")]
    所有指标 = 0,
}

public sealed partial class OpeningPullbackFailureStrategy
{
    private const int TzSchemaVersion = 10; // 2.92 v10尾部追加关键位/发财线/累积区列+rejects日志 // 2.77：bar_stats 尾部追加吸收过程/关键位三件套分层/假突破三特征 32 列（record-only；表头迁移见 EnsureTzCsvHeaders，旧行缺列读空）
    private const int TzMaxBackfillSessions = 10;
    private const int TzBackfillScanBarCap = 10000;
    private const int TzBackfillAtrSeedBars = 20;
    private const int TzBarApproxBinCap = 1000;
    private const int TzDedupSweepThreshold = 16384;

    // 双入口去重窗口（墙钟）。E1 实证（双入口对账）后可调：若实证表明批量回调
    // 相对单笔回调的到达延迟系统性超过此窗，应放大；若实证表明只有一个入口投递，
    // 本机制退化为纯登记 + 过期清理，不产生跳过。
    private static readonly TimeSpan TzDedupWindow = TimeSpan.FromSeconds(2);

    private readonly object _tzLock = new();
    private TrappedZoneEngine? _tzEngine;
    private string _tzLogDirectory = string.Empty;
    private string _tzSymbol = string.Empty;
    private string _tzRunId = string.Empty;
    private bool _tzInitializeAttempted;
    private bool _tzFlushed;
    private DateTime? _tzLiveSession;
    private int _tzLastBackfillBar = -1;
    private int _tzLastLiveBar = -1;
    private DateTime? _tzBackfillTradeCutoff;
    private long _tzTradeCount;
    private long _tzDedupSkipped;
    private long _tzBackfillOverlapSkipped;
    private long _tzErrorCount;
    private long _tzSessionCacheMinute = long.MinValue;
    private DateTime _tzSessionCacheValue;

    // 双入口去重多重集：指纹 -> 该入口已登记、尚未被另一入口同指纹消费的到期时刻队列。
    // 同指纹合法重复成交靠多重集计数区分：单笔入口到达 N 次登记 N 个令牌，
    // 批量入口同指纹到达逐个消费令牌并跳过，消费完后多出的到达按新成交计数。
    private readonly Dictionary<TzTradeFingerprint, Queue<DateTime>> _tzDedupSingle = new();
    private readonly Dictionary<TzTradeFingerprint, Queue<DateTime>> _tzDedupBatch = new();
    private readonly Dictionary<(DateTime Session, string ZoneId), int> _tzClosedBarByZone = new();

    // 2.34 吸收/衰竭收盘确认标签（回填 + 实时收盘时登记，绘图用；上限最近 600 根）。
    // 2.36：吸收只登记过位置门者；带高低价（顶底贴位绘制）与 tooltip 明细
    // （强侧倍数/delta 比率/总量/极值距离 ATR）。
    private sealed record TzBarLabel(
        int Bar, decimal High, decimal Low, string Absorption, string Exhaustion,
        decimal StrongMultiple, decimal DeltaRatio, decimal TotalVolume,
        decimal ExtremeDistanceAtr,
        // 2.40 高潮：方向 Top/Bottom/空串 + 总量倍数（tooltip）+ 极值距离 ATR。
        string Climax, decimal TotalMultiple12, decimal ClimaxExtremeDistanceAtr,
        // 2.42：吸收启动（启动确认后回填本标签，绘 ▶ 加深色）、衰竭序列方向、
        // 动能突破/被套延续方向（Up/Down/空串）。
        bool AbsorptionLaunched, string ExhaustionSeq, string Breakout, string Continuation,
        // 2.72 反转强度分级：时段（美盘降权）+ Regime（强吸收判定）。
        string Phase, string RegimeState);
    private readonly List<TzBarLabel> _tzBarLabels = new();
    private const int TzBarLabelCap = 600;
    // 吸收盘中预提示当前状态（逐笔评估更新，条件破裂即清；只绘图不落事件日志）。
    // 2.36 带方向；2.37 物理语义：Buy 画形成中 bar 高点上方，Sell 画低点下方。
    private DateTime? _tzPreAlertBucket;
    private string _tzPreAlertDirection = string.Empty;
    private decimal _tzLastAtr14; // 最近已收盘 bar 的 ATR14，盘中预提示位移门槛用

    private readonly record struct TzTradeFingerprint(DateTime Time, decimal Price, decimal Volume, TzTradeDirection Direction);

    // 2.38 聚合绘制项：Label 非空时覆盖默认标签（合并簇 "SZ×N 象限 方向 状态"）；
    // DrawAsLine=true 时孤立窄带画 POC 线而非区域；Tooltip 非空时悬停标签显示
    // （合并簇成员清单）。ZoneId 为簇内首成员 id（标签错位字典键）。
    private sealed record TzDrawItem(
        string ZoneId, TzKind Kind, TzState State, decimal BandLow, decimal BandHigh,
        int FormationBar, int? ClosedBar, int RetestCount, string Quadrant, decimal Atr14,
        string Label = "", decimal PocPrice = 0m, bool DrawAsLine = false, string Tooltip = "",
        // 2.42 强度分：星级串 + 档位（1 弱淡化 / 3 强加粗）+ 共振标记。
        string Stars = "", int StrengthTier = 2, bool Resonance = false, bool RetainedClosed = false);

    // ------------------------------------------------------------------ 入口

    // OnStarted 中 _snapshot 已建后调用；含历史回填（§4.8）。
    private void InitializeTrappedZones()
    {
        if (!EnableTrappedZoneRecording)
            return;

        try
        {
            lock (_tzLock)
            {
                _tzInitializeAttempted = true;
                _tzFlushed = false;
                _tzLiveSession = null;
                _tzLastBackfillBar = -1;
                _tzLastLiveBar = -1;
                _tzBackfillTradeCutoff = null;
                _tzTradeCount = 0;
                _tzDedupSkipped = 0;
                _tzBackfillOverlapSkipped = 0;
                _tzErrorCount = 0;
                _tzSessionCacheMinute = long.MinValue;
                _tzDedupSingle.Clear();
                _tzDedupBatch.Clear();
                _tzClosedBarByZone.Clear();
                _tzBarLabels.Clear();
                _tzPreAlertBucket = null;
                _tzPreAlertDirection = string.Empty;
                _tzLastAtr14 = 0m;

                var symbol = _snapshot?.InstrumentProfile.Instrument;
                if (string.IsNullOrWhiteSpace(symbol))
                    symbol = Security?.Code ?? "UNKNOWN";
                _tzSymbol = symbol;
                // 运行批次号：重启追加同文件时靠 TzRunId 去重，格式 yyyyMMddHHmmss-短随机（UTC）。
                _tzRunId = $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..21];
                _tzLogDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    StrategyVersions.PlatformDataDirectory, "StrategyLogs", "OPFStrategyV1");
                Directory.CreateDirectory(_tzLogDirectory);

                // 分品种参数按根代码匹配（ES/MES/NQ/MNQ/GC；MGC 不含）。
                // 未知品种禁用记录并写一行 info，不猜参数。
                var instrumentParams = TzInstrumentParams.ForSymbol(symbol, out var root);
                if (instrumentParams is null)
                {
                    _tzEngine = null;
                    TzLogInfo($"INIT disabled unknownInstrument symbol={symbol} root={root} version={StrategyVersions.TzDisplayVersion}");
                    return;
                }
                // 2.34 修复 2.33 严重 bug：重写初始化时漏了引擎实例化，
                // 2.33 部署后记录层恒为空转（回填跳过、实时判定恒返回）。
                _tzEngine = new TrappedZoneEngine(symbol, instrumentParams);
                EnsureTzCsvHeaders();
                BackfillTrappedZones();
                TzLogInfo($"INIT version={StrategyVersions.TzDisplayVersion} root={root}");
            }
        }
        catch (Exception ex)
        {
            // 初始化失败降级为无 TrappedZone 启动，不阻塞策略与交易（§4.8）。
            _tzEngine = null;
            TzHandleError("Initialize", ex);
        }
    }

    // OnNewTrade 与 OnNewTrades 双入口都调（§3.2：批量回调不进现有 footprint 聚合，
    // 聚合入口必须双挂，防 Replay 批量投递时静默缺数据）。
    private void RecordTrappedZoneTrade(MarketDataArg trade, bool fromBatch)
    {
        if (!EnableTrappedZoneRecording || _tzEngine is null || trade is null)
            return;
        if (trade.Price <= 0m || trade.Volume <= 0m)
            return;

        try
        {
            lock (_tzLock)
            {
                if (_tzEngine is null)
                    return;

                // 回填已用 bar 级价位量覆盖到最后一根回填 bar 收盘为止；
                // 更早时刻的逐笔若再喂入会与回填量双计，直接跳过。
                if (_tzBackfillTradeCutoff.HasValue && trade.Time < _tzBackfillTradeCutoff.Value)
                {
                    _tzBackfillOverlapSkipped++;
                    return;
                }

                var direction = trade.Direction == ATAS.Indicators.TradeDirection.Buy
                    ? TzTradeDirection.Ask
                    : trade.Direction == ATAS.Indicators.TradeDirection.Sell
                        ? TzTradeDirection.Bid
                        : TzTradeDirection.Unknown;

                var fingerprint = new TzTradeFingerprint(trade.Time, trade.Price, trade.Volume, direction);
                if (IsTzDuplicateDelivery(fingerprint, fromBatch))
                {
                    _tzDedupSkipped++;
                    return;
                }

                var session = TzSessionOf(trade.Time);
                _tzEngine.AddTrade(session, trade.Time, trade.Price, trade.Volume, direction);
                _tzTradeCount++;

                // 吸收盘中预提示：逐笔评估（引擎内基准按桶缓存，O(1)）；
                // 条件破裂即清状态，绘图层据此消失。预提示不落事件日志，
                // 触发与 pace 峰值由引擎记入本桶、收盘写入 bar_stats。
                var preAlert = _tzEngine.EvaluateIntrabarAbsorption(session, trade.Time, trade.Price, _tzLastAtr14);
                _tzPreAlertBucket = preAlert.Active ? preAlert.Bucket : null;
                _tzPreAlertDirection = preAlert.Active ? preAlert.Direction : string.Empty;
            }
        }
        catch (Exception ex)
        {
            TzHandleError("RecordTrade", ex);
        }
    }

    // ProcessClosedBar 中调用：全部判定锁定 M5 bar 收盘（§4.4）。
    private void UpdateTrappedZonesOnClosedBar(OpfCandle candle)
    {
        if (!EnableTrappedZoneRecording || candle is null)
            return;

        try
        {
            // 运行中途才打开开关时懒初始化（回填到当前已收盘 bar 为止，
            // 本 bar 已被回填重演，下面的 bar 守卫会跳过它，下一根起实时判定）。
            if (_tzEngine is null && !_tzInitializeAttempted)
                InitializeTrappedZones();
            if (_tzEngine is null)
                return;

            lock (_tzLock)
            {
                if (_tzEngine is null)
                    return;

                var session = GlobexTradingDayKey(candle.Time);

                // 回填已重演过的 bar 不再实时判定（启动时最后一根已收盘 bar
                // 会经 ProcessClosedBar 再走一遍，防同 bar 双判定）。
                if (candle.Bar <= _tzLastBackfillBar || candle.Bar <= _tzLastLiveBar)
                {
                    _tzLiveSession = session;
                    return;
                }
                _tzLastLiveBar = candle.Bar;

                _tzLiveSession = session;

                // ProcessClosedBar 中 _recentCandles 尚未追加当前 bar，
                // CalculateAtr14(candle) 内部 concat 当前 bar，口径为含当前 bar 的 M5 ATR14（§4.3）。
                var atr14 = CalculateAtr14(candle);
                _tzLastAtr14 = atr14;
                _tzPreAlertBucket = null;
                _tzPreAlertDirection = string.Empty;
                var events = _tzEngine.OnBarClose(
                    new TzBarInput(candle.Bar, candle.Time, candle.Open, candle.High, candle.Low, candle.Close, atr14, session),
                    TzOrigin.Live, "Tick");
                WriteTzBarStats(TzOrigin.Live, "Tick");
                WriteTzEvents(events, candle.Bar, candle.Time);
            }
        }
        catch (Exception ex)
        {
            TzHandleError("UpdateOnClosedBar", ex);
        }
    }

    // OnRender 中调用：只读记录层状态绘制（§4.9），异常隔离不影响记录与交易。
    private void DrawTrappedZones(RenderContext context)
    {
        if (!EnableTrappedZoneRecording || !ShowTrappedZones || _tzEngine is null || ChartInfo is null)
            return;

        try
        {
            List<TzDrawItem> items;
            IReadOnlyList<TzStructuralLevel> structuralLevels;
            List<(decimal BandLow, decimal BandHigh, decimal Atr14)> drawnZoneBands;
            List<TzBarLabel> labels;
            DateTime? preAlertBucket;
            string preAlertDirection;
            lock (_tzLock)
            {
                if (_tzEngine is null)
                    return;
                labels = _tzBarLabels.ToList();
                preAlertBucket = _tzPreAlertBucket;
                preAlertDirection = _tzPreAlertDirection;
                // 2.38 聚合绘制（Qian 确认 B）：对照带只记录不绘制（此前已过滤）；
                // 活跃已确立真实区按方向聚类（TzZoneAggregation），多成员簇合并为
                // 并集区域，单成员窄带（带宽 ≤ 品种带宽下限）画 POC 线、宽带画区域；
                // 候选逐个画；2.46 定版（Qian 确认）：TzShowOnlyImportant 默认开，
                // 已确立实线、候选虚线淡色全画，关闭区不画（TzDrawExpired
                // 默认关）。引擎/日志口径不变，记录照常全记。
                items = new List<TzDrawItem>();
                structuralLevels = _tzEngine.StructuralLevels;
                var lineWidthThreshold = _tzEngine.Params.BandWidthMin;
                // 已画区带清单（2.46：结构骨架线共振者稍亮）。
                var drawnBands = new List<(decimal BandLow, decimal BandHigh, decimal Atr14)>();
                foreach (var cluster in TzZoneAggregation.Cluster(_tzEngine.Zones))
                {
                    if (cluster.Count == 1)
                    {
                        var z = cluster[0];
                        var resonance = _tzEngine.IsResonant(z);
                        var tier = TzZoneStrength.Tier(
                            TzZoneStrength.Strength(z.TzVolumeMultiple, resonance, 1));
                        if (!TzZoneDisplayFilter.ShouldDraw(resonance, tier, z.TzState,
                                z.TzRetestCount, TzShowOnlyImportant, TzDrawExpired))
                            continue;
                        drawnBands.Add((z.TzBandLow, z.TzBandHigh, z.TzAtr14M5));
                        items.Add(new TzDrawItem(
                            z.TzZoneId, z.TzKind, z.TzState, z.TzBandLow, z.TzBandHigh, z.TzFormationBar,
                            null, z.TzRetestCount, z.TzQuadrant, z.TzAtr14M5,
                            PocPrice: z.TzPocPrice,
                            DrawAsLine: z.TzBandWidthPoints <= lineWidthThreshold,
                            Stars: TzZoneStrength.Stars(tier), StrengthTier: tier,
                            Resonance: resonance));
                        continue;
                    }
                    var strongest = cluster.OrderByDescending(z => z.TzVolumeMultiple).First();
                    var kindLetter = cluster[0].TzKind == TzKind.Resistance ? "R" : "S";
                    var state = cluster.Any(z => z.TzState == TzState.Retesting)
                        ? TzState.Retesting : TzState.Established;
                    var maxRetest = cluster.Max(z => z.TzRetestCount);
                    var clusterResonance = cluster.Any(z => _tzEngine.IsResonant(z));
                    var clusterTier = TzZoneStrength.Tier(TzZoneStrength.Strength(
                        strongest.TzVolumeMultiple, clusterResonance, cluster.Count));
                    if (!TzZoneDisplayFilter.ShouldDraw(clusterResonance, clusterTier, state,
                            maxRetest, TzShowOnlyImportant, TzDrawExpired))
                        continue;
                    drawnBands.AddRange(cluster.Select(z => (z.TzBandLow, z.TzBandHigh, z.TzAtr14M5)));
                    items.Add(new TzDrawItem(
                        cluster[0].TzZoneId, cluster[0].TzKind, state,
                        cluster.Min(z => z.TzBandLow), cluster.Max(z => z.TzBandHigh),
                        cluster.Min(z => z.TzFormationBar), null, maxRetest,
                        strongest.TzQuadrant, strongest.TzAtr14M5,
                        Label: $"SZ×{cluster.Count} {strongest.TzQuadrant} {kindLetter} {state}"
                            + (maxRetest > 0 ? $" x{maxRetest}" : string.Empty)
                            + $" {TzZoneStrength.Stars(clusterTier)}"
                            + (clusterResonance ? " 共振" : string.Empty),
                        Tooltip: string.Join("\n", cluster.Select(z =>
                            $"{z.TzZoneId} {z.TzQuadrant} [{z.TzBandLow:0.##},{z.TzBandHigh:0.##}] x{z.TzVolumeMultiple:0.00}")),
                        Stars: TzZoneStrength.Stars(clusterTier), StrengthTier: clusterTier,
                        Resonance: clusterResonance));
                }
                // 2.92 5A失效保留(Qian确认): 本session曾确立后失效/过期/耗尽区
                // 灰虚线保留至session结束, 现价上下各最近3条(共<=6), 标签失效;
                // 不进drawnBands故不参与共振/发财线升星。
                var retainedIds = new HashSet<string>();
                if (TzShowOnlyImportant && !TzDrawExpired && _tzEngine.LastBarStats is not null)
                {
                    var cur = _tzEngine.LastBarStats.Close;
                    var sess = _tzEngine.LastBarStats.SessionDate;
                    var closedEst = _tzEngine.Zones.Where(z => !z.TzIsControl
                        && z.TzSessionDate == sess && z.TzEstablishedTime.HasValue
                        && z.TzState is TzState.Expired or TzState.Invalidated or TzState.Exhausted).ToList();
                    foreach (var z in closedEst.Where(z => (z.TzBandLow+z.TzBandHigh)/2m >= cur)
                                 .OrderBy(z => (z.TzBandLow+z.TzBandHigh)/2m - cur).Take(3))
                        retainedIds.Add(z.TzZoneId + z.TzSessionDate.Ticks);
                    foreach (var z in closedEst.Where(z => (z.TzBandLow+z.TzBandHigh)/2m < cur)
                                 .OrderBy(z => cur - (z.TzBandLow+z.TzBandHigh)/2m).Take(3))
                        retainedIds.Add(z.TzZoneId + z.TzSessionDate.Ticks);
                }
                foreach (var z in _tzEngine.Zones
                    .Where(z => !z.TzIsControl)
                    .Where(z => z.TzState is TzState.Candidate or TzState.Expired
                        or TzState.Invalidated or TzState.Exhausted))
                {
                    bool retained = retainedIds.Contains(z.TzZoneId + z.TzSessionDate.Ticks);
                    var resonance = retained ? false : _tzEngine.IsResonant(z);
                    var tier = TzZoneStrength.Tier(
                        TzZoneStrength.Strength(z.TzVolumeMultiple, resonance, 1));
                    if (!retained && !TzZoneDisplayFilter.ShouldDraw(resonance, tier, z.TzState,
                            z.TzRetestCount, TzShowOnlyImportant, TzDrawExpired))
                        continue;
                    if (!retained) drawnBands.Add((z.TzBandLow, z.TzBandHigh, z.TzAtr14M5));
                    items.Add(new TzDrawItem(
                        z.TzZoneId, z.TzKind, z.TzState, z.TzBandLow, z.TzBandHigh, z.TzFormationBar,
                        _tzClosedBarByZone.TryGetValue((z.TzSessionDate, z.TzZoneId), out var closedBar) ? closedBar : null,
                        z.TzRetestCount, z.TzQuadrant, z.TzAtr14M5,
                        Label: retained ? $"{z.TzZoneId} {z.TzQuadrant} 失效" : "",
                        PocPrice: z.TzPocPrice,
                        DrawAsLine: z.TzBandWidthPoints <= lineWidthThreshold,
                        Stars: TzZoneStrength.Stars(tier), StrengthTier: tier,
                        Resonance: resonance, RetainedClosed: retained));
                }
                drawnZoneBands = drawnBands;
            }

            // 当前价（远区淡化用）：取形成中 bar 收盘，取不到则不淡化。
            decimal? currentPrice = null;
            try
            {
                if (CurrentBar >= 1)
                    currentPrice = GetCandle(CurrentBar - 1)?.Close;
            }
            catch
            {
                currentPrice = null;
            }

            // 已注销先画、成立区后画，保证有效区在最上层。
            // 标签错位：按带中心 Y 排序，相邻标签 Y 间距 <12px 时逐级下移防叠字。
            var labelYByZone = new Dictionary<string, int>();
            int lastLabelY = int.MinValue;
            foreach (var item in items
                         .Where(x => ChartInfo is not null)
                         .OrderBy(x => ChartInfo!.GetYByPrice((x.BandLow + x.BandHigh) / 2m, false)))
            {
                int y = (int)ChartInfo!.GetYByPrice(item.BandHigh, false) + 2;
                if (y < lastLabelY + 12)
                    y = lastLabelY + 12;
                labelYByZone[item.ZoneId] = y;
                lastLabelY = y;
            }

            // 2.42 结构位层（提案 1）：swing/session 极值细淡线先画（区在其上层），
            // 高点橙、低点青。2.46 定版：只画现价上下各最近 4 条骨架
            // （SelectStructuralLevels：突出度 ≥1 ATR 或 session 极值，
            // 同侧 0.25 ATR 去重），与已画活区共振者稍亮，随现价重选；
            // 取不到现价时骨架不画（不猜）。2.42 模式（关定版）：全画，
            // 近重复位（距已画位 <0.1×ATR）跳过，上限 60 条。
            try
            {
                // 2.50 骨架只从可见价格带内选：2.49 选线不看可见区，
                // 现价贴边时一侧线全在屏外被出界过滤整侧剔除。
                var visibleLevels = TzShowOnlyImportant
                    ? structuralLevels.Where(l =>
                    {
                        var y = (int)ChartInfo.GetYByPrice(l.Price, false);
                        return y >= ChartArea.Top && y <= ChartArea.Bottom;
                    }).ToList()
                    : structuralLevels;
                var levelsToDraw = TzShowOnlyImportant
                    ? currentPrice.HasValue
                        ? TzZoneDisplayFilter.SelectStructuralLevels(
                            visibleLevels, currentPrice.Value, _tzLastAtr14)
                        : (IReadOnlyList<TzStructuralLevel>)Array.Empty<TzStructuralLevel>()
                    : structuralLevels.OrderByDescending(l => l.Bar).ToList();
                // 先算实际要画的条目（上限/近重复/出界过滤与 2.48 一致），
                // 2.49 发财线要在已画骨架中选，故选择先于绘制。
                var drawnLevels = new List<(TzStructuralLevel Level, bool Resonant,
                    int Tier, int X1, int Y)>();
                var drawnPrices = new List<decimal>();
                foreach (var level in levelsToDraw)
                {
                    var resonantLevel = TzZoneDisplayFilter.IsResonantLevel(level, drawnZoneBands);
                    if (drawnPrices.Count >= 60)
                        break;
                    if (!TzShowOnlyImportant && _tzLastAtr14 > 0m &&
                        drawnPrices.Any(p => Math.Abs(p - level.Price) < 0.1m * _tzLastAtr14))
                        continue;
                    var lx1 = Math.Clamp(ChartInfo.GetXByBar(level.Bar, true), ChartArea.X, ChartArea.Right);
                    var ly = (int)ChartInfo.GetYByPrice(level.Price, false);
                    if (ly < ChartArea.Top || ly > ChartArea.Bottom || lx1 >= ChartArea.Right)
                        continue;
                    // 2.47 结构线分层（Qian 确认）：三星=共振或突出≥2ATR
                    // 粗亮、二星=session 极值或突出 1.5–2ATR 中档、一星=
                    // 突出 1.0–1.5ATR 淡细；右缘带星标。2.42 模式不变。
                    bool profileOverlap = level.Source is not ("POC" or "VAH" or "VAL") &&
                        _tzLastAtr14 > 0m && structuralLevels.Any(o =>
                            o.Source is "POC" or "VAH" or "VAL" &&
                            Math.Abs(o.Price - level.Price) <= 0.25m * _tzLastAtr14);
                    var levelTier = TzShowOnlyImportant
                        ? TzZoneDisplayFilter.StructuralTier(level, resonantLevel, _tzLastAtr14, profileOverlap)
                        : 0;
                    drawnLevels.Add((level, resonantLevel, levelTier, lx1, ly));
                    drawnPrices.Add(level.Price);
                }
                // 2.51 发财线（Qian 定版）：本 session 最重要的结构位
                // （候选=当前 session 高低+本 session swing；共振优先，
                // 其次突出度降序，同等取最近），只一条紫色宽 3。
                // 不在上下各 2 条骨架内也单独补画；与已画骨架线近重
                // 合（<0.1×ATR）则改染该线，不重复画。候选限可见带
                // （屏外线画不出，2.50 同口径）。
                TzStructuralLevel? fortuneLevel = null;
                if (TzShowOnlyImportant && TzShowFortuneLine && currentPrice.HasValue &&
                    structuralLevels.Count > 0)
                {
                    var currentSession = structuralLevels.Max(l => l.SessionDate);
                    var fortune = TzFortuneLine.SelectSessionFortune(
                        visibleLevels.Select(l => (l,
                            TzZoneDisplayFilter.IsResonantLevel(l, drawnZoneBands))).ToList(),
                        currentSession, currentPrice.Value);
                    if (fortune is not null)
                    {
                        var fl = fortune.Value.Level;
                        var near = drawnLevels.FirstOrDefault(d =>
                            _tzLastAtr14 > 0m &&
                            Math.Abs(d.Level.Price - fl.Price) < 0.1m * _tzLastAtr14);
                        if (near.Level is not null)
                        {
                            fortuneLevel = near.Level;
                        }
                        else
                        {
                            var fx1 = Math.Clamp(ChartInfo.GetXByBar(fl.Bar, true),
                                ChartArea.X, ChartArea.Right);
                            var fy = (int)ChartInfo.GetYByPrice(fl.Price, false);
                            if (fy >= ChartArea.Top && fy <= ChartArea.Bottom &&
                                fx1 < ChartArea.Right)
                            {
                                drawnLevels.Add((fl, fortune.Value.Resonant,
                                    TzZoneDisplayFilter.StructuralTier(
                                        fl, fortune.Value.Resonant, _tzLastAtr14),
                                    fx1, fy));
                                fortuneLevel = fl;
                            }
                        }
                    }
                }
                foreach (var (level, _, levelTier, lx1, ly) in drawnLevels)
                {
                    var isFortune = ReferenceEquals(level, fortuneLevel);
                    var levelAlpha = !TzShowOnlyImportant
                        ? level.IsSessionExtreme ? 110 : 70
                        : levelTier switch { 3 => 210, 2 => 120, _ => 45 };
                    var levelWidth = isFortune ? 3 : 1; // 2.51 Qian: 除发财线外结构线不加粗，层级靠 alpha/星标
                    var levelColor = isFortune
                        ? Color.FromArgb(230, 170, 80, 230)
                        : level.IsHigh
                            ? Color.FromArgb(levelAlpha, 255, 140, 0)
                            : Color.FromArgb(levelAlpha, 0, 191, 165);
                    context.DrawLine(new RenderPen(levelColor, levelWidth), lx1, ly, ChartArea.Right, ly);
                    if (levelTier > 0)
                    {
                        // 2.50 星标可读性（Qian 反馈仍看不清）：雅黑
                        // 16pt 粗体、全 alpha、深色半透明底框，按实测
                        // 文字宽内缩，完整落在可见区内。发财线同处理。
                        var stars = TzZoneStrength.Stars(levelTier);
                        var labelText = isFortune ? $"发财线{stars}" : $"{level.Source}{stars}";
                        var labelColor = isFortune
                            ? Color.FromArgb(255, 190, 110, 255)
                            : level.IsHigh
                                ? Color.FromArgb(255, 255, 150, 30)
                                : Color.FromArgb(255, 30, 220, 190);
                        var labelFont = new RenderFont("Microsoft YaHei", 16, FontStyle.Bold);
                        var textSize = context.MeasureString(labelText, labelFont);
                        int textW = (int)Math.Ceiling((double)textSize.Width);
                        int textH = (int)Math.Ceiling((double)textSize.Height);
                        // 2.55: ChartArea.Right includes the price-axis
                        // strip, so labels at Right-textW sat under the
                        // axis/DOM panel (Qian screenshot 2026-12-15).
                        // Inset past the axis so stars/fortune are visible.
                        // 2.57 core fix: ChartArea is the WHOLE chart
                        // (incl. price axis and side panels such as the
                        // ES GEX profile); PriceChartContainer.Region is
                        // the actual price-chart plot area. Anchor labels
                        // to the plot right edge so they land inside the
                        // candles area on every chart layout.
                        var plotRight = ChartInfo?.PriceChartContainer?.Region.Right
                            ?? ChartArea.Right;
                        int labelX = Math.Max(ChartArea.X + 2,
                            plotRight - textW - 14);
                        int labelY = Math.Clamp(ly - textH - 4,
                            ChartArea.Top + 2, Math.Max(ChartArea.Top + 2,
                                ChartArea.Bottom - textH - 6));
                        context.FillRectangle(Color.FromArgb(200, 8, 10, 16),
                            new Rectangle(labelX - 5, labelY - 2,
                                textW + 10, textH + 4));
                        context.DrawString(labelText, labelFont, labelColor,
                            labelX, labelY);
                    }
                }
            }
            catch (Exception ex)
            {
                TzHandleError("DrawStructuralLevels", ex);
            }

            var zoneHoverTargets = new List<(Rectangle Rect, string Text)>();
            foreach (var item in items.OrderBy(x => TzDrawPriority(x.State)))
            {
                try
                {
                    DrawTrappedZone(context, item, currentPrice,
                        labelYByZone.TryGetValue(item.ZoneId, out var labelY) ? labelY : null,
                        zoneHoverTargets);
                }
                catch (Exception ex)
                {
                    TzHandleError("DrawZone", ex);
                }
            }
            DrawTzLabelTooltip(context, zoneHoverTargets);

            // 2.36 吸收/衰竭标签（两字、颜色区分、贴 bar 顶底）+ 盘中预提示 + tooltip。
            try
            {
                DrawTzBarLabels(context, labels, preAlertBucket, preAlertDirection);
            }
            catch (Exception ex)
            {
                TzHandleError("DrawLabels", ex);
            }
        }
        catch (Exception ex)
        {
            TzHandleError("Draw", ex);
        }
    }

    // OnStopped 中调用。即使开关中途被关掉，已采集数据仍导出 bin 快照，
    // 故这里不查 EnableTrappedZoneRecording，只查引擎是否存在。
    private void FlushTrappedZones()
    {
        if (_tzEngine is null)
            return;

        try
        {
            lock (_tzLock)
            {
                if (_tzEngine is null || _tzFlushed)
                    return;
                _tzFlushed = true;

                TzLogInfo(
                    $"FLUSH trades={_tzTradeCount} dedupSkipped={_tzDedupSkipped} " +
                    $"backfillOverlapSkipped={_tzBackfillOverlapSkipped} " +
                    $"droppedLateTrades={_tzEngine.DroppedLateTrades} errors={_tzErrorCount} " +
                    $"zones={_tzEngine.Zones.Count}");
            }
        }
        catch (Exception ex)
        {
            TzHandleError("Flush", ex);
        }
    }

    // Globex session 按分钟缓存：逐笔路径避免每笔做时区转换。
    // session 边界在整分钟上（18:00 ET 重开），分钟级缓存不跨界误判。
    private DateTime TzSessionOf(DateTime time)
    {
        var minute = time.Ticks / TimeSpan.TicksPerMinute;
        if (minute == _tzSessionCacheMinute)
            return _tzSessionCacheValue;
        _tzSessionCacheMinute = minute;
        _tzSessionCacheValue = GlobexTradingDayKey(time);
        return _tzSessionCacheValue;
    }

    // ------------------------------------------------------------------ 去重

    // 返回 true 表示这是另一入口已投递过同一笔成交的重复投递，应跳过。
    // 窗口用墙钟到达时刻：指纹本身已含成交时刻，重复投递的两次到达在墙钟上接近；
    // Replay 高倍速下同指纹合法重复成交靠多重集计数区分，不靠时间窗区分。
    private bool IsTzDuplicateDelivery(TzTradeFingerprint fingerprint, bool fromBatch)
    {
        var now = DateTime.UtcNow;
        var own = fromBatch ? _tzDedupBatch : _tzDedupSingle;
        var other = fromBatch ? _tzDedupSingle : _tzDedupBatch;

        PruneTzDedupQueue(other, fingerprint, now);
        if (other.TryGetValue(fingerprint, out var otherQueue) && otherQueue.Count > 0)
        {
            otherQueue.Dequeue();
            if (otherQueue.Count == 0)
                other.Remove(fingerprint);
            return true;
        }

        PruneTzDedupQueue(own, fingerprint, now);
        if (!own.TryGetValue(fingerprint, out var ownQueue))
        {
            ownQueue = new Queue<DateTime>();
            own[fingerprint] = ownQueue;
        }
        ownQueue.Enqueue(now + TzDedupWindow);

        // 内存上界：指纹表过大时全表清过期令牌（摊还成本低，逐笔路径不做全扫）。
        if (_tzDedupSingle.Count + _tzDedupBatch.Count > TzDedupSweepThreshold)
        {
            SweepTzDedup(_tzDedupSingle, now);
            SweepTzDedup(_tzDedupBatch, now);
        }
        return false;
    }

    private static void PruneTzDedupQueue(
        Dictionary<TzTradeFingerprint, Queue<DateTime>> table, TzTradeFingerprint fingerprint, DateTime now)
    {
        if (!table.TryGetValue(fingerprint, out var queue))
            return;
        while (queue.Count > 0 && queue.Peek() <= now)
            queue.Dequeue();
        if (queue.Count == 0)
            table.Remove(fingerprint);
    }

    private static void SweepTzDedup(Dictionary<TzTradeFingerprint, Queue<DateTime>> table, DateTime now)
    {
        foreach (var key in table.Keys.ToArray())
            PruneTzDedupQueue(table, key, now);
    }

    // ------------------------------------------------------------------ 回填

    // §4.8 历史回填：回扫最后 TzBackfillSessions 个 Globex session 的已收盘 bar，
    // 按时间顺序逐 bar 用与实时相同的 OnBarClose 重演；分布量只用该时点之前数据
    // （引擎增量聚合天然满足）。失败降级：逐 bar try，整段失败只写日志不阻塞启动。
    private void BackfillTrappedZones()
    {
        var sessionsWanted = Math.Clamp(TzBackfillSessions, 0, TzMaxBackfillSessions);
        if (sessionsWanted == 0 || _tzEngine is null)
        {
            TzLogInfo("BACKFILL skipped sessions=0");
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            // 已收盘 bar 上限 CurrentBar-2（CurrentBar-1 为形成中 bar，其逐笔走实时入口）。
            // GetCandle 索引越界抛异常，严格限制在 [0, CurrentBar-2] 并逐 bar try。
            var lastClosedBar = CurrentBar - 2;
            if (lastClosedBar < 0)
            {
                TzLogInfo($"BACKFILL skipped noClosedBars currentBar={CurrentBar}");
                return;
            }

            // 自后向前扫描：收集最后 sessionsWanted 个 session 的 bar，
            // 窗口之前再多收 TzBackfillAtrSeedBars 根只作 ATR 种子（不喂引擎）。
            var collected = new List<(int Bar, IndicatorCandle Source, OpfCandle Candle, DateTime Session, bool InWindow)>();
            var windowSessions = new List<DateTime>();
            var seedBars = 0;
            var scanFloor = Math.Max(0, lastClosedBar - TzBackfillScanBarCap + 1);
            for (var bar = lastClosedBar; bar >= scanFloor; bar--)
            {
                IndicatorCandle? source;
                try
                {
                    source = GetCandle(bar);
                }
                catch (Exception ex)
                {
                    TzHandleError("BackfillGetCandle", ex);
                    continue;
                }
                if (source is null)
                    continue;

                var session = GlobexTradingDayKey(source.Time);
                var inWindow = windowSessions.Contains(session);
                if (!inWindow && windowSessions.Count < sessionsWanted)
                {
                    windowSessions.Add(session);
                    inWindow = true;
                }

                collected.Add((bar, source, ToOpfCandle(bar, source), session, inWindow));
                if (!inWindow && ++seedBars >= TzBackfillAtrSeedBars)
                    break;
            }
            collected.Reverse();

            var seenCandles = collected.Where(x => !x.InWindow).Select(x => x.Candle).ToList();
            var windowBars = collected.Where(x => x.InWindow).ToList();

            // 2.32 日志去重：回填将重演窗口内 session，先清掉 CSV 中这些 session 的
            // 旧 run 行（重启重复落盘曾使文件膨胀 5–7 倍），窗口外历史行保留。
            // 全部事件均为 bar 收盘驱动、回填可完整重演，故清旧行不丢样本；
            // 清理失败降级为旧行为（继续追加），不阻塞启动。
            PurgeTzCsvSessions(windowSessions);

            var tickBars = 0;
            var approxBars = 0;
            var eventCount = 0;
            var barErrors = 0;
            foreach (var (bar, source, candle, session, _) in windowBars)
            {
                try
                {

                    // ATR 只用该 bar 之前已见 candles + 当前 bar（与实时同口径）。
                    var atr14 = CalculateAtr14(candle, seenCandles);
                    _tzLastAtr14 = atr14;
                    var fidelity = FeedTzBackfillBarLevels(source, candle, session)
                        ? "Tick"
                        : "BarApprox";
                    if (fidelity == "Tick") tickBars++; else approxBars++;

                    var events = _tzEngine.OnBarClose(
                        new TzBarInput(bar, candle.Time, candle.Open, candle.High, candle.Low, candle.Close, atr14, session),
                        TzOrigin.Backfill, fidelity);
                    eventCount += events.Count;
                    WriteTzBarStats(TzOrigin.Backfill, fidelity);
                    WriteTzEvents(events, bar, candle.Time);
                }
                catch (Exception ex)
                {
                    barErrors++;
                    TzHandleError("BackfillBar", ex);
                }
                finally
                {
                    seenCandles.Add(candle);
                    if (seenCandles.Count > TzBackfillAtrSeedBars)
                        seenCandles.RemoveAt(0);
                }
            }

            if (windowBars.Count > 0)
            {
                var last = windowBars[^1];
                _tzLastBackfillBar = last.Bar;
                // M5 bar 收盘时刻 = bar 起始 + 5 分钟；此前的逐笔不再喂入（防与回填双计）。
                _tzBackfillTradeCutoff = last.Candle.Time.AddMinutes(5);
                _tzLiveSession = last.Session;
            }

            stopwatch.Stop();
            var activeZones = _tzEngine.Zones.Count(z =>
                z.TzState is TzState.Candidate or TzState.Established or TzState.Retesting);
            TzLogInfo(
                $"BACKFILL sessions={windowSessions.Count} bars={windowBars.Count} tickBars={tickBars} " +
                $"approxBars={approxBars} events={eventCount} zones={_tzEngine.Zones.Count} activeZones={activeZones} " +
                $"barErrors={barErrors} elapsedMs={stopwatch.ElapsedMilliseconds}");
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            TzHandleError("Backfill", ex);
            TzLogInfo($"BACKFILL failed elapsedMs={stopwatch.ElapsedMilliseconds} type={ex.GetType().Name}");
        }
    }

    // 回填单 bar 喂数。返回 true = 逐价位保真（Tick），false = bar 级近似（BarApprox）。
    // 保真度逐 bar 判定并随 OnBarClose 传入，区样本按 TzBackfillFidelity 分开统计（§4.8）。
    private bool FeedTzBackfillBarLevels(IndicatorCandle source, OpfCandle candle, DateTime session)
    {
        // 优先历史 footprint 逐价位量：PriceVolumeInfo 的 Ask/Bid 为主动买卖量，
        // Between（价差内成交）记 Unknown，不进 delta 分母（§3.3）。
        var levels = source.GetAllPriceLevels()?.Where(x => x.Volume > 0m).ToList();
        if (levels is { Count: > 0 })
        {
            foreach (var level in levels)
            {
                _tzEngine!.AddBarLevel(
                    session, candle.Time, level.Price, level.Volume,
                    level.Ask, level.Bid, level.Between, (long)level.Ticks);
            }
            return true;
        }

        // 退化 BarApprox：bar 总量在 [Low, High] 的品种 bin 间均分，
        // Ask/Bid/Betweens 总量均分分摊。双侧总量与逐价位口径一致，
        // 仅 POC 为近似（保真度标注 BarApprox，样本分开统计）。
        if (candle.Volume <= 0m || candle.High < candle.Low)
            return false;

        var binSize = _tzEngine!.Params.BinSize;
        var firstBin = Math.Floor(candle.Low / binSize) * binSize;
        var lastBin = Math.Floor(candle.High / binSize) * binSize;
        var binCount = (int)((lastBin - firstBin) / binSize) + 1;
        if (binCount <= 0 || binCount > TzBarApproxBinCap)
            return false;

        var volumePerBin = candle.Volume / binCount;
        var askPerBin = source.Ask / binCount;
        var bidPerBin = source.Bid / binCount;
        var unknownPerBin = source.Betweens / binCount;
        for (var i = 0; i < binCount; i++)
        {
            _tzEngine!.AddBarLevel(
                session, candle.Time, firstBin + i * binSize, volumePerBin,
                askPerBin, bidPerBin, unknownPerBin, 0L);
        }
        return false;
    }

    // 删除 zones/events/bar_stats 三个 CSV 中指定 session 的数据行（保留表头与
    // 窗口外行）。三文件 TzSessionDate 均为第 5 列（下标 4）。逐文件独立 try，
    // 单个失败不影响其余文件与回填本身；写入走临时文件 + 覆盖移动，防半写损坏。
    private void PurgeTzCsvSessions(IReadOnlyCollection<DateTime> sessions)
    {
        if (sessions.Count == 0)
            return;
        var sessionKeys = new HashSet<string>(sessions.Select(TzFmtDate));
        foreach (var path in new[] { TzZonesCsvPath, TzEventsCsvPath, TzBarStatsCsvPath, TzRejectsCsvPath })
        {
            try
            {
                if (!File.Exists(path))
                    continue;
                var lines = File.ReadAllLines(path);
                if (lines.Length <= 1)
                    continue;
                var kept = new List<string>(lines.Length) { lines[0] };
                var removed = 0;
                for (var i = 1; i < lines.Length; i++)
                {
                    var fields = lines[i].Split(',');
                    if (fields.Length > 4 && sessionKeys.Contains(fields[4]))
                        removed++;
                    else
                        kept.Add(lines[i]);
                }
                if (removed == 0)
                    continue;
                var tempPath = path + ".purge.tmp";
                File.WriteAllLines(tempPath, kept);
                File.Move(tempPath, path, overwrite: true);
                TzLogInfo($"PURGE file={Path.GetFileName(path)} removed={removed} sessions={string.Join("/", sessionKeys.OrderBy(x => x))}");
            }
            catch (Exception ex)
            {
                TzHandleError("PurgeCsv", ex);
            }
        }
    }

    // ------------------------------------------------------------------ 日志

    // CSV 按品种分文件，双实例不再写同一文件重复记行/互相锁文件。
    // 2.33 显著区 V2 新文件 sig_* + bar_stats_*，旧 trapped_* 封存不动。
    private string TzFileSymbol => string.IsNullOrWhiteSpace(_tzSymbol)
        ? "UNKNOWN"
        : new string(_tzSymbol.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
    private string TzZonesCsvPath => Path.Combine(_tzLogDirectory, $"sig_zones_{TzFileSymbol}.csv");
    private string TzEventsCsvPath => Path.Combine(_tzLogDirectory, $"sig_zone_events_{TzFileSymbol}.csv");
    private string TzBarStatsCsvPath => Path.Combine(_tzLogDirectory, $"bar_stats_{TzFileSymbol}.csv");
    private string TzRejectsCsvPath => Path.Combine(_tzLogDirectory, $"sig_zone_rejects_{TzFileSymbol}.csv");

    private const string TzZonesCsvHeader =
        "TzSchemaVersion,TzRunId,TzLogKind,TzZoneId,TzSessionDate,TzSymbol,TzKind,TzQuadrant,TzBandLow,TzBandHigh," +
        "TzBandWidthPoints,TzFormationTime,TzFormationBar,TzSessionPhase,TzCandidateTime,TzEstablishedTime,TzEstablishType,TzPocPrice," +
        "TzBandVolume,TzBandAskVolume,TzBandBidVolume,TzBandUnknownVolume,TzNetDelta,TzDeltaRatio,TzVolumeMultiple," +
        "TzWeakSideMultiple,TzTotalVolumeMultiple,TzDeltaMultiple,TzBaselineBars,TzUnknownShare," +
        "TzDeparturePoints,TzDepartureBandWidths,TzDepartureAtrMultiple,TzAtr14M5,TzState,TzRetestCount," +
        "TzClosedTime,TzCloseReason,TzIsControl,TzControlOfZoneId,TzControlSeed,TzOrigin,TzBackfillFidelity," +
        "TzCandidateBar,TzEstablishedBar,TrappedZoneScore";

    private const string TzEventsCsvHeader =
        "TzSchemaVersion,TzRunId,TzLogKind,TzZoneId,TzSessionDate,TzSymbol,TzKind,TzQuadrant,TzIsControl,TzOrigin," +
        "TzBackfillFidelity,TzEventType,TzEventTime,TzEventClose,TzRetestIndex,TzReactionPoints," +
        "TzReactionBandWidths,TzCrossedFarEdge,TzBarsToReaction,TzSessionPhase";

    private const string TzBarStatsCsvHeader =
        "TzSchemaVersion,TzRunId,TzLogKind,TzBarTime,TzSessionDate,TzSymbol,TzSessionPhase,TzBar,Open,High,Low,Close," +
        "AskVolume,BidVolume,UnknownVolume,TotalVolume,Delta,DeltaRatio,PocPrice,Baseline12Bars," +
        "AskMultiple12,BidMultiple12,TotalMultiple12,DeltaMultiple12,Baseline48Bars," +
        "AskMultiple48,BidMultiple48,TotalMultiple48,DeltaMultiple48,Atr14,TzOrigin,TzBackfillFidelity," +
        "AbsorptionDirection,ExhaustionDirection,IntrabarPreAlertFired,IntrabarPeakPaceMultiple," +
        "AbsorptionLocationOk,AbsorptionExtremeDistanceAtr,ClimaxDirection,ClimaxExtremeDistanceAtr," +
        "AbsorptionLaunched,AbsorptionLaunchOfBar,ExhaustionSeqDirection,H4Direction,H1Rhythm,BreakoutDirection,ContinuationDirection,AbsorptionLaunchStrength,AbsorptionLaunchGrade,RegimeState,FalseBreakoutDirection,FalseBreakoutType," +
        // 2.77 schema v9 尾部追加（record-only，顺序与 WriteTzBarStats 行尾一致）：
        // 吸收过程 11 列 + 关键位三件套分层 14 列 + 假突破三特征 7 列。
        "AbsorptionProcessOfBar,AbsorptionProcessLag,AbsorptionProcessDirection,AbsorptionAttackVolumeRatioToAbsorption,AbsorptionAttackVolumeRatioPrev,AbsorptionAttackMultiple12,AbsorptionReverseDelta,AbsorptionReverseDeltaRatio,AbsorptionReverseDeltaStreak,AbsorptionReverseDeltaCumRatio,AbsorptionReverseSideMultiple12," +
        "ProfileBars,ProfilePocPrice,ProfileValueAreaHigh,ProfileValueAreaLow,ProfilePocDistanceAtr,ProfilePocLayer,ProfileValueAreaLayer,ProfileVahDistanceAtr,ProfileValDistanceAtr,LowVolumeGapPrice,LowVolumeGapDistanceAtr,LowVolumeGapVolumeShare,LowVolumeGapPocRatio,LowVolumeGapLayer," +
        "FalseBreakoutFeatureOfBar,FalseBreakoutFeatureLag,FalseBreakoutDeltaReversal,FalseBreakoutReverseBubble,FalseBreakoutReverseSideMultiple12,FalseBreakoutControlFlip,FalseBreakoutFeatureCount," +
        "KeyAbovePrice,KeyAboveSource,KeyAboveStars,KeyBelowPrice,KeyBelowSource,KeyBelowStars,FortunePrice,FortuneSource,FortuneStars,FortuneResonant,ResonanceCount,AccumWindowBars,AccumTotMultiple,AccumBandLow,AccumBandHigh,AccumDirection";

    private const string TzRejectsCsvHeader =
        "TzSchemaVersion,TzRunId,TzLogKind,TzBarTime,TzSessionDate,TzSymbol,TzBar,BandLow,BandHigh,TotalMultiple,StrongMultiple,Reason,CooldownUntilBar,RefZoneId,TzOrigin,TzBackfillFidelity";

    // 表头迁移：旧版本文件首行与当前表头不一致时只换首行（新列追加在尾部，
    // 旧行缺列读作空值；TzSessionDate 仍为第 5 列，purge 口径不变）。
    private void EnsureTzCsvHeaders()
    {
        foreach (var (path, header) in new[]
                 {
                     (TzZonesCsvPath, TzZonesCsvHeader),
                     (TzEventsCsvPath, TzEventsCsvHeader),
                     (TzBarStatsCsvPath, TzBarStatsCsvHeader),
                     (TzRejectsCsvPath, TzRejectsCsvHeader),
                 })
        {
            try
            {
                if (!File.Exists(path))
                    continue;
                var lines = File.ReadAllLines(path);
                if (lines.Length == 0 || lines[0] == header)
                    continue;
                lines[0] = header;
                var tempPath = path + ".header.tmp";
                File.WriteAllLines(tempPath, lines);
                File.Move(tempPath, path, overwrite: true);
                TzLogInfo($"HEADER migrated file={Path.GetFileName(path)} schema={TzSchemaVersion}");
            }
            catch (Exception ex)
            {
                TzHandleError("EnsureCsvHeader", ex);
            }
        }
    }

    // 区状态变更事件时写区登记行（追加行保审计）+ 事件行。
    private void WriteTzEvents(IReadOnlyList<TzZoneEvent> events, int barIndex, DateTime barTime)
    {
        if (events is null || events.Count == 0)
            return;

        var zoneRows = new StringBuilder();
        var eventRows = new StringBuilder();

        foreach (var zoneEvent in events)
        {
            var zone = zoneEvent.Zone;
            if (zone.TzState is TzState.Expired or TzState.Invalidated or TzState.Exhausted)
                _tzClosedBarByZone[(zone.TzSessionDate, zone.TzZoneId)] = barIndex;

            zoneRows.AppendLine(BuildTzZoneRow(zone));
            eventRows.AppendLine(BuildTzEventRow(zoneEvent));
        }

        AppendTzCsv(TzZonesCsvPath, TzZonesCsvHeader, zoneRows.ToString());
        AppendTzCsv(TzEventsCsvPath, TzEventsCsvHeader, eventRows.ToString());
    }

    // 每根 M5 bar 一行 bar_stats（校准用：任意门槛可离线重判，防只记候选的选择偏差）。
    private void WriteTzBarStats(TzOrigin origin, string fidelity)
    {
        var stats = _tzEngine?.LastBarStats;
        if (stats is null)
            return;
        var row = TzCsvRow(
            TzSchemaVersion,
            _tzRunId,
            "bar_stats",
            TzFmtTime(stats.Time),
            TzFmtDate(stats.SessionDate),
            _tzSymbol,
            stats.Phase,
            stats.Bar,
            stats.Open,
            stats.High,
            stats.Low,
            stats.Close,
            stats.AskVolume,
            stats.BidVolume,
            stats.UnknownVolume,
            stats.TotalVolume,
            stats.Delta,
            stats.DeltaRatio,
            stats.PocPrice,
            stats.Baseline12Bars,
            stats.AskMultiple12,
            stats.BidMultiple12,
            stats.TotalMultiple12,
            stats.DeltaMultiple12,
            stats.Baseline48Bars,
            stats.AskMultiple48,
            stats.BidMultiple48,
            stats.TotalMultiple48,
            stats.DeltaMultiple48,
            stats.Atr14,
            origin,
            fidelity,
            stats.AbsorptionDirection,
            stats.ExhaustionDirection,
            stats.IntrabarPreAlertFired,
            stats.IntrabarPeakPaceMultiple,
            stats.AbsorptionLocationOk,
            stats.AbsorptionExtremeDistanceAtr,
            stats.ClimaxDirection,
            stats.ClimaxExtremeDistanceAtr,
            stats.AbsorptionLaunched,
            stats.AbsorptionLaunchOfBar,
            stats.ExhaustionSeqDirection,
            stats.H4Direction,
            stats.H1Rhythm,
            stats.BreakoutDirection,
            stats.ContinuationDirection,
            stats.AbsorptionLaunchStrength,
            stats.AbsorptionLaunchGrade,
            stats.RegimeState,
            stats.FalseBreakoutDirection,
            stats.FalseBreakoutType,
            // 2.77 schema v9 尾部追加，顺序与 TzBarStatsCsvHeader 尾部一致。
            stats.AbsorptionProcessOfBar,
            stats.AbsorptionProcessLag,
            stats.AbsorptionProcessDirection,
            stats.AbsorptionAttackVolumeRatioToAbsorption,
            stats.AbsorptionAttackVolumeRatioPrev,
            stats.AbsorptionAttackMultiple12,
            stats.AbsorptionReverseDelta,
            stats.AbsorptionReverseDeltaRatio,
            stats.AbsorptionReverseDeltaStreak,
            stats.AbsorptionReverseDeltaCumRatio,
            stats.AbsorptionReverseSideMultiple12,
            stats.ProfileBars,
            stats.ProfilePocPrice,
            stats.ProfileValueAreaHigh,
            stats.ProfileValueAreaLow,
            stats.ProfilePocDistanceAtr,
            stats.ProfilePocLayer,
            stats.ProfileValueAreaLayer,
            stats.ProfileVahDistanceAtr,
            stats.ProfileValDistanceAtr,
            stats.LowVolumeGapPrice,
            stats.LowVolumeGapDistanceAtr,
            stats.LowVolumeGapVolumeShare,
            stats.LowVolumeGapPocRatio,
            stats.LowVolumeGapLayer,
            stats.FalseBreakoutFeatureOfBar,
            stats.FalseBreakoutFeatureLag,
            stats.FalseBreakoutDeltaReversal,
            stats.FalseBreakoutReverseBubble,
            stats.FalseBreakoutReverseSideMultiple12,
            stats.FalseBreakoutControlFlip,
            stats.FalseBreakoutFeatureCount,
            stats.KeyAbovePrice, stats.KeyAboveSource, stats.KeyAboveStars,
            stats.KeyBelowPrice, stats.KeyBelowSource, stats.KeyBelowStars,
            stats.FortunePrice, stats.FortuneSource, stats.FortuneStars,
            stats.FortuneResonant, stats.ResonanceCount,
            stats.AccumWindowBars, stats.AccumTotMultiple,
            stats.AccumBandLow, stats.AccumBandHigh, stats.AccumDirection);
        AppendTzCsv(TzBarStatsCsvPath, TzBarStatsCsvHeader, row + Environment.NewLine);
        // 2.92 rejects record-only
        if (_tzEngine is not null && _tzEngine.LastRejects.Count > 0)
        {
            var rb = new StringBuilder();
            foreach (var r in _tzEngine.LastRejects)
                rb.AppendLine(TzCsvRow(TzSchemaVersion, _tzRunId, "sig_zone_reject",
                    TzFmtTime(r.Time), TzFmtDate(r.SessionDate), _tzSymbol, r.Bar,
                    r.BandLow, r.BandHigh, r.TotalMultiple, r.StrongMultiple,
                    r.Reason, r.CooldownUntilBar, r.RefZoneId, origin, fidelity));
            AppendTzCsv(TzRejectsCsvPath, TzRejectsCsvHeader, rb.ToString());
        }

        // 收盘确认标签登记绘图（回填与实时同路径；盘中预提示不进此表）。
        // 2.36：吸收须过位置门才登记标签（原始方向已全量进 bar_stats）。
        var labelAbsorption = stats.AbsorptionLocationOk ? stats.AbsorptionDirection : string.Empty;
        if (labelAbsorption.Length > 0 || stats.ExhaustionDirection.Length > 0 ||
            stats.ClimaxDirection.Length > 0 || stats.ExhaustionSeqDirection.Length > 0 ||
            stats.BreakoutDirection.Length > 0 || stats.ContinuationDirection.Length > 0)
        {
            _tzBarLabels.RemoveAll(l => l.Bar == stats.Bar);
            _tzBarLabels.Add(new TzBarLabel(
                stats.Bar, stats.High, stats.Low, labelAbsorption, stats.ExhaustionDirection,
                stats.AbsorptionDirection == "Buy" ? stats.AskMultiple12 : stats.BidMultiple12,
                stats.DeltaRatio, stats.TotalVolume, stats.AbsorptionExtremeDistanceAtr,
                stats.ClimaxDirection, stats.TotalMultiple12, stats.ClimaxExtremeDistanceAtr,
                _tzEngine is not null && _tzEngine.LaunchedAbsorptionBars.Contains(stats.Bar),
                stats.ExhaustionSeqDirection, stats.BreakoutDirection, stats.ContinuationDirection,
                stats.Phase, stats.RegimeState));
            if (_tzBarLabels.Count > TzBarLabelCap)
                _tzBarLabels.RemoveRange(0, _tzBarLabels.Count - TzBarLabelCap);
        }
        // 2.42 吸收启动确认后回填原吸收标签（▶ 加深色）；启动 bar 本身无标签行时
        // 上面已按 AbsorptionLaunched 字段处理，标签列表在此同步。
        if (stats.AbsorptionLaunched && stats.AbsorptionLaunchOfBar >= 0)
        {
            for (var i = 0; i < _tzBarLabels.Count; i++)
            {
                if (_tzBarLabels[i].Bar == stats.AbsorptionLaunchOfBar &&
                    !_tzBarLabels[i].AbsorptionLaunched)
                    _tzBarLabels[i] = _tzBarLabels[i] with { AbsorptionLaunched = true };
            }
        }
    }

    private string BuildTzZoneRow(TrappedZone zone) => TzCsvRow(
        TzSchemaVersion,
        _tzRunId,
        zone.TzIsControl ? "sig_zone_control" : "sig_zone",
        zone.TzZoneId,
        TzFmtDate(zone.TzSessionDate),
        zone.TzSymbol,
        zone.TzKind,
        zone.TzQuadrant,
        zone.TzBandLow,
        zone.TzBandHigh,
        zone.TzBandWidthPoints,
        TzFmtTime(zone.TzFormationTime),
        zone.TzFormationBar,
        zone.TzSessionPhase,
        TzFmtTime(zone.TzCandidateTime),
        TzFmtTime(zone.TzEstablishedTime),
        zone.TzEstablishType,
        zone.TzPocPrice,
        zone.TzBandVolume,
        zone.TzBandAskVolume,
        zone.TzBandBidVolume,
        zone.TzBandUnknownVolume,
        zone.TzNetDelta,
        zone.TzDeltaRatio,
        zone.TzVolumeMultiple,
        zone.TzWeakSideMultiple,
        zone.TzTotalVolumeMultiple,
        zone.TzDeltaMultiple,
        zone.TzBaselineBars,
        zone.TzUnknownShare,
        zone.TzDeparturePoints,
        zone.TzDepartureBandWidths,
        zone.TzDepartureAtrMultiple,
        zone.TzAtr14M5,
        zone.TzState,
        zone.TzRetestCount,
        TzFmtTime(zone.TzClosedTime),
        zone.TzCloseReason,
        zone.TzIsControl,
        zone.TzControlOfZoneId,
        zone.TzControlSeed,
        zone.TzOrigin,
        zone.TzBackfillFidelity,
        zone.TzCandidateBar,
        zone.TzEstablishedBar,
        zone.TrappedZoneScore);

    private string BuildTzEventRow(TzZoneEvent zoneEvent)
    {
        var zone = zoneEvent.Zone;
        return TzCsvRow(
            TzSchemaVersion,
            _tzRunId,
            zone.TzIsControl ? "sig_zone_control" : "sig_zone_event",
            zone.TzZoneId,
            TzFmtDate(zone.TzSessionDate),
            zone.TzSymbol,
            zone.TzKind,
            zone.TzQuadrant,
            zone.TzIsControl,
            zone.TzOrigin,
            zone.TzBackfillFidelity,
            zoneEvent.TzEventType,
            TzFmtTime(zoneEvent.TzEventTime),
            zoneEvent.TzEventClose,
            zoneEvent.TzRetestIndex,
            zoneEvent.TzReactionPoints,
            zoneEvent.TzReactionBandWidths,
            zoneEvent.TzCrossedFarEdge,
            zoneEvent.TzBarsToReaction,
            zoneEvent.TzSessionPhase);
    }

    // 追加写 CSV：表头仅文件不存在（或为空）时写（§2，防加列错位教训）；
    // 调用方均已持 _tzLock，此处再锁一层保证任何路径下不交错写。
    private void AppendTzCsv(string path, string header, string rows)
    {
        if (string.IsNullOrEmpty(rows))
            return;
        lock (_tzLock)
        {
            Directory.CreateDirectory(_tzLogDirectory);
            var needsHeader = !File.Exists(path) || new FileInfo(path).Length == 0;
            File.AppendAllText(path, needsHeader ? header + Environment.NewLine + rows : rows);
        }
    }

    private static string TzCsvRow(params object?[] fields) =>
        string.Join(",", fields.Select(TzCsvField));

    private static string TzCsvField(object? value)
    {
        var text = value switch
        {
            null => string.Empty,
            bool b => b ? "1" : "0",
            decimal d => d.ToString("0.########", CultureInfo.InvariantCulture),
            double d => d.ToString("0.########", CultureInfo.InvariantCulture),
            float f => f.ToString("0.########", CultureInfo.InvariantCulture),
            DateTime t => TzFmtTime(t),
            Enum e => e.ToString(),
            string s => s,
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
        };
        return text.IndexOfAny([',', '"', '\n', '\r']) >= 0
            ? "\"" + text.Replace("\"", "\"\"") + "\""
            : text;
    }

    private static string TzFmtDate(DateTime value) =>
        value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string TzFmtTime(DateTime value) =>
        value.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

    private static string TzFmtTime(DateTime? value) =>
        value.HasValue ? TzFmtTime(value.Value) : string.Empty;

    // 信息日志：写 sig_zone_info.log 一行；研究日志可用时同步一份。
    // 本方法自身全捕获，日志失败绝不反噬调用方。
    private void TzLogInfo(string message)
    {
        try
        {
            if (!string.IsNullOrEmpty(_tzLogDirectory))
            {
                Directory.CreateDirectory(_tzLogDirectory);
                File.AppendAllText(
                    Path.Combine(_tzLogDirectory, "sig_zone_info.log"),
                    $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff} SIG_ZONE symbol={_tzSymbol} run={_tzRunId} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // 日志目录不可写时静默，计数仍在 Flush 汇总中可见（若能写出）。
        }

        try
        {
            if (_snapshot is not null && _researchLogger is not null)
                _researchLogger.AppendInfo(_snapshot.SnapshotId, _lastSeenBar, DateTime.UtcNow, $"SIG_ZONE {message}");
        }
        catch
        {
            // 同上，隔离。
        }
    }

    private void TzHandleError(string where, Exception ex)
    {
        var count = Interlocked.Increment(ref _tzErrorCount);
        // 限流：前 20 次全记，之后每 100 次记一行，防逐笔异常刷爆日志。
        if (count <= 20 || count % 100 == 0)
            TzLogInfo($"ERROR where={where} count={count} type={ex.GetType().Name} message={ex.Message}");
    }

    // ------------------------------------------------------------------ 绘制

    private static int TzDrawPriority(TzState state) => state switch
    {
        TzState.Candidate => 1,
        TzState.Established => 2,
        TzState.Retesting => 3,
        _ => 0
    };

    private void DrawTrappedZone(RenderContext context, TzDrawItem item, decimal? currentPrice, int? labelY,
        List<(Rectangle Rect, string Text)> hoverTargets)
    {
        var chart = ChartInfo!;
        var closed = item.State is TzState.Expired or TzState.Invalidated or TzState.Exhausted;

        // 横向自形成 bar（量大 bar 本身）延伸；活跃区至右缘。2.46 定版：
        // 关闭区（手动开 TzDrawExpired 时）截断在关闭 bar；关定版
        // （TzShowOnlyImportant=false）恢复 2.42 全宽。形成 bar 为历史
        // 索引时 GetXByBar 同样可用，越界钳制到 ChartArea。
        var x1 = Math.Clamp(chart.GetXByBar(item.FormationBar, true), ChartArea.X, ChartArea.Right);
        var endBar = item.RetainedClosed ? null : TzZoneDisplayFilter.DrawEndBar(
            item.State, item.FormationBar, item.ClosedBar, TzShowOnlyImportant);
        var x2 = endBar.HasValue
            ? Math.Clamp(chart.GetXByBar(endBar.Value, true), ChartArea.X, ChartArea.Right)
            : ChartArea.Right;
        if (x2 <= x1)
        {
            if (!endBar.HasValue)
                return;
            x2 = Math.Min(ChartArea.Right, x1 + 2); // 截断段至少留 2px 痕迹
            if (x2 <= x1)
                return;
        }

        var yTop = (int)chart.GetYByPrice(item.BandHigh, false);
        var yBottom = (int)chart.GetYByPrice(item.BandLow, false);
        if (yBottom < yTop)
            (yTop, yBottom) = (yBottom, yTop);
        if (yBottom <= yTop)
            yBottom = yTop + 1;
        if (yBottom < ChartArea.Top || yTop > ChartArea.Bottom)
            return;

        var rect = Rectangle.FromLTRB(x1, yTop, x2, yBottom);
        // 2.39 候选区可见性（Qian 确认）：候选方向未定（Kind=Pending）此前画灰色
        // 淡带，实盘几乎看不见、显得显著区画得少。改按象限强侧着色（A/D 买方
        // 主导→支撑青、B/C 卖方主导→阻力橙），虚线边框 + 较低透明度与已确立
        // 区区分；确立后按 Kind 着色转实线。聚合口径不变（候选逐个画）。
        // 2.40：已关闭区统一灰色淡化（不与活跃区抢画面），标签带 ✗。
        var color = closed
            ? Color.Gray
            : item.State == TzState.Candidate
                ? item.Quadrant is "A" or "D" ? Color.FromArgb(0, 191, 165) : Color.OrangeRed
                : item.Kind switch
                {
                    TzKind.Resistance => Color.OrangeRed,
                    TzKind.Support => Color.FromArgb(0, 191, 165),
                    _ => Color.Gray
                };

        // 2.46 定版透明度：关闭区更淡、候选虚线淡色，已确立最实。
        var fillAlpha = closed ? 10 : item.State == TzState.Candidate ? 25 : 45;
        var borderAlpha = closed ? 70 : item.State == TzState.Candidate ? 140 : 190;
        if (!TzShowOnlyImportant)
        {
            fillAlpha = closed ? 15 : item.State == TzState.Candidate ? 35 : 45;
            borderAlpha = closed ? 90 : item.State == TzState.Candidate ? 180 : 190;
        }
        // 2.42 强度分档：弱区（一星）淡化，强区（三星）边框加粗（见 pen 宽度）。
        if (!closed && item.StrengthTier == 1)
        {
            fillAlpha = Math.Max(8, fillAlpha / 2);
            borderAlpha = Math.Max(60, borderAlpha * 2 / 3);
        }
        // 远区淡化：带中心距现价 > 3×形成时 ATR 时透明度降至约 1/3，不抢画面。
        if (currentPrice.HasValue && item.Atr14 > 0m &&
            Math.Abs((item.BandLow + item.BandHigh) / 2m - currentPrice.Value) > 3m * item.Atr14)
        {
            fillAlpha = Math.Max(5, fillAlpha / 3);
            borderAlpha = Math.Max(30, borderAlpha / 3);
        }
        var penWidth = item.State == TzState.Retesting || (!closed && item.StrengthTier == 3) ? 2 : 1;
        var pen = new RenderPen(Color.FromArgb(borderAlpha, color), penWidth);
        if (item.DrawAsLine)
        {
            // 2.38 孤立窄带画 POC 线（该画线时画线，2.40 已关闭窄带同口径）；POC 缺失退回带中心。
            var linePrice = item.PocPrice > 0m ? item.PocPrice : (item.BandLow + item.BandHigh) / 2m;
            var yLine = (int)chart.GetYByPrice(linePrice, false);
            context.DrawLine(pen, x1, yLine, x2, yLine);
        }
        else
        {
            context.FillRectangle(Color.FromArgb(fillAlpha, color), rect);
            if (item.State == TzState.Candidate || closed)
                DrawTzDashedBorder(context, rect, pen);
            else
                context.DrawRectangle(pen, rect);
        }

        var kindLetter = item.Kind switch
        {
            TzKind.Resistance => "R",
            TzKind.Support => "S",
            _ => "?"
        };
        var label = item.Label.Length > 0
            ? item.Label
            : closed
                ? $"{item.ZoneId} {item.Quadrant} {kindLetter} ✗"
                : item.State == TzState.Candidate
                    ? $"{item.ZoneId} {item.Quadrant} ?"
                    : $"{item.ZoneId} {item.Quadrant} {kindLetter} {item.State}"
                        + (item.RetestCount > 0 ? $" x{item.RetestCount}" : string.Empty)
                        + (item.Stars.Length > 0 ? $" {item.Stars}" : string.Empty)
                        + (item.Resonance ? " 共振" : string.Empty);
        var labelX = Math.Min(x1 + 4, Math.Max(ChartArea.X, ChartArea.Right - 150));
        var labelDrawY = labelY ?? rect.Top + 2;
        context.DrawString(label, new RenderFont("Consolas", closed && TzShowOnlyImportant ? 8 : 9),
            Color.FromArgb(closed ? 110 : 220, color), labelX, labelDrawY);
        if (item.Tooltip.Length > 0)
            hoverTargets.Add((new Rectangle(labelX - 2, labelDrawY - 1, 160, 14), item.Tooltip));
    }

    // 2.36 标签改版（Qian 确认 D）：只留「吸收」/「衰竭」两字，颜色 + 位置编码方向；
    // 2.37 按物理语义翻转吸收侧：买吸收（主动买被被动卖吸收，见顶）红、高点上方；
    // 卖吸收（主动卖被被动买吸收，见底）绿、低点下方；衰竭顶紫高点上方、底青低点下方。
    // 2.40 新增「高潮」：顶橙红高点上方、底青绿低点下方，与吸收/衰竭分开统计。
    // 偏移约 3 tick（价格偏移，tick 取品种参数）。同侧双标上下叠放。
    // 盘中预提示灰字「吸收」画在过位置门一侧。鼠标悬停标签显示 tooltip 明细
    // （MouseLocationInfo 命中检测 + RenderContextExtensions.DrawToolTip，ATAS API）。
    // CJK 标签用雅黑防 Consolas 缺字。
    private void DrawTzBarLabels(
        RenderContext context, List<TzBarLabel> labels,
        DateTime? preAlertBucket, string preAlertDirection)
    {
        var chart = ChartInfo!;
        var font = new RenderFont("Microsoft YaHei", 9);
        var buyAbsorptionColor = Color.FromArgb(235, 255, 80, 80);
        var sellAbsorptionColor = Color.FromArgb(235, 0, 200, 120);
        var exhaustionTopColor = Color.FromArgb(235, 186, 85, 211);
        var exhaustionBottomColor = Color.FromArgb(235, 0, 200, 220);
        var climaxTopColor = Color.FromArgb(235, 255, 140, 0);
        var climaxBottomColor = Color.FromArgb(235, 0, 180, 160);
        // 2.42：吸收启动加深色（▶ 后缀）；衰竭序列紫/青深一档与单根衰竭区分；
        // 突破/延续按方向着色（Up 青、Down 橙红）。
        var buyAbsorptionLaunchedColor = Color.FromArgb(255, 255, 30, 30);
        var sellAbsorptionLaunchedColor = Color.FromArgb(255, 0, 230, 110);
        var exhaustionSeqTopColor = Color.FromArgb(235, 150, 60, 200);
        var exhaustionSeqBottomColor = Color.FromArgb(235, 0, 160, 200);
        var breakoutUpColor = Color.FromArgb(235, 0, 220, 180);
        var breakoutDownColor = Color.FromArgb(235, 255, 110, 60);
        var tickOffset = (_tzEngine?.Params.TickSize ?? 0.25m) * 3m;
        const int textHeight = 14;

        // 2.52 标签归属（Qian 确认）：先收集全部标签，居中于所属 bar、
        // 同侧相邻错开，再画竖引线（bar 极值→标签）+ 标签。
        var items = new List<(int X, int AnchorY, int BaseY, bool IsTop,
            string Text, Color Color, string Tooltip, int Grade)>();

        void AddLabel(int x, int anchorY, int baseY, bool isTop,
            string text, Color color, string tooltip, int grade = 0) =>
            items.Add((x, anchorY, baseY, isTop, text, color, tooltip, grade));

        // 2.75 显示过滤（纯绘制）：反转按星级门槛，突破/延续视为 2 星级。
        // 所有指标/一星及以上=全部星级+突破/延续；二星及以上=★★★/★★+突破/延续；
        // 三星=只 ★★★。盘中预提示不属星级体系，口径不变照常画。
        bool ShowReversal(int grade) => TzLabelFilter switch
        {
            TzLabelDisplayFilter.三星 => grade >= 3,
            TzLabelDisplayFilter.二星及以上 => grade >= 2,
            _ => true, // 一星及以上 / 所有指标
        };
        bool showBreakoutContinuation = TzLabelFilter != TzLabelDisplayFilter.三星;

        // 2.72 反转强度分级（Qian 确认）：同向信号 ±3 根内共振判定。
        // 2.73 高潮+衰竭共振升三星（回放 win 72% 最高）。
        // ★★★ 高潮+吸收 / 高潮+衰竭共振，或强吸收（Transition+距极值≤0.5ATR+总倍数≥2）叠衰竭；
        // ★★ 单高潮或强吸收单出；★ 普通吸收/衰竭单出。美盘吸收无共振降一级。
        // 2.76 准确性第一批（Qian 确认，纯显示）：①★★★ 再叠强吸收条件升最高层
        // ★★★★（离线仅 1 个聚类事件 n=3 锚点、win100% 未验证，tooltip 注明）；
        // ③MNQ 图自有反转信号降一级灰显并注「以NQ为准」（跨品种信号未共享，
        // 各图实例独立、无 NQ 信号数据）；④区带放行吸收（距极值>1.5ATR 靠已确立
        // 区带过位置门）标「区内吸收」，无共振时灰显。
        var isMnqChart = TzInstrumentParams.ParseRoot(_tzSymbol) == "MNQ";
        (int Grade, string Detail, bool ZoneAbsorptionOnly) ReversalGrade(TzBarLabel anchor, bool isTop)
        {
            bool HasAbsorption(TzBarLabel l) => isTop ? l.Absorption == "Buy" : l.Absorption == "Sell";
            bool HasClimax(TzBarLabel l) => l.Climax == (isTop ? "Top" : "Bottom");
            bool HasExhaustion(TzBarLabel l) =>
                l.Exhaustion is "Both" || l.Exhaustion == (isTop ? "Top" : "Bottom") ||
                l.ExhaustionSeq == (isTop ? "Top" : "Bottom");
            // 2.79分层: 总倍数≥2不再单独升星(离线win50%<1.5-2的63%);
            // 强吸收=Transition+贴极值。Launch启动/GC/美盘前吸收升权(见下)。
            bool IsStrongAbsorption(TzBarLabel l) => HasAbsorption(l) &&
                l.RegimeState == "Transition" && l.ExtremeDistanceAtr >= 0m &&
                l.ExtremeDistanceAtr <= 0.5m;

            var window = labels.Where(l => Math.Abs(l.Bar - anchor.Bar) <= 3).ToList();
            var hasAbsorption = window.Any(HasAbsorption);
            var hasClimax = window.Any(HasClimax);
            var hasExhaustion = window.Any(HasExhaustion);
            var hasSeq = window.Any(l => l.ExhaustionSeq == (isTop ? "Top" : "Bottom"));
            var strongAbsorption = window.Any(IsStrongAbsorption);
            // 2.76④：锚点吸收靠区带放行（距极值>1.5ATR）标「区内吸收」。
            var anchorZoneAbsorption = HasAbsorption(anchor) && anchor.ExtremeDistanceAtr > 1.5m;
            var parts = new List<string>();
            if (hasClimax) parts.Add("高潮");
            if (hasAbsorption) parts.Add(strongAbsorption ? "强吸收"
                : anchorZoneAbsorption ? "区内吸收" : "吸收");
            if (hasExhaustion) parts.Add(hasSeq ? "衰竭序" : "衰竭");
            var detail = string.Join("+", parts);

            int grade;
            if ((hasClimax && (hasAbsorption || hasExhaustion)) || (strongAbsorption && hasExhaustion))
                grade = 3;
            else if (hasClimax || strongAbsorption)
                grade = 2;
            else
                grade = 1;
            // 2.79吸收分层: 已启动吸收(Launch新门离线win79%)单出升★★,
            // 与高潮/衰竭共振升★★★; GC吸收(win76%)/美盘前吸收(win88%)单出升★★。
            bool launchedAbsorption = window.Any(l => HasAbsorption(l) && l.AbsorptionLaunched);
            if (launchedAbsorption)
                grade = Math.Max(grade, (hasClimax || hasExhaustion) ? 3 : 2);
            else if (HasAbsorption(anchor) && !hasClimax && !hasExhaustion &&
                     (TzInstrumentParams.ParseRoot(_tzSymbol) == "GC" || anchor.Phase == "美盘前"))
                grade = Math.Max(grade, 2);
            // 美盘吸收无共振且未启动降一级（美盘吸收 win45%, 需共振才标强）。
            if (anchor.Phase == "美盘" && HasAbsorption(anchor) && !hasClimax && !hasExhaustion &&
                !launchedAbsorption)
                grade = Math.Max(1, grade - 1);
            // 2.76①：★★★ 再叠强吸收（Transition+距极值≤0.5ATR+总倍数≥2）= 最高层。
            if (grade == 3 && strongAbsorption)
                grade = 4;
            return (grade, detail, anchorZoneAbsorption && !hasClimax && !hasExhaustion);
        }

        foreach (var label in labels)
        {
            var x = chart.GetXByBar(label.Bar, false); // 2.53: false=bar middle (true=start edge, caused offset)
            if (x < ChartArea.X || x > ChartArea.Right)
                continue;
            var anchorAbove = (int)chart.GetYByPrice(label.High, false);
            var anchorBelow = (int)chart.GetYByPrice(label.Low, false);
            var yBelow = (int)chart.GetYByPrice(label.Low - tickOffset, false) + 2;
            var yAbove = (int)chart.GetYByPrice(label.High + tickOffset, false) - textHeight - 2;
            var detail =
                $"强侧倍数 {label.StrongMultiple:0.00}x  delta比率 {label.DeltaRatio:P0}\n" +
                $"总量 {label.TotalVolume:0}  距session极值 {label.ExtremeDistanceAtr:0.00} ATR";

            // 2.72 同侧反转信号合并为一条分级标签（星级+共振明细），
            // 贴信号 K 线；强醒目（大字加粗亮色）、弱灰小字。
            foreach (var isTop in new[] { true, false })
            {
                var hasOwn = isTop
                    ? label.Absorption == "Buy" || label.Climax == "Top" ||
                      label.Exhaustion is "Top" or "Both" || label.ExhaustionSeq == "Top"
                    : label.Absorption == "Sell" || label.Climax == "Bottom" ||
                      label.Exhaustion is "Bottom" or "Both" || label.ExhaustionSeq == "Bottom";
                if (!hasOwn)
                    continue;
                var (grade, resonance, zoneAbsorptionOnly) = ReversalGrade(label, isTop);
                // 2.76③：MNQ 自有信号降一级（过滤按降后星级），灰显注以 NQ 为准。
                var displayGrade = isMnqChart ? Math.Max(1, grade - 1) : grade;
                if (!ShowReversal(displayGrade))
                    continue; // 2.75 显示过滤：低于所选星级不画（日志照常全记）
                var stars = displayGrade switch { 4 => "★★★★", 3 => "★★★", 2 => "★★", _ => "★" };
                var launched = label.AbsorptionLaunched && label.Absorption.Length > 0 ? "▶" : string.Empty;
                // 2.73 方向醒目提示（Qian 确认）：顶反转=▼做空红、底反转=▲做多绿。
                var direction = isTop ? "▼做空" : "▲做多";
                var text = $"{stars} {direction} {resonance}{launched}" +
                    (isMnqChart ? "·以NQ为准" : string.Empty);
                var color = displayGrade switch
                {
                    4 => isTop ? Color.FromArgb(255, 255, 90, 90) : Color.FromArgb(255, 60, 255, 150),
                    3 => isTop ? Color.FromArgb(255, 255, 165, 165) : Color.FromArgb(255, 150, 255, 195),
                    2 => isTop ? Color.FromArgb(245, 255, 195, 180) : Color.FromArgb(245, 175, 245, 205),
                    _ => isTop ? Color.FromArgb(220, 230, 195, 195) : Color.FromArgb(220, 195, 230, 210),
                };
                // 2.76③④灰显：MNQ 自有信号、区内吸收无共振。
                if (isMnqChart || zoneAbsorptionOnly)
                    color = Color.FromArgb(210, 165, 165, 165);
                var gradeName = grade switch
                { 4 => "最高层复合", 3 => "强反转", 2 => "中反转", _ => "弱反转" };
                var tooltip = $"{gradeName}（{(isTop ? "顶" : "底")}）{resonance}" +
                    $"{(label.AbsorptionLaunched ? "·吸收已启动" : string.Empty)}\n{detail}\n" +
                    $"总量倍数 {label.TotalMultiple12:0.00}x  Regime {label.RegimeState}  {label.Phase}" +
                    (grade == 4 ? "\n最高层=★★★+强吸收条件，离线仅1个聚类事件未验证" : string.Empty) +
                    (isMnqChart ? "\nMNQ自有信号已降一级灰显，以NQ图信号为准" : string.Empty) +
                    (zoneAbsorptionOnly ? "\n区内吸收：靠已确立区带放行，非贴极值" : string.Empty);
                if (isTop)
                {
                    AddLabel(x, anchorAbove, yAbove, true, text, color, tooltip, displayGrade);
                    yAbove -= textHeight + 4;
                }
                else
                {
                    AddLabel(x, anchorBelow, yBelow, false, text, color, tooltip, displayGrade);
                    yBelow += textHeight + 4;
                }
            }
            // 2.74 突破/延续方向标识（Qian 确认）：▲做多绿/▼做空红，grade=2 与反转同等醒目。
            if (showBreakoutContinuation && label.Breakout.Length > 0)
            {
                var breakoutDetail = $"总量倍数 {label.TotalMultiple12:0.00}x  delta比率 {label.DeltaRatio:P0}";
                if (label.Breakout == "Up")
                {
                    AddLabel(x, anchorAbove, yAbove, true, "▲做多 突破", Color.FromArgb(255, 150, 255, 195), $"动能突破（上）\n{breakoutDetail}", 2);
                    yAbove -= textHeight + 4;
                }
                else
                {
                    AddLabel(x, anchorBelow, yBelow, false, "▼做空 突破", Color.FromArgb(255, 255, 165, 165), $"动能突破（下）\n{breakoutDetail}", 2);
                    yBelow += textHeight + 4;
                }
            }
            if (showBreakoutContinuation && label.Continuation.Length > 0)
            {
                if (label.Continuation == "Up")
                {
                    AddLabel(x, anchorAbove, yAbove, true, "▲做多 延续", Color.FromArgb(245, 175, 245, 205), "被套延续（上）", 2);
                    yAbove -= textHeight + 4;
                }
                else
                {
                    AddLabel(x, anchorBelow, yBelow, false, "▼做空 延续", Color.FromArgb(245, 255, 195, 180), "被套延续（下）", 2);
                    yBelow += textHeight + 4;
                }
            }
        }

        // 盘中预提示同归属画法（灰字 + 引线），并入同一错开布局。
        if (preAlertBucket.HasValue && CurrentBar >= 1)
        {
            var forming = GetCandle(CurrentBar - 1);
            if (forming is not null)
            {
                var bucketTicks = 5L * TimeSpan.TicksPerMinute;
                var formingBucket = new DateTime(forming.Time.Ticks - forming.Time.Ticks % bucketTicks, forming.Time.Kind);
                if (formingBucket == preAlertBucket.Value)
                {
                    var x = chart.GetXByBar(CurrentBar - 1, false); // 2.53 bar middle
                    if (x >= ChartArea.X && x <= ChartArea.Right)
                    {
                        var isTop = preAlertDirection == "Buy";
                        var anchorY = (int)chart.GetYByPrice(isTop ? forming.High : forming.Low, false);
                        var baseY = isTop
                            ? (int)chart.GetYByPrice(forming.High + tickOffset, false) - textHeight - 2
                            : (int)chart.GetYByPrice(forming.Low - tickOffset, false) + 2;
                        AddLabel(x, anchorY, baseY, isTop, "吸收",
                            Color.FromArgb(200, 160, 160, 160), string.Empty);
                    }
                }
            }
        }

        RenderFont GradeFont(int grade) => grade switch
        {
            4 => new RenderFont("Microsoft YaHei", 12, FontStyle.Bold),
            3 => new RenderFont("Microsoft YaHei", 11, FontStyle.Bold),
            2 => new RenderFont("Microsoft YaHei", 10, FontStyle.Bold),
            _ => font,
        };
        var widths = items.Select(it =>
            Math.Max(1, (int)Math.Ceiling((double)context.MeasureString(it.Text, GradeFont(it.Grade)).Width))).ToList();
        var layout = TzLabelLayout.StaggerYs(
            items.Select((it, i) => (it.X, widths[i], it.BaseY, it.IsTop)).ToList(),
            textHeight + 2);
        var hoverTargets = new List<(Rectangle Rect, string Text)>();
        for (var i = 0; i < items.Count; i++)
        {
            var it = items[i];
            var y = layout[i];
            if (y < ChartArea.Top || y > ChartArea.Bottom - textHeight)
                continue;
            var left = TzLabelLayout.CenteredLeft(it.X, widths[i]);
            // 竖引线：bar 极值 → 标签近边，同色 alpha 160 宽 1。
            var labelEdgeY = it.IsTop ? y + textHeight : y;
            if (Math.Abs(labelEdgeY - it.AnchorY) > 1)
            {
                // 2.53 Qian: dashed connector aligned to bar center.
                var pen = new RenderPen(Color.FromArgb(160, it.Color), 1);
                var y0 = Math.Min(it.AnchorY, labelEdgeY);
                var y1 = Math.Max(it.AnchorY, labelEdgeY);
                for (var yy = y0; yy < y1; yy += 7)
                    context.DrawLine(pen, it.X, yy, it.X, Math.Min(yy + 4, y1));
            }
            context.FillRectangle(Color.FromArgb(150, 10, 12, 18),
                new Rectangle(left - 3, y - 1, widths[i] + 6, textHeight + 2));
            context.DrawString(it.Text, GradeFont(it.Grade), it.Color, left, y);
            if (it.Tooltip.Length > 0)
                hoverTargets.Add((new Rectangle(
                    left - 2, y - 1, widths[i] + 4, textHeight + 2), it.Tooltip));
        }

        DrawTzLabelTooltip(context, hoverTargets);
    }

    // 鼠标悬停标签时画 tooltip。MouseLocationInfo 为 Indicator 公开属性；
    // LastPosition 为图表坐标系像素位置，与标签矩形同坐标系。
    // 异常全捕获：tooltip 失败不影响标签与记录。
    private void DrawTzLabelTooltip(
        RenderContext context, List<(Rectangle Rect, string Text)> hoverTargets)
    {
        try
        {
            if (hoverTargets.Count == 0)
                return;
            var mouse = MouseLocationInfo;
            if (mouse is null || mouse.IsMouseLeave)
                return;
            var pos = mouse.LastPosition;
            foreach (var (rect, text) in hoverTargets)
            {
                if (!rect.Contains(pos))
                    continue;
                var info = new TooltipInfo(
                    text,
                    rect.Right + 6,
                    rect.Top,
                    Color.FromArgb(255, 90, 90, 90),
                    Color.FromArgb(240, 30, 30, 30),
                    Color.FromArgb(255, 235, 235, 235),
                    new RenderFont("Microsoft YaHei", 10));
                RenderContextExtensions.DrawToolTip(context, in info);
                return;
            }
        }
        catch (Exception ex)
        {
            TzHandleError("DrawTooltip", ex);
        }
    }

    private static void DrawTzDashedBorder(RenderContext context, Rectangle rect, RenderPen pen)
    {
        const int dash = 6;
        for (var x = rect.Left; x < rect.Right; x += dash * 2)
        {
            context.DrawLine(pen, x, rect.Top, Math.Min(x + dash, rect.Right), rect.Top);
            context.DrawLine(pen, x, rect.Bottom, Math.Min(x + dash, rect.Right), rect.Bottom);
        }
        for (var y = rect.Top; y < rect.Bottom; y += dash * 2)
        {
            context.DrawLine(pen, rect.Left, y, rect.Left, Math.Min(y + dash, rect.Bottom));
            context.DrawLine(pen, rect.Right, y, rect.Right, Math.Min(y + dash, rect.Bottom));
        }
    }
}
