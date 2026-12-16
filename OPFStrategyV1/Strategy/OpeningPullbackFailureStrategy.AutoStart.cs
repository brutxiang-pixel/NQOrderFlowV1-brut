using System;
using System.IO;
using System.Threading.Tasks;

namespace OPFStrategyV1.Strategy;

// 2.54 (Qian confirmed 2026-12-15): flag-file self-start.
// The restart script writes D:\ATAS_Data\claude-autostart.flag before
// launching ATAS; each strategy instance that loads while the flag is
// fresh (<10 min) starts itself via ChartStrategy.StartAsync().
// No flag -> no self-start, so manual ATAS launches stay manual.
// The flag is NOT deleted here: four chart instances share it and the
// 10-minute expiry bounds the window.
public sealed partial class OpeningPullbackFailureStrategy
{
    private bool _autoStartChecked;

    private void TryAutoStartFromFlag()
    {
        if (_autoStartChecked)
            return;
        _autoStartChecked = true;
        try
        {
            if (IsActivated)
                return;
            const string flagPath = @"D:\ATAS_Data\claude-autostart.flag";
            var info = new FileInfo(flagPath);
            if (!info.Exists)
                return;
            var age = DateTime.UtcNow - info.LastWriteTimeUtc;
            if (age < TimeSpan.Zero || age > TimeSpan.FromMinutes(10))
                return;
            AutoStartLog($"flag fresh age={age.TotalSeconds:F0}s, StartAsync");
            _ = Task.Run(async () =>
            {
                try
                {
                    await StartAsync().ConfigureAwait(false);
                    AutoStartLog($"StartAsync done IsActivated={IsActivated}");
                }
                catch (Exception ex)
                {
                    AutoStartLog($"StartAsync failed {ex.GetType().Name}: {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            try { AutoStartLog($"check failed {ex.GetType().Name}: {ex.Message}"); }
            catch { /* logging must never break calculation */ }
        }
    }

    private void AutoStartLog(string message)
    {
        var symbol = Security?.Code ?? "?";
        File.AppendAllText(
            @"D:\ATAS_Data\claude-autostart.log",
            $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {symbol} {message}{Environment.NewLine}");
    }
}
