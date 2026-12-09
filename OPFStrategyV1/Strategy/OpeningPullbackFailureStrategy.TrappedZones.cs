using ATAS.Indicators;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;
using OPFStrategyV1.Core.MarketData;
using OPFStrategyV1.Core.Versions;
using OPFStrategyV1.Zones;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text;

namespace OPFStrategyV1.Strategy;

// TrappedZone 集成层（规格 docs/reviews/TRAPPED-ZONE-AGGREGATION-SPEC-2026-12-09.md §1/§4.8/§4.9/§7/§8）。
//
// 硬边界（§1.2）：本文件只做聚合喂数 + 记录 + 历史回填 + 绘制。
// 不读、不写任何路径的下单/止盈/止损/门禁状态，不进入任何评分；
// 全部入口 try/catch 全捕获隔离，异常只计数 + 写日志，绝不穿透执行链。
// 开关 EnableTrappedZoneRecording 关闭时零行为（Initialize/Record/Update/Draw 直接返回）。
//
// 判定引擎在 OPFStrategyV1.Zones.TrappedZoneEngine（独立实现），本层只按契约调用：
// 逐笔 AddTrade、回填逐价位 AddBarLevel、M5 收盘 OnBarClose、bin 快照 GetBinSnapshot。
// 带内净主动成交方向是套牢库存的代理变量，不是库存实测（规格代理变量声明）。
public sealed partial class OpeningPullbackFailureStrategy
{
    private const int TzSchemaVersion = 2; // 2.31：加 TzRunId/TzDeltaRatioFull/TzNetDeltaLate，TzP90→TzP92，CSV 按品种分文件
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
    private readonly HashSet<DateTime> _tzFinalBinsExported = new();

    private readonly record struct TzTradeFingerprint(DateTime Time, decimal Price, decimal Volume, TzTradeDirection Direction);

    private sealed record TzDrawItem(
        string ZoneId, TzKind Kind, TzState State, decimal BandLow, decimal BandHigh,
        int CandidateBar, int? ClosedBar, int RetestCount);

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
                _tzFinalBinsExported.Clear();

