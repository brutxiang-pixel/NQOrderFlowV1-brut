using OPFStrategyV1.Strategy;
var now = new DateTime(2026, 10, 12, 14, 0, 0, DateTimeKind.Utc);
if (!OptionsProxyEntryGate.CanPublishQuote(now.AddSeconds(-85), now) ||
    OptionsProxyEntryGate.CanPublishQuote(now.AddSeconds(-85).AddTicks(-1), now) ||
    OptionsProxyEntryGate.CanPublishQuote(now.AddTicks(1), now))
    throw new Exception("Quote publication reserve boundary failed.");
Console.WriteLine("PASS quote publication reserve boundary and future timestamp");
foreach (var stop in new[] { 14m, 15.75m, 24.25m, 24.75m, 50m })
    if (StructureRiskPolicy.Reject(stop, 20m, 1m) is not null || StructureRiskPolicy.Reject(stop, 2m, 1m) is not null)
        throw new Exception("Approved structural risk must pass for NQ and MNQ.");
if (StructureRiskPolicy.Reject(50.25m, 20m, 1m) is null || StructureRiskPolicy.Reject(0m, 2m, 1m) is null ||
    StructureRiskPolicy.Applies("StartupTestOrder") || StructureRiskPolicy.Applies("ZoneBirthResearch"))
    throw new Exception("Structural risk cap and path scope must remain bounded.");
if (!StructureRiskPolicy.Reject(51m, 20m, 1m)!.Contains("dollars=1020") ||
    !StructureRiskPolicy.Reject(51m, 2m, 1m)!.Contains("dollars=102"))
    throw new Exception("Instrument risk dollars must use the correct point value.");
Console.WriteLine("PASS structural risk accepts four logged candidates, 50pt boundary, rejects excess and reports correct dollars");
void AssertClock(bool value, string name) { if (!value) throw new Exception(name); Console.WriteLine("PASS " + name); }
AssertClock(!ExecutionClock.IsHistorical(DateTime.SpecifyKind(now.AddMinutes(-5), DateTimeKind.Unspecified), now), "UTC candle without Kind stays live on Beijing host");
AssertClock(!ExecutionClock.IsHistorical(now, now), "UTC live candle");
AssertClock(ExecutionClock.IsHistorical(now.AddDays(-1), now), "old Replay candle stays historical");
AssertClock(!ExecutionClock.IsHistorical(now.AddDays(-1), now, now), "recent live market event keeps stale continuous-chart candle in live options mode");
AssertClock(ExecutionClock.IsHistorical(now.AddDays(-1), now, now.AddDays(-1)), "historical Replay remains as-of when market events are historical");
AssertClock(ExecutionClock.MarketSilence(now, null, true, now.AddSeconds(-1)) == TimeSpan.FromSeconds(1), "missing SDK metrics use observed chart reception");
AssertClock(ExecutionClock.MarketSilence(now, now.AddSeconds(-20), true, now) == TimeSpan.FromSeconds(20), "stale SDK reception cannot be hidden by chart fallback");
AssertClock(ExecutionClock.MarketSilence(now, null, false, now) is null, "disconnected feed cannot use chart fallback");
AssertClock(ExecutionClock.MarketSilence(now, null, true, null) is null, "no reception evidence stays unavailable");
var profile = OPFStrategyV1.Core.Profiles.ProfileCatalog.Select("MNQ_0.1", "MNQ_2Contract_Evidence");
var ids = Enumerable.Range(0, 100).AsParallel().Select(_ => OPFStrategyV1.Core.Snapshots.ConfigSnapshot.Create(
    profile, "test", "test", OPFStrategyV1.Core.Configuration.ActualExecutionSettings.Default()).SnapshotId).ToArray();
