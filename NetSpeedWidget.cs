using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace NetSpeedWidget
{
    internal static class NativeMethods
    {
        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_TOOLWINDOW = 0x00000080;

        public const int WM_NCHITTEST = 0x0084;
        public const int WM_ENTERSIZEMOVE = 0x0231;
        public const int WM_EXITSIZEMOVE = 0x0232;

        public const int HTTRANSPARENT = -1;
        public const int HTCLIENT = 1;
        public const int HTLEFT = 10;
        public const int HTRIGHT = 11;
        public const int HTTOP = 12;
        public const int HTTOPLEFT = 13;
        public const int HTTOPRIGHT = 14;
        public const int HTBOTTOM = 15;
        public const int HTBOTTOMLEFT = 16;
        public const int HTBOTTOMRIGHT = 17;

        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;

        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetProcessIoCounters(IntPtr hProcess, out IO_COUNTERS lpIoCounters);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool DestroyIcon(IntPtr hIcon);
    }

    internal enum SpeedSourceMode
    {
        ClashMihomoIpc,
        XrayStatsApi,
        TunAdapter,
        ProcessFallback,
        DirectOnly
    }

    internal sealed class SpeedSnapshot
    {
        public double DirectDownBps;
        public double ProxyDownBps;
        public double TotalUpBps;
        public double ProxyUpBps;
        public double DirectUpBps;
        public long SessionDirectDownBytes;
        public long SessionProxyDownBytes;
        public SpeedSourceMode Mode;
        public int ApiPort;
        public string ActiveNicName = "";
        public string ActiveProxyNode = "";
        public bool ProxyProcessRunning;
    }

    internal sealed class ProxySpeedTestResult
    {
        public bool Success;
        public bool Cancelled;
        public string ErrorMessage = "";
        public string ProxyEndpoint = "";
        public string NodeName = "";
        public int LatencyMs = -1;
        public double AvgBps;
        public double PeakBps;
        public double YouTubeKbps;
        public double YouTubePeakKbps;
        public long TotalBytes;
        public double ElapsedSeconds;
        public DateTime Timestamp = DateTime.Now;
    }

    internal static class ProxySpeedTester
    {
        private static readonly string[] LatencyUrls = new[]
        {
            "https://www.gstatic.com/generate_204",
            "https://cp.cloudflare.com/generate_204"
        };

        private static readonly string[] DownloadUrls = new[]
        {
            "https://speed.cloudflare.com/__down?bytes=25000000",
            "https://proof.ovh.net/files/10Mb.dat",
            "https://cachefly.cachefly.net/10mb.test"
        };

        private static readonly string[] YouTubeCdnUrls = new[]
        {
            "https://dl.google.com/chrome/install/GoogleChromeStandaloneEnterprise64.msi",
            "https://redirector.gvt1.com/edgedl/chrome/install/GoogleChromeStandaloneEnterprise64.msi"
        };

        public static string GetYouTubeGrade(double kbps, out Color badgeColor)
        {
            if (kbps >= 50000) { badgeColor = Color.FromRgb(48, 209, 88); return "8K / 4K60 丝滑"; }
            if (kbps >= 25000) { badgeColor = Color.FromRgb(48, 209, 88); return "4K 60fps 流畅"; }
            if (kbps >= 12000) { badgeColor = Color.FromRgb(10, 132, 255); return "2K / 4K 流畅"; }
            if (kbps >= 5000)  { badgeColor = Color.FromRgb(10, 132, 255); return "1080p 60fps"; }
            if (kbps >= 2500)  { badgeColor = Color.FromRgb(245, 158, 11); return "1080p / 720p"; }
            if (kbps > 0)      { badgeColor = Color.FromRgb(239, 68, 68); return "720p 以下"; }
            badgeColor = Color.FromRgb(156, 163, 175);
            return "未测出";
        }

        private static void EnsureTls()
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)12288 | SecurityProtocolType.Tls; }
            catch
            {
                try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072; } catch { }
            }
        }

        public static IWebProxy ResolveProxy(out string endpointLabel)
        {
            endpointLabel = "当前系统路由 / TUN";
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", false))
                {
                    if (key != null)
                    {
                        object enObj = key.GetValue("ProxyEnable");
                        int enabled = enObj != null ? Convert.ToInt32(enObj) : 0;
                        string srv = key.GetValue("ProxyServer") as string;
                        if (enabled == 1 && !string.IsNullOrWhiteSpace(srv))
                        {
                            string hostPort = srv.Trim();
                            if (hostPort.Contains("="))
                            {
                                foreach (string part in hostPort.Split(';'))
                                {
                                    string p = part.Trim();
                                    if (p.StartsWith("https=", StringComparison.OrdinalIgnoreCase)) { hostPort = p.Substring(6).Trim(); break; }
                                    if (p.StartsWith("http=", StringComparison.OrdinalIgnoreCase)) { hostPort = p.Substring(5).Trim(); }
                                }
                            }
                            if (!hostPort.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                                !hostPort.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                                hostPort = "http://" + hostPort;
                            endpointLabel = hostPort.Replace("http://", "");
                            return new WebProxy(hostPort, false);
                        }
                    }
                }
            }
            catch { }
            return WebRequest.GetSystemWebProxy();
        }

        public static ProxySpeedTestResult Run(
            string nodeName,
            Func<bool> isCancelled,
            Action<string, double, double, int, double> onProgress)
        {
            EnsureTls();
            var res = new ProxySpeedTestResult { NodeName = nodeName ?? "" };
            string ep;
            IWebProxy proxy = ResolveProxy(out ep);
            res.ProxyEndpoint = ep;

            // Phase 1: Latency (warm-up + 2 probes, take best)
            if (onProgress != null) onProgress("正在测试代理延迟...", 0.06, 0, -1, 0);
            int bestPing = -1;
            foreach (string url in LatencyUrls)
            {
                if (isCancelled != null && isCancelled()) { res.Cancelled = true; return res; }
                try
                {
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        if (isCancelled != null && isCancelled()) { res.Cancelled = true; return res; }
                        var sw = Stopwatch.StartNew();
                        var req = (HttpWebRequest)WebRequest.Create(url);
                        req.Method = "GET";
                        req.Proxy = proxy;
                        req.Timeout = 5000;
                        req.ReadWriteTimeout = 5000;
                        req.KeepAlive = true;
                        req.UserAgent = "NetSpeedWidget/1.1";
                        using (var resp = (HttpWebResponse)req.GetResponse())
                        {
                            sw.Stop();
                            int ms = (int)Math.Max(1, sw.ElapsedMilliseconds);
                            if (attempt == 1 || bestPing < 0) bestPing = bestPing < 0 ? ms : Math.Min(bestPing, ms);
                        }
                    }
                    if (bestPing > 0) break;
                }
                catch { }
            }
            res.LatencyMs = bestPing;
            if (onProgress != null) onProgress("正在测代理下载带宽...", 0.15, 0, bestPing, 0);

            // Phase 2: General Proxy Download speed test (max 6.0s or 40 MB, skip 0.5s TCP slow-start)
            const double maxDurationSec = 6.0;
            const double genWarmupSec = 0.5;
            byte[] buf = new byte[65536];
            Exception lastErr = null;
            bool gotGeneral = false;

            foreach (string url in DownloadUrls)
            {
                if (isCancelled != null && isCancelled()) { res.Cancelled = true; return res; }
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.Method = "GET";
                    req.Proxy = proxy;
                    req.Timeout = 7000;
                    req.ReadWriteTimeout = 7000;
                    req.UserAgent = "NetSpeedWidget/1.1";

                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var stream = resp.GetResponseStream())
                    {
                        if (stream == null) continue;
                        var totalSw = Stopwatch.StartNew();
                        var winSw = Stopwatch.StartNew();
                        long totalBytes = 0;
                        long steadyBytes = 0;
                        double steadyStartSec = -1;
                        long winBytes = 0;
                        double peakBps = 0;

                        while (true)
                        {
                            if (isCancelled != null && isCancelled()) { res.Cancelled = true; return res; }
                            int read = stream.Read(buf, 0, buf.Length);
                            if (read <= 0) break;
                            totalBytes += read;
                            winBytes += read;

                            double elapsed = totalSw.Elapsed.TotalSeconds;
                            if (elapsed >= genWarmupSec)
                            {
                                if (steadyStartSec < 0) steadyStartSec = elapsed;
                                steadyBytes += read;
                            }

                            double winSec = winSw.Elapsed.TotalSeconds;
                            if (winSec >= 0.30)
                            {
                                double instBps = winBytes / winSec;
                                if (instBps > peakBps) peakBps = instBps;
                                winBytes = 0;
                                winSw.Restart();

                                double prog = 0.12 + 0.38 * Math.Min(1.0, elapsed / maxDurationSec);
                                if (onProgress != null) onProgress(string.Format("正在测通用代理带宽... ({0:0.0}s / 6s)", elapsed), prog, instBps, bestPing, 0);
                            }

                            if (elapsed >= maxDurationSec || totalBytes >= 40L * 1024 * 1024) break;
                        }

                        totalSw.Stop();
                        double finalSec = Math.Max(0.1, totalSw.Elapsed.TotalSeconds);
                        double avgBps = (steadyStartSec >= 0 && (finalSec - steadyStartSec) > 0.5 && steadyBytes > 0)
                            ? (steadyBytes / (finalSec - steadyStartSec))
                            : (totalBytes / finalSec);
                        if (avgBps > peakBps) peakBps = avgBps;

                        if (totalBytes > 0)
                        {
                            gotGeneral = true;
                            res.TotalBytes += totalBytes;
                            res.ElapsedSeconds += finalSec;
                            res.AvgBps = avgBps;
                            res.PeakBps = peakBps;
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    lastErr = ex;
                }
            }

            // Phase 3: YouTube / Google Global Cache (GGC) Connection Speed (Kbps, 8.0s, skip 0.6s TCP slow-start)
            if (onProgress != null) onProgress("正在测 YouTube 线路观影速度... (0.0s / 8s)", 0.52, res.AvgBps, bestPing, 0);
            const double ytMaxSec = 8.0;
            const double ytWarmupSec = 0.6;
            foreach (string url in YouTubeCdnUrls)
            {
                if (isCancelled != null && isCancelled()) { res.Cancelled = true; return res; }
                try
                {
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.Method = "GET";
                    req.Proxy = proxy;
                    req.Timeout = 7000;
                    req.ReadWriteTimeout = 7000;
                    req.AddRange(0, 48000000);
                    req.UserAgent = "NetSpeedWidget/1.1";

                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var stream = resp.GetResponseStream())
                    {
                        if (stream == null) continue;
                        var ytSw = Stopwatch.StartNew();
                        var winSw = Stopwatch.StartNew();
                        long ytBytes = 0;
                        long steadyYtBytes = 0;
                        double steadyYtStart = -1;
                        long winBytes = 0;
                        double ytPeakKbps = 0;

                        while (true)
                        {
                            if (isCancelled != null && isCancelled()) { res.Cancelled = true; return res; }
                            int read = stream.Read(buf, 0, buf.Length);
                            if (read <= 0) break;
                            ytBytes += read;
                            winBytes += read;

                            double elapsed = ytSw.Elapsed.TotalSeconds;
                            if (elapsed >= ytWarmupSec)
                            {
                                if (steadyYtStart < 0) steadyYtStart = elapsed;
                                steadyYtBytes += read;
                            }

                            double winSec = winSw.Elapsed.TotalSeconds;
                            if (winSec >= 0.30)
                            {
                                double instKbps = (winBytes * 8.0 / winSec) / 1000.0;
                                if (instKbps > ytPeakKbps) ytPeakKbps = instKbps;
                                winBytes = 0;
                                winSw.Restart();
                                double prog = 0.52 + 0.48 * Math.Min(1.0, elapsed / ytMaxSec);
                                if (onProgress != null) onProgress(string.Format("正在测 YouTube 线路观影速度... ({0:0.0}s / 8s)", elapsed), prog, res.AvgBps, bestPing, instKbps);
                            }
                            if (elapsed >= ytMaxSec) break;
                        }
                        ytSw.Stop();
                        if (ytBytes > 0)
                        {
                            double sec = Math.Max(0.1, ytSw.Elapsed.TotalSeconds);
                            double steadyKbps = (steadyYtStart >= 0 && (sec - steadyYtStart) > 0.5 && steadyYtBytes > 0)
                                ? ((steadyYtBytes * 8.0 / (sec - steadyYtStart)) / 1000.0)
                                : ((ytBytes * 8.0 / sec) / 1000.0);
                            if (steadyKbps > ytPeakKbps) ytPeakKbps = steadyKbps;
                            res.YouTubeKbps = steadyKbps;
                            res.YouTubePeakKbps = ytPeakKbps;
                            res.TotalBytes += ytBytes;
                            res.ElapsedSeconds += sec;
                            break;
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (lastErr == null) lastErr = ex;
                }
            }

            res.Timestamp = DateTime.Now;
            if (gotGeneral || res.YouTubeKbps > 0)
            {
                res.Success = true;
                if (!gotGeneral && res.YouTubeKbps > 0)
                {
                    res.AvgBps = res.YouTubeKbps * 1000.0 / 8.0;
                    res.PeakBps = res.AvgBps;
                }
                return res;
            }

            res.Success = false;
            res.ErrorMessage = lastErr != null ? lastErr.Message : "无法连接到测速服务器，请检查代理节点是否可用。";
            return res;
        }
    }

    internal sealed class SpeedTestDialog : Window
    {
        private readonly int _themeMode;
        private readonly Func<string> _nodeProvider;
        private readonly Action<ProxySpeedTestResult> _onFinished;
        private volatile bool _cancelled;
        private volatile bool _running;

        private readonly TextBlock _tbNode;
        private readonly TextBlock _tbStatus;
        private readonly TextBlock _tbPing;
        private readonly TextBlock _tbAvg;
        private readonly TextBlock _tbPeak;
        private readonly TextBlock _tbYtSpeed;
        private readonly TextBlock _tbYtBadge;
        private readonly Border _ytBadgeBorder;
        private readonly Grid _ytBarTrack;
        private readonly Border _ytBarFill;
        private readonly TextBlock _tbDetail;
        private readonly Border _progFill;
        private readonly Grid _progTrack;
        private readonly Button _btnAction;

        public SpeedTestDialog(int themeMode, Func<string> nodeProvider, Action<ProxySpeedTestResult> onFinished)
        {
            _themeMode = themeMode;
            _nodeProvider = nodeProvider;
            _onFinished = onFinished;

            Title = "代理网速测试";
            Width = 360;
            Height = 326;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            ShowInTaskbar = false;

            bool dark = themeMode != 0;
            Color accent = themeMode == 2 ? Color.FromRgb(212, 22, 43) : Color.FromRgb(10, 132, 255);
            var bgBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            if (themeMode == 0)
            {
                bgBrush.GradientStops.Add(new GradientStop(Color.FromArgb(248, 255, 254, 253), 0));
                bgBrush.GradientStops.Add(new GradientStop(Color.FromArgb(245, 240, 243, 248), 1));
            }
            else if (themeMode == 1)
            {
                bgBrush.GradientStops.Add(new GradientStop(Color.FromArgb(246, 34, 38, 48), 0));
                bgBrush.GradientStops.Add(new GradientStop(Color.FromArgb(246, 18, 20, 27), 1));
            }
            else
            {
                bgBrush.GradientStops.Add(new GradientStop(Color.FromArgb(248, 24, 16, 20), 0));
                bgBrush.GradientStops.Add(new GradientStop(Color.FromArgb(248, 10, 10, 14), 1));
            }

            var fgMain = new SolidColorBrush(dark ? Color.FromRgb(245, 246, 250) : Color.FromRgb(22, 24, 29));
            var fgSub = new SolidColorBrush(dark ? Color.FromRgb(152, 160, 174) : Color.FromRgb(108, 114, 124));
            var cardBg = new SolidColorBrush(dark ? Color.FromArgb(32, 255, 255, 255) : Color.FromArgb(14, 15, 23, 42));
            var rimBrush = new SolidColorBrush(themeMode == 2 ? Color.FromArgb(160, 212, 22, 43) : (dark ? Color.FromArgb(80, 255, 255, 255) : Color.FromArgb(220, 255, 255, 255)));

            var root = new Border
            {
                Margin = new Thickness(12),
                CornerRadius = new CornerRadius(18),
                Background = bgBrush,
                BorderBrush = rimBrush,
                BorderThickness = new Thickness(1.2),
                Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 18, ShadowDepth = 4, Opacity = dark ? 0.45 : 0.24 }
            };

            var stack = new StackPanel { Margin = new Thickness(18, 15, 18, 14) };

            // Header
            var hdr = new Grid();
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var title = new TextBlock { Text = "代理网速测试", FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 15, FontWeight = FontWeights.Bold, Foreground = fgMain };
            var btnX = new Button
            {
                Content = "✕", Width = 24, Height = 24, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Foreground = fgSub, Cursor = Cursors.Hand, FontSize = 12
            };
            btnX.Click += (s, e) => { _cancelled = true; Close(); };
            Grid.SetColumn(btnX, 1);
            hdr.Children.Add(title);
            hdr.Children.Add(btnX);
            stack.Children.Add(hdr);

            _tbNode = new TextBlock
            {
                Text = "节点：检测中...", FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 11.5,
                Foreground = fgSub, Margin = new Thickness(0, 3, 0, 8), TextTrimming = TextTrimming.CharacterEllipsis
            };
            stack.Children.Add(_tbNode);

            // Progress bar
            _progTrack = new Grid { Height = 5, Margin = new Thickness(0, 0, 0, 10) };
            _progTrack.Children.Add(new Border { CornerRadius = new CornerRadius(2.5), Background = cardBg });
            _progFill = new Border { CornerRadius = new CornerRadius(2.5), Background = new SolidColorBrush(accent), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
            _progTrack.Children.Add(_progFill);
            stack.Children.Add(_progTrack);

            // 3-column metrics card
            var metrics = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            for (int i = 0; i < 3; i++) metrics.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _tbPing = CreateMetricBox(metrics, 0, "延迟", "-- ms", cardBg, fgMain, fgSub);
            _tbAvg = CreateMetricBox(metrics, 1, "平均下载", "--", cardBg, fgMain, fgSub);
            _tbPeak = CreateMetricBox(metrics, 2, "峰值下载", "--", cardBg, fgMain, fgSub);
            stack.Children.Add(metrics);

            // YouTube Connection Speed panel (inspired by YouTube Stats for Nerds)
            var ytCard = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = cardBg,
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 8)
            };
            var ytStack = new StackPanel();
            var ytTop = new Grid();
            ytTop.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ytTop.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var ytTitle = new TextBlock
            {
                Text = "▶ YouTube Connection Speed",
                FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"),
                FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = fgSub,
                VerticalAlignment = VerticalAlignment.Center
            };
            _tbYtBadge = new TextBlock
            {
                Text = "等待测速", FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White
            };
            _ytBadgeBorder = new Border
            {
                CornerRadius = new CornerRadius(5),
                Background = new SolidColorBrush(Color.FromRgb(120, 128, 140)),
                Padding = new Thickness(6, 1.5, 6, 1.5),
                Child = _tbYtBadge
            };
            Grid.SetColumn(_ytBadgeBorder, 1);
            ytTop.Children.Add(ytTitle);
            ytTop.Children.Add(_ytBadgeBorder);
            ytStack.Children.Add(ytTop);

            var ytRow = new Grid { Margin = new Thickness(0, 6, 0, 0) };
            ytRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ytRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _ytBarTrack = new Grid { Height = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            _ytBarTrack.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(dark ? Color.FromArgb(45, 255, 255, 255) : Color.FromArgb(26, 0, 0, 0))
            });
            var ytGrad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            ytGrad.GradientStops.Add(new GradientStop(Color.FromRgb(255, 214, 102), 0.0));
            ytGrad.GradientStops.Add(new GradientStop(Color.FromRgb(220, 245, 130), 1.0));
            _ytBarFill = new Border
            {
                CornerRadius = new CornerRadius(3),
                Background = ytGrad,
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = 0
            };
            _ytBarTrack.Children.Add(_ytBarFill);
            Grid.SetColumn(_ytBarTrack, 0);

            _tbYtSpeed = new TextBlock
            {
                Text = "-- Kbps",
                FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"),
                FontSize = 13, FontWeight = FontWeights.Bold, Foreground = fgMain,
                VerticalAlignment = VerticalAlignment.Center
            };
            System.Windows.Documents.Typography.SetNumeralAlignment(_tbYtSpeed, FontNumeralAlignment.Tabular);
            Grid.SetColumn(_tbYtSpeed, 1);

            ytRow.Children.Add(_ytBarTrack);
            ytRow.Children.Add(_tbYtSpeed);
            ytStack.Children.Add(ytRow);
            ytCard.Child = ytStack;
            stack.Children.Add(ytCard);

            _tbStatus = new TextBlock
            {
                Text = "准备开始测速...", FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 11.5,
                Foreground = fgMain, TextTrimming = TextTrimming.CharacterEllipsis
            };
            stack.Children.Add(_tbStatus);

            _tbDetail = new TextBlock
            {
                Text = "", FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 10.5,
                Foreground = fgSub, Margin = new Thickness(0, 2, 0, 10), TextTrimming = TextTrimming.CharacterEllipsis
            };
            stack.Children.Add(_tbDetail);

            // Action button
            _btnAction = new Button
            {
                Content = "取消测速", Height = 30, FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 12,
                Foreground = Brushes.White, Background = new SolidColorBrush(accent), BorderThickness = new Thickness(0), Cursor = Cursors.Hand
            };
            _btnAction.Click += (s, e) =>
            {
                if (_running) { _cancelled = true; _btnAction.IsEnabled = false; _tbStatus.Text = "正在取消..."; }
                else StartTest();
            };
            stack.Children.Add(_btnAction);

            root.Child = stack;
            Content = root;

            MouseLeftButtonDown += (s, e) => { try { DragMove(); } catch { } };
            KeyDown += (s, e) => { if (e.Key == Key.Escape) { _cancelled = true; Close(); } };
            Loaded += (s, e) => StartTest();
        }

        private static TextBlock CreateMetricBox(Grid parent, int col, string label, string initVal, Brush bg, Brush fgMain, Brush fgSub)
        {
            var box = new Border
            {
                CornerRadius = new CornerRadius(10), Background = bg,
                Padding = new Thickness(6, 8, 6, 8),
                Margin = new Thickness(col == 0 ? 0 : 4, 0, col == 2 ? 0 : 4, 0)
            };
            var sp = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            var tbL = new TextBlock { Text = label, FontFamily = new FontFamily("Microsoft YaHei UI"), FontSize = 10.5, Foreground = fgSub, HorizontalAlignment = HorizontalAlignment.Center };
            var tbV = new TextBlock { Text = initVal, FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"), FontSize = 13.5, FontWeight = FontWeights.Bold, Foreground = fgMain, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 3, 0, 0) };
            System.Windows.Documents.Typography.SetNumeralAlignment(tbV, FontNumeralAlignment.Tabular);
            sp.Children.Add(tbL);
            sp.Children.Add(tbV);
            box.Child = sp;
            Grid.SetColumn(box, col);
            parent.Children.Add(box);
            return tbV;
        }

        private static string FmtSpd(double bps)
        {
            if (bps <= 0) return "--";
            if (bps < 1024 * 1024) return string.Format("{0:0} KB/s", bps / 1024.0);
            return string.Format("{0:0.0} MB/s", bps / (1024.0 * 1024.0));
        }

        private void UpdateYouTubeBar(double kbps, bool final)
        {
            if (kbps <= 0)
            {
                _tbYtSpeed.Text = final ? "N/A" : "-- Kbps";
                _ytBarFill.Width = 0;
                if (final)
                {
                    _tbYtBadge.Text = "未测出";
                    _ytBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(120, 128, 140));
                }
                return;
            }
            _tbYtSpeed.Text = string.Format("{0:0} Kbps", kbps);
            double trackW = _ytBarTrack.ActualWidth > 0 ? _ytBarTrack.ActualWidth : 190;
            // Log scale from 500 Kbps to 100,000 Kbps so both 1500 Kbps and 80000 Kbps read clearly
            double norm = Math.Max(0.06, Math.Min(1.0, (Math.Log10(Math.Max(100, kbps)) - 2.4) / 2.6));
            _ytBarFill.Width = Math.Round(trackW * norm);
            Color bc;
            _tbYtBadge.Text = ProxySpeedTester.GetYouTubeGrade(kbps, out bc);
            _ytBadgeBorder.Background = new SolidColorBrush(bc);
        }

        private void StartTest()
        {
            if (_running) return;
            _running = true;
            _cancelled = false;
            string node = _nodeProvider != null ? _nodeProvider() : "";
            _tbNode.Text = "节点：" + (string.IsNullOrEmpty(node) ? "自动识别当前代理" : node);
            _tbPing.Text = "-- ms";
            _tbAvg.Text = "--";
            _tbPeak.Text = "--";
            _tbYtSpeed.Text = "-- Kbps";
            _tbYtBadge.Text = "等待测速";
            _ytBadgeBorder.Background = new SolidColorBrush(Color.FromRgb(120, 128, 140));
            _ytBarFill.Width = 0;
            _tbStatus.Text = "正在连接测速节点...";
            _tbDetail.Text = "自动测量通用带宽 + YouTube 线路速率";
            _progFill.Width = 0;
            _btnAction.Content = "取消测速";
            _btnAction.IsEnabled = true;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                var result = ProxySpeedTester.Run(
                    node,
                    () => _cancelled,
                    (status, prog, instBps, ping, ytKbps) =>
                    {
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            _tbStatus.Text = status;
                            double tw = _progTrack.ActualWidth > 0 ? _progTrack.ActualWidth : 300;
                            _progFill.Width = Math.Max(0, Math.Min(tw, tw * prog));
                            if (ping > 0) _tbPing.Text = ping + " ms";
                            if (instBps > 0) _tbAvg.Text = FmtSpd(instBps);
                            if (ytKbps > 0) UpdateYouTubeBar(ytKbps, false);
                        }));
                    });

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _running = false;
                    _btnAction.IsEnabled = true;
                    _btnAction.Content = "重新测速";
                    double tw = _progTrack.ActualWidth > 0 ? _progTrack.ActualWidth : 300;
                    _progFill.Width = result.Success ? tw : 0;

                    if (result.Cancelled)
                    {
                        _tbStatus.Text = "已取消测速";
                    }
                    else if (result.Success)
                    {
                        double avgMbps = result.AvgBps * 8.0 / 1000000.0;
                        double peakMbps = result.PeakBps * 8.0 / 1000000.0;
                        _tbPing.Text = result.LatencyMs > 0 ? (result.LatencyMs + " ms") : "N/A";
                        _tbAvg.Text = FmtSpd(result.AvgBps);
                        _tbPeak.Text = FmtSpd(result.PeakBps);
                        UpdateYouTubeBar(result.YouTubeKbps, true);
                        _tbStatus.Text = result.YouTubePeakKbps > 0
                            ? string.Format("测速完成 · YT 稳态 {0:0} / 峰值 {1:0} Kbps", result.YouTubeKbps, result.YouTubePeakKbps)
                            : string.Format("测速完成 · 平均 {0:0.0} Mbps / 峰值 {1:0.0} Mbps", avgMbps, peakMbps);
                        _tbDetail.Text = string.Format("代理 {0} · 耗时 {1:0.1}s · 耗流 {2:0.1} MB（已剔除慢启动）",
                            result.ProxyEndpoint, result.ElapsedSeconds, result.TotalBytes / (1024.0 * 1024.0));
                        if (_onFinished != null) _onFinished(result);
                    }
                    else
                    {
                        _tbStatus.Text = "测速失败";
                        _tbDetail.Text = result.ErrorMessage;
                    }
                }));
            });
        }
    }

    internal sealed class ClashMihomoClient
    {
        private struct ConnState
        {
            public long Down;
            public long Up;
        }

        private string _pipeName;
        private DateTime _lastPipeScan = DateTime.MinValue;
        private bool _primed;
        private readonly Dictionary<string, ConnState> _prevConns = new Dictionary<string, ConnState>();
        private string _lastActiveNode = "";

        private static readonly Regex RxId = new Regex("\"id\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.Compiled);
        private static readonly Regex RxUp = new Regex("\"upload\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
        private static readonly Regex RxDown = new Regex("\"download\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
        private static readonly Regex RxChains = new Regex("\"chains\"\\s*:\\s*\\[([^\\]]*)\\]", RegexOptions.Compiled);
        private static readonly Regex RxStr = new Regex("\"((?:\\\\.|[^\"\\\\])*)\"", RegexOptions.Compiled);

        public void ResetPipeCache()
        {
            _pipeName = null;
            _lastPipeScan = DateTime.MinValue;
        }

        private string ResolvePipeName()
        {
            if (!string.IsNullOrEmpty(_pipeName)) return _pipeName;
            if ((DateTime.UtcNow - _lastPipeScan).TotalSeconds < 4) return null;
            _lastPipeScan = DateTime.UtcNow;
            try
            {
                string[] pipes = Directory.GetFiles(@"\\.\pipe\");
                string fallback = null;
                foreach (string full in pipes)
                {
                    string name = full.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase)
                        ? full.Substring(9) : full;
                    if (name.IndexOf("verge-mihomo", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _pipeName = name;
                        return _pipeName;
                    }
                    if (fallback == null && name.IndexOf("mihomo", StringComparison.OrdinalIgnoreCase) >= 0)
                        fallback = name;
                }
                _pipeName = fallback;
            }
            catch { }
            return _pipeName;
        }

        private static string DecodeChunked(string body)
        {
            var sb = new StringBuilder(body.Length);
            int idx = 0;
            while (idx < body.Length)
            {
                int crlf = body.IndexOf("\r\n", idx, StringComparison.Ordinal);
                if (crlf < 0) break;
                string hex = body.Substring(idx, crlf - idx).Trim();
                int semi = hex.IndexOf(';');
                if (semi >= 0) hex = hex.Substring(0, semi);
                int len;
                if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out len) || len <= 0)
                    break;
                idx = crlf + 2;
                if (idx + len > body.Length)
                {
                    sb.Append(body.Substring(idx));
                    break;
                }
                sb.Append(body.Substring(idx, len));
                idx += len + 2;
            }
            return sb.Length > 0 ? sb.ToString() : body;
        }

        private static string UnescapeJsonString(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('\\') < 0) return s;
            try { return Regex.Unescape(s); } catch { return s; }
        }

        public bool TrySampleDelta(out long proxyDownDelta, out long proxyUpDelta, out string activeNode)
        {
            proxyDownDelta = 0;
            proxyUpDelta = 0;
            activeNode = _lastActiveNode;

            string pipeName = ResolvePipeName();
            if (string.IsNullOrEmpty(pipeName)) return false;

            string rawResp;
            try
            {
                using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
                {
                    pipe.Connect(350);
                    byte[] req = Encoding.ASCII.GetBytes("GET /connections HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
                    pipe.Write(req, 0, req.Length);
                    pipe.Flush();
                    using (var reader = new StreamReader(pipe, Encoding.UTF8))
                    {
                        rawResp = reader.ReadToEnd();
                    }
                }
            }
            catch
            {
                _pipeName = null;
                return false;
            }

            if (string.IsNullOrEmpty(rawResp) || rawResp.IndexOf("200 OK", StringComparison.OrdinalIgnoreCase) < 0)
            {
                _pipeName = null;
                return false;
            }

            int sep = rawResp.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (sep < 0) return false;
            string headers = rawResp.Substring(0, sep);
            string body = rawResp.Substring(sep + 4);
            if (headers.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
                body = DecodeChunked(body);

            int arrStart = body.IndexOf("\"connections\"", StringComparison.Ordinal);
            if (arrStart < 0) return true;
            int lb = body.IndexOf('[', arrStart);
            if (lb < 0) return true;

            var currentIds = new HashSet<string>();
            long bestNodeDelta = -1;
            string bestNode = "";
            string anyProxyNode = "";

            int depth = 0;
            int objStart = -1;
            bool inStr = false;
            bool esc = false;
            for (int i = lb + 1; i < body.Length; i++)
            {
                char ch = body[i];
                if (inStr)
                {
                    if (esc) esc = false;
                    else if (ch == '\\') esc = true;
                    else if (ch == '"') inStr = false;
                    continue;
                }
                if (ch == '"') { inStr = true; continue; }
                if (ch == '{')
                {
                    if (depth == 0) objStart = i;
                    depth++;
                }
                else if (ch == '}')
                {
                    depth--;
                    if (depth == 0 && objStart >= 0)
                    {
                        string obj = body.Substring(objStart, i - objStart + 1);
                        objStart = -1;

                        var mId = RxId.Match(obj);
                        if (!mId.Success) continue;
                        string id = mId.Groups[1].Value;
                        currentIds.Add(id);

                        var mDown = RxDown.Match(obj);
                        var mUp = RxUp.Match(obj);
                        long dl = mDown.Success ? long.Parse(mDown.Groups[1].Value) : 0;
                        long ul = mUp.Success ? long.Parse(mUp.Groups[1].Value) : 0;

                        bool isProxy = false;
                        string nodeName = "";
                        var mChains = RxChains.Match(obj);
                        if (mChains.Success)
                        {
                            var ms = RxStr.Matches(mChains.Groups[1].Value);
                            foreach (Match sm in ms)
                            {
                                string c = UnescapeJsonString(sm.Groups[1].Value);
                                if (string.Equals(c, "DIRECT", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(c, "REJECT", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(c, "REJECT-DROP", StringComparison.OrdinalIgnoreCase))
                                    continue;
                                isProxy = true;
                                if (string.IsNullOrEmpty(nodeName)) nodeName = c;
                            }
                        }

                        if (isProxy && !string.IsNullOrEmpty(nodeName) && string.IsNullOrEmpty(anyProxyNode))
                            anyProxyNode = nodeName;

                        ConnState prev;
                        if (_prevConns.TryGetValue(id, out prev))
                        {
                            long dDl = Math.Max(0, dl - prev.Down);
                            long dUl = Math.Max(0, ul - prev.Up);
                            if (isProxy)
                            {
                                proxyDownDelta += dDl;
                                proxyUpDelta += dUl;
                                if (!string.IsNullOrEmpty(nodeName) && (dDl + dUl) > bestNodeDelta)
                                {
                                    bestNodeDelta = dDl + dUl;
                                    bestNode = nodeName;
                                }
                            }
                        }
                        else if (_primed && isProxy)
                        {
                            proxyDownDelta += dl;
                            proxyUpDelta += ul;
                            if (!string.IsNullOrEmpty(nodeName) && (dl + ul) > bestNodeDelta)
                            {
                                bestNodeDelta = dl + ul;
                                bestNode = nodeName;
                            }
                        }
                        _prevConns[id] = new ConnState { Down = dl, Up = ul };
                    }
                }
                else if (ch == ']' && depth == 0)
                {
                    break;
                }
            }

            if (_prevConns.Count > currentIds.Count)
            {
                var toDel = new List<string>();
                foreach (var k in _prevConns.Keys)
                    if (!currentIds.Contains(k)) toDel.Add(k);
                foreach (var k in toDel) _prevConns.Remove(k);
            }

            _primed = true;
            if (!string.IsNullOrEmpty(bestNode)) _lastActiveNode = bestNode;
            else if (!string.IsNullOrEmpty(anyProxyNode)) _lastActiveNode = anyProxyNode;
            activeNode = _lastActiveNode;
            return true;
        }
    }

    internal sealed class XrayStatsClient
    {
        private static void WriteFrame(Stream s, byte type, byte flags, int streamId, byte[] payload)
        {
            int len = payload == null ? 0 : payload.Length;
            byte[] hdr = new byte[9];
            hdr[0] = (byte)((len >> 16) & 0xFF);
            hdr[1] = (byte)((len >> 8) & 0xFF);
            hdr[2] = (byte)(len & 0xFF);
            hdr[3] = type;
            hdr[4] = flags;
            hdr[5] = (byte)((streamId >> 24) & 0x7F);
            hdr[6] = (byte)((streamId >> 16) & 0xFF);
            hdr[7] = (byte)((streamId >> 8) & 0xFF);
            hdr[8] = (byte)(streamId & 0xFF);
            s.Write(hdr, 0, 9);
            if (len > 0) s.Write(payload, 0, len);
        }

        private static bool ReadExact(Stream s, byte[] buf, int count)
        {
            int off = 0;
            while (off < count)
            {
                int n = s.Read(buf, off, count - off);
                if (n <= 0) return false;
                off += n;
            }
            return true;
        }

        private static void WriteLiteralHeader(MemoryStream ms, string name, string val)
        {
            byte[] nb = Encoding.ASCII.GetBytes(name);
            byte[] vb = Encoding.ASCII.GetBytes(val);
            ms.WriteByte(0x00);
            ms.WriteByte((byte)nb.Length);
            ms.Write(nb, 0, nb.Length);
            ms.WriteByte((byte)vb.Length);
            ms.Write(vb, 0, vb.Length);
        }

        private static ulong ReadVarint(byte[] b, ref int i)
        {
            ulong res = 0;
            int shift = 0;
            while (i < b.Length)
            {
                byte c = b[i++];
                res |= (ulong)(c & 0x7F) << shift;
                if ((c & 0x80) == 0) break;
                shift += 7;
            }
            return res;
        }

        private static void SkipField(byte[] b, ref int i, int wireType)
        {
            if (wireType == 0) ReadVarint(b, ref i);
            else if (wireType == 1) i += 8;
            else if (wireType == 2) { int len = (int)ReadVarint(b, ref i); i += len; }
            else if (wireType == 5) i += 4;
            else i = b.Length;
        }

        private static bool TryQueryHttpMetrics(int port, out long proxyDown, out long proxyUp, out long directDown, out long directUp)
        {
            proxyDown = 0; proxyUp = 0; directDown = 0; directUp = 0;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/debug/vars");
                req.Proxy = null;
                req.KeepAlive = false;
                req.Timeout = 800;
                req.ReadWriteTimeout = 800;

                string body;
                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    body = sr.ReadToEnd();
                }

                int outIdx = body.IndexOf("\"outbound\"", StringComparison.OrdinalIgnoreCase);
                if (outIdx < 0) return false;
                int braceStart = body.IndexOf('{', outIdx);
                if (braceStart < 0) return false;

                int depth = 0, braceEnd = -1;
                for (int i = braceStart; i < body.Length; i++)
                {
                    char c = body[i];
                    if (c == '{') depth++;
                    else if (c == '}')
                    {
                        depth--;
                        if (depth == 0) { braceEnd = i; break; }
                    }
                }
                if (braceEnd <= braceStart) return false;

                string outboundJson = body.Substring(braceStart + 1, braceEnd - braceStart - 1);
                var matches = Regex.Matches(outboundJson, @"""([^""]+)""\s*:\s*\{([^\}]*)\}", RegexOptions.Singleline);
                foreach (Match m in matches)
                {
                    string tag = m.Groups[1].Value.Trim().ToLowerInvariant();
                    string inner = m.Groups[2].Value;
                    long dl = 0, ul = 0;
                    var dm = Regex.Match(inner, @"""downlink""\s*:\s*(\d+)", RegexOptions.IgnoreCase);
                    if (dm.Success) long.TryParse(dm.Groups[1].Value, out dl);
                    var um = Regex.Match(inner, @"""uplink""\s*:\s*(\d+)", RegexOptions.IgnoreCase);
                    if (um.Success) long.TryParse(um.Groups[1].Value, out ul);

                    if (tag == "direct") { directDown += dl; directUp += ul; }
                    else if (tag != "block" && tag != "api") { proxyDown += dl; proxyUp += ul; }
                }
                return true;
            }
            catch { return false; }
        }

        public static bool TryQueryOutboundStats(int port, out long proxyDown, out long proxyUp, out long directDown, out long directUp)
        {
            if (port <= 0 || port > 65535)
            {
                proxyDown = proxyUp = directDown = directUp = 0;
                return false;
            }
            if (TryQueryHttpMetrics(port, out proxyDown, out proxyUp, out directDown, out directUp))
                return true;

            proxyDown = 0; proxyUp = 0; directDown = 0; directUp = 0;
            try
            {
                using (var tcp = new TcpClient())
                {
                    tcp.ReceiveTimeout = 600;
                    tcp.SendTimeout = 600;
                    var ar = tcp.BeginConnect("127.0.0.1", port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(400)) return false;
                    tcp.EndConnect(ar);

                    var ns = tcp.GetStream();
                    byte[] preface = Encoding.ASCII.GetBytes("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n");
                    ns.Write(preface, 0, preface.Length);
                    WriteFrame(ns, 0x04, 0x00, 0, null);

                    var hms = new MemoryStream();
                    WriteLiteralHeader(hms, ":method", "POST");
                    WriteLiteralHeader(hms, ":scheme", "http");
                    WriteLiteralHeader(hms, ":path", "/xray.app.stats.command.StatsService/QueryStats");
                    WriteLiteralHeader(hms, ":authority", "127.0.0.1:" + port);
                    WriteLiteralHeader(hms, "content-type", "application/grpc");
                    WriteLiteralHeader(hms, "te", "trailers");
                    WriteFrame(ns, 0x01, 0x04, 1, hms.ToArray());

                    byte[] pat = Encoding.ASCII.GetBytes("outbound>>>");
                    byte[] pbBytes = new byte[2 + pat.Length];
                    pbBytes[0] = 0x0A; pbBytes[1] = (byte)pat.Length;
                    Buffer.BlockCopy(pat, 0, pbBytes, 2, pat.Length);

                    byte[] grpc = new byte[5 + pbBytes.Length];
                    grpc[4] = (byte)pbBytes.Length;
                    Buffer.BlockCopy(pbBytes, 0, grpc, 5, pbBytes.Length);
                    WriteFrame(ns, 0x00, 0x01, 1, grpc);
                    ns.Flush();

                    var dataBuf = new MemoryStream();
                    byte[] fhdr = new byte[9];
                    while (ReadExact(ns, fhdr, 9))
                    {
                        int flen = (fhdr[0] << 16) | (fhdr[1] << 8) | fhdr[2];
                        byte ftype = fhdr[3], fflags = fhdr[4];
                        int fstream = ((fhdr[5] & 0x7F) << 24) | (fhdr[6] << 16) | (fhdr[7] << 8) | fhdr[8];
                        byte[] fpay = flen > 0 ? new byte[flen] : new byte[0];
                        if (flen > 0 && !ReadExact(ns, fpay, flen)) break;

                        if (ftype == 0x04 && (fflags & 0x01) == 0) { WriteFrame(ns, 0x04, 0x01, 0, null); ns.Flush(); }
                        else if (ftype == 0x06 && (fflags & 0x01) == 0) { WriteFrame(ns, 0x06, 0x01, 0, fpay); ns.Flush(); }
                        else if (fstream == 1)
                        {
                            if (ftype == 0x00) dataBuf.Write(fpay, 0, fpay.Length);
                            if ((fflags & 0x01) != 0) break;
                        }
                    }

                    byte[] raw = dataBuf.ToArray();
                    if (raw.Length < 5) return false;
                    int msgLen = (raw[1] << 24) | (raw[2] << 16) | (raw[3] << 8) | raw[4];
                    int pos = 5, end = Math.Min(raw.Length, 5 + msgLen);
                    while (pos < end)
                    {
                        ulong tag = ReadVarint(raw, ref pos);
                        int fnum = (int)(tag >> 3), wt = (int)(tag & 7);
                        if (fnum == 1 && wt == 2)
                        {
                            int subLen = (int)ReadVarint(raw, ref pos);
                            int subEnd = Math.Min(end, pos + subLen);
                            string sname = ""; long sval = 0;
                            while (pos < subEnd)
                            {
                                ulong stag = ReadVarint(raw, ref pos);
                                int sf = (int)(stag >> 3), swt = (int)(stag & 7);
                                if (sf == 1 && swt == 2)
                                {
                                    int sl = (int)ReadVarint(raw, ref pos);
                                    if (pos + sl <= subEnd) sname = Encoding.UTF8.GetString(raw, pos, sl);
                                    pos += sl;
                                }
                                else if (sf == 2 && swt == 0) sval = (long)ReadVarint(raw, ref pos);
                                else SkipField(raw, ref pos, swt);
                            }
                            if (sname.StartsWith("outbound>>>", StringComparison.OrdinalIgnoreCase))
                            {
                                string[] parts = sname.Split(new[] { ">>>" }, StringSplitOptions.None);
                                if (parts.Length >= 4)
                                {
                                    string outTag = parts[1].ToLowerInvariant(), dir = parts[3].ToLowerInvariant();
                                    if (outTag == "direct") { if (dir == "downlink") directDown += sval; else if (dir == "uplink") directUp += sval; }
                                    else if (outTag != "block" && outTag != "api") { if (dir == "downlink") proxyDown += sval; else if (dir == "uplink") proxyUp += sval; }
                                }
                            }
                        }
                        else SkipField(raw, ref pos, wt);
                    }
                    return true;
                }
            }
            catch { return false; }
        }
    }

    internal sealed class SpeedMonitorEngine
    {
        private readonly Stopwatch _sw = new Stopwatch();
        private bool _initialized;

        private long _prevNicRx, _prevNicTx;
        private long _prevTunRx, _prevTunTx;
        private bool _hadTun;
        private readonly ClashMihomoClient _clashIpc = new ClashMihomoClient();
        private long _prevApiProxyDown, _prevApiProxyUp;
        private bool _hadApi;
        private ulong _prevProcRead, _prevProcOther;
        private int _prevProcPid;

        private double _smoothDirectDown, _smoothProxyDown, _smoothTotalUp, _smoothProxyUp;
        private long _sessionDirectBytes, _sessionProxyBytes;

        private DateTime _lastConfigScan = DateTime.MinValue;
        private DateTime _lastConfigMtime = DateTime.MinValue;
        private string _detectedConfigPath;
        private int _detectedApiPort;

        private static readonly string[] VirtualNicKeywords = new[]
        {
            "loopback", "virtual", "vmware", "virtualbox", "hyper-v", "vethernet",
            "bluetooth", "teredo", "isatap", "miniport", "wintun", "sing-tun",
            "clash", "mihomo", "tap-windows", "tailscale", "zerotier", "wireguard", "npcap"
        };

        private static readonly string[] TunNicKeywords = new[]
        {
            "wintun", "sing-tun", "singbox", "clash", "mihomo", "v2ray", "meta"
        };

        public void ForceRescanConfig()
        {
            _lastConfigScan = DateTime.MinValue;
            _lastConfigMtime = DateTime.MinValue;
            _hadApi = false;
            _clashIpc.ResetPipeCache();
        }

        public void ResetSessionStats()
        {
            _sessionDirectBytes = 0;
            _sessionProxyBytes = 0;
        }

        private void ScanV2rayNConfigIfNeeded()
        {
            DateTime now = DateTime.UtcNow;
            if ((now - _lastConfigScan).TotalSeconds < 3.0) return;
            _lastConfigScan = now;

            string cfgPath = FindV2rayNConfigPath();
            if (string.IsNullOrEmpty(cfgPath) || !File.Exists(cfgPath)) { _detectedApiPort = 0; return; }

            try
            {
                DateTime mt = File.GetLastWriteTimeUtc(cfgPath);
                if (cfgPath == _detectedConfigPath && mt == _lastConfigMtime) return;
                _detectedConfigPath = cfgPath;
                _lastConfigMtime = mt;
                _detectedApiPort = ParseApiPort(File.ReadAllText(cfgPath, Encoding.UTF8));
            }
            catch { _detectedApiPort = 0; }
        }

        private static int ParseApiPort(string json)
        {
            var m1 = Regex.Match(json, @"""tag""\s*:\s*""api""[^\}]{0,300}""port""\s*:\s*(\d+)", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            int p;
            if (m1.Success && int.TryParse(m1.Groups[1].Value, out p) && p > 0 && p <= 65535) return p;
            var m2 = Regex.Match(json, @"""port""\s*:\s*(\d+)[^\}]{0,300}""tag""\s*:\s*""api""", RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (m2.Success && int.TryParse(m2.Groups[1].Value, out p) && p > 0 && p <= 65535) return p;
            return 0;
        }

        private static string FindV2rayNConfigPath()
        {
            string[] candidates = new[]
            {
                @"D:\v2ray\v2rayN-windows-64\v2rayN-windows-64\binConfigs\config.json",
                @"C:\v2ray\v2rayN-windows-64\binConfigs\config.json"
            };
            foreach (string c in candidates) if (File.Exists(c)) return c;
            try
            {
                foreach (var proc in Process.GetProcessesByName("v2rayN"))
                {
                    try
                    {
                        string dir = System.IO.Path.GetDirectoryName(proc.MainModule.FileName);
                        if (!string.IsNullOrEmpty(dir))
                        {
                            string p = System.IO.Path.Combine(dir, "binConfigs", "config.json");
                            if (File.Exists(p)) return p;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return null;
        }

        private static void ReadNetworkCounters(out long physRx, out long physTx, out string physName, out bool hasTun, out long tunRx, out long tunTx)
        {
            physRx = 0; physTx = 0; physName = ""; hasTun = false; tunRx = 0; tunTx = 0;
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    string combined = (nic.Name + " " + nic.Description).ToLowerInvariant();
                    bool isTun = false;
                    foreach (string tk in TunNicKeywords) if (combined.Contains(tk)) { isTun = true; break; }
                    if (isTun) { var st = nic.GetIPStatistics(); tunRx += st.BytesReceived; tunTx += st.BytesSent; hasTun = true; continue; }

                    bool isVirtual = false;
                    foreach (string vk in VirtualNicKeywords) if (combined.Contains(vk)) { isVirtual = true; break; }
                    if (isVirtual) continue;

                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet)
                    {
                        var st = nic.GetIPStatistics();
                        physRx += st.BytesReceived; physTx += st.BytesSent;
                        if (string.IsNullOrEmpty(physName)) physName = nic.Name;
                    }
                }
            }
            catch { }
        }

        private static bool TryReadProxyCoreIo(out int pid, out ulong readBytes, out ulong otherBytes)
        {
            pid = 0; readBytes = 0; otherBytes = 0;
            foreach (string name in new[] { "verge-mihomo", "verge-mihomo-alpha", "mihomo", "clash-meta", "xray", "sing-box", "v2ray" })
            {
                Process[] procs = Process.GetProcessesByName(name);
                if (procs == null || procs.Length == 0) continue;
                foreach (var p in procs)
                {
                    IntPtr h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, p.Id);
                    if (h != IntPtr.Zero)
                    {
                        try
                        {
                            NativeMethods.IO_COUNTERS io;
                            if (NativeMethods.GetProcessIoCounters(h, out io))
                            {
                                pid = p.Id; readBytes = io.ReadTransferCount; otherBytes = io.OtherTransferCount;
                                return true;
                            }
                        }
                        finally { NativeMethods.CloseHandle(h); }
                    }
                }
            }
            return false;
        }

        public SpeedSnapshot Sample()
        {
            ScanV2rayNConfigIfNeeded();
            long nicRx, nicTx, tunRx, tunTx; string nicName; bool hasTun;
            ReadNetworkCounters(out nicRx, out nicTx, out nicName, out hasTun, out tunRx, out tunTx);
            int corePid; ulong procRead, procOther;
            bool coreRunning = TryReadProxyCoreIo(out corePid, out procRead, out procOther);

            double dt = _sw.Elapsed.TotalSeconds;
            if (!_initialized || dt <= 0.05)
            {
                _sw.Restart();
                _prevNicRx = nicRx; _prevNicTx = nicTx;
                _prevTunRx = tunRx; _prevTunTx = tunTx; _hadTun = hasTun;
                _prevProcPid = corePid; _prevProcRead = procRead; _prevProcOther = procOther;

                long pDown, pUp, dDown, dUp;
                if (_detectedApiPort > 0 && XrayStatsClient.TryQueryOutboundStats(_detectedApiPort, out pDown, out pUp, out dDown, out dUp))
                {
                    _prevApiProxyDown = pDown; _prevApiProxyUp = pUp; _hadApi = true;
                }
                _initialized = true;
                return new SpeedSnapshot
                {
                    Mode = _hadApi ? SpeedSourceMode.XrayStatsApi : (hasTun ? SpeedSourceMode.TunAdapter : (coreRunning ? SpeedSourceMode.ProcessFallback : SpeedSourceMode.DirectOnly)),
                    ApiPort = _detectedApiPort,
                    ActiveNicName = nicName,
                    ProxyProcessRunning = coreRunning
                };
            }

            _sw.Restart();
            long dNicRx = Math.Max(0, nicRx - _prevNicRx);
            long dNicTx = Math.Max(0, nicTx - _prevNicTx);
            _prevNicRx = nicRx; _prevNicTx = nicTx;

            long dProxyDown = 0, dProxyUp = 0;
            string activeNode = "";
            SpeedSourceMode mode;

            long clashDown, clashUp;
            long apiProxyDown, apiProxyUp, apiDirectDown, apiDirectUp;
            if (_clashIpc.TrySampleDelta(out clashDown, out clashUp, out activeNode))
            {
                _hadApi = false; _hadTun = false;
                mode = SpeedSourceMode.ClashMihomoIpc;
                dProxyDown = Math.Min(dNicRx, Math.Max(0, clashDown));
                dProxyUp = Math.Min(dNicTx, Math.Max(0, clashUp));
            }
            else if (_detectedApiPort > 0 && XrayStatsClient.TryQueryOutboundStats(_detectedApiPort, out apiProxyDown, out apiProxyUp, out apiDirectDown, out apiDirectUp))
            {
                mode = SpeedSourceMode.XrayStatsApi;
                if (_hadApi && apiProxyDown >= _prevApiProxyDown && apiProxyUp >= _prevApiProxyUp)
                {
                    dProxyDown = apiProxyDown - _prevApiProxyDown;
                    dProxyUp = apiProxyUp - _prevApiProxyUp;
                }
                _prevApiProxyDown = apiProxyDown; _prevApiProxyUp = apiProxyUp; _hadApi = true;
            }
            else if (hasTun)
            {
                _hadApi = false; mode = SpeedSourceMode.TunAdapter;
                if (_hadTun && tunRx >= _prevTunRx && tunTx >= _prevTunTx) { dProxyDown = tunRx - _prevTunRx; dProxyUp = tunTx - _prevTunTx; }
                _prevTunRx = tunRx; _prevTunTx = tunTx; _hadTun = true;
            }
            else if (coreRunning)
            {
                _hadApi = false; _hadTun = false; mode = SpeedSourceMode.ProcessFallback;
                if (_prevProcPid == corePid && procRead >= _prevProcRead)
                {
                    long dRead = (long)(procRead - _prevProcRead);
                    long dOther = procOther >= _prevProcOther ? (long)(procOther - _prevProcOther) : 0;
                    long estTotal = dRead > 0 ? dRead : (dOther / 2);
                    dProxyDown = Math.Min(dNicRx, Math.Max(0, estTotal));
                    dProxyUp = Math.Min(dNicTx, dProxyDown > 0 ? dNicTx / 2 : 0);
                }
                _prevProcPid = corePid; _prevProcRead = procRead; _prevProcOther = procOther;
            }
            else
            {
                _hadApi = false; _hadTun = false; _prevProcPid = 0; mode = SpeedSourceMode.DirectOnly;
            }

            long dDirectDown = Math.Max(0, dNicRx - dProxyDown);
            _sessionDirectBytes += dDirectDown;
            _sessionProxyBytes += dProxyDown;

            _smoothDirectDown = Smooth(_smoothDirectDown, dDirectDown / dt);
            _smoothProxyDown = Smooth(_smoothProxyDown, dProxyDown / dt);
            _smoothTotalUp = Smooth(_smoothTotalUp, dNicTx / dt);
            _smoothProxyUp = Smooth(_smoothProxyUp, dProxyUp / dt);

            return new SpeedSnapshot
            {
                DirectDownBps = _smoothDirectDown,
                ProxyDownBps = _smoothProxyDown,
                TotalUpBps = _smoothTotalUp,
                ProxyUpBps = _smoothProxyUp,
                DirectUpBps = Math.Max(0, _smoothTotalUp - _smoothProxyUp),
                SessionDirectDownBytes = _sessionDirectBytes,
                SessionProxyDownBytes = _sessionProxyBytes,
                Mode = mode,
                ApiPort = _detectedApiPort,
                ActiveNicName = nicName,
                ActiveProxyNode = activeNode,
                ProxyProcessRunning = coreRunning
            };
        }

        private static double Smooth(double prev, double curr)
        {
            if (curr < 128 && prev < 4096) return 0;
            if (curr > prev * 1.5) return prev * 0.15 + curr * 0.85;
            return prev * 0.20 + curr * 0.80;
        }
    }

    internal sealed class WidgetSettings
    {
        public double Left = -1;
        public double Top = -1;
        public double HorizW = 0;
        public double HorizH = 0;
        public double VertW = 0;
        public double VertH = 0;
        public bool HorizontalLayout = true;
        public bool ShowUpload = false;
        public bool TopMost = true;
        public bool Locked = false;
        public bool DarkTheme = false;
        public int ThemeMode = 0; // 0=LightGlass, 1=DarkObsidian, 2=CyberCrimson
        public double Opacity = 0.85;
        public double FontScale = 1.0;
        public bool PetEnabled = true;
        public int PetType = 3; // 3=SpriteModPack, 0=VectorCat, 1=VectorSlime, 2=VectorShiba
        public string PetPackId = "calico";

        private static string SettingsPath
        {
            get { return System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.ini"); }
        }

        public static WidgetSettings Load()
        {
            var s = new WidgetSettings();
            try
            {
                if (!File.Exists(SettingsPath)) return s;
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                foreach (string line in File.ReadAllLines(SettingsPath, Encoding.UTF8))
                {
                    int idx = line.IndexOf('=');
                    if (idx <= 0) continue;
                    string k = line.Substring(0, idx).Trim();
                    string v = line.Substring(idx + 1).Trim();
                    double dv; bool bv; int iv;
                    if (k == "Left" && double.TryParse(v, System.Globalization.NumberStyles.Float, ci, out dv)) s.Left = dv;
                    else if (k == "Top" && double.TryParse(v, System.Globalization.NumberStyles.Float, ci, out dv)) s.Top = dv;
                    else if (k == "HorizW" && double.TryParse(v, System.Globalization.NumberStyles.Float, ci, out dv)) s.HorizW = dv;
                    else if (k == "HorizH" && double.TryParse(v, System.Globalization.NumberStyles.Float, ci, out dv)) s.HorizH = dv;
                    else if (k == "VertW" && double.TryParse(v, System.Globalization.NumberStyles.Float, ci, out dv)) s.VertW = dv;
                    else if (k == "VertH" && double.TryParse(v, System.Globalization.NumberStyles.Float, ci, out dv)) s.VertH = dv;
                    else if (k == "HorizontalLayout" && bool.TryParse(v, out bv)) s.HorizontalLayout = bv;
                    else if (k == "ShowUpload" && bool.TryParse(v, out bv)) s.ShowUpload = bv;
                    else if (k == "TopMost" && bool.TryParse(v, out bv)) s.TopMost = bv;
                    else if (k == "Locked" && bool.TryParse(v, out bv)) s.Locked = bv;
                    else if (k == "DarkTheme" && bool.TryParse(v, out bv)) { s.DarkTheme = bv; if (bv && s.ThemeMode == 0) s.ThemeMode = 1; }
                    else if (k == "ThemeMode" && int.TryParse(v, out iv) && iv >= 0 && iv <= 2) { s.ThemeMode = iv; s.DarkTheme = (iv != 0); }
                    else if (k == "Opacity" && double.TryParse(v, System.Globalization.NumberStyles.Float, ci, out dv) && dv >= 0.35 && dv <= 1.0) s.Opacity = dv;
                    else if (k == "FontScale" && double.TryParse(v, System.Globalization.NumberStyles.Float, ci, out dv) && dv >= 0.8 && dv <= 1.6) s.FontScale = dv;
                    else if (k == "PetEnabled" && bool.TryParse(v, out bv)) s.PetEnabled = bv;
                    else if (k == "PetType" && int.TryParse(v, out iv) && iv >= 0 && iv <= 3) s.PetType = iv;
                    else if (k == "PetPackId" && !string.IsNullOrWhiteSpace(v)) s.PetPackId = v;
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                var sb = new StringBuilder();
                sb.AppendLine("Left=" + Math.Round(Left).ToString(ci));
                sb.AppendLine("Top=" + Math.Round(Top).ToString(ci));
                sb.AppendLine("HorizW=" + Math.Round(HorizW).ToString(ci));
                sb.AppendLine("HorizH=" + Math.Round(HorizH).ToString(ci));
                sb.AppendLine("VertW=" + Math.Round(VertW).ToString(ci));
                sb.AppendLine("VertH=" + Math.Round(VertH).ToString(ci));
                sb.AppendLine("HorizontalLayout=" + HorizontalLayout);
                sb.AppendLine("ShowUpload=" + ShowUpload);
                sb.AppendLine("TopMost=" + TopMost);
                sb.AppendLine("Locked=" + Locked);
                sb.AppendLine("DarkTheme=" + DarkTheme);
                sb.AppendLine("ThemeMode=" + ThemeMode);
                sb.AppendLine("Opacity=" + Opacity.ToString("0.00", ci));
                sb.AppendLine("FontScale=" + FontScale.ToString("0.00", ci));
                sb.AppendLine("PetEnabled=" + PetEnabled);
                sb.AppendLine("PetType=" + PetType);
                sb.AppendLine("PetPackId=" + PetPackId);
                File.WriteAllText(SettingsPath, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }
    }

    internal sealed class PetSaveData
    {
        public int Level = 1;
        public int Exp = 0;
        public double Hunger = 85.0; // 0..100
        public double Mood = 88.0;   // 0..100
        public double InjuredSec = 0.0; // >0 means cat is injured from high fall!
        public int FishCount = 5;
        public int AffectionFishBank = 0;
        public long CompanionSeconds = 0;
        public const int AffectionPerFish = 25; // 25 affection -> 1 dried fish

        private static string SavePath
        {
            get { return System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pet_save.ini"); }
        }

        public static PetSaveData Load()
        {
            var d = new PetSaveData();
            try
            {
                if (!File.Exists(SavePath)) return d;
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                foreach (string line in File.ReadAllLines(SavePath, Encoding.UTF8))
                {
                    int idx = line.IndexOf('=');
                    if (idx <= 0) continue;
                    string k = line.Substring(0, idx).Trim();
                    string v = line.Substring(idx + 1).Trim();
                    int iv; double dv; long lv;
                    if (k == "Level" && int.TryParse(v, out iv) && iv >= 1) d.Level = iv;
                    else if (k == "Exp" && int.TryParse(v, out iv) && iv >= 0) d.Exp = iv;
                    else if (k == "Hunger" && double.TryParse(v, System.Globalization.NumberStyles.Float, ci, out dv)) d.Hunger = Math.Max(0, Math.Min(100, dv));
                    else if (k == "Mood" && double.TryParse(v, System.Globalization.NumberStyles.Float, ci, out dv)) d.Mood = Math.Max(0, Math.Min(100, dv));
                    else if (k == "InjuredSec" && double.TryParse(v, System.Globalization.NumberStyles.Float, ci, out dv)) d.InjuredSec = Math.Max(0, Math.Min(600, dv));
                    else if (k == "FishCount" && int.TryParse(v, out iv) && iv >= 0) d.FishCount = iv;
                    else if (k == "AffectionFishBank" && int.TryParse(v, out iv) && iv >= 0) d.AffectionFishBank = iv % AffectionPerFish;
                    else if (k == "CompanionSeconds" && long.TryParse(v, out lv) && lv >= 0) d.CompanionSeconds = lv;
                }
            }
            catch { }
            return d;
        }

        public void Save()
        {
            try
            {
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                var sb = new StringBuilder();
                sb.AppendLine("Level=" + Level);
                sb.AppendLine("Exp=" + Exp);
                sb.AppendLine("Hunger=" + Hunger.ToString("0.0", ci));
                sb.AppendLine("Mood=" + Mood.ToString("0.0", ci));
                sb.AppendLine("InjuredSec=" + InjuredSec.ToString("0.0", ci));
                sb.AppendLine("FishCount=" + FishCount);
                sb.AppendLine("AffectionFishBank=" + AffectionFishBank);
                sb.AppendLine("CompanionSeconds=" + CompanionSeconds);
                File.WriteAllText(SavePath, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        public int AddAffection(int amount, bool countTowardFish, out bool leveledUp)
        {
            leveledUp = false;
            if (amount <= 0) return 0;
            int fishEarned = 0;
            Exp += amount;
            while (Exp >= 100)
            {
                Exp -= 100;
                Level++;
                leveledUp = true;
                fishEarned += 2; // Level-up bonus: +2 dried fish!
            }
            if (countTowardFish)
            {
                AffectionFishBank += amount;
                int bankFish = AffectionFishBank / AffectionPerFish;
                if (bankFish > 0)
                {
                    AffectionFishBank %= AffectionPerFish;
                    fishEarned += bankFish;
                }
            }
            FishCount += fishEarned;
            return fishEarned;
        }

        public string FormatCompanionTime()
        {
            long mins = CompanionSeconds / 60;
            if (mins < 1) return CompanionSeconds + "秒";
            long hrs = mins / 60;
            long remMins = mins % 60;
            if (hrs > 0) return string.Format("{0}小时{1}分", hrs, remMins);
            return string.Format("{0}分钟", mins);
        }
    }

    internal sealed class PetPackInfo
    {
        public string Id;
        public string DisplayName;
        public string FolderPath;
    }

    internal sealed class CapsulePetView : Canvas
    {
        private double _phase;
        private double _patrolX = 0.5;
        private double _patrolDir = 1.0;
        private double _heartTimer;
        private double _blinkTimer = 3.2;
        private double _idleSec;
        private int _petType;
        private string _packId = "calico";
        private int _themeMode;
        private double _speedBps;
        private bool _proxyDominant;
        private bool _forceSprint;

        // DyberPet-style interaction states
        private double _pettedTimer;
        private double _eatTimer;
        private double _alertTimer;
        private double _bubbleTimer;
        private string _bubbleText = "";
        private double _petCooldown;
        private double _rubDist;
        private Point _lastHoverPt;
        private bool _hasHoverPt;

        // Grab & drop gravity physics
        private bool _mouseDownOnPet;
        private bool _isGrabbed;
        private Point _grabStartPt;
        private double _liftY;     // negative = lifted above capsule rim
        private double _velY;      // vertical velocity for drop bounce
        private double _swingDeg;  // pendulum tilt angle when carried
        private double _lastDragX;
        private string _idleActName = "";
        private double _idleActTimer;
        private double _idleActCooldown = 4.5;
        private double _strollTimer;
        private double _strollCooldown = 32.0;

        private readonly PetSaveData _save;
        private readonly Action _onStateChanged;
        private readonly Action<Point> _onStartFullGrab;
        public Dictionary<string, System.Windows.Media.Imaging.BitmapImage> Sprites { get { return _sprites; } }
        private readonly Random _rng = new Random();
        private readonly Dictionary<string, System.Windows.Media.Imaging.BitmapImage> _sprites = new Dictionary<string, System.Windows.Media.Imaging.BitmapImage>();

        private static readonly string[] PetLines = new[] { "呼噜呼噜…好舒服~", "再多摸两下嘛 ♥", "心情变超好啦！", "喵呜~ 最喜欢你了" };
        private static readonly string[] EatLines = new[] { "嗷呜！小鱼干真香 🐟", "真好吃，能量满满！", "咔嚓咔嚓~ 饱啦！" };
        private static readonly string[] GrabLines = new[] { "喵？！放我下来~", "悬空了悬空了！", "要被拎走啦…" };

        public CapsulePetView(PetSaveData save, Action onStateChanged, Action<Point> onStartFullGrab)
        {
            _save = save;
            _onStateChanged = onStateChanged;
            _onStartFullGrab = onStartFullGrab;
            Height = 80;
            ClipToBounds = false;
            Background = Brushes.Transparent;
            Cursor = Cursors.Hand;
            LoadPack("calico");

            MouseMove += OnPetMouseMove;
            MouseLeave += (s, e) => { _hasHoverPt = false; _rubDist = 0; };
            MouseLeftButtonDown += OnPetMouseDown;
            MouseLeftButtonUp += OnPetMouseUp;
        }

        public static List<PetPackInfo> DiscoverPacks()
        {
            var list = new List<PetPackInfo>();
            string petsRoot = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pets");
            bool hasCalico = false;
            try
            {
                if (Directory.Exists(petsRoot))
                {
                    foreach (string dir in Directory.GetDirectories(petsRoot))
                    {
                        string id = System.IO.Path.GetFileName(dir);
                        if (!File.Exists(System.IO.Path.Combine(dir, "idle.png"))) continue;
                        string disp = id;
                        string metaFile = System.IO.Path.Combine(dir, "pet.json");
                        if (File.Exists(metaFile))
                        {
                            try
                            {
                                string txt = File.ReadAllText(metaFile, Encoding.UTF8);
                                var m = Regex.Match(txt, "\"name\"\\s*:\\s*\"([^\"]+)\"");
                                if (m.Success) disp = m.Groups[1].Value;
                            }
                            catch { }
                        }
                        if (string.Equals(id, "calico", StringComparison.OrdinalIgnoreCase)) hasCalico = true;
                        list.Add(new PetPackInfo { Id = id, DisplayName = disp, FolderPath = dir });
                    }
                }
            }
            catch { }
            if (!hasCalico)
                list.Insert(0, new PetPackInfo { Id = "calico", DisplayName = "三花萌猫（内置）", FolderPath = "" });
            return list;
        }

        public void LoadPack(string packId)
        {
            _packId = string.IsNullOrWhiteSpace(packId) ? "calico" : packId;
            _sprites.Clear();
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string petDir = System.IO.Path.Combine(baseDir, "pets", _packId);
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            foreach (string key in new[] { "idle", "sleep", "run1", "run2", "run3", "run4", "petted", "eat", "grab", "alert", "blink", "groom", "stretch", "yawn", "hurt", "injured", "fall", "limp1", "limp2", "limp_jump" })
            {
                try
                {
                    string filePath = System.IO.Path.Combine(petDir, key + ".png");
                    if (File.Exists(filePath))
                    {
                        var bmp = new System.Windows.Media.Imaging.BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                        bmp.UriSource = new Uri(filePath, UriKind.Absolute);
                        bmp.EndInit();
                        bmp.Freeze();
                        _sprites[key] = bmp;
                        continue;
                    }
                    if (string.Equals(_packId, "calico", StringComparison.OrdinalIgnoreCase))
                    {
                        using (var st = asm.GetManifestResourceStream("calico_" + key + ".png"))
                        {
                            if (st != null)
                            {
                                var bmp = new System.Windows.Media.Imaging.BitmapImage();
                                bmp.BeginInit();
                                bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                                bmp.StreamSource = st;
                                bmp.EndInit();
                                bmp.Freeze();
                                _sprites[key] = bmp;
                            }
                        }
                    }
                }
                catch { }
            }
        }

        public void ShowBubble(string text, double durationSec = 3.0)
        {
            _bubbleText = text;
            _bubbleTimer = durationSec;
            Redraw();
        }

        public void TriggerAlert(string msg)
        {
            _alertTimer = 3.2;
            ShowBubble(msg, 3.6);
        }

        public bool FeedFish()
        {
            if (_save.FishCount <= 0)
            {
                ShowBubble("没小鱼干啦，多摸摸头或陪我待一会儿攒好感就有哦~", 3.5);
                return false;
            }
            _save.FishCount--;
            _save.Hunger = Math.Min(100.0, _save.Hunger + 25.0);
            _save.Mood = Math.Min(100.0, _save.Mood + 15.0);
            bool cured = _save.InjuredSec > 0;
            _save.InjuredSec = 0;
            bool lvUp;
            int bonusFish = _save.AddAffection(18, false, out lvUp);
            _save.Save();
            _eatTimer = 3.2;
            _heartTimer = 1.2;
            string msg = cured ? "吃了小鱼干就不痛啦！谢谢主人 ♥"
                : (lvUp ? string.Format("好感升级 Lv.{0}！奖励小鱼干 +{1} 🐟🎉", _save.Level, bonusFish) : EatLines[_rng.Next(EatLines.Length)]);
            ShowBubble(msg, 3.4);
            if (_onStateChanged != null) _onStateChanged();
            return true;
        }

        private void OnPetMouseDown(object sender, MouseButtonEventArgs e)
        {
            _mouseDownOnPet = true;
            _isGrabbed = false;
            _grabStartPt = e.GetPosition(this);
            _lastDragX = _grabStartPt.X;
            CaptureMouse();
            e.Handled = true;
        }

        private void OnPetMouseMove(object sender, MouseEventArgs e)
        {
            Point pt = e.GetPosition(this);
            if (_mouseDownOnPet && e.LeftButton == MouseButtonState.Pressed)
            {
                double dx = pt.X - _grabStartPt.X;
                double dy = pt.Y - _grabStartPt.Y;
                if (!_isGrabbed && (Math.Abs(dy) > 6 || Math.Abs(dx) > 6))
                {
                    if (_onStartFullGrab != null && _petType == 3 && _sprites.Count > 0)
                    {
                        _mouseDownOnPet = false;
                        _isGrabbed = false;
                        ReleaseMouseCapture();
                        Point scrPt = PointToScreen(pt);
                        _onStartFullGrab(scrPt);
                        return;
                    }
                    _isGrabbed = true;
                    ShowBubble(GrabLines[_rng.Next(GrabLines.Length)], 2.4);
                }
                if (_isGrabbed)
                {
                    double w = ActualWidth > 20 ? ActualWidth : (Width > 20 ? Width : 180);
                    _patrolX = Math.Max(0.14, Math.Min(0.86, pt.X / Math.Max(1.0, w)));
                    _liftY = Math.Max(-22.0, Math.Min(0.0, pt.Y - 46.0));
                    double vx = pt.X - _lastDragX;
                    _swingDeg = Math.Max(-18.0, Math.Min(18.0, _swingDeg * 0.65 - vx * 1.6));
                    _lastDragX = pt.X;
                    Redraw();
                }
                return;
            }

            // Continuous petting gesture detection (rubbing mouse back & forth over pet!)
            if (_hasHoverPt && _petCooldown <= 0 && !_isGrabbed)
            {
                double moveDist = Math.Abs(pt.X - _lastHoverPt.X) + Math.Abs(pt.Y - _lastHoverPt.Y) * 0.4;
                if (moveDist > 1.5 && moveDist < 40)
                {
                    _rubDist += moveDist;
                    if (_rubDist >= 34.0)
                    {
                        _rubDist = 0;
                        _petCooldown = 3.2;
                        _pettedTimer = 1.8;
                        _heartTimer = 1.25;
                        _save.Mood = Math.Min(100.0, _save.Mood + 6.0);
                        bool wasInjured = _save.InjuredSec > 0;
                        if (wasInjured) _save.InjuredSec = Math.Max(0, _save.InjuredSec - 48.0);
                        bool curedNow = wasInjured && _save.InjuredSec <= 0;
                        bool lvUp;
                        int gainedFish = _save.AddAffection(8, true, out lvUp);
                        _save.Save();
                        string pMsg = curedNow ? "被主人摸摸哄好啦！满血复活 ♥"
                            : (wasInjured ? "呜…被摸头好多了，再哄哄嘛…"
                            : (lvUp ? string.Format("好感升级 Lv.{0}！奖励小鱼干 +{1} 🐟♥", _save.Level, gainedFish)
                            : (gainedFish > 0 ? string.Format("好感度满满！获得小鱼干 +{0} 🐟♥", gainedFish)
                            : PetLines[_rng.Next(PetLines.Length)])));
                        ShowBubble(pMsg, 3.0);
                        if (_onStateChanged != null) _onStateChanged();
                    }
                }
            }
            _lastHoverPt = pt;
            _hasHoverPt = true;
        }

        private void OnPetMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (!_mouseDownOnPet) return;
            _mouseDownOnPet = false;
            ReleaseMouseCapture();

            if (_isGrabbed)
            {
                _isGrabbed = false;
                _velY = 20.0; // start gravity drop bounce
                ShowBubble("安全着陆~", 1.8);
            }
            else
            {
                // Quick click -> affectionate pat + heart
                _heartTimer = 1.15;
                _pettedTimer = 1.1;
                _save.Mood = Math.Min(100.0, _save.Mood + 3.0);
                bool lvUp;
                int gainedFish = _save.AddAffection(4, true, out lvUp);
                _save.Save();
                string cMsg = lvUp
                    ? string.Format("好感升级 Lv.{0}！奖励小鱼干 +{1} 🐟♥", _save.Level, gainedFish)
                    : (gainedFish > 0 ? string.Format("好感度满满！获得小鱼干 +{0} 🐟♥", gainedFish) : PetLines[_rng.Next(PetLines.Length)]);
                ShowBubble(cMsg, 2.6);
                if (_onStateChanged != null) _onStateChanged();
            }
            Redraw();
            e.Handled = true;
        }

        public void SetState(int petType, int themeMode, double directBps, double proxyBps, bool forceSprint)
        {
            _petType = petType;
            _themeMode = themeMode;
            _speedBps = directBps + proxyBps;
            _proxyDominant = proxyBps >= directBps && proxyBps > 512;
            _forceSprint = forceSprint;
        }

        public void TriggerHeart()
        {
            _heartTimer = 1.15;
            Redraw();
        }

        public void Step(double dt)
        {
            bool isInjured = _save.InjuredSec > 0;
            if (isInjured) _save.InjuredSec = Math.Max(0, _save.InjuredSec - dt);

            if (_strollTimer > 0) _strollTimer = Math.Max(0, _strollTimer - dt);
            if (_strollCooldown > 0) _strollCooldown = Math.Max(0, _strollCooldown - dt);

            // Calm cozy default: do NOT run constantly on the capsule! Only take an occasional short stroll.
            if (isInjured || _isGrabbed || _pettedTimer > 0 || _eatTimer > 0 || _alertTimer > 0)
            {
                _strollTimer = 0;
            }
            else if (_strollTimer <= 0 && _strollCooldown <= 0 && _idleActTimer <= 0 && !_forceSprint)
            {
                _strollTimer = 2.6 + _rng.NextDouble() * 1.4;
                _strollCooldown = 42.0 + _rng.NextDouble() * 24.0;
                _patrolDir = _rng.Next(2) == 0 ? 1.0 : -1.0;
            }

            bool isSprint = _forceSprint;
            bool isRun = !isSprint && _strollTimer > 0;
            bool isAwake = isSprint || isRun || _pettedTimer > 0 || _eatTimer > 0 || _alertTimer > 0 || _isGrabbed || _idleActTimer > 0;

            if (!isAwake && !isInjured) _idleSec = Math.Min(90.0, _idleSec + dt);
            else _idleSec = 0;

            double freq = isSprint ? 13.0 : (isRun ? 6.8 : (isAwake ? 2.8 : 1.6));
            _phase += dt * freq;
            if (_phase > Math.PI * 200) _phase -= Math.PI * 200;

            // Gravity drop & bounce physics after releasing grab
            if (!_isGrabbed && (_liftY < -0.1 || Math.Abs(_velY) > 1.0))
            {
                _velY += 720.0 * dt;
                _liftY += _velY * dt;
                _swingDeg *= 0.82;
                if (_liftY >= 0.0)
                {
                    _liftY = 0.0;
                    if (Math.Abs(_velY) > 85.0) _velY = -_velY * 0.38;
                    else { _velY = 0.0; _swingDeg = 0.0; }
                }
            }
            else if (!_isGrabbed)
            {
                _swingDeg *= 0.8;
            }

            // Occasional gentle stroll along capsule; otherwise stay calmly centered
            if (!isInjured && !_isGrabbed && _pettedTimer <= 0 && _eatTimer <= 0 && _alertTimer <= 0 && (isRun || isSprint))
            {
                double moveSpd = isSprint ? 0.42 : 0.14;
                _patrolX += _patrolDir * moveSpd * dt;
                if (_patrolX > 0.76) { _patrolX = 0.76; _patrolDir = -1.0; }
                else if (_patrolX < 0.24) { _patrolX = 0.24; _patrolDir = 1.0; }
            }
            else if (!_isGrabbed)
            {
                _patrolX += (0.50 - _patrolX) * Math.Min(1.0, dt * 1.4);
            }

            if (_heartTimer > 0) _heartTimer = Math.Max(0, _heartTimer - dt);
            if (_pettedTimer > 0) _pettedTimer = Math.Max(0, _pettedTimer - dt);
            if (_eatTimer > 0) _eatTimer = Math.Max(0, _eatTimer - dt);
            if (_alertTimer > 0) _alertTimer = Math.Max(0, _alertTimer - dt);
            if (_bubbleTimer > 0) _bubbleTimer = Math.Max(0, _bubbleTimer - dt);
            if (_petCooldown > 0) _petCooldown = Math.Max(0, _petCooldown - dt);
            if (_idleActTimer > 0) _idleActTimer = Math.Max(0, _idleActTimer - dt);
            if (_idleActCooldown > 0) _idleActCooldown = Math.Max(0, _idleActCooldown - dt);

            // Autonomous cute idle behaviors (groom, stretch, yawn) when healthy & resting on capsule
            if (isInjured || isRun || isSprint || _isGrabbed || _pettedTimer > 0 || _eatTimer > 0 || _alertTimer > 0)
            {
                _idleActTimer = 0;
            }
            else if (_idleActTimer <= 0 && _idleActCooldown <= 0)
            {
                int pick = _rng.Next(3);
                if (!isAwake && _idleSec > 1.2 && _idleSec < 2.4) pick = 2; // yawn right before dozing off
                if (pick == 0 && _sprites.ContainsKey("groom"))
                {
                    _idleActName = "groom";
                    _idleActTimer = 2.8;
                    if (_bubbleTimer <= 0) ShowBubble("舔舔爪子，爱干净~", 2.4);
                }
                else if (pick == 1 && _sprites.ContainsKey("stretch"))
                {
                    _idleActName = "stretch";
                    _idleActTimer = 2.6;
                    if (_bubbleTimer <= 0) ShowBubble("伸个大懒腰~ 喵呜", 2.4);
                }
                else if (_sprites.ContainsKey("yawn"))
                {
                    _idleActName = "yawn";
                    _idleActTimer = 2.0;
                    if (_bubbleTimer <= 0) ShowBubble("哈欠~ 有点困了喵…", 2.0);
                }
                _idleActCooldown = 10.0 + _rng.NextDouble() * 8.0;
            }

            _blinkTimer -= dt;
            if (_blinkTimer < -0.16) _blinkTimer = 2.6 + ((Math.Sin(_phase * 1.7) + 1.0) * 1.4);

            Redraw();
        }

        public void Redraw()
        {
            Children.Clear();
            double w = ActualWidth > 20 ? ActualWidth : (Width > 20 ? Width : 180);
            bool isSprint = _forceSprint;
            bool isRun = !isSprint && _strollTimer > 0;
            bool isSleep = !isSprint && !isRun && _idleSec > 18.0 && _idleActTimer <= 0 && _heartTimer <= 0 && _pettedTimer <= 0 && _eatTimer <= 0 && _alertTimer <= 0 && !_isGrabbed && _save.InjuredSec <= 0;
            bool isBlink = !isSleep && _blinkTimer < 0;

            double cx = Math.Max(36, Math.Min(w - 36, w * _patrolX));
            double baseY = 76.5; // perched seamlessly on top rim of capsule (leaving room for speech bubble above!)
            double hop = _isGrabbed ? 0.0
                       : ((_heartTimer > 0.65 && _pettedTimer <= 0 && _eatTimer <= 0) ? -Math.Sin((_heartTimer - 0.65) / 0.5 * Math.PI) * 6.0
                       : ((isRun || isSprint) && _pettedTimer <= 0 && _eatTimer <= 0 ? -Math.Abs(Math.Sin(_phase)) * (isSprint ? 3.2 : 1.8) : 0.0));
            double breath = Math.Sin(_phase) * (isSleep ? 1.0 : 0.45);
            double dir = (isRun || isSprint) ? _patrolDir : 1.0;

            Color auraRgb = _proxyDominant
                ? (_themeMode == 2 ? Color.FromRgb(212, 22, 43) : Color.FromRgb(10, 132, 255))
                : Color.FromRgb(48, 209, 88);

            // Soft contact shadow directly on the capsule rim (fades when lifted!)
            double shadowScale = Math.Max(0.35, 1.0 + _liftY / 35.0);
            AddEllipse(cx, baseY + 0.5, (_petType == 3 ? 44 : 34) * shadowScale, 6.0 * shadowScale,
                new SolidColorBrush(Color.FromArgb((byte)(65 * shadowScale), 0, 0, 0)));

            // Sleek wind trails behind pet during sprint (hidden when injured/curled up)
            if (isSprint && !_isGrabbed && _pettedTimer <= 0 && _eatTimer <= 0 && _save.InjuredSec <= 0)
            {
                for (int i = 0; i < 3; i++)
                {
                    double ly = baseY - 36 + i * 9.0 + Math.Sin(_phase + i) * 1.2;
                    double lx = cx - dir * ((_petType == 3 ? 32 : 25) + i * 4 + ((_phase * 3.5 + i * 4) % 8));
                    double len = 14 - i * 2.5;
                    var wg = new LinearGradientBrush { StartPoint = new Point(dir > 0 ? 0 : 1, 0), EndPoint = new Point(dir > 0 ? 1 : 0, 0) };
                    wg.GradientStops.Add(new GradientStop(Color.FromArgb(0, auraRgb.R, auraRgb.G, auraRgb.B), 0));
                    wg.GradientStops.Add(new GradientStop(Color.FromArgb(205, auraRgb.R, auraRgb.G, auraRgb.B), 1));
                    Children.Add(new Line { X1 = lx - dir * len, Y1 = ly, X2 = lx, Y2 = ly, Stroke = wg, StrokeThickness = 1.9, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
                }
            }

            double drawY = baseY + hop + _liftY;
            if (_petType == 3 && _sprites.Count > 0) DrawSpritePet(cx, drawY, breath, dir, isSleep, isBlink, isRun, isSprint, auraRgb);
            else if (_petType == 0) DrawCat(cx, drawY, breath, dir, isSleep, isBlink, isRun, isSprint, auraRgb);
            else if (_petType == 1) DrawSlime(cx, drawY, breath, dir, isSleep, isBlink, isRun, isSprint, auraRgb);
            else DrawShiba(cx, drawY, breath, dir, isSleep, isBlink, isRun, isSprint, auraRgb);

            // Injured bandage & red cross indicator on capsule when hurt from high fall!
            if (_save.InjuredSec > 0 && _eatTimer <= 0)
            {
                double wobble = Math.Sin(_phase * 3.5) * 1.1;
                var badge = new Border
                {
                    Width = 17, Height = 12,
                    CornerRadius = new CornerRadius(4),
                    Background = new SolidColorBrush(Color.FromRgb(255, 250, 245)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(220, 62, 72)),
                    BorderThickness = new Thickness(1.0),
                    RenderTransform = new RotateTransform(-14 + wobble),
                    Child = new TextBlock
                    {
                        Text = "✚",
                        FontSize = 8.5,
                        FontWeight = FontWeights.Bold,
                        Foreground = new SolidColorBrush(Color.FromRgb(225, 38, 52)),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    IsHitTestVisible = false
                };
                bool hasInjuredArt = _sprites.ContainsKey("injured");
                Canvas.SetLeft(badge, cx + (hasInjuredArt ? 14 : 8));
                Canvas.SetTop(badge, drawY - (hasInjuredArt ? 50 : 42));
                Children.Add(badge);

                if (!hasInjuredArt)
                {
                    // Crisp vector sky-blue anime sweat/tear drop on opposite side (fallback when pack lacks dedicated injured sprite)
                    double dropAlpha = 0.72 + 0.28 * Math.Sin(_phase * 1.8);
                    double dropY = drawY - 36 + Math.Sin(_phase * 1.8) * 1.8;
                    var dropGrad = new LinearGradientBrush { StartPoint = new Point(0.3, 0), EndPoint = new Point(0.7, 1) };
                    dropGrad.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(dropAlpha * 245), 148, 226, 255), 0.0));
                    dropGrad.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(dropAlpha * 245), 42, 162, 255), 1.0));
                    AddPath("M 4,0 C 4,0 8,5.2 8,7.6 A 4,4 0 1 1 0,7.6 C 0,5.2 4,0 4,0 Z",
                        cx - 24, dropY, dropGrad,
                        new SolidColorBrush(Color.FromArgb((byte)(dropAlpha * 200), 255, 255, 255)), 0.8);
                    AddEllipse(cx - 21.6, dropY + 7.2, 2.0, 2.6,
                        new SolidColorBrush(Color.FromArgb((byte)(dropAlpha * 235), 255, 255, 255)));
                }
            }

            if (isSleep && _bubbleTimer <= 0)
            {
                double zt = (_phase * 0.32) % 1.0;
                var zTb = new TextBlock
                {
                    Text = zt < 0.5 ? "z" : "Z",
                    FontFamily = new FontFamily("Segoe UI"),
                    FontSize = 9.5 + zt * 3.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(Color.FromArgb((byte)((1.0 - zt) * 215), _themeMode == 0 ? (byte)95 : (byte)220, _themeMode == 0 ? (byte)102 : (byte)228, _themeMode == 0 ? (byte)116 : (byte)240))
                };
                Canvas.SetLeft(zTb, cx + 22 + zt * 8);
                Canvas.SetTop(zTb, drawY - 46 - zt * 9);
                Children.Add(zTb);
            }

            if (_heartTimer > 0)
            {
                double ht = 1.0 - (_heartTimer / 1.15);
                var hTb = new TextBlock
                {
                    Text = "♥",
                    FontFamily = new FontFamily("Segoe UI"),
                    FontSize = 14.0 + (1.0 - ht) * 2.5,
                    Foreground = new SolidColorBrush(Color.FromArgb((byte)((1.0 - ht) * 245), 255, 82, 128)),
                    Effect = new DropShadowEffect { Color = Color.FromRgb(255, 60, 110), BlurRadius = 6, ShadowDepth = 0, Opacity = 0.6 }
                };
                Canvas.SetLeft(hTb, cx + 14 + Math.Sin(ht * 6) * 3.5);
                Canvas.SetTop(hTb, drawY - 52 - ht * 10);
                Children.Add(hTb);
            }

            // DyberPet-style autonomous speech bubble above pet!
            if (_bubbleTimer > 0 && !string.IsNullOrEmpty(_bubbleText))
            {
                double alpha = Math.Min(1.0, _bubbleTimer * 2.0);
                bool dark = _themeMode != 0;
                var bBg = new SolidColorBrush(Color.FromArgb((byte)(alpha * 238), dark ? (byte)26 : (byte)255, dark ? (byte)30 : (byte)254, dark ? (byte)38 : (byte)252));
                var bRim = new SolidColorBrush(Color.FromArgb((byte)(alpha * 190), _themeMode == 2 ? (byte)212 : (dark ? (byte)95 : (byte)210), _themeMode == 2 ? (byte)22 : (dark ? (byte)106 : (byte)216), _themeMode == 2 ? (byte)43 : (dark ? (byte)125 : (byte)226)));
                var bFg = new SolidColorBrush(Color.FromArgb((byte)(alpha * 255), dark ? (byte)242 : (byte)30, dark ? (byte)245 : (byte)34, dark ? (byte)250 : (byte)42));

                var tb = new TextBlock
                {
                    Text = _bubbleText,
                    FontFamily = new FontFamily("Microsoft YaHei UI"),
                    FontSize = 10.5,
                    FontWeight = FontWeights.Medium,
                    Foreground = bFg
                };
                var bubble = new Border
                {
                    CornerRadius = new CornerRadius(9),
                    Background = bBg,
                    BorderBrush = bRim,
                    BorderThickness = new Thickness(1.0),
                    Padding = new Thickness(7, 2.5, 7, 2.5),
                    Child = tb,
                    IsHitTestVisible = false,
                    Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 6, ShadowDepth = 1, Opacity = 0.22 * alpha }
                };
                bubble.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double bw = bubble.DesiredSize.Width;
                double bx = Math.Max(2, Math.Min(w - bw - 2, cx - bw / 2.0));
                double byTop = Math.Max(0, drawY - 75);
                Canvas.SetLeft(bubble, bx);
                Canvas.SetTop(bubble, byTop);
                Children.Add(bubble);
            }
        }

        private void DrawSpritePet(double cx, double by, double breath, double dir, bool sleep, bool blink, bool run, bool sprint, Color aura)
        {
            bool isInjured = _save.InjuredSec > 0;
            string key = "idle";
            if (_isGrabbed) key = "grab";
            else if (_eatTimer > 0) key = "eat";
            else if (_pettedTimer > 0) key = "petted";
            else if (_alertTimer > 0) key = "alert";
            else if (isInjured) key = _sprites.ContainsKey("injured") ? "injured" : "sleep";
            else if (_idleActTimer > 0 && !string.IsNullOrEmpty(_idleActName) && _sprites.ContainsKey(_idleActName)) key = _idleActName;
            else if (sleep) key = "sleep";
            else if (run || sprint)
            {
                string[] runSeq = _sprites.ContainsKey("run3") && _sprites.ContainsKey("run4")
                    ? new[] { "run1", "run3", "run2", "run4" }
                    : new[] { "run1", "run2" };
                int frame = (int)(Math.Floor(_phase / 1.15)) % runSeq.Length;
                key = runSeq[frame];
            }
            else if (blink && _sprites.ContainsKey("blink")) key = "blink";

            System.Windows.Media.Imaging.BitmapImage bmp;
            if (!_sprites.TryGetValue(key, out bmp))
                if (!_sprites.TryGetValue("idle", out bmp)) return;

            double targetH = (key == "sleep") ? 42.0
                           : ((key == "petted" || key == "grab") ? 55.0
                           : ((key == "injured" || key == "stretch") ? 50.0
                           : ((key == "eat" || key == "alert" || key == "groom" || key == "yawn") ? 52.0
                           : ((run || sprint) ? 49.0 : 52.0))));
            double scaleY = 1.0 + (isInjured ? -0.02 + Math.Sin(_phase * 1.6) * 0.02
                                : (key == "stretch" ? -0.03 + Math.Sin(_phase * 1.5) * 0.03
                                : (key == "groom" ? Math.Sin(_phase * 3.8) * 0.035
                                : (key == "yawn" ? Math.Sin(_phase * 2.0) * 0.045
                                : (sleep ? breath * 0.035 : (key == "eat" ? Math.Sin(_phase * 2.2) * 0.04 : breath * 0.015))))));
            bool isRunKey = (key == "run1" || key == "run2" || key == "run3" || key == "run4");
            double scaleX = isRunKey ? (dir < 0 ? -1.0 : 1.0)
                          : (key == "stretch" ? 1.0 + Math.Max(0, Math.Sin(_phase * 1.5)) * 0.06 : 1.0);
            double drawW = targetH * (bmp.PixelWidth / (double)Math.Max(1, bmp.PixelHeight));

            var img = new Image
            {
                Source = bmp,
                Width = drawW,
                Height = targetH,
                Stretch = Stretch.Uniform,
                RenderTransformOrigin = new Point(0.5, _isGrabbed ? 0.15 : 1.0),
                Effect = new DropShadowEffect
                {
                    Color = isInjured ? Color.FromRgb(210, 45, 60) : (sprint ? aura : Colors.Black),
                    BlurRadius = isInjured ? 6 : (sprint ? 9 : 5),
                    ShadowDepth = (sprint || isInjured) ? 0 : 1.5,
                    Opacity = isInjured ? 0.35 : (sprint ? 0.55 : 0.25)
                }
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);

            var tg = new TransformGroup();
            tg.Children.Add(new ScaleTransform(scaleX, scaleY));
            if (_isGrabbed || Math.Abs(_swingDeg) > 0.3)
            {
                tg.Children.Add(new RotateTransform(_swingDeg));
            }
            else if (isInjured && _eatTimer <= 0 && _pettedTimer <= 0)
            {
                // Occasional gentle shiver while nursing injury
                double shiv = (Math.Sin(_phase * 0.4) > 0.7) ? Math.Sin(_phase * 18.0) * 2.0 : 0.0;
                tg.Children.Add(new RotateTransform(-4.0 + shiv));
            }
            else if (key == "idle")
            {
                tg.Children.Add(new RotateTransform(Math.Sin(_phase * 0.5) * 2.8));
            }
            img.RenderTransform = tg;

            Canvas.SetLeft(img, cx - drawW / 2.0);
            Canvas.SetTop(img, by - targetH + 4.0);
            Children.Add(img);
        }

        private void AddEllipse(double cx, double cy, double w, double h, Brush fill, Brush stroke = null, double strokeW = 0)
        {
            var e = new Ellipse { Width = w, Height = h, Fill = fill, Stroke = stroke, StrokeThickness = strokeW };
            Canvas.SetLeft(e, cx - w / 2.0);
            Canvas.SetTop(e, cy - h / 2.0);
            Children.Add(e);
        }

        private void AddPath(string geomData, double ox, double oy, Brush fill, Brush stroke = null, double strokeW = 0)
        {
            var p = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse(geomData),
                Fill = fill,
                Stroke = stroke,
                StrokeThickness = strokeW,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                RenderTransform = new TranslateTransform(ox, oy)
            };
            Children.Add(p);
        }

        private void DrawSparkleEye(double ex, double ey, double r, Color irisTop, Color irisBot, bool happy)
        {
            if (happy)
            {
                // Cute smiling arc ^
                AddPath(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "M {0:0.0},{1:0.0} Q {2:0.0},{3:0.0} {4:0.0},{1:0.0}", ex - r, ey + 0.8, ex, ey - r * 1.15, ex + r),
                    0, 0, null, new SolidColorBrush(irisTop), 1.8);
                return;
            }
            var g = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            g.GradientStops.Add(new GradientStop(irisTop, 0.0));
            g.GradientStops.Add(new GradientStop(irisBot, 1.0));
            AddEllipse(ex, ey, r * 2.0, r * 2.15, g);
            // Pupil depth
            AddEllipse(ex, ey - r * 0.08, r * 1.05, r * 1.15, new SolidColorBrush(Color.FromArgb(170, 14, 16, 22)));
            // Bright lower crescent glow
            AddEllipse(ex, ey + r * 0.45, r * 1.0, r * 0.48, new SolidColorBrush(Color.FromArgb(145, 255, 255, 255)));
            // Crisp dual anime highlights
            AddEllipse(ex - r * 0.36, ey - r * 0.40, r * 0.62, r * 0.62, Brushes.White);
            AddEllipse(ex + r * 0.34, ey + r * 0.25, r * 0.30, r * 0.30, new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)));
        }

        private void DrawCat(double cx, double by, double breath, double dir, bool sleep, bool blink, bool run, bool sprint, Color aura)
        {
            // Light theme -> plush charcoal cat; Dark theme -> creamy pearl white cat; Cyber -> jet black crimson-eyed cat
            bool isWhite = _themeMode == 1;
            bool isCyber = _themeMode == 2;

            var furGrad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            if (isWhite)
            {
                furGrad.GradientStops.Add(new GradientStop(Color.FromRgb(255, 254, 252), 0.0));
                furGrad.GradientStops.Add(new GradientStop(Color.FromRgb(234, 238, 246), 1.0));
            }
            else if (isCyber)
            {
                furGrad.GradientStops.Add(new GradientStop(Color.FromRgb(34, 32, 40), 0.0));
                furGrad.GradientStops.Add(new GradientStop(Color.FromRgb(16, 15, 20), 1.0));
            }
            else
            {
                furGrad.GradientStops.Add(new GradientStop(Color.FromRgb(54, 58, 70), 0.0));
                furGrad.GradientStops.Add(new GradientStop(Color.FromRgb(28, 30, 38), 1.0));
            }

            var outlineB = new SolidColorBrush(isWhite ? Color.FromRgb(162, 172, 190) : (isCyber ? Color.FromRgb(212, 22, 43) : Color.FromRgb(18, 20, 26)));
            var earPink = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            earPink.GradientStops.Add(new GradientStop(isCyber ? Color.FromRgb(228, 38, 66) : Color.FromRgb(255, 175, 194), 0));
            earPink.GradientStops.Add(new GradientStop(isCyber ? Color.FromRgb(145, 14, 34) : Color.FromRgb(245, 132, 160), 1));

            // Plush curved tail behind body
            double wag = Math.Sin(_phase * (sprint ? 1.8 : 1.0)) * (sprint ? 7.5 : 4.5);
            var tailPath = new System.Windows.Shapes.Path
            {
                Stroke = furGrad, StrokeThickness = 5.5, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                Data = new PathGeometry(new[] { new PathFigure(new Point(cx - dir * 13, by - 5), new PathSegment[] {
                    new BezierSegment(new Point(cx - dir * 27, by - 8), new Point(cx - dir * 28 + wag * 0.5, by - 25), new Point(cx - dir * 20 + wag, by - 28), true)
                }, false) })
            };
            Children.Add(tailPath);

            double hy = by - 14.5 + breath * 0.65;
            double twitch = (!sleep && Math.Sin(_phase * 0.65) > 0.92) ? 1.6 : 0;

            // Soft rounded ears (Bezier)
            AddPath(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "M -15,-7 Q -18,-23 {0:0.0},-23 Q -5,-22 -4,-12 Z", -14.0 + twitch * 0.4), cx, hy, furGrad, outlineB, 1.2);
            AddPath("M 15,-7 Q 18,-23 14,-23 Q 5,-22 4,-12 Z", cx, hy, furGrad, outlineB, 1.2);
            // Inner ear blush
            AddPath(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "M -13,-9 Q -15,-19 {0:0.0},-19 Q -7,-18 -6.5,-11 Z", -12.5 + twitch * 0.4), cx, hy, earPink);
            AddPath("M 13,-9 Q 15,-19 12.5,-19 Q 7,-18 6.5,-11 Z", cx, hy, earPink);

            // Chubby mochi-shaped cat face (wider lower cheeks!)
            AddPath(
                "M -18.5,1 C -19.5,-9 -11,-15 0,-15 C 11,-15 19.5,-9 18.5,1 C 18,9.5 11.5,13.5 0,13.5 C -11.5,13.5 -18,9.5 -18.5,1 Z",
                cx, hy, furGrad, outlineB, 1.25);

            // Subtle forehead crown sheen
            AddEllipse(cx, hy - 10.5, 12, 3.2, new SolidColorBrush(Color.FromArgb(isWhite ? (byte)180 : (byte)36, 255, 255, 255)));

            // Cute rosy blush cheeks
            var blushB = new SolidColorBrush(Color.FromArgb(isWhite ? (byte)110 : (byte)95, 255, 120, 152));
            AddEllipse(cx - 11.2, hy + 3.2, 5.2, 2.8, blushB);
            AddEllipse(cx + 11.2, hy + 3.2, 5.2, 2.8, blushB);

            // Eyes
            double ey = hy - 0.8;
            if (sleep || blink)
            {
                var lidB = new SolidColorBrush(isWhite ? Color.FromRgb(75, 84, 102) : Color.FromRgb(200, 208, 220));
                AddPath("M -10,0 Q -7.2,2.6 -4.4,0", cx, ey, null, lidB, 1.7);
                AddPath("M 4.4,0 Q 7.2,2.6 10,0", cx, ey, null, lidB, 1.7);
            }
            else
            {
                Color iTop = sprint ? aura : (isCyber ? Color.FromRgb(185, 16, 40) : (isWhite ? Color.FromRgb(10, 110, 230) : Color.FromRgb(215, 138, 20)));
                Color iBot = sprint ? Color.FromRgb((byte)Math.Min(255, aura.R + 70), (byte)Math.Min(255, aura.G + 70), (byte)Math.Min(255, aura.B + 70))
                    : (isCyber ? Color.FromRgb(255, 72, 96) : (isWhite ? Color.FromRgb(90, 198, 255) : Color.FromRgb(255, 224, 102)));
                DrawSparkleEye(cx - 7.2, ey, sprint ? 3.5 : 3.2, iTop, iBot, _heartTimer > 0.3);
                DrawSparkleEye(cx + 7.2, ey, sprint ? 3.5 : 3.2, iTop, iBot, _heartTimer > 0.3);
            }

            // Tiny triangular pink nose + delicate ω cat mouth
            AddPath("M -1.8,2.2 L 1.8,2.2 L 0,4.0 Z", cx, hy, earPink);
            var mouthB = new SolidColorBrush(isWhite ? Color.FromRgb(110, 118, 132) : Color.FromRgb(210, 215, 224));
            AddPath("M -3.5,5.0 Q -1.8,7.0 0,4.8 Q 1.8,7.0 3.5,5.0", cx, hy, null, mouthB, 1.2);

            // Delicate whiskers
            var whB = new SolidColorBrush(Color.FromArgb(140, isWhite ? (byte)130 : (byte)220, isWhite ? (byte)138 : (byte)225, isWhite ? (byte)150 : (byte)235));
            Children.Add(new Line { X1 = cx - 15, Y1 = hy + 1.5, X2 = cx - 22, Y2 = hy + 0.5, Stroke = whB, StrokeThickness = 1.0, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            Children.Add(new Line { X1 = cx - 15, Y1 = hy + 4.2, X2 = cx - 21.5, Y2 = hy + 5.0, Stroke = whB, StrokeThickness = 1.0, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            Children.Add(new Line { X1 = cx + 15, Y1 = hy + 1.5, X2 = cx + 22, Y2 = hy + 0.5, Stroke = whB, StrokeThickness = 1.0, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });
            Children.Add(new Line { X1 = cx + 15, Y1 = hy + 4.2, X2 = cx + 21.5, Y2 = hy + 5.0, Stroke = whB, StrokeThickness = 1.0, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round });

            // Plump paws resting on capsule edge with tiny pink toe beans!
            double pL = (run || sprint) ? Math.Sin(_phase) * 2.4 : 0;
            double pR = (run || sprint) ? -Math.Sin(_phase) * 2.4 : 0;
            AddEllipse(cx - 10.5, by - 1.2 + pL, 9.5, 6.4, furGrad, outlineB, 1.15);
            AddEllipse(cx + 10.5, by - 1.2 + pR, 9.5, 6.4, furGrad, outlineB, 1.15);
            AddEllipse(cx - 10.5, by - 0.5 + pL, 3.6, 2.2, earPink);
            AddEllipse(cx + 10.5, by - 0.5 + pR, 3.6, 2.2, earPink);
        }

        private void DrawSlime(double cx, double by, double breath, double dir, bool sleep, bool blink, bool run, bool sprint, Color aura)
        {
            // Jewel-like Liquid Glass Slime droplet
            Color coreC = sprint ? aura
                : (_themeMode == 2 ? Color.FromRgb(220, 28, 56)
                : (_proxyDominant ? Color.FromRgb(18, 138, 255) : Color.FromRgb(42, 206, 152)));

            double squash = (run || sprint) ? Math.Sin(_phase * 1.4) * (sprint ? 4.2 : 2.2) : breath * 1.6;
            double sw = 38.0 + squash;
            double sh = 29.0 - squash * 0.7;
            double bottomY = by + 1.0;
            double topY = bottomY - sh;

            // Multi-stop radial glass gradient
            var glassFill = new RadialGradientBrush
            {
                GradientOrigin = new Point(0.36, 0.25),
                Center = new Point(0.5, 0.55),
                RadiusX = 0.65,
                RadiusY = 0.65
            };
            glassFill.GradientStops.Add(new GradientStop(Color.FromArgb(230, (byte)Math.Min(255, coreC.R + 120), (byte)Math.Min(255, coreC.G + 120), (byte)Math.Min(255, coreC.B + 120)), 0.0));
            glassFill.GradientStops.Add(new GradientStop(Color.FromArgb(215, coreC.R, coreC.G, coreC.B), 0.68));
            glassFill.GradientStops.Add(new GradientStop(Color.FromArgb(235, (byte)(coreC.R * 0.62), (byte)(coreC.G * 0.62), (byte)(coreC.B * 0.72)), 1.0));

            var rimB = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            rimB.GradientStops.Add(new GradientStop(Color.FromArgb(245, 255, 255, 255), 0));
            rimB.GradientStops.Add(new GradientStop(Color.FromArgb(140, coreC.R, coreC.G, coreC.B), 1));

            // Organic jelly drop silhouette (flat cushioned bottom, plump rounded dome)
            double hw = sw / 2.0;
            string slimeGeom = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "M {0:0.0},{1:0.0} C {2:0.0},{1:0.0} {3:0.0},{4:0.0} {3:0.0},{5:0.0} C {3:0.0},{6:0.0} {7:0.0},{7:0.0} 0,{8:0.0} C {9:0.0},{7:0.0} {10:0.0},{6:0.0} {10:0.0},{5:0.0} C {10:0.0},{4:0.0} {11:0.0},{1:0.0} {0:0.0},{1:0.0} Z",
                0.0, bottomY,
                hw * 0.92, hw, bottomY - sh * 0.14, bottomY - sh * 0.36,
                topY + sh * 0.08, topY, topY,
                -hw * 0.55, -hw, -hw * 0.92);
            // Use clean symmetric mochi dome path
            var dome = new System.Windows.Shapes.Path
            {
                Fill = glassFill,
                Stroke = rimB,
                StrokeThickness = 1.35,
                Effect = new DropShadowEffect { Color = coreC, BlurRadius = sprint ? 12 : 7, ShadowDepth = 0, Opacity = sprint ? 0.85 : 0.45 },
                Data = Geometry.Parse(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "M {0:0.0},{1:0.0} C {0:0.0},{2:0.0} {3:0.0},{4:0.0} 0,{4:0.0} C {5:0.0},{4:0.0} {6:0.0},{2:0.0} {6:0.0},{1:0.0} C {6:0.0},{7:0.0} {8:0.0},{9:0.0} 0,{9:0.0} C {10:0.0},{9:0.0} {0:0.0},{7:0.0} {0:0.0},{1:0.0} Z",
                    -hw, bottomY - sh * 0.25,
                    topY + sh * 0.08, -hw * 0.62, topY,
                    hw * 0.62, hw,
                    bottomY + 1.0, hw * 0.72, bottomY + 1.0,
                    -hw * 0.72)),
                RenderTransform = new TranslateTransform(cx, 0)
            };
            Children.Add(dome);

            // Bottom internal caustic glow (refraction!)
            AddEllipse(cx, bottomY - 4.0, sw * 0.56, 4.5, new SolidColorBrush(Color.FromArgb(95, 255, 255, 255)));

            // Curved glossy specular highlight arc on upper-left
            AddPath(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "M {0:0.0},{1:0.0} Q {2:0.0},{3:0.0} {4:0.0},{5:0.0}", -hw * 0.52, topY + sh * 0.34, -hw * 0.34, topY + sh * 0.14, -hw * 0.08, topY + sh * 0.16),
                cx, 0, null, new SolidColorBrush(Color.FromArgb(205, 255, 255, 255)), 2.8);
            AddEllipse(cx - hw * 0.58, topY + sh * 0.48, 2.6, 2.6, new SolidColorBrush(Color.FromArgb(180, 255, 255, 255)));

            double cy = bottomY - sh * 0.44;
            // Cute pink blush
            AddEllipse(cx - 9.8, cy + 3.2, 5.0, 2.6, new SolidColorBrush(Color.FromArgb(125, 255, 115, 155)));
            AddEllipse(cx + 9.8, cy + 3.2, 5.0, 2.6, new SolidColorBrush(Color.FromArgb(125, 255, 115, 155)));

            // Expressive eyes & sweet smile
            double ox = dir * (sprint ? 2.4 : 0.8);
            if (sleep || blink)
            {
                var lid = new SolidColorBrush(Color.FromRgb(24, 30, 44));
                AddPath("M -8.2,0 Q -5.8,2.4 -3.4,0", cx + ox, cy, null, lid, 1.7);
                AddPath("M 3.4,0 Q 5.8,2.4 8.2,0", cx + ox, cy, null, lid, 1.7);
            }
            else
            {
                DrawSparkleEye(cx - 6.0 + ox, cy - 0.5, 2.9, Color.FromRgb(20, 28, 46), Color.FromRgb(42, 62, 102), _heartTimer > 0.3);
                DrawSparkleEye(cx + 6.0 + ox, cy - 0.5, 2.9, Color.FromRgb(20, 28, 46), Color.FromRgb(42, 62, 102), _heartTimer > 0.3);
            }
            AddPath("M -2.6,3.2 Q 0,5.4 2.6,3.2", cx + ox, cy, null, new SolidColorBrush(Color.FromRgb(24, 32, 48)), 1.3);
        }

        private void DrawShiba(double cx, double by, double breath, double dir, bool sleep, bool blink, bool run, bool sprint, Color aura)
        {
            var furGrad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            furGrad.GradientStops.Add(new GradientStop(Color.FromRgb(244, 170, 84), 0.0));
            furGrad.GradientStops.Add(new GradientStop(Color.FromRgb(220, 134, 52), 1.0));

            var creamGrad = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            creamGrad.GradientStops.Add(new GradientStop(Color.FromRgb(255, 250, 238), 0.0));
            creamGrad.GradientStops.Add(new GradientStop(Color.FromRgb(246, 234, 210), 1.0));

            var outlineB = new SolidColorBrush(Color.FromRgb(138, 78, 30));
            var darkB = new SolidColorBrush(Color.FromRgb(34, 28, 25));
            var redCollar = new SolidColorBrush(Color.FromRgb(218, 36, 56));
            var goldBell = new SolidColorBrush(Color.FromRgb(255, 208, 64));
            var tongueB = new SolidColorBrush(Color.FromRgb(255, 118, 146));

            // Fluffy curled wagging Shiba tail behind body
            double wag = Math.Sin(_phase * (sprint ? 2.4 : 1.3)) * (sprint ? 6.0 : 3.5);
            var tail = new System.Windows.Shapes.Path
            {
                Stroke = furGrad, StrokeThickness = 6.2, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                Data = new PathGeometry(new[] { new PathFigure(new Point(cx - dir * 13, by - 6), new PathSegment[] {
                    new BezierSegment(new Point(cx - dir * 27, by - 12), new Point(cx - dir * 24 + wag, by - 28), new Point(cx - dir * 14 + wag, by - 25), true)
                }, false) })
            };
            Children.Add(tail);

            double hy = by - 15.0 + breath * 0.55;

            // Soft rounded triangular Shiba ears
            AddPath("M -15,-7 Q -18,-23 -13,-23 Q -5,-22 -4,-12 Z", cx, hy, furGrad, outlineB, 1.2);
            AddPath("M 15,-7 Q 18,-23 13,-23 Q 5,-22 4,-12 Z", cx, hy, furGrad, outlineB, 1.2);
            AddPath("M -13,-9 Q -15,-19 -12,-19 Q -7,-18 -6.5,-11 Z", cx, hy, creamGrad);
            AddPath("M 13,-9 Q 15,-19 12,-19 Q 7,-18 6.5,-11 Z", cx, hy, creamGrad);

            // Chubby Shiba mochi head
            AddPath(
                "M -19.5,1.5 C -20.5,-9 -11.5,-15 0,-15 C 11.5,-15 20.5,-9 19.5,1.5 C 19,10 12,14 0,14 C -12,14 -19,10 -19.5,1.5 Z",
                cx, hy, furGrad, outlineB, 1.25);

            // Iconic cream M-pattern cheeks & muzzle!
            AddPath(
                "M -17.5,2 C -15,-4.5 -8.5,-5.5 -2,-2 Q 0,-0.5 2,-2 C 8.5,-5.5 15,-4.5 17.5,2 C 16.5,9.5 10.5,13 0,13 C -10.5,13 -16.5,9.5 -17.5,2 Z",
                cx, hy, creamGrad);

            // Iconic Shiba cream eyebrow dots
            AddEllipse(cx - 6.8, hy - 6.8, 3.8, 2.5, creamGrad);
            AddEllipse(cx + 6.8, hy - 6.8, 3.8, 2.5, creamGrad);

            // Rosy cheeks
            var blushB = new SolidColorBrush(Color.FromArgb(95, 255, 118, 136));
            AddEllipse(cx - 12.2, hy + 4.0, 5.2, 2.6, blushB);
            AddEllipse(cx + 12.2, hy + 4.0, 5.2, 2.6, blushB);

            // Eyes
            double ey = hy - 1.2;
            if (sleep || blink)
            {
                AddPath("M -9.8,0 Q -7.0,2.5 -4.2,0", cx, ey, null, darkB, 1.7);
                AddPath("M 4.2,0 Q 7.0,2.5 9.8,0", cx, ey, null, darkB, 1.7);
            }
            else
            {
                DrawSparkleEye(cx - 7.0, ey, 2.9, Color.FromRgb(40, 28, 22), Color.FromRgb(82, 56, 40), _heartTimer > 0.3);
                DrawSparkleEye(cx + 7.0, ey, 2.9, Color.FromRgb(40, 28, 22), Color.FromRgb(82, 56, 40), _heartTimer > 0.3);
            }

            // Cute dark nose + ω mouth + happy pink tongue
            AddEllipse(cx, hy + 2.2, 4.4, 3.0, darkB);
            AddEllipse(cx - 0.8, hy + 1.5, 1.2, 0.8, new SolidColorBrush(Color.FromArgb(180, 255, 255, 255)));
            if (run || sprint || _heartTimer > 0)
            {
                AddEllipse(cx, hy + 6.6, 4.4, 5.2, tongueB, outlineB, 0.8);
            }
            AddPath("M -3.8,5.2 Q -1.9,7.4 0,4.8 Q 1.9,7.4 3.8,5.2", cx, hy, null, darkB, 1.3);

            // Red Japanese Shiba collar + tiny gold bell on capsule rim!
            AddPath("M -12,12.2 Q 0,15.2 12,12.2", cx, hy, null, redCollar, 3.2);
            AddEllipse(cx, hy + 14.5, 5.4, 5.4, goldBell, outlineB, 0.9);
            AddEllipse(cx - 0.9, hy + 13.6, 1.5, 1.5, Brushes.White);

            // Plump cream paws resting on rim
            double pL = (run || sprint) ? Math.Sin(_phase) * 2.4 : 0;
            double pR = (run || sprint) ? -Math.Sin(_phase) * 2.4 : 0;
            AddEllipse(cx - 11.2, by - 1.2 + pL, 9.6, 6.4, creamGrad, outlineB, 1.15);
            AddEllipse(cx + 11.2, by - 1.2 + pR, 9.6, 6.4, creamGrad, outlineB, 1.15);
        }
    }

    internal sealed class GrabReturnWindow : Window
    {
        private enum Stage { Grabbed, Falling, HurtOnFloor, Recover, RunningBack, JumpPrep, JumpingBack }
        // 0 = Safe (lower 1/3), 1 = Hurt (middle 1/3), 2 = Injured (upper 1/3)

        private const double WinW = 190.0;
        private const double WinH = 124.0;
        private const double SpriteH = 56.0;

        private readonly Dictionary<string, System.Windows.Media.Imaging.BitmapImage> _sprites;
        private readonly Func<Point> _targetProvider;
        private readonly Action<int> _onReturned; // passes fallTier (0=Safe, 1=Hurt, 2=Injured)
        private readonly int _themeMode;

        // Reusable visual tree (ZERO per-frame allocations / VSync smooth!)
        private readonly Canvas _canvas;
        private readonly Ellipse _shadow;
        private readonly Image _spriteImg;
        private readonly ScaleTransform _scaleTx;
        private readonly RotateTransform _rotTx;
        private readonly TextBlock[] _stars = new TextBlock[3];
        private readonly Ellipse[] _dusts = new Ellipse[4];
        private readonly Border _bandageBadge;
        private readonly Border _bubbleBox;
        private readonly TextBlock _bubbleTb;

        private readonly Stopwatch _physSw = Stopwatch.StartNew();
        private readonly Random _rng = new Random();
        private IntPtr _hwnd;
        private double _dpi = 1.0;
        private double _winLeft, _winTop;

        private Stage _stage = Stage.Grabbed;
        private int _fallTier = 0; // 0=Safe, 1=Hurt, 2=Injured
        private string _curSpriteKey = "";
        private double _phase;
        private double _vx, _vy;
        private double _runSpeedCur;
        private double _dir = 1.0;
        private double _swingDeg;
        private double _stageTime;
        private double _jumpT;
        private Point _jumpStart, _jumpEnd;
        private Point _lastCursorScr;
        private string _bubbleText = "喵？！要被拎去哪呀~";
        private double _bubbleTimer = 3.0;
        private bool _renderingHooked;

        private static readonly string[] InjuredLines = new[] { "呜呜…摔伤了啦 QAQ（好感下降）", "好痛…腿摔崴了，呜呜…" };
        private static readonly string[] HurtLines = new[] { "哎哟！摔疼了喵 ★", "呜…摔得屁股好麻 QAQ" };
        private static readonly string[] SafeLines = new[] { "轻轻松松，安全着陆~ 🐾", "稳稳落地！不痛~" };

        public GrabReturnWindow(
            Dictionary<string, System.Windows.Media.Imaging.BitmapImage> sprites,
            Point initialScreenPt,
            int themeMode,
            Func<Point> targetProvider,
            Action<int> onReturned)
        {
            _sprites = sprites;
            _themeMode = themeMode;
            _targetProvider = targetProvider;
            _onReturned = onReturned;

            Title = "桌宠互动";
            Width = WinW;
            Height = WinH;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;

            _canvas = new Canvas { Width = WinW, Height = WinH, Background = Brushes.Transparent, IsHitTestVisible = false };

            _shadow = new Ellipse
            {
                Width = 44, Height = 6.5,
                Fill = new SolidColorBrush(Color.FromArgb(65, 0, 0, 0)),
                Visibility = Visibility.Collapsed
            };
            Canvas.SetLeft(_shadow, WinW / 2.0 - 22);
            Canvas.SetTop(_shadow, WinH - 15);
            _canvas.Children.Add(_shadow);

            for (int i = 0; i < 4; i++)
            {
                _dusts[i] = new Ellipse
                {
                    Width = 9.5 - (i % 2) * 2.5,
                    Height = 6.5 - (i % 2) * 1.5,
                    Fill = new SolidColorBrush(Color.FromArgb(185, 235, 238, 244)),
                    Visibility = Visibility.Collapsed
                };
                _canvas.Children.Add(_dusts[i]);
            }

            _scaleTx = new ScaleTransform(1.0, 1.0);
            _rotTx = new RotateTransform(0.0);
            var tg = new TransformGroup();
            tg.Children.Add(_scaleTx);
            tg.Children.Add(_rotTx);

            _spriteImg = new Image
            {
                Height = SpriteH,
                Stretch = Stretch.Uniform,
                RenderTransformOrigin = new Point(0.5, 0.15),
                RenderTransform = tg
            };
            RenderOptions.SetBitmapScalingMode(_spriteImg, BitmapScalingMode.HighQuality);
            _canvas.Children.Add(_spriteImg);

            // Pre-build bandage red-cross badge for Injured tier (tier == 2)
            _bandageBadge = new Border
            {
                Width = 17, Height = 12,
                CornerRadius = new CornerRadius(4),
                Background = new SolidColorBrush(Color.FromRgb(255, 250, 245)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(220, 62, 72)),
                BorderThickness = new Thickness(1.0),
                RenderTransform = new RotateTransform(-14),
                Child = new TextBlock
                {
                    Text = "✚",
                    FontSize = 8.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(Color.FromRgb(225, 38, 52)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                },
                Visibility = Visibility.Collapsed
            };
            _canvas.Children.Add(_bandageBadge);

            string[] glyphs = new[] { "★", "✦", "★" };
            Color[] sCols = new[] { Color.FromRgb(255, 214, 51), Color.FromRgb(255, 168, 42), Color.FromRgb(255, 236, 120) };
            for (int i = 0; i < 3; i++)
            {
                _stars[i] = new TextBlock
                {
                    Text = glyphs[i],
                    FontFamily = new FontFamily("Segoe UI Symbol, Segoe UI"),
                    FontSize = i == 1 ? 10.5 : 12.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(sCols[i]),
                    Visibility = Visibility.Collapsed
                };
                _canvas.Children.Add(_stars[i]);
            }

            bool dark = _themeMode != 0;
            _bubbleTb = new TextBlock
            {
                Text = _bubbleText,
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                FontSize = 10.5,
                Foreground = new SolidColorBrush(dark ? Color.FromRgb(242, 245, 250) : Color.FromRgb(30, 34, 42))
            };
            _bubbleBox = new Border
            {
                CornerRadius = new CornerRadius(9),
                Background = new SolidColorBrush(Color.FromArgb(238, dark ? (byte)26 : (byte)255, dark ? (byte)30 : (byte)254, dark ? (byte)38 : (byte)252)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(185, dark ? (byte)95 : (byte)205, dark ? (byte)106 : (byte)212, dark ? (byte)125 : (byte)224)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(7, 2.5, 7, 2.5),
                Child = _bubbleTb
            };
            _canvas.Children.Add(_bubbleBox);

            Content = _canvas;

            _winLeft = initialScreenPt.X - WinW / 2.0;
            _winTop = initialScreenPt.Y - 48.0;
            Left = _winLeft;
            Top = _winTop;
            _lastCursorScr = initialScreenPt;

            SourceInitialized += (s, e) =>
            {
                _hwnd = new WindowInteropHelper(this).Handle;
                int ex = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE);
                NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE, ex | NativeMethods.WS_EX_TOOLWINDOW);
                var src = PresentationSource.FromVisual(this);
                if (src != null && src.CompositionTarget != null)
                    _dpi = src.CompositionTarget.TransformToDevice.M11;
            };

            UpdateVisuals();
            CompositionTarget.Rendering += OnRenderFrame;
            _renderingHooked = true;
        }

        private void MoveWindowFast(double dipX, double dipY)
        {
            _winLeft = dipX;
            _winTop = dipY;
            if (_hwnd != IntPtr.Zero)
            {
                int px = (int)Math.Round(dipX * _dpi);
                int py = (int)Math.Round(dipY * _dpi);
                NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, px, py, 0, 0,
                    NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            }
            else
            {
                Left = dipX;
                Top = dipY;
            }
        }

        private void OnRenderFrame(object sender, EventArgs e)
        {
            double dt = _physSw.Elapsed.TotalSeconds;
            if (dt < 0.002) return;
            if (dt > 0.05) dt = 0.05;
            _physSw.Restart();
            Step(dt);
        }

        private void SetBubble(string text, double sec)
        {
            _bubbleText = text;
            _bubbleTimer = sec;
            _bubbleTb.Text = text;
            _bubbleBox.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double bw = _bubbleBox.DesiredSize.Width;
            Canvas.SetLeft(_bubbleBox, Math.Max(2, Math.Min(WinW - bw - 2, WinW / 2.0 - bw / 2.0)));
            Canvas.SetTop(_bubbleBox, Math.Max(2, WinH - 12.0 - SpriteH - 34));
        }

        private void Step(double dt)
        {
            double phaseSpd = _stage == Stage.RunningBack ? (_fallTier == 2 ? 6.2 : 13.5) : (_stage == Stage.HurtOnFloor ? 9.0 : 4.5);
            _phase += dt * phaseSpd;
            _stageTime += dt;
            if (_bubbleTimer > 0) _bubbleTimer = Math.Max(0, _bubbleTimer - dt);

            if (_stage == Stage.Grabbed)
            {
                var cur = WinForms.Cursor.Position;
                double sx = cur.X / _dpi;
                double sy = cur.Y / _dpi;
                double dx = sx - _lastCursorScr.X;
                double dy = sy - _lastCursorScr.Y;

                _vx = _vx * 0.55 + (dx / dt) * 0.45;
                _vy = _vy * 0.55 + (dy / dt) * 0.45;
                double targetSwing = Math.Max(-22.0, Math.Min(22.0, -dx * 1.4));
                _swingDeg += (targetSwing - _swingDeg) * Math.Min(1.0, dt * 18.0);

                MoveWindowFast(sx - WinW / 2.0, sy - 48.0);
                _lastCursorScr = new Point(sx, sy);

                if ((WinForms.Control.MouseButtons & WinForms.MouseButtons.Left) == 0)
                {
                    // Classify 3 fall tiers strictly by screen vertical zone (top / mid / bottom third)!
                    Rect wa = SystemParameters.WorkArea;
                    double relY = (sy - wa.Top) / Math.Max(1.0, wa.Height);
                    if (relY < 0.333) _fallTier = 2;       // Upper 1/3 -> Injured!
                    else if (relY < 0.667) _fallTier = 1;  // Middle 1/3 -> Hurt!
                    else _fallTier = 0;                    // Lower 1/3 -> Safe!

                    _stage = Stage.Falling;
                    _stageTime = 0;
                    _vx = Math.Max(-540, Math.Min(540, _vx * 0.40));
                    _vy = Math.Max(-420, Math.Min(380, _vy * 0.40));
                    SetBubble(_fallTier == 2 ? "太高啦！！救命喵！！" : (_fallTier == 1 ? "哇啊！掉下来啦~" : "跳下去咯~"), 2.0);
                }
            }
            else if (_stage == Stage.Falling)
            {
                Rect wa = SystemParameters.WorkArea;
                double floorY = wa.Bottom - WinH + 10.0;
                double minX = wa.Left - 36.0;
                double maxX = wa.Right - WinW + 36.0;

                _vy += 1620.0 * dt;
                double nx = _winLeft + _vx * dt;
                double ny = _winTop + _vy * dt;
                _swingDeg = Math.Sin(_stageTime * 14.0) * Math.Min(16.0, 5.0 + Math.Abs(_vy) * 0.015);

                if (nx < minX) { nx = minX; _vx = Math.Abs(_vx) * 0.55; }
                else if (nx > maxX) { nx = maxX; _vx = -Math.Abs(_vx) * 0.55; }
                if (ny < wa.Top) { ny = wa.Top; _vy = Math.Abs(_vy) * 0.35; }

                if (ny >= floorY)
                {
                    // Splat straight onto the ground — NO four-legged bouncing!
                    ny = floorY;
                    _vy = 0; _vx = 0; _swingDeg = 0;
                    _stage = Stage.HurtOnFloor;
                    _stageTime = 0;
                    if (_fallTier == 2) SetBubble(InjuredLines[_rng.Next(InjuredLines.Length)], 2.1);
                    else if (_fallTier == 1) SetBubble(HurtLines[_rng.Next(HurtLines.Length)], 1.6);
                    else SetBubble(SafeLines[_rng.Next(SafeLines.Length)], 1.2);
                }
                MoveWindowFast(nx, ny);
            }
            else if (_stage == Stage.HurtOnFloor)
            {
                double dur = _fallTier == 2 ? 1.85 : (_fallTier == 1 ? 1.25 : 0.28);
                if (_stageTime >= dur)
                {
                    _stage = _fallTier == 0 ? Stage.RunningBack : Stage.Recover;
                    _stageTime = 0;
                    if (_fallTier == 2) SetBubble("一瘸一拐…好痛痛…", 2.6);
                    else if (_fallTier == 1) SetBubble("揉揉屁股…快跑回去！", 1.8);
                    else _runSpeedCur = 120.0;
                }
            }
            else if (_stage == Stage.Recover)
            {
                double dur = _fallTier == 2 ? 0.45 : 0.30;
                if (_stageTime >= dur)
                {
                    _stage = Stage.RunningBack;
                    _stageTime = 0;
                    _runSpeedCur = _fallTier == 2 ? 45.0 : 80.0;
                }
            }
            else if (_stage == Stage.RunningBack)
            {
                Point target = _targetProvider();
                double curCx = _winLeft + WinW / 2.0;
                double diffX = target.X - curCx;
                double absDiff = Math.Abs(diffX);
                if (absDiff <= 14.0)
                {
                    _stage = Stage.JumpPrep;
                    _stageTime = 0;
                    _dir = diffX >= 0 ? 1.0 : -1.0;
                }
                else
                {
                    _dir = diffX > 0 ? 1.0 : -1.0;
                    if (_fallTier == 2)
                    {
                        // Natural 3-legged limping gait: careful step forward (limp1), then wincing pause (limp2)
                        double cycle = (_phase % (Math.PI * 2.0)) / (Math.PI * 2.0);
                        double limpSpd = cycle < 0.55
                            ? (26.0 + 150.0 * Math.Sin((cycle / 0.55) * Math.PI))
                            : 14.0;
                        double stepX = Math.Min(absDiff, limpSpd * dt);
                        MoveWindowFast(_winLeft + _dir * stepX, _winTop);
                    }
                    else
                    {
                        double targetSpd = absDiff < 95.0 ? Math.Max(140.0, absDiff * 3.8) : 390.0;
                        _runSpeedCur += (targetSpd - _runSpeedCur) * Math.Min(1.0, dt * 8.5);
                        double stepX = Math.Min(absDiff, _runSpeedCur * dt);
                        MoveWindowFast(_winLeft + _dir * stepX, _winTop);
                    }
                }
            }
            else if (_stage == Stage.JumpPrep)
            {
                double prepDur = _fallTier == 2 ? 0.26 : 0.14;
                if (_stageTime >= prepDur)
                {
                    Point target = _targetProvider();
                    _stage = Stage.JumpingBack;
                    _stageTime = 0;
                    _jumpT = 0.0;
                    _jumpStart = new Point(_winLeft, _winTop);
                    _jumpEnd = new Point(target.X - WinW / 2.0, target.Y - (WinH - 12.0));
                    SetBubble(_fallTier == 2 ? "好痛…勉强跳上去…" : "起跳！", 1.2);
                }
            }
            else if (_stage == Stage.JumpingBack)
            {
                Point target = _targetProvider();
                _jumpEnd = new Point(target.X - WinW / 2.0, target.Y - (WinH - 12.0));
                double jumpDur = _fallTier == 2 ? 0.58 : 0.44;
                _jumpT += dt / jumpDur;
                if (_jumpT >= 1.0)
                {
                    int tier = _fallTier;
                    UnhookAndClose();
                    if (_onReturned != null) _onReturned(tier);
                    return;
                }
                double t = _jumpT;
                double ease = t < 0.5 ? (4 * t * t * t) : (1 - Math.Pow(-2 * t + 2, 3) / 2.0);
                double arcHeight = _fallTier == 2
                    ? Math.Max(26.0, Math.Abs(_jumpStart.Y - _jumpEnd.Y) * 0.18 + 22.0)
                    : Math.Max(46.0, Math.Abs(_jumpStart.Y - _jumpEnd.Y) * 0.28 + 40.0);
                double nx = _jumpStart.X + (_jumpEnd.X - _jumpStart.X) * ease;
                double ny = _jumpStart.Y + (_jumpEnd.Y - _jumpStart.Y) * ease - Math.Sin(t * Math.PI) * arcHeight;
                MoveWindowFast(nx, ny);
            }

            UpdateVisuals();
        }

        private void UpdateVisuals()
        {
            if (_sprites == null || _sprites.Count == 0) return;

            string key = "idle";
            if (_stage == Stage.Grabbed) key = "grab";
            else if (_stage == Stage.Falling) key = _sprites.ContainsKey("fall") ? "fall" : "alert";
            else if (_stage == Stage.HurtOnFloor) key = _fallTier == 0 ? "idle" : (_sprites.ContainsKey("hurt") ? "hurt" : "sleep");
            else if (_stage == Stage.Recover) key = _fallTier == 2 && _sprites.ContainsKey("limp2") ? "limp2" : "alert";
            else if (_stage == Stage.JumpPrep) key = _fallTier == 2 && _sprites.ContainsKey("limp2") ? "limp2" : (_sprites.ContainsKey("stretch") ? "stretch" : "idle");
            else if (_stage == Stage.JumpingBack) key = _fallTier == 2 ? (_sprites.ContainsKey("limp_jump") ? "limp_jump" : "run1") : (_sprites.ContainsKey("run3") ? "run3" : "run2");
            else if (_stage == Stage.RunningBack)
            {
                if (_fallTier == 2)
                {
                    // Consistent side-view 3-legged limping cycle: limp1 (stepping) -> limp2 (wincing pause)
                    double cycle = (_phase % (Math.PI * 2.0)) / (Math.PI * 2.0);
                    string limpStep = _sprites.ContainsKey("limp1") ? "limp1" : "run1";
                    string limpPause = _sprites.ContainsKey("limp2") ? "limp2" : "injured";
                    key = cycle < 0.55 ? limpStep : limpPause;
                }
                else
                {
                    string[] runSeq = _sprites.ContainsKey("run3") && _sprites.ContainsKey("run4")
                        ? new[] { "run1", "run3", "run2", "run4" }
                        : new[] { "run1", "run2" };
                    int f = (int)(Math.Floor(_phase / 1.15)) % runSeq.Length;
                    key = runSeq[f];
                }
            }

            double h = (key == "sleep" || key == "hurt") ? 46.0 : SpriteH;
            if (key != _curSpriteKey)
            {
                System.Windows.Media.Imaging.BitmapImage bmp;
                if (!_sprites.TryGetValue(key, out bmp))
                    if (!_sprites.TryGetValue("idle", out bmp)) return;
                _curSpriteKey = key;
                _spriteImg.Source = bmp;
                _spriteImg.Height = h;
                double w = h * (bmp.PixelWidth / (double)Math.Max(1, bmp.PixelHeight));
                _spriteImg.Width = w;
                _spriteImg.RenderTransformOrigin = new Point(0.5, _stage == Stage.Grabbed ? 0.15 : 1.0);
                Canvas.SetLeft(_spriteImg, WinW / 2.0 - w / 2.0);
            }

            bool onGround = (_stage == Stage.HurtOnFloor || _stage == Stage.Recover || _stage == Stage.RunningBack || _stage == Stage.JumpPrep);
            _shadow.Visibility = onGround ? Visibility.Visible : Visibility.Collapsed;

            bool isDirectional = (key == "run1" || key == "run2" || key == "run3" || key == "run4" || key == "stretch" || key == "limp1" || key == "limp2" || key == "limp_jump");
            double sx = isDirectional ? (_dir < 0 ? -1.0 : 1.0)
                      : (key == "fall" ? (_vx < -20.0 ? -1.0 : 1.0) : 1.0);
            double sy = 1.0;
            double rot = 0.0;
            double shakeX = 0.0;
            double hop = 0.0;

            if (_stage == Stage.Grabbed)
            {
                rot = _swingDeg;
            }
            else if (_stage == Stage.Falling)
            {
                double stretch = Math.Min(0.16, Math.Abs(_vy) / 3600.0);
                sy = 1.0 + stretch;
                sx *= (1.0 - stretch * 0.5);
                rot = _swingDeg;
            }
            else if (_stage == Stage.HurtOnFloor)
            {
                double t = _stageTime;
                if (_fallTier == 0)
                {
                    // Safe gentle landing cushion
                    double cush = Math.Exp(-t * 14.0) * 0.12;
                    sy = 1.0 - cush;
                    sx *= (1.0 + cush * 0.6);
                }
                else
                {
                    double mult = _fallTier == 2 ? 1.25 : 0.90;
                    double splat = Math.Exp(-t * 8.5) * Math.Cos(t * 20.0) * 0.34 * mult;
                    sy = Math.Max(0.56, 1.0 - Math.Max(0, splat) - Math.Exp(-t * 2.4) * 0.09);
                    sx *= (1.0 + Math.Max(0, splat) * 0.85 + Math.Exp(-t * 2.4) * 0.07);
                    double shiverAmp = Math.Max(0, 1.0 - t / (_fallTier == 2 ? 1.65 : 1.10));
                    shakeX = Math.Sin(t * 58.0) * (_fallTier == 2 ? 4.2 : 2.8) * shiverAmp;
                    rot = Math.Sin(t * 32.0) * (_fallTier == 2 ? 6.0 : 4.0) * shiverAmp;
                }
            }
            else if (_stage == Stage.Recover)
            {
                double dur = _fallTier == 2 ? 0.45 : 0.30;
                double p = Math.Min(1.0, _stageTime / dur);
                double spring = Math.Sin(p * Math.PI) * (_fallTier == 2 ? 0.06 : 0.12);
                sy = 1.0 + spring;
                hop = -Math.Sin(p * Math.PI) * (_fallTier == 2 ? 2.0 : 5.0);
                if (_fallTier == 2) rot = _dir * 8.0;
            }
            else if (_stage == Stage.RunningBack)
            {
                if (_fallTier == 2)
                {
                    // Natural 3-legged limping rhythm: gentle hop during step, slight wincing dip during pause
                    double cycle = (_phase % (Math.PI * 2.0)) / (Math.PI * 2.0);
                    if (cycle < 0.55)
                    {
                        double sp = Math.Sin((cycle / 0.55) * Math.PI);
                        hop = -sp * 4.2;
                        sy = 1.0 + sp * 0.03;
                        rot = _dir * (-3.5 * sp);
                    }
                    else
                    {
                        double wp = Math.Sin(((cycle - 0.55) / 0.45) * Math.PI);
                        sy = 1.0 - wp * 0.065;
                        rot = _dir * (5.5 * wp);
                    }
                }
                else
                {
                    double spdNorm = Math.Min(1.0, _runSpeedCur / 360.0);
                    double bounce = Math.Sin(_phase * 2.0) * 0.05 * spdNorm;
                    sy = 1.0 + bounce;
                    sx *= (1.0 - bounce * 0.4);
                    rot = _dir * (4.0 + Math.Sin(_phase) * 2.8) * spdNorm;
                    hop = -Math.Abs(Math.Sin(_phase)) * 4.5 * spdNorm;
                }
            }
            else if (_stage == Stage.JumpPrep)
            {
                double prepDur = _fallTier == 2 ? 0.26 : 0.14;
                double p = Math.Min(1.0, _stageTime / prepDur);
                sy = 1.0 - p * (_fallTier == 2 ? 0.16 : 0.22);
                sx *= (1.0 + p * 0.16);
            }
            else if (_stage == Stage.JumpingBack)
            {
                double stretch = Math.Sin(_jumpT * Math.PI) * (_fallTier == 2 ? 0.07 : 0.14);
                sy = 1.0 + stretch;
                sx *= (1.0 - stretch * 0.4);
                rot = (0.5 - _jumpT) * (_fallTier == 2 ? -16.0 : -32.0) * _dir;
            }

            _scaleTx.ScaleX = sx;
            _scaleTx.ScaleY = sy;
            _rotTx.Angle = rot;

            double baseY = WinH - 12.0;
            Canvas.SetLeft(_spriteImg, WinW / 2.0 - _spriteImg.Width / 2.0 + shakeX);
            Canvas.SetTop(_spriteImg, baseY - h + hop);

            // Show bandage badge once injured on floor and throughout limping back!
            if (_fallTier == 2 && _stage != Stage.Grabbed && _stage != Stage.Falling)
            {
                _bandageBadge.Visibility = Visibility.Visible;
                Canvas.SetLeft(_bandageBadge, WinW / 2.0 + 10 + shakeX);
                Canvas.SetTop(_bandageBadge, baseY - h + hop + 4);
            }
            else
            {
                _bandageBadge.Visibility = Visibility.Collapsed;
            }

            // Orbiting dizzy stars for Hurt (tier 1) and Injured (tier 2)
            double starDur = _fallTier == 2 ? 1.78 : 1.18;
            if (_stage == Stage.HurtOnFloor && _fallTier > 0 && _stageTime < starDur)
            {
                double fade = _stageTime > (starDur - 0.28) ? Math.Max(0, (starDur - _stageTime) / 0.28) : Math.Min(1.0, _stageTime * 6.0);
                double orbitCx = WinW / 2.0 + shakeX;
                double orbitCy = baseY - h - 4.0;
                double spin = _fallTier == 2 ? 7.4 : 5.4;
                for (int i = 0; i < 3; i++)
                {
                    double ang = _stageTime * spin + i * (Math.PI * 2.0 / 3.0);
                    double ox = Math.Cos(ang) * 24.0;
                    double oy = Math.Sin(ang) * 6.5;
                    _stars[i].Visibility = Visibility.Visible;
                    _stars[i].Opacity = fade * (0.65 + 0.35 * ((Math.Sin(ang) + 1.0) * 0.5));
                    Canvas.SetLeft(_stars[i], orbitCx + ox - 5.0);
                    Canvas.SetTop(_stars[i], orbitCy + oy - 6.0);
                }
            }
            else
            {
                for (int i = 0; i < 3; i++) _stars[i].Visibility = Visibility.Collapsed;
            }

            // Impact dust puffs (tier 1 & tier 2)
            if (_stage == Stage.HurtOnFloor && _fallTier > 0 && _stageTime < 0.58)
            {
                double dp = _stageTime / 0.58;
                double easeOut = 1.0 - Math.Pow(1.0 - dp, 3);
                double mult = _fallTier == 2 ? 1.35 : 0.90;
                for (int i = 0; i < 4; i++)
                {
                    double side = (i < 2) ? -1.0 : 1.0;
                    double spread = ((i % 2 == 0) ? 34.0 : 20.0) * mult;
                    double lift = ((i % 2 == 0) ? 12.0 : 20.0) * mult;
                    _dusts[i].Visibility = Visibility.Visible;
                    _dusts[i].Opacity = Math.Max(0, (1.0 - dp) * 0.85);
                    Canvas.SetLeft(_dusts[i], WinW / 2.0 + side * (12.0 + spread * easeOut) - 4.0);
                    Canvas.SetTop(_dusts[i], baseY - 6.0 - lift * Math.Sin(dp * Math.PI * 0.75));
                }
            }
            else
            {
                for (int i = 0; i < 4; i++) _dusts[i].Visibility = Visibility.Collapsed;
            }

            if (_bubbleTimer > 0 && !string.IsNullOrEmpty(_bubbleText))
            {
                _bubbleBox.Visibility = Visibility.Visible;
                _bubbleBox.Opacity = Math.Min(1.0, _bubbleTimer * 2.2);
                if (double.IsNaN(Canvas.GetLeft(_bubbleBox))) SetBubble(_bubbleText, _bubbleTimer);
            }
            else
            {
                _bubbleBox.Visibility = Visibility.Collapsed;
            }
        }

        private void UnhookAndClose()
        {
            if (_renderingHooked)
            {
                CompositionTarget.Rendering -= OnRenderFrame;
                _renderingHooked = false;
            }
            try { Close(); } catch { }
        }

        protected override void OnClosed(EventArgs e)
        {
            if (_renderingHooked)
            {
                CompositionTarget.Rendering -= OnRenderFrame;
                _renderingHooked = false;
            }
            base.OnClosed(e);
        }
    }

    internal sealed class SpeedWidgetWindow : Window
    {
        private const string AutoRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AutoRunValueName = "NetSpeedWidget";
        private const double ShadowPad = 12.0;
        private const double PetHeadroom = 76.0;

        private double PetPad { get { return _settings.PetEnabled ? PetHeadroom : 0.0; } }

        private readonly WidgetSettings _settings;
        private readonly PetSaveData _petSave = PetSaveData.Load();
        private GrabReturnWindow _grabWin;
        private bool _hadProxyBefore;
        private DateTime _lastAutoBubble = DateTime.MinValue;
        private readonly SpeedMonitorEngine _engine = new SpeedMonitorEngine();
        private SpeedSnapshot _snap = new SpeedSnapshot();
        private ProxySpeedTestResult _lastTestResult;
        private SpeedTestDialog _speedTestDlg;

        private readonly DispatcherTimer _timer;
        private readonly DispatcherTimer _petTimer;
        private readonly Stopwatch _petSw = Stopwatch.StartNew();
        private readonly WinForms.NotifyIcon _tray;
        private readonly WinForms.ContextMenuStrip _menu;

        private WinForms.ToolStripMenuItem _miHorizontal;
        private WinForms.ToolStripMenuItem _miVertical;
        private WinForms.ToolStripMenuItem _miLightTheme;
        private WinForms.ToolStripMenuItem _miDarkTheme;
        private WinForms.ToolStripMenuItem _miCyberTheme;
        private WinForms.ToolStripMenuItem _miPetEnabled;
        private WinForms.ToolStripMenuItem _miPetStatus;
        private WinForms.ToolStripMenuItem _miPetFeed;
        private WinForms.ToolStripMenuItem _miPetMenu;
        private WinForms.ToolStripMenuItem _miPetCalico;
        private WinForms.ToolStripMenuItem _miPetCat;
        private WinForms.ToolStripMenuItem _miPetSlime;
        private WinForms.ToolStripMenuItem _miPetShiba;
        private WinForms.ToolStripMenuItem _miShowUpload;
        private WinForms.ToolStripMenuItem _miTopMost;
        private WinForms.ToolStripMenuItem _miLocked;
        private WinForms.ToolStripMenuItem _miAutoStart;
        private WinForms.ToolStripMenuItem _miToggleVisible;
        private WinForms.ToolStripMenuItem _miModeInfo;
        private readonly List<WinForms.ToolStripMenuItem> _opacityItems = new List<WinForms.ToolStripMenuItem>();
        private readonly List<WinForms.ToolStripMenuItem> _fontScaleItems = new List<WinForms.ToolStripMenuItem>();

        private IntPtr _hwnd;
        private bool _resizing;
        private bool _dragging;
        private bool _isHovered;
        private int _tickCount;
        private DateTime _lastClickTime = DateTime.MinValue;

        // Real-time sparkline history buffers (24 samples)
        private const int SparkCount = 24;
        private readonly double[] _directHist = new double[SparkCount];
        private readonly double[] _proxyHist = new double[SparkCount];
        private int _histIdx;

        // WPF Visual elements (DirectWrite crisp vector UI!)
        private readonly Grid _windowRoot;
        private readonly CapsulePetView _petView;
        private readonly Border _pillBorder;
        private readonly DropShadowEffect _shadow;
        private readonly Grid _rootLayer;
        private readonly Grid _sparkLayer;
        private readonly System.Windows.Shapes.Path _directWaveFill, _directWaveLine;
        private readonly System.Windows.Shapes.Path _proxyWaveFill, _proxyWaveLine;
        private readonly Border _topGloss;
        private readonly Grid _contentHost;

        // Horizontal controls
        private Grid _hGrid;
        private Ellipse _hDirectDot, _hProxyDot;
        private DropShadowEffect _hDirectGlow, _hProxyGlow;
        private TextBlock _hDirectLabel, _hDirectSpeed, _hProxyLabel, _hProxySpeed;
        private System.Windows.Documents.Run _hDirectNum, _hDirectUnit, _hProxyNum, _hProxyUnit;
        private TextBlock _hDirectUp, _hProxyUp;
        private Border _hDivider;

        // Vertical controls
        private Grid _vGrid;
        private Ellipse _vDirectDot, _vProxyDot;
        private DropShadowEffect _vDirectGlow, _vProxyGlow;
        private TextBlock _vDirectLabel, _vDirectSpeed, _vProxyLabel, _vProxySpeed;
        private System.Windows.Documents.Run _vDirectNum, _vDirectUnit, _vProxyNum, _vProxyUnit;
        private TextBlock _vUpText, _vModeText;
        private Border _vDivider;

        private readonly ToolTip _wpfTip;

        public SpeedWidgetWindow()
        {
            _settings = WidgetSettings.Load();

            Title = "网速悬浮条";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            ResizeMode = ResizeMode.CanResize;
            Topmost = _settings.TopMost;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;

            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);

            _shadow = new DropShadowEffect
            {
                Color = Color.FromRgb(22, 14, 28),
                Direction = 270,
                ShadowDepth = 3,
                BlurRadius = 14,
                Opacity = 0.22
            };

            _contentHost = new Grid { ClipToBounds = true };

            // Sparkline background layer (left = direct, right = proxy)
            _directWaveFill = new System.Windows.Shapes.Path { IsHitTestVisible = false };
            _directWaveLine = new System.Windows.Shapes.Path { StrokeThickness = 1.2, IsHitTestVisible = false };
            _proxyWaveFill = new System.Windows.Shapes.Path { IsHitTestVisible = false };
            _proxyWaveLine = new System.Windows.Shapes.Path { StrokeThickness = 1.2, IsHitTestVisible = false };

            _sparkLayer = new Grid { IsHitTestVisible = false, ClipToBounds = true };
            _sparkLayer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _sparkLayer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var leftSpark = new Grid();
            leftSpark.Children.Add(_directWaveFill);
            leftSpark.Children.Add(_directWaveLine);
            Grid.SetColumn(leftSpark, 0);
            var rightSpark = new Grid();
            rightSpark.Children.Add(_proxyWaveFill);
            rightSpark.Children.Add(_proxyWaveLine);
            Grid.SetColumn(rightSpark, 1);
            _sparkLayer.Children.Add(leftSpark);
            _sparkLayer.Children.Add(rightSpark);

            // Subtle top glass specular highlight line
            _topGloss = new Border
            {
                Height = 1.0,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(14, 0.5, 14, 0),
                IsHitTestVisible = false
            };

            _rootLayer = new Grid { ClipToBounds = true };
            _rootLayer.Children.Add(_sparkLayer);
            _rootLayer.Children.Add(_topGloss);
            _rootLayer.Children.Add(_contentHost);

            _pillBorder = new Border
            {
                Margin = new Thickness(ShadowPad),
                BorderThickness = new Thickness(1.15),
                Effect = _shadow,
                Child = _rootLayer,
                SnapsToDevicePixels = true
            };
            RenderOptions.SetClearTypeHint(_pillBorder, ClearTypeHint.Enabled);
            _pillBorder.MouseEnter += (s, e) => { _isHovered = true; UpdateVisualSizingAndTheme(); };
            _pillBorder.MouseLeave += (s, e) => { _isHovered = false; UpdateVisualSizingAndTheme(); };

            _wpfTip = new ToolTip { Placement = System.Windows.Controls.Primitives.PlacementMode.Mouse };
            _pillBorder.ToolTip = _wpfTip;

            _petView = new CapsulePetView(_petSave, () => UpdatePetTooltipAndMenu(), StartFullScreenPetGrab);
            _petView.LoadPack(_settings.PetPackId);
            _petView.VerticalAlignment = VerticalAlignment.Top;
            _petView.HorizontalAlignment = HorizontalAlignment.Stretch;
            UpdatePetTooltipAndMenu();

            _windowRoot = new Grid { Background = Brushes.Transparent, ClipToBounds = false };
            _windowRoot.Children.Add(_pillBorder);
            _windowRoot.Children.Add(_petView);
            Content = _windowRoot;

            BuildHorizontalVisual();
            BuildVerticalVisual();

            _menu = BuildContextMenu();

            _tray = new WinForms.NotifyIcon
            {
                Icon = CreateTrayIcon(),
                Text = "网速监控（国内直连 / 代理）",
                Visible = true
            };
            _tray.MouseDoubleClick += (s, e) => Dispatcher.BeginInvoke(new Action(ToggleVisibility));
            _tray.MouseUp += (s, e) =>
            {
                if (e.Button == WinForms.MouseButtons.Right)
                    Dispatcher.BeginInvoke(new Action(ShowContextMenuAtCursor));
            };

            _pillBorder.MouseLeftButtonDown += OnPillMouseLeftDown;
            _pillBorder.MouseRightButtonUp += (s, e) => { e.Handled = true; ShowContextMenuAtCursor(); };
            _pillBorder.MouseWheel += OnPillMouseWheel;
            SizeChanged += (s, e) => UpdateVisualSizingAndTheme();

            SourceInitialized += OnSourceInitialized;
            Loaded += (s, e) =>
            {
                ApplyLayoutSize();
                RestoreOrDefaultPosition();
                if (!_resizing) UpdateVisualSizingAndTheme();
                UpdateDisplayValues();
            };

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += OnSampleTick;
            _timer.Start();

            _petTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) }; // 60fps smooth pet animation
            _petTimer.Tick += (s, e) =>
            {
                if (_settings.PetEnabled && IsVisible && _grabWin == null)
                {
                    double dt = Math.Min(0.05, Math.Max(0.004, _petSw.Elapsed.TotalSeconds));
                    _petSw.Restart();
                    _petView.SetState(_settings.PetType, _settings.ThemeMode, _snap.DirectDownBps, _snap.ProxyDownBps, _speedTestDlg != null && _speedTestDlg.IsVisible);
                    _petView.Step(dt);
                }
                else
                {
                    _petSw.Restart();
                }
            };
            if (_settings.PetEnabled) _petTimer.Start();
        }

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            var helper = new WindowInteropHelper(this);
            _hwnd = helper.Handle;

            // Hide from Alt+Tab
            int ex = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE);
            NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE, ex | NativeMethods.WS_EX_TOOLWINDOW);

            var src = HwndSource.FromHwnd(_hwnd);
            if (src != null) src.AddHook(WndProc);
        }

        private double GetDpiScale()
        {
            var src = PresentationSource.FromVisual(this);
            if (src != null && src.CompositionTarget != null)
                return src.CompositionTarget.TransformToDevice.M11;
            return 1.0;
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == NativeMethods.WM_ENTERSIZEMOVE)
            {
                _resizing = true;
            }
            else if (msg == NativeMethods.WM_EXITSIZEMOVE)
            {
                _resizing = false;
                SaveCurrentCustomSize();
                ClampToScreen();
                _settings.Left = Left;
                _settings.Top = Top;
                _settings.Save();
            }
            else if (msg == NativeMethods.WM_NCHITTEST)
            {
                long lp = lParam.ToInt64();
                int sx = (short)(lp & 0xFFFF);
                int sy = (short)((lp >> 16) & 0xFFFF);

                Point pt = PointFromScreen(new Point(sx, sy));
                double petTop = PetPad;
                double px = ShadowPad;
                double py = ShadowPad + petTop;
                double pw = Math.Max(10, ActualWidth - ShadowPad * 2);
                double ph = Math.Max(10, ActualHeight - ShadowPad * 2 - petTop);

                // Allow clicking/interacting with the pet perched above the capsule
                if (_settings.PetEnabled && pt.X >= px && pt.X <= px + pw && pt.Y >= ShadowPad && pt.Y < py)
                {
                    handled = true;
                    return (IntPtr)NativeMethods.HTCLIENT;
                }

                if (pt.X < px || pt.X > px + pw || pt.Y < py || pt.Y > py + ph)
                {
                    handled = true;
                    return (IntPtr)NativeMethods.HTTRANSPARENT;
                }

                if (!_settings.Locked)
                {
                    const double gripX = 10.0;
                    const double gripY = 8.0;
                    const double corner = 13.0;
                    bool left = pt.X <= px + gripX;
                    bool right = pt.X >= px + pw - gripX;
                    bool top = pt.Y <= py + gripY;
                    bool bottom = pt.Y >= py + ph - gripY;

                    if (pt.X <= px + corner && pt.Y <= py + corner) { handled = true; return (IntPtr)NativeMethods.HTTOPLEFT; }
                    if (pt.X >= px + pw - corner && pt.Y <= py + corner) { handled = true; return (IntPtr)NativeMethods.HTTOPRIGHT; }
                    if (pt.X <= px + corner && pt.Y >= py + ph - corner) { handled = true; return (IntPtr)NativeMethods.HTBOTTOMLEFT; }
                    if (pt.X >= px + pw - corner && pt.Y >= py + ph - corner) { handled = true; return (IntPtr)NativeMethods.HTBOTTOMRIGHT; }
                    if (left) { handled = true; return (IntPtr)NativeMethods.HTLEFT; }
                    if (right) { handled = true; return (IntPtr)NativeMethods.HTRIGHT; }
                    if (top) { handled = true; return (IntPtr)NativeMethods.HTTOP; }
                    if (bottom) { handled = true; return (IntPtr)NativeMethods.HTBOTTOM; }
                }

                handled = true;
                return (IntPtr)NativeMethods.HTCLIENT;
            }
            return IntPtr.Zero;
        }

        private void BuildHorizontalVisual()
        {
            _hGrid = new Grid { VerticalAlignment = VerticalAlignment.Center };
            _hGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            _hGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _hGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // Left: Direct
            var leftStack = new StackPanel
            {
                Orientation = Orientation.Vertical,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var leftRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _hDirectGlow = new DropShadowEffect { Color = Color.FromRgb(52, 199, 89), ShadowDepth = 0, BlurRadius = 6, Opacity = 0.55 };
            _hDirectDot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Effect = _hDirectGlow };
            _hDirectLabel = new TextBlock
            {
                Text = "直连",
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                VerticalAlignment = VerticalAlignment.Center
            };
            _hDirectNum = new System.Windows.Documents.Run("0") { FontWeight = FontWeights.Bold };
            _hDirectUnit = new System.Windows.Documents.Run(" B/s") { FontWeight = FontWeights.Normal };
            _hDirectSpeed = new TextBlock
            {
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI"),
                VerticalAlignment = VerticalAlignment.Center
            };
            System.Windows.Documents.Typography.SetNumeralAlignment(_hDirectSpeed, FontNumeralAlignment.Tabular);
            _hDirectSpeed.Inlines.Add(_hDirectNum);
            _hDirectSpeed.Inlines.Add(_hDirectUnit);

            leftRow.Children.Add(_hDirectDot);
            leftRow.Children.Add(_hDirectLabel);
            leftRow.Children.Add(_hDirectSpeed);
            _hDirectUp = new TextBlock
            {
                Text = "↑ 0 B/s",
                FontFamily = new FontFamily("Segoe UI"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Visibility = Visibility.Collapsed
            };
            System.Windows.Documents.Typography.SetNumeralAlignment(_hDirectUp, FontNumeralAlignment.Tabular);
            leftStack.Children.Add(leftRow);
            leftStack.Children.Add(_hDirectUp);
            Grid.SetColumn(leftStack, 0);
            _hGrid.Children.Add(leftStack);

            // Center delicate divider
            _hDivider = new Border
            {
                Width = 1,
                Height = 20,
                VerticalAlignment = VerticalAlignment.Center,
                SnapsToDevicePixels = true
            };
            Grid.SetColumn(_hDivider, 1);
            _hGrid.Children.Add(_hDivider);

            // Right: Proxy
            var rightStack = new StackPanel
            {
                Orientation = Orientation.Vertical,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var rightRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _hProxyGlow = new DropShadowEffect { Color = Color.FromRgb(10, 132, 255), ShadowDepth = 0, BlurRadius = 6, Opacity = 0.65 };
            _hProxyDot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Effect = _hProxyGlow };
            _hProxyLabel = new TextBlock
            {
                Text = "代理",
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                VerticalAlignment = VerticalAlignment.Center
            };
            _hProxyNum = new System.Windows.Documents.Run("0") { FontWeight = FontWeights.Bold };
            _hProxyUnit = new System.Windows.Documents.Run(" B/s") { FontWeight = FontWeights.Normal };
            _hProxySpeed = new TextBlock
            {
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI"),
                VerticalAlignment = VerticalAlignment.Center
            };
            System.Windows.Documents.Typography.SetNumeralAlignment(_hProxySpeed, FontNumeralAlignment.Tabular);
            _hProxySpeed.Inlines.Add(_hProxyNum);
            _hProxySpeed.Inlines.Add(_hProxyUnit);

            rightRow.Children.Add(_hProxyDot);
            rightRow.Children.Add(_hProxyLabel);
            rightRow.Children.Add(_hProxySpeed);
            _hProxyUp = new TextBlock
            {
                Text = "↑ 0 B/s",
                FontFamily = new FontFamily("Segoe UI"),
                HorizontalAlignment = HorizontalAlignment.Center,
                Visibility = Visibility.Collapsed
            };
            System.Windows.Documents.Typography.SetNumeralAlignment(_hProxyUp, FontNumeralAlignment.Tabular);
            rightStack.Children.Add(rightRow);
            rightStack.Children.Add(_hProxyUp);
            Grid.SetColumn(rightStack, 2);
            _hGrid.Children.Add(rightStack);
        }

        private void BuildVerticalVisual()
        {
            _vGrid = new Grid { VerticalAlignment = VerticalAlignment.Center };
            var stack = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Center };

            // Row 1: Direct (left label, right aligned tabular speed)
            var r1 = new Grid();
            r1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            r1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var r1L = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _vDirectGlow = new DropShadowEffect { Color = Color.FromRgb(52, 199, 89), ShadowDepth = 0, BlurRadius = 5, Opacity = 0.55 };
            _vDirectDot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Effect = _vDirectGlow };
            _vDirectLabel = new TextBlock { Text = "国内直连", FontFamily = new FontFamily("Microsoft YaHei UI"), VerticalAlignment = VerticalAlignment.Center };
            r1L.Children.Add(_vDirectDot);
            r1L.Children.Add(_vDirectLabel);
            Grid.SetColumn(r1L, 0);

            _vDirectNum = new System.Windows.Documents.Run("0") { FontWeight = FontWeights.Bold };
            _vDirectUnit = new System.Windows.Documents.Run(" B/s") { FontWeight = FontWeights.Normal };
            _vDirectSpeed = new TextBlock
            {
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            System.Windows.Documents.Typography.SetNumeralAlignment(_vDirectSpeed, FontNumeralAlignment.Tabular);
            _vDirectSpeed.Inlines.Add(_vDirectNum);
            _vDirectSpeed.Inlines.Add(_vDirectUnit);
            Grid.SetColumn(_vDirectSpeed, 1);
            r1.Children.Add(r1L);
            r1.Children.Add(_vDirectSpeed);

            // Row 2: Proxy (left label, right aligned tabular speed)
            var r2 = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            r2.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            r2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var r2L = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            _vProxyGlow = new DropShadowEffect { Color = Color.FromRgb(10, 132, 255), ShadowDepth = 0, BlurRadius = 5, Opacity = 0.65 };
            _vProxyDot = new Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Effect = _vProxyGlow };
            _vProxyLabel = new TextBlock { Text = "代理加速", FontFamily = new FontFamily("Microsoft YaHei UI"), VerticalAlignment = VerticalAlignment.Center };
            r2L.Children.Add(_vProxyDot);
            r2L.Children.Add(_vProxyLabel);
            Grid.SetColumn(r2L, 0);

            _vProxyNum = new System.Windows.Documents.Run("0") { FontWeight = FontWeights.Bold };
            _vProxyUnit = new System.Windows.Documents.Run(" B/s") { FontWeight = FontWeights.Normal };
            _vProxySpeed = new TextBlock
            {
                FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI"),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            System.Windows.Documents.Typography.SetNumeralAlignment(_vProxySpeed, FontNumeralAlignment.Tabular);
            _vProxySpeed.Inlines.Add(_vProxyNum);
            _vProxySpeed.Inlines.Add(_vProxyUnit);
            Grid.SetColumn(_vProxySpeed, 1);
            r2.Children.Add(r2L);
            r2.Children.Add(_vProxySpeed);

            _vDivider = new Border { Height = 1, Margin = new Thickness(0, 5, 0, 4), SnapsToDevicePixels = true };
            _vUpText = new TextBlock { Text = "上传 ↑ 0 B/s", FontFamily = new FontFamily("Microsoft YaHei UI"), Visibility = Visibility.Collapsed };
            System.Windows.Documents.Typography.SetNumeralAlignment(_vUpText, FontNumeralAlignment.Tabular);
            _vModeText = new TextBlock
            {
                Text = "Clash 精准分流",
                FontFamily = new FontFamily("Microsoft YaHei UI"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 1, 0, 0)
            };

            stack.Children.Add(r1);
            stack.Children.Add(r2);
            stack.Children.Add(_vDivider);
            stack.Children.Add(_vUpText);
            stack.Children.Add(_vModeText);
            _vGrid.Children.Add(stack);
        }

        private void OnPillMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_settings.Locked || (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            double factor = e.Delta > 0 ? 1.06 : (1.0 / 1.06);
            double pad2 = ShadowPad * 2;
            double petH = PetPad;
            double curW = Math.Max(40, Width - pad2);
            double curH = Math.Max(20, Height - pad2 - petH);
            double newW = Math.Max(MinWidth - pad2, Math.Min(MaxWidth - pad2, Math.Round(curW * factor)));
            double newH = Math.Max(MinHeight - pad2 - petH, Math.Min(MaxHeight - pad2 - petH, Math.Round(curH * factor)));
            Width = newW + pad2;
            Height = newH + pad2 + petH;
            SaveCurrentCustomSize();
            ClampToScreen();
            _settings.Left = Left;
            _settings.Top = Top;
            _settings.Save();
            e.Handled = true;
        }

        private void OnPillMouseLeftDown(object sender, MouseButtonEventArgs e)
        {
            DateTime now = DateTime.UtcNow;
            if ((now - _lastClickTime).TotalMilliseconds <= 320)
            {
                _lastClickTime = DateTime.MinValue;
                SetLayout(!_settings.HorizontalLayout);
                return;
            }
            _lastClickTime = now;

            if (_settings.Locked) return;
            try
            {
                _dragging = true;
                DragMove();
            }
            catch { }
            finally
            {
                _dragging = false;
                ClampToScreen();
                _settings.Left = Left;
                _settings.Top = Top;
                _settings.Save();
                if (_settings.TopMost) EnsureTopMost();
            }
        }

        private void ShowContextMenuAtCursor()
        {
            SyncMenuChecks();
            if (_hwnd != IntPtr.Zero) NativeMethods.SetForegroundWindow(_hwnd);
            _menu.Show(WinForms.Cursor.Position);
        }

        private void SaveCurrentCustomSize()
        {
            double pw = Math.Max(60, ActualWidth - ShadowPad * 2);
            double ph = Math.Max(20, ActualHeight - ShadowPad * 2 - PetPad);
            if (_settings.HorizontalLayout) { _settings.HorizW = pw; _settings.HorizH = ph; }
            else { _settings.VertW = pw; _settings.VertH = ph; }
        }

        private void ResetDefaultSize()
        {
            if (_settings.HorizontalLayout) { _settings.HorizW = 0; _settings.HorizH = 0; }
            else { _settings.VertW = 0; _settings.VertH = 0; }
            ApplyLayoutSize();
            ClampToScreen();
            _settings.Left = Left;
            _settings.Top = Top;
            _settings.Save();
        }

        private void ApplyLayoutSize()
        {
            _contentHost.Children.Clear();
            _contentHost.Children.Add(_settings.HorizontalLayout ? (UIElement)_hGrid : _vGrid);

            double pad2 = ShadowPad * 2;
            double petH = PetPad;
            _pillBorder.Margin = new Thickness(ShadowPad, ShadowPad + petH, ShadowPad, ShadowPad);
            _petView.Visibility = _settings.PetEnabled ? Visibility.Visible : Visibility.Collapsed;
            _petView.Margin = new Thickness(ShadowPad, ShadowPad, ShadowPad, 0);

            if (_settings.HorizontalLayout)
            {
                double defW = 336, defH = _settings.ShowUpload ? 66 : 50;
                double minW = 148, minH = _settings.ShowUpload ? 36 : 26;
                double maxW = 980, maxH = 260;

                MinWidth = minW + pad2; MinHeight = minH + pad2 + petH;
                MaxWidth = maxW + pad2; MaxHeight = maxH + pad2 + petH;

                double pw = _settings.HorizW >= minW ? Math.Min(_settings.HorizW, maxW) : defW;
                double ph = _settings.HorizH >= minH ? Math.Min(_settings.HorizH, maxH) : defH;
                Width = pw + pad2;
                Height = ph + pad2 + petH;
            }
            else
            {
                double defW = 216, defH = _settings.ShowUpload ? 124 : 96;
                double minW = 112, minH = _settings.ShowUpload ? 62 : 48;
                double maxW = 680, maxH = 420;

                MinWidth = minW + pad2; MinHeight = minH + pad2 + petH;
                MaxWidth = maxW + pad2; MaxHeight = maxH + pad2 + petH;

                double pw = _settings.VertW >= minW ? Math.Min(_settings.VertW, maxW) : defW;
                double ph = _settings.VertH >= minH ? Math.Min(_settings.VertH, maxH) : defH;
                Width = pw + pad2;
                Height = ph + pad2 + petH;
            }
            if (!_resizing) UpdateVisualSizingAndTheme();
        }

        private void UpdateVisualSizingAndTheme()
        {
            double pw = Math.Max(40, (ActualWidth > 0 ? ActualWidth : Width) - ShadowPad * 2);
            double ph = Math.Max(20, (ActualHeight > 0 ? ActualHeight : Height) - ShadowPad * 2 - PetPad);
            if (_settings.PetEnabled)
            {
                _petView.Width = pw;
                _petView.SetState(_settings.PetType, _settings.ThemeMode, _snap.DirectDownBps, _snap.ProxyDownBps, _speedTestDlg != null && _speedTestDlg.IsVisible);
                _petView.Redraw();
            }

            double op = Math.Max(0.35, Math.Min(1.0, _settings.Opacity));
            int tm = _settings.ThemeMode; // 0=LightGlass, 1=DarkObsidian, 2=CyberCrimson
            bool dark = (tm != 0);

            // True full capsule semicircle radius in horizontal mode + rounded clip for sparklines!
            double radius = _settings.HorizontalLayout ? (ph / 2.0) : Math.Min(18.0, ph / 3.0);
            _pillBorder.CornerRadius = new CornerRadius(radius);
            _rootLayer.Clip = new RectangleGeometry(new Rect(0, 0, Math.Max(1, pw - 2), Math.Max(1, ph - 2)), Math.Max(0, radius - 1), Math.Max(0, radius - 1));

            byte bgTopA = (byte)Math.Round(255 * Math.Min(1.0, op + 0.04));
            byte bgBotA = (byte)Math.Round(255 * Math.Max(0.30, op - 0.03));

            var bgBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            var rimBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            var glossBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };

            if (tm == 0)
            {
                // Light Liquid Glass
                bgBrush.GradientStops.Add(new GradientStop(Color.FromArgb(bgTopA, 255, 253, 252), 0.0));
                bgBrush.GradientStops.Add(new GradientStop(Color.FromArgb(bgBotA, 241, 243, 247), 1.0));
                byte topRimA = (byte)Math.Min(255, Math.Round((_isHovered ? 255 : 230) * Math.Min(1.0, op + 0.12)));
                byte botRimA = (byte)Math.Min(255, Math.Round((_isHovered ? 190 : 120) * op));
                rimBrush.GradientStops.Add(new GradientStop(Color.FromArgb(topRimA, 255, 255, 255), 0.0));
                rimBrush.GradientStops.Add(new GradientStop(Color.FromArgb(botRimA, 198, 204, 214), 1.0));
                glossBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.0));
                glossBrush.GradientStops.Add(new GradientStop(Color.FromArgb(200, 255, 255, 255), 0.5));
                glossBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0));
                _shadow.Color = Color.FromRgb(18, 24, 38);
                _shadow.Opacity = (_isHovered ? 0.28 : 0.20) * op;
            }
            else if (tm == 1)
            {
                // Dark Obsidian Glass
                bgBrush.GradientStops.Add(new GradientStop(Color.FromArgb(bgTopA, 34, 38, 48), 0.0));
                bgBrush.GradientStops.Add(new GradientStop(Color.FromArgb(bgBotA, 17, 19, 25), 1.0));
                byte topRimA = (byte)Math.Min(255, Math.Round((_isHovered ? 135 : 88) * Math.Min(1.0, op + 0.15)));
                byte botRimA = (byte)Math.Min(255, Math.Round((_isHovered ? 55 : 26) * op));
                rimBrush.GradientStops.Add(new GradientStop(Color.FromArgb(topRimA, 255, 255, 255), 0.0));
                rimBrush.GradientStops.Add(new GradientStop(Color.FromArgb(botRimA, 255, 255, 255), 1.0));
                glossBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 0.0));
                glossBrush.GradientStops.Add(new GradientStop(Color.FromArgb(90, 255, 255, 255), 0.5));
                glossBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 255, 255), 1.0));
                _shadow.Color = Color.FromRgb(0, 0, 0);
                _shadow.Opacity = (_isHovered ? 0.44 : 0.34) * op;
            }
            else
            {
                // Cyber Crimson Noir
                bgBrush.GradientStops.Add(new GradientStop(Color.FromArgb(bgTopA, 22, 16, 20), 0.0));
                bgBrush.GradientStops.Add(new GradientStop(Color.FromArgb(bgBotA, 10, 10, 13), 1.0));
                byte topRimA = (byte)Math.Min(255, Math.Round((_isHovered ? 210 : 145) * Math.Min(1.0, op + 0.15)));
                rimBrush.GradientStops.Add(new GradientStop(Color.FromArgb(topRimA, 212, 22, 43), 0.0));
                rimBrush.GradientStops.Add(new GradientStop(Color.FromArgb(45, 255, 255, 255), 1.0));
                glossBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 212, 22, 43), 0.0));
                glossBrush.GradientStops.Add(new GradientStop(Color.FromArgb(140, 212, 22, 43), 0.5));
                glossBrush.GradientStops.Add(new GradientStop(Color.FromArgb(0, 212, 22, 43), 1.0));
                _shadow.Color = Color.FromRgb(18, 0, 4);
                _shadow.Opacity = (_isHovered ? 0.48 : 0.36) * op;
            }
            _pillBorder.Background = bgBrush;
            _pillBorder.BorderBrush = rimBrush;
            _topGloss.Background = glossBrush;

            var labelBrush = new SolidColorBrush(tm == 0 ? Color.FromRgb(106, 112, 122) : (tm == 1 ? Color.FromRgb(154, 164, 180) : Color.FromRgb(166, 158, 160)));
            var speedBrush = new SolidColorBrush(tm == 0 ? Color.FromRgb(22, 24, 29) : Color.FromRgb(245, 246, 250));
            var unitBrush = new SolidColorBrush(tm == 0 ? Color.FromRgb(126, 132, 142) : Color.FromRgb(142, 150, 165));
            var upBrush = new SolidColorBrush(tm == 0 ? Color.FromRgb(126, 130, 138) : Color.FromRgb(136, 144, 158));
            var divBrush = new SolidColorBrush(tm == 0
                ? Color.FromArgb((byte)Math.Round(155 * op), 205, 210, 218)
                : (tm == 1 ? Color.FromArgb((byte)Math.Round(65 * op), 255, 255, 255) : Color.FromArgb((byte)Math.Round(105 * op), 212, 22, 43)));

            Color directRgb = tm == 2 ? Color.FromRgb(56, 217, 150) : Color.FromRgb(48, 209, 88);
            Color proxyRgb = (_snap.Mode == SpeedSourceMode.ClashMihomoIpc || _snap.Mode == SpeedSourceMode.XrayStatsApi || _snap.Mode == SpeedSourceMode.TunAdapter)
                ? (tm == 2 ? Color.FromRgb(212, 22, 43) : Color.FromRgb(10, 132, 255))
                : (_snap.ProxyProcessRunning ? Color.FromRgb(245, 158, 11) : Color.FromRgb(156, 163, 175));

            var directDotBrush = new SolidColorBrush(directRgb);
            var proxyDotBrush = new SolidColorBrush(proxyRgb);
            _hDirectGlow.Color = _vDirectGlow.Color = directRgb;
            _hProxyGlow.Color = _vProxyGlow.Color = proxyRgb;

            // Update sparkline brushes (subtle behind text so legibility stays crisp)
            var dwFill = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            dwFill.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(dark ? 48 : 26), directRgb.R, directRgb.G, directRgb.B), 0.0));
            dwFill.GradientStops.Add(new GradientStop(Color.FromArgb(0, directRgb.R, directRgb.G, directRgb.B), 1.0));
            _directWaveFill.Fill = dwFill;
            _directWaveLine.Stroke = new SolidColorBrush(Color.FromArgb((byte)(dark ? 95 : 64), directRgb.R, directRgb.G, directRgb.B));

            var pwFill = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            pwFill.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(dark ? 54 : 30), proxyRgb.R, proxyRgb.G, proxyRgb.B), 0.0));
            pwFill.GradientStops.Add(new GradientStop(Color.FromArgb(0, proxyRgb.R, proxyRgb.G, proxyRgb.B), 1.0));
            _proxyWaveFill.Fill = pwFill;
            _proxyWaveLine.Stroke = new SolidColorBrush(Color.FromArgb((byte)(dark ? 105 : 70), proxyRgb.R, proxyRgb.G, proxyRgb.B));

            double fsMul = Math.Max(0.8, Math.Min(1.6, _settings.FontScale));

            if (_settings.HorizontalLayout)
            {
                // Responsive compact mode: hide Chinese labels when narrow so speed numbers stay huge & crisp!
                bool hideLabels = pw < 235;
                _hDirectLabel.Visibility = _hProxyLabel.Visibility = hideLabels ? Visibility.Collapsed : Visibility.Visible;

                double baseW = hideLabels ? 156.0 : 280.0;
                double baseH = _settings.ShowUpload ? 56.0 : 40.0;
                double fitZ = Math.Min(pw / baseW, ph / baseH);
                double z = Math.Max(0.45, Math.Min(3.2, fitZ * fsMul));
                // Hard vertical safety cap so text never clips top/bottom even at 130% FontScale
                double maxVertZ = ph / (_settings.ShowUpload ? 44.0 : 28.0);
                if (z > maxVertZ) z = maxVertZ;

                double padX = Math.Max(5, Math.Min(ph * 0.24, 12 * z));
                _hGrid.Margin = new Thickness(padX, 0, padX, 0);

                double dotSz = Math.Round(Math.Max(5.5, 8.5 * z), 1);
                double lblFs = Math.Max(9.0, Math.Round(13.5 * z, 1));
                double numFs = Math.Max(11.0, Math.Round(16.5 * z, 1));
                double unitFs = Math.Max(8.5, Math.Round(11.0 * z, 1));
                double upFs = Math.Max(7.5, Math.Round(10.0 * z, 1));
                double dGap = Math.Round(Math.Max(3.0, 5.0 * z), 1);
                double nGap = Math.Round(Math.Max(3.0, 5.0 * z), 1);

                _hDirectDot.Width = _hDirectDot.Height = dotSz;
                _hProxyDot.Width = _hProxyDot.Height = dotSz;
                _hDirectDot.Fill = directDotBrush;
                _hProxyDot.Fill = proxyDotBrush;
                _hDirectDot.Margin = _hProxyDot.Margin = new Thickness(0, 0, hideLabels ? dGap : 0, 0);

                _hDirectLabel.FontSize = _hProxyLabel.FontSize = lblFs;
                _hDirectLabel.Foreground = _hProxyLabel.Foreground = labelBrush;
                _hDirectLabel.Margin = _hProxyLabel.Margin = new Thickness(dGap, 0, nGap, 0);

                _hDirectNum.FontSize = _hProxyNum.FontSize = numFs;
                _hDirectUnit.FontSize = _hProxyUnit.FontSize = unitFs;
                _hDirectNum.Foreground = _snap.DirectDownBps > 2097152 ? directDotBrush : speedBrush;
                _hProxyNum.Foreground = _snap.ProxyDownBps > 2097152 ? proxyDotBrush : speedBrush;
                _hDirectUnit.Foreground = _hProxyUnit.Foreground = unitBrush;

                _hDirectUp.FontSize = _hProxyUp.FontSize = upFs;
                _hDirectUp.Foreground = _hProxyUp.Foreground = upBrush;
                _hDirectUp.Visibility = _hProxyUp.Visibility = _settings.ShowUpload ? Visibility.Visible : Visibility.Collapsed;

                _hDivider.Height = Math.Max(10, Math.Round(ph * 0.48));
                _hDivider.Background = divBrush;
            }
            else
            {
                bool compactW = pw < 175;
                bool hideFooter = ph < (_settings.ShowUpload ? 88 : 70);
                _vDirectLabel.Text = compactW ? "直连" : "国内直连";
                _vProxyLabel.Text = compactW ? "代理" : "代理加速";

                double baseW = compactW ? 150.0 : 198.0;
                double baseH = hideFooter ? 58.0 : (_settings.ShowUpload ? 114.0 : 88.0);
                double fitZ = Math.Min(pw / baseW, ph / baseH);
                double z = Math.Max(0.45, Math.Min(3.2, fitZ * fsMul));
                // Hard vertical safety cap so lines never clip top/bottom
                double maxVertZ = ph / (hideFooter ? 48.0 : (_settings.ShowUpload ? 98.0 : 76.0));
                if (z > maxVertZ) z = maxVertZ;

                double padX = Math.Round(Math.Max(6, 12 * z));
                double padY = Math.Round(Math.Max(3, 6 * z));
                _vGrid.Margin = new Thickness(padX, padY, padX, padY);

                double dotSz = Math.Round(Math.Max(5.5, 8.5 * z), 1);
                double lblFs = Math.Max(9.5, Math.Round(13.8 * z, 1));
                double numFs = Math.Max(11.0, Math.Round(17.0 * z, 1));
                double unitFs = Math.Max(8.5, Math.Round(11.8 * z, 1));
                double footFs = Math.Max(8.0, Math.Round(10.8 * z, 1));
                double dGap = Math.Round(Math.Max(3.0, 5.5 * z), 1);

                _vDirectDot.Width = _vDirectDot.Height = dotSz;
                _vProxyDot.Width = _vProxyDot.Height = dotSz;
                _vDirectDot.Fill = directDotBrush;
                _vProxyDot.Fill = proxyDotBrush;

                _vDirectLabel.FontSize = _vProxyLabel.FontSize = lblFs;
                _vDirectLabel.Foreground = _vProxyLabel.Foreground = labelBrush;
                _vDirectLabel.Margin = _vProxyLabel.Margin = new Thickness(dGap, 0, Math.Max(4, Math.Round(6 * z)), 0);

                _vDirectNum.FontSize = _vProxyNum.FontSize = numFs;
                _vDirectUnit.FontSize = _vProxyUnit.FontSize = unitFs;
                _vDirectNum.Foreground = _snap.DirectDownBps > 2097152 ? directDotBrush : speedBrush;
                _vProxyNum.Foreground = _snap.ProxyDownBps > 2097152 ? proxyDotBrush : speedBrush;
                _vDirectUnit.Foreground = _vProxyUnit.Foreground = unitBrush;

                double divGap = Math.Max(2.0, Math.Round(4 * z));
                _vDivider.Margin = new Thickness(0, divGap, 0, divGap);
                _vDivider.Background = divBrush;
                _vDivider.Visibility = hideFooter ? Visibility.Collapsed : Visibility.Visible;

                _vUpText.FontSize = footFs;
                _vUpText.Foreground = upBrush;
                _vUpText.Visibility = (!hideFooter && _settings.ShowUpload) ? Visibility.Visible : Visibility.Collapsed;

                _vModeText.FontSize = footFs;
                _vModeText.Foreground = upBrush;
                _vModeText.Visibility = hideFooter ? Visibility.Collapsed : Visibility.Visible;
            }
            UpdateSparklines();
        }

        private void UpdateSparklines()
        {
            double pw = Math.Max(40, (ActualWidth > 0 ? ActualWidth : Width) - ShadowPad * 2 - 2);
            double ph = Math.Max(20, (ActualHeight > 0 ? ActualHeight : Height) - ShadowPad * 2 - PetPad - 2);
            double halfW = pw / 2.0;
            BuildWaveGeometry(_directHist, halfW, ph, _directWaveFill, _directWaveLine);
            BuildWaveGeometry(_proxyHist, halfW, ph, _proxyWaveFill, _proxyWaveLine);
        }

        private void BuildWaveGeometry(double[] hist, double w, double h, System.Windows.Shapes.Path fillPath, System.Windows.Shapes.Path linePath)
        {
            double maxVal = 65536.0; // min floor 64 KB/s so tiny background noise stays calm
            for (int i = 0; i < SparkCount; i++)
                if (hist[i] > maxVal) maxVal = hist[i];

            bool anyActive = false;
            for (int i = 0; i < SparkCount; i++)
                if (hist[i] > 512) { anyActive = true; break; }

            if (!anyActive)
            {
                fillPath.Data = null;
                linePath.Data = null;
                return;
            }

            double maxH = h * 0.62;
            var lineFig = new PathFigure();
            var fillFig = new PathFigure { StartPoint = new Point(0, h), IsClosed = true };
            var lineSegs = new PathSegmentCollection();
            var fillSegs = new PathSegmentCollection();

            for (int i = 0; i < SparkCount; i++)
            {
                int idx = (_histIdx + i) % SparkCount;
                double x = (double)i / (SparkCount - 1) * w;
                double norm = Math.Min(1.0, Math.Sqrt(hist[idx] / maxVal));
                double y = h - 2 - norm * maxH;
                var pt = new Point(x, y);
                if (i == 0)
                {
                    lineFig.StartPoint = pt;
                    fillSegs.Add(new LineSegment(pt, true));
                }
                else
                {
                    lineSegs.Add(new LineSegment(pt, true));
                    fillSegs.Add(new LineSegment(pt, true));
                }
            }
            fillSegs.Add(new LineSegment(new Point(w, h), true));
            lineFig.Segments = lineSegs;
            fillFig.Segments = fillSegs;

            var lg = new PathGeometry(); lg.Figures.Add(lineFig);
            var fg = new PathGeometry(); fg.Figures.Add(fillFig);
            linePath.Data = lg;
            fillPath.Data = fg;
        }

        private static void SplitSpeed(double bps, bool shortUnit, out string num, out string unit)
        {
            if (bps < 1024) { num = string.Format("{0:0}", bps); unit = shortUnit ? "B" : " B/s"; return; }
            double kb = bps / 1024.0;
            if (kb < 1000) { num = kb < 10 ? string.Format("{0:0.0}", kb) : string.Format("{0:0}", kb); unit = shortUnit ? "K" : " KB/s"; return; }
            double mb = kb / 1024.0;
            num = mb < 100 ? string.Format("{0:0.0}", mb) : string.Format("{0:0}", mb);
            unit = shortUnit ? "M" : " MB/s";
        }

        private void UpdateDisplayValues()
        {
            // Push to sparkline ring buffer
            _directHist[_histIdx] = _snap.DirectDownBps;
            _proxyHist[_histIdx] = _snap.ProxyDownBps;
            _histIdx = (_histIdx + 1) % SparkCount;

            double curPw = Math.Max(40, (ActualWidth > 0 ? ActualWidth : Width) - ShadowPad * 2);
            bool useShortH = _settings.HorizontalLayout && curPw < 190;

            string dNum, dUnit, pNum, pUnit;
            SplitSpeed(_snap.DirectDownBps, false, out dNum, out dUnit);
            SplitSpeed(_snap.ProxyDownBps, false, out pNum, out pUnit);
            string directSpd = dNum + dUnit;
            string proxySpd = pNum + pUnit;

            string hdNum, hdUnit, hpNum, hpUnit;
            SplitSpeed(_snap.DirectDownBps, useShortH, out hdNum, out hdUnit);
            SplitSpeed(_snap.ProxyDownBps, useShortH, out hpNum, out hpUnit);

            _hDirectNum.Text = hdNum; _hDirectUnit.Text = hdUnit;
            _hProxyNum.Text = hpNum; _hProxyUnit.Text = hpUnit;
            _hDirectUp.Text = "↑ " + FormatSpeed(_snap.DirectUpBps);
            _hProxyUp.Text = "↑ " + FormatSpeed(_snap.ProxyUpBps);

            _vDirectNum.Text = dNum; _vDirectUnit.Text = dUnit;
            _vProxyNum.Text = pNum; _vProxyUnit.Text = pUnit;
            _vUpText.Text = "上传 ↑ " + FormatSpeed(_snap.TotalUpBps);

            string shortNode = string.IsNullOrEmpty(_snap.ActiveProxyNode) ? "" : (" · " + _snap.ActiveProxyNode);
            _vModeText.Text = _snap.Mode == SpeedSourceMode.ClashMihomoIpc ? ("Clash" + (shortNode.Length > 0 ? shortNode : " 精准分流")) :
                              (_snap.Mode == SpeedSourceMode.XrayStatsApi ? "Xray 精准分流" :
                              (_snap.Mode == SpeedSourceMode.TunAdapter ? "TUN 精准分流" :
                              (_snap.Mode == SpeedSourceMode.ProcessFallback ? "估算模式（右键刷新）" : "仅直连")));

            // Dynamic glow intensity based on live traffic
            _hDirectGlow.Opacity = _vDirectGlow.Opacity = _snap.DirectDownBps > 2048 ? 0.85 : 0.30;
            _hProxyGlow.Opacity = _vProxyGlow.Opacity = _snap.ProxyDownBps > 2048 ? 0.90 : 0.35;

            if (!_resizing) UpdateVisualSizingAndTheme();

            string trayText = string.Format("直连↓ {0}\n代理↓ {1}\n{2}",
                directSpd, proxySpd,
                _snap.Mode == SpeedSourceMode.ClashMihomoIpc ? "Clash 精准分流" :
                (_snap.Mode == SpeedSourceMode.XrayStatsApi ? "Xray 精准分流" :
                (_snap.Mode == SpeedSourceMode.TunAdapter ? "TUN 分流" :
                (_snap.Mode == SpeedSourceMode.ProcessFallback ? "估算模式" : "仅直连"))));
            if (trayText.Length > 63) trayText = trayText.Substring(0, 63);
            _tray.Text = trayText;

            string nodeLine = string.IsNullOrEmpty(_snap.ActiveProxyNode) ? "" : ("当前节点：" + _snap.ActiveProxyNode + "\n");
            string testLine = (_lastTestResult != null && _lastTestResult.Success)
                ? string.Format("上次测速：{0} ms · 峰值 {1}{2} ({3:HH:mm})\n",
                    _lastTestResult.LatencyMs > 0 ? _lastTestResult.LatencyMs.ToString() : "-",
                    FormatSpeed(_lastTestResult.PeakBps),
                    _lastTestResult.YouTubeKbps > 0 ? string.Format(" · YT {0:0} Kbps", _lastTestResult.YouTubeKbps) : "",
                    _lastTestResult.Timestamp)
                : "";
            _wpfTip.Content = string.Format(
                "国内直连：{0}  (累计 {1})\n" +
                "代理加速：{2}  (累计 {3})\n" +
                "总上传：{4}\n" +
                "{5}{6}" +
                "模式：{7}\n" +
                "左键拖动 | 拖边框调大小 | 双击切样式 | 右键菜单",
                directSpd, FormatBytes(_snap.SessionDirectDownBytes),
                proxySpd, FormatBytes(_snap.SessionProxyDownBytes),
                FormatSpeed(_snap.TotalUpBps),
                nodeLine,
                testLine,
                GetModeLabel(_snap.Mode));
        }

        private void RestoreOrDefaultPosition()
        {
            if (_settings.Left >= 0 && _settings.Top >= 0)
            {
                Left = _settings.Left;
                Top = _settings.Top;
                ClampToScreen();
            }
            else
            {
                ResetToBottomRight();
            }
        }

        private void ResetToBottomRight()
        {
            Rect wa = SystemParameters.WorkArea;
            Left = wa.Right - Width - 8;
            Top = wa.Bottom - Height - 4;
            _settings.Left = Left;
            _settings.Top = Top;
            _settings.Save();
        }

        private void ClampToScreen()
        {
            double vl = SystemParameters.VirtualScreenLeft - ShadowPad;
            double vt = SystemParameters.VirtualScreenTop - ShadowPad;
            double vr = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - Width + ShadowPad;
            double vb = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - Height + ShadowPad;
            Left = Math.Max(vl, Math.Min(Left, vr));
            Top = Math.Max(vt, Math.Min(Top, vb));
        }

        private WinForms.ContextMenuStrip BuildContextMenu()
        {
            var menu = new WinForms.ContextMenuStrip();

            _miModeInfo = new WinForms.ToolStripMenuItem("检测数据源中...") { Enabled = false };
            menu.Items.Add(_miModeInfo);
            menu.Items.Add(new WinForms.ToolStripMenuItem("⚡ 测代理网速（延迟 + 峰值带宽）", null, (s, e) => OpenProxySpeedTest()));
            menu.Items.Add(new WinForms.ToolStripSeparator());

            _miHorizontal = new WinForms.ToolStripMenuItem("横排胶囊样式（可拖到任务栏）", null, (s, e) => SetLayout(true));
            _miVertical = new WinForms.ToolStripMenuItem("竖排桌面卡片样式", null, (s, e) => SetLayout(false));
            menu.Items.Add(_miHorizontal);
            menu.Items.Add(_miVertical);

            var themeMenu = new WinForms.ToolStripMenuItem("外观主题");
            _miLightTheme = new WinForms.ToolStripMenuItem("浅色琉璃白（推荐）", null, (s, e) => SetTheme(0));
            _miDarkTheme = new WinForms.ToolStripMenuItem("深色黑曜石", null, (s, e) => SetTheme(1));
            _miCyberTheme = new WinForms.ToolStripMenuItem("赛博暗红黑", null, (s, e) => SetTheme(2));
            themeMenu.DropDownItems.Add(_miLightTheme);
            themeMenu.DropDownItems.Add(_miDarkTheme);
            themeMenu.DropDownItems.Add(_miCyberTheme);
            menu.Items.Add(themeMenu);

            _miPetMenu = new WinForms.ToolStripMenuItem("🐾 宠物模式");
            _miPetStatus = new WinForms.ToolStripMenuItem("Lv.1 · 饱食 85 · 心情 88") { Enabled = false };
            _miPetFeed = new WinForms.ToolStripMenuItem("🐟 喂小鱼干（剩余 5 条）", null, (s, e) => { _petView.FeedFish(); SyncMenuChecks(); });
            _miPetEnabled = new WinForms.ToolStripMenuItem("开启顶部桌宠", null, (s, e) => SetPetEnabled(!_settings.PetEnabled));
            _miPetCalico = new WinForms.ToolStripMenuItem("✨ 手绘三花萌猫（8 帧互动）", null, (s, e) => SetPetPack("calico"));
            _miPetCat = new WinForms.ToolStripMenuItem("🐱 矢量趴边小猫（随主题换毛）", null, (s, e) => SetPetType(0));
            _miPetSlime = new WinForms.ToolStripMenuItem("👻 矢量玻璃史莱姆", null, (s, e) => SetPetType(1));
            _miPetShiba = new WinForms.ToolStripMenuItem("🐶 矢量极简柴犬", null, (s, e) => SetPetType(2));
            RebuildPetSubMenu();
            menu.Items.Add(_miPetMenu);

            _miShowUpload = new WinForms.ToolStripMenuItem("同时显示上传速度", null, (s, e) =>
            {
                _settings.ShowUpload = !_settings.ShowUpload;
                _settings.Save();
                ApplyLayoutSize();
                ClampToScreen();
                SyncMenuChecks();
            });
            menu.Items.Add(_miShowUpload);

            menu.Items.Add(new WinForms.ToolStripSeparator());

            _miTopMost = new WinForms.ToolStripMenuItem("始终置顶（覆盖任务栏）", null, (s, e) =>
            {
                _settings.TopMost = !_settings.TopMost;
                Topmost = _settings.TopMost;
                _settings.Save();
                SyncMenuChecks();
            });
            menu.Items.Add(_miTopMost);

            _miLocked = new WinForms.ToolStripMenuItem("锁定位置与大小", null, (s, e) =>
            {
                _settings.Locked = !_settings.Locked;
                _settings.Save();
                SyncMenuChecks();
            });
            menu.Items.Add(_miLocked);

            var opMenu = new WinForms.ToolStripMenuItem("窗口透明度");
            double[] opacities = new[] { 1.0, 0.92, 0.85, 0.75, 0.60, 0.45 };
            string[] opLabels = new[] { "100%（纯实心）", "92%（轻磨砂）", "85%（推荐磨砂）", "75%（半透明）", "60%（通透）", "45%（极简轻透）" };
            for (int i = 0; i < opacities.Length; i++)
            {
                double val = opacities[i];
                var item = new WinForms.ToolStripMenuItem(opLabels[i], null, (s, e) =>
                {
                    _settings.Opacity = val;
                    _settings.Save();
                    if (!_resizing) UpdateVisualSizingAndTheme();
                    SyncMenuChecks();
                }) { Tag = val };
                _opacityItems.Add(item);
                opMenu.DropDownItems.Add(item);
            }
            menu.Items.Add(opMenu);

            var fontMenu = new WinForms.ToolStripMenuItem("字体大小");
            double[] fScales = new[] { 0.88, 1.0, 1.15, 1.30 };
            string[] fLabels = new[] { "紧凑（88%）", "标准大字（推荐）", "偏大（115%）", "超大（130%）" };
            for (int i = 0; i < fScales.Length; i++)
            {
                double val = fScales[i];
                var item = new WinForms.ToolStripMenuItem(fLabels[i], null, (s, e) =>
                {
                    _settings.FontScale = val;
                    _settings.Save();
                    UpdateVisualSizingAndTheme();
                    SyncMenuChecks();
                }) { Tag = val };
                _fontScaleItems.Add(item);
                fontMenu.DropDownItems.Add(item);
            }
            menu.Items.Add(fontMenu);

            menu.Items.Add(new WinForms.ToolStripMenuItem("归位到屏幕右下角", null, (s, e) => ResetToBottomRight()));
            menu.Items.Add(new WinForms.ToolStripMenuItem("恢复默认大小", null, (s, e) => ResetDefaultSize()));

            _miToggleVisible = new WinForms.ToolStripMenuItem("隐藏悬浮窗", null, (s, e) => ToggleVisibility());
            menu.Items.Add(_miToggleVisible);

            menu.Items.Add(new WinForms.ToolStripSeparator());

            _miAutoStart = new WinForms.ToolStripMenuItem("开机自动启动", null, (s, e) => ToggleAutoStart());
            menu.Items.Add(_miAutoStart);

            menu.Items.Add(new WinForms.ToolStripMenuItem("刷新代理分流状态", null, (s, e) =>
            {
                _engine.ForceRescanConfig();
                OnSampleTick(this, EventArgs.Empty);
            }));

            menu.Items.Add(new WinForms.ToolStripMenuItem("重置本次流量统计", null, (s, e) =>
            {
                _engine.ResetSessionStats();
                OnSampleTick(this, EventArgs.Empty);
            }));

            menu.Items.Add(new WinForms.ToolStripMenuItem("分流测速说明...", null, (s, e) => ShowStatsGuide()));

            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add(new WinForms.ToolStripMenuItem("退出", null, (s, e) => ExitApplication()));

            menu.Opening += (s, e) => SyncMenuChecks();
            SyncMenuChecks();
            return menu;
        }

        private void OpenProxySpeedTest()
        {
            if (_speedTestDlg != null && _speedTestDlg.IsVisible)
            {
                _speedTestDlg.Activate();
                return;
            }
            _speedTestDlg = new SpeedTestDialog(
                _settings.ThemeMode,
                () => _snap.ActiveProxyNode,
                res =>
                {
                    _lastTestResult = res;
                    UpdateDisplayValues();
                });
            _speedTestDlg.Closed += (s, e) => { _speedTestDlg = null; };
            _speedTestDlg.Show();
        }

        private void RebuildPetSubMenu()
        {
            if (_miPetMenu == null) return;
            _miPetMenu.DropDownItems.Clear();
            _miPetMenu.DropDownItems.Add(_miPetStatus);
            _miPetMenu.DropDownItems.Add(_miPetFeed);
            _miPetMenu.DropDownItems.Add(new WinForms.ToolStripSeparator());
            _miPetMenu.DropDownItems.Add(_miPetEnabled);
            _miPetMenu.DropDownItems.Add(new WinForms.ToolStripSeparator());

            var packs = CapsulePetView.DiscoverPacks();
            foreach (var pk in packs)
            {
                string id = pk.Id;
                var item = new WinForms.ToolStripMenuItem("✨ " + pk.DisplayName, null, (s, e) => SetPetPack(id))
                {
                    Checked = _settings.PetEnabled && _settings.PetType == 3 && string.Equals(_settings.PetPackId, id, StringComparison.OrdinalIgnoreCase)
                };
                _miPetMenu.DropDownItems.Add(item);
            }
            _miPetMenu.DropDownItems.Add(new WinForms.ToolStripSeparator());
            _miPetMenu.DropDownItems.Add(_miPetCat);
            _miPetMenu.DropDownItems.Add(_miPetSlime);
            _miPetMenu.DropDownItems.Add(_miPetShiba);
            _miPetMenu.DropDownItems.Add(new WinForms.ToolStripSeparator());
            _miPetMenu.DropDownItems.Add(new WinForms.ToolStripMenuItem("📁 打开宠物模组目录（支持自定义 PNG）", null, (s, e) =>
            {
                string dir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "pets");
                try { Directory.CreateDirectory(dir); Process.Start("explorer.exe", dir); } catch { }
            }));
        }

        private void UpdatePetTooltipAndMenu()
        {
            if (_petView != null)
            {
                int needAff = Math.Max(1, PetSaveData.AffectionPerFish - _petSave.AffectionFishBank);
                string injLine = _petSave.InjuredSec > 0
                    ? string.Format("🩹 状态：摔伤养伤中（剩余 {0:0}s，喂小鱼干或摸摸头可治愈！）\n", _petSave.InjuredSec)
                    : "";
                _petView.ToolTip = string.Format(
                    "🐾 好感 Lv.{0}（好感度 {1}/100 · 已陪伴 {6}）\n" +
                    "{7}" +
                    "饱食度：{2:0}/100  |  心情：{3:0}/100\n" +
                    "小鱼干：{4} 条（再攒 {5} 点好感得 1 条，升级送 2 条）\n" +
                    "来回滑动 = 摸摸头(+好感) | 拖出胶囊 = 拎起玩耍",
                    _petSave.Level, _petSave.Exp, _petSave.Hunger, _petSave.Mood, _petSave.FishCount, needAff, _petSave.FormatCompanionTime(), injLine);
            }
            if (_miPetStatus != null)
                _miPetStatus.Text = _petSave.InjuredSec > 0
                    ? string.Format("🩹 摔伤中({0:0}s) · 好感 Lv.{1} · 心情 {2:0}", _petSave.InjuredSec, _petSave.Level, _petSave.Mood)
                    : string.Format("好感 Lv.{0} ({1}/100) · 陪伴 {2}", _petSave.Level, _petSave.Exp, _petSave.FormatCompanionTime());
            if (_miPetFeed != null)
                _miPetFeed.Text = string.Format("🐟 喂小鱼干（剩余 {0} 条）", _petSave.FishCount);
        }

        private void StartFullScreenPetGrab(Point startScreenPt)
        {
            if (_grabWin != null || !_settings.PetEnabled) return;
            double dpi = GetDpiScale();
            Point dipPt = new Point(startScreenPt.X / dpi, startScreenPt.Y / dpi);
            _petView.Visibility = Visibility.Hidden;
            _grabWin = new GrabReturnWindow(
                _petView.Sprites,
                dipPt,
                _settings.ThemeMode,
                () => new Point(Left + Width / 2.0, Top + ShadowPad + PetHeadroom),
                tier =>
                {
                    _grabWin = null;
                    if (_settings.PetEnabled)
                    {
                        _petView.Visibility = Visibility.Visible;
                        if (tier == 2)
                        {
                            // High-altitude fall: injured + affection/mood drop!
                            _petSave.Mood = Math.Max(0, _petSave.Mood - 18.0);
                            _petSave.Exp = Math.Max(0, _petSave.Exp - 15);
                            _petSave.InjuredSec = 90.0;
                            _petSave.Save();
                            _petView.ShowBubble("呜呜…摔伤了，好感度下降了 QAQ（喂鱼/摸头可治愈）", 4.0);
                        }
                        else if (tier == 1)
                        {
                            _petSave.Mood = Math.Max(0, _petSave.Mood - 4.0);
                            _petSave.Save();
                            _petView.ShowBubble("摔得有点痛…下次轻点放嘛喵", 2.8);
                        }
                        else
                        {
                            bool lvUp;
                            int gainedFish = _petSave.AddAffection(3, true, out lvUp);
                            _petSave.Save();
                            _petView.TriggerHeart();
                            if (lvUp)
                                _petView.ShowBubble(string.Format("玩得好开心！好感升级 Lv.{0}，奖励小鱼干 +{1} 🐟🎉", _petSave.Level, gainedFish), 3.4);
                            else if (gainedFish > 0)
                                _petView.ShowBubble(string.Format("安全跑回来啦！好感满格送小鱼干 +{0} 🐟♥", gainedFish), 3.0);
                            else
                                _petView.ShowBubble("安全跑回来啦！好感 +3 ♥", 2.4);
                        }
                        UpdatePetTooltipAndMenu();
                    }
                });
            _grabWin.Closed += (s, e) =>
            {
                if (_grabWin != null)
                {
                    _grabWin = null;
                    if (_settings.PetEnabled) _petView.Visibility = Visibility.Visible;
                }
            };
            _grabWin.Show();
        }

        private void SetPetPack(string packId)
        {
            _settings.PetPackId = packId;
            _settings.PetType = 3;
            _petView.LoadPack(packId);
            if (!_settings.PetEnabled) { SetPetEnabled(true); return; }
            _settings.Save();
            _petView.ShowBubble("换装完成！喵~", 2.2);
            _petView.TriggerHeart();
            SyncMenuChecks();
        }

        private void SetPetEnabled(bool enabled)
        {
            if (_settings.PetEnabled == enabled) return;
            double delta = enabled ? -PetHeadroom : PetHeadroom;
            _settings.PetEnabled = enabled;
            if (enabled) _petTimer.Start(); else _petTimer.Stop();
            ApplyLayoutSize();
            Top += delta;
            ClampToScreen();
            _settings.Left = Left;
            _settings.Top = Top;
            _settings.Save();
            SyncMenuChecks();
        }

        private void SetPetType(int petType)
        {
            bool wasOff = !_settings.PetEnabled;
            _settings.PetType = petType;
            if (wasOff)
            {
                SetPetEnabled(true);
                return;
            }
            _settings.Save();
            _petView.SetState(_settings.PetType, _settings.ThemeMode, _snap.DirectDownBps, _snap.ProxyDownBps, _speedTestDlg != null && _speedTestDlg.IsVisible);
            _petView.TriggerHeart();
            SyncMenuChecks();
        }

        private void SetTheme(int themeMode)
        {
            _settings.ThemeMode = themeMode;
            _settings.DarkTheme = (themeMode != 0);
            _settings.Save();
            if (!_resizing) UpdateVisualSizingAndTheme();
            SyncMenuChecks();
        }

        private void SyncMenuChecks()
        {
            _miHorizontal.Checked = _settings.HorizontalLayout;
            _miVertical.Checked = !_settings.HorizontalLayout;
            _miLightTheme.Checked = (_settings.ThemeMode == 0);
            _miDarkTheme.Checked = (_settings.ThemeMode == 1);
            _miCyberTheme.Checked = (_settings.ThemeMode == 2);
            _miPetEnabled.Checked = _settings.PetEnabled;
            _miPetCalico.Checked = _settings.PetEnabled && _settings.PetType == 3;
            _miPetCat.Checked = _settings.PetEnabled && _settings.PetType == 0;
            _miPetSlime.Checked = _settings.PetEnabled && _settings.PetType == 1;
            _miPetShiba.Checked = _settings.PetEnabled && _settings.PetType == 2;
            UpdatePetTooltipAndMenu();
            RebuildPetSubMenu();
            _miShowUpload.Checked = _settings.ShowUpload;
            _miTopMost.Checked = _settings.TopMost;
            _miLocked.Checked = _settings.Locked;
            _miAutoStart.Checked = IsAutoStartEnabled();
            _miToggleVisible.Text = IsVisible ? "隐藏悬浮窗" : "显示悬浮窗";
            Cursor = _settings.Locked ? Cursors.Arrow : Cursors.SizeAll;

            foreach (var item in _opacityItems)
            {
                double v = (double)item.Tag;
                item.Checked = Math.Abs(v - _settings.Opacity) < 0.03;
            }
            foreach (var item in _fontScaleItems)
            {
                double v = (double)item.Tag;
                item.Checked = Math.Abs(v - _settings.FontScale) < 0.03;
            }
            _miModeInfo.Text = "状态：" + GetModeLabel(_snap.Mode) + (string.IsNullOrEmpty(_snap.ActiveProxyNode) ? "" : " · " + _snap.ActiveProxyNode);
        }

        private static string GetModeLabel(SpeedSourceMode m)
        {
            switch (m)
            {
                case SpeedSourceMode.ClashMihomoIpc: return "Clash 精准分流 ✓";
                case SpeedSourceMode.XrayStatsApi: return "Xray 精准分流 ✓";
                case SpeedSourceMode.TunAdapter: return "TUN 虚拟网卡分流 ✓";
                case SpeedSourceMode.ProcessFallback: return "进程估算模式";
                default: return "仅直连（未检测到代理内核）";
            }
        }

        private void ShowStatsGuide()
        {
            string msg =
                "当前检测模式：" + GetModeLabel(_snap.Mode) + "\r\n" +
                (string.IsNullOrEmpty(_snap.ActiveProxyNode) ? "" : "当前活跃节点：" + _snap.ActiveProxyNode + "\r\n") +
                "\r\n本悬浮窗按以下优先级自动识别代理分流：\r\n\r\n" +
                "1. Clash Verge Rev（Mihomo IPC 管道）：自动连接内核实时区分「代理节点」与「DIRECT 直连」（蓝点）\r\n" +
                "2. Xray Stats API（兼容 v2rayN）：读取统计接口精准分流（蓝点）\r\n" +
                "3. TUN 虚拟网卡：直接统计虚拟网卡流量（蓝点）\r\n" +
                "4. 进程 I/O 估算：自动监测代理内核进程流量（橙点）";
            MessageBox.Show(msg, "分流测速说明", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void SetLayout(bool horizontal)
        {
            if (_settings.HorizontalLayout == horizontal) return;
            double rightEdge = Left + Width;
            double bottomEdge = Top + Height;
            _settings.HorizontalLayout = horizontal;
            ApplyLayoutSize();
            Left = rightEdge - Width;
            Top = bottomEdge - Height;
            ClampToScreen();
            _settings.Left = Left;
            _settings.Top = Top;
            _settings.Save();
            SyncMenuChecks();
        }

        private void ToggleVisibility()
        {
            if (IsVisible) Hide();
            else
            {
                Show();
                if (_settings.TopMost) EnsureTopMost();
            }
            SyncMenuChecks();
        }

        private static bool IsAutoStartEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(AutoRunKeyPath, false))
                {
                    if (key == null) return false;
                    object val = key.GetValue(AutoRunValueName);
                    return val != null && !string.IsNullOrEmpty(val.ToString());
                }
            }
            catch { return false; }
        }

        private void ToggleAutoStart()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(AutoRunKeyPath, true))
                {
                    if (key == null) return;
                    if (IsAutoStartEnabled()) key.DeleteValue(AutoRunValueName, false);
                    else key.SetValue(AutoRunValueName, "\"" + Process.GetCurrentProcess().MainModule.FileName + "\"");
                }
            }
            catch { }
            SyncMenuChecks();
        }

        private void EnsureTopMost()
        {
            if (!_settings.TopMost || !IsVisible || _hwnd == IntPtr.Zero) return;
            NativeMethods.SetWindowPos(_hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }

        private void OnSampleTick(object sender, EventArgs e)
        {
            _snap = _engine.Sample();
            _tickCount++;

            if (_settings.TopMost && IsVisible && !_dragging && !_resizing && !_menu.Visible && (_tickCount % 2 == 0))
            {
                EnsureTopMost();
            }

            UpdateDisplayValues();

            // Companionship & affection loop: earn affection from companionship time -> dried fish rewards!
            if (_settings.PetEnabled)
            {
                _petSave.CompanionSeconds++;

                // Every 60 ticks (~1 min): companionship affection (+2 when healthy), gentle hunger decay
                if (_tickCount % 60 == 0)
                {
                    _petSave.Hunger = Math.Max(0, _petSave.Hunger - 0.15);
                    if (_petSave.InjuredSec <= 0)
                    {
                        bool lvUp;
                        int gainedFish = _petSave.AddAffection(2, true, out lvUp);
                        if (lvUp)
                            _petView.ShowBubble(string.Format("感谢一路陪伴！好感升级 Lv.{0}，送小鱼干 +{1} 🐟🎉", _petSave.Level, gainedFish), 3.6);
                        else if (gainedFish > 0)
                            _petView.ShowBubble(string.Format("陪伴好感满满！获得小鱼干 +{0} 🐟♥", gainedFish), 3.5);
                    }
                    _petSave.Save();
                    UpdatePetTooltipAndMenu();
                }

                // Proxy disconnect alert
                bool hasProxyNow = _snap.Mode == SpeedSourceMode.ClashMihomoIpc || _snap.Mode == SpeedSourceMode.XrayStatsApi || _snap.Mode == SpeedSourceMode.TunAdapter || _snap.ProxyProcessRunning;
                if (_hadProxyBefore && !hasProxyNow)
                {
                    _petView.TriggerAlert("咦？代理好像断开了哦");
                }
                _hadProxyBefore = hasProxyNow;

                // Occasional autonomous speech bubble based on real network state
                if ((DateTime.UtcNow - _lastAutoBubble).TotalSeconds > 45)
                {
                    if (_snap.ProxyDownBps > 10485760)
                    {
                        _lastAutoBubble = DateTime.UtcNow;
                        _petView.ShowBubble("代理起飞啦！4K 秒开 ⚡", 3.0);
                    }
                    else if (_petSave.Hunger < 25)
                    {
                        _lastAutoBubble = DateTime.UtcNow;
                        _petView.ShowBubble("喵…肚子饿了，喂条小鱼干吧 🐟", 3.4);
                    }
                }
            }
        }

        private static string FormatSpeed(double bps)
        {
            if (bps < 1024) return string.Format("{0:0} B/s", bps);
            double kb = bps / 1024.0;
            if (kb < 1000) return kb < 10 ? string.Format("{0:0.0} KB/s", kb) : string.Format("{0:0} KB/s", kb);
            double mb = kb / 1024.0;
            if (mb < 100) return string.Format("{0:0.0} MB/s", mb);
            return string.Format("{0:0} MB/s", mb);
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return string.Format("{0:0.0} KB", kb);
            double mb = kb / 1024.0;
            if (mb < 1024) return string.Format("{0:0.1} MB", mb);
            return string.Format("{0:0.2} GB", mb / 1024.0);
        }

        private static Drawing.Icon CreateTrayIcon()
        {
            try
            {
                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                {
                    var extracted = Drawing.Icon.ExtractAssociatedIcon(exePath);
                    if (extracted != null) return extracted;
                }
            }
            catch { }
            using (var bmp = new Drawing.Bitmap(32, 32))
            using (var g = Drawing.Graphics.FromImage(bmp))
            {
                g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(Drawing.Color.Transparent);
                using (var bg = new Drawing.SolidBrush(Drawing.Color.FromArgb(248, 246, 245)))
                using (var rim = new Drawing.Pen(Drawing.Color.FromArgb(215, 212, 210), 1.5f))
                {
                    g.FillEllipse(bg, 1, 1, 29, 29);
                    g.DrawEllipse(rim, 1, 1, 29, 29);
                }
                using (var bG = new Drawing.SolidBrush(Drawing.Color.FromArgb(52, 199, 89)))
                using (var bB = new Drawing.SolidBrush(Drawing.Color.FromArgb(10, 132, 255)))
                {
                    g.FillEllipse(bG, 6, 11, 9, 9);
                    g.FillEllipse(bB, 17, 11, 9, 9);
                }
                IntPtr hIcon = bmp.GetHicon();
                try { return (Drawing.Icon)Drawing.Icon.FromHandle(hIcon).Clone(); }
                finally { NativeMethods.DestroyIcon(hIcon); }
            }
        }

        private void ExitApplication()
        {
            _timer.Stop();
            if (_petTimer != null) _petTimer.Stop();
            if (_grabWin != null) { try { _grabWin.Close(); } catch { } _grabWin = null; }
            _tray.Visible = false;
            _tray.Dispose();
            Close();
            Application.Current.Shutdown();
        }

        protected override void OnClosed(EventArgs e)
        {
            _timer.Stop();
            if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
            base.OnClosed(e);
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            bool createdNew;
            using (var mutex = new Mutex(true, "Global\\Antigravity_NetSpeedWidget_SingleInstance", out createdNew))
            {
                if (!createdNew) return;
                var app = new Application();
                app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                app.Run(new SpeedWidgetWindow());
            }
        }
    }
}