                var symbol = _snapshot?.InstrumentProfile.Instrument;
                if (string.IsNullOrWhiteSpace(symbol))
                    symbol = Security?.Code ?? "UNKNOWN";
                _tzSymbol = symbol;
                // 运行批次号（2.31）：重启追加同文件时靠 TzRunId 去重，
                // 格式 yyyyMMddHHmmss-短随机（UTC）。
                _tzRunId = $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..21];
                _tzEngine = new TrappedZoneEngine(symbol);
                _tzLogDirectory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    StrategyVersions.PlatformDataDirectory, "StrategyLogs", "OPFStrategyV1");
                Directory.CreateDirectory(_tzLogDirectory);

                BackfillTrappedZones();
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

                _tzEngine.AddTrade(TzSessionOf(trade.Time), trade.Time, trade.Price, trade.Volume, direction);
                _tzTradeCount++;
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

                // session 切换：先导出上一 session 的 bin 快照（§3.2 逐价位原始量保留），
                // 再处理新 session 首根收盘 bar。引擎保留当前 + 前一 session，
                // 此刻上一 session 快照仍可取。
                if (_tzLiveSession.HasValue && _tzLiveSession.Value != session)
                    ExportTzBins(_tzLiveSession.Value, "SessionSwitch", candle.Time, finalExport: true);
                _tzLiveSession = session;

                // ProcessClosedBar 中 _recentCandles 尚未追加当前 bar，
                // CalculateAtr14(candle) 内部 concat 当前 bar，口径为含当前 bar 的 M5 ATR14（§4.3）。
                var atr14 = CalculateAtr14(candle);
                var events = _tzEngine.OnBarClose(
                    new TzBarInput(candle.Bar, candle.Time, candle.Open, candle.High, candle.Low, candle.Close, atr14, session),
                    TzOrigin.Live, "Tick");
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
            lock (_tzLock)
            {
                if (_tzEngine is null)
                    return;
                items = _tzEngine.Zones
                    .Where(z => !z.TzIsControl)
                    .Where(z => z.TzState is TzState.Candidate or TzState.Established or TzState.Retesting
                        || TzDrawExpired)
                    .Select(z => new TzDrawItem(
                        z.TzZoneId, z.TzKind, z.TzState, z.TzBandLow, z.TzBandHigh, z.TzCandidateBar,
                        _tzClosedBarByZone.TryGetValue((z.TzSessionDate, z.TzZoneId), out var closedBar) ? closedBar : null,
                        z.TzRetestCount))
                    .ToList();
            }

            // 已注销先画、成立区后画，保证有效区在最上层。
            foreach (var item in items.OrderBy(x => TzDrawPriority(x.State)))
            {
                try
                {
                    DrawTrappedZone(context, item);
                }
                catch (Exception ex)
                {
                    TzHandleError("DrawZone", ex);
                }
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

                if (_tzLiveSession.HasValue)
                    ExportTzBins(_tzLiveSession.Value, "Flush", DateTime.UtcNow, finalExport: true);

                TzLogInfo(
                    $"FLUSH trades={_tzTradeCount} dedupSkipped={_tzDedupSkipped} " +
                    $"backfillOverlapSkipped={_tzBackfillOverlapSkipped} errors={_tzErrorCount} " +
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

            var tickBars = 0;
            var approxBars = 0;
            var eventCount = 0;
            var barErrors = 0;
            DateTime? previousBackfillSession = null;
            foreach (var (bar, source, candle, session, _) in windowBars)
            {
                try
                {
                    // 回填内跨 session：先导出上一 session 的 bin 结束快照，
                    // 引擎只保留当前 + 前一 session，拖到回填结束就取不回更早的。
                    if (previousBackfillSession.HasValue && previousBackfillSession.Value != session)
                        ExportTzBins(previousBackfillSession.Value, "SessionSwitch", candle.Time, finalExport: true);
                    previousBackfillSession = session;

                    // ATR 只用该 bar 之前已见 candles + 当前 bar（与实时同口径）。
                    var atr14 = CalculateAtr14(candle, seenCandles);
                    var fidelity = FeedTzBackfillBarLevels(source, candle, session)
                        ? "Tick"
                        : "BarApprox";
                    if (fidelity == "Tick") tickBars++; else approxBars++;

                    var events = _tzEngine.OnBarClose(
                        new TzBarInput(bar, candle.Time, candle.Open, candle.High, candle.Low, candle.Close, atr14, session),
                        TzOrigin.Backfill, fidelity);
                    eventCount += events.Count;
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

        // 退化 BarApprox：bar 总量在 [Low, High] 的 1 点 bin 间均分，
        // Ask/Bid/Betweens 总量按 bin 量占比（即均分）分摊。bin 边界对齐整数点（§3.2），
        // AddBarLevel 传 bin 下沿整数点。
        if (candle.Volume <= 0m || candle.High < candle.Low)
            return false;

        var firstBin = Math.Floor(candle.Low);
        var lastBin = Math.Floor(candle.High);
        var binCount = (int)(lastBin - firstBin) + 1;
        if (binCount <= 0 || binCount > TzBarApproxBinCap)
            return false;

        var volumePerBin = candle.Volume / binCount;
        var askPerBin = source.Ask / binCount;
        var bidPerBin = source.Bid / binCount;
        var unknownPerBin = source.Betweens / binCount;
        for (var i = 0; i < binCount; i++)
        {
            _tzEngine!.AddBarLevel(
                session, candle.Time, firstBin + i, volumePerBin,
                askPerBin, bidPerBin, unknownPerBin, 0L);
        }
        return false;
    }

    // ------------------------------------------------------------------ 日志

    // 2.31：CSV 按品种分文件，NQ/MNQ 双实例不再写同一文件重复记行/互相锁文件。
    private string TzFileSymbol => string.IsNullOrWhiteSpace(_tzSymbol)
        ? "UNKNOWN"
        : new string(_tzSymbol.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
    private string TzZonesCsvPath => Path.Combine(_tzLogDirectory, $"trapped_zones_{TzFileSymbol}.csv");
    private string TzEventsCsvPath => Path.Combine(_tzLogDirectory, $"trapped_zone_events_{TzFileSymbol}.csv");
    private string TzBinsCsvPath => Path.Combine(_tzLogDirectory, $"trapped_zone_bins_{TzFileSymbol}.csv");

    private const string TzZonesCsvHeader =
        "TzSchemaVersion,TzRunId,TzLogKind,TzZoneId,TzSessionDate,TzSymbol,TzKind,TzBandLow,TzBandHigh," +
        "TzBandWidthPoints,TzCandidateTime,TzEstablishedTime,TzBandVolume,TzBandAskVolume,TzBandBidVolume," +
        "TzBandUnknownVolume,TzNetDelta,TzDeltaRatio,TzDeltaRatioFull,TzNetDeltaLate,TzUnknownShare,TzDensityRatio,TzP92BinVolume,TzGrade," +
        "TzDeparturePoints,TzDepartureBandWidths,TzDepartureAtrMultiple,TzAtr14M5,TzState,TzRetestCount," +
        "TzClosedTime,TzCloseReason,TzIsControl,TzControlOfZoneId,TzControlSeed,TzOrigin,TzBackfillFidelity," +
        "TzCandidateBar,TzEstablishedBar,TrappedZoneScore";

    private const string TzEventsCsvHeader =
        "TzSchemaVersion,TzRunId,TzLogKind,TzZoneId,TzSessionDate,TzSymbol,TzKind,TzIsControl,TzOrigin," +
        "TzBackfillFidelity,TzEventType,TzEventTime,TzEventClose,TzRetestIndex,TzReactionPoints," +
        "TzReactionBandWidths,TzCrossedFarEdge,TzBarsToReaction,TzSessionPhase";

    private const string TzBinsCsvHeader =
        "TzSchemaVersion,TzRunId,TzExportTime,TzExportReason,TzSessionDate,TzSymbol,TzBinLow,TzBinVolume," +
        "TzBinAskVolume,TzBinBidVolume,TzBinUnknownVolume,TzBinFirstTradeTime,TzBinLastTradeTime,TzBinTradeCount";

    // 区状态变更事件时写区登记行（追加行保审计，§7.1）+ 事件行（§7.2）。
    // 成立事件另触发该 session 的 bin 快照导出（§3.2 成立时点一份）。
    private void WriteTzEvents(IReadOnlyList<TzZoneEvent> events, int barIndex, DateTime barTime)
    {
        if (events is null || events.Count == 0)
            return;

        var zoneRows = new StringBuilder();
        var eventRows = new StringBuilder();
        var establishedSessions = new HashSet<DateTime>();

        foreach (var zoneEvent in events)
        {
            var zone = zoneEvent.Zone;
            if (zone.TzState is TzState.Expired or TzState.Invalidated or TzState.Exhausted)
                _tzClosedBarByZone[(zone.TzSessionDate, zone.TzZoneId)] = barIndex;

            zoneRows.AppendLine(BuildTzZoneRow(zone));
            eventRows.AppendLine(BuildTzEventRow(zoneEvent));

            if (!zone.TzIsControl
                && string.Equals(zoneEvent.TzEventType, "Established", StringComparison.OrdinalIgnoreCase))
            {
                establishedSessions.Add(zone.TzSessionDate);
            }
        }

        AppendTzCsv(TzZonesCsvPath, TzZonesCsvHeader, zoneRows.ToString());
        AppendTzCsv(TzEventsCsvPath, TzEventsCsvHeader, eventRows.ToString());

        foreach (var session in establishedSessions)
            ExportTzBins(session, "Established", barTime, finalExport: false);
    }

    private string BuildTzZoneRow(TrappedZone zone) => TzCsvRow(
        TzSchemaVersion,
        _tzRunId,
        zone.TzIsControl ? "trapped_zone_control" : "trapped_zone",
        zone.TzZoneId,
        TzFmtDate(zone.TzSessionDate),
        zone.TzSymbol,
        zone.TzKind,
        zone.TzBandLow,
        zone.TzBandHigh,
        zone.TzBandWidthPoints,
        TzFmtTime(zone.TzCandidateTime),
        TzFmtTime(zone.TzEstablishedTime),
        zone.TzBandVolume,
        zone.TzBandAskVolume,
        zone.TzBandBidVolume,
        zone.TzBandUnknownVolume,
        zone.TzNetDelta,
        zone.TzDeltaRatio,
        zone.TzDeltaRatioFull,
        zone.TzNetDeltaLate,
        zone.TzUnknownShare,
        zone.TzDensityRatio,
        zone.TzP92BinVolume,
        zone.TzGrade,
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
            zone.TzIsControl ? "trapped_zone_control" : "trapped_zone_event",
            zone.TzZoneId,
            TzFmtDate(zone.TzSessionDate),
            zone.TzSymbol,
            zone.TzKind,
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

    // session 级 bin 分布快照导出（成立时 / session 切换 / Flush），
    // 支撑离线改阈值重算（§3.2）。finalExport 的 session 只导出一次，防 Flush 与切换重复。
    private void ExportTzBins(DateTime session, string reason, DateTime exportTime, bool finalExport)
    {
        try
        {
            if (_tzEngine is null)
                return;
            if (finalExport && !_tzFinalBinsExported.Add(session))
                return;

            var bins = _tzEngine.GetBinSnapshot(session);
            if (bins is null || bins.Count == 0)
            {
                TzLogInfo($"BINS_EXPORT_EMPTY session={TzFmtDate(session)} reason={reason}");
                return;
            }

            var symbol = !string.IsNullOrWhiteSpace(_tzSymbol)
                ? _tzSymbol
                : _snapshot?.InstrumentProfile.Instrument ?? string.Empty;
            var rows = new StringBuilder();
            foreach (var bin in bins.OrderBy(x => x.TzBinLow))
            {
                rows.AppendLine(TzCsvRow(
                    TzSchemaVersion,
                    _tzRunId,
                    TzFmtTime(exportTime),
                    reason,
                    TzFmtDate(bin.TzSessionDate),
                    symbol,
                    bin.TzBinLow,
                    bin.TzBinVolume,
                    bin.TzBinAskVolume,
                    bin.TzBinBidVolume,
                    bin.TzBinUnknownVolume,
                    TzFmtTime(bin.TzBinFirstTradeTime),
                    TzFmtTime(bin.TzBinLastTradeTime),
                    bin.TzBinTradeCount));
            }
            AppendTzCsv(TzBinsCsvPath, TzBinsCsvHeader, rows.ToString());
            TzLogInfo($"BINS_EXPORT session={TzFmtDate(session)} reason={reason} bins={bins.Count}");
        }
        catch (Exception ex)
        {
            TzHandleError("ExportBins", ex);
        }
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

    // 信息日志：写 trapped_zone_info.log 一行；研究日志可用时同步一份。
    // 本方法自身全捕获，日志失败绝不反噬调用方。
    private void TzLogInfo(string message)
    {
        try
        {
            if (!string.IsNullOrEmpty(_tzLogDirectory))
            {
                Directory.CreateDirectory(_tzLogDirectory);
                File.AppendAllText(
                    Path.Combine(_tzLogDirectory, "trapped_zone_info.log"),
                    $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff} TRAPPED_ZONE symbol={_tzSymbol} run={_tzRunId} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // 日志目录不可写时静默，计数仍在 Flush 汇总中可见（若能写出）。
        }

        try
        {
            if (_snapshot is not null && _researchLogger is not null)
                _researchLogger.AppendInfo(_snapshot.SnapshotId, _lastSeenBar, DateTime.UtcNow, $"TRAPPED_ZONE {message}");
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

    private void DrawTrappedZone(RenderContext context, TzDrawItem item)
    {
        var chart = ChartInfo!;
        var closed = item.State is TzState.Expired or TzState.Invalidated or TzState.Exhausted;

        // 横向自候选 bar 延伸至右缘；已注销（仅 TzDrawExpired 时画）延伸至关闭 bar。
        // 回填区候选 bar 为历史索引，GetXByBar 同样可用，越界钳制到 ChartArea。
        var x1 = Math.Clamp(chart.GetXByBar(item.CandidateBar, true), ChartArea.X, ChartArea.Right);
        var x2 = closed && item.ClosedBar.HasValue
            ? Math.Clamp(chart.GetXByBar(item.ClosedBar.Value, true), ChartArea.X, ChartArea.Right)
            : ChartArea.Right;
        if (x2 <= x1)
            return;

        var yTop = (int)chart.GetYByPrice(item.BandHigh, false);
        var yBottom = (int)chart.GetYByPrice(item.BandLow, false);
        if (yBottom < yTop)
            (yTop, yBottom) = (yBottom, yTop);
        if (yBottom <= yTop)
            yBottom = yTop + 1;
        if (yBottom < ChartArea.Top || yTop > ChartArea.Bottom)
            return;

        var rect = Rectangle.FromLTRB(x1, yTop, x2, yBottom);
        var color = item.Kind switch
        {
            TzKind.Resistance => Color.OrangeRed,
            TzKind.Support => Color.FromArgb(0, 191, 165),
            _ => Color.Gray
        };

        var fillAlpha = closed ? 15 : item.State == TzState.Candidate ? 25 : 45;
        var borderAlpha = closed ? 90 : item.State == TzState.Candidate ? 140 : 190;
        context.FillRectangle(Color.FromArgb(fillAlpha, color), rect);

        var pen = new RenderPen(Color.FromArgb(borderAlpha, color), item.State == TzState.Retesting ? 2 : 1);
        if (item.State == TzState.Candidate || closed)
            DrawTzDashedBorder(context, rect, pen);
        else
            context.DrawRectangle(pen, rect);

        var kindLetter = item.Kind switch
        {
            TzKind.Resistance => "R",
            TzKind.Support => "S",
            _ => "?"
        };
        var label = $"{item.ZoneId} {kindLetter} {item.State}"
            + (item.RetestCount > 0 ? $" x{item.RetestCount}" : string.Empty);
        var labelX = Math.Min(x1 + 4, Math.Max(ChartArea.X, ChartArea.Right - 150));
        context.DrawString(label, new RenderFont("Consolas", 9), Color.FromArgb(220, color), labelX, rect.Top + 2);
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
