using OPFStrategyV1.Core.MarketData;
using OPFStrategyV1.Core.Signals;
using OPFStrategyV1.Research;
using System.Text;

namespace OPFStrategyV1.Strategy;

public sealed partial class OpeningPullbackFailureStrategy
{
    private string _lastLiquiditySpikeHudText = "-";

    private sealed record LiquiditySpikeObservation(
        string EventType,
        TradeSide Side,
        decimal RelativeVolume20,
        decimal DeltaRatio,
        decimal PriceMoveAtr,
        decimal CloseLocation);

    // 2.35：旧显著区子系统删除后，微观上下文只保留量价毛刺/大单/吸收字段，
    // 区相关字段随子系统一并移除，Expectation 恒为 Neutral。
    private sealed record CandidateMicroContext(
        string EventType,
        string EventSide,
        decimal RelativeVolume20,
        decimal DeltaRatio,
        decimal PriceMoveAtr,
        decimal CloseLocation,
        decimal BigTradeThreshold,
        int BigTradeCount,
        int BigTradePriceClusters,
        decimal BigTradeVolume,
        bool AbsorptionLong,
        bool AbsorptionShort,
        string IcebergAvailability,
        string Expectation);

    private CandidateMicroContext BuildCandidateMicroContext(CandidateSignal signal, OpfCandle candle, string researchPath, decimal risk)
    {
        var side = signal.Side;
        var barEnd = candle.Time.AddMinutes(5);
        var current = _footprintTrades.Where(x => x.Time >= candle.Time && x.Time < barEnd).ToArray();
        var history = _footprintTrades.Where(x => x.Time >= candle.Time.AddMinutes(-15) && x.Time < candle.Time).Select(x => x.Volume).OrderBy(x => x).ToArray();
        var spike = BuildLiquiditySpikeObservation(candle, side);
        var threshold = history.Length < 10 ? 0m : Math.Max(history[(int)Math.Floor((history.Length - 1) * 0.90m)] * 2m, history.Average() * 3m);
        var bigTrades = threshold <= 0m ? Array.Empty<FootprintTrade>() : current.Where(x => x.Volume >= threshold).ToArray();

        return new CandidateMicroContext(
            spike.EventType,
            spike.Side.ToString(),
            Math.Round(spike.RelativeVolume20, 4),
            Math.Round(spike.DeltaRatio, 4),
            Math.Round(spike.PriceMoveAtr, 4),
            Math.Round(spike.CloseLocation, 4),
            Math.Round(threshold, 4),
            bigTrades.Length,
            bigTrades.GroupBy(x => x.Price).Count(),
            bigTrades.Sum(x => x.Volume),
            HasAbsorptionAtLevel(TradeSide.Long, candle),
            HasAbsorptionAtLevel(TradeSide.Short, candle),
            _nativeMboProvider is null ? "Unavailable:TradeTapeOnly" : $"NativeMBO:{FormatMboStatus(_nativeMboProvider)}",
            "Neutral");
    }

    private void UpdateLiquiditySpikeHud(OpfCandle candle)
    {
        var spike = BuildLiquiditySpikeObservation(candle, TradeSide.Long);
        if (spike.EventType == "None")
            return;

        _lastLiquiditySpikeHudText = $"{spike.EventType} {spike.Side} {candle.Time:MM-dd HH:mm} relVol={spike.RelativeVolume20:0.##} delta={spike.DeltaRatio:0.##} move={spike.PriceMoveAtr:0.##}ATR";
        if (IsHistoricalReplayTime(candle.Time) || !_liveNotificationKeys.Add($"LiquiditySpike:{candle.Time:O}"))
            return;

        RaiseShowNotification(
            $"OPF 毛刺提示 | {spike.EventType} {spike.Side} | {candle.Time:HH:mm} | relVol={spike.RelativeVolume20:0.##} delta={spike.DeltaRatio:0.##} move={spike.PriceMoveAtr:0.##}ATR",
            "OPFStrategyV1");
        if (spike.EventType is "Initiative" or "Exhaustion")
            NotifyFeishuLiquiditySpike(candle, spike);
    }