AssertClock(ids.Distinct().Count() == ids.Length, "simultaneous strategy instances have unique log IDs");
var settingsType = typeof(OPFStrategyV1.Core.Configuration.ActualExecutionSettings);
var normalizeSettings = settingsType.GetMethod("Normalize", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
var defaults = OPFStrategyV1.Core.Configuration.ActualExecutionSettings.Default();
var configTestPath = Path.Combine(Path.GetTempPath(), "opf-config-review-" + Guid.NewGuid() + ".json");
try
{
    void WriteSettings(OPFStrategyV1.Core.Configuration.ActualExecutionSettings settings) =>
        File.WriteAllText(configTestPath, System.Text.Json.JsonSerializer.Serialize(settings));
    void RejectPreserving(string content)
    {
        File.WriteAllText(configTestPath, content);
        var rejected = false;
        try { OPFStrategyV1.Core.Configuration.ActualExecutionSettings.LoadFromPath(configTestPath, out _); }
        catch (InvalidDataException) { rejected = true; }
        AssertClock(rejected && File.ReadAllText(configTestPath) == content, "invalid config fails closed without rewriting");
    }
    RejectPreserving(System.Text.Json.JsonSerializer.Serialize(defaults with { Version = "ACTUAL_EXEC_2.53" }));
    RejectPreserving("{invalid");
    RejectPreserving("null");
    RejectPreserving(System.Text.Json.JsonSerializer.Serialize(defaults with { ActualExecutionPaths = "UnknownPath" }));
    WriteSettings(defaults with { ActualExecutionPaths = "ESExpectedMoveExpansion", ExecutionMode = "Auto" });
    var selected = OPFStrategyV1.Core.Configuration.ActualExecutionSettings.LoadFromPath(configTestPath, out _);
    AssertClock(selected.ActualExecutionPaths == "ESExpectedMoveExpansion" && selected.EnableActualOrders,
        "configured subset stays a subset and Auto remains Auto");
    WriteSettings(defaults with { ActualExecutionPaths = "" });
    AssertClock(OPFStrategyV1.Core.Configuration.ActualExecutionSettings.LoadFromPath(configTestPath, out _).ActualExecutionPaths == "",
        "empty path list does not enable default paths");
}
finally { File.Delete(configTestPath); }
foreach (var openUtc in new[] { new DateTime(2026, 7, 6, 13, 30, 0), new DateTime(2026, 11, 6, 14, 30, 0) })
{
    var engine = new OPFStrategyV1.Regime.TrendScoreEngine();
    var index = 0;
    OPFStrategyV1.Regime.RegimeResult Feed(DateTime at, decimal high, decimal low, decimal close) =>
        engine.Update(new OPFStrategyV1.Core.MarketData.OpfCandle(index++, at, close, high, low, close, 100m, 100m));
    Feed(openUtc.Date, 1000m, 1m, 500m);
    var before = Feed(openUtc.AddMinutes(-5), 999m, 2m, 500m);
    AssertClock(before.BullTrendScore.Components.Single(x => x.Name == "OpeningRangeSide").RawValue == "OpeningRangeUnavailable", "midnight and preopen cannot define opening range");
    for (var minute = 0; minute < 30; minute += 5) Feed(openUtc.AddMinutes(minute), 110m, 90m, 100m);
    var forming = Feed(openUtc.AddMinutes(29), 110m, 90m, 100m);
    AssertClock(forming.BullTrendScore.Components.Single(x => x.Name == "OpeningRangeSide").RawValue == "OpeningRangeUnavailable", "opening range cannot score before 10 ET");
    OPFStrategyV1.Regime.RegimeResult? after = null;
    for (var minute = 30; minute < 55; minute += 5) after = Feed(openUtc.AddMinutes(minute), 130m, 115m, 120m);
    AssertClock(after!.BullTrendScore.Components.Single(x => x.Name == "OpeningRangeSide").Passed, "cash opening range excludes post-10 ET highs in summer and winter");
    var reset = Feed(openUtc.AddDays(1).AddHours(-2), 130m, 115m, 120m);
    AssertClock(reset.BullTrendScore.Components.Single(x => x.Name == "OpeningRangeSide").RawValue == "OpeningRangeUnavailable", "new Eastern date cannot reuse prior opening range");
}
var unlimitedSettings = (OPFStrategyV1.Core.Configuration.ActualExecutionSettings)normalizeSettings.Invoke(null, new object[] { defaults with { ActualMaxTradesPerDay = 0 } })!;
var cappedSettings = (OPFStrategyV1.Core.Configuration.ActualExecutionSettings)normalizeSettings.Invoke(null, new object[] { defaults with { ActualMaxTradesPerDay = 7 } })!;
var fallbackSettings = (OPFStrategyV1.Core.Configuration.ActualExecutionSettings)normalizeSettings.Invoke(null, new object[] { defaults with { ActualMaxTradesPerDay = -1 } })!;
AssertClock(unlimitedSettings.ActualMaxTradesPerDay == 0, "daily trade cap zero remains unlimited after config normalization");
AssertClock(cappedSettings.ActualMaxTradesPerDay == 7, "positive daily trade cap remains configured");
AssertClock(defaults.ActualMaxTradesPerDay == 0, "default daily trade cap is unlimited");
AssertClock(fallbackSettings.ActualMaxTradesPerDay == 0, "negative daily trade cap falls back to unlimited default");
var warmEngine = new OPFStrategyV1.Regime.TrendScoreEngine();
OPFStrategyV1.Regime.RegimeResult? warmResult = null;
for (var i = 0; i < 80; i++)
{
    var price = 100m + i;
    warmResult = warmEngine.Update(new OPFStrategyV1.Core.MarketData.OpfCandle(i, now.Date.AddMinutes(i * 5), price, price + 2m, price - 1m, price + 1m, 100m, price - 2m));
}
AssertClock(warmResult!.BullTrendScore.Components.All(x => x.RawValue is not ("VwapUnavailable" or "AtrUnavailable" or "InsufficientBars")), "history warmup fills VWAP and ATR components");
EsOptionsProxySnapshot Context(int age = 0, decimal coverage = 1m, decimal? es = 5000m, decimal? prior = 4998m, decimal? em = 20m, string status = "ModelReady") => new(status, "test", "ES", now.AddSeconds(-age), now.Date, 5000m, 5010m, 4990m, null, em, 0m, "DealerGammaUnknown", coverage, "UnsignedGammaOi", "test") { UnderlyingPrice = es, UnderlyingPrice60sAgo = prior, PriceReferenceAtUtc = now.AddSeconds(-age - 60), UnderlyingPrice5mAgo = prior, Price5mReferenceAtUtc = now.AddSeconds(-age - 300), AtmQuotesReady = true, LocalQuoteCoverage = 1m, CallQuoteCoverage = 1m, PutQuoteCoverage = 1m, AnchorTradingDay = now.Date, ExpectedMoveAnchor = 5000m, ExpectedMoveAtAnchor = em, GammaConcentrationStrike = 5000m, GammaConcentrationShare = .25m };
string? Gate(EsOptionsProxySnapshot context, string path = "BreakawayFvg", bool isLong = true, decimal close = 109m) => OptionsProxyEntryGate.Evaluate(context, now, path, isLong, 100m, 110m, 99m, close, 10m);
void Check(bool condition, string name) { if (!condition) throw new Exception(name); Console.WriteLine("PASS " + name); }
Check(Gate(Context()) is null, "ES response aligned breakout allowed");
Check(Gate(Context(es: 4998m, prior: 5000m)) == "OptionsGate:ESResponseDisagreesWithBreakout", "ES response disagrees with long breakout");
Check(Gate(Context(), isLong: false) == "OptionsGate:ESResponseDisagreesWithBreakout", "ES response disagrees with short breakout");
var gammaContext = Context(es: 4991m, prior: 4988m) with { EvidenceSchema = 2, GammaConcentrationStrike = 4990m, PutWallProxy = 4990m,
    CapturedAtUtc = now.AddSeconds(-1), UnderlyingObservedAtUtc = now.AddSeconds(-1), OptionQuotesObservedAtUtc = now.AddSeconds(-1),
    Price5mReferenceAtUtc = now.AddSeconds(-300), PriceReferenceAtUtc = now.AddSeconds(-60),
    EventLevel = 4990m, EventTouchedAtUtc = now.AddSeconds(-10), EventKind = "Reject", GammaConcentrationShare = .25m };
var gammaLongReason = OptionsProxyEntryGate.Evaluate(gammaContext, now, "ESGammaConcentrationResponse", true, 100m, 110m, 99m, 109m, 10m);
Check(gammaLongReason is null,
    "unsigned gamma concentration maps to put wall for long rejection");
Check(OptionsProxyEntryGate.Evaluate(gammaContext with { PutWallProxy = 4980m }, now, "ESGammaConcentrationResponse", true, 100m, 110m, 99m, 109m, 10m) == "OptionsGate:GammaUnsignedLongRequiresPutWall",
    "unsigned gamma cannot open long without put-wall mapping");
Check(OptionsProxyEntryGate.Evaluate(gammaContext with { GammaConcentrationStrike = 5010m, CallWallProxy = 5010m, EventLevel = 5010m,
    EventKind = "Reject", UnderlyingPrice = 5009m, UnderlyingPrice60sAgo = 5012m, UnderlyingPrice5mAgo = 5012m }, now,
    "ESGammaConcentrationResponse", false, 110m, 111m, 99m, 100m, 10m) is null,
    "unsigned gamma concentration maps to call wall for short rejection");
Check(Gate(Context(es: 5000m, prior: 5000m), path: "SignificantZoneFirstTouchLong", close: 100.5m) is null, "non-breakout path uses ES response as context only");
Check(Gate(Context(status: "Unavailable")) == "OptionsGate:DataUnavailable", "missing data blocked");
Check(Gate(Context(age: -1)) == "OptionsGate:FutureData", "future data blocked");
Check(Gate(Context(age: 301)) == "OptionsGate:Stale", "stale data blocked");
Check(Gate(Context() with { LocalQuoteCoverage = .49m }) is null, "incomplete quote coverage remains evidence, not a hard block");
Check(Gate(Context(coverage: .13m)) is null, "far strikes no longer block complete ATM and local quotes");
Check(Gate(Context() with { AtmQuotesReady = false }) is null, "missing ATM pair remains evidence, not a hard block");
Check(Gate(Context() with { CallQuoteCoverage = .49m }, path: "ESWallRejectionReversal") == "OptionsGate:ESWallNotReached", "wall quote coverage is not the reason a distant wall is blocked");
Check(Gate(Context() with { CallQuoteCoverage = .13m }, path: "ObservationConfirm") is null, "OC uses local quality without global wall coverage");
Check(Gate(Context(), path: "ObservationConfirm") is null, "observation confirmation preserved");
Check(Gate(Context(), path: "ESResponseAlignedBreakout") is null, "ES response path allowed");
Check(OptionsProxyEntryGate.Evaluate(Context(), now, "ESResponseAlignedBreakout", true, 100m, 110m, 99m, 106.5m, 10m) is null, "breakout long close quality is score-only");
Check(OptionsProxyEntryGate.Evaluate(Context(es: 4998m, prior: 5000m), now, "ESResponseAlignedBreakout", false, 110m, 110m, 99m, 102.5m, 10m) is null, "breakout short retains the existing 0.65 directional close threshold");
Check(Gate(Context(es: 4998m, prior: 5000m) with { UnderlyingPrice60sAgo = 4998m }, path: "ESWallRejectionReversal", isLong: true) == "OptionsGate:ESWallNotReached", "wall rejection requires wall proximity");
Check(Gate(Context(es: 5020m, prior: 5018m), path: "ESExpectedMoveExpansion") is null, "expected move expansion allowed");
Check(Gate(Context(es: 5070m, prior: 5068m), path: "ESExpectedMoveExpansion") == "OptionsGate:ExpectedMoveExpansionLate", "expected move expansion rejects late extension beyond 110 percent");
var currentEvidence = Context() with { EvidenceSchema = 2, UnderlyingObservedAtUtc = now, OptionQuotesObservedAtUtc = now, AnchorEstablishedAtUtc = now.AddHours(-1), AnchorSource = "FirstValidSessionObservation", AnchorSeries = "test", AnchorTradingDay = OptionsProxyExpiry.ExchangeDate(now) };
Check(Gate(currentEvidence with { Status = "PriceReady", AtmQuotesReady = false, LocalQuoteCoverage = 0m }, path: "ObservationConfirm") is null, "structural path uses live ES response without unrelated option quote requirement");
Check(Gate(currentEvidence with { Status = "PriceReady" }, path: "ESResponseAlignedBreakout") is null, "ES price event remains executable without an option model");
Check(Gate(currentEvidence with { UnderlyingObservedAtUtc = now.AddSeconds(-91) }) == "OptionsGate:UnderlyingStale", "new snapshot cannot mask stale underlying observation");
Check(Gate(currentEvidence with { OptionQuotesObservedAtUtc = now.AddSeconds(-91) }, path: "ESResponseAlignedBreakout") is null, "stale option evidence is score-only while ES price event is fresh");
Check(Gate(currentEvidence with { UnderlyingPrice = 4992m, UnderlyingPrice5mAgo = 4989m, UnderlyingPrice60sAgo = 4991m }, path: "ESWallRejectionReversal") == "OptionsGate:WallEventUnavailable", "wall proximity does not manufacture touch event");
Check(Gate(currentEvidence with { UnderlyingPrice = 4992m, UnderlyingPrice5mAgo = 4989m, UnderlyingPrice60sAgo = 4991m, EventLevel = 4990m, EventTouchedAtUtc = now.AddSeconds(-3), EventKind = "Reject" }, path: "ESWallRejectionReversal") is null, "frozen wall rejection admitted");
Check(Gate(currentEvidence with { UnderlyingPrice = 5002m, UnderlyingPrice5mAgo = 5000m }, path: "ESGammaConcentrationResponse") == "OptionsGate:GammaUnsignedLongRequiresPutWall", "gamma concentration alone cannot choose direction");
Check(Gate(currentEvidence with { UnderlyingPrice = 5002m, UnderlyingPrice5mAgo = 5000m, EventLevel = 5000m, EventTouchedAtUtc = now.AddSeconds(-3), EventKind = "CrossHold" }, path: "ESGammaConcentrationResponse") == "OptionsGate:GammaUnsignedLongRequiresPutWall", "unmapped gamma crosshold cannot choose direction");
Check(Gate(currentEvidence with { UnderlyingPrice = 4998m, UnderlyingPrice5mAgo = 5000m, UnderlyingPrice60sAgo = 4999m, EventLevel = 5000m, EventTouchedAtUtc = now.AddSeconds(-3), EventKind = "Reject" }, path: "ESGammaConcentrationResponse", isLong: false, close: 99.5m) == "OptionsGate:GammaUnsignedShortRequiresCallWall", "unmapped gamma rejection cannot choose direction");
Check(Gate(currentEvidence with { UnderlyingPrice = 5002m, UnderlyingPrice5mAgo = 5000m, EventLevel = 5000m, EventTouchedAtUtc = now.AddMinutes(-6), EventKind = "CrossHold" }, path: "ESGammaConcentrationResponse") == "OptionsGate:GammaUnsignedLongRequiresPutWall", "unsigned gamma cannot use an unrelated expired event");
Check(Gate(currentEvidence with { Status = "PriceReady", UnderlyingPrice5mAgo = null }, path: "ObservationConfirm") == "OptionsGate:ESResponseWarmingUp", "price-only structural path still needs ES history");
Check(Gate(currentEvidence with { UnderlyingPrice = 5020m, UnderlyingPrice5mAgo = 5018m, AnchorEstablishedAtUtc = now.AddSeconds(1) }, path: "ESExpectedMoveExpansion") == "OptionsGate:ExpectedMoveAnchorInvalid", "future expected move anchor rejected");
Check(Gate(Context(es: 5002m, prior: 5000m), path: "ESGammaConcentrationResponse") == "OptionsGate:GammaUnsignedLongRequiresPutWall", "unsigned gamma requires a signed wall mapping");
Check(Gate(Context(es: 4992m, prior: 4989m) with { ResponseLow = 4989m }, path: "ESWallRejectionReversal") is null, "touched put wall reclaimed allows long");
Check(Gate(Context(es: 4992m, prior: 4989m), path: "ESWallRejectionReversal") == "OptionsGate:ESWallTouchNotReclaimed", "wall proximity without touch is rejected");
Check(Gate(Context() with { PriceReferenceAtUtc = null }, path: "ESResponseAlignedBreakout") == "OptionsGate:ESResponseWarmingUp", "new path cannot use missing response reference");
Check(Gate(Context() with { PriceReferenceAtUtc = now.AddSeconds(-120) }, path: "ESGammaConcentrationResponse") == "OptionsGate:ESResponseReferenceInvalid", "old reference rejected");
Check(Gate(Context() with { UnderlyingPrice5mAgo = null }, path: "ESResponseAlignedBreakout") == "OptionsGate:ESResponseWarmingUp", "M5 history required");
Check(Gate(Context() with { UnderlyingPrice60sAgo = 5000m }, path: "ESResponseAlignedBreakout") is null, "M5 aligned with flat last minute allowed");
Check(Gate(Context() with { UnderlyingPrice60sAgo = 5002m }, path: "ESResponseAlignedBreakout") == "OptionsGate:ESFastResponseOpposesEntry", "strong M1 reversal blocks M5 long");
Check(Gate(Context() with { Price5mReferenceAtUtc = now.AddSeconds(-400) }, path: "ESResponseAlignedBreakout") == "OptionsGate:ESResponseReferenceInvalid", "old M5 reference rejected");
Check(Context().HasAnchorFor(now.Date, now), "same-day anchor restored");
Check(!Context().HasAnchorFor(now.Date.AddDays(1), now.AddDays(1)), "prior-day anchor not reused");
Check(!(Context() with { CapturedAtUtc = now.AddSeconds(1) }).HasAnchorFor(now.Date, now), "future anchor not reused");
Check(Gate(Context(es: 5020m, prior: 5022m) with { UnderlyingPrice60sAgo = 5020m }, path: "ESExpectedMoveExpansion") == "OptionsGate:ExpectedMoveNoFollowThrough", "expansion against current response rejected");
Check(Gate(Context() with { GammaConcentrationShare = .17m }, path: "ESGammaConcentrationResponse") == "OptionsGate:GammaConcentrationInsufficient", "diffuse exposure does not trigger cluster path");
var expiry = OptionsProxyExpiry.ToUtc(new DateTime(2026, 10, 12), "E2AV6 C7880");
Check(expiry == new DateTime(2026, 10, 12, 20, 0, 0, DateTimeKind.Utc), "reported 0DTE expires at Chicago close");
Check(expiry > now, "reported live 0DTE remains eligible");
Check(expiry <= now.AddHours(6), "expired 0DTE is rejected at cutoff");
Check(OptionsProxyExpiry.ToUtc(new DateTime(2026, 12, 7), "E1AZ6 P7800").Hour == 21, "winter DST handled");
Check(OptionsProxyExpiry.ToUtc(new DateTime(2026, 11, 27), "EW4X6 P7800").Hour == 18, "Thanksgiving early close");
Check(OptionsProxyExpiry.ToUtc(new DateTime(2026, 10, 12), "ESZ6 C7880").Hour == 0, "unknown quarterly expiry not extended");
var monthEnd = OptionsProxyExpiry.ToUtc(new DateTime(2026, 11, 30), "EWX6 P7370");
Check(monthEnd == new DateTime(2026, 11, 30, 21, 0, 0, DateTimeKind.Utc) &&
    monthEnd > new DateTime(2026, 11, 30, 9, 17, 0, DateTimeKind.Utc), "month-end Rithmic chain stays live until Chicago close");
var explicitUtc = new DateTime(2026, 10, 12, 18, 15, 0, DateTimeKind.Utc);
Check(OptionsProxyExpiry.ToUtc(explicitUtc, "E2AV6 C7880") == explicitUtc, "explicit expiry preserved");
Check(OptionsProxyExpiry.ExchangeDate(new DateTime(2026, 10, 13, 1, 0, 0, DateTimeKind.Utc)) == new DateTime(2026, 10, 12), "series date uses exchange calendar");
var directory = Path.Combine(Path.GetTempPath(), "opf-options-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
try
{
    var latest = Path.Combine(directory, "latest.json");
    var archive = Path.Combine(directory, "history.jsonl");
    Check(OptionsProxySnapshotStore.ReadLatest(latest).Status == "Unavailable", "missing ES source is explicit");
    var priceOnly = currentEvidence with { Status = "PriceReady", CapturedAtUtc = now.AddSeconds(-1) };
    var priceArchive = Path.Combine(directory, "price-history.jsonl");
    OptionsProxySnapshotStore.Publish(latest, priceArchive, priceOnly, true);
    Check(OptionsProxySnapshotStore.ReadAsOf(priceArchive, now).Status == "PriceReady", "Replay preserves price-only context rather than falling back to older option model");
    var first = new EsOptionsProxySnapshot("ModelReady", "ES", "ES", now.AddSeconds(-10), now.Date, 7800m, 7850m, 7750m, null, 20m, .2m, "PositiveGammaProxy", .6m, "ModelAssumption", "test") { AnchorTradingDay = now.Date, ExpectedMoveAnchor = 7800m, ExpectedMoveAtAnchor = 20m };
    OptionsProxySnapshotStore.Publish(latest, archive, first, true);
    var next = first with { CapturedAtUtc = now.AddSeconds(10), NetGammaProxy = -.2m };
    OptionsProxySnapshotStore.Publish(latest, archive, next, true);
    Check(OptionsProxySnapshotStore.ReadLatest(latest) == next, "consumer observes updated ES snapshot");
    Check(OptionsProxySnapshotStore.ReadLatest(latest).HasAnchorFor(now.Date, now.AddSeconds(10)), "anchor survives file round trip and restart");
    Check(OptionsProxySnapshotStore.ReadAsOf(archive, now) == first, "Replay excludes future ES context");
    const string rithmic = "RITHMIC_ES_OPTION_CHAIN_RESPONSE";
    Check(OptionsProxySnapshotStore.ReadAsOf(archive, now, rithmic).Status == "Unavailable", "Replay cannot use a legacy source for Rithmic options");
    var rithmicModel = first with { Source = rithmic, CapturedAtUtc = now.AddSeconds(-20) };
    OptionsProxySnapshotStore.Publish(latest, archive, rithmicModel, true);
    Check(OptionsProxySnapshotStore.ReadAsOf(archive, now, rithmic) == rithmicModel, "Replay ignores newer legacy evidence");
    var disconnected = EsOptionsProxySnapshot.Unavailable("optionFeedReloading") with { Source = rithmic, CapturedAtUtc = now.AddSeconds(-5) };
    OptionsProxySnapshotStore.Publish(latest, archive, disconnected, true);
    OptionsProxySnapshotStore.Publish(latest, archive, rithmicModel with { CapturedAtUtc = now.AddSeconds(1) }, true);
    Check(OptionsProxySnapshotStore.ReadAsOf(archive, now, rithmic) == disconnected, "Replay honors route loss and ignores future recovery");
    Check(OptionsProxySnapshotStore.ReadAsOf(archive, now.AddMinutes(-1)).Status == "Unavailable", "Replay without prior history remains blocked");
    File.AppendAllText(archive, "{interrupted");
    Check(OptionsProxySnapshotStore.ReadAsOf(archive, now) == first, "interrupted archive tail preserves valid evidence");
    var newest = next with { CapturedAtUtc = now.AddSeconds(20) };
    OptionsProxySnapshotStore.Publish(latest, archive, newest, false);
    Check(OptionsProxySnapshotStore.ReadLatest(latest) == newest, "live publication independent of archive cadence");
    Parallel.Invoke(
        () => { for (var i = 0; i < 100; i++) OptionsProxySnapshotStore.Publish(latest, archive, newest, false); },
        () => { for (var i = 0; i < 100; i++) if (OptionsProxySnapshotStore.ReadLatest(latest).Status != "ModelReady") throw new Exception("concurrent snapshot read"); });
    Check(true, "100 concurrent snapshot publications and reads");
    Check(OptionsProxyEntryGate.Evaluate(first, now.AddMinutes(6), "ObservationConfirm", true, 100m, 110m, 99m, 109m, 10m) == "OptionsGate:Stale", "stopped ES source cannot keep consumer trading indefinitely");
}
finally
{
    foreach (var file in Directory.EnumerateFiles(directory)) File.Delete(file);
    Directory.Delete(directory);
}
