using ATAS.Indicators;
using ATAS.DataFeedsCore;
using OFT.Rendering.Context;
using OFT.Rendering.Tools;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Forms;

namespace OPFStrategyV1.Strategy;

// 2.60 MNQ 手动下单面板（Qian 确认 2026-12-15）：只看 NQ 图，手动决定时机下 MNQ。
// 市价 + 限价（限价框跟随鼠标价 PriceBelowMouse，可锁定微调），不要热键。
// 成交后自动 SL8点/TP1.5R OCO；风控 手数≤2/单持仓/日亏$200/月份一致/连接检查；
// 模拟账户先行，实盘默认禁用（MnqPanelAllowLive 默认关）。开关默认关，不触碰 Auto 路径。
// 2.62 修复：跨品种订单回调/状态不回 NQ 图实例（本地 Order.Unfilled 恒 0、
// OnNewMyTrade 不触发），故状态本地自维护 + Connector.GetPosition 轮询驱动
// 绘图与 SL/TP 提交。
// 2.64 修复（2026-12-15 晚 NQ/MNQ 图空白根因）：重启恢复后账户绑定变非模拟
// (sim=False)，探针搜不到 MNQH7 却每 5 秒无限同步枚举 AvailableSecurities，
// 拖住 NQ/MNQ 数据加载。探针改异步+30 秒退避+限 10 次，账户不符停枚举
// （只廉价复查账户，切回模拟自动恢复）；定时器 50ms->250ms，持仓轮询
// 节流 500ms；面板只允许 NQ 根代码（MNQ 图不再弹面板）；静态单实例守卫；
// Dispose 停定时器并释放守卫。
// 2.63 修复：绘图线程跨线程读 WinForms 控件抛异常被吞、整帧绘图中止（图上无线）；
// 绘图只读 UI 线程缓存的普通字段。限价改点击定价（Qian 确认）：待挂时在图表
// 点击锁定点击价（GetAsyncKeyState 全局轮询，ATAS 无点击回调），再点改价，
// 回面板确认挂单。成交后原生式显示入场线+动态盈亏+SL/TP 线及点数。
public sealed partial class OpeningPullbackFailureStrategy
{
    [Category("OPF MNQ Panel")]
    [DisplayName("Enable MNQ Manual Panel")]
    [Description("2.67: manual MNQ order panel on NQ chart only, async capped probe, click-to-price limit, native-style position/PnL/SL/TP drawing. Default off.")]
    public bool EnableMnqManualPanel { get; set; }

    [Category("OPF MNQ Panel")]
    [DisplayName("MNQ Panel Allow Live Account")]
    [Description("Default off: panel orders only on simulated accounts.")]
    public bool MnqPanelAllowLive { get; set; }

    [Category("OPF MNQ Panel")]
    [DisplayName("MNQ Panel Stop Points")]
    public decimal MnqPanelStopPoints { get; set; } = 8m;

    [Category("OPF MNQ Panel")]
    [DisplayName("MNQ Panel Target R")]
    public decimal MnqPanelTargetR { get; set; } = 1.5m;

    private Form? _mnqPanelForm;
    private Label? _mnqPanelStatus;
    private Label? _mnqPanelAccount;
    private Label? _mnqPanelPosition;
    private NumericUpDown? _mnqPanelLots;
    private NumericUpDown? _mnqPanelLimitPrice;
    private NumericUpDown? _mnqPanelSlPointsInput;
    private NumericUpDown? _mnqPanelTpPointsInput;
    // 2.78 SL/TP 预设点数（面板输入，持久化；成交挂保护时读最新值，
    // 限价挂单期间改预设、成交时按最新预设挂）
    private double _mnqPresetSlPoints = 8d;
    private double _mnqPresetTpPoints = 12d;
    private CheckBox? _mnqPanelLockPrice;
    private System.Windows.Forms.Timer? _mnqPanelTimer;
    private Security? _mnqSecurity;
    private string _mnqPanelProbe = "not-run";
    private readonly object _mnqPanelLock = new();
    private readonly List<Order> _mnqPanelOrders = new();
    private Order? _mnqPanelEntryOrder;
    private Order? _mnqPanelSlOrder;
    private Order? _mnqPanelTpOrder;
    private decimal _mnqPanelEntryFilledQty;
    private decimal _mnqPanelEntryAvgPrice;
    private int _mnqPanelEntryDirection; // +1 long, -1 short
    private bool _mnqPanelProtectionSubmitted;
    private decimal _mnqPanelSessionPnl;
    // 2.61 限价待挂状态：null=无，true=待挂买，false=待挂卖；确认才落单
    private bool? _mnqPendingLimitBuy;
    // 2.61 锁定：鼠标离开图表自动锁定待挂价（冻结），回图表解锁跟随
    private bool _mnqPendingPriceLocked;
    private decimal _mnqPendingLockedPrice;
    private bool _mnqPanelDisposing;
    private Button? _mnqConfirmButton;
    private Button? _mnqCancelPendingButton;
    private decimal _mnqPanelCachedPosition;
    // 2.62 本地状态机（不依赖平台回调/Order 状态）：
    // WorkingLimit=限价挂单中；EntryPending=市价已发/限价待成交确认；
    // 持仓以 GetPosition 轮询为准，入场均价本地记录（限价=挂单价，市价=发单时现价）。
    private bool _mnqLocalWorkingLimit;
    private bool _mnqLocalEntryPending;
    private bool _mnqLocalBuy;
    private int _mnqLocalLots;
    private decimal _mnqLocalEntryPrice;
    private decimal _mnqLocalSlPrice;
    private decimal _mnqLocalTpPrice;
    private decimal _mnqPrevPolledPosition;
    private string _mnqLastDrawSignature = string.Empty;
    private DateTime _mnqPanelLastProbeRetry = DateTime.MinValue;
    // 2.64 探针退避/封顶/账户不符停枚举 + 单实例守卫 + 持仓轮询节流
    private static int _mnqPanelInstanceClaimed;
    private bool _mnqPanelOwnsClaim;
    private int _mnqProbeAttempts;
    private volatile bool _mnqProbeRunning;
    private volatile bool _mnqProbeStoppedAccountMismatch;
    private DateTime _mnqLastPositionPoll = DateTime.MinValue;
    // 2.63 UI 线程缓存字段：绘图线程只读这些普通字段，永不碰 WinForms 控件
    private decimal _mnqCachedLimitPrice;
    private volatile bool _mnqCachedLockChecked;
    private volatile int _mnqCachedLots = 1;
    private decimal _mnqCachedMousePrice;
    private volatile bool _mnqCachedMouseInChart;
    private volatile bool _mnqCachedOverPanel;
    private decimal _mnqCachedCurrentPrice;
    private decimal _mnqCachedAvgPrice; // 2.65 GetPosition.AveragePrice 反射
    private decimal _mnqCachedUnrealizedPnl;
    private bool _mnqPrevLeftButtonDown;
    // 2.66 SL/TP 拖动改价 + 原生浮盈有效标记
    private int _mnqDragTarget; // 0 none, 1 SL, 2 TP
    private int _mnqDragHover; // 2.68 悬停高亮目标
    private decimal _mnqDragOrigSl;
    private decimal _mnqDragOrigTp;
    // 2.69 低级鼠标钩子拖动：事件驱动捕获按下/移动/松开（50ms 轮询采样
    // 按下状态，按下后稍移动采样时鼠标已离线、判定丢失，Qian 反馈很难拖）。
    private IntPtr _mnqMouseHook;
    private MnqLowLevelMouseProc? _mnqMouseHookProc;
    private int _mnqDragStartY;
    private decimal _mnqDragStartPrice;
    private decimal _mnqDragPricePerPixel;
    // 2.69 多单挂单线逐条跟踪（取消单入场单限制）
    private readonly List<(bool Buy, int Lots, decimal Price, bool IsStop)> _mnqWorkingLimits = new();
    // 2.71 挂单以 Connector 实际未成交订单为准轮询同步（本地跟踪会脱节：
    // 平仓清本地状态后残留入场挂单在 NQ 图看不到、撤单 count=0，Qian 截图实证）
    private List<Order> _mnqActualWorkingOrders = new();
    private string _mnqOrdersSyncSignature = string.Empty;
    private volatile bool _mnqHasNativePnl;
    private DateTime _mnqLastPosPollLog = DateTime.MinValue;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
    private const int VkLButton = 0x01;
    private delegate IntPtr MnqLowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, MnqLowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MnqMsllHookStruct { public int X; public int Y; public uint MouseData; public uint Flags; public uint Time; public IntPtr ExtraInfo; }
    private DateTime _mnqPanelPnlDate = DateTime.UtcNow.Date;

