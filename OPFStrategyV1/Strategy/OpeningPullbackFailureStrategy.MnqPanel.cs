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
    // 2.89 保护单操作串行门:拖动改价并发交错曾致重复SELL LMT/STP
    private readonly SemaphoreSlim _mnqProtectionGate = new(1,1);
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
    private System.Threading.Timer? _mnqCursorTimer; // 2.90 手型光标高频覆盖
    private int _mnqDragStartY;
    private decimal _mnqDragStartPrice;
    private decimal _mnqDragPricePerPixel;
    // 2.69 多单挂单线逐条跟踪（取消单入场单限制）
    private readonly List<(bool Buy, int Lots, decimal Price, bool IsStop)> _mnqWorkingLimits = new();
    // 2.81 每笔限价挂单各自计划SL/TP（旧单组状态只首单写入，第二笔无计划线）
    private sealed class MnqWorkingPlan { public bool Buy; public int Lots; public decimal Price; public decimal Sl; public decimal Tp; }
    private readonly List<MnqWorkingPlan> _mnqWorkingPlans = new();
    // 2.82 X按钮+从单子线拖出SL/TP：缓存鼠标图表坐标/绘图右界供钩子命中X区
    private volatile int _mnqCachedMouseX = -1;
    private volatile int _mnqCachedMouseY = -1;
    private volatile int _mnqCachedPlotRight;
    private volatile int _mnqCachedPlotLeft;
    private bool _mnqSlCancelled;
    private bool _mnqTpCancelled;
    // 拖出创建: 0 none, 1 挂单计划, 2 持仓保护
    private int _mnqCreateDragKind;
    private MnqWorkingPlan? _mnqCreateDragPlan;
    private decimal _mnqCreateDragEntry;
    private int _mnqCreateDragDir;
    private decimal _mnqCreateDragOrigSl;
    private decimal _mnqCreateDragOrigTp;
    private int _mnqCreateDragSide; // 2.84 拖出方向锁定 0未定 1 SL 2 TP
    // 2.84 X/按钮命中矩形(绘图时登记,贴价格轴左侧;钩子按矩形命中)
    private sealed class MnqHitRect { public string Kind=""; public decimal Price; public int X,Y,W,H; public bool Buy; public int Lots; public bool IsStop; public MnqWorkingPlan? Plan; }
    private readonly List<MnqHitRect> _mnqHitRects = new();
    private int _mnqCreateDragLastY;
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
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr hInstance, int lpCursorName);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr SetCursor(IntPtr hCursor);
    // 2.91 WM_SETCURSOR子类化:ATAS(WPF)在WM_SETCURSOR重置十字,定时器SetCursor被覆盖
    private delegate IntPtr MnqWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint="SetWindowLongPtrW", SetLastError=true)] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(System.Drawing.Point pt);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    private MnqWndProc? _mnqWndProc;
    private readonly Dictionary<IntPtr,IntPtr> _mnqOrigWndProcs = new();
    private DateTime _mnqLastCursorLog = DateTime.MinValue;
    private bool MnqCursorOverHit()
    {
        if (_mnqPanelDisposing || _mnqCachedOverPanel || !_mnqCachedMouseInChart) return false;
        bool over; lock (_mnqPanelLock) over = _mnqHitRects.Any(h => _mnqCachedMouseX >= h.X-4 && _mnqCachedMouseX <= h.X+h.W+4 && _mnqCachedMouseY >= h.Y-4 && _mnqCachedMouseY <= h.Y+h.H+4);
        return over || _mnqDragHover != 0 || _mnqDragTarget != 0 || _mnqCreateDragKind != 0;
    }
    private IntPtr MnqPanelWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        IntPtr orig; lock (_mnqPanelLock) _mnqOrigWndProcs.TryGetValue(hWnd, out orig);
        if ((msg == 0x0020 || msg == 0x0200) && MnqCursorOverHit())
        {
            SetCursor(LoadCursor(IntPtr.Zero, 32649));
            if ((DateTime.UtcNow-_mnqLastCursorLog).TotalSeconds>=5){_mnqLastCursorLog=DateTime.UtcNow;MnqPanelLog($"CURSOR_HAND msg=0x{msg:X} hwnd={hWnd} mouse={_mnqCachedMouseX},{_mnqCachedMouseY}");}
            if (msg == 0x0020) return (IntPtr)1;
        }
        return orig != IntPtr.Zero ? CallWindowProc(orig, hWnd, msg, wParam, lParam) : IntPtr.Zero;
    }
    private void MnqSubclassWindowUnderCursor()
    {
        try {
            var hwnd = WindowFromPoint(Cursor.Position);
            if (hwnd == IntPtr.Zero) return;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != (uint)Environment.ProcessId) return;
            lock (_mnqPanelLock) { if (_mnqOrigWndProcs.ContainsKey(hwnd)) return; }
            _mnqWndProc ??= MnqPanelWndProc;
            var ptr = System.Runtime.InteropServices.Marshal.GetFunctionPointerForDelegate(_mnqWndProc);
            var orig = SetWindowLongPtr(hwnd, -4, ptr);
            if (orig != IntPtr.Zero) { lock (_mnqPanelLock) _mnqOrigWndProcs[hwnd]=orig; MnqPanelLog($"CURSOR_SUBCLASS hwnd={hwnd}"); }
        } catch { }
    }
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
            // 2.90 LL钩子在ATAS收到WM_MOUSEMOVE之前执行,ATAS随后WM_SETCURSOR
            // 把光标重置为十字,钩子内SetCursor被覆盖(Qian反馈手型没加)。
            // 改12ms定时器持续覆盖:ATAS只在移动时重置,定时器在其后赢回。
            _mnqCursorTimer?.Dispose();
            _mnqCursorTimer = new System.Threading.Timer(_ =>
            {
                try { MnqSubclassWindowUnderCursor(); if (MnqCursorOverHit()) SetCursor(LoadCursor(IntPtr.Zero, 32649)); } catch { }
            }, null, 0, 30);
        }
        catch (Exception ex) { MnqPanelLog($"MOUSE_HOOK_FAIL {ex.GetType().Name}: {ex.Message}"); }
    }

    private void MnqPanelUninstallMouseHook()
    {
        try { if (_mnqMouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mnqMouseHook); } catch { }
        _mnqMouseHook = IntPtr.Zero;
        try { _mnqCursorTimer?.Dispose(); } catch { }
        _mnqCursorTimer = null;
        try { lock (_mnqPanelLock) { foreach (var kv in _mnqOrigWndProcs) SetWindowLongPtr(kv.Key, -4, kv.Value); _mnqOrigWndProcs.Clear(); } } catch { }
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
                    if (_mnqDragTarget == 0 && _mnqCreateDragKind == 0
                        && _mnqPendingLimitBuy is null && !MnqPanelCursorOverPanel()
                        && MnqPanelHandleLinePress(data.Y))
                        return (IntPtr)1;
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
                    else if (_mnqCreateDragKind != 0) MnqPanelCreateDragMove(data.Y);
                    // 2.89 悬停X/SL/TP按钮或SL/TP线显示手型
                    try {
                        bool over;
                        lock (_mnqPanelLock) over = _mnqHitRects.Any(h => _mnqCachedMouseX >= h.X-2 && _mnqCachedMouseX <= h.X+h.W+2 && _mnqCachedMouseY >= h.Y-2 && _mnqCachedMouseY <= h.Y+h.H+2);
                        if (over || _mnqDragHover != 0 || _mnqDragTarget != 0 || _mnqCreateDragKind != 0)
                            SetCursor(LoadCursor(IntPtr.Zero, 32649)); // IDC_HAND
                    } catch { }
                }
                else if (msg == 0x0202) // WM_LBUTTONUP
                {
                    if (_mnqDragTarget != 0)
                    {
                        MnqPanelDragEnd();
                        return (IntPtr)1;
                    }
                    if (_mnqCreateDragKind != 0)
                    {
                        MnqPanelCreateDragEnd();
                        return (IntPtr)1;
                    }
                }
            }
        }
        catch { }
        return CallNextHookEx(_mnqMouseHook, nCode, wParam, lParam);
    }


    // 2.82 线上按下处理：X区(右端32px)点击执行取消/平仓；单子线按下开始拖出SL/TP。
    // 返回true表示吞掉按下（防图表平移）。命中按价格像素距≤14。
    private bool MnqPanelHandleLinePress(int screenY)
    {
        try
        {
            var mousePrice = 0m;
            try { mousePrice = MouseLocationInfo?.PriceBelowMouse ?? 0m; } catch { }
            if (mousePrice <= 0m) mousePrice = _mnqCachedMousePrice;
            if (mousePrice <= 0m || ChartInfo is null) return false;
            double Dist(decimal price) => price > 0m
                ? Math.Abs(ChartInfo.GetYByPrice(price, false) - ChartInfo.GetYByPrice(mousePrice, false))
                : double.MaxValue;
            bool Near(decimal price) => Dist(price) <= 16.0; // X区防误触
            bool NearDrag(decimal price) => Dist(price) <= 24.0; // 2.84 拖线容差加大
            var pos = _mnqPanelCachedPosition;
            List<(bool Buy, int Lots, decimal Price, bool IsStop)> working;
            List<MnqWorkingPlan> plans;
            decimal sl, tp, entryAvg;
            lock (_mnqPanelLock)
            {
                working = _mnqWorkingLimits.ToList();
                plans = _mnqWorkingPlans.ToList();
                sl = _mnqLocalSlPrice; tp = _mnqLocalTpPrice; entryAvg = _mnqPanelEntryAvgPrice;
            }
            // 2.84 按绘图登记的矩形命中(贴价格轴左侧原生位置)
            List<MnqHitRect> hits;
            lock (_mnqPanelLock) hits = _mnqHitRects.ToList();
            var hit = hits.LastOrDefault(h => _mnqCachedMouseX >= h.X - 2 && _mnqCachedMouseX <= h.X + h.W + 2
                && _mnqCachedMouseY >= h.Y - 2 && _mnqCachedMouseY <= h.Y + h.H + 2);
            if (hit is not null)
            {
                if ((hit.Kind == "btnSl" || hit.Kind == "btnTp") && pos != 0m)
                {
                    _mnqCreateDragKind = 2; _mnqCreateDragPlan = null;
                    _mnqCreateDragEntry = entryAvg; _mnqCreateDragDir = pos > 0 ? 1 : -1;
                    lock (_mnqPanelLock) { _mnqCreateDragOrigSl = _mnqLocalSlPrice; _mnqCreateDragOrigTp = _mnqLocalTpPrice; }
                    MnqPanelDragBeginCreate(screenY, entryAvg);
                    _mnqCreateDragSide = hit.Kind == "btnSl" ? 1 : 2;
                    MnqPanelLog($"CREATE_DRAG_START nativeBtn side={_mnqCreateDragSide} entry={entryAvg}");
                    return true;
                }
                if (hit.Kind == "sl" && pos != 0m && _mnqPanelProtectionSubmitted) { _ = MnqPanelCancelProtectionSideAsync(true); return true; }
                if (hit.Kind == "tp" && pos != 0m && _mnqPanelProtectionSubmitted) { _ = MnqPanelCancelProtectionSideAsync(false); return true; }
                if (hit.Kind == "planSl" && hit.Plan is not null) { lock (_mnqPanelLock) hit.Plan.Sl = 0m; MnqPanelLog($"X_PLAN_SL entry={hit.Plan.Price}"); MnqPanelSetStatus("计划SL已取消，回到挂单线（从挂单线拖出可重设）"); return true; }
                if (hit.Kind == "planTp" && hit.Plan is not null) { lock (_mnqPanelLock) hit.Plan.Tp = 0m; MnqPanelLog($"X_PLAN_TP entry={hit.Plan.Price}"); MnqPanelSetStatus("计划TP已取消，回到挂单线（从挂单线拖出可重设）"); return true; }
                if (hit.Kind == "pos" && pos != 0m) { MnqPanelLog("X_POSITION_CLOSE"); _ = MnqPanelCloseAsync(); return true; }
                if (hit.Kind == "working") { _ = MnqPanelCancelOneWorkingAsync(hit.Buy, hit.Price, hit.IsStop); return true; }
                return false;
            }
            // 非X区：单子线按下拖出SL/TP。2.84 最近线优先(防多线重叠抢错),
            // 已有SL/TP线更近时交原拖动逻辑;叉掉一侧后该侧价=0不挡持仓线。
            var dSlTp = Math.Min(Dist(sl), Dist(tp));
            MnqWorkingPlan? bestPlan = null; var bestDist = double.MaxValue;
            foreach (var pl in plans)
                if (NearDrag(pl.Price) && Dist(pl.Price) < bestDist) { bestDist = Dist(pl.Price); bestPlan = pl; }
            var dPos = pos != 0m ? Dist(entryAvg) : double.MaxValue;
            if (pos != 0m && _mnqPanelProtectionSubmitted && dSlTp <= 16.0
                && dSlTp <= Math.Min(bestDist, dPos)) return false;
            if (bestPlan is not null && bestDist <= dPos)
            {
                var pl = bestPlan;
                _mnqCreateDragKind = 1; _mnqCreateDragPlan = pl;
                _mnqCreateDragEntry = pl.Price; _mnqCreateDragDir = pl.Buy ? 1 : -1;
                _mnqCreateDragOrigSl = pl.Sl; _mnqCreateDragOrigTp = pl.Tp;
                MnqPanelDragBeginCreate(screenY, pl.Price);
                MnqPanelLog($"CREATE_DRAG_START plan buy={pl.Buy} entry={pl.Price} dist={bestDist:0}");
                return true;
            }
            if (pos != 0m && NearDrag(entryAvg))
            {
                _mnqCreateDragKind = 2; _mnqCreateDragPlan = null;
                _mnqCreateDragEntry = entryAvg; _mnqCreateDragDir = pos > 0 ? 1 : -1;
                lock (_mnqPanelLock) { _mnqCreateDragOrigSl = _mnqLocalSlPrice; _mnqCreateDragOrigTp = _mnqLocalTpPrice; }
                MnqPanelDragBeginCreate(screenY, entryAvg);
                MnqPanelLog($"CREATE_DRAG_START position pos={pos} entry={entryAvg} dist={dPos:0}");
                return true;
            }
        }
        catch (Exception ex) { MnqPanelLog($"LINE_PRESS_ERROR {ex.GetType().Name}: {ex.Message}"); }
        return false;
    }

    private void MnqPanelDragBeginCreate(int startY, decimal entry)
    {
        _mnqCreateDragSide = 0;
        _mnqCreateDragLastY = startY;
        _mnqDragStartY = startY;
        _mnqDragStartPrice = entry;
        _mnqDragPricePerPixel = 0m;
        try
        {
            if (ChartInfo is not null && entry > 10m)
            {
                var dy = Math.Abs(ChartInfo.GetYByPrice(entry - 10m, false) - ChartInfo.GetYByPrice(entry, false));
                if (dy > 0.5) _mnqDragPricePerPixel = 10m / (decimal)dy;
            }
        }
        catch { }
        MnqPanelSetStatus("拖出SL/TP中：往亏损侧拖=SL，往盈利侧拖=TP，松手确认");
    }

    private void MnqPanelCreateDragMove(int y)
    {
        if (_mnqCreateDragKind == 0 || _mnqDragPricePerPixel <= 0m) return;
        var price = Math.Round((_mnqDragStartPrice - (y - _mnqDragStartY) * _mnqDragPricePerPixel) / 0.25m) * 0.25m;
        if (price <= 0m) return;
        _mnqCreateDragLastY = y;
        var rel = (price - _mnqCreateDragEntry) * _mnqCreateDragDir;
        // 2.84 方向锁定:拖出>=1点定侧,之后不因抖动/回穿入场价翻侧,线连续跟随
        if (_mnqCreateDragSide == 0 && Math.Abs(rel) >= 1m)
            _mnqCreateDragSide = rel < 0m ? 1 : 2;
        if (_mnqCreateDragSide == 0) return;
        lock (_mnqPanelLock)
        {
            if (_mnqCreateDragKind == 1 && _mnqCreateDragPlan is { } pl)
            {
                if (_mnqCreateDragSide == 1) pl.Sl = price; else pl.Tp = price;
            }
            else if (_mnqCreateDragKind == 2)
            {
                if (_mnqCreateDragSide == 1) _mnqLocalSlPrice = price; else _mnqLocalTpPrice = price;
            }
        }
    }

    private void MnqPanelCreateDragEnd()
    {
        var kind = _mnqCreateDragKind;
        _mnqCreateDragKind = 0;
        if (kind == 1 && _mnqCreateDragPlan is { } pl)
        {
            // 几乎没拖动=普通点击，恢复原计划
            if (_mnqCreateDragSide == 0 || Math.Abs(_mnqCreateDragLastY - _mnqDragStartY) < 4)
            { lock (_mnqPanelLock) { pl.Sl = _mnqCreateDragOrigSl; pl.Tp = _mnqCreateDragOrigTp; } return; }
            MnqPanelLog($"CREATE_DRAG_END plan entry={pl.Price} sl={pl.Sl} tp={pl.Tp}");
            MnqPanelSetStatus($"计划SL {pl.Sl:0.00} / TP {pl.Tp:0.00} 已设（成交按此挂保护）");
        }
        else if (kind == 2)
        {
            decimal newSl, newTp;
            lock (_mnqPanelLock) { newSl = _mnqLocalSlPrice; newTp = _mnqLocalTpPrice; }
            if (_mnqCreateDragSide == 0 || Math.Abs(_mnqCreateDragLastY - _mnqDragStartY) < 4)
            { lock (_mnqPanelLock) { _mnqLocalSlPrice = _mnqCreateDragOrigSl; _mnqLocalTpPrice = _mnqCreateDragOrigTp; } return; }
            if (newSl != _mnqCreateDragOrigSl) _mnqSlCancelled = false;
            if (newTp != _mnqCreateDragOrigTp) _mnqTpCancelled = false;
            MnqPanelLog($"CREATE_DRAG_END position sl={newSl} tp={newTp}");
            _ = Task.Run(async () =>
            {
                await MnqPanelCancelProtectionAsync();
                await MnqPanelSubmitProtectionAsync(newSl > 0m ? newSl : null, newTp > 0m ? newTp : null);
            });
            MnqPanelSetStatus($"SL {newSl:0.00} / TP {newTp:0.00} 重挂中");
        }
        _mnqCreateDragPlan = null;
    }

    // 2.82 撤单笔挂单（X按钮）
    private async Task MnqPanelCancelOneWorkingAsync(bool buy, decimal price, bool isStop)
    {
        MnqPanelSyncActualOrders(_mnqPanelCachedPosition);
        List<Order> targets;
        lock (_mnqPanelLock)
        {
            targets = _mnqActualWorkingOrders.Where(o =>
                (o.Direction == OrderDirections.Buy) == buy
                && (o.Type == OrderTypes.Stop) == isStop
                && (isStop ? o.TriggerPrice : o.Price) == price
                && (o.Comment is null || (!o.Comment.Contains("|SL", StringComparison.Ordinal)
                    && !o.Comment.Contains("|TP", StringComparison.Ordinal)))).ToList();
            if (targets.Count == 0)
                targets = _mnqPanelOrders.Where(o =>
                    (o.Direction == OrderDirections.Buy) == buy && o.Price == price).ToList();
            foreach (var t in targets) _mnqPanelOrders.Remove(t);
            _mnqWorkingLimits.RemoveAll(w => w.Buy == buy && w.Price == price && w.IsStop == isStop);
            _mnqWorkingPlans.RemoveAll(pl => pl.Buy == buy && pl.Price == price);
            _mnqLocalWorkingLimit = _mnqWorkingLimits.Count > 0;
        }
        foreach (var o in targets)
        {
            try { await CancelOrderAsync(o); }
            catch { try { await Connector!.CancelOrderAsync(o); } catch { } }
        }
        MnqPanelLog($"X_CANCEL_ONE buy={buy} price={price} stop={isStop} count={targets.Count}");
        MnqPanelSetStatus(targets.Count > 0 ? $"已撤{(buy ? "买" : "卖")}单 @ {price:0.00}" : "未找到该挂单（可能已成交/已撤）");
    }

    // 2.82 叉掉一侧保护：撤OCO双腿后只重挂保留侧，避免OCO连带取消
    private async Task MnqPanelCancelProtectionSideAsync(bool isSl)
    {
        decimal keepSl, keepTp;
        lock (_mnqPanelLock)
        {
            if (isSl) { _mnqSlCancelled = true; _mnqLocalSlPrice = 0m; }
            else { _mnqTpCancelled = true; _mnqLocalTpPrice = 0m; }
            keepSl = _mnqLocalSlPrice; keepTp = _mnqLocalTpPrice;
        }
        MnqPanelLog($"X_PROTECTION_{(isSl ? "SL" : "TP")} keepSl={keepSl} keepTp={keepTp}");
        await MnqPanelCancelProtectionAsync();
        if (keepSl > 0m || keepTp > 0m)
            await MnqPanelSubmitProtectionAsync(keepSl > 0m ? keepSl : null, keepTp > 0m ? keepTp : null);
        MnqPanelSetStatus(isSl
            ? "SL已取消，回到持仓线（从持仓线往亏损侧拖可重设）"
            : "TP已取消，回到持仓线（从持仓线往盈利侧拖可重设）");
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
                _mnqSlCancelled = false; _mnqTpCancelled = false;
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
                // 2.81 计划线随实际入场挂单存续：单消失（成交/撤单）即摘计划
                var entryKeys = drawable.Where(o => o.Type != OrderTypes.Stop
                    && (o.Comment is null || !o.Comment.Contains("|TP", StringComparison.Ordinal)))
                    .Select(o => (o.Direction == OrderDirections.Buy, o.Price)).ToList();
                _mnqWorkingPlans.RemoveAll(pl => !entryKeys.Contains((pl.Buy, pl.Price)));
            }
            // 2.92: orderId(ExtId)/comment/oco入签名, raw与unique双报区分真重复/枚举双计
            string OrderKeyOf(Order o) => o.ExtId != 0 ? o.ExtId.ToString()
                : $"{o.Direction}|{o.Type}|{(o.Type == OrderTypes.Stop ? o.TriggerPrice : o.Price)}|{o.Comment}|{o.OCOGroup}";
            var signature = string.Join(";", working.Select(o =>
                $"{o.Direction}{o.Type}@{(o.Type == OrderTypes.Stop ? o.TriggerPrice : o.Price):0.00}x{(o.Unfilled > 0m ? o.Unfilled : o.QuantityToFill):0}:{o.State}:id={o.ExtId}:c={o.Comment}:oco={o.OCOGroup}"));
            if (signature != _mnqOrdersSyncSignature)
            {
                _mnqOrdersSyncSignature = signature;
                int unique = working.Select(OrderKeyOf).Distinct().Count();
                MnqPanelLog($"ORDERS_SYNC actual={working.Count} actual_raw={working.Count} actual_unique={unique} [{signature}] pos={pos}");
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
                try { if (mouse is not null) { _mnqCachedMouseX = mouse.LastPosition.X; _mnqCachedMouseY = mouse.LastPosition.Y; } } catch { }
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
            if (limitPrice is decimal lp)
            {
                _mnqWorkingLimits.Add((buy, lots, lp, false));
                _mnqWorkingPlans.Add(new MnqWorkingPlan { Buy = buy, Lots = lots, Price = lp, Sl = lp - dir * stopPoints, Tp = lp + dir * targetPoints });
            }
            _mnqLocalWorkingLimit = _mnqWorkingLimits.Count > 0;
            _mnqLocalEntryPending = limitPrice is null;
        }
        // 2.92: 计划SL/TP逐笔按本笔方向重算记录(旧日志用全局值, 第二笔反向沿用第一笔);
        // 方向断言异常打PLAN_MISMATCH, 只改记录不改实际保护逻辑。
        var orderPlanSl = refPrice > 0m ? refPrice - dir * stopPoints : 0m;
        var orderPlanTp = refPrice > 0m ? refPrice + dir * targetPoints : 0m;
        var orderKey = $"{(buy ? "B" : "S")}|{refPrice:0.00}|{lots}|{DateTime.UtcNow:yyyyMMddHHmmss}";
        bool planOk = refPrice <= 0m || (buy
            ? orderPlanSl < refPrice && orderPlanTp > refPrice
            : orderPlanSl > refPrice && orderPlanTp < refPrice);
        MnqPanelLog($"STATE entry_recorded order_key={orderKey} buy={buy} type={order.Type} refPrice={refPrice} lots={lots} planSl={orderPlanSl} planTp={orderPlanTp}");
        if (!planOk)
            MnqPanelLog($"PLAN_MISMATCH order_key={orderKey} buy={buy} refPrice={refPrice} planSl={orderPlanSl} planTp={orderPlanTp}");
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
                if (limitPrice is decimal lp2)
                {
                    _mnqWorkingLimits.Remove((buy, lots, lp2, false));
                    _mnqWorkingPlans.RemoveAll(pl => pl.Buy == buy && pl.Lots == lots && pl.Price == lp2);
                }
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

    // 2.89 实际保护单(Connector为准,含重启后未跟踪/重复单):Comment或OCO组标识
    private List<Order> MnqPanelActualProtectionOrders()
    {
        try
        {
            if (_mnqSecurity is null || Connector is null) return new();
            var account = LiveAccountScope.FromPortfolio(Portfolio);
            return Connector.Orders.Where(o => o.Security is not null
                && string.Equals(o.Security.Code, _mnqSecurity.Code, StringComparison.OrdinalIgnoreCase)
                && string.Equals(LiveAccountScope.FromPortfolio(o.Portfolio), account, StringComparison.Ordinal)
                && !IsInactiveOrderState(o.State.ToString()) && o.Type != OrderTypes.Market
                && ((o.Comment is not null && o.Comment.Contains("MNQ_PANEL", StringComparison.Ordinal)
                        && (o.Comment.Contains("|SL", StringComparison.Ordinal) || o.Comment.Contains("|TP", StringComparison.Ordinal)))
                    || (o.OCOGroup is not null && o.OCOGroup.StartsWith("OPF-MNQ-PANEL", StringComparison.Ordinal))))
                .ToList();
        } catch { return new(); }
    }

    // 2.89 撤全部保护(实际∪跟踪)并等其从实际挂单消失才返回剩余数;调用方须持门
    private async Task<int> MnqPanelCancelProtectionCoreAsync()
    {
        var targets = MnqPanelActualProtectionOrders();
        lock (_mnqPanelLock)
        {
            foreach (var o in new[]{_mnqPanelSlOrder,_mnqPanelTpOrder})
                if (o is not null && !targets.Contains(o)) targets.Add(o);
            _mnqPanelSlOrder = null; _mnqPanelTpOrder = null;
            foreach (var o in targets) _mnqPanelOrders.Remove(o);
        }
        foreach (var o in targets)
        {
            try { await CancelOrderAsync(o); }
            catch { try { await Connector!.CancelOrderAsync(o); } catch { } }
        }
        var remaining = MnqPanelActualProtectionOrders();
        for (var i = 0; i < 20 && remaining.Count > 0; i++)
        {
            await Task.Delay(150);
            remaining = MnqPanelActualProtectionOrders();
            if (i == 9) foreach (var o in remaining) // 中途再撤一次防撤单丢失
            { try { await CancelOrderAsync(o); } catch { try { await Connector!.CancelOrderAsync(o); } catch { } } }
        }
        MnqPanelLog($"PROTECTION_CANCELLED targets={targets.Count} remaining={remaining.Count}");
        return remaining.Count;
    }

    private async Task MnqPanelCancelProtectionAsync()
    {
        await _mnqProtectionGate.WaitAsync();
        try { await MnqPanelCancelProtectionCoreAsync(); }
        finally { _mnqProtectionGate.Release(); }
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
            _mnqWorkingPlans.Clear();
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
        // 2.89 串行+挂前清旧:任何路径(拖动/X/加减仓)都先撤实际保护并等消失,
        // 旧单未消失则不挂新单,杜绝重复SELL LMT/STP
        await _mnqProtectionGate.WaitAsync();
        try
        {
            if (MnqPanelPositionVolume() == 0m && _mnqPanelCachedPosition == 0m && _mnqPanelEntryFilledQty == 0m)
            { MnqPanelLog("PROTECTION_SKIP flat"); return; }
            var remaining = await MnqPanelCancelProtectionCoreAsync();
            if (remaining > 0)
            {
                MnqPanelLog($"PROTECTION_ABORT oldRemaining={remaining}");
                MnqPanelSetStatus("旧保护单未撤净，已暂停重挂防重复，请手动核查挂单");
                return;
            }
            await MnqPanelSubmitProtectionCoreAsync(slOverride, tpOverride);
        }
        finally { _mnqProtectionGate.Release(); }
    }

    private async Task MnqPanelSubmitProtectionCoreAsync(decimal? slOverride = null, decimal? tpOverride = null)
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
            // 2.82 计划线优先（拖改过的计划SL/TP），其次预设；被叉掉的一侧不重挂
            MnqWorkingPlan? plan = null;
            lock (_mnqPanelLock)
                plan = _mnqWorkingPlans.FirstOrDefault(pl => (pl.Buy ? 1 : -1) == dir && (pl.Sl > 0m || pl.Tp > 0m));
            var stop = slOverride ?? (plan is { Sl: > 0m } ? plan.Sl : entry - dir * stopPoints);
            var target = tpOverride ?? (plan is { Tp: > 0m } ? plan.Tp : entry + dir * targetPoints);
            if (slOverride is null && _mnqSlCancelled) stop = 0m;
            if (tpOverride is null && _mnqTpCancelled) target = 0m;
            if (plan is not null && slOverride is null && plan.Sl <= 0m) stop = 0m;
            if (plan is not null && tpOverride is null && plan.Tp <= 0m) target = 0m;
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
                _mnqPanelSlOrder = stop > 0m ? sl : null;
                _mnqPanelTpOrder = target > 0m ? tp : null;
                if (stop > 0m) _mnqPanelOrders.Add(sl);
                if (target > 0m) _mnqPanelOrders.Add(tp);
            }
            if (stop > 0m) await OpenOrderAsync(sl);
            if (target > 0m) await OpenOrderAsync(tp);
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
            lock (_mnqPanelLock) _mnqHitRects.Clear(); // 2.84 每帧重登记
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
                    $"MNQ{(w.IsStop ? "止损" : "限价")}{(w.Buy ? "买" : "卖")} {w.Lots}手 @ {w.Price:0.00}", showX: true, xKind: "working", xBuy: w.Buy, xLots: w.Lots, xIsStop: w.IsStop);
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
                    // 2.84 原生布局:左端一排 [X][手数][盈亏$][SL][TP],入场价标签仍在右
                    DrawMnqLine(context, linePrice, pnlColor, 2, false,
                        entryAvg > 0m ? $"MNQ{(pos > 0 ? "多" : "空")} @ {entryAvg:0.00}" : "MNQ (入场价未知)",
                        showX: false);
                    DrawMnqNativeRow(context, linePrice, pos, pnlUsd, pnlColor, !(protection && slPrice > 0m), !(protection && tpPrice > 0m));
                    drawn.Add($"position:{pos}:{linePrice:0.00}");
                }
            }
            // 2.81 每笔挂单各自计划SL/TP逐条画
            List<MnqWorkingPlan> planList;
            lock (_mnqPanelLock) { planList = _mnqWorkingPlans.ToList(); }
            foreach (var pl in planList)
            {
                var tag = $"{(pl.Buy ? "买" : "卖")}{pl.Lots}手";
                if (pl.Sl > 0m) DrawMnqLine(context, pl.Sl, System.Drawing.Color.FromArgb(255, 255, 140, 0), 2, true, $"计划SL({tag}) @ {pl.Sl:0.00}", showX: true, xKind: "planSl", xPlan: pl);
                if (pl.Tp > 0m) DrawMnqLine(context, pl.Tp, green, 2, true, $"计划TP({tag}) @ {pl.Tp:0.00}", showX: true, xKind: "planTp", xPlan: pl);
                drawn.Add($"plan:{tag}@{pl.Price:0.00}:sl{pl.Sl:0.00}:tp{pl.Tp:0.00}");
            }
            // SL/TP 线（持仓保护单组；空仓已有逐笔计划时不重复画单组）
            if (slPrice > 0m && (pos != 0m || entryPending || (workingLimit && planList.Count == 0)))
            {
                // 2.88 无选中状态:标签恒定,避免变宽影响点叉
                DrawMnqLine(context, slPrice, System.Drawing.Color.FromArgb(255, 255, 140, 0), 2, true,
                    (pos != 0m && protection ? $"SL @ {slPrice:0.00}" : $"计划SL @ {slPrice:0.00}")
                    + (entryAvg > 0m && entryDir != 0
                        ? $" (${(slPrice - entryAvg) * entryDir * 2m * Math.Max(1m, Math.Abs(pos)):+0.00;-0.00})" : "")
                    , showX: pos != 0m && protection, xKind: "sl");
                drawn.Add($"sl:{slPrice:0.00}");
            }
            if (tpPrice > 0m && (pos != 0m || entryPending || (workingLimit && planList.Count == 0)))
            {
                DrawMnqLine(context, tpPrice, green, 2, true,
                    (pos != 0m && protection ? $"TP @ {tpPrice:0.00}" : $"计划TP @ {tpPrice:0.00}")
                    + (entryAvg > 0m && entryDir != 0
                        ? $" (${(tpPrice - entryAvg) * entryDir * 2m * Math.Max(1m, Math.Abs(pos)):+0.00;-0.00})" : "")
                    , showX: pos != 0m && protection, xKind: "tp");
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

    // 2.84 原生行贴价格轴左侧:红框X(平仓) 手数 盈亏$ SL按钮 TP按钮(按住拖出)
    // 固定宽:X30 手数46 盈亏112 SL46 TP46,间隔2,右端贴plotRight-4
    private void DrawMnqNativeRow(RenderContext context, decimal price, decimal pos, decimal pnlUsd, System.Drawing.Color pnlColor, bool showSlBtn = true, bool showTpBtn = true)
    {
        var y = (int)ChartInfo!.GetYByPrice(price, false);
        if (y < ChartArea.Top || y > ChartArea.Bottom) return;
        _mnqCachedPlotLeft = ChartArea.X;
        var font = new RenderFont("Microsoft YaHei", 12, System.Drawing.FontStyle.Bold);
        var white = System.Drawing.Color.FromArgb(255, 240, 240, 240);
        var dark = System.Drawing.Color.FromArgb(235, 24, 28, 36);
        void Box(int x, int w, string text, System.Drawing.Color bg, System.Drawing.Color fg)
        {
            context.FillRectangle(bg, new System.Drawing.Rectangle(x, y - 11, w, 22));
            context.DrawString(text, font, fg, x + 6, y - 10);
        }
        var plotRight = ChartInfo.PriceChartContainer?.Region.Right ?? ChartArea.Right;
        _mnqCachedPlotRight = plotRight;
        // 2.87 SL/TP拖出(保护生效)后按钮消失,叉掉后回到持仓行重新出现;整排右端贴轴,宽度随按钮增减
        var rowW = 192 + (showSlBtn ? 48 : 0) + (showTpBtn ? 48 : 0);
        var x0 = plotRight - 4 - rowW;
        // 2.85 原生底色: X粉红, 手数深底, 盈利绿底/亏损红底白字, SL红底 TP绿底
        Box(x0, 30, "✕", System.Drawing.Color.FromArgb(245, 214, 48, 73), white);
        Box(x0 + 32, 46, $"{(pos > 0 ? "+" : "-")}{Math.Abs(pos):0}", dark, white);
        Box(x0 + 80, 112, $"${pnlUsd:+0.00;-0.00;0.00}",
            pnlUsd >= 0m ? System.Drawing.Color.FromArgb(245, 0, 160, 110) : System.Drawing.Color.FromArgb(245, 205, 45, 55), white);
        var bx = x0 + 194;
        int slBtnX = -1, tpBtnX = -1;
        if (showSlBtn) { slBtnX = bx; Box(bx, 46, "SL", System.Drawing.Color.FromArgb(245, 225, 70, 85), white); bx += 48; }
        if (showTpBtn) { tpBtnX = bx; Box(bx, 46, "TP", System.Drawing.Color.FromArgb(245, 0, 175, 120), white); bx += 48; }
        // 2.86 整排边框
        context.DrawRectangle(new RenderPen(System.Drawing.Color.FromArgb(255, 200, 205, 215), 1),
            new System.Drawing.Rectangle(x0 - 1, y - 12, rowW + 2, 24));
        lock (_mnqPanelLock)
        {
            _mnqHitRects.Add(new MnqHitRect { Kind = "pos", Price = price, X = x0, Y = y - 11, W = 30, H = 22 });
            if (slBtnX >= 0) _mnqHitRects.Add(new MnqHitRect { Kind = "btnSl", Price = price, X = slBtnX, Y = y - 11, W = 46, H = 22 });
            if (tpBtnX >= 0) _mnqHitRects.Add(new MnqHitRect { Kind = "btnTp", Price = price, X = tpBtnX, Y = y - 11, W = 46, H = 22 });
        }
    }

    private void DrawMnqLine(RenderContext context, decimal price,
        System.Drawing.Color color, int width, bool dashed, string label, bool showX = false,
        string? xKind = null, bool xBuy = false, int xLots = 0, bool xIsStop = false, MnqWorkingPlan? xPlan = null)
    {
        var y = (int)ChartInfo!.GetYByPrice(price, false);
        if (y < ChartArea.Top || y > ChartArea.Bottom) return;
        var plotRight = ChartInfo.PriceChartContainer?.Region.Right ?? ChartArea.Right;
        _mnqCachedPlotRight = plotRight;
        _mnqCachedPlotLeft = ChartArea.X;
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
        // 2.86 X在标签左侧同一行(标签左端),不贴轴右端
        int labelX = Math.Max(ChartArea.X + 40, plotRight - textW - 14);
        int labelY = Math.Clamp(y - textH - 4, ChartArea.Top + 2,
            Math.Max(ChartArea.Top + 2, ChartArea.Bottom - textH - 6));
        if (showX)
        {
            var xRect = new System.Drawing.Rectangle(labelX - 5 - 28, labelY - 2, 26, textH + 4);
            context.FillRectangle(System.Drawing.Color.FromArgb(245, 214, 48, 73), xRect);
            var xFont = new RenderFont("Microsoft YaHei", 13, System.Drawing.FontStyle.Bold);
            context.DrawString("✕", xFont, System.Drawing.Color.FromArgb(255, 255, 255, 255), xRect.X + 6, labelY - 1);
            if (xKind is not null)
                lock (_mnqPanelLock)
                    _mnqHitRects.Add(new MnqHitRect { Kind = xKind, Price = price, X = xRect.X, Y = xRect.Y, W = xRect.Width, H = xRect.Height, Buy = xBuy, Lots = xLots, IsStop = xIsStop, Plan = xPlan });
        }
        // 2.85 SL红底/TP绿底白字(原生),其余深底彩字
        var labelBg = xKind == "sl" || xKind == "planSl" ? System.Drawing.Color.FromArgb(235, 165, 40, 50)
            : xKind == "tp" || xKind == "planTp" ? System.Drawing.Color.FromArgb(235, 0, 140, 95)
            : System.Drawing.Color.FromArgb(210, 8, 10, 16);
        var labelFg = xKind is "sl" or "tp" or "planSl" or "planTp"
            ? System.Drawing.Color.FromArgb(255, 255, 255, 255) : color;
        context.FillRectangle(labelBg,
            new System.Drawing.Rectangle(labelX - 5, labelY - 2, textW + 10, textH + 4));
        context.DrawString(label, font, labelFg, labelX, labelY);
    }
}
