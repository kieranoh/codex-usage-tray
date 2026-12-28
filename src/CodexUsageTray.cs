using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CodexUsageTray
{
    internal static class Program
    {
        private const string MutexName = "Local\\CodexUsageTray.SingleInstance";

        [STAThread]
        private static void Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "--snapshot")
            {
                SnapshotCommand.Write(args[1]);
                return;
            }

            bool created;
            using (var mutex = new Mutex(true, MutexName, out created))
            {
                if (!created)
                {
                    MessageBox.Show("Codex 사용량 트레이가 이미 실행 중입니다.", "Codex 사용량",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (var context = new TrayApplicationContext())
                {
                    Application.Run(context);
                }
            }
        }
    }

    internal sealed class RateWindow
    {
        public string Label;
        public int UsedPercent;
        public long? DurationMinutes;
        public long? ResetsAt;

        public int RemainingPercent
        {
            get { return Math.Max(0, Math.Min(100, 100 - UsedPercent)); }
        }
    }

    internal sealed class AccountSnapshot
    {
        public readonly List<RateWindow> Windows = new List<RateWindow>();
        public long? ResetCreditCount;
        public string PlanType;
        public bool IsLive;
        public string Error;
        public DateTime FetchedAt;
    }

    internal sealed class LocalSnapshot
    {
        public int? ContextRemainingPercent;
        public long? ContextRemainingTokens;
        public long? ContextWindowTokens;
        public DateTime? EventTime;
        public string SourceFile;
        public string PlanType;
        public readonly List<RateWindow> AccountWindows = new List<RateWindow>();
    }

    internal sealed class CombinedSnapshot
    {
        public AccountSnapshot Account;
        public LocalSnapshot Local;
    }

    internal static class JsonValues
    {
        public static Dictionary<string, object> Dict(object value)
        {
            return value as Dictionary<string, object>;
        }

        public static object Get(Dictionary<string, object> dict, string key)
        {
            if (dict == null)
                return null;

            object value;
            return dict.TryGetValue(key, out value) ? value : null;
        }

        public static string String(Dictionary<string, object> dict, string key)
        {
            var value = Get(dict, key);
            return value == null ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        public static long? Long(Dictionary<string, object> dict, string key)
        {
            var value = Get(dict, key);
            if (value == null)
                return null;

            try { return Convert.ToInt64(value, CultureInfo.InvariantCulture); }
            catch { return null; }
        }

        public static int? Int(Dictionary<string, object> dict, string key)
        {
            var value = Get(dict, key);
            if (value == null)
                return null;

            try { return Convert.ToInt32(value, CultureInfo.InvariantCulture); }
            catch { return null; }
        }
    }

    internal static class RateWindowParser
    {
        public static RateWindow ParseCamel(Dictionary<string, object> value)
        {
            if (value == null)
                return null;

            var used = JsonValues.Int(value, "usedPercent");
            if (!used.HasValue)
                return null;

            var duration = JsonValues.Long(value, "windowDurationMins");
            return new RateWindow
            {
                UsedPercent = Math.Max(0, Math.Min(100, used.Value)),
                DurationMinutes = duration,
                ResetsAt = JsonValues.Long(value, "resetsAt"),
                Label = LabelForDuration(duration)
            };
        }

        public static RateWindow ParseSnake(Dictionary<string, object> value)
        {
            if (value == null)
                return null;

            var used = JsonValues.Int(value, "used_percent");
            if (!used.HasValue)
                return null;

            var duration = JsonValues.Long(value, "window_minutes");
            return new RateWindow
            {
                UsedPercent = Math.Max(0, Math.Min(100, used.Value)),
                DurationMinutes = duration,
                ResetsAt = JsonValues.Long(value, "resets_at"),
                Label = LabelForDuration(duration)
            };
        }

        private static string LabelForDuration(long? minutes)
        {
            if (!minutes.HasValue)
                return "Codex";
            if (minutes.Value == 300)
                return "5시간";
            if (minutes.Value == 1440)
                return "일간";
            if (minutes.Value == 10080)
                return "주간";
            if (minutes.Value > 0 && minutes.Value % 1440 == 0)
                return (minutes.Value / 1440).ToString(CultureInfo.InvariantCulture) + "일";
            if (minutes.Value > 0 && minutes.Value % 60 == 0)
                return (minutes.Value / 60).ToString(CultureInfo.InvariantCulture) + "시간";
            return "Codex";
        }
    }

    internal sealed class CodexAppServerClient : IDisposable
    {
        private readonly JavaScriptSerializer serializer;
        private readonly Process process;
        private int requestId = 1;
        private bool disposed;

        public CodexAppServerClient()
        {
            serializer = new JavaScriptSerializer { MaxJsonLength = 10 * 1024 * 1024 };
            process = StartProcess();
            process.ErrorDataReceived += delegate { };
            process.BeginErrorReadLine();

            Send("{\"id\":1,\"method\":\"initialize\",\"params\":{\"clientInfo\":{\"name\":\"codex_usage_tray\",\"title\":\"Codex Usage Tray\",\"version\":\"1.0.0\"},\"capabilities\":{}}}");
            ReadResponse(1, 15000);
            Send("{\"method\":\"initialized\"}");
        }

        public AccountSnapshot FetchRateLimits()
        {
            ThrowIfDisposed();
            int id = Interlocked.Increment(ref requestId);
            Send("{\"id\":" + id.ToString(CultureInfo.InvariantCulture) + ",\"method\":\"account/rateLimits/read\"}");
            var message = ReadResponse(id, 15000);
            var result = JsonValues.Dict(JsonValues.Get(message, "result"));
            if (result == null)
                throw new InvalidOperationException("Codex가 사용량 결과를 반환하지 않았습니다.");

            var snapshot = new AccountSnapshot
            {
                IsLive = true,
                FetchedAt = DateTime.Now
            };

            var rateLimits = PickCodexRateLimits(result);
            if (rateLimits != null)
            {
                snapshot.PlanType = JsonValues.String(rateLimits, "planType");
                AddWindow(snapshot.Windows, RateWindowParser.ParseCamel(JsonValues.Dict(JsonValues.Get(rateLimits, "primary"))));
                AddWindow(snapshot.Windows, RateWindowParser.ParseCamel(JsonValues.Dict(JsonValues.Get(rateLimits, "secondary"))));
            }

            var resetCredits = JsonValues.Dict(JsonValues.Get(result, "rateLimitResetCredits"));
            snapshot.ResetCreditCount = JsonValues.Long(resetCredits, "availableCount");
            return snapshot;
        }

        private static void AddWindow(List<RateWindow> windows, RateWindow window)
        {
            if (window == null)
                return;
            if (windows.Any(item => item.DurationMinutes == window.DurationMinutes && item.ResetsAt == window.ResetsAt))
                return;
            windows.Add(window);
        }

        private static Dictionary<string, object> PickCodexRateLimits(Dictionary<string, object> result)
        {
            var byId = JsonValues.Dict(JsonValues.Get(result, "rateLimitsByLimitId"));
            if (byId != null)
            {
                var codex = JsonValues.Dict(JsonValues.Get(byId, "codex"));
                if (codex != null)
                    return codex;
            }
            return JsonValues.Dict(JsonValues.Get(result, "rateLimits"));
        }

        private Dictionary<string, object> ReadResponse(int expectedId, int timeoutMilliseconds)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
            while (DateTime.UtcNow < deadline)
            {
                ThrowIfDisposed();
                int remaining = Math.Max(1, (int)(deadline - DateTime.UtcNow).TotalMilliseconds);
                Task<string> readTask = process.StandardOutput.ReadLineAsync();
                if (!readTask.Wait(remaining))
                    throw new TimeoutException("Codex 사용량 조회 시간이 초과되었습니다.");

                string line = readTask.Result;
                if (line == null)
                    throw new EndOfStreamException("Codex app-server가 종료되었습니다.");
                if (line.Trim().Length == 0)
                    continue;

                Dictionary<string, object> message;
                try { message = serializer.DeserializeObject(line) as Dictionary<string, object>; }
                catch { continue; }
                if (message == null)
                    continue;

                var id = JsonValues.Long(message, "id");
                if (!id.HasValue || id.Value != expectedId)
                    continue;

                var error = JsonValues.Dict(JsonValues.Get(message, "error"));
                if (error != null)
                    throw new InvalidOperationException(JsonValues.String(error, "message") ?? "Codex 조회 오류");
                return message;
            }

            throw new TimeoutException("Codex 사용량 조회 시간이 초과되었습니다.");
        }

        private void Send(string line)
        {
            ThrowIfDisposed();
            process.StandardInput.WriteLine(line);
            process.StandardInput.Flush();
        }

        private static Process StartProcess()
        {
            string launcher = FindCodexLauncher();
            var info = new ProcessStartInfo
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            };

            string extension = Path.GetExtension(launcher).ToLowerInvariant();
            if (extension == ".cmd" || extension == ".bat")
            {
                info.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
                info.Arguments = "/d /s /c \"\"" + launcher + "\" app-server --listen stdio://\"";
            }
            else if (extension == ".ps1")
            {
                info.FileName = "powershell.exe";
                info.Arguments = "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + launcher + "\" app-server --listen stdio://";
            }
            else
            {
                info.FileName = launcher;
                info.Arguments = "app-server --listen stdio://";
            }

            var started = new Process { StartInfo = info, EnableRaisingEvents = true };
            if (!started.Start())
                throw new InvalidOperationException("Codex app-server를 시작할 수 없습니다.");
            return started;
        }

        private static string FindCodexLauncher()
        {
            string overridePath = Environment.GetEnvironmentVariable("CODEX_TRAY_CODEX");
            if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
                return overridePath;

            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string package = Path.Combine(appData, "npm", "node_modules", "@openai", "codex");
            if (Directory.Exists(package))
            {
                try
                {
                    string native = Directory.EnumerateFiles(package, "codex.exe", SearchOption.AllDirectories).FirstOrDefault();
                    if (!string.IsNullOrEmpty(native))
                        return native;
                }
                catch { }
            }

            string command = Path.Combine(appData, "npm", "codex.cmd");
            if (File.Exists(command))
                return command;

            string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (string directory in path.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(directory))
                    continue;
                foreach (string name in new[] { "codex.exe", "codex.cmd", "codex.bat", "codex.ps1" })
                {
                    try
                    {
                        string candidate = Path.Combine(directory.Trim(), name);
                        if (File.Exists(candidate))
                            return candidate;
                    }
                    catch { }
                }
            }

            throw new FileNotFoundException("Codex CLI를 찾을 수 없습니다. Codex CLI를 설치하거나 CODEX_TRAY_CODEX 환경 변수를 설정하세요.");
        }

        private void ThrowIfDisposed()
        {
            if (disposed)
                throw new ObjectDisposedException("CodexAppServerClient");
            if (process.HasExited)
                throw new InvalidOperationException("Codex app-server가 예기치 않게 종료되었습니다.");
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            try { process.StandardInput.Close(); } catch { }
            try
            {
                if (!process.HasExited)
                    process.Kill();
            }
            catch { }
            try { process.Dispose(); } catch { }
        }
    }

    internal static class LocalSessionReader
    {
        private const int TailBytes = 2 * 1024 * 1024;

        public static LocalSnapshot ReadLatest()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "sessions");
            if (!Directory.Exists(root))
                return new LocalSnapshot();

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories)
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .Take(16)
                    .ToArray();
            }
            catch
            {
                return new LocalSnapshot();
            }

            var serializer = new JavaScriptSerializer { MaxJsonLength = 10 * 1024 * 1024 };
            LocalSnapshot best = null;
            DateTime bestTime = DateTime.MinValue;
            foreach (string file in files)
            {
                foreach (string line in ReadTailTokenLines(file))
                {
                    Dictionary<string, object> rootObject;
                    try { rootObject = serializer.DeserializeObject(line) as Dictionary<string, object>; }
                    catch { continue; }
                    if (rootObject == null)
                        continue;

                    DateTime eventTime;
                    if (!DateTime.TryParse(JsonValues.String(rootObject, "timestamp"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out eventTime))
                        continue;
                    if (eventTime <= bestTime)
                        continue;

                    var parsed = ParseTokenEvent(rootObject, file, eventTime);
                    if (parsed == null)
                        continue;
                    best = parsed;
                    bestTime = eventTime;
                }
            }
            return best ?? new LocalSnapshot();
        }

        private static IEnumerable<string> ReadTailTokenLines(string path)
        {
            var results = new List<string>();
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                {
                    long start = Math.Max(0, stream.Length - TailBytes);
                    stream.Seek(start, SeekOrigin.Begin);
                    using (var reader = new StreamReader(stream, Encoding.UTF8, true, 4096))
                    {
                        if (start > 0)
                            reader.ReadLine();
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (line.IndexOf("\"type\":\"token_count\"", StringComparison.Ordinal) >= 0)
                                results.Add(line);
                        }
                    }
                }
            }
            catch { }
            return results;
        }

        private static LocalSnapshot ParseTokenEvent(Dictionary<string, object> root, string path, DateTime eventTime)
        {
            var payload = JsonValues.Dict(JsonValues.Get(root, "payload"));
            if (JsonValues.String(payload, "type") != "token_count")
                return null;

            var snapshot = new LocalSnapshot
            {
                EventTime = eventTime.ToLocalTime(),
                SourceFile = path
            };

            var info = JsonValues.Dict(JsonValues.Get(payload, "info"));
            var lastUsage = JsonValues.Dict(JsonValues.Get(info, "last_token_usage"));
            var used = JsonValues.Long(lastUsage, "total_tokens");
            var window = JsonValues.Long(info, "model_context_window");
            if (used.HasValue && window.HasValue && window.Value > 0)
            {
                long remaining = Math.Max(0, window.Value - used.Value);
                snapshot.ContextWindowTokens = window.Value;
                snapshot.ContextRemainingTokens = remaining;
                snapshot.ContextRemainingPercent = (int)Math.Max(0, Math.Min(100,
                    Math.Round(100.0 * remaining / window.Value)));
            }

            var rateLimits = JsonValues.Dict(JsonValues.Get(payload, "rate_limits"));
            if (rateLimits != null)
            {
                snapshot.PlanType = JsonValues.String(rateLimits, "plan_type");
                AddLocalWindow(snapshot.AccountWindows,
                    RateWindowParser.ParseSnake(JsonValues.Dict(JsonValues.Get(rateLimits, "primary"))));
                AddLocalWindow(snapshot.AccountWindows,
                    RateWindowParser.ParseSnake(JsonValues.Dict(JsonValues.Get(rateLimits, "secondary"))));
            }

            return snapshot;
        }

        private static void AddLocalWindow(List<RateWindow> windows, RateWindow window)
        {
            if (window != null)
                windows.Add(window);
        }
    }

    internal sealed class UsageMonitor : IDisposable
    {
        private readonly ManualResetEvent stopEvent = new ManualResetEvent(false);
        private readonly AutoResetEvent refreshEvent = new AutoResetEvent(false);
        private readonly object snapshotLock = new object();
        private readonly Thread thread;
        private CombinedSnapshot snapshot;
        private int version;
        private CodexAppServerClient client;

        public UsageMonitor()
        {
            thread = new Thread(Loop) { IsBackground = true, Name = "Codex usage monitor" };
            thread.Start();
        }

        public int Version
        {
            get { lock (snapshotLock) return version; }
        }

        public CombinedSnapshot GetSnapshot()
        {
            lock (snapshotLock) return snapshot;
        }

        public void Refresh()
        {
            refreshEvent.Set();
        }

        private void Loop()
        {
            while (!stopEvent.WaitOne(0))
            {
                var local = LocalSessionReader.ReadLatest();
                if (stopEvent.WaitOne(0)) break;
                AccountSnapshot account;
                try
                {
                    if (client == null)
                        client = new CodexAppServerClient();
                    if (stopEvent.WaitOne(0)) break;
                    account = client.FetchRateLimits();
                }
                catch (Exception ex)
                {
                    DisposeClient();
                    account = new AccountSnapshot
                    {
                        IsLive = false,
                        Error = CleanError(ex.Message),
                        FetchedAt = DateTime.Now,
                        PlanType = local.PlanType
                    };
                    foreach (var item in local.AccountWindows)
                        account.Windows.Add(item);
                }

                lock (snapshotLock)
                {
                    snapshot = new CombinedSnapshot { Account = account, Local = local };
                    version++;
                }

                int selected = WaitHandle.WaitAny(new WaitHandle[] { stopEvent, refreshEvent }, 60000);
                if (selected == 0)
                    break;
            }
            DisposeClient();
            stopEvent.Dispose();
            refreshEvent.Dispose();
        }

        private static string CleanError(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return "사용량을 조회하지 못했습니다.";
            string oneLine = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return oneLine.Length <= 100 ? oneLine : oneLine.Substring(0, 100) + "…";
        }

        private void DisposeClient()
        {
            var current = client;
            client = null;
            if (current != null)
                current.Dispose();
        }

        public void Dispose()
        {
            stopEvent.Set();
            var current = client;
            if (current != null)
                current.Dispose();
            thread.Join(250);
        }
    }

    internal static class ClaudeLimits
    {
        public static List<RateWindow> Fetch()
        {
            return Fetch(CancellationToken.None);
        }

        public static List<RateWindow> Fetch(CancellationToken token)
        {
            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "bin", "claude.exe");
            var start = new ProcessStartInfo
            {
                FileName = File.Exists(exe) ? exe : "claude.exe",
                Arguments = "-p --input-format stream-json --output-format stream-json --verbose " +
                    "--no-session-persistence --strict-mcp-config --setting-sources \"\" --tools \"\"",
                WorkingDirectory = Path.GetTempPath(),
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            token.ThrowIfCancellationRequested();
            using (var process = Process.Start(start))
            using (token.Register(delegate
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }))
            {
                process.BeginErrorReadLine();
                var output = Task.Factory.StartNew(() => process.StandardOutput.ReadToEnd());
                using (var input = process.StandardInput)
                    input.WriteLine("{\"type\":\"control_request\",\"request_id\":\"tray\",\"request\":{\"subtype\":\"get_usage\"}}");
                if (!process.WaitForExit(20000))
                {
                    process.Kill();
                    throw new TimeoutException();
                }
                if (!output.Wait(2000)) throw new TimeoutException();
                return Parse(output.Result);
            }
        }

        public static List<RateWindow> Parse(string output)
        {
            var result = new List<RateWindow>();
            foreach (string line in output.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var message = JsonValues.Dict(new JavaScriptSerializer().DeserializeObject(line));
                var envelope = JsonValues.Dict(JsonValues.Get(message, "response"));
                if (JsonValues.String(envelope, "request_id") != "tray" ||
                    JsonValues.String(envelope, "subtype") != "success") continue;
                var response = JsonValues.Dict(JsonValues.Get(envelope, "response"));
                var root = JsonValues.Dict(JsonValues.Get(response, "rate_limits"));
                long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
                foreach (string key in new[] { "five_hour", "seven_day" })
                {
                    var value = JsonValues.Dict(JsonValues.Get(root, key));
                    int? used = JsonValues.Int(value, "utilization");
                    DateTimeOffset date;
                    long? reset = null;
                    if (DateTimeOffset.TryParse(JsonValues.String(value, "resets_at"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out date))
                        reset = (long)(date.UtcDateTime - new DateTime(1970, 1, 1)).TotalSeconds;
                    if (used >= 0 && used <= 100 && (reset > now || (!reset.HasValue && used == 0)))
                        result.Add(new RateWindow { Label = key == "five_hour" ? "5시간" : "주간",
                            DurationMinutes = key == "five_hour" ? 300 : 10080,
                            UsedPercent = used.Value, ResetsAt = reset });
                }
                break;
            }
            return result;
        }
    }

    internal sealed class UsageMenu : ContextMenuStrip
    {
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);

        private readonly System.Windows.Forms.Timer outsideClick = new System.Windows.Forms.Timer { Interval = 25 };

        public UsageMenu()
        {
            AutoClose = true;
            outsideClick.Tick += delegate
            {
                if (Control.MouseButtons != MouseButtons.None)
                    CloseIfOutside(Cursor.Position);
            };
        }

        internal void CloseIfOutside(Point point)
        {
            if (!Bounds.Contains(point) && !Items.OfType<ToolStripDropDownItem>().Any(item =>
                item.HasDropDownItems && item.DropDown.Visible && item.DropDown.Bounds.Contains(point)))
                Close(ToolStripDropDownCloseReason.AppClicked);
        }

        protected override void OnOpening(System.ComponentModel.CancelEventArgs e)
        {
            // The taskbar badge normally uses WS_EX_NOACTIVATE.
            if (SourceControl is UsageBadgeForm)
                SetForegroundWindow(SourceControl.Handle);
            base.OnOpening(e);
        }

        protected override void OnOpened(EventArgs e)
        {
            base.OnOpened(e);
            outsideClick.Start();
        }

        protected override void OnClosed(ToolStripDropDownClosedEventArgs e)
        {
            outsideClick.Stop();
            base.OnClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) outsideClick.Dispose();
            base.Dispose(disposing);
        }
    }

    internal sealed class TrayApplicationContext : ApplicationContext
    {
        private readonly ToolStripMenuItem claudeInfo = DisabledItem("Claude 조회 중…");
        private readonly ToolStripMenuItem claudeFiveHour = DisabledItem("");
        private readonly ToolStripMenuItem claudeWeekly = DisabledItem("");
        private Task<List<RateWindow>> claudeTask;
        private DateTime nextClaudeRefresh;
        private DateTime lastClaudeRefresh;
        private List<RateWindow> claudeWindows = new List<RateWindow>();
        private const string StartupValueName = "CodexUsageTray";
        private readonly NotifyIcon notifyIcon;
        private UsageMonitor monitor;
        private CancellationTokenSource claudeStop;
        private readonly ToolStripItem[] codexRows;
        private readonly ToolStripItem[] claudeRows;
        private readonly System.Windows.Forms.Timer uiTimer;
        private readonly ToolStripMenuItem firstWindowItem;
        private readonly ToolStripMenuItem secondWindowItem;
        private readonly ToolStripMenuItem contextItem;
        private readonly ToolStripMenuItem resetCreditsItem;
        private readonly ToolStripMenuItem resetTimeItem;
        private readonly ToolStripMenuItem statusItem;
        private readonly ToolStripMenuItem refreshItem;
        private readonly ToolStripMenuItem startupItem;
        private readonly List<UsageBadgeForm> badges;
        private int seenVersion = -1;
        private CombinedSnapshot current;
        private Icon currentIcon;

        public TrayApplicationContext() : this(Screen.AllScreens.Select(screen => screen.DeviceName)) { }

        internal TrayApplicationContext(IEnumerable<string> deviceNames)
        {
            firstWindowItem = DisabledItem("계정 한도: 조회 중…");
            secondWindowItem = DisabledItem(string.Empty);
            secondWindowItem.Visible = false;
            contextItem = DisabledItem("현재 작업: 조회 중…");
            resetCreditsItem = DisabledItem("초기화권: 조회 중…");
            resetTimeItem = DisabledItem("다음 초기화: 조회 중…");
            statusItem = DisabledItem("Codex에 연결 중…");

            refreshItem = new ToolStripMenuItem("지금 새로고침");
            refreshItem.Click += delegate { RefreshActive(); };

            startupItem = new ToolStripMenuItem("Windows 시작 시 실행");
            startupItem.Checked = StartupRegistration.IsEnabled(StartupValueName);
            startupItem.Click += ToggleStartup;

            var resetPositionsItem = new ToolStripMenuItem("배지 위치 초기화");
            resetPositionsItem.Click += delegate
            {
                foreach (var screenBadge in badges)
                    screenBadge.ResetPosition();
            };

            var exitItem = new ToolStripMenuItem("종료");
            exitItem.Click += delegate { ExitThread(); };

            var menu = new UsageMenu();
            var lockItem = new ToolStripMenuItem("이 화면 배지 위치 고정");
            var coordinatesItem = new ToolStripMenuItem("이 화면 배지 좌표 입력…");
            var limitItem = new ToolStripMenuItem("이 화면 표시 한도");
            var autoItem = new ToolStripMenuItem("자동 (잔여율이 낮은 한도)");
            var fiveHourItem = new ToolStripMenuItem("5시간 제한");
            var weeklyItem = new ToolStripMenuItem("주간 제한");
            limitItem.DropDownItems.AddRange(new ToolStripItem[] { autoItem, fiveHourItem, weeklyItem });
            UsageBadgeForm selectedBadge = null;
            var services = new ToolStripMenuItem("이 화면 표시 서비스");
            foreach (BadgeServices mode in Enum.GetValues(typeof(BadgeServices)))
            {
                var choice = mode;
                var option = new ToolStripMenuItem(choice == BadgeServices.Both ? "둘 다" :
                    choice == BadgeServices.Codex ? "Codex만" : "Claude만") { Tag = choice };
                option.Click += delegate
                {
                    if (selectedBadge != null) selectedBadge.SetServices(choice);
                    else foreach (var badge in badges) badge.SetServices(choice);
                    ApplyServices();
                };
                services.DropDownItems.Add(option);
            }
            var sizes = new ToolStripMenuItem("이 화면 배지 크기");
            foreach (int percent in UsageBadgeForm.ScaleOptions)
            {
                int choice = percent;
                var option = new ToolStripMenuItem(choice == 100 ? "100% (기본)" : choice + "%") { Tag = choice };
                option.Click += delegate
                {
                    if (selectedBadge != null) selectedBadge.SetScalePercent(choice);
                    else foreach (var badge in badges) badge.SetScalePercent(choice);
                };
                sizes.DropDownItems.Add(option);
            }
            menu.Opening += delegate
            {
                selectedBadge = menu.SourceControl as UsageBadgeForm;
                sizes.Text = selectedBadge == null ? "모든 화면 배지 크기" : "이 화면 배지 크기";
                foreach (ToolStripMenuItem option in sizes.DropDownItems)
                {
                    int percent = (int)option.Tag;
                    option.Checked = selectedBadge != null ? selectedBadge.ScalePercent == percent :
                        badges.All(badge => badge.ScalePercent == percent);
                }
                services.Text = selectedBadge == null ? "모든 화면 표시 서비스" : "이 화면 표시 서비스";
                foreach (ToolStripMenuItem option in services.DropDownItems)
                {
                    var choice = (BadgeServices)option.Tag;
                    option.Checked = selectedBadge != null ? selectedBadge.Services == choice :
                        badges.All(badge => badge.Services == choice);
                }
                lockItem.Enabled = coordinatesItem.Enabled = limitItem.Enabled = selectedBadge != null;
                lockItem.Checked = selectedBadge != null && selectedBadge.PositionLocked;
                autoItem.Checked = selectedBadge != null && selectedBadge.LimitDuration == 0;
                fiveHourItem.Checked = selectedBadge != null && selectedBadge.LimitDuration == 300;
                weeklyItem.Checked = selectedBadge != null && selectedBadge.LimitDuration == 10080;
            };
            lockItem.Click += delegate { if (selectedBadge != null) selectedBadge.PositionLocked = !selectedBadge.PositionLocked; };
            coordinatesItem.Click += delegate { if (selectedBadge != null) selectedBadge.EditPosition(); };
            autoItem.Click += delegate { if (selectedBadge != null) { selectedBadge.SetLimitDuration(0); RenderSnapshot(); } };
            fiveHourItem.Click += delegate { if (selectedBadge != null) { selectedBadge.SetLimitDuration(300); RenderSnapshot(); } };
            weeklyItem.Click += delegate { if (selectedBadge != null) { selectedBadge.SetLimitDuration(10080); RenderSnapshot(); } };
            codexRows = new ToolStripItem[] { Heading("Codex 사용량"), firstWindowItem, secondWindowItem,
                contextItem, resetCreditsItem, resetTimeItem, new ToolStripSeparator(), statusItem, new ToolStripSeparator() };
            claudeRows = new ToolStripItem[] { Heading("Claude 잔여 한도"), claudeFiveHour, claudeWeekly,
                claudeInfo, new ToolStripSeparator() };
            menu.Items.AddRange(codexRows);
            menu.Items.AddRange(claudeRows);
            menu.Items.Add(refreshItem);
            menu.Items.Add(startupItem);
            menu.Items.Add(lockItem);
            menu.Items.Add(coordinatesItem);
            menu.Items.Add(services);
            menu.Items.Add(sizes);
            menu.Items.Add(limitItem);
            menu.Items.Add(resetPositionsItem);
            menu.Items.Add(exitItem);

            currentIcon = TrayIconRenderer.Create(null);
            notifyIcon = new NotifyIcon
            {
                Icon = currentIcon,
                Text = "사용량 조회 중",
                ContextMenuStrip = menu,
                Visible = true
            };
            notifyIcon.DoubleClick += delegate { RefreshActive(); };

            badges = new List<UsageBadgeForm>();
            foreach (string deviceName in deviceNames)
            {
                var screenBadge = new UsageBadgeForm(menu, deviceName);
                screenBadge.Show();
                badges.Add(screenBadge);
            }
            uiTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            uiTimer.Tick += UpdateUi;
            uiTimer.Start();
            ApplyServices();
        }

        private void RefreshActive()
        {
            if (monitor != null)
            {
                statusItem.Text = "새로고침 중…";
                monitor.Refresh();
            }
            RefreshClaude();
            refreshItem.Enabled = false;
        }

        private void ApplyServices()
        {
            bool codex = badges.Any(b => b.Services != BadgeServices.Claude);
            bool claude = badges.Any(b => b.Services != BadgeServices.Codex);
            if (codex != (monitor != null))
            {
                if (codex)
                {
                    seenVersion = 0;
                    firstWindowItem.Text = "계정 한도: 조회 중…";
                    contextItem.Text = "현재 작업: 조회 중…";
                    resetCreditsItem.Text = "초기화권: 조회 중…";
                    resetTimeItem.Text = "다음 초기화: 조회 중…";
                    statusItem.Text = "Codex에 연결 중…";
                    notifyIcon.Text = "Codex 사용량 조회 중";
                    ReplaceIcon(TrayIconRenderer.Create(null));
                    monitor = new UsageMonitor();
                }
                else
                {
                    monitor.Dispose();
                    monitor = null;
                    current = null;
                }
            }
            if (claude && claudeStop == null)
            {
                claudeStop = new CancellationTokenSource();
                claudeInfo.Text = "Claude 조회 중…";
                RefreshClaude();
            }
            else if (!claude) StopClaude();

            foreach (var row in codexRows) row.Visible = codex;
            secondWindowItem.Visible = current != null && current.Account.Windows.Count > 1;
            foreach (var row in claudeRows) row.Visible = claude;
            refreshItem.Enabled = true;
            RenderSnapshot();
        }

        private void StopClaude()
        {
            if (claudeStop == null) return;
            claudeStop.Cancel();
            claudeStop.Dispose();
            claudeStop = null;
            claudeTask = null;
            claudeWindows.Clear();
        }

        private static ToolStripMenuItem Heading(string text)
        {
            return new ToolStripMenuItem(text) { Enabled = false, Font = new Font(SystemFonts.MenuFont, FontStyle.Bold) };
        }

        private static ToolStripMenuItem DisabledItem(string text)
        {
            return new ToolStripMenuItem(text) { Enabled = false };
        }

        private void UpdateUi(object sender, EventArgs args)
        {
            if (claudeTask != null && claudeTask.IsCompleted)
                FinishClaude();
            if (claudeStop != null && DateTime.UtcNow >= nextClaudeRefresh)
                RefreshClaude();
            if (monitor == null) return;
            int version = monitor.Version;
            if (version != seenVersion)
            {
                seenVersion = version;
                current = monitor.GetSnapshot();
                refreshItem.Enabled = true;
                RenderSnapshot();
            }
            else if (current != null && DateTime.Now.Second % 15 == 0)
            {
                RenderResetTime();
            }
        }

        private void RefreshClaude()
        {
            if (claudeStop == null || claudeTask != null) return;
            var token = claudeStop.Token;
            nextClaudeRefresh = DateTime.UtcNow.AddMinutes(1);
            claudeTask = Task.Factory.StartNew(() =>
            {
                try { return ClaudeLimits.Fetch(token); }
                catch (Exception) { return new List<RateWindow>(); }
            });
        }

        private void FinishClaude()
        {
            bool failed = claudeTask.Result.Count == 0;
            if (!failed)
            {
                claudeWindows = claudeTask.Result;
                lastClaudeRefresh = DateTime.Now;
            }
            else
            {
                long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
                claudeWindows.RemoveAll(w => w.ResetsAt <= now || DateTime.Now - lastClaudeRefresh > TimeSpan.FromMinutes(10));
                nextClaudeRefresh = DateTime.UtcNow.AddMinutes(3);
            }
            claudeTask = null;
            claudeInfo.Text = claudeWindows.Count == 0 ? "조회 실패 · Claude Code 버전과 로그인 확인" :
                (failed ? "조회 실패 · 최근 수신 " : "최근 수신 ") + lastClaudeRefresh.ToString("HH:mm:ss");
            if (monitor == null) refreshItem.Enabled = true;
            RenderClaude();
        }

        private void RenderClaude()
        {
            SetClaudeRow(claudeFiveHour, 300);
            SetClaudeRow(claudeWeekly, 10080);
            foreach (var badge in badges)
                badge.SetClaude(claudeWindows);
            if (monitor == null)
            {
                var window = UsageBadgeForm.SelectWindow(claudeWindows, 0);
                ReplaceIcon(TrayIconRenderer.Create(window == null ? (int?)null : window.RemainingPercent));
                notifyIcon.Text = window == null ? claudeInfo.Text : "Claude " + window.RemainingPercent + "%";
            }
        }

        private void SetClaudeRow(ToolStripMenuItem row, int minutes)
        {
            var w = UsageBadgeForm.SelectWindow(claudeWindows, minutes);
            row.Visible = w != null;
            if (w == null) return;
            row.Text = w.Label + " 한도 잔여: " + w.RemainingPercent + "%" +
                (w.ResetsAt.HasValue ? " · 초기화 " +
                new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(w.ResetsAt.Value)
                    .ToLocalTime().ToString("MM/dd HH:mm") : "");
        }

        private void RenderSnapshot()
        {
            RenderClaude();
            if (current == null || current.Account == null || current.Local == null)
            {
                foreach (var badge in badges) badge.SetUsage(new List<RateWindow>());
                return;
            }

            var windows = current.Account.Windows;
            firstWindowItem.Text = windows.Count > 0
                ? windows[0].Label + " 한도 잔여: " + windows[0].RemainingPercent + "%"
                : "계정 한도: 정보 없음";

            secondWindowItem.Visible = windows.Count > 1;
            if (windows.Count > 1)
                secondWindowItem.Text = windows[1].Label + " 한도 잔여: " + windows[1].RemainingPercent + "%";

            if (current.Local.ContextRemainingPercent.HasValue)
            {
                contextItem.Text = "현재 작업 컨텍스트: " + current.Local.ContextRemainingPercent.Value + "% · " +
                    FormatTokens(current.Local.ContextRemainingTokens) + " 남음";
            }
            else
            {
                contextItem.Text = "현재 작업 컨텍스트: 정보 없음";
            }

            resetCreditsItem.Text = current.Account.ResetCreditCount.HasValue
                ? "세션 초기화권: " + current.Account.ResetCreditCount.Value + "개"
                : "세션 초기화권: 정보 없음";

            statusItem.Text = current.Account.IsLive
                ? "마지막 갱신: " + current.Account.FetchedAt.ToString("HH:mm:ss")
                : "로컬 로그 사용 중 · " + (current.Account.Error ?? "연결 실패");

            RenderResetTime();

            RateWindow badgeWindow = windows.OrderBy(item => item.RemainingPercent).FirstOrDefault();
            int? iconPercent = badgeWindow != null
                ? (int?)badgeWindow.RemainingPercent
                : current.Local.ContextRemainingPercent;
            ReplaceIcon(TrayIconRenderer.Create(iconPercent));
            foreach (var screenBadge in badges)
                screenBadge.SetUsage(windows);

            string rateText = iconPercent.HasValue ? iconPercent.Value + "%" : "?";
            string contextText = current.Local.ContextRemainingPercent.HasValue
                ? current.Local.ContextRemainingPercent.Value + "%"
                : "?";
            string creditText = current.Account.ResetCreditCount.HasValue
                ? current.Account.ResetCreditCount.Value.ToString(CultureInfo.InvariantCulture)
                : "?";
            notifyIcon.Text = TrimTooltip("Codex " + rateText + " | 컨텍스트 " + contextText + " | 초기화권 " + creditText + "개");
        }

        private void RenderResetTime()
        {
            if (current == null || current.Account == null)
                return;
            var reset = current.Account.Windows.Where(item => item.ResetsAt.HasValue)
                .OrderBy(item => item.ResetsAt.Value).FirstOrDefault();
            if (reset == null)
            {
                resetTimeItem.Text = "다음 초기화: 정보 없음";
                return;
            }

            DateTime local = UnixTime(reset.ResetsAt.Value).ToLocalTime();
            TimeSpan remaining = local - DateTime.Now;
            resetTimeItem.Text = "다음 초기화: " + local.ToString("M월 d일 HH:mm") + " · " + FormatDuration(remaining);
        }

        private static string FormatDuration(TimeSpan value)
        {
            if (value.TotalSeconds <= 0)
                return "곧 초기화";
            if (value.TotalDays >= 1)
                return (int)value.TotalDays + "일 " + value.Hours + "시간 후";
            if (value.TotalHours >= 1)
                return (int)value.TotalHours + "시간 " + value.Minutes + "분 후";
            return Math.Max(1, value.Minutes) + "분 후";
        }

        private static DateTime UnixTime(long seconds)
        {
            return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds);
        }

        private static string FormatTokens(long? tokens)
        {
            if (!tokens.HasValue)
                return "?";
            if (tokens.Value >= 1000000)
                return (tokens.Value / 1000000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M 토큰";
            if (tokens.Value >= 1000)
                return (tokens.Value / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + "K 토큰";
            return tokens.Value.ToString("N0", CultureInfo.InvariantCulture) + " 토큰";
        }

        private static string TrimTooltip(string value)
        {
            return value.Length <= 63 ? value : value.Substring(0, 63);
        }

        private void ReplaceIcon(Icon next)
        {
            notifyIcon.Icon = next;
            var old = currentIcon;
            currentIcon = next;
            if (old != null)
                old.Dispose();
        }

        private void ToggleStartup(object sender, EventArgs args)
        {
            try
            {
                bool enable = !StartupRegistration.IsEnabled(StartupValueName);
                StartupRegistration.SetEnabled(StartupValueName, enable);
                startupItem.Checked = enable;
            }
            catch (Exception ex)
            {
                notifyIcon.ShowBalloonTip(4000, "Codex 사용량",
                    "시작 프로그램 설정을 바꾸지 못했습니다: " + ex.Message, ToolTipIcon.Warning);
            }
        }

        protected override void ExitThreadCore()
        {
            uiTimer.Stop();
            if (monitor != null) monitor.Dispose();
            StopClaude();
            foreach (var screenBadge in badges)
            {
                screenBadge.Close();
                screenBadge.Dispose();
            }
            notifyIcon.Visible = false;
            notifyIcon.Dispose();
            if (currentIcon != null)
                currentIcon.Dispose();
            base.ExitThreadCore();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (uiTimer != null)
                    uiTimer.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal enum BadgeServices { Both, Codex, Claude }

    internal sealed class UsageBadgeForm : Form
    {
        public static readonly int[] ScaleOptions = { 75, 90, 100, 110, 125, 150, 175, 200 };
        public int ScalePercent { get; private set; }
        private float Factor { get { return ScalePercent / 100f; } }
        private int Pixels(int size) { return (int)Math.Round(size * Factor, MidpointRounding.AwayFromZero); }
        private int ColumnWidth { get { return Pixels(84); } }
        public BadgeServices Services { get; private set; }
        private int BadgeWidth { get { return Services == BadgeServices.Both ? ColumnWidth * 2 : ColumnWidth; } }
        private RateWindow codex;
        private RateWindow claude;

        public void SetClaude(List<RateWindow> windows)
        {
            claude = SelectWindow(windows, LimitDuration);
            Invalidate();
        }
        private readonly string screenDeviceName;
        private Font regularFont;
        private Font boldFont;
        private Font fullPercentFont;
        private readonly System.Windows.Forms.Timer positionTimer;
        private Point? savedOffset;
        private Point dragStartCursor;
        private Point dragStartLocation;
        private bool dragging;
        private bool editingPosition;
        public bool PositionLocked { get; set; }
        public int LimitDuration { get; private set; }

        public UsageBadgeForm(ContextMenuStrip menu, string deviceName)
        {
            screenDeviceName = deviceName;
            savedOffset = BadgePositionStore.Load(deviceName);
            LimitDuration = BadgePositionStore.LoadLimit(deviceName);
            PositionLocked = true;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.FromArgb(9, 10, 13);
            Services = BadgePositionStore.LoadServices(deviceName);
            ApplyScale(BadgePositionStore.LoadScale(deviceName));
            ContextMenuStrip = menu;
            DoubleBuffered = true;
            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "Codex Usage Badge " + deviceName;
            TopMost = true;

            UpdateShape();
            Reposition();
            if (!savedOffset.HasValue)
            {
                Rectangle bounds = GetScreen().Bounds;
                SavePosition(new Point(Left - bounds.Left, Top - bounds.Top));
            }
            SystemEvents.DisplaySettingsChanged += HandleDisplaySettingsChanged;
            positionTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            positionTimer.Tick += delegate
            {
                if (!savedOffset.HasValue)
                    Reposition();
                else if (!dragging && !editingPosition && (ContextMenuStrip == null || !ContextMenuStrip.Visible))
                    NativeWindowPosition.KeepOnTop(Handle);
            };
            positionTimer.Start();
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                const int WsExToolWindow = 0x00000080;
                const int WsExNoActivate = 0x08000000;
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= WsExToolWindow | WsExNoActivate;
                return parameters;
            }
        }

        public void SetUsage(List<RateWindow> windows)
        {
            codex = SelectWindow(windows, LimitDuration);
            Invalidate();
        }

        public static RateWindow SelectWindow(List<RateWindow> windows, int duration)
        {
            return duration == 0 ? windows.OrderBy(item => item.RemainingPercent).FirstOrDefault()
                : windows.FirstOrDefault(item => item.DurationMinutes == duration);
        }

        private void ApplyScale(int percent)
        {
            ScalePercent = percent;
            if (regularFont != null) regularFont.Dispose();
            if (boldFont != null) boldFont.Dispose();
            if (fullPercentFont != null) fullPercentFont.Dispose();
            fullPercentFont = new Font("Segoe UI", 9f * Factor, FontStyle.Regular, GraphicsUnit.Pixel);
            regularFont = new Font("Segoe UI", 10f * Factor, FontStyle.Regular, GraphicsUnit.Pixel);
            boldFont = new Font("Segoe UI", 10f * Factor, FontStyle.Bold, GraphicsUnit.Pixel);
            ClientSize = new Size(BadgeWidth, Pixels(42));
        }

        public void SetScalePercent(int percent)
        {
            try
            {
                BadgePositionStore.SaveScale(screenDeviceName, percent);
                ApplyScale(percent);
                Reposition();
                Invalidate();
            }
            catch (Exception ex)
            {
                MessageBox.Show("배지 크기를 변경하지 못했습니다: " + ex.Message, "사용량",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        public void SetServices(BadgeServices services)
        {
            try
            {
                BadgePositionStore.SaveServices(screenDeviceName, services);
                Services = services;
                Width = BadgeWidth;
                Reposition();
                Invalidate();
            }
            catch (Exception ex)
            {
                MessageBox.Show("표시 서비스를 저장하지 못했습니다: " + ex.Message, "사용량",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        public void SetLimitDuration(int duration)
        {
            try
            {
                BadgePositionStore.SaveLimit(screenDeviceName, duration);
                LimitDuration = duration;
            }
            catch (Exception ex)
            {
                MessageBox.Show("한도 선택을 저장하지 못했습니다: " + ex.Message, "Codex 사용량",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || PositionLocked)
                return;
            dragging = true;
            dragStartCursor = Cursor.Position;
            dragStartLocation = Location;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!dragging)
                return;
            Point cursor = Cursor.Position;
            Point position = ClampToScreen(new Point(dragStartLocation.X + cursor.X - dragStartCursor.X,
                dragStartLocation.Y + cursor.Y - dragStartCursor.Y));
            NativeWindowPosition.SetTopMost(Handle, position.X, position.Y, Width, Height);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!dragging || e.Button != MouseButtons.Left)
                return;
            dragging = false;
            Capture = false;
            Rectangle bounds = GetScreen().Bounds;
            SavePosition(new Point(Left - bounds.Left, Top - bounds.Top));
        }

        private void SavePosition(Point offset)
        {
            try
            {
                BadgePositionStore.Save(screenDeviceName, offset);
                savedOffset = offset;
                Reposition();
            }
            catch (Exception ex)
            {
                Reposition();
                MessageBox.Show("배지 위치를 저장하지 못했습니다: " + ex.Message, "Codex 사용량",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        public static Point NudgePosition(Point position, Keys key, Size maximum)
        {
            switch (key)
            {
                case Keys.Left: position.X--; break;
                case Keys.Right: position.X++; break;
                case Keys.Up: position.Y--; break;
                case Keys.Down: position.Y++; break;
            }
            return new Point(Math.Max(0, Math.Min(position.X, maximum.Width)),
                Math.Max(0, Math.Min(position.Y, maximum.Height)));
        }

        public void EditPosition()
        {
            Rectangle bounds = GetScreen().Bounds;
            using (var dialog = new PositionDialog { Text = "배지 좌표 (화면 왼쪽 위 기준)", ClientSize = new Size(300, 185),
                FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.Manual,
                Location = new Point(bounds.Left + (bounds.Width - 300) / 2, bounds.Top + (bounds.Height - 185) / 2),
                MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false, TopMost = true })
            using (var xInput = new NumericUpDown { Left = 95, Top = 20, Width = 175, Minimum = 0,
                Maximum = Math.Max(0, bounds.Width - Width), Value = Math.Max(0, Math.Min(Left - bounds.Left, Math.Max(0, bounds.Width - Width))) })
            using (var yInput = new NumericUpDown { Left = 95, Top = 58, Width = 175, Minimum = 0,
                Maximum = Math.Max(0, bounds.Height - Height), Value = Math.Max(0, Math.Min(Top - bounds.Top, Math.Max(0, bounds.Height - Height))) })
            using (var ok = new Button { Text = "저장", Left = 110, Top = 140, Width = 75, DialogResult = DialogResult.OK })
            using (var cancel = new Button { Text = "취소", Left = 195, Top = 140, Width = 75, DialogResult = DialogResult.Cancel })
            {
                dialog.Controls.Add(new Label { Text = "X 좌표", Left = 20, Top = 23, AutoSize = true });
                dialog.Controls.Add(new Label { Text = "Y 좌표", Left = 20, Top = 61, AutoSize = true });
                dialog.Controls.Add(new Label { Text = "방향키: 1픽셀 이동 · Enter: 저장 · Esc: 취소", Left = 20, Top = 105, AutoSize = true });
                dialog.Controls.AddRange(new Control[] { xInput, yInput, ok, cancel });
                dialog.AcceptButton = ok;
                dialog.CancelButton = cancel;
                EventHandler preview = delegate
                {
                    NativeWindowPosition.SetTopMost(Handle, bounds.Left + (int)xInput.Value,
                        bounds.Top + (int)yInput.Value, Width, Height);
                };
                xInput.ValueChanged += preview;
                yInput.ValueChanged += preview;
                dialog.Nudge = delegate(Keys key)
                {
                    Point next = NudgePosition(new Point((int)xInput.Value, (int)yInput.Value), key,
                        new Size((int)xInput.Maximum, (int)yInput.Maximum));
                    xInput.Value = next.X;
                    yInput.Value = next.Y;
                };
                editingPosition = true;
                DialogResult result;
                try { result = dialog.ShowDialog(); }
                finally { editingPosition = false; }
                if (result == DialogResult.OK)
                {
                    SavePosition(new Point((int)xInput.Value, (int)yInput.Value));
                    PositionLocked = true;
                }
                else
                {
                    Reposition();
                }
            }
        }

        public void ResetPosition()
        {
            try { BadgePositionStore.Remove(screenDeviceName); }
            catch (Exception ex)
            {
                MessageBox.Show("배지 위치를 초기화하지 못했습니다: " + ex.Message, "Codex 사용량",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            savedOffset = null;
            Reposition();
            Rectangle bounds = GetScreen().Bounds;
            SavePosition(new Point(Left - bounds.Left, Top - bounds.Top));
            PositionLocked = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

            using (var border = new Pen(Color.FromArgb(78, 84, 91), 1f))
            {
                e.Graphics.DrawRoundedRectangle(border, new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), 10f * Factor);
                if (Services == BadgeServices.Both)
                    e.Graphics.DrawLine(border, ColumnWidth, Pixels(6), ColumnWidth, Height - Pixels(6));
            }
            if (Services != BadgeServices.Claude)
                DrawQuota(e.Graphics, 0, codex, Color.FromArgb(21, 31, 56), Color.FromArgb(71, 104, 185));
            if (Services != BadgeServices.Codex)
                DrawQuota(e.Graphics, Width - ColumnWidth, claude, Color.FromArgb(60, 33, 26), Color.FromArgb(232, 125, 89));
        }

        private void DrawQuota(Graphics graphics, int x, RateWindow window, Color trackColor, Color accent)
        {
            float center = x + ColumnWidth / 2f;
            var circle = new RectangleF(center - 12.75f * Factor, 2.25f * Factor, 25.5f * Factor, 25.5f * Factor);
            float stroke = 3f * Factor;
            using (var track = new Pen(trackColor, stroke))
            using (var progress = new Pen(accent, stroke))
            {
                graphics.DrawEllipse(track, circle);
                if (window != null && window.RemainingPercent == 100)
                    graphics.DrawEllipse(progress, circle);
                else if (window != null && window.RemainingPercent > 0)
                {
                    progress.StartCap = progress.EndCap = LineCap.Round;
                    // Leave room for both rounded ends so a nearly full ring still has a gap.
                    float cap = (float)(Math.Asin(stroke / circle.Width) * 180 / Math.PI);
                    graphics.DrawArc(progress, circle, -90 + cap,
                        Math.Max(0.1f, 3.6f * window.RemainingPercent - 2 * cap));
                }
            }
            string value = window == null ? "--" : window.RemainingPercent + "%";
            long? duration = window == null ? (long?)LimitDuration : window.DurationMinutes;
            string period = duration == 300 ? "5h" : duration == 10080 ? "7d" :
                window == null ? "" : window.Label;
            string caption = period + " reset --:--";
            if (window != null && window.ResetsAt.HasValue)
            {
                var reset = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                    .AddSeconds(window.ResetsAt.Value).ToLocalTime();
                caption = period + (duration == 10080 || reset.Date != DateTime.Today
                    ? reset.ToString(" MM'/'dd HH:mm") : reset.ToString(" 'reset at' HH:mm"));
            }
            var flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;
            TextRenderer.DrawText(graphics, value, value.Length == 4 ? fullPercentFont : boldFont,
                new Rectangle(x, 0, ColumnWidth, Pixels(30)), Color.White, flags);
            if (TextRenderer.MeasureText(graphics, caption, regularFont, Size.Empty, flags).Width > ColumnWidth - 2)
                caption = caption.Replace(" reset at ", " reset ");
            TextRenderer.DrawText(graphics, caption, regularFont, new Rectangle(x, Pixels(29), ColumnWidth, Height - Pixels(29)),
                Color.FromArgb(194, 195, 201), flags);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            UpdateShape();
        }

        private void UpdateShape()
        {
            if (Width <= 0 || Height <= 0 || ScalePercent == 0)
                return;
            using (var path = RoundedRectanglePath(new RectangleF(0, 0, Width, Height), 10f * Factor))
            {
                Region old = Region;
                Region = new Region(path);
                if (old != null)
                    old.Dispose();
            }
        }

        private static GraphicsPath RoundedRectanglePath(RectangleF bounds, float radius)
        {
            float diameter = radius * 2f;
            var path = new GraphicsPath();
            path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }

        private void HandleDisplaySettingsChanged(object sender, EventArgs args)
        {
            if (IsHandleCreated)
                BeginInvoke(new Action(Reposition));
        }

        private void Reposition()
        {
            if (dragging)
                return;
            if (savedOffset.HasValue)
            {
                Rectangle bounds = GetScreen().Bounds;
                Point position = ClampToScreen(new Point(bounds.Left + savedOffset.Value.X, bounds.Top + savedOffset.Value.Y));
                NativeWindowPosition.SetTopMost(Handle, position.X, position.Y, Width, Height);
                return;
            }
            Rectangle taskbar;
            Rectangle tray;
            bool hasTray;
            if (TaskbarPlacement.TryGetForScreen(screenDeviceName, out taskbar, out tray, out hasTray) &&
                taskbar.Width >= taskbar.Height)
            {
                int x = hasTray ? tray.Left - Width - 8 : taskbar.Right - Width - 12;
                int y = taskbar.Top + Math.Max(0, (taskbar.Height - Height) / 2);
                x = Math.Max(taskbar.Left + 8, x);
                NativeWindowPosition.SetTopMost(Handle, x, y, Width, Height);
                return;
            }

            Screen fallbackScreen = GetScreen();
            Rectangle area = fallbackScreen.WorkingArea;
            NativeWindowPosition.SetTopMost(Handle, area.Right - Width - 12, area.Bottom - Height - 10, Width, Height);
        }

        private Screen GetScreen()
        {
            return Screen.AllScreens.FirstOrDefault(item => item.DeviceName == screenDeviceName) ?? Screen.PrimaryScreen;
        }

        private Point ClampToScreen(Point position)
        {
            Rectangle bounds = GetScreen().Bounds;
            return new Point(Math.Max(bounds.Left, Math.Min(position.X, Math.Max(bounds.Left, bounds.Right - Width))),
                Math.Max(bounds.Top, Math.Min(position.Y, Math.Max(bounds.Top, bounds.Bottom - Height))));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                SystemEvents.DisplaySettingsChanged -= HandleDisplaySettingsChanged;
                positionTimer.Stop();
                positionTimer.Dispose();
                regularFont.Dispose();
                boldFont.Dispose();
                fullPercentFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class PositionDialog : Form
    {
        public Action<Keys> Nudge;

        protected override bool ProcessCmdKey(ref Message message, Keys keyData)
        {
            if (Nudge != null && (keyData == Keys.Left || keyData == Keys.Right || keyData == Keys.Up || keyData == Keys.Down))
            {
                Nudge(keyData);
                return true;
            }
            return base.ProcessCmdKey(ref message, keyData);
        }
    }

    internal static class BadgePositionStore
    {
        private const string KeyPath = "Software\\CodexUsageTray\\BadgePositions";
        private const string LimitKeyPath = "Software\\CodexUsageTray\\BadgeLimits";
        private const string ServicesKeyPath = "Software\\CodexUsageTray\\BadgeServices";
        private const string ScaleKeyPath = "Software\\CodexUsageTray\\BadgeScale";

        public static int LoadScale(string deviceName)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(ScaleKeyPath))
                {
                    object value = key == null ? null : key.GetValue(deviceName);
                    if (value is int && UsageBadgeForm.ScaleOptions.Contains((int)value)) return (int)value;
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            catch (IOException) { }
            return 100;
        }

        public static void SaveScale(string deviceName, int percent)
        {
            if (!UsageBadgeForm.ScaleOptions.Contains(percent)) throw new ArgumentOutOfRangeException("percent");
            using (var key = Registry.CurrentUser.CreateSubKey(ScaleKeyPath))
                key.SetValue(deviceName, percent, RegistryValueKind.DWord);
        }

        public static BadgeServices LoadServices(string deviceName)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(ServicesKeyPath))
                {
                    object value = key == null ? null : key.GetValue(deviceName);
                    if (value is int && Enum.IsDefined(typeof(BadgeServices), value))
                        return (BadgeServices)(int)value;
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            catch (IOException) { }
            return BadgeServices.Both;
        }

        public static void SaveServices(string deviceName, BadgeServices services)
        {
            if (!Enum.IsDefined(typeof(BadgeServices), services))
                throw new ArgumentOutOfRangeException("services");
            using (var key = Registry.CurrentUser.CreateSubKey(ServicesKeyPath))
                key.SetValue(deviceName, (int)services, RegistryValueKind.DWord);
        }

        public static int LoadLimit(string deviceName)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(LimitKeyPath, false))
                {
                    object value = key == null ? null : key.GetValue(deviceName);
                    if (value is int && ((int)value == 300 || (int)value == 10080))
                        return (int)value;
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            catch (IOException) { }
            return 0;
        }

        public static void SaveLimit(string deviceName, int duration)
        {
            if (duration != 0 && duration != 300 && duration != 10080)
                throw new ArgumentOutOfRangeException("duration");
            using (var key = Registry.CurrentUser.CreateSubKey(LimitKeyPath))
                key.SetValue(deviceName, duration, RegistryValueKind.DWord);
        }

        public static Point? Load(string deviceName)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(KeyPath, false))
                {
                    string value = key == null ? null : key.GetValue(deviceName) as string;
                    string[] parts = value == null ? new string[0] : value.Split(',');
                    int x, y;
                    if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out x) &&
                        int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out y))
                        return new Point(x, y);
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (System.Security.SecurityException) { }
            catch (IOException) { }
            return null;
        }

        public static void Save(string deviceName, Point position)
        {
            using (var key = Registry.CurrentUser.CreateSubKey(KeyPath))
                key.SetValue(deviceName, position.X.ToString(CultureInfo.InvariantCulture) + "," + position.Y.ToString(CultureInfo.InvariantCulture));
        }

        public static void Remove(string deviceName)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(KeyPath, true))
            {
                if (key != null)
                    key.DeleteValue(deviceName, false);
            }
        }
    }

    internal static class TaskbarPlacement
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumWindows(EnumWindowCallback callback, IntPtr parameter);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string className, string windowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, StringBuilder className, int maximumCount);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out NativeRect rectangle);

        private delegate bool EnumWindowCallback(IntPtr window, IntPtr parameter);

        public static bool TryGetForScreen(string deviceName, out Rectangle taskbar, out Rectangle tray, out bool hasTray)
        {
            taskbar = Rectangle.Empty;
            tray = Rectangle.Empty;
            hasTray = false;

            Screen targetScreen = Screen.AllScreens.FirstOrDefault(item => item.DeviceName == deviceName);
            if (targetScreen == null)
                return false;

            IntPtr taskbarWindow = IntPtr.Zero;
            EnumWindows(delegate(IntPtr candidate, IntPtr unused)
            {
                var className = new StringBuilder(128);
                GetClassName(candidate, className, className.Capacity);
                string value = className.ToString();
                if (value != "Shell_TrayWnd" && value != "Shell_SecondaryTrayWnd")
                    return true;

                NativeRect candidateRect;
                if (!GetWindowRect(candidate, out candidateRect))
                    return true;
                var bounds = Rectangle.FromLTRB(candidateRect.Left, candidateRect.Top, candidateRect.Right, candidateRect.Bottom);
                Point center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
                if (targetScreen.Bounds.Contains(center))
                {
                    taskbarWindow = candidate;
                    return false;
                }
                return true;
            }, IntPtr.Zero);

            if (taskbarWindow == IntPtr.Zero)
                return false;

            NativeRect taskbarRect;
            if (!GetWindowRect(taskbarWindow, out taskbarRect))
                return false;
            taskbar = Rectangle.FromLTRB(taskbarRect.Left, taskbarRect.Top, taskbarRect.Right, taskbarRect.Bottom);

            IntPtr trayWindow = FindWindowEx(taskbarWindow, IntPtr.Zero, "TrayNotifyWnd", null);
            NativeRect trayRect;
            if (trayWindow != IntPtr.Zero && GetWindowRect(trayWindow, out trayRect))
            {
                tray = Rectangle.FromLTRB(trayRect.Left, trayRect.Top, trayRect.Right, trayRect.Bottom);
                hasTray = true;
            }

            return taskbar.Width > 0 && taskbar.Height > 0;
        }
    }

    internal static class NativeWindowPosition
    {
        private static readonly IntPtr HwndTopMost = new IntPtr(-1);
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpShowWindow = 0x0040;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoSize = 0x0001;

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

        public static void SetTopMost(IntPtr window, int x, int y, int width, int height)
        {
            SetWindowPos(window, HwndTopMost, x, y, width, height, SwpNoActivate | SwpShowWindow);
        }

        public static void KeepOnTop(IntPtr window)
        {
            SetWindowPos(window, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        }
    }

    internal static class GraphicsExtensions
    {
        public static void DrawRoundedRectangle(this Graphics graphics, Pen pen, RectangleF bounds, float radius)
        {
            using (var path = UsageBadgeFormRoundedPath.Create(bounds, radius))
                graphics.DrawPath(pen, path);
        }
    }

    internal static class UsageBadgeFormRoundedPath
    {
        public static GraphicsPath Create(RectangleF bounds, float radius)
        {
            float diameter = radius * 2f;
            var path = new GraphicsPath();
            path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal static class TrayIconRenderer
    {
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool DestroyIcon(IntPtr handle);

        public static Icon Create(int? remainingPercent)
        {
            using (var bitmap = new Bitmap(32, 32))
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                Color color = remainingPercent.HasValue
                    ? (remainingPercent.Value >= 50 ? Color.FromArgb(25, 135, 84)
                        : remainingPercent.Value >= 20 ? Color.FromArgb(224, 143, 0)
                        : Color.FromArgb(205, 54, 54))
                    : Color.FromArgb(95, 105, 115);

                using (var background = new SolidBrush(color))
                    graphics.FillEllipse(background, 1, 1, 30, 30);
                using (var border = new Pen(Color.FromArgb(235, 255, 255, 255), 1.5f))
                    graphics.DrawEllipse(border, 1.75f, 1.75f, 28.5f, 28.5f);

                string text = remainingPercent.HasValue ? remainingPercent.Value.ToString(CultureInfo.InvariantCulture) : "?";
                float fontSize = text.Length >= 3 ? 11.5f : 14.0f;
                using (var font = new Font("Segoe UI", fontSize, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var brush = new SolidBrush(Color.White))
                using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    graphics.DrawString(text, font, brush, new RectangleF(0, 0, 32, 31), format);

                IntPtr handle = bitmap.GetHicon();
                try
                {
                    using (var icon = Icon.FromHandle(handle))
                        return (Icon)icon.Clone();
                }
                finally
                {
                    DestroyIcon(handle);
                }
            }
        }
    }

    internal static class StartupRegistration
    {
        private const string KeyPath = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";

        public static bool IsEnabled(string valueName)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(KeyPath, false))
            {
                return key != null && key.GetValue(valueName) != null;
            }
        }

        public static void SetEnabled(string valueName, bool enabled)
        {
            using (var key = Registry.CurrentUser.OpenSubKey(KeyPath, true) ?? Registry.CurrentUser.CreateSubKey(KeyPath))
            {
                if (enabled)
                {
                    string executable = Application.ExecutablePath;
                    key.SetValue(valueName, "\"" + executable + "\"");
                }
                else
                {
                    key.DeleteValue(valueName, false);
                }
            }
        }
    }

    internal static class SnapshotCommand
    {
        public static void Write(string path)
        {
            AccountSnapshot account;
            string error = null;
            try
            {
                using (var client = new CodexAppServerClient())
                    account = client.FetchRateLimits();
            }
            catch (Exception ex)
            {
                account = new AccountSnapshot { FetchedAt = DateTime.Now, IsLive = false, Error = ex.Message };
                error = ex.Message;
            }

            var local = LocalSessionReader.ReadLatest();
            var output = new Dictionary<string, object>
            {
                { "live", account.IsLive },
                { "plan", account.PlanType ?? local.PlanType },
                { "resetCredits", account.ResetCreditCount },
                { "rateLimits", account.Windows.Select(item => new Dictionary<string, object>
                    {
                        { "label", item.Label },
                        { "remainingPercent", item.RemainingPercent },
                        { "resetsAt", item.ResetsAt }
                    }).ToArray() },
                { "contextRemainingPercent", local.ContextRemainingPercent },
                { "contextRemainingTokens", local.ContextRemainingTokens },
                { "contextWindowTokens", local.ContextWindowTokens },
                { "error", error }
            };

            string fullPath = Path.GetFullPath(path);
            string directory = Path.GetDirectoryName(fullPath);
            if (!Directory.Exists(directory))
                Directory.CreateDirectory(directory);
            var serializer = new JavaScriptSerializer();
            File.WriteAllText(fullPath, serializer.Serialize(output), new UTF8Encoding(false));
        }
    }
}