    private void MnqPanelLog(string message)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ATAS", "StrategyLogs", "OPFStrategyV1");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "mnq_panel.log"),
                $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss.fff} MNQ_PANEL {message}{Environment.NewLine}");
        }
        catch { }
    }

    private static string MnqCodeFromNq(string? nqCode)
    {
        if (string.IsNullOrWhiteSpace(nqCode)) return string.Empty;
        var code = nqCode.Trim().ToUpperInvariant();
        // 2.64 只允许 NQ 根代码：NQH7 -> MNQH7；MNQ 图返回空（不弹面板/不跑探针）
        if (code.Length == 4 && code.StartsWith("NQ", StringComparison.Ordinal)
            && char.IsLetter(code[2]) && char.IsDigit(code[3]))
            return "M" + code;
        return string.Empty;
    }

    private bool MnqPanelIsSimulatedAccount(out string accountLabel)
    {
        accountLabel = LiveAccountScope.FromPortfolio(Portfolio);
        var text = accountLabel.ToUpperInvariant();
        var sim = text.Contains("SIM") || text.Contains("DEMO") || text.Contains("PAPER") || text.Contains("TEST");
        return sim;
    }

    // 跨品种探针：解析 MNQ 主力并校验月份一致，结果写日志。只解析不下单。
    private void MnqPanelProbe()
    {
        try
        {
            var nqCode = Security?.Code;
            var mnqCode = MnqCodeFromNq(nqCode);
            if (string.IsNullOrEmpty(mnqCode))
            {
                _mnqPanelProbe = $"fail chartCode={nqCode} not NQ/MNQ";
                MnqPanelLog($"PROBE {_mnqPanelProbe}");
                return;
            }
            if (Connector is null)
            {
                _mnqPanelProbe = "fail connector null";
                MnqPanelLog($"PROBE {_mnqPanelProbe}");
                return;
            }
            // 2.70 任何账户均可下单，探针不再因非模拟账户停枚举。
            var found = MnqPanelFindSecurities(mnqCode);
            var exact = found.FirstOrDefault(s =>
                string.Equals(s.Code, mnqCode, StringComparison.OrdinalIgnoreCase));
            _mnqSecurity = exact;
            _mnqPanelProbe = exact is null
                ? $"fail search {mnqCode} results={found.Length} codes={string.Join(",", found.Take(5).Select(s => s.Code))}"
                : $"ok {mnqCode} tick={exact.TickSize} exp={exact.Expiration:yyyy-MM-dd} connectorConnected={Connector.IsConnected} serverOco={Connector.IsSupportedServerOCO}";
            MnqPanelLog($"PROBE {_mnqPanelProbe} chart={nqCode} account={LiveAccountScope.FromPortfolio(Portfolio)} sim={MnqPanelIsSimulatedAccount(out _)}");
        }
        catch (Exception ex)
        {
            _mnqPanelProbe = $"fail {ex.GetType().Name}: {ex.Message}";
            MnqPanelLog($"PROBE {_mnqPanelProbe}");
        }
    }


    // 2.64 探针异步执行：枚举 AvailableSecurities 不在图表/UI 线程同步跑
    private void MnqPanelProbeAsync()
    {
        if (_mnqProbeRunning || _mnqPanelDisposing) return;
        _mnqProbeRunning = true;
        _ = Task.Run(() =>
        {
            try { MnqPanelProbe(); }
            finally { _mnqProbeRunning = false; }
        });
    }

    // 反射解析 MNQ Security：接口面无直接按代码查询，依次试 AvailableSecurities/Securities 属性与 GetSecurity 方法。
    private Security[] MnqPanelFindSecurities(string mnqCode)
    {
        var result = new List<Security>();
        try
        {
            var connector = Connector!;
            foreach (var propName in new[] { "AvailableSecurities", "Securities" })
            {
                var prop = connector.GetType().GetProperty(propName);
                if (prop?.GetValue(connector) is System.Collections.IEnumerable items)
                {
                    foreach (var item in items)
                        if (item is Security sec && sec.Code != null
                            && sec.Code.StartsWith("MNQ", StringComparison.OrdinalIgnoreCase))
                            result.Add(sec);
                    if (result.Count > 0) return result.ToArray();
                }
            }
            foreach (var methodName in new[] { "GetSecurity", "SearchSecurity" })
            {
                var method = connector.GetType().GetMethods()
                    .FirstOrDefault(m => m.Name == methodName && m.GetParameters().Length == 1
                        && m.GetParameters()[0].ParameterType == typeof(string));
                if (method?.Invoke(connector, new object[] { mnqCode }) is Security one)
                    result.Add(one);
            }
        }
        catch (Exception ex)
        {
            MnqPanelLog($"PROBE_FIND_ERROR {ex.GetType().Name}: {ex.Message}");
        }
        return result.ToArray();
    }

    // 2.61 面板开关持久化：启用时写状态文件，重启后 NQ 图自动恢复面板，
    // 不需 Qian 重开参数。手动关面板窗口则清除状态（下次不自动恢复）。
    private static string MnqPanelStatePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "ATAS", "StrategyLogs", "OPFStrategyV1", "mnq_panel_state.txt");

    private void MnqPanelSaveState(bool enabled)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MnqPanelStatePath)!);
            File.WriteAllText(MnqPanelStatePath,
                $"enabled={(enabled ? 1 : 0)}\nchart={Security?.Code}\n" +
                $"sl={_mnqPresetSlPoints.ToString(CultureInfo.InvariantCulture)}\n" +
                $"tp={_mnqPresetTpPoints.ToString(CultureInfo.InvariantCulture)}\n");
        }
        catch { }
    }

    private void MnqPanelLoadPresets()
    {
        try
        {
            if (!File.Exists(MnqPanelStatePath)) return;
            foreach (var l in File.ReadAllLines(MnqPanelStatePath))
            {
                var t = l.Trim();
                if (t.StartsWith("sl=", StringComparison.Ordinal)
                    && double.TryParse(t.Substring(3), NumberStyles.Any, CultureInfo.InvariantCulture, out var sl) && sl > 0)
                    _mnqPresetSlPoints = sl;
                if (t.StartsWith("tp=", StringComparison.Ordinal)
                    && double.TryParse(t.Substring(3), NumberStyles.Any, CultureInfo.InvariantCulture, out var tp) && tp > 0)
                    _mnqPresetTpPoints = tp;
            }
        }
        catch { }
    }

    private bool MnqPanelStateEnabledForThisChart()
    {
        try
        {
            if (!File.Exists(MnqPanelStatePath)) return false;
            var lines = File.ReadAllLines(MnqPanelStatePath);
            var enabled = lines.Any(l => l.Trim() == "enabled=1");
            var chart = lines.FirstOrDefault(l => l.StartsWith("chart=", StringComparison.Ordinal))
                ?.Substring(6).Trim();
            // 只在保存时的同一 NQ 合约图恢复，避免四品种各弹一个面板
            return enabled && !string.IsNullOrEmpty(chart)
                && string.Equals(chart, Security?.Code, StringComparison.OrdinalIgnoreCase)
                && MnqCodeFromNq(Security?.Code).Length > 0;
        }
        catch { return false; }
    }

    private void InitializeMnqPanel()
    {
        MnqPanelLoadPresets();
        if (!EnableMnqManualPanel && MnqPanelStateEnabledForThisChart())
        {
            EnableMnqManualPanel = true;
            MnqPanelLog($"PANEL_RESTORED_FROM_STATE chart={Security?.Code}");
        }
        if (!EnableMnqManualPanel) return;
        // 2.67 面板只允许 NQ 图：MNQ 等非 NQ 实例不得抢占单实例守卫
        // （2.66 重启后 MNQ 实例先 claim，NQ 图 PANEL_SKIP 面板不弹）
        if (MnqCodeFromNq(Security?.Code).Length == 0)
        {
            MnqPanelLog($"PANEL_SKIP non-NQ chart={Security?.Code}");
            return;
        }
        if (_mnqPanelOwnsClaim) return; // 同实例重复 Initialize 不重弹
        if (Interlocked.CompareExchange(ref _mnqPanelInstanceClaimed, 1, 0) != 0)
        {
            MnqPanelLog($"PANEL_SKIP duplicate instance chart={Security?.Code}");
            return;
        }
        _mnqPanelOwnsClaim = true;
        MnqPanelSaveState(true);
        try
        {
            MnqPanelProbeAsync();
            var thread = new Thread(() =>
            {
                try { BuildMnqPanelForm(); Application.Run(_mnqPanelForm); }
                catch (Exception ex) { MnqPanelLog($"PANEL_UI_ERROR {ex.GetType().Name}: {ex.Message}"); }
            })
            { IsBackground = true, Name = "MnqPanelUi" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            MnqPanelLog($"PANEL_INIT probe={_mnqPanelProbe}");
        }
        catch (Exception ex)
        {
            MnqPanelLog($"PANEL_INIT_ERROR {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void DisposeMnqPanel()
    {
        _mnqPanelDisposing = true;
        try
        {
            var form = _mnqPanelForm;
            _mnqPanelForm = null;
            if (form is { IsDisposed: false })
                form.BeginInvoke(() =>
                {
                    try { _mnqPanelTimer?.Stop(); _mnqPanelTimer?.Dispose(); } catch { }
                    try { form.Close(); } catch { }
                });
            else
            {
                try { _mnqPanelTimer?.Stop(); _mnqPanelTimer?.Dispose(); } catch { }
            }
            _mnqPanelTimer = null;
        }
        catch { }
        finally
        {
            if (_mnqPanelOwnsClaim)
            {
                _mnqPanelOwnsClaim = false;
                Interlocked.Exchange(ref _mnqPanelInstanceClaimed, 0);
            }
        }
    }

    private void BuildMnqPanelForm()
    {
        var form = new Form
        {
            Text = "MNQ 手动下单",
            TopMost = true,
            Width = 340,
            Height = 416,
            FormBorderStyle = FormBorderStyle.FixedToolWindow,
            StartPosition = FormStartPosition.Manual,
            Location = new System.Drawing.Point(80, 80),
        };
        _mnqPanelForm = form;
        form.FormClosing += (_, _) =>
        {
            if (!_mnqPanelDisposing)
            {
                MnqPanelSaveState(false);
                MnqPanelLog("PANEL_CLOSED_MANUALLY state_cleared");
            }
        };

        _mnqPanelAccount = new Label { Left = 10, Top = 8, Width = 320, Height = 36, Font = new System.Drawing.Font("Microsoft YaHei", 10, System.Drawing.FontStyle.Bold) };
        _mnqPanelPosition = new Label { Left = 10, Top = 46, Width = 320, Height = 22 };
        _mnqPanelStatus = new Label { Left = 10, Top = 348, Width = 320, Height = 44 };
        form.Controls.Add(_mnqPanelAccount);
        form.Controls.Add(_mnqPanelPosition);
        form.Controls.Add(_mnqPanelStatus);

        var lotsLabel = new Label { Text = "手数", Left = 10, Top = 74, Width = 40 };
        _mnqPanelLots = new NumericUpDown { Left = 52, Top = 72, Width = 56, Minimum = 1, Maximum = 99, Value = 1, Increment = 1 };
        var priceLabel = new Label { Text = "限价", Left = 122, Top = 74, Width = 40 };
        _mnqPanelLimitPrice = new NumericUpDown
        {
            Left = 164, Top = 72, Width = 96, DecimalPlaces = 2, Increment = 0.25m,
            Minimum = 0, Maximum = 100000,
        };
        _mnqPanelLockPrice = new CheckBox { Text = "锁定", Left = 266, Top = 74, Width = 56 };
        form.Controls.Add(lotsLabel);
        form.Controls.Add(_mnqPanelLots);
        form.Controls.Add(priceLabel);
        form.Controls.Add(_mnqPanelLimitPrice);
        form.Controls.Add(_mnqPanelLockPrice);

        // 2.78 SL/TP 预设点数输入（默认 8/12，改动即持久化；成交时读最新）
        var slLabel = new Label { Text = "SL点", Left = 10, Top = 106, Width = 40 };
        _mnqPanelSlPointsInput = new NumericUpDown
        {
            Left = 52, Top = 104, Width = 56, DecimalPlaces = 2, Increment = 0.25m,
            Minimum = 0.25m, Maximum = 500, Value = (decimal)_mnqPresetSlPoints,
        };
        var tpLabel = new Label { Text = "TP点", Left = 122, Top = 106, Width = 40 };
        _mnqPanelTpPointsInput = new NumericUpDown
        {
            Left = 164, Top = 104, Width = 56, DecimalPlaces = 2, Increment = 0.25m,
            Minimum = 0.25m, Maximum = 500, Value = (decimal)_mnqPresetTpPoints,
        };
        var presetHint = new Label { Text = "成交按此挂", Left = 228, Top = 106, Width = 96 };
        _mnqPanelSlPointsInput.ValueChanged += (_, _) =>
        {
            _mnqPresetSlPoints = (double)_mnqPanelSlPointsInput.Value;
            MnqPanelSaveState(true);
            MnqPanelLog($"PRESET sl={_mnqPresetSlPoints} tp={_mnqPresetTpPoints}");
        };
        _mnqPanelTpPointsInput.ValueChanged += (_, _) =>
        {
            _mnqPresetTpPoints = (double)_mnqPanelTpPointsInput.Value;
            MnqPanelSaveState(true);
            MnqPanelLog($"PRESET sl={_mnqPresetSlPoints} tp={_mnqPresetTpPoints}");
        };
        form.Controls.Add(slLabel);
        form.Controls.Add(_mnqPanelSlPointsInput);
        form.Controls.Add(tpLabel);
        form.Controls.Add(_mnqPanelTpPointsInput);
        form.Controls.Add(presetHint);

        Button Btn(string text, int left, int top, System.Drawing.Color back, Action onClick)
        {
            var b = new Button
            {
                Text = text, Left = left, Top = top, Width = 150, Height = 40,
                BackColor = back, ForeColor = System.Drawing.Color.White,
                Font = new System.Drawing.Font("Microsoft YaHei", 11, System.Drawing.FontStyle.Bold),
            };
            b.Click += (_, _) => { try { onClick(); } catch (Exception ex) { MnqPanelSetStatus($"错误 {ex.Message}"); } };
            form.Controls.Add(b);
            return b;
        }

        Btn("市价买", 10, 142, System.Drawing.Color.DarkGreen, () => _ = MnqPanelSubmitAsync(true, null));
        Btn("市价卖", 170, 142, System.Drawing.Color.DarkRed, () => _ = MnqPanelSubmitAsync(false, null));
        Btn("限价买", 10, 190, System.Drawing.Color.SeaGreen, () => MnqPanelStartPendingLimit(true));
        Btn("限价卖", 170, 190, System.Drawing.Color.IndianRed, () => MnqPanelStartPendingLimit(false));
        _mnqConfirmButton = Btn("确认挂单", 10, 238, System.Drawing.Color.DarkOrange, () => _ = MnqPanelConfirmPendingLimitAsync());
        _mnqCancelPendingButton = Btn("取消待挂", 170, 238, System.Drawing.Color.Gray, () => MnqPanelCancelPendingLimit());
        _mnqConfirmButton.Visible = false;
        _mnqCancelPendingButton.Visible = false;
        Btn("撤单", 10, 286, System.Drawing.Color.DimGray, () => _ = MnqPanelCancelAsync());
        Btn("平仓", 170, 286, System.Drawing.Color.DarkSlateBlue, () => _ = MnqPanelCloseAsync());

        // 2.63 点击定价靠定时器全局鼠标轮询，不再用 MouseEnter 锁定。
        MnqPanelInstallMouseHook();
        form.FormClosed += (_, _) => MnqPanelUninstallMouseHook();
        _mnqPanelTimer = new System.Windows.Forms.Timer { Interval = 50 };
        _mnqPanelTimer.Tick += (_, _) => MnqPanelRefreshUi();
        _mnqPanelTimer.Start();
        MnqPanelRefreshUi();
        MnqPanelSetStatus($"探针: {_mnqPanelProbe}");
    }

    private void MnqPanelSetStatus(string text)
    {
        var label = _mnqPanelStatus;
        if (label is null || label.IsDisposed) return;
        if (label.InvokeRequired) label.BeginInvoke(() => label.Text = text);
        else label.Text = text;
    }

    // 2.63 点击定价：待挂状态下图表内左键点击（上升沿）锁定点击价，再点改价。
    // 面板上的点击（overPanel）不算，避免点限价买/确认时误定价。
    private void MnqPanelPollClickPricing(bool overPanel, decimal mousePrice, bool inChart)
    {
        var down = (GetAsyncKeyState(VkLButton) & 0x8000) != 0;
        var clicked = down && !_mnqPrevLeftButtonDown;
        _mnqPrevLeftButtonDown = down;
        if (!clicked || _mnqPendingLimitBuy is not bool buy) return;
        if (overPanel || !inChart || mousePrice <= 0m) return;
        var price = Math.Round(mousePrice / 0.25m) * 0.25m;
        _mnqPendingPriceLocked = true;
        _mnqPendingLockedPrice = price;
        _mnqCachedLimitPrice = price;
        if (_mnqPanelLimitPrice is not null
            && price >= _mnqPanelLimitPrice.Minimum && price <= _mnqPanelLimitPrice.Maximum)
            _mnqPanelLimitPrice.Value = price;
        MnqPanelSetStatus($"待挂限价{(buy ? "买" : "卖")}已定价 @ {price:0.00}，移回面板点确认挂单（再点图表可改价）");
        MnqPanelLog($"PENDING_LIMIT_CLICK_PRICED buy={buy} price={price}");
    }

    // 2.68 SL/TP 拖动改价优化：像素容差 ±12px（原 ±1.5 点在当前缩放仅约 7px，
    // 100ms 轮询易错过按下瞬间，Qian 反馈很难拖成功）；整条线可抓、悬停高亮、
    // 按下即锁定跟随（拖出图区/压到面板也不丢）、松手撤旧挂新。
    private int MnqPanelDragHitTest(decimal mousePrice, decimal sl, decimal tp)
    {
        try
        {
            if (ChartInfo is not null)
            {
                var yMouse = ChartInfo.GetYByPrice(mousePrice, false);
                var dSl = sl > 0m ? Math.Abs(ChartInfo.GetYByPrice(sl, false) - yMouse) : double.MaxValue;
                var dTp = tp > 0m ? Math.Abs(ChartInfo.GetYByPrice(tp, false) - yMouse) : double.MaxValue;
                if (Math.Min(dSl, dTp) <= 16.0) return dSl <= dTp ? 1 : 2;
                return 0;
            }
        }
        catch { }
        if (sl > 0m && Math.Abs(mousePrice - sl) <= 3m) return 1;
        if (tp > 0m && Math.Abs(mousePrice - tp) <= 3m) return 2;
        return 0;
    }

    private void MnqPanelPollDrag(bool overPanel, decimal mousePrice, bool inChart, decimal pos)
    {
        // 2.69 拖动由鼠标钩子事件驱动；定时器只做悬停高亮。
        // 钩子安装失败时回退旧轮询拖动（按下采样判定）。
        if (_mnqDragTarget != 0) return;
        _mnqDragHover = 0;
        if (overPanel || !inChart || mousePrice <= 0m || pos == 0m
            || _mnqPendingLimitBuy is not null || !_mnqPanelProtectionSubmitted) return;
        decimal sl, tp;
        lock (_mnqPanelLock) { sl = _mnqLocalSlPrice; tp = _mnqLocalTpPrice; }
        var hit = MnqPanelDragHitTest(mousePrice, sl, tp);
        _mnqDragHover = hit;
        if (_mnqMouseHook != IntPtr.Zero) return;
        var down = (GetAsyncKeyState(VkLButton) & 0x8000) != 0;
        if (!down || hit == 0) return;
        MnqPanelDragBegin(hit, sl, tp, Cursor.Position.Y);
    }

    private void MnqPanelDragBegin(int hit, decimal sl, decimal tp, int startY)
    {
        _mnqDragTarget = hit;
        _mnqDragHover = hit;
        _mnqDragOrigSl = sl; _mnqDragOrigTp = tp;
        _mnqDragStartY = startY;
        _mnqDragStartPrice = hit == 1 ? sl : tp;
        _mnqDragPricePerPixel = 0m;
        try
        {
            if (ChartInfo is not null && _mnqDragStartPrice > 10m)
            {
                var dy = Math.Abs(ChartInfo.GetYByPrice(_mnqDragStartPrice - 10m, false)
                    - ChartInfo.GetYByPrice(_mnqDragStartPrice, false));
                if (dy > 0.5) _mnqDragPricePerPixel = 10m / (decimal)dy;
            }
        }
        catch { }
        MnqPanelLog($"DRAG_START target={(hit == 1 ? "SL" : "TP")} price={_mnqDragStartPrice} ppp={_mnqDragPricePerPixel:0.0000} hook={_mnqMouseHook != IntPtr.Zero}");
        MnqPanelSetStatus($"拖动{(hit == 1 ? "SL" : "TP")}中，松手提交改价");
    }

    private void MnqPanelDragMove(int y)
    {
        if (_mnqDragTarget == 0 || _mnqDragPricePerPixel <= 0m) return;
        var price = Math.Round((_mnqDragStartPrice - (y - _mnqDragStartY) * _mnqDragPricePerPixel) / 0.25m) * 0.25m;
        if (price <= 0m) return;
        lock (_mnqPanelLock)
        {
            if (_mnqDragTarget == 1) _mnqLocalSlPrice = price;
            else _mnqLocalTpPrice = price;
        }
    }

    private void MnqPanelDragEnd()
    {
        if (_mnqDragTarget == 0) return;
        var target = _mnqDragTarget;
        _mnqDragTarget = 0;
        _mnqDragHover = 0;
        decimal newSl, newTp;
        lock (_mnqPanelLock) { newSl = _mnqLocalSlPrice; newTp = _mnqLocalTpPrice; }
        var cur = _mnqCachedCurrentPrice;
        var dir = _mnqPanelEntryDirection;
        var pos = _mnqPanelCachedPosition;
        var valid = dir != 0 && newSl > 0m && newTp > 0m
            && (cur <= 0m || (newSl - cur) * dir < 0m && (newTp - cur) * dir > 0m);
        MnqPanelLog($"DRAG_END target={(target == 1 ? "SL" : "TP")} sl={newSl} tp={newTp} cur={cur} valid={valid}");
        if (!valid || pos == 0m)
        {
            lock (_mnqPanelLock) { _mnqLocalSlPrice = _mnqDragOrigSl; _mnqLocalTpPrice = _mnqDragOrigTp; }
            MnqPanelSetStatus("拖动价无效（SL/TP 须在现价两侧），保持原保护单");
            return;
        }
        _ = Task.Run(async () =>
        {
            await MnqPanelCancelProtectionAsync();
            await MnqPanelSubmitProtectionAsync(newSl, newTp);
        });
        MnqPanelSetStatus($"SL {newSl:0.00} / TP {newTp:0.00} 改价重挂中");
    }

    // 2.69 WH_MOUSE_LL：按下瞬间判定是否抓中 SL/TP 线，抓中吞掉按下/松开
    // （防 ATAS 图表平移抢拖动），移动事件不吞（让图表重绘跟随），
    // 价格按像素位移换算实时跟随，不节流、不依赖 PriceBelowMouse 刷新。
    private void MnqPanelInstallMouseHook()
    {
        try
        {
            _mnqMouseHookProc = MnqPanelMouseHookCallback;
            _mnqMouseHook = SetWindowsHookEx(14, _mnqMouseHookProc, GetModuleHandle(null), 0);
            MnqPanelLog($"MOUSE_HOOK installed={_mnqMouseHook != IntPtr.Zero}");
        }
        catch (Exception ex) { MnqPanelLog($"MOUSE_HOOK_FAIL {ex.GetType().Name}: {ex.Message}"); }
    }

    private void MnqPanelUninstallMouseHook()
    {
        try { if (_mnqMouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mnqMouseHook); } catch { }
        _mnqMouseHook = IntPtr.Zero;
    }

    private IntPtr MnqPanelMouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode >= 0 && !_mnqPanelDisposing)
            {
                var msg = wParam.ToInt32();
                var data = System.Runtime.InteropServices.Marshal.PtrToStructure<MnqMsllHookStruct>(lParam);
                if (msg == 0x0201) // WM_LBUTTONDOWN
                {
                    if (_mnqDragTarget == 0 && _mnqPanelCachedPosition != 0m
                        && _mnqPendingLimitBuy is null && _mnqPanelProtectionSubmitted
                        && !MnqPanelCursorOverPanel())
                    {
                        var mousePrice = 0m;
                        try { mousePrice = MouseLocationInfo?.PriceBelowMouse ?? 0m; } catch { }
                        if (mousePrice <= 0m) mousePrice = _mnqCachedMousePrice;
                        decimal sl, tp;
                        lock (_mnqPanelLock) { sl = _mnqLocalSlPrice; tp = _mnqLocalTpPrice; }
                        var hit = mousePrice > 0m ? MnqPanelDragHitTest(mousePrice, sl, tp) : 0;
                        if (hit != 0)
                        {
                            MnqPanelDragBegin(hit, sl, tp, data.Y);
                            return (IntPtr)1;
                        }
                    }
                }
                else if (msg == 0x0200) // WM_MOUSEMOVE
                {
                    if (_mnqDragTarget != 0) MnqPanelDragMove(data.Y);
                }
                else if (msg == 0x0202) // WM_LBUTTONUP
                {
                    if (_mnqDragTarget != 0)
                    {
                        MnqPanelDragEnd();
                        return (IntPtr)1;
                    }
                }
            }
        }
        catch { }
        return CallNextHookEx(_mnqMouseHook, nCode, wParam, lParam);
    }

    private bool MnqPanelCursorOverPanel()
    {
        try
        {
            var form = _mnqPanelForm;
            return form is { IsDisposed: false } && form.Bounds.Contains(Cursor.Position);
        }
        catch { return false; }
    }

    // 2.65 现价源修复：跨品种解析的 MNQ Security 无行情订阅，LastTrade/Bid/Ask
    // 恒 0（日志 cur=0），导致市价 refPrice/entryAvg=0、保护单未挂、盈亏算不出。
    // 改依次取 MNQ 合约 -> NQ 图合约（同指数同价）-> 当前 bar 收盘。
    private decimal MnqPanelCurrentPrice()
    {
        try
        {
            foreach (var sec in new[] { _mnqSecurity, Security })
            {
                if (sec is null) continue;
                if (sec.LastTradePrice is decimal last && last > 0m) return last;
                if (sec.BestBidPrice > 0m && sec.BestAskPrice > 0m)
                    return (sec.BestBidPrice + sec.BestAskPrice) / 2m;
            }
            if (CurrentBar >= 1 && GetCandle(CurrentBar - 1) is { } candle && candle.Close > 0m)
                return candle.Close;
        }
        catch { }
        return 0m;
    }

    // 2.62 持仓轮询状态机：0→非0 视为入场成交，触发 SL/TP；非0→0 视为离场，清本地状态。
    private void MnqPanelPollPosition(decimal pos)
    {
        var prev = _mnqPrevPolledPosition;
        _mnqPrevPolledPosition = pos;
        if (pos != 0m && _mnqCachedAvgPrice > 0m && _mnqPanelEntryAvgPrice <= 0m)
            _mnqPanelEntryAvgPrice = _mnqCachedAvgPrice;
        if (prev == 0m && pos != 0m)
        {
            MnqPanelPruneWorkingLimits(pos);
            bool submitProtection;
            lock (_mnqPanelLock)
            {
                _mnqLocalWorkingLimit = false;
                _mnqLocalEntryPending = false;
                if (_mnqCachedAvgPrice > 0m)
                    _mnqPanelEntryAvgPrice = _mnqCachedAvgPrice;
                else if (_mnqPanelEntryAvgPrice <= 0m)
                    _mnqPanelEntryAvgPrice = _mnqLocalEntryPrice > 0m
                        ? _mnqLocalEntryPrice : MnqPanelCurrentPrice();
                if (_mnqPanelEntryDirection == 0)
                    _mnqPanelEntryDirection = pos > 0 ? 1 : -1;
                _mnqPanelEntryFilledQty = Math.Abs(pos);
                submitProtection = !_mnqPanelProtectionSubmitted;
                if (submitProtection) _mnqPanelProtectionSubmitted = true;
            }
            MnqPanelLog($"STATE position_open pos={pos} entryAvg={_mnqPanelEntryAvgPrice} dir={_mnqPanelEntryDirection} protection={(submitProtection ? "submit" : "already")}");
            if (submitProtection) _ = MnqPanelSubmitProtectionAsync();
        }
        else if (prev != 0m && pos != 0m && prev != pos)
        {
            MnqPanelPruneWorkingLimits(pos - prev);
            // 2.66 加仓/减仓成交：均价读原生，按新仓位重算 SL/TP 重挂
            lock (_mnqPanelLock)
            {
                _mnqLocalEntryPending = false;
                _mnqLocalWorkingLimit = false;
                if (_mnqCachedAvgPrice > 0m) _mnqPanelEntryAvgPrice = _mnqCachedAvgPrice;
                _mnqPanelEntryDirection = pos > 0 ? 1 : -1;
                _mnqPanelEntryFilledQty = Math.Abs(pos);
                _mnqPanelProtectionSubmitted = true;
            }
            MnqPanelLog($"STATE position_changed prev={prev} pos={pos} entryAvg={_mnqPanelEntryAvgPrice} reprotect");
            _ = Task.Run(async () =>
            {
                await MnqPanelCancelProtectionAsync();
                await MnqPanelSubmitProtectionAsync();
            });
        }
        else if (prev != 0m && pos == 0m)
        {
            var cur = MnqPanelCurrentPrice();
            lock (_mnqPanelLock)
            {
                if (_mnqPanelEntryAvgPrice > 0m && _mnqPanelEntryDirection != 0 && cur > 0m)
                {
                    var points = (cur - _mnqPanelEntryAvgPrice) * _mnqPanelEntryDirection;
                    _mnqPanelSessionPnl += points * 2m * Math.Abs(prev);
                    MnqPanelLog($"STATE position_flat estExit={cur} estPoints={points:0.00} pnlDay={_mnqPanelSessionPnl:0.00}");
                }
                else
                {
                    MnqPanelLog("STATE position_flat");
                }
                _mnqLocalWorkingLimit = _mnqWorkingLimits.Count > 0;
                _mnqLocalEntryPending = false;
                _mnqLocalEntryPrice = 0m;
                _mnqLocalSlPrice = 0m;
                _mnqLocalTpPrice = 0m;
                _mnqPanelEntryAvgPrice = 0m;
                _mnqPanelEntryFilledQty = 0m;
                _mnqPanelEntryDirection = 0;
                _mnqPanelProtectionSubmitted = false;
                // 2.71 平仓不清入场单跟踪：残留限价挂单仍在场，清了就撤不掉也看不到
                if (_mnqPanelSlOrder is not null) _mnqPanelOrders.Remove(_mnqPanelSlOrder);
                if (_mnqPanelTpOrder is not null) _mnqPanelOrders.Remove(_mnqPanelTpOrder);
                _mnqPanelSlOrder = null;
                _mnqPanelTpOrder = null;
            }
            _ = MnqPanelCancelProtectionAsync();
            var residual = _mnqWorkingLimits.Count;
            MnqPanelSetStatus(residual > 0
                ? $"MNQ 已离场，仍有 {residual} 笔挂单（图上已画，点撤单处理）"
                : "MNQ 已离场，本地状态清除");
            if (residual > 0) MnqPanelLog($"STATE flat_residual_working_limits={residual}");
        }
    }


    // 2.71 以 Connector 实际未成交订单为准同步挂单（每 500ms 随持仓轮询）：
    // NQ 图逐条画所有 MNQ 挂单，撤单撤全部实际挂单。跨品种 Order.Unfilled
    // 在 NQ 实例恒 0，故以 State 非终态判定，手数 Unfilled>0 取 Unfilled 否则
    // QuantityToFill。Connector 看不到 MNQ 单时保留本地跟踪兜底（不误清）。
    private void MnqPanelSyncActualOrders(decimal pos)
    {
        try
        {
            if (_mnqSecurity is null || Connector is null) return;
            var account = LiveAccountScope.FromPortfolio(Portfolio);
            var all = Connector.Orders
                .Where(o => o.Security is not null
                    && string.Equals(o.Security.Code, _mnqSecurity.Code, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(LiveAccountScope.FromPortfolio(o.Portfolio), account, StringComparison.Ordinal))
                .ToList();
            if (all.Count == 0) return; // 平台不可见时保留本地跟踪
            var working = all.Where(o => !IsInactiveOrderState(o.State.ToString())
                && o.Type != OrderTypes.Market).ToList();
            lock (_mnqPanelLock)
            {
                _mnqActualWorkingOrders = working;
                // 持仓中保护单由 SL/TP 线表示，不重复画；空仓时残留保护单也要画出来
                var drawable = working.Where(o => pos == 0m
                    || o.Comment is null
                    || (!o.Comment.Contains("|SL", StringComparison.Ordinal)
                        && !o.Comment.Contains("|TP", StringComparison.Ordinal)));
                _mnqWorkingLimits.Clear();
                foreach (var o in drawable)
                {
                    var price = o.Type == OrderTypes.Stop ? o.TriggerPrice : o.Price;
                    if (price <= 0m) continue;
                    var qty = o.Unfilled > 0m ? o.Unfilled : o.QuantityToFill;
                    _mnqWorkingLimits.Add((o.Direction == OrderDirections.Buy,
                        Math.Max(1, (int)Math.Round(qty)), price, o.Type == OrderTypes.Stop));
                }
                _mnqLocalWorkingLimit = _mnqWorkingLimits.Count > 0;
            }
            var signature = string.Join(";", working.Select(o =>
                $"{o.Direction}{o.Type}@{(o.Type == OrderTypes.Stop ? o.TriggerPrice : o.Price):0.00}x{(o.Unfilled > 0m ? o.Unfilled : o.QuantityToFill):0}:{o.State}"));
            if (signature != _mnqOrdersSyncSignature)
            {
                _mnqOrdersSyncSignature = signature;
                MnqPanelLog($"ORDERS_SYNC actual={working.Count} [{signature}] pos={pos}");
            }
        }
        catch (Exception ex)
        {
            var msg = $"ORDERS_SYNC_ERROR {ex.GetType().Name}: {ex.Message}";
            if (_mnqOrdersSyncSignature != msg)
            {
                _mnqOrdersSyncSignature = msg;
                MnqPanelLog(msg);
            }
        }
    }

    // 2.69 持仓变化时按变化方向/手数摘掉已成交的挂单线（回调不回实例的启发式）
    private void MnqPanelPruneWorkingLimits(decimal delta)
    {
        lock (_mnqPanelLock)
        {
            var remain = Math.Abs(delta);
            for (var i = 0; i < _mnqWorkingLimits.Count && remain > 0m;)
            {
                var w = _mnqWorkingLimits[i];
                if ((delta > 0m) == w.Buy)
                {
                    remain -= w.Lots;
                    _mnqWorkingLimits.RemoveAt(i);
                }
                else i++;
            }
            _mnqLocalWorkingLimit = _mnqWorkingLimits.Count > 0;
        }
    }

    private void MnqPanelRefreshUi()
    {
        try
        {
            // 2.64 探针重试：30 秒退避、最多 10 次、异步执行；账户不符时
            // 不枚举合约，只每 30 秒廉价复查账户（切回模拟自动恢复探针）
            if (_mnqSecurity is null && Connector is not null && !_mnqProbeRunning
                && (DateTime.UtcNow - _mnqPanelLastProbeRetry).TotalSeconds >= 30)
            {
                if (_mnqProbeStoppedAccountMismatch)
                {
                    _mnqPanelLastProbeRetry = DateTime.UtcNow;
                    _mnqProbeStoppedAccountMismatch = false;
                    _mnqProbeAttempts = 0;
                    MnqPanelProbeAsync();
                }
                else if (_mnqProbeAttempts < 10)
                {
                    _mnqPanelLastProbeRetry = DateTime.UtcNow;
                    _mnqProbeAttempts++;
                    MnqPanelLog($"PROBE_RETRY attempt={_mnqProbeAttempts}/10");
                    MnqPanelProbeAsync();
                }
                else if (_mnqProbeAttempts == 10)
                {
                    _mnqProbeAttempts++;
                    MnqPanelLog("PROBE_STOP retry cap reached (10), no more enumeration");
                    MnqPanelSetStatus($"探针已停（重试上限）: {_mnqPanelProbe}");
                }
            }
            var sim = MnqPanelIsSimulatedAccount(out var account);
            if (_mnqPanelAccount is not null)
            {
                _mnqPanelAccount.Text = sim
                    ? $"模拟账户 {account}"
                    : $"账户 {account}";
                _mnqPanelAccount.ForeColor = sim ? System.Drawing.Color.DarkGreen : System.Drawing.Color.DarkRed;
            }
            // 2.64 持仓轮询节流：GetPosition 每 500ms 一次（定时器 250ms）
            decimal pos;
            if ((DateTime.UtcNow - _mnqLastPositionPoll).TotalMilliseconds >= 500)
            {
                _mnqLastPositionPoll = DateTime.UtcNow;
                pos = MnqPanelPositionVolume();
                _mnqPanelCachedPosition = pos;
                MnqPanelSyncActualOrders(pos);
                MnqPanelPollPosition(pos);
            }
            else
            {
                pos = _mnqPanelCachedPosition;
            }
            _mnqCachedCurrentPrice = MnqPanelCurrentPrice();
            if ((DateTime.UtcNow - _mnqLastPosPollLog).TotalSeconds >= 30)
            {
                _mnqLastPosPollLog = DateTime.UtcNow;
                MnqPanelLog($"POS_POLL pos={pos} cur={_mnqCachedCurrentPrice} entryAvg={_mnqPanelEntryAvgPrice} workingLimit={_mnqLocalWorkingLimit} entryPending={_mnqLocalEntryPending} protection={_mnqPanelProtectionSubmitted}");
            }
            var pnl = MnqPanelSessionPnlNow();
            if (_mnqPanelPosition is not null)
            {
                var floatText = "";
                if (pos != 0m && _mnqPanelEntryAvgPrice > 0m && _mnqCachedCurrentPrice > 0m
                    && _mnqPanelEntryDirection != 0)
                {
                    var pnlUsd = _mnqHasNativePnl ? _mnqCachedUnrealizedPnl
                        : (_mnqCachedCurrentPrice - _mnqPanelEntryAvgPrice) * _mnqPanelEntryDirection * 2m * Math.Abs(pos);
                    var pts = Math.Abs(pos) > 0m ? pnlUsd / (2m * Math.Abs(pos)) : 0m;
                    floatText = $" 浮盈 ${pnlUsd:+0.00;-0.00;0.00} ({pts:+0.00;-0.00}点)";
                }
                _mnqPanelPosition.Text = $"MNQ 持仓 {pos:0} 手{floatText}  挂单 {_mnqWorkingLimits.Count} 笔  面板日盈亏 ${pnl:0.00}";
            }
            // 2.63 缓存 UI 状态供绘图线程读；限价框跟随鼠标价（已点击定价则冻结，
            // 不自动解锁）；点击定价轮询在同一 tick 内完成。
            {
                var mouse = MouseLocationInfo;
                var overPanel = MnqPanelCursorOverPanel();
                var mousePrice = mouse?.PriceBelowMouse ?? 0m;
                var inChart = !overPanel && mouse is not null && !mouse.IsMouseLeave && mousePrice > 0m;
                _mnqCachedOverPanel = overPanel;
                _mnqCachedMouseInChart = inChart;
                if (inChart) _mnqCachedMousePrice = Math.Round(mousePrice / 0.25m) * 0.25m;
                _mnqCachedLockChecked = _mnqPanelLockPrice?.Checked ?? false;
                _mnqCachedLots = (int)(_mnqPanelLots?.Value ?? 1m);
                MnqPanelPollClickPricing(overPanel, mousePrice, inChart);
                MnqPanelPollDrag(overPanel, mousePrice, inChart, pos);
                if (_mnqPanelLimitPrice is not null)
                {
                    if (inChart && !_mnqCachedLockChecked && !_mnqPendingPriceLocked)
                    {
                        var aligned = _mnqCachedMousePrice;
                        if (aligned != _mnqPanelLimitPrice.Value
                            && aligned >= _mnqPanelLimitPrice.Minimum
                            && aligned <= _mnqPanelLimitPrice.Maximum)
                            _mnqPanelLimitPrice.Value = aligned;
                    }
                    _mnqCachedLimitPrice = _mnqPanelLimitPrice.Value;
                }
            }
        }
        catch { }
    }

    private decimal MnqPanelPositionVolume()
    {
        try
        {
            if (_mnqSecurity is null || Connector is null || Portfolio is null) return 0m;
            var position = Connector.GetPosition(Portfolio, _mnqSecurity, null);
            if (position is null) { _mnqCachedAvgPrice = 0m; _mnqCachedUnrealizedPnl = 0m; _mnqHasNativePnl = false; return 0m; }
            // 2.65 反射读持仓均价/未实现盈亏（原生口径），失败不影响手数
            try
            {
                var t = position.GetType();
                if (t.GetProperty("AveragePrice")?.GetValue(position) is decimal avg && avg > 0m)
                    _mnqCachedAvgPrice = avg;
                if (t.GetProperty("UnrealizedPnL")?.GetValue(position) is decimal upnl)
                { _mnqCachedUnrealizedPnl = upnl; _mnqHasNativePnl = true; }
            }
            catch { }
            return position.Volume;
        }
        catch { return 0m; }
    }

    private decimal MnqPanelSessionPnlNow()
    {
        if (DateTime.UtcNow.Date != _mnqPanelPnlDate)
        {
            _mnqPanelPnlDate = DateTime.UtcNow.Date;
            _mnqPanelSessionPnl = 0m;
        }
        return _mnqPanelSessionPnl;
    }

    private bool _mnqRiskBuy;
    private string? MnqPanelRiskCheck(int lots, bool isMarket)
    {
        if (!EnableMnqManualPanel) return "面板未启用";
        if (_mnqSecurity is null) return $"MNQ 合约未解析（探针: {_mnqPanelProbe}）";
        if (Connector is null || !Connector.IsConnected) return "连接未就绪";
        if (lots < 1) return "手数须 ≥1";
        // 2.70 Qian 确认去掉模拟账户限制：任何账户（CQG/考试盘/实盘）均可下单。
        // 2.69 Qian 明确取消下单限制：限价/市价可多单，不限总仓位、
        // 不限反向手数（可反手）、不限未成交入场单数量。
        // 2.70 Qian 明确去掉日亏/周亏等所有亏损锁定（实盘数据、模拟账户）；面板日盈亏仅显示。
        if (isMarket && _mnqSecurity.BestBidPrice > 0m && _mnqSecurity.BestAskPrice > 0m
            && _mnqSecurity.BestAskPrice - _mnqSecurity.BestBidPrice > 0.50m)
            return "MNQ 价差超 2 tick，市价单拒绝";
        // 月份一致：NQ 图合约与 MNQ 合约月份后缀一致
        var nqCode = Security?.Code ?? string.Empty;
        if (!string.Equals(MnqCodeFromNq(nqCode), _mnqSecurity.Code, StringComparison.OrdinalIgnoreCase))
            return $"合约月份不一致 NQ={nqCode} MNQ={_mnqSecurity.Code}";
        return null;
    }

    private async Task MnqPanelSubmitAsync(bool buy, decimal? limitPrice)
    {
        var lots = _mnqCachedLots;
        _mnqRiskBuy = buy;
        var reject = MnqPanelRiskCheck(lots, limitPrice is null);
        if (reject is not null)
        {
            MnqPanelSetStatus($"拒绝: {reject}");
            MnqPanelLog($"REJECT buy={buy} limit={limitPrice} lots={lots} reason={reject}");
            return;
        }
        var order = new Order
        {
            Portfolio = Portfolio,
            Security = _mnqSecurity,
            Type = limitPrice is null ? OrderTypes.Market : OrderTypes.Limit,
            Direction = buy ? OrderDirections.Buy : OrderDirections.Sell,
            Price = limitPrice ?? 0m,
            QuantityToFill = lots,
            TimeInForce = TimeInForce.Day,
            Comment = $"OPF|MNQ_PANEL|ENTRY|{DateTime.UtcNow:yyyyMMddHHmmss}",
            AutoCancel = false,
        };
        var dir = buy ? 1 : -1;
        var existingPos = MnqPanelPositionVolume();
        var isAddOrReduce = existingPos != 0m;
        if (isAddOrReduce && limitPrice is null)
        {
            // 2.66 市价加/减仓前先撤保护单防双触发，成交后按新仓位重挂；
            // 2.68 限价加/减仓挂单期间保留原保护，成交后在持仓变化处撤旧重挂
            await MnqPanelCancelProtectionAsync();
            lock (_mnqPanelLock) { _mnqPanelProtectionSubmitted = false; _mnqLocalEntryPending = true; }
            MnqPanelLog($"ADD_REDUCE_START pos={existingPos} buy={buy} lots={lots}");
        }
        var refPrice = limitPrice ?? MnqPanelCurrentPrice();
        var stopPoints = (decimal)_mnqPresetSlPoints;
        var targetPoints = (decimal)_mnqPresetTpPoints;
        lock (_mnqPanelLock)
        {
            _mnqPanelEntryOrder = order;
            _mnqPanelOrders.Add(order);
            if (!isAddOrReduce && _mnqWorkingLimits.Count == 0)
            {
                _mnqPanelEntryFilledQty = 0m;
                _mnqPanelEntryAvgPrice = 0m;
                _mnqPanelEntryDirection = dir;
                _mnqPanelProtectionSubmitted = false;
            }
            // 2.62 本地状态：绘图/风控/保护触发全靠它，不等回调
            _mnqLocalBuy = buy;
            _mnqLocalLots = lots;
            _mnqLocalEntryPrice = refPrice;
            if (!isAddOrReduce && _mnqWorkingLimits.Count == 0)
            {
                _mnqLocalSlPrice = refPrice > 0m ? refPrice - dir * stopPoints : 0m;
                _mnqLocalTpPrice = refPrice > 0m ? refPrice + dir * targetPoints : 0m;
            }
            if (limitPrice is decimal lp) _mnqWorkingLimits.Add((buy, lots, lp, false));
            _mnqLocalWorkingLimit = _mnqWorkingLimits.Count > 0;
            _mnqLocalEntryPending = limitPrice is null;
        }
        MnqPanelLog($"STATE entry_recorded buy={buy} type={order.Type} refPrice={refPrice} lots={lots} planSl={_mnqLocalSlPrice} planTp={_mnqLocalTpPrice}");
        try
        {
            // 跨品种下单：先 OpenOrderAsync，失败改 Connector.RegisterOrderAsync
            try
            {
                await OpenOrderAsync(order);
                MnqPanelLog($"ENTRY_SENT via=OpenOrderAsync buy={buy} type={order.Type} price={order.Price} lots={lots} code={_mnqSecurity!.Code}");
            }
            catch (Exception ex)
            {
                MnqPanelLog($"ENTRY_OPENORDER_FAIL {ex.GetType().Name}: {ex.Message} fallback=RegisterOrderAsync");
                await Connector!.RegisterOrderAsync(order);
                MnqPanelLog($"ENTRY_SENT via=RegisterOrderAsync buy={buy} type={order.Type} price={order.Price} lots={lots}");
            }
            MnqPanelSetStatus(limitPrice is null
                ? $"市价{(buy ? "买" : "卖")} {lots} 手已发"
                : $"限价{(buy ? "买" : "卖")} {lots} 手 @ {limitPrice:0.00} 已挂");
        }
        catch (Exception ex)
        {
            lock (_mnqPanelLock)
            {
                if (limitPrice is decimal lp2) _mnqWorkingLimits.Remove((buy, lots, lp2, false));
                _mnqLocalWorkingLimit = _mnqWorkingLimits.Count > 0;
                _mnqLocalEntryPending = false;
            }
            MnqPanelSetStatus($"下单失败: {ex.Message}");
            MnqPanelLog($"ENTRY_FAIL {ex.GetType().Name}: {ex.Message}");
            if (isAddOrReduce && MnqPanelPositionVolume() != 0m)
            {
                lock (_mnqPanelLock) { _mnqPanelProtectionSubmitted = true; }
                _ = MnqPanelSubmitProtectionAsync();
            }
        }
    }

    // 2.66 只撤 SL/TP 保护单（拖动改价/加减仓用），不动入场单
    private async Task MnqPanelCancelProtectionAsync()
    {
        Order? sl, tp;
        lock (_mnqPanelLock)
        {
            sl = _mnqPanelSlOrder; tp = _mnqPanelTpOrder;
            _mnqPanelSlOrder = null; _mnqPanelTpOrder = null;
            if (sl is not null) _mnqPanelOrders.Remove(sl);
            if (tp is not null) _mnqPanelOrders.Remove(tp);
        }
        foreach (var o in new[] { sl, tp })
        {
            if (o is null) continue;
            try { await CancelOrderAsync(o); }
            catch { try { await Connector!.CancelOrderAsync(o); } catch { } }
        }
        MnqPanelLog("PROTECTION_CANCELLED");
    }

    private async Task MnqPanelCancelAsync()
    {
        // 2.62 平台 Order 状态不回 NQ 实例（Unfilled 恒 0），对全部跟踪单尝试撤单
        MnqPanelSyncActualOrders(_mnqPanelCachedPosition);
        List<Order> working;
        lock (_mnqPanelLock)
        {
            // 2.71 撤全部实际挂单：本地跟踪 ∪ Connector 实际未成交订单
            working = _mnqPanelOrders.Concat(_mnqActualWorkingOrders).Distinct().ToList();
            _mnqPanelOrders.Clear();
            _mnqWorkingLimits.Clear();
            _mnqLocalWorkingLimit = false;
            if (_mnqPanelCachedPosition == 0m)
            {
                _mnqLocalWorkingLimit = false;
                _mnqLocalEntryPending = false;
                _mnqLocalEntryPrice = 0m;
            }
            _mnqLocalSlPrice = 0m;
            _mnqLocalTpPrice = 0m;
            _mnqPanelSlOrder = null;
            _mnqPanelTpOrder = null;
        }
        foreach (var order in working)
        {
            try { await CancelOrderAsync(order); }
            catch (Exception ex)
            {
                try { await Connector!.CancelOrderAsync(order); }
                catch { MnqPanelLog($"CANCEL_FAIL {order.Comment} {ex.Message}"); }
            }
        }
        MnqPanelSetStatus($"撤单 {working.Count} 笔");
        MnqPanelLog($"CANCEL count={working.Count} STATE local_cleared");
    }

    private async Task MnqPanelCloseAsync()
    {
        var pos = MnqPanelPositionVolume();
        if (pos == 0m || _mnqSecurity is null)
        {
            MnqPanelSyncActualOrders(0m);
            MnqPanelSetStatus(_mnqWorkingLimits.Count > 0
                ? $"无 MNQ 持仓，但有 {_mnqWorkingLimits.Count} 笔残留挂单，点撤单处理"
                : "无 MNQ 持仓");
            return;
        }
        // 2.71 平仓先撤全部挂单（含残留入场单+保护单）再市价平仓
        await MnqPanelCancelAsync();
        var order = new Order
        {
            Portfolio = Portfolio,
            Security = _mnqSecurity,
            Type = OrderTypes.Market,
            Direction = pos > 0 ? OrderDirections.Sell : OrderDirections.Buy,
            QuantityToFill = Math.Abs(pos),
            TimeInForce = TimeInForce.Day,
            Comment = $"OPF|MNQ_PANEL|CLOSE|{DateTime.UtcNow:yyyyMMddHHmmss}",
            AutoCancel = false,
        };
        try
        {
            await OpenOrderAsync(order);
            MnqPanelSetStatus($"平仓 {Math.Abs(pos):0} 手已发");
            MnqPanelLog($"CLOSE_SENT pos={pos}");
        }
        catch (Exception ex)
        {
            MnqPanelSetStatus($"平仓失败: {ex.Message}");
            MnqPanelLog($"CLOSE_FAIL {ex.GetType().Name}: {ex.Message}");
        }
    }

    // 成交回调钩子（主文件 OnNewMyTrade 调用）：面板入场成交后挂 SL/TP OCO
    private void MnqPanelOnTrade(MyTrade trade)
    {
        if (!EnableMnqManualPanel || trade?.Order?.Comment is null) return;
        if (!trade.Order.Comment.Contains("MNQ_PANEL", StringComparison.Ordinal)) return;
        try
        {
            var isEntry = trade.Order.Comment.Contains("|ENTRY|", StringComparison.Ordinal);
            if (!isEntry)
            {
                // 保护/平仓成交：估算面板盈亏（MNQ $2/点/手）
                if (_mnqPanelEntryAvgPrice > 0m && _mnqPanelEntryDirection != 0)
                {
                    var points = (trade.Price - _mnqPanelEntryAvgPrice) * _mnqPanelEntryDirection;
                    _mnqPanelSessionPnl += points * 2m * trade.Volume;
                    MnqPanelLog($"EXIT_FILL price={trade.Price} vol={trade.Volume} pnlDay={_mnqPanelSessionPnl:0.00}");
                }
                return;
            }
            lock (_mnqPanelLock)
            {
                var newQty = _mnqPanelEntryFilledQty + trade.Volume;
                _mnqPanelEntryAvgPrice = newQty > 0
                    ? (_mnqPanelEntryAvgPrice * _mnqPanelEntryFilledQty + trade.Price * trade.Volume) / newQty
                    : trade.Price;
                _mnqPanelEntryFilledQty = newQty;
                if (_mnqPanelProtectionSubmitted) return;
                _mnqPanelProtectionSubmitted = true;
            }
            _ = MnqPanelSubmitProtectionAsync();
        }
        catch (Exception ex)
        {
            MnqPanelLog($"TRADE_HOOK_ERROR {ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task MnqPanelSubmitProtectionAsync(decimal? slOverride = null, decimal? tpOverride = null)
    {
        try
        {
            // 2.69 保护单数量/方向跟随实际总仓位（多单/反手后本地累计量不可靠）
            var actualPos = MnqPanelPositionVolume();
            var qty = actualPos != 0m ? Math.Abs(actualPos) : _mnqPanelEntryFilledQty;
            var entry = _mnqCachedAvgPrice > 0m ? _mnqCachedAvgPrice : _mnqPanelEntryAvgPrice;
            var dir = actualPos != 0m ? (actualPos > 0m ? 1 : -1) : _mnqPanelEntryDirection;
            if (actualPos != 0m)
                lock (_mnqPanelLock) { _mnqPanelEntryDirection = dir; _mnqPanelEntryFilledQty = qty; _mnqPanelEntryAvgPrice = entry; }
            if (qty <= 0 || entry <= 0 || dir == 0 || _mnqSecurity is null) return;
            // 2.78 读最新预设（限价挂单期间改预设，成交时按最新挂）
            var stopPoints = (decimal)_mnqPresetSlPoints;
            var targetPoints = (decimal)_mnqPresetTpPoints;
            var stop = slOverride ?? entry - dir * stopPoints;
            var target = tpOverride ?? entry + dir * targetPoints;
            lock (_mnqPanelLock)
            {
                _mnqLocalSlPrice = stop;
                _mnqLocalTpPrice = target;
            }
            var oco = $"OPF-MNQ-PANEL-{DateTime.UtcNow:yyyyMMddHHmmss}";
            var exitDir = dir > 0 ? OrderDirections.Sell : OrderDirections.Buy;
            var sl = new Order
            {
                Portfolio = Portfolio, Security = _mnqSecurity, Type = OrderTypes.Stop,
                Direction = exitDir, TriggerPrice = stop, QuantityToFill = qty,
                TimeInForce = TimeInForce.Day, OCOGroup = oco,
                Comment = "OPF|MNQ_PANEL|SL", AutoCancel = false,
            };
            var tp = new Order
            {
                Portfolio = Portfolio, Security = _mnqSecurity, Type = OrderTypes.Limit,
                Direction = exitDir, Price = target, QuantityToFill = qty,
                TimeInForce = TimeInForce.Day, OCOGroup = oco,
                Comment = "OPF|MNQ_PANEL|TP", AutoCancel = false,
            };
            lock (_mnqPanelLock)
            {
                _mnqPanelSlOrder = sl;
                _mnqPanelTpOrder = tp;
                _mnqPanelOrders.Add(sl);
                _mnqPanelOrders.Add(tp);
            }
            await OpenOrderAsync(sl);
            await OpenOrderAsync(tp);
            MnqPanelSetStatus($"成交 @ {entry:0.00}，SL {stop:0.00} / TP {target:0.00} 已挂");
            MnqPanelLog($"PROTECTION entry={entry} qty={qty} sl={stop} tp={target} presetSl={_mnqPresetSlPoints} presetTp={_mnqPresetTpPoints} oco={oco}");
        }
        catch (Exception ex)
        {
            MnqPanelSetStatus($"保护单失败: {ex.Message}（请手动处理）");
            MnqPanelLog($"PROTECTION_FAIL {ex.GetType().Name}: {ex.Message}");
        }
    }

    // 2.61 限价闭环：点限价买/卖进入待挂，图上预览线跟随鼠标价，确认才落单
    private void MnqPanelStartPendingLimit(bool buy)
    {
        _mnqPendingLimitBuy = buy;
        _mnqPendingPriceLocked = false;
        _mnqPendingLockedPrice = 0m;
        if (_mnqConfirmButton is not null) _mnqConfirmButton.Visible = true;
        if (_mnqCancelPendingButton is not null) _mnqCancelPendingButton.Visible = true;
        MnqPanelSetStatus($"待挂限价{(buy ? "买" : "卖")}：鼠标移到目标价点击定价，再移回面板点确认挂单");
        MnqPanelLog($"PENDING_LIMIT_START buy={buy}");
    }

    private void MnqPanelCancelPendingLimit()
    {
        _mnqPendingLimitBuy = null;
        _mnqPendingPriceLocked = false;
        _mnqPendingLockedPrice = 0m;
        if (_mnqConfirmButton is not null) _mnqConfirmButton.Visible = false;
        if (_mnqCancelPendingButton is not null) _mnqCancelPendingButton.Visible = false;
        MnqPanelSetStatus("已取消待挂");
        MnqPanelLog("PENDING_LIMIT_CANCEL");
    }

    private async Task MnqPanelConfirmPendingLimitAsync()
    {
        if (_mnqPendingLimitBuy is not bool buy) return;
        var price = _mnqPendingPriceLocked && _mnqPendingLockedPrice > 0m
            ? _mnqPendingLockedPrice
            : _mnqCachedLimitPrice;
        _mnqPendingLimitBuy = null;
        _mnqPendingPriceLocked = false;
        _mnqPendingLockedPrice = 0m;
        if (_mnqConfirmButton is not null) _mnqConfirmButton.Visible = false;
        if (_mnqCancelPendingButton is not null) _mnqCancelPendingButton.Visible = false;
        MnqPanelLog($"PENDING_LIMIT_CONFIRM buy={buy} price={price}");
        await MnqPanelSubmitAsync(buy, price);
    }

    // 2.62 NQ 图上绘制 MNQ 状态：全用本地状态 + 轮询持仓，不依赖平台 Order 状态/回调
    private void DrawMnqPanelState(RenderContext context)
    {
        if (!EnableMnqManualPanel || ChartInfo is null) return;
        try
        {
            bool workingLimit, entryPending, localBuy, protection;
            int lots, entryDir;
            decimal entryPrice, slPrice, tpPrice, entryAvg;
            lock (_mnqPanelLock)
            {
                workingLimit = _mnqLocalWorkingLimit;
                entryPending = _mnqLocalEntryPending;
                localBuy = _mnqLocalBuy;
                lots = _mnqLocalLots;
                entryPrice = _mnqLocalEntryPrice;
                slPrice = _mnqLocalSlPrice;
                tpPrice = _mnqLocalTpPrice;
                entryAvg = _mnqPanelEntryAvgPrice;
                entryDir = _mnqPanelEntryDirection;
                protection = _mnqPanelProtectionSubmitted;
            }
            var pos = _mnqPanelCachedPosition;
            var green = System.Drawing.Color.FromArgb(255, 40, 220, 120);
            var red = System.Drawing.Color.FromArgb(255, 255, 70, 70);
            var drawn = new List<string>();
            // 待挂预览线跟随鼠标价（2.63 只读缓存字段；点击定价后实线冻结）
            if (_mnqPendingLimitBuy is bool pendingBuy)
            {
                var price = _mnqPendingPriceLocked && _mnqPendingLockedPrice > 0m
                    ? _mnqPendingLockedPrice
                    : _mnqCachedMouseInChart && !_mnqCachedLockChecked && _mnqCachedMousePrice > 0m
                        ? _mnqCachedMousePrice
                        : _mnqCachedLimitPrice;
                if (price > 0m)
                {
                    DrawMnqLine(context, price, pendingBuy ? green : red, 2, !_mnqPendingPriceLocked,
                        _mnqPendingPriceLocked
                            ? $"待挂限价{(pendingBuy ? "买" : "卖")} @ {price:0.00} 已定价 回面板确认挂单"
                            : $"待挂限价{(pendingBuy ? "买" : "卖")} @ {price:0.00} 点击定价");
                    drawn.Add($"pending:{price:0.00}:priced={_mnqPendingPriceLocked}");
                }
            }
            // 已挂限价入场单逐条显示（2.69 多单）
            List<(bool Buy, int Lots, decimal Price, bool IsStop)> workingList;
            lock (_mnqPanelLock) { workingList = _mnqWorkingLimits.ToList(); }
            foreach (var w in workingList)
            {
                DrawMnqLine(context, w.Price, w.IsStop ? System.Drawing.Color.FromArgb(255, 255, 140, 0) : w.Buy ? green : red, 2, w.IsStop,
                    $"MNQ{(w.IsStop ? "止损" : "限价")}{(w.Buy ? "买" : "卖")} {w.Lots}手 @ {w.Price:0.00}");
                drawn.Add($"workingLimit:{(w.Buy ? "B" : "S")}{w.Lots}@{w.Price:0.00}{(w.IsStop ? ":stop" : "")}");
            }
            if (workingList.Count == 0 && workingLimit && entryPrice > 0m)
            {
                DrawMnqLine(context, entryPrice, localBuy ? green : red, 2, false,
                    $"MNQ限价{(localBuy ? "买" : "卖")} {lots}手 @ {entryPrice:0.00}");
                drawn.Add($"workingLimit:{entryPrice:0.00}");
            }
            else if (entryPending && entryPrice > 0m && pos == 0m)
            {
                DrawMnqLine(context, entryPrice, localBuy ? green : red, 2, true,
                    $"MNQ市价{(localBuy ? "买" : "卖")} {lots}手 已发 @~{entryPrice:0.00}");
                drawn.Add($"marketPending:{entryPrice:0.00}");
            }
            // 持仓入场线 + 浮动盈亏
            if (pos != 0m)
            {
                var cur = _mnqCachedCurrentPrice;
                var linePrice = entryAvg > 0m ? entryAvg : cur;
                if (linePrice > 0m)
                {
                    var pnlText = "";
                    var pnlUsd = 0m;
                    if (entryAvg > 0m && entryDir != 0)
                    {
                        // 2.66 浮盈读原生 UnrealizedPnL 同步（自算用 NQ 现价与 MNQ 有偏差）
                        pnlUsd = _mnqHasNativePnl ? _mnqCachedUnrealizedPnl
                            : cur > 0m ? (cur - entryAvg) * entryDir * 2m * Math.Abs(pos) : 0m;
                        var points = Math.Abs(pos) > 0m ? pnlUsd / (2m * Math.Abs(pos)) : 0m;
                        pnlText = $" 浮盈 ${pnlUsd:+0.00;-0.00;0.00} ({points:+0.00;-0.00}点)";
                    }
                    var pnlColor = pnlText.Length == 0
                        ? System.Drawing.Color.FromArgb(255, 255, 215, 0)
                        : pnlUsd >= 0m ? green : red;
                    DrawMnqLine(context, linePrice, pnlColor, 2, false,
                        entryAvg > 0m
                            ? $"MNQ{(pos > 0 ? "多" : "空")} {Math.Abs(pos):0}手 @ {entryAvg:0.00}{pnlText}"
                            : $"MNQ{(pos > 0 ? "多" : "空")} {Math.Abs(pos):0}手 (入场价未知)");
                    drawn.Add($"position:{pos}:{linePrice:0.00}");
                }
            }
            // SL/TP 线（本地价格；挂单中显示为计划，持仓中为已挂保护）
            if (slPrice > 0m && (pos != 0m || workingLimit || entryPending))
            {
                var slHot = _mnqDragTarget == 1 || _mnqDragHover == 1;
                DrawMnqLine(context, slPrice, System.Drawing.Color.FromArgb(255, 255, 140, 0), slHot ? 5 : 2, !slHot,
                    (pos != 0m && protection ? $"SL @ {slPrice:0.00}" : $"计划SL @ {slPrice:0.00}")
                    + (_mnqDragTarget == 1 ? " 拖动中松手提交" : _mnqDragHover == 1 ? " 按住可拖" : "")
                    + (entryAvg > 0m && entryDir != 0
                        ? $" (${(slPrice - entryAvg) * entryDir * 2m * Math.Max(1m, Math.Abs(pos)):+0.00;-0.00})" : ""));
                drawn.Add($"sl:{slPrice:0.00}");
            }
            if (tpPrice > 0m && (pos != 0m || workingLimit || entryPending))
            {
                var tpHot = _mnqDragTarget == 2 || _mnqDragHover == 2;
                DrawMnqLine(context, tpPrice, green, tpHot ? 5 : 2, !tpHot,
                    (pos != 0m && protection ? $"TP @ {tpPrice:0.00}" : $"计划TP @ {tpPrice:0.00}")
                    + (_mnqDragTarget == 2 ? " 拖动中松手提交" : _mnqDragHover == 2 ? " 按住可拖" : "")
                    + (entryAvg > 0m && entryDir != 0
                        ? $" (${(tpPrice - entryAvg) * entryDir * 2m * Math.Max(1m, Math.Abs(pos)):+0.00;-0.00})" : ""));
                drawn.Add($"tp:{tpPrice:0.00}");
            }
            // 诊断日志：绘制签名变化时记一行（避免逐帧刷日志）
            var signature = string.Join("|", drawn);
            if (signature != _mnqLastDrawSignature)
            {
                _mnqLastDrawSignature = signature;
                MnqPanelLog($"DRAW {(signature.Length == 0 ? "none" : signature)} pos={pos} cur={_mnqCachedCurrentPrice} entryAvg={entryAvg}");
            }
        }
        catch (Exception ex)
        {
            var msg = $"DRAW_ERROR {ex.GetType().Name}: {ex.Message}";
            if (_mnqLastDrawSignature != msg)
            {
                _mnqLastDrawSignature = msg;
                MnqPanelLog(msg);
            }
        }
    }

    private void DrawMnqLine(RenderContext context, decimal price,
        System.Drawing.Color color, int width, bool dashed, string label)
    {
        var y = (int)ChartInfo!.GetYByPrice(price, false);
        if (y < ChartArea.Top || y > ChartArea.Bottom) return;
        var plotRight = ChartInfo.PriceChartContainer?.Region.Right ?? ChartArea.Right;
        var pen = new RenderPen(color, width);
        if (dashed)
        {
            for (var x = ChartArea.X; x < plotRight; x += 14)
                context.DrawLine(pen, x, y, Math.Min(x + 8, plotRight), y);
        }
        else
        {
            context.DrawLine(pen, ChartArea.X, y, plotRight, y);
        }
        var font = new RenderFont("Microsoft YaHei", 12, System.Drawing.FontStyle.Bold);
        var size = context.MeasureString(label, font);
        int textW = (int)Math.Ceiling((double)size.Width);
        int textH = (int)Math.Ceiling((double)size.Height);
        int labelX = Math.Max(ChartArea.X + 2, plotRight - textW - 14);
        int labelY = Math.Clamp(y - textH - 4, ChartArea.Top + 2,
            Math.Max(ChartArea.Top + 2, ChartArea.Bottom - textH - 6));
        context.FillRectangle(System.Drawing.Color.FromArgb(210, 8, 10, 16),
            new System.Drawing.Rectangle(labelX - 5, labelY - 2, textW + 10, textH + 4));
        context.DrawString(label, font, color, labelX, labelY);
    }
}