    private void NotifyFeishuLiquiditySpike(OpfCandle candle, LiquiditySpikeObservation spike)
    {
        if (!_feishuNotificationEnabled ||
            !Uri.TryCreate(_feishuWebhookUrl, UriKind.Absolute, out var webhook) ||
            webhook.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(webhook.Host, "open.feishu.cn", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var text = $"【毛刺提示】OPF 订单流\n类型: {spike.EventType}\n方向: {spike.Side}\n时间: {candle.Time:yyyy-MM-dd HH:mm}\n相对量: {spike.RelativeVolume20:0.##}\nDelta比: {spike.DeltaRatio:0.##}\n位移: {spike.PriceMoveAtr:0.##} ATR\n说明: 观察提示，不触发下单";
        _researchLogger?.AppendInfo(_snapshot?.SnapshotId ?? "-", candle.Bar, candle.Time, $"FEISHU_LIQUIDITY_SPIKE_QUEUED type={spike.EventType}|side={spike.Side}");
        _ = SendFeishuLiquiditySpikeAsync(webhook, text, candle);
    }

    private async Task SendFeishuLiquiditySpikeAsync(Uri webhook, string text, OpfCandle candle)
    {
        try
        {
            var result = await FeishuNotificationSender.SendAsync(FeishuHttpClient, webhook, text,
                (attempt, observed) => _researchLogger?.AppendInfo(_snapshot?.SnapshotId ?? "-", candle.Bar, candle.Time,
                    $"FEISHU_LIQUIDITY_SPIKE_RESULT attempt={attempt} status={observed.HttpStatus} businessCode={observed.BusinessCode} success={observed.Success}")).ConfigureAwait(false);
            if (!result.Success) _researchLogger?.AppendInfo(_snapshot?.SnapshotId ?? "-", candle.Bar, candle.Time, "FEISHU_LIQUIDITY_SPIKE_DELIVERY_FAILED");
        }
        catch (Exception ex)
        {
            _researchLogger?.AppendInfo(_snapshot?.SnapshotId ?? "-", candle.Bar, candle.Time, $"FEISHU_LIQUIDITY_SPIKE_FAILED error={ex.GetType().Name}");
        }
    }

    private LiquiditySpikeObservation BuildLiquiditySpikeObservation(OpfCandle candle, TradeSide fallbackSide)
    {
        var barEnd = candle.Time.AddMinutes(5);
        var current = _footprintTrades.Where(x => x.Time >= candle.Time && x.Time < barEnd).ToArray();
        var averageVolume = _recentCandles.TakeLast(20).Select(x => x.Volume).DefaultIfEmpty(candle.Volume).Average();
        var relativeVolume = averageVolume <= 0m ? 0m : candle.Volume / averageVolume;
        var total = current.Sum(x => x.Volume);
        var delta = current.Sum(x => x.SignedVolume);
        var deltaRatio = total <= 0m ? 0m : Math.Abs(delta) / total;
        var range = candle.High - candle.Low;
        var body = candle.Close - candle.Open;
        var moveAtr = Math.Abs(body) / Math.Max(CalculateAtr14(candle), 1m);
        var closeLocation = range <= 0m ? 0.5m : (candle.Close - candle.Low) / range;
        var side = delta > 0m ? TradeSide.Long : delta < 0m ? TradeSide.Short : fallbackSide;
        var directionalClose = side == TradeSide.Long ? closeLocation >= 0.75m : closeLocation <= 0.25m;
        var bodyAligned = side == TradeSide.Long ? body > 0m : body < 0m;
        var initiative = relativeVolume >= 1.8m && deltaRatio >= 0.35m && moveAtr >= 0.25m && directionalClose && bodyAligned;
        var exhaustion = relativeVolume >= 1.8m && deltaRatio >= 0.35m && (!bodyAligned || moveAtr <= 0.15m || !directionalClose);
        var sweepReclaimLong = _previousCandle is not null && candle.Low < _previousCandle.Low && candle.Close >= _previousCandle.Low + 0.5m;
        var sweepReclaimShort = _previousCandle is not null && candle.High > _previousCandle.High && candle.Close <= _previousCandle.High - 0.5m;
        var eventType = initiative ? "Initiative" : exhaustion ? "Exhaustion" : sweepReclaimLong || sweepReclaimShort ? "SweepReclaim" : "None";
        var classifiedSide = sweepReclaimLong ? TradeSide.Long : sweepReclaimShort ? TradeSide.Short : side;
        return new LiquiditySpikeObservation(eventType, classifiedSide, relativeVolume, deltaRatio, moveAtr, closeLocation);
    }

}
