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
                File.WriteAllText(SettingsPath, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }
    }

    internal sealed class SpeedWidgetWindow : Window
    {
        private const string AutoRunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AutoRunValueName = "NetSpeedWidget";
        private const double ShadowPad = 12.0;

        private readonly WidgetSettings _settings;
        private readonly SpeedMonitorEngine _engine = new SpeedMonitorEngine();
        private SpeedSnapshot _snap = new SpeedSnapshot();

        private readonly DispatcherTimer _timer;
        private readonly WinForms.NotifyIcon _tray;
        private readonly WinForms.ContextMenuStrip _menu;

        private WinForms.ToolStripMenuItem _miHorizontal;
        private WinForms.ToolStripMenuItem _miVertical;
        private WinForms.ToolStripMenuItem _miLightTheme;
        private WinForms.ToolStripMenuItem _miDarkTheme;
        private WinForms.ToolStripMenuItem _miCyberTheme;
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

            Content = _pillBorder;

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
                double px = ShadowPad;
                double py = ShadowPad;
                double pw = Math.Max(10, ActualWidth - ShadowPad * 2);
                double ph = Math.Max(10, ActualHeight - ShadowPad * 2);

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
            double curW = Math.Max(40, Width - pad2);
            double curH = Math.Max(20, Height - pad2);
            double newW = Math.Max(MinWidth - pad2, Math.Min(MaxWidth - pad2, Math.Round(curW * factor)));
            double newH = Math.Max(MinHeight - pad2, Math.Min(MaxHeight - pad2, Math.Round(curH * factor)));
            Width = newW + pad2;
            Height = newH + pad2;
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
            double ph = Math.Max(20, ActualHeight - ShadowPad * 2);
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
            if (_settings.HorizontalLayout)
            {
                double defW = 336, defH = _settings.ShowUpload ? 64 : 50;
                double minW = 196, minH = _settings.ShowUpload ? 44 : 34;
                double maxW = 980, maxH = 260;

                MinWidth = minW + pad2; MinHeight = minH + pad2;
                MaxWidth = maxW + pad2; MaxHeight = maxH + pad2;

                double pw = _settings.HorizW >= minW ? Math.Min(_settings.HorizW, maxW) : defW;
                double ph = _settings.HorizH >= minH ? Math.Min(_settings.HorizH, maxH) : defH;
                Width = pw + pad2;
                Height = ph + pad2;
            }
            else
            {
                double defW = 214, defH = _settings.ShowUpload ? 112 : 86;
                double minW = 140, minH = _settings.ShowUpload ? 78 : 58;
                double maxW = 680, maxH = 380;

                MinWidth = minW + pad2; MinHeight = minH + pad2;
                MaxWidth = maxW + pad2; MaxHeight = maxH + pad2;

                double pw = _settings.VertW >= minW ? Math.Min(_settings.VertW, maxW) : defW;
                double ph = _settings.VertH >= minH ? Math.Min(_settings.VertH, maxH) : defH;
                Width = pw + pad2;
                Height = ph + pad2;
            }
            if (!_resizing) UpdateVisualSizingAndTheme();
        }

        private void UpdateVisualSizingAndTheme()
        {
            double pw = Math.Max(40, (ActualWidth > 0 ? ActualWidth : Width) - ShadowPad * 2);
            double ph = Math.Max(20, (ActualHeight > 0 ? ActualHeight : Height) - ShadowPad * 2);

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

            // Update sparkline brushes
            var dwFill = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            dwFill.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(dark ? 58 : 42), directRgb.R, directRgb.G, directRgb.B), 0.0));
            dwFill.GradientStops.Add(new GradientStop(Color.FromArgb(0, directRgb.R, directRgb.G, directRgb.B), 1.0));
            _directWaveFill.Fill = dwFill;
            _directWaveLine.Stroke = new SolidColorBrush(Color.FromArgb((byte)(dark ? 115 : 90), directRgb.R, directRgb.G, directRgb.B));

            var pwFill = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
            pwFill.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(dark ? 68 : 46), proxyRgb.R, proxyRgb.G, proxyRgb.B), 0.0));
            pwFill.GradientStops.Add(new GradientStop(Color.FromArgb(0, proxyRgb.R, proxyRgb.G, proxyRgb.B), 1.0));
            _proxyWaveFill.Fill = pwFill;
            _proxyWaveLine.Stroke = new SolidColorBrush(Color.FromArgb((byte)(dark ? 130 : 95), proxyRgb.R, proxyRgb.G, proxyRgb.B));

            double fsMul = Math.Max(0.8, Math.Min(1.6, _settings.FontScale));

            if (_settings.HorizontalLayout)
            {
                double baseH = _settings.ShowUpload ? 62.0 : 48.0;
                double z = Math.Max(0.72, Math.Min(2.8, Math.Min(pw / 312.0, ph / baseH))) * fsMul;
                double padX = Math.Max(10, Math.Min(ph * 0.30, 16 * z));
                _hGrid.Margin = new Thickness(padX, 0, padX, 0);

                double dotSz = Math.Round(Math.Max(6.5, 9.0 * z));
                double lblFs = Math.Round(14.2 * z, 1);
                double numFs = Math.Round(17.5 * z, 1);
                double unitFs = Math.Round(12.6 * z, 1);
                double upFs = Math.Round(11.2 * z, 1);
                double dGap = Math.Round(Math.Max(4, 6.0 * z));
                double nGap = Math.Round(Math.Max(4, 6.0 * z));

                _hDirectDot.Width = _hDirectDot.Height = dotSz;
                _hProxyDot.Width = _hProxyDot.Height = dotSz;
                _hDirectDot.Fill = directDotBrush;
                _hProxyDot.Fill = proxyDotBrush;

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

                _hDivider.Height = Math.Max(12, Math.Round(ph * 0.48));
                _hDivider.Background = divBrush;
            }
            else
            {
                double baseH = _settings.ShowUpload ? 108.0 : 82.0;
                double z = Math.Max(0.72, Math.Min(2.8, Math.Min(pw / 204.0, ph / baseH))) * fsMul;
                double padX = Math.Round(Math.Max(10, 14 * z));
                _vGrid.Margin = new Thickness(padX, Math.Round(Math.Max(6, 8 * z)), padX, Math.Round(Math.Max(6, 8 * z)));

                bool compact = pw < 170;
                _vDirectLabel.Text = compact ? "直连" : "国内直连";
                _vProxyLabel.Text = compact ? "代理" : "代理加速";

                double dotSz = Math.Round(Math.Max(6.5, 9.0 * z));
                double lblFs = Math.Round(13.8 * z, 1);
                double numFs = Math.Round(16.8 * z, 1);
                double unitFs = Math.Round(12.2 * z, 1);
                double footFs = Math.Round(11.0 * z, 1);
                double dGap = Math.Round(Math.Max(4, 6.0 * z));

                _vDirectDot.Width = _vDirectDot.Height = dotSz;
                _vProxyDot.Width = _vProxyDot.Height = dotSz;
                _vDirectDot.Fill = directDotBrush;
                _vProxyDot.Fill = proxyDotBrush;

                _vDirectLabel.FontSize = _vProxyLabel.FontSize = lblFs;
                _vDirectLabel.Foreground = _vProxyLabel.Foreground = labelBrush;
                _vDirectLabel.Margin = _vProxyLabel.Margin = new Thickness(dGap, 0, 6, 0);

                _vDirectNum.FontSize = _vProxyNum.FontSize = numFs;
                _vDirectUnit.FontSize = _vProxyUnit.FontSize = unitFs;
                _vDirectNum.Foreground = _snap.DirectDownBps > 2097152 ? directDotBrush : speedBrush;
                _vProxyNum.Foreground = _snap.ProxyDownBps > 2097152 ? proxyDotBrush : speedBrush;
                _vDirectUnit.Foreground = _vProxyUnit.Foreground = unitBrush;

                _vDivider.Background = divBrush;
                _vUpText.FontSize = footFs;
                _vUpText.Foreground = upBrush;
                _vUpText.Visibility = _settings.ShowUpload ? Visibility.Visible : Visibility.Collapsed;

                _vModeText.FontSize = footFs;
                _vModeText.Foreground = upBrush;
            }
            UpdateSparklines();
        }

        private void UpdateSparklines()
        {
            double pw = Math.Max(40, (ActualWidth > 0 ? ActualWidth : Width) - ShadowPad * 2 - 2);
            double ph = Math.Max(20, (ActualHeight > 0 ? ActualHeight : Height) - ShadowPad * 2 - 2);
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

        private static void SplitSpeed(double bps, out string num, out string unit)
        {
            if (bps < 1024) { num = string.Format("{0:0}", bps); unit = " B/s"; return; }
            double kb = bps / 1024.0;
            if (kb < 1000) { num = kb < 10 ? string.Format("{0:0.0}", kb) : string.Format("{0:0}", kb); unit = " KB/s"; return; }
            double mb = kb / 1024.0;
            num = mb < 100 ? string.Format("{0:0.0}", mb) : string.Format("{0:0}", mb);
            unit = " MB/s";
        }

        private void UpdateDisplayValues()
        {
            // Push to sparkline ring buffer
            _directHist[_histIdx] = _snap.DirectDownBps;
            _proxyHist[_histIdx] = _snap.ProxyDownBps;
            _histIdx = (_histIdx + 1) % SparkCount;

            string dNum, dUnit, pNum, pUnit;
            SplitSpeed(_snap.DirectDownBps, out dNum, out dUnit);
            SplitSpeed(_snap.ProxyDownBps, out pNum, out pUnit);
            string directSpd = dNum + dUnit;
            string proxySpd = pNum + pUnit;

            _hDirectNum.Text = dNum; _hDirectUnit.Text = dUnit;
            _hProxyNum.Text = pNum; _hProxyUnit.Text = pUnit;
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
            _wpfTip.Content = string.Format(
                "国内直连：{0}  (累计 {1})\n" +
                "代理加速：{2}  (累计 {3})\n" +
                "总上传：{4}\n" +
                "{5}" +
                "模式：{6}\n" +
                "左键拖动 | 拖边框调大小 | 双击切样式 | 右键菜单",
                directSpd, FormatBytes(_snap.SessionDirectDownBytes),
                proxySpd, FormatBytes(_snap.SessionProxyDownBytes),
                FormatSpeed(_snap.TotalUpBps),
                nodeLine,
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
