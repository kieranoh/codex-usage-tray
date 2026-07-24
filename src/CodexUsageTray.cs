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
                AccountSnapshot account;
                try
                {
                    if (client == null)
                        client = new CodexAppServerClient();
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
            refreshEvent.Set();
            var current = client;
            if (current != null)
                current.Dispose();
            thread.Join(3000);
            stopEvent.Dispose();
            refreshEvent.Dispose();
        }
    }

    internal sealed class TrayApplicationContext : ApplicationContext
    {
        private const string StartupValueName = "CodexUsageTray";
        private readonly NotifyIcon notifyIcon;
        private readonly UsageMonitor monitor;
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

        public TrayApplicationContext()
        {
            firstWindowItem = DisabledItem("계정 한도: 조회 중…");
            secondWindowItem = DisabledItem(string.Empty);
            secondWindowItem.Visible = false;
            contextItem = DisabledItem("현재 작업: 조회 중…");
            resetCreditsItem = DisabledItem("초기화권: 조회 중…");
            resetTimeItem = DisabledItem("다음 초기화: 조회 중…");
            statusItem = DisabledItem("Codex에 연결 중…");

            refreshItem = new ToolStripMenuItem("지금 새로고침");
            refreshItem.Click += delegate
            {
                refreshItem.Enabled = false;
                statusItem.Text = "새로고침 중…";
                monitor.Refresh();
            };

            startupItem = new ToolStripMenuItem("Windows 시작 시 실행");
            startupItem.Checked = StartupRegistration.IsEnabled(StartupValueName);
            startupItem.Click += ToggleStartup;

            var exitItem = new ToolStripMenuItem("종료");
            exitItem.Click += delegate { ExitThread(); };

            var menu = new ContextMenuStrip();
            menu.Items.Add(Heading("Codex 사용량"));
            menu.Items.Add(firstWindowItem);
            menu.Items.Add(secondWindowItem);
            menu.Items.Add(contextItem);
            menu.Items.Add(resetCreditsItem);
            menu.Items.Add(resetTimeItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(statusItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(refreshItem);
            menu.Items.Add(startupItem);
            menu.Items.Add(exitItem);

            currentIcon = TrayIconRenderer.Create(null);
            notifyIcon = new NotifyIcon
            {
                Icon = currentIcon,
                Text = "Codex 사용량 조회 중",
                ContextMenuStrip = menu,
                Visible = true
            };
            notifyIcon.DoubleClick += delegate
            {
                refreshItem.Enabled = false;
                statusItem.Text = "새로고침 중…";
                monitor.Refresh();
            };

            monitor = new UsageMonitor();
            badges = new List<UsageBadgeForm>();
            foreach (Screen screen in Screen.AllScreens)
            {
                var screenBadge = new UsageBadgeForm(menu, screen.DeviceName);
                screenBadge.Show();
                badges.Add(screenBadge);
            }
            uiTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            uiTimer.Tick += UpdateUi;
            uiTimer.Start();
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

        private void RenderSnapshot()
        {
            if (current == null || current.Account == null || current.Local == null)
                return;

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
                screenBadge.SetUsage(badgeWindow != null ? badgeWindow.Label : "Codex", iconPercent);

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
            monitor.Dispose();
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

    internal sealed class UsageBadgeForm : Form
    {
        private int? remainingPercent;
        private string usageLabel = "Codex";
        private readonly string screenDeviceName;
        private readonly Font regularFont;
        private readonly Font boldFont;
        private readonly System.Windows.Forms.Timer positionTimer;

        public UsageBadgeForm(ContextMenuStrip menu, string deviceName)
        {
            screenDeviceName = deviceName;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.FromArgb(31, 32, 38);
            ClientSize = new Size(168, 42);
            ContextMenuStrip = menu;
            DoubleBuffered = true;
            FormBorderStyle = FormBorderStyle.None;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "Codex Usage Badge " + deviceName;
            TopMost = true;
            regularFont = new Font("Malgun Gothic", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
            boldFont = new Font("Malgun Gothic", 9.0f, FontStyle.Bold, GraphicsUnit.Point);

            UpdateShape();
            Reposition();
            SystemEvents.DisplaySettingsChanged += HandleDisplaySettingsChanged;
            positionTimer = new System.Windows.Forms.Timer { Interval = 2000 };
            positionTimer.Tick += delegate { Reposition(); };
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

        public void SetUsage(string label, int? value)
        {
            usageLabel = string.IsNullOrWhiteSpace(label) ? "Codex" : label;
            remainingPercent = value;
            Invalidate();
            Reposition();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

            Color accent = !remainingPercent.HasValue
                ? Color.FromArgb(130, 140, 150)
                : remainingPercent.Value >= 50
                    ? Color.FromArgb(52, 199, 112)
                    : remainingPercent.Value >= 20
                        ? Color.FromArgb(255, 184, 45)
                        : Color.FromArgb(255, 92, 92);

            using (var border = new Pen(Color.FromArgb(78, 84, 91), 1f))
                e.Graphics.DrawRoundedRectangle(border, new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), 10f);

            string text = remainingPercent.HasValue
                ? usageLabel + " 사용량 " + remainingPercent.Value.ToString(CultureInfo.InvariantCulture) + "% 남음"
                : usageLabel + " 사용량 확인 중";
            var textRect = new Rectangle(12, 3, Width - 24, 25);
            TextRenderer.DrawText(e.Graphics, text, boldFont, textRect, Color.FromArgb(244, 246, 248),
                TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);

            var trackRect = new RectangleF(12, 31, Width - 24, 5);
            using (var trackPath = UsageBadgeFormRoundedPath.Create(trackRect, 2.5f))
            using (var trackBrush = new SolidBrush(Color.FromArgb(68, 70, 80)))
                e.Graphics.FillPath(trackBrush, trackPath);

            if (remainingPercent.HasValue && remainingPercent.Value > 0)
            {
                float fillWidth = Math.Max(5f, trackRect.Width * remainingPercent.Value / 100f);
                var fillRect = new RectangleF(trackRect.X, trackRect.Y, fillWidth, trackRect.Height);
                using (var fillPath = UsageBadgeFormRoundedPath.Create(fillRect, 2.5f))
                using (var fillBrush = new SolidBrush(accent))
                    e.Graphics.FillPath(fillBrush, fillPath);
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            UpdateShape();
        }

        private void UpdateShape()
        {
            if (Width <= 0 || Height <= 0)
                return;
            using (var path = RoundedRectanglePath(new RectangleF(0, 0, Width, Height), 10f))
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

            Screen fallbackScreen = Screen.AllScreens.FirstOrDefault(item => item.DeviceName == screenDeviceName) ?? Screen.PrimaryScreen;
            Rectangle area = fallbackScreen.WorkingArea;
            NativeWindowPosition.SetTopMost(Handle, area.Right - Width - 12, area.Bottom - Height - 10, Width, Height);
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
            }
            base.Dispose(disposing);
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

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

        public static void SetTopMost(IntPtr window, int x, int y, int width, int height)
        {
            SetWindowPos(window, HwndTopMost, x, y, width, height, SwpNoActivate | SwpShowWindow);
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
