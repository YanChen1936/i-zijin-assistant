using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("i-Zijin Campus Assistant")]
[assembly: AssemblyProduct("i-Zijin 校园网自动认证")]
[assembly: AssemblyDescription("Single-file Windows desktop app for i-Zijin network authentication")]
[assembly: AssemblyVersion("1.5.0.0")]
[assembly: AssemblyFileVersion("1.5.0.0")]

namespace IZijinAssistant
{
    internal static class Program
    {
        private const string UiMutexName = "Local\\IZijinAssistant.Ui";
        private static Mutex uiMutex;

        [STAThread]
        private static void Main(string[] args)
        {
            EnsureRuntimeEnvironment();

            string first = args.Length > 0 ? args[0] : String.Empty;

            if (String.Equals(first, "--background", StringComparison.OrdinalIgnoreCase))
            {
                BackgroundRunner.EnsureAutoStartHealthy();
                BackgroundRunner.Run(!HasArgument(args, "--no-tray"));
                return;
            }

            if (String.Equals(first, "--render", StringComparison.OrdinalIgnoreCase) && args.Length > 2)
            {
                RenderPreview(args[1], args[2]);
                return;
            }

            if (String.Equals(first, "--diagnose", StringComparison.OrdinalIgnoreCase))
            {
                BackgroundRunner.EnsureAutoStartHealthy();
                BackgroundRunner.Diagnose();
                return;
            }

            bool owns;
            uiMutex = new Mutex(false, UiMutexName);
            try { owns = uiMutex.WaitOne(0, false); }
            catch (AbandonedMutexException) { owns = true; }

            if (!owns)
            {
                BackgroundRunner.RequestShowWindow();
                return;
            }

            BackgroundRunner.EnsureAutoStartHealthy();

            Exception uiError = null;
            try
            {
                Application app = new Application();
                app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                app.Run(new MainWindow());
            }
            catch (Exception ex)
            {
                uiError = ex;
            }
            finally
            {
                try { uiMutex.ReleaseMutex(); }
                catch { }
            }

            if (uiError != null)
            {
                // 界面起不来也不能静默退出：留下日志并降级为带托盘的后台模式
                LocalData.Log("界面启动失败，已降级为后台模式：" + uiError);
                BackgroundRunner.EnsureAutoStartHealthy();
                BackgroundRunner.Run(true);
            }
        }

        private static bool HasArgument(string[] args, string flag)
        {
            for (int i = 0; i < args.Length; i++)
                if (String.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // WPF 的字体缓存静态构造会读 windir 环境变量；取不到或路径非法时抛
        // System.UriFormatException，随后整条 TypeInitializationException 链把进程带走
        // （0xe0434352，用户看到的就是双击秒退）。启动最前面把运行环境补齐。
        private static void EnsureRuntimeEnvironment()
        {
            try
            {
                string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (!String.IsNullOrEmpty(windows))
                {
                    string windir = Environment.GetEnvironmentVariable("windir");
                    if (String.IsNullOrEmpty(windir) || !Directory.Exists(windir))
                        Environment.SetEnvironmentVariable("windir", windows);

                    string systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
                    if (String.IsNullOrEmpty(systemRoot) || !Directory.Exists(systemRoot))
                        Environment.SetEnvironmentVariable("SystemRoot", windows);
                }

                string fontCache = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FontCache");
                if (!String.IsNullOrEmpty(fontCache) && !Directory.Exists(fontCache))
                    Directory.CreateDirectory(fontCache);
            }
            catch { }
        }

        private static void RenderPreview(string state, string outputPath)
        {
            Application app = new Application();
            MainWindow window = new MainWindow();
            window.SetPreviewState(state);
            window.Left = -20000;
            window.Top = -20000;
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.Show();
            window.SetPreviewState(state);
            window.Measure(new Size(window.Width, window.Height));
            window.Arrange(new Rect(0, 0, window.Width, window.Height));
            window.UpdateLayout();
            window.Dispatcher.Invoke(DispatcherPriority.Render, new Action(delegate { }));

            RenderTargetBitmap bitmap = new RenderTargetBitmap(
                (int)window.Width * 2, (int)window.Height * 2, 192, 192, PixelFormats.Pbgra32);
            bitmap.Render(window);
            PngBitmapEncoder encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            string folder = Path.GetDirectoryName(outputPath);
            if (!String.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            using (FileStream stream = File.Create(outputPath)) encoder.Save(stream);
            window.CloseForPreview();
            app.Shutdown();
        }
    }

    internal sealed class ServiceOption
    {
        public string Name { get; private set; }
        public string Code { get; private set; }

        public ServiceOption(string name, string code)
        {
            Name = name;
            Code = code;
        }

        public override string ToString() { return Name; }
    }

    internal sealed class AccountSettings
    {
        public string UserName;
        public string Password;
        public string ServiceCode;
    }

    internal static class LocalData
    {
        public static readonly string Folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "i-Zijin Assistant");
        public static readonly string ConfigPath = Path.Combine(Folder, "settings.bin");
        public static readonly string StatusPath = Path.Combine(Folder, "status.txt");
        public static readonly string LogPath = Path.Combine(Folder, "activity.log");
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("i-Zijin-AutoLogin-v1");

        public static void Save(AccountSettings settings)
        {
            Directory.CreateDirectory(Folder);
            byte[] plain;
            using (MemoryStream memory = new MemoryStream())
            {
                using (BinaryWriter writer = new BinaryWriter(memory, Encoding.UTF8, true))
                {
                    writer.Write(settings.UserName);
                    writer.Write(settings.Password);
                    writer.Write(settings.ServiceCode);
                }
                plain = memory.ToArray();
            }
            byte[] encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(ConfigPath, encrypted);
            Array.Clear(plain, 0, plain.Length);
            InvalidateCache();
        }

        // 账号缓存：认证循环每轮都要用账号，DPAPI 每次解密没必要重复做。
        private static AccountSettings cachedAccount;
        private static bool cacheLoaded;

        public static AccountSettings LoadCached()
        {
            if (cacheLoaded) return cachedAccount;
            try { cachedAccount = Load(); }
            catch { cachedAccount = null; }
            cacheLoaded = true;
            return cachedAccount;
        }

        public static void InvalidateCache()
        {
            cacheLoaded = false;
            cachedAccount = null;
        }

        public static AccountSettings Load()
        {
            if (!File.Exists(ConfigPath)) return null;
            byte[] encrypted = File.ReadAllBytes(ConfigPath);
            byte[] plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            try
            {
                using (MemoryStream memory = new MemoryStream(plain))
                using (BinaryReader reader = new BinaryReader(memory, Encoding.UTF8))
                {
                    return new AccountSettings
                    {
                        UserName = reader.ReadString(),
                        Password = reader.ReadString(),
                        ServiceCode = reader.ReadString()
                    };
                }
            }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        public static void Status(string state, string message)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                string value = state + "|" + message;
                string old = File.Exists(StatusPath) ? File.ReadAllText(StatusPath, Encoding.UTF8) : String.Empty;
                if (String.Equals(old, value, StringComparison.Ordinal)) return;
                File.WriteAllText(StatusPath, value, Encoding.UTF8);
                Log(message);
            }
            catch { }
        }

        public static void Log(string message)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 262144)
                    File.WriteAllText(LogPath, "日志已轮换。" + Environment.NewLine, Encoding.UTF8);
                File.AppendAllText(LogPath, "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "] " + message + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }

        // 阶段耗时埋点：单独打一行 [perf] 阶段=xxx 耗时=123ms，方便直接 grep 出每阶段用掉多少毫秒。
        public static void LogStage(string stage, Stopwatch watch)
        {
            if (watch == null) return;
            Log("[perf] 阶段=" + stage + " 耗时=" + watch.ElapsedMilliseconds + "ms");
        }

        public static string[] ReadStatus()
        {
            try
            {
                if (!File.Exists(StatusPath)) return new[] { "idle", "填写账号后启动认证" };
                string value = File.ReadAllText(StatusPath, Encoding.UTF8);
                string[] parts = value.Split(new[] { '|' }, 2);
                if (parts.Length == 2) return parts;
            }
            catch { }
            return new[] { "idle", "填写账号后启动认证" };
        }
    }

    internal static class BackgroundRunner
    {
        private const string MutexName = "Local\\IZijinAssistant.Background";
        private const string StopEventName = "Local\\IZijinAssistant.Stop";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValue = "i-Zijin Assistant";
        private const string PreferenceKey = @"Software\i-Zijin Assistant";
        private const string AutoStartPreferenceValue = "AutoStartEnabled";
        private const string StartupApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        private const string StartupFolderApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";
        private const string ShortcutFileName = "i-Zijin Assistant.lnk";
        private const string BackgroundArgument = "--background";
        public const string ActivateEventName = "Local\\IZijinAssistant.Activate";
        private const string BrowserUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
        // 探测地址按"实测速度"排序：两个 generate_204 先打（251ms/472ms），再打 839ms 与 1680ms 的地址。
        private static readonly string[] ProbeUrls = new[]
        {
            "http://connect.rom.miui.com/generate_204",
            "http://connectivitycheck.platform.hicloud.com/generate_204",
            "http://www.msftconnecttest.com/connecttest.txt",
            "http://captive.apple.com/hotspot-detect.html"
        };

        // 切换校园网后的冷却时间、在线巡检间隔、失败重试间隔（毫秒级可调）
        private const int SwitchCooldownSeconds = 300;
        private const int ActiveCheckIntervalMs = 25000;
        private const int RetryCheckIntervalMs = 5000;
        private static DateTime lastSwitchUtc = DateTime.MinValue;

        public static bool ShouldAutoStartAtLogin()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(PreferenceKey, false))
                {
                    if (key == null) return true;
                    object value = key.GetValue(AutoStartPreferenceValue);
                    if (value == null) return true;
                    return Convert.ToInt32(value) != 0;
                }
            }
            catch { return true; }
        }

        private static string ExecutablePath
        {
            get { return Assembly.GetExecutingAssembly().Location; }
        }

        public static string GetStartupShortcutPath()
        {
            string startup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            if (String.IsNullOrEmpty(startup)) return null;
            return Path.Combine(startup, ShortcutFileName);
        }

        public static bool IsAutoStartConfigured()
        {
            try
            {
                if (!ShouldAutoStartAtLogin()) return false;
                string shortcut = GetStartupShortcutPath();
                return !String.IsNullOrEmpty(shortcut) && ShortcutTargets(shortcut, ExecutablePath);
            }
            catch { return false; }
        }

        public static void ConfigureAutoStart(bool enabled)
        {
            using (RegistryKey preference = Registry.CurrentUser.CreateSubKey(PreferenceKey))
            {
                if (preference == null) throw new InvalidOperationException("无法保存开机自启偏好设置。");
                preference.SetValue(AutoStartPreferenceValue, enabled ? 1 : 0, RegistryValueKind.DWord);
            }

            RemoveRunEntry();

            string shortcut = GetStartupShortcutPath();
            if (String.IsNullOrEmpty(shortcut)) throw new InvalidOperationException("Windows 启动文件夹不可用。");

            if (enabled)
            {
                ClearShortcutApproval();
                WriteStartupShortcut(shortcut, ExecutablePath);
                if (!ShortcutTargets(shortcut, ExecutablePath))
                    throw new InvalidOperationException("无法建立开机自启快捷方式。");
            }
            else
            {
                DeleteShortcut(shortcut);
            }
        }

        public static void EnsureAutoStartHealthy()
        {
            try
            {
                RemoveRunEntry();
                string shortcut = GetStartupShortcutPath();
                if (String.IsNullOrEmpty(shortcut)) return;
                ClearShortcutApproval();

                if (!ShouldAutoStartAtLogin())
                {
                    DeleteShortcut(shortcut);
                    return;
                }

                if (ShortcutTargets(shortcut, ExecutablePath)) return;

                WriteStartupShortcut(shortcut, ExecutablePath);
                LocalData.Log("已按当前程序位置重建开机自启快捷方式：" + ExecutablePath);
            }
            catch (Exception ex)
            {
                LocalData.Log("开机自启自愈失败：" + ex.Message);
            }
        }

        private static void RemoveRunEntry()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                    if (key != null) key.DeleteValue(RunValue, false);
            }
            catch { }
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(StartupApprovedKey, true))
                    if (key != null) key.DeleteValue(RunValue, false);
            }
            catch { }
        }

        private static void ClearShortcutApproval()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(StartupFolderApprovedKey, true))
                    if (key != null) key.DeleteValue(ShortcutFileName, false);
            }
            catch { }
        }

        private static string ReadRunEntry()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, false))
                {
                    if (key == null) return null;
                    return key.GetValue(RunValue) as string;
                }
            }
            catch { return null; }
        }

        private static bool ShortcutTargets(string shortcutPath, string executable)
        {
            if (String.IsNullOrEmpty(shortcutPath) || !File.Exists(shortcutPath)) return false;
            object shell = null;
            object shortcut = null;
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return false;
                shell = Activator.CreateInstance(shellType);
                shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { shortcutPath });
                Type shortcutType = shortcut.GetType();
                string target = shortcutType.InvokeMember("TargetPath", BindingFlags.GetProperty, null, shortcut, new object[0]) as string;
                return String.Equals((target ?? String.Empty).Trim(), executable, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
            finally
            {
                if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut);
                if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
            }
        }

        private static void WriteStartupShortcut(string shortcutPath, string executable)
        {
            string folder = Path.GetDirectoryName(shortcutPath);
            if (String.IsNullOrEmpty(folder)) throw new InvalidOperationException("Windows 启动文件夹不可用。");
            Directory.CreateDirectory(folder);

            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) throw new InvalidOperationException("无法创建 Windows 启动快捷方式。");

            object shell = null;
            object shortcut = null;
            try
            {
                shell = Activator.CreateInstance(shellType);
                shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { shortcutPath });
                Type shortcutType = shortcut.GetType();
                shortcutType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { executable });
                shortcutType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { BackgroundArgument });
                shortcutType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { Path.GetDirectoryName(executable) });
                shortcutType.InvokeMember("WindowStyle", BindingFlags.SetProperty, null, shortcut, new object[] { 1 });
                shortcutType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { "i-Zijin 校园网自动认证（开机自启）" });
                shortcutType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { executable + ",0" });
                shortcutType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, new object[0]);
            }
            finally
            {
                if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut);
                if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
            }
        }

        private static void DeleteShortcut(string shortcutPath)
        {
            try { if (!String.IsNullOrEmpty(shortcutPath) && File.Exists(shortcutPath)) File.Delete(shortcutPath); }
            catch { }
        }

        public static void RequestShowWindow()
        {
            try
            {
                using (EventWaitHandle handle = EventWaitHandle.OpenExisting(ActivateEventName))
                    handle.Set();
            }
            catch { }
        }

        public static void Start()
        {
            ProcessStartInfo info = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--background");
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            info.WindowStyle = ProcessWindowStyle.Hidden;
            Process.Start(info);
        }

        // 后台主机是否在跑：探测同名后台互斥量，拿不到所有权说明已有实例持有。
        public static bool IsRunning()
        {
            try
            {
                bool created;
                using (Mutex mutex = new Mutex(false, MutexName, out created))
                {
                    bool owns = false;
                    try { owns = mutex.WaitOne(0, false); }
                    catch (AbandonedMutexException) { owns = true; }
                    if (!owns) return true;
                    try { mutex.ReleaseMutex(); } catch { }
                    return false;
                }
            }
            catch { return false; }
        }

        public static void Stop()
        {
            try
            {
                using (EventWaitHandle handle = EventWaitHandle.OpenExisting(StopEventName))
                    handle.Set();
            }
            catch { }
        }

        public static void Run()
        {
            Run(true);
        }

        public static void Run(bool withTray)
        {
            bool created;
            using (Mutex mutex = new Mutex(false, MutexName, out created))
            {
                bool owns = false;
                try { owns = mutex.WaitOne(0, false); }
                catch (AbandonedMutexException) { owns = true; }
                if (!owns) return;

                EnsureAutoStartHealthy();

                bool eventCreated;
                using (EventWaitHandle stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName, out eventCreated))
                {
                    try
                    {
                        stop.Reset();

                        Thread worker = new Thread(delegate() { AuthLoop(stop); });
                        worker.IsBackground = true;
                        worker.Name = "i-Zijin 认证循环";
                        worker.Start();

                        if (withTray)
                        {
                            using (TrayHost tray = new TrayHost(stop))
                                tray.RunMessageLoop();
                            try { stop.Set(); } catch { }
                            worker.Join(5000);
                        }
                        else
                        {
                            worker.Join();
                        }
                    }
                    catch (Exception ex)
                    {
                        LocalData.Status("error", "认证服务遇到问题，将在下次启动时重试");
                        LocalData.Log("后台服务异常：" + ex.Message);
                    }
                }
                if (owns) mutex.ReleaseMutex();
            }
        }

        // 认证主循环：独立线程跑，托盘消息泵在主线程序着，两者共用一个停止事件。
        private static void AuthLoop(EventWaitHandle stop)
        {
            try
            {
                string lastState = String.Empty;
                while (!stop.WaitOne(0))
                {
                    DateTime now = DateTime.Now;
                    if (!IsWithinAuthWindow(now))
                    {
                        Report(ref lastState, "outside", "当前不在认证时段内（工作日 23:00–06:00）");
                        if (stop.WaitOne(60000)) break;
                        continue;
                    }

                    AccountSettings saved = LocalData.LoadCached();
                    if (saved == null || String.IsNullOrWhiteSpace(saved.UserName) || String.IsNullOrEmpty(saved.Password))
                    {
                        Report(ref lastState, "idle", "请先打开程序填写校园网账号和密码");
                        if (stop.WaitOne(60000)) break;
                        continue;
                    }

                    string ssid = GetSsid();
                    if (!String.Equals(ssid, "i-Zijin", StringComparison.OrdinalIgnoreCase))
                    {
                        // 尊重用户手动连接：当前这张网已经能上网，就不抢，也不再反复切。
                        if (IsOnlineQuick("当前网络可用性判断"))
                        {
                            Report(ref lastState, "active", "当前网络（" + (String.IsNullOrEmpty(ssid) ? "未知" : ssid) + "）可正常上网，已保留你的手动连接");
                            if (stop.WaitOne(ActiveCheckIntervalMs)) break;
                            continue;
                        }

                        string profile = FindCampusProfile();
                        if (String.IsNullOrEmpty(profile))
                        {
                            Report(ref lastState, "error", "Windows 未保存 i-Zijin 配置，请先手动连接一次");
                            if (stop.WaitOne(60000)) break;
                            continue;
                        }

                        // 冷却：切过一次校园网后 5 分钟内不重复抢网，避免反复切断用户刚连上的网络。
                        if (lastSwitchUtc != DateTime.MinValue &&
                            (DateTime.UtcNow - lastSwitchUtc).TotalSeconds < SwitchCooldownSeconds)
                        {
                            int remain = SwitchCooldownSeconds - (int)(DateTime.UtcNow - lastSwitchUtc).TotalSeconds;
                            if (remain < 1) remain = 1;
                            Report(ref lastState, "waiting", "已切过一次校园网，" + remain + " 秒后再尝试，先保留当前网络");
                            if (stop.WaitOne(15000)) break;
                            continue;
                        }

                        Report(ref lastState, "connecting", "正在自动连接 i-Zijin");
                        Stopwatch connectWatch = Stopwatch.StartNew();
                        int connectExitCode;
                        ExecuteNetsh("wlan connect name=\"" + profile + "\" ssid=\"i-Zijin\"", out connectExitCode);
                        LocalData.LogStage("netsh 连接下发", connectWatch);
                        lastSwitchUtc = DateTime.UtcNow;
                        if (connectExitCode != 0)
                        {
                            Report(ref lastState, "error", "自动连接失败，请检查 Windows 中保存的 i-Zijin 配置");
                            if (stop.WaitOne(20000)) break;
                            continue;
                        }

                        // 就绪轮询：每 250ms 看一次链路，命中立刻进入认证，替代原来无脑等满 20 秒。
                        Report(ref lastState, "connecting", "正在连接 i-Zijin，连上后自动认证");
                        if (!WaitForCampusReady(stop))
                            Report(ref lastState, "connecting", "i-Zijin 尚未就绪，稍后继续尝试");
                        continue;
                    }

                    Report(ref lastState, "pending", "正在检测校园网认证入口");
                    PortalState result = CheckPortal();
                    if (result.Online)
                    {
                        Report(ref lastState, "active", "网络已连接，可以正常访问互联网");
                        if (stop.WaitOne(ActiveCheckIntervalMs)) break;
                        continue;
                    }

                    if (result.Portal != null && !String.IsNullOrWhiteSpace(result.Portal.Query))
                    {
                        Stopwatch loginWatch = Stopwatch.StartNew();
                        string loginResult = SubmitLogin(result.Portal);
                        LocalData.LogStage("门户登录", loginWatch);
                        // 登录成功后立刻用一次 204 复核，不再等 45 秒才敢确认。
                        if (loginResult.StartsWith("认证已通过", StringComparison.Ordinal) && IsOnlineQuick("登录后即时复核"))
                            Report(ref lastState, "active", "网络已连接，可以正常访问互联网");
                        else
                            Report(ref lastState, "pending", loginResult);
                    }
                    else
                    {
                        string detail = "未取得当前认证链接；可点击“打开认证页面”重新检测";
                        Report(ref lastState, "waiting", detail);
                    }
                    if (stop.WaitOne(RetryCheckIntervalMs)) break;
                }
                LocalData.Status("idle", "自动认证已停止");
            }
            catch
            {
                LocalData.Status("error", "认证服务遇到问题，将在下次启动时重试");
            }
        }

        private static bool IsWithinAuthWindow(DateTime now)
        {
            DateTime date = now.Date;
            if (IsAdjustedWorkday2027(date)) return IsWithinWeekdayHours(now);
            if (date.DayOfWeek == DayOfWeek.Saturday || date.DayOfWeek == DayOfWeek.Sunday) return true;
            if (IsPublicHoliday2027(date)) return true;
            return IsWithinWeekdayHours(now);
        }

        private static bool IsWithinWeekdayHours(DateTime now)
        {
            TimeSpan time = now.TimeOfDay;
            return time >= new TimeSpan(6, 0, 0) && time < new TimeSpan(23, 0, 0);
        }

        private static bool IsPublicHoliday2027(DateTime date)
        {
            if (date.Year != 2027) return false;
            return InRange(date, 1, 1, 1, 3) ||
                   InRange(date, 2, 5, 2, 13) ||
                   InRange(date, 4, 3, 4, 5) ||
                   InRange(date, 5, 1, 5, 5) ||
                   InRange(date, 6, 9, 6, 9) ||
                   InRange(date, 9, 15, 9, 15) ||
                   InRange(date, 10, 1, 10, 7);
        }

        private static bool IsAdjustedWorkday2027(DateTime date)
        {
            if (date.Year != 2027) return false;
            return date == new DateTime(2027, 1, 31) || date == new DateTime(2027, 2, 14) ||
                   date == new DateTime(2027, 5, 8) || date == new DateTime(2027, 9, 26) ||
                   date == new DateTime(2027, 10, 9);
        }

        private static bool InRange(DateTime date, int startMonth, int startDay, int endMonth, int endDay)
        {
            DateTime start = new DateTime(2027, startMonth, startDay);
            DateTime end = new DateTime(2027, endMonth, endDay);
            return date >= start && date <= end;
        }

        private static string FindCampusProfile()
        {
            int exitCode;
            string output = ExecuteNetsh("wlan show profiles", out exitCode);
            if (output.IndexOf("i-Zijin", StringComparison.OrdinalIgnoreCase) >= 0) return "i-Zijin";
            return null;
        }

        private static string ExecuteNetsh(string arguments, out int exitCode)
        {
            exitCode = -1;
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), arguments);
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                info.RedirectStandardOutput = true;
                info.RedirectStandardError = true;
                using (Process process = Process.Start(info))
                {
                    if (process == null) return String.Empty;
                    string output = process.StandardOutput.ReadToEnd();
                    string error = process.StandardError.ReadToEnd();
                    if (!process.WaitForExit(8000))
                    {
                        process.Kill();
                        return output;
                    }
                    exitCode = process.ExitCode;
                    return output + Environment.NewLine + error;
                }
            }
            catch { return String.Empty; }
        }

        private static void Report(ref string lastState, string state, string message)
        {
            string value = state + "|" + message;
            if (String.Equals(value, lastState, StringComparison.Ordinal)) return;
            LocalData.Status(state, message);
            lastState = value;
        }

        private static string GetSsid()
        {
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(
                    Path.Combine(Environment.SystemDirectory, "netsh.exe"), "wlan show interfaces");
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                info.RedirectStandardOutput = true;
                info.RedirectStandardError = true;
                using (Process process = Process.Start(info))
                {
                    if (process == null) return null;
                    string output = process.StandardOutput.ReadToEnd();
                    if (!process.WaitForExit(5000))
                    {
                        process.Kill();
                        return null;
                    }
                    Match match = Regex.Match(output, @"(?m)^\s*SSID\s*:\s*(.+?)\s*$");
                    if (!match.Success) return null;
                    string ssid = match.Groups[1].Value.Trim();
                    if (String.Equals(ssid, "N/A", StringComparison.OrdinalIgnoreCase) ||
                        String.Equals(ssid, "未连接", StringComparison.OrdinalIgnoreCase)) return null;
                    return ssid;
                }
            }
            catch { return null; }
        }

        private sealed class PortalState
        {
            public bool Online;
            public Uri Portal;
            public string Evidence = String.Empty;
        }

        // 就绪轮询：链路一起来就走了，最多等 15 秒；250ms 粒度、纯托管查询，不再 spawn 进程。
        private static bool WaitForCampusReady(EventWaitHandle stop)
        {
            Stopwatch watch = Stopwatch.StartNew();
            bool linkSeen = false;
            while (watch.ElapsedMilliseconds < 15000)
            {
                if (stop.WaitOne(250)) return false;
                if (!HasWirelessLink()) continue;
                if (!linkSeen)
                {
                    LocalData.LogStage("Wi-Fi 链路就绪", watch);
                    linkSeen = true;
                }
                string ssid = GetSsid();
                if (String.Equals(ssid, "i-Zijin", StringComparison.OrdinalIgnoreCase))
                {
                    LocalData.LogStage("Wi-Fi 关联到 i-Zijin", watch);
                    return true;
                }
            }
            LocalData.LogStage("Wi-Fi 就绪等待超时", watch);
            return false;
        }

        // 纯托管链路检测：无线网卡 Up 且有 IPv4 地址与网关（约 1-3ms），替代每次 116ms 的 netsh 进程。
        private static bool HasWirelessLink()
        {
            try
            {
                NetworkInterface[] list = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < list.Length; i++)
                {
                    NetworkInterface ni = list[i];
                    if (ni.NetworkInterfaceType != NetworkInterfaceType.Wireless80211) continue;
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    IPInterfaceProperties props = ni.GetIPProperties();
                    if (props == null || props.GatewayAddresses.Count == 0) continue;
                    foreach (UnicastIPAddressInformation address in props.UnicastAddresses)
                    {
                        if (address.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(address.Address)) return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private sealed class LoginOutcome
        {
            public bool Success;
            public string Message = String.Empty;
            public string Token = String.Empty;
            public bool PageExpired;
        }

        private static PortalState CheckPortal()
        {
            // 并发探测：4 个地址同时打，谁先给出结论就用谁；单请求 1.5 秒超时，整体预算 2.6 秒。
            // 注意：WaitHandle.WaitAll 在 STA 线程（--diagnose 走的就是 STA）会抛异常，这里用单个事件做汇合。
            Stopwatch cycle = Stopwatch.StartNew();
            int count = ProbeUrls.Length;
            PortalState[] results = new PortalState[count];
            ManualResetEvent done = new ManualResetEvent(false);
            int remaining = count;
            for (int i = 0; i < count; i++)
            {
                int index = i;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        PortalState state = ProbeOne(ProbeUrls[index]);
                        results[index] = state;
                        if (state != null && (state.Online || (state.Portal != null && HasSessionQuery(state.Portal))))
                            try { done.Set(); } catch { }
                    }
                    catch (Exception ex)
                    {
                        results[index] = new PortalState
                        {
                            Evidence = ProbeUrls[index] + " 探测异常（" + Compact(ex.Message, 40) + "）；"
                        };
                    }
                    finally
                    {
                        if (Interlocked.Decrement(ref remaining) == 0)
                            try { done.Set(); } catch { }
                    }
                });
            }
            try { done.WaitOne(2600); }
            catch { }
            try { done.Close(); } catch { }

            StringBuilder evidence = new StringBuilder();
            Uri fallback = null;
            for (int i = 0; i < count; i++)
            {
                PortalState item = results[i];
                if (item == null)
                {
                    evidence.Append(ProbeUrls[i] + " 未在预算内返回；");
                    continue;
                }
                if (item.Online)
                {
                    LocalData.LogStage("门户探测-在线命中（" + ShortProbeName(ProbeUrls[i]) + "）", cycle);
                    return item;
                }
                if (item.Portal != null && HasSessionQuery(item.Portal))
                {
                    LocalData.LogStage("门户探测-取得认证入口", cycle);
                    return item;
                }
                if (item.Portal != null && fallback == null) fallback = item.Portal;
                if (!String.IsNullOrEmpty(item.Evidence)) evidence.Append(item.Evidence);
            }
            LocalData.LogStage("门户探测-未取得入口", cycle);
            return new PortalState { Portal = fallback, Evidence = evidence.ToString() };
        }

        private static string ShortProbeName(string url)
        {
            try
            {
                Uri uri = new Uri(url);
                return uri.Host;
            }
            catch { return url; }
        }

        // 单地址探测：与原顺序实现等价，把"继续下一个地址"改成本地址自己给结论。
        private static PortalState ProbeOne(string url)
        {
            HttpWebRequest request = null;
            HttpWebResponse response = null;
            StringBuilder evidence = new StringBuilder();
            Uri fallback = null;
            try
            {
                request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "GET";
                request.AllowAutoRedirect = false;
                request.Proxy = null;
                request.Timeout = 1500;
                request.ReadWriteTimeout = 1500;
                request.UserAgent = BrowserUserAgent;
                try { response = (HttpWebResponse)request.GetResponse(); }
                catch (WebException ex) { response = ex.Response as HttpWebResponse; }
                if (response == null)
                    return new PortalState { Evidence = url + " 无响应；" };

                int status = (int)response.StatusCode;
                if (status == 204)
                    return new PortalState { Online = true, Evidence = ShortProbeName(url) + " 返回 204" };

                Uri baseUri = request.RequestUri;
                string location = response.Headers[HttpResponseHeader.Location];
                Uri candidate = MakePortalCandidate(location, baseUri);
                if (candidate != null && HasSessionQuery(candidate))
                    return new PortalState
                    {
                        Portal = candidate,
                        Evidence = url + " 返回 HTTP " + status + " → " + candidate.AbsoluteUri
                    };

                if (status == 200)
                {
                    string body = ReadBody(response);
                    if (IsExpectedProbeResponse(url, body))
                        return new PortalState { Online = true, Evidence = ShortProbeName(url) + " 探测页内容正常" };

                    candidate = FindPortalInBody(body, baseUri);
                    if (candidate != null)
                        return new PortalState
                        {
                            Portal = candidate,
                            Evidence = url + " 返回 200，页面内入口 → " + candidate.AbsoluteUri
                        };

                    evidence.Append(url + " 返回 200 但页面里没有可用入口（" + Compact(body, 60) + "）；");
                }
                else
                {
                    if (candidate != null) fallback = candidate;
                    evidence.Append(url + " 返回 HTTP " + status +
                        (String.IsNullOrEmpty(location) ? String.Empty : " → " + Compact(location, 80)) + "；");
                }

                return new PortalState { Portal = fallback, Evidence = evidence.ToString() };
            }
            finally
            {
                if (response != null) response.Close();
            }
        }

        // 快速在线判定：只打最快的那个 generate_204，用于"当前网络能不能上网"的即时判断。
        private static bool IsOnlineQuick(string label)
        {
            Stopwatch watch = Stopwatch.StartNew();
            bool online = false;
            try
            {
                PortalState state = ProbeOne(ProbeUrls[0]);
                online = state != null && state.Online;
            }
            catch { }
            LocalData.LogStage(label, watch);
            return online;
        }

        private static PortalState CheckPortalSequential()
        {
            StringBuilder evidence = new StringBuilder();
            Uri fallback = null;

            foreach (string url in ProbeUrls)
            {
                HttpWebRequest request = null;
                HttpWebResponse response = null;
                try
                {
                    request = (HttpWebRequest)WebRequest.Create(url);
                    request.Method = "GET";
                    request.AllowAutoRedirect = false;
                    request.Proxy = null;
                    request.Timeout = 3500;
                    request.ReadWriteTimeout = 3500;
                    request.UserAgent = BrowserUserAgent;
                    try { response = (HttpWebResponse)request.GetResponse(); }
                    catch (WebException ex) { response = ex.Response as HttpWebResponse; }
                    if (response == null)
                    {
                        evidence.Append(url + " 无响应；");
                        continue;
                    }

                    int status = (int)response.StatusCode;
                    if (status == 204)
                        return new PortalState { Online = true, Evidence = "免探测地址返回 204" };

                    Uri baseUri = request.RequestUri;
                    string location = response.Headers[HttpResponseHeader.Location];
                    Uri candidate = MakePortalCandidate(location, baseUri);
                    if (candidate != null && HasSessionQuery(candidate))
                        return new PortalState
                        {
                            Portal = candidate,
                            Evidence = url + " 返回 HTTP " + status + " → " + candidate.AbsoluteUri
                        };

                    if (status == 200)
                    {
                        string body = ReadBody(response);
                        if (IsExpectedProbeResponse(url, body))
                            return new PortalState { Online = true, Evidence = "探测页内容正常" };

                        candidate = FindPortalInBody(body, baseUri);
                        if (candidate != null)
                            return new PortalState
                            {
                                Portal = candidate,
                                Evidence = url + " 返回 200，页面内入口 → " + candidate.AbsoluteUri
                            };

                        evidence.Append(url + " 返回 200 但页面里没有可用入口（" + Compact(body, 60) + "）；");
                    }
                    else
                    {
                        if (candidate != null && fallback == null) fallback = candidate;
                        evidence.Append(url + " 返回 HTTP " + status +
                            (String.IsNullOrEmpty(location) ? String.Empty : " → " + Compact(location, 80)) + "；");
                    }
                }
                catch (Exception ex)
                {
                    evidence.Append(url + " 探测异常（" + Compact(ex.Message, 40) + "）；");
                }
                finally
                {
                    if (response != null) response.Close();
                }
            }

            return new PortalState { Portal = fallback, Evidence = evidence.ToString() };
        }

        private static bool IsExpectedProbeResponse(string url, string body)
        {
            if (String.IsNullOrEmpty(body)) return false;
            if (url.IndexOf("msftconnecttest.com/connecttest.txt", StringComparison.OrdinalIgnoreCase) >= 0)
                return String.Equals(body.Trim(), "Microsoft Connect Test", StringComparison.OrdinalIgnoreCase);
            if (url.IndexOf("captive.apple.com/hotspot-detect.html", StringComparison.OrdinalIgnoreCase) >= 0)
                return Regex.IsMatch(body, @"(?is)<title>\s*success\s*</title>");
            return false;
        }

        private static string ReadBody(HttpWebResponse response)
        {
            try
            {
                Encoding encoding = Encoding.UTF8;
                string charset = response.CharacterSet;
                if (!String.IsNullOrEmpty(charset))
                {
                    try { encoding = Encoding.GetEncoding(charset); }
                    catch { }
                }
                using (Stream stream = response.GetResponseStream())
                using (StreamReader reader = new StreamReader(stream, encoding))
                    return reader.ReadToEnd();
            }
            catch { return String.Empty; }
        }

        private static string Compact(string value, int limit)
        {
            if (String.IsNullOrEmpty(value)) return String.Empty;
            StringBuilder builder = new StringBuilder(value.Length);
            foreach (char c in value) builder.Append(Char.IsControl(c) ? ' ' : c);
            string text = Regex.Replace(builder.ToString(), @"\s+", " ").Trim();
            if (text.Length > limit) text = text.Substring(0, limit) + "…";
            return text;
        }

        private static Uri FindPortalInBody(string body, Uri baseUri)
        {
            if (String.IsNullOrEmpty(body)) return null;
            List<string> raws = new List<string>();

            foreach (Match match in Regex.Matches(body,
                @"(?is)location(?:\s*\.\s*(?:href|replace))?\s*[=\(]\s*[""']([^""'<>]+)[""']"))
                raws.Add(match.Groups[1].Value);

            Match refresh = Regex.Match(body,
                @"(?is)<meta[^>]+http-equiv\s*=\s*[""']?refresh[""']?[^>]+content\s*=\s*[""'][^""']*url\s*=\s*([^""'\s>]+)");
            if (refresh.Success) raws.Add(refresh.Groups[1].Value);

            foreach (Match match in Regex.Matches(body, @"https?://[^\s'""<>\\]+"))
                raws.Add(match.Value);

            Uri best = null;
            int bestScore = 0;
            foreach (string raw in raws)
            {
                Uri candidate = MakePortalCandidate(raw, baseUri);
                if (candidate == null) continue;
                int score = ScorePortal(candidate);
                if (score > bestScore) { best = candidate; bestScore = score; }
            }
            return best;
        }

        private static int ScorePortal(Uri uri)
        {
            string path = uri.AbsolutePath.ToLowerInvariant();
            int score = 1;
            if (path.EndsWith("index.jsp")) score += 20;
            else if (path.IndexOf("eportal") >= 0) score += 12;
            else if (path.IndexOf("portal") >= 0 || path.IndexOf("login") >= 0 ||
                     path.IndexOf("auth") >= 0 || path.IndexOf("wlan") >= 0) score += 8;
            if (HasSessionQuery(uri)) score += 6;
            return score;
        }

        private static bool HasSessionQuery(Uri uri)
        {
            return uri != null && !String.IsNullOrEmpty(uri.Query) && uri.Query.Length > 8;
        }

        private static Uri MakePortalCandidate(string raw, Uri baseUri)
        {
            if (String.IsNullOrWhiteSpace(raw)) return null;
            string value = DecodeHtml(raw.Trim().TrimEnd(';', ')', ','));
            try
            {
                Uri uri;
                if (!Uri.TryCreate(baseUri, value, out uri)) return null;
                if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
                if (!IsPrivateAddress(uri)) return null;
                return uri;
            }
            catch { return null; }
        }

        private static string DecodeHtml(string value)
        {
            if (String.IsNullOrEmpty(value)) return value;
            return value.Replace("&amp;", "&").Replace("&quot;", "\"").Replace("&#39;", "'")
                        .Replace("&lt;", "<").Replace("&gt;", ">");
        }

        private static bool IsPrivateAddress(Uri uri)
        {
            if (uri == null || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)) return false;
            try
            {
                IPAddress literal;
                IPAddress[] addresses = IPAddress.TryParse(uri.Host, out literal)
                    ? new[] { literal }
                    : Dns.GetHostAddresses(uri.DnsSafeHost);
                foreach (IPAddress address in addresses)
                {
                    if (address.AddressFamily != AddressFamily.InterNetwork) continue;
                    byte[] b = address.GetAddressBytes();
                    if (b[0] == 10) return true;
                    if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
                    if (b[0] == 192 && b[1] == 168) return true;
                }
            }
            catch { }
            return false;
        }

        private static string InterFacePath(Uri portal)
        {
            string path = portal.AbsolutePath;
            if (Regex.IsMatch(path, @"(?i)index\.jsp$"))
                return Regex.Replace(path, @"(?i)index\.jsp$", "InterFace.do");
            if (path.EndsWith("/")) return path + "InterFace.do";
            int slash = path.LastIndexOf('/');
            return (slash >= 0 ? path.Substring(0, slash + 1) : "/") + "InterFace.do";
        }

        private static string SubmitLogin(Uri portal)
        {
            try
            {
                AccountSettings account = LocalData.LoadCached();
                if (account == null || String.IsNullOrWhiteSpace(account.UserName) || String.IsNullOrEmpty(account.Password))
                    return "找到了认证入口，但账号设置不可用；请重新保存账号和密码";
                if (!IsPrivateAddress(portal)) return "认证入口地址无效，等待下次检测";

                string query = portal.Query.TrimStart('?');
                if (String.IsNullOrWhiteSpace(query)) return "认证入口缺少本次会话参数；点击“打开认证页面”继续";

                CookieContainer cookies = new CookieContainer();
                string pageError = OpenPortalSession(portal, cookies);
                if (!String.IsNullOrEmpty(pageError)) return pageError;

                LoginOutcome outcome = PostLogin(portal, account, query, cookies, String.Empty);
                if (outcome.Success) return SuccessMessage(outcome);

                if (outcome.PageExpired && !String.IsNullOrEmpty(outcome.Token))
                {
                    outcome = PostLogin(portal, account, query, cookies, outcome.Token);
                    if (outcome.Success) return SuccessMessage(outcome);
                }

                string detail = String.IsNullOrEmpty(outcome.Message) ? "认证未通过" : "认证失败：" + outcome.Message;
                LocalData.Log(detail + "（入口 " + portal.AbsoluteUri + "）");
                return detail + "，稍后自动重试";
            }
            catch (Exception ex)
            {
                LocalData.Log("认证请求异常：" + ex.Message);
                return "认证请求未完成，稍后会自动重试";
            }
        }

        private static string SuccessMessage(LoginOutcome outcome)
        {
            return String.IsNullOrEmpty(outcome.Message) ? "认证已通过，正在确认联网状态" : "认证已通过：" + outcome.Message;
        }

        private static string OpenPortalSession(Uri portal, CookieContainer cookies)
        {
            HttpWebResponse response = null;
            try
            {
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(portal);
                request.Method = "GET";
                request.AllowAutoRedirect = true;
                request.Proxy = null;
                request.CookieContainer = cookies;
                request.Timeout = 8000;
                request.ReadWriteTimeout = 8000;
                request.UserAgent = BrowserUserAgent;
                try { response = (HttpWebResponse)request.GetResponse(); }
                catch (WebException ex)
                {
                    response = ex.Response as HttpWebResponse;
                    if (response == null) return "打不开认证入口页面，稍后自动重试";
                }

                string body = ReadBody(response);
                if (body.IndexOf("设备未注册", StringComparison.Ordinal) >= 0)
                    return "认证入口拒绝了本次会话（门户提示设备未注册），等待下次检测";
                if (String.IsNullOrWhiteSpace(body))
                    return "认证入口返回空页面，稍后自动重试";
                return null;
            }
            catch
            {
                return "打不开认证入口页面，稍后自动重试";
            }
            finally
            {
                if (response != null) response.Close();
            }
        }

        private static LoginOutcome PostLogin(Uri portal, AccountSettings account, string query,
            CookieContainer cookies, string token)
        {
            UriBuilder builder = new UriBuilder(portal);
            builder.Path = InterFacePath(portal);
            builder.Query = "method=login";

            string form = "userId=" + EscapeTwice(account.UserName) +
                "&password=" + Uri.EscapeDataString(account.Password) +
                "&service=" + account.ServiceCode +
                "&queryString=" + query.Replace("&", "%2526").Replace("=", "%253D") +
                "&operatorPwd=&operatorUserId=&validcode=&passwordEncrypt=false";
            if (!String.IsNullOrEmpty(token)) form += "&loginToken=" + Uri.EscapeDataString(token);

            byte[] bytes = Encoding.UTF8.GetBytes(form);
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(builder.Uri);
            request.Method = "POST";
            request.AllowAutoRedirect = false;
            request.Proxy = null;
            request.CookieContainer = cookies;
            request.Timeout = 12000;
            request.ReadWriteTimeout = 12000;
            request.ContentType = "application/x-www-form-urlencoded; charset=UTF-8";
            request.UserAgent = BrowserUserAgent;
            try { request.Referer = portal.AbsoluteUri; }
            catch { }
            request.ContentLength = bytes.Length;
            using (Stream stream = request.GetRequestStream())
                stream.Write(bytes, 0, bytes.Length);

            HttpWebResponse response = null;
            try
            {
                try { response = (HttpWebResponse)request.GetResponse(); }
                catch (WebException ex)
                {
                    response = ex.Response as HttpWebResponse;
                    if (response == null) return new LoginOutcome { Message = "认证服务器暂不可达" };
                }
                return ParseLoginOutcome(ReadBody(response));
            }
            finally
            {
                if (response != null) response.Close();
            }
        }

        private static string EscapeTwice(string value)
        {
            return Uri.EscapeDataString(Uri.EscapeDataString(value ?? String.Empty));
        }

        private static LoginOutcome ParseLoginOutcome(string body)
        {
            LoginOutcome outcome = new LoginOutcome();
            if (String.IsNullOrWhiteSpace(body))
            {
                outcome.Message = "认证服务器返回空响应";
                return outcome;
            }

            Match result = Regex.Match(body, "\"result\"\\s*:\\s*\"([^\"]*)\"");
            Match message = Regex.Match(body, "\"message\"\\s*:\\s*\"([^\"]*)\"");
            Match token = Regex.Match(body, "\"loginToken\"\\s*:\\s*\"([^\"]*)\"");

            if (result.Success)
                outcome.Success = String.Equals(result.Groups[1].Value, "success", StringComparison.OrdinalIgnoreCase);
            else
                outcome.Success = body.IndexOf("\"fail\"", StringComparison.OrdinalIgnoreCase) < 0 &&
                                  body.IndexOf("success", StringComparison.OrdinalIgnoreCase) >= 0;

            outcome.Message = message.Success ? DecodeJson(message.Groups[1].Value) : Compact(body, 90);
            outcome.Token = token.Success ? token.Groups[1].Value : String.Empty;

            string lower = outcome.Message.ToLowerInvariant();
            outcome.PageExpired = lower.IndexOf("page expired") >= 0 ||
                                  lower.IndexOf("login again") >= 0 ||
                                  outcome.Message.IndexOf("页面过期") >= 0;
            return outcome;
        }

        private static string DecodeJson(string value)
        {
            if (String.IsNullOrEmpty(value)) return value;
            string text = Regex.Replace(value, @"\\u([0-9a-fA-F]{4})", delegate(Match match)
            {
                return ((char)Convert.ToInt32(match.Groups[1].Value, 16)).ToString();
            });
            return text.Replace("\\/", "/").Replace("\\\"", "\"").Replace("\\\\", "\\")
                       .Replace("\\r", " ").Replace("\\n", " ");
        }

        public static string OpenPortalPage()
        {
            PortalState state = CheckPortal();
            if (state.Online) return "网络检测已显示联网正常，无需打开认证页面";
            if (state.Portal == null || !HasSessionQuery(state.Portal))
            {
                LocalData.Log("门户探测未取得入口：" + state.Evidence);
                return "本次探测没有拿到带会话参数的认证链接（" + Compact(state.Evidence, 60) +
                    "）；请确认已连接 i-Zijin 后重试";
            }
            ProcessStartInfo info = new ProcessStartInfo(state.Portal.AbsoluteUri);
            info.UseShellExecute = true;
            Process.Start(info);
            return "已打开本次校园网认证页面，请在浏览器中完成登录";
        }

        public static void Diagnose()
        {
            StringBuilder report = new StringBuilder();
            try
            {
                report.AppendLine("i-Zijin 诊断报告 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                report.AppendLine("程序：" + ExecutablePath);
                report.AppendLine("版本：" + Assembly.GetExecutingAssembly().GetName().Version);
                report.AppendLine("SSID：" + (GetSsid() ?? "未连接"));
                report.AppendLine("自启偏好：" + (ShouldAutoStartAtLogin() ? "开启" : "关闭"));
                report.AppendLine("启动快捷方式：" + (GetStartupShortcutPath() ?? "不可用"));
                report.AppendLine("快捷方式指向当前程序：" + (IsAutoStartConfigured() ? "是" : "否"));
                report.AppendLine("自启 Run 项残留：" + (ReadRunEntry() ?? "无"));

                PortalState state = CheckPortal();
                report.AppendLine("探测结论：" + (state.Online ? "已联网，无需认证" : "未联网"));
                report.AppendLine("认证入口：" + (state.Portal == null ? "未取得" : state.Portal.AbsoluteUri));
                report.AppendLine("探测证据：" + state.Evidence);

                AccountSettings account = LocalData.Load();
                report.AppendLine("已保存账号：" +
                    (account == null || String.IsNullOrEmpty(account.UserName) ? "未保存" : account.UserName));
                report.AppendLine("登录状态：" + String.Join("|", LocalData.ReadStatus()));
            }
            catch (Exception ex)
            {
                report.AppendLine("诊断异常：" + ex.Message);
            }

            try
            {
                Directory.CreateDirectory(LocalData.Folder);
                string path = Path.Combine(LocalData.Folder, "diagnose.txt");
                File.WriteAllText(path, report.ToString(), Encoding.UTF8);
                LocalData.Log("诊断报告已写入 " + path);
            }
            catch { }
        }
    }

    // 常驻托盘：图标颜色跟随 status.txt 的状态，右键可开界面 / 开认证页 / 退出。
    // 只由后台进程创建，避免与界面进程重复出图标。
    internal sealed class TrayHost : IDisposable
    {
        private readonly EventWaitHandle stopEvent;
        private readonly Dictionary<string, Drawing.Icon> iconCache =
            new Dictionary<string, Drawing.Icon>(StringComparer.Ordinal);
        private readonly List<IntPtr> iconHandles = new List<IntPtr>();
        private Drawing.Icon baseIcon;
        private Forms.NotifyIcon notifyIcon;
        private Forms.Timer timer;
        private Forms.ApplicationContext context;
        private Forms.ToolStripMenuItem statusItem;
        private string lastState;
        private bool disposed;

        public TrayHost(EventWaitHandle stopEvent)
        {
            this.stopEvent = stopEvent;
            try
            {
                string exe = Assembly.GetExecutingAssembly().Location;
                if (!String.IsNullOrEmpty(exe) && File.Exists(exe))
                    baseIcon = Drawing.Icon.ExtractAssociatedIcon(exe);
            }
            catch { }
            if (baseIcon == null)
            {
                try { baseIcon = Drawing.SystemIcons.Application; }
                catch { }
            }
        }

        public void RunMessageLoop()
        {
            context = new Forms.ApplicationContext();
            BuildNotifyIcon();

            timer = new Forms.Timer();
            timer.Interval = 2000;
            timer.Tick += delegate { Refresh(); };
            timer.Start();
            Refresh();

            Forms.Application.Run(context);

            try { timer.Stop(); } catch { }
        }

        private void BuildNotifyIcon()
        {
            notifyIcon = new Forms.NotifyIcon();
            notifyIcon.Icon = IconForState(null);
            notifyIcon.Text = "i-Zijin 校园网助手";
            notifyIcon.Visible = true;
            notifyIcon.DoubleClick += delegate { OpenInterface(); };

            Forms.ContextMenuStrip menu = new Forms.ContextMenuStrip();
            menu.ShowImageMargin = false;

            statusItem = new Forms.ToolStripMenuItem("状态：等待连接");
            statusItem.Enabled = false;
            menu.Items.Add(statusItem);
            menu.Items.Add(new Forms.ToolStripSeparator());

            Forms.ToolStripMenuItem open = new Forms.ToolStripMenuItem("打开界面");
            open.Click += delegate { OpenInterface(); };
            menu.Items.Add(open);

            Forms.ToolStripMenuItem portal = new Forms.ToolStripMenuItem("打开认证页面");
            portal.Click += delegate { OpenPortalPageAsync(); };
            menu.Items.Add(portal);

            Forms.ToolStripMenuItem stopItem = new Forms.ToolStripMenuItem("停止自动认证");
            stopItem.Click += delegate { StopAll(); };
            menu.Items.Add(stopItem);

            menu.Items.Add(new Forms.ToolStripSeparator());
            Forms.ToolStripMenuItem quit = new Forms.ToolStripMenuItem("退出");
            quit.Click += delegate { Quit(); };
            menu.Items.Add(quit);

            notifyIcon.ContextMenuStrip = menu;
        }

        private void Refresh()
        {
            if (disposed) return;
            try
            {
                if (stopEvent != null && stopEvent.WaitOne(0))
                {
                    Forms.Application.Exit();
                    return;
                }

                string[] status = LocalData.ReadStatus();
                string state = status.Length > 0 ? status[0] : "idle";
                string detail = status.Length > 1 ? status[1] : String.Empty;

                notifyIcon.Text = Truncate("i-Zijin｜" + StateTitle(state) + "：" + detail, 63);
                if (statusItem != null) statusItem.Text = Truncate("状态：" + StateTitle(state) + " - " + detail, 80);

                if (!String.Equals(state, lastState, StringComparison.Ordinal))
                {
                    lastState = state;
                    notifyIcon.Icon = IconForState(state);
                }
            }
            catch { }
        }

        private static string StateTitle(string state)
        {
            if (state == "active") return "连接正常";
            if (state == "connecting") return "正在连接";
            if (state == "pending") return "正在认证";
            if (state == "waiting") return "等待认证入口";
            if (state == "outside") return "非认证时段";
            if (state == "error") return "需要检查";
            return "等待连接";
        }

        private static Drawing.Color DotColor(string state)
        {
            if (state == "active") return Drawing.Color.FromArgb(255, 27, 154, 119);
            if (state == "error") return Drawing.Color.FromArgb(255, 199, 92, 92);
            if (state == "connecting" || state == "pending" || state == "waiting")
                return Drawing.Color.FromArgb(255, 212, 150, 47);
            return Drawing.Color.FromArgb(255, 135, 150, 169);
        }

        private Drawing.Icon IconForState(string state)
        {
            string key = String.IsNullOrEmpty(state) ? "idle" : state;
            Drawing.Icon cached;
            if (iconCache.TryGetValue(key, out cached)) return cached;

            Drawing.Icon result = null;
            try
            {
                using (Drawing.Bitmap canvas = new Drawing.Bitmap(32, 32))
                {
                    using (Drawing.Graphics graphics = Drawing.Graphics.FromImage(canvas))
                    {
                        graphics.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        graphics.InterpolationMode = Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        graphics.Clear(Drawing.Color.Transparent);
                        if (baseIcon != null)
                        {
                            using (Drawing.Icon scaled = new Drawing.Icon(baseIcon, 32, 32))
                                graphics.DrawIcon(scaled, new Drawing.Rectangle(0, 0, 32, 32));
                        }
                        using (Drawing.SolidBrush brush = new Drawing.SolidBrush(DotColor(key)))
                            graphics.FillEllipse(brush, 18, 18, 13, 13);
                        using (Drawing.Pen pen = new Drawing.Pen(Drawing.Color.White, 1.6f))
                            graphics.DrawEllipse(pen, 18, 18, 13, 13);
                    }
                    IntPtr handle = canvas.GetHicon();
                    iconHandles.Add(handle);
                    result = Drawing.Icon.FromHandle(handle);
                }
            }
            catch { }

            if (result == null) result = baseIcon != null ? baseIcon : Drawing.SystemIcons.Application;
            iconCache[key] = result;
            return result;
        }

        private static string Truncate(string value, int limit)
        {
            if (String.IsNullOrEmpty(value)) return String.Empty;
            if (value.Length <= limit) return value;
            return value.Substring(0, limit - 1) + "…";
        }

        private void OpenInterface()
        {
            try
            {
                string exe = Assembly.GetExecutingAssembly().Location;
                ProcessStartInfo info = new ProcessStartInfo(exe);
                info.UseShellExecute = true;
                info.WorkingDirectory = Path.GetDirectoryName(exe);
                Process.Start(info);
            }
            catch (Exception ex)
            {
                LocalData.Log("托盘：打开界面失败 " + ex.Message);
            }
        }

        private void OpenPortalPageAsync()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string detail = BackgroundRunner.OpenPortalPage();
                    LocalData.Log("托盘：打开认证页面 " + (detail ?? String.Empty));
                }
                catch (Exception ex)
                {
                    LocalData.Log("托盘：打开认证页面失败 " + ex.Message);
                }
            });
        }

        private void StopAll()
        {
            try
            {
                BackgroundRunner.ConfigureAutoStart(false);
                if (stopEvent != null) stopEvent.Set();
            }
            catch { }
            LocalData.Status("idle", "自动认证已停止");
            Forms.Application.Exit();
        }

        private void Quit()
        {
            try { if (stopEvent != null) stopEvent.Set(); }
            catch { }
            Forms.Application.Exit();
        }

        public void Dispose()
        {
            disposed = true;
            try { if (timer != null) { timer.Stop(); timer.Dispose(); } }
            catch { }
            try
            {
                if (notifyIcon != null)
                {
                    notifyIcon.Visible = false;
                    if (notifyIcon.ContextMenuStrip != null) notifyIcon.ContextMenuStrip.Dispose();
                    notifyIcon.Dispose();
                }
            }
            catch { }
            try
            {
                foreach (Drawing.Icon icon in iconCache.Values)
                {
                    if (icon == null || ReferenceEquals(icon, baseIcon)) continue;
                    try { icon.Dispose(); } catch { }
                }
                iconCache.Clear();
                foreach (IntPtr handle in iconHandles)
                {
                    try { DestroyIcon(handle); } catch { }
                }
                iconHandles.Clear();
            }
            catch { }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr handle);
    }


    internal sealed class MainWindow : Window
    {
        private readonly TextBox userBox;
        private readonly PasswordBox passwordBox;
        private readonly ComboBox serviceBox;
        private readonly CheckBox autoStartBox;
        private readonly Button openPortalButton;
        private readonly TextBlock statusTitle;
        private readonly TextBlock statusDetail;
        private readonly System.Windows.Shapes.Ellipse statusDot;
        private readonly DispatcherTimer statusTimer;
        private bool allowClose;

        private static SolidColorBrush Brush(string value)
        {
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString(value));
        }

        public MainWindow()
        {
            Title = "i-Zijin";
            Width = 520;
            Height = 700;
            MinWidth = 520;
            MaxWidth = 520;
            MinHeight = 700;
            MaxHeight = 700;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            Background = Brush("#F3F6FA");
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = new FontFamily("Segoe UI");

            Grid root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(132) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            Border header = new Border { Background = Brush("#142743"), Padding = new Thickness(24, 20, 20, 18) };
            Grid headerGrid = new Grid();
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Border mark = new Border
            {
                Width = 44, Height = 44, CornerRadius = new CornerRadius(13),
                Background = Brush("#DDF7F1"), VerticalAlignment = VerticalAlignment.Top,
                Child = new TextBlock
                {
                    Text = "IZ", FontSize = 14, FontWeight = FontWeights.Bold,
                    Foreground = Brush("#167B70"), HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(mark, 0);
            headerGrid.Children.Add(mark);

            StackPanel titlePanel = new StackPanel { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            titlePanel.Children.Add(new TextBlock
            {
                Text = "i-Zijin", FontSize = 25, FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White
            });
            titlePanel.Children.Add(new TextBlock
            {
                Text = "校园网自动认证", FontSize = 13, Margin = new Thickness(1, 3, 0, 0),
                Foreground = Brush("#B8C6D8")
            });
            Grid.SetColumn(titlePanel, 1);
            headerGrid.Children.Add(titlePanel);

            StackPanel windowActions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Top
            };
            Button minimize = new Button
            {
                Content = "−", Width = 32, Height = 32, Margin = new Thickness(6, -5, 0, 0),
                FontSize = 21, FontWeight = FontWeights.Light, Foreground = Brush("#D5DFEA"),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Top,
                ToolTip = "最小化（认证继续运行）"
            };
            minimize.Click += delegate { WindowState = WindowState.Minimized; };
            minimize.MouseEnter += delegate { minimize.Foreground = Brushes.White; };
            minimize.MouseLeave += delegate { minimize.Foreground = Brush("#D5DFEA"); };

            Button close = new Button
            {
                Content = "×", Width = 32, Height = 32, Margin = new Thickness(2, -5, 0, 0),
                FontSize = 22, FontWeight = FontWeights.Light, Foreground = Brush("#D5DFEA"),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Top,
                ToolTip = "退出并停止当前后台认证"
            };
            close.Click += delegate { Close(); };
            close.MouseEnter += delegate { close.Foreground = Brushes.White; };
            close.MouseLeave += delegate { close.Foreground = Brush("#D5DFEA"); };
            windowActions.Children.Add(minimize);
            windowActions.Children.Add(close);
            Grid.SetColumn(windowActions, 2);
            headerGrid.Children.Add(windowActions);
            header.Child = headerGrid;
            header.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e)
            {
                if (e.ButtonState == MouseButtonState.Pressed && !(e.OriginalSource is Button)) DragMove();
            };
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            StackPanel body = new StackPanel { Margin = new Thickness(22, 18, 22, 16) };

            Grid statusCard = new Grid { Height = 82, Margin = new Thickness(0, 0, 0, 12) };
            statusCard.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(42) });
            statusCard.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            statusCard.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Border statusBackground = new Border
            {
                Background = Brushes.White, BorderBrush = Brush("#E2E8F0"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12)
            };
            Grid.SetColumnSpan(statusBackground, 3);
            statusCard.Children.Add(statusBackground);
            statusDot = new System.Windows.Shapes.Ellipse
            {
                Width = 11, Height = 11, Fill = Brush("#9AA8B8"),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(statusDot, 0);
            statusCard.Children.Add(statusDot);

            StackPanel statusLabels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            statusTitle = new TextBlock { Text = "尚未启动", FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Brush("#182A43") };
            statusDetail = new TextBlock { Text = "保存账号后启动认证", FontSize = 12, Margin = new Thickness(0, 4, 0, 0), Foreground = Brush("#728198") };
            statusLabels.Children.Add(statusTitle);
            statusLabels.Children.Add(statusDetail);
            Grid.SetColumn(statusLabels, 1);
            statusCard.Children.Add(statusLabels);

            Border statusBadge = new Border
            {
                Background = Brush("#F0F3F7"), CornerRadius = new CornerRadius(11),
                Padding = new Thickness(9, 5, 9, 5), Margin = new Thickness(0, 0, 14, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "i-Zijin", FontSize = 11, Foreground = Brush("#65758C") }
            };
            Grid.SetColumn(statusBadge, 2);
            statusCard.Children.Add(statusBadge);
            body.Children.Add(statusCard);

            StackPanel form = new StackPanel();
            form.Children.Add(new TextBlock
            {
                Text = "登录信息", FontSize = 14, FontWeight = FontWeights.SemiBold,
                Foreground = Brush("#182A43"), Margin = new Thickness(0, 0, 0, 11)
            });

            userBox = new TextBox
            {
                Height = 38, FontSize = 13, Foreground = Brush("#1E2D42"),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Padding = new Thickness(11, 0, 11, 0), VerticalContentAlignment = VerticalAlignment.Center
            };
            form.Children.Add(CreateField("校园网账号", userBox));

            passwordBox = new PasswordBox
            {
                Height = 38, FontSize = 13, Foreground = Brush("#1E2D42"),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                Padding = new Thickness(11, 0, 11, 0), VerticalContentAlignment = VerticalAlignment.Center
            };
            form.Children.Add(CreateField("密码", passwordBox));

            serviceBox = new ComboBox
            {
                Height = 38, FontSize = 13, Foreground = Brush("#1E2D42"),
                Background = Brushes.White, BorderThickness = new Thickness(0),
                Padding = new Thickness(7, 0, 7, 0), VerticalContentAlignment = VerticalAlignment.Center,
                ItemsSource = new[]
                {
                    new ServiceOption("校园网", "%E6%A0%A1%E5%9B%AD%E7%BD%91"),
                    new ServiceOption("中国移动", "%25E7%25A7%25BB%25E5%258A%25A8"),
                    new ServiceOption("中国联通", "%25E8%2581%2594%25E9%2580%259A"),
                    new ServiceOption("中国电信", "%25E7%2594%25B5%25E4%25BF%25A1")
                },
                DisplayMemberPath = "Name",
                SelectedValuePath = "Code"
            };
            form.Children.Add(CreateField("认证服务", serviceBox));

            Border formCard = new Border
            {
                Background = Brushes.White, BorderBrush = Brush("#E2E8F0"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12), Padding = new Thickness(16, 14, 16, 12),
                Child = form, Margin = new Thickness(0, 0, 0, 12)
            };
            body.Children.Add(formCard);

            autoStartBox = new CheckBox
            {
                Content = "登录 Windows 时自动认证",
                FontSize = 12, Foreground = Brush("#405168"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 0, 10),
                IsChecked = BackgroundRunner.IsAutoStartConfigured()
            };
            body.Children.Add(autoStartBox);

            Grid buttons = new Grid { Height = 44, Margin = new Thickness(0, 0, 0, 11) };
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Button start = MakeButton("保存并启动", "#167B70", Brushes.White);
            Button openPortal = MakeButton("打开认证页面", "#E7EEF5", Brush("#405168"));
            openPortalButton = openPortal;
            Button stop = MakeButton("停止自动认证", "#EDF1F5", Brush("#405168"));
            start.Click += StartClicked;
            openPortal.Click += OpenPortalClicked;
            stop.Click += StopClicked;
            Grid.SetColumn(start, 0);
            Grid.SetColumn(openPortal, 2);
            Grid.SetColumn(stop, 4);
            buttons.Children.Add(start);
            buttons.Children.Add(openPortal);
            buttons.Children.Add(stop);
            body.Children.Add(buttons);

            TextBlock privacy = new TextBlock
            {
                Text = "认证时段：工作日 06:00–23:00；周末全天，2027法定节假日全天。\n最小化后认证继续运行；关闭窗口停止当前后台认证，开机自启设置保留。",
                FontSize = 11, Foreground = Brush("#8491A3"),
                TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 1, 0, 1)
            };
            body.Children.Add(privacy);

            ScrollViewer bodyScroller = new ScrollViewer
            {
                Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            Grid.SetRow(bodyScroller, 1);
            root.Children.Add(bodyScroller);

            Border frame = new Border
            {
                Background = Brush("#F3F6FA"), BorderBrush = Brush("#DCE4EE"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(15),
                Child = root
            };
            Content = frame;

            statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            statusTimer.Tick += delegate { RefreshStatus(); };
            Loaded += delegate
            {
                LoadSavedSettings();
                RefreshStatus();
                statusTimer.Start();
                StartActivationListener();
            };
            Closing += OnWindowClosing;
            Closed += delegate
            {
                statusTimer.Stop();
            };
        }

        private void OnWindowClosing(object sender, CancelEventArgs e)
        {
            if (allowClose) return;
            // 关窗口只是收起界面：后台与托盘必须继续跑，否则用户一关窗就"程序消失了"
            try
            {
                if (!BackgroundRunner.IsRunning()) BackgroundRunner.Start();
            }
            catch { }
        }

        private void StartActivationListener()
        {
            Thread listener = new Thread(delegate()
            {
                try
                {
                    using (EventWaitHandle handle = new EventWaitHandle(
                        false, EventResetMode.AutoReset, BackgroundRunner.ActivateEventName))
                    {
                        while (true)
                        {
                            if (!handle.WaitOne(60000)) continue;
                            Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(delegate
                            {
                                try
                                {
                                    Show();
                                    if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                                    Activate();
                                    Topmost = true;
                                    Topmost = false;
                                    Focus();
                                }
                                catch { }
                            }));
                        }
                    }
                }
                catch { }
            });
            listener.IsBackground = true;
            listener.Start();
        }

        public void CloseForPreview()
        {
            allowClose = true;
            Close();
        }

        private UIElement CreateField(string label, Control control)
        {
            StackPanel group = new StackPanel { Margin = new Thickness(0, 0, 0, 9) };
            group.Children.Add(new TextBlock
            {
                Text = label, FontSize = 11, FontWeight = FontWeights.Medium,
                Foreground = Brush("#617188"), Margin = new Thickness(1, 0, 0, 5)
            });
            Border box = new Border
            {
                Background = Brushes.White, BorderBrush = Brush("#DCE4ED"),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7),
                Child = control
            };
            group.Children.Add(box);
            return group;
        }

        private Button MakeButton(string text, string background, Brush foreground)
        {
            Button button = new Button
            {
                Content = text, Height = 44, FontSize = 13, FontWeight = FontWeights.SemiBold,
                Foreground = foreground, Background = Brush(background),
                BorderThickness = new Thickness(0), Cursor = Cursors.Hand, Padding = new Thickness(12, 0, 12, 0)
            };
            ControlTemplate template = new ControlTemplate(typeof(Button));
            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            border.SetBinding(Border.BackgroundProperty, new Binding("Background")
            {
                RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent)
            });
            FrameworkElementFactory presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(presenter);
            template.VisualTree = border;
            button.Template = template;
            Brush normal = button.Background;
            button.MouseEnter += delegate
            {
                button.Background = Object.Equals(normal, Brush("#167B70")) ? Brush("#126B61") : Brush("#E1E7EE");
            };
            button.MouseLeave += delegate { button.Background = normal; };
            return button;
        }

        private void LoadSavedSettings()
        {
            try
            {
                AccountSettings settings = LocalData.Load();
                if (settings == null) { serviceBox.SelectedIndex = 0; return; }
                userBox.Text = settings.UserName ?? String.Empty;
                passwordBox.Password = settings.Password ?? String.Empty;
                ServiceOption match = ((IEnumerable<ServiceOption>)serviceBox.ItemsSource)
                    .FirstOrDefault(x => String.Equals(x.Code, settings.ServiceCode, StringComparison.Ordinal));
                serviceBox.SelectedItem = match ?? serviceBox.Items[0];
            }
            catch
            {
                serviceBox.SelectedIndex = 0;
                ApplyStatus("error", "无法读取加密凭据，请重新输入并保存");
            }
        }

        private void StartClicked(object sender, RoutedEventArgs e)
        {
            if (String.IsNullOrWhiteSpace(userBox.Text) || String.IsNullOrEmpty(passwordBox.Password))
            {
                ApplyStatus("error", "请输入账号和密码后再启动");
                return;
            }
            try
            {
                ServiceOption option = serviceBox.SelectedItem as ServiceOption;
                if (option == null) option = (ServiceOption)serviceBox.Items[0];
                LocalData.Save(new AccountSettings
                {
                    UserName = userBox.Text.Trim(),
                    Password = passwordBox.Password,
                    ServiceCode = option.Code
                });
                BackgroundRunner.ConfigureAutoStart(autoStartBox.IsChecked == true);
                BackgroundRunner.Start();
                ApplyStatus("pending", "设置已保存，正在检测 i-Zijin");
            }
            catch
            {
                ApplyStatus("error", "保存或启动失败，请稍后重试");
            }
        }

        private void StopClicked(object sender, RoutedEventArgs e)
        {
            try
            {
                BackgroundRunner.ConfigureAutoStart(false);
                BackgroundRunner.Stop();
                autoStartBox.IsChecked = false;
                ApplyStatus("idle", "自动认证已停止");
            }
            catch
            {
                ApplyStatus("error", "停止自动认证失败");
            }
        }

        private void OpenPortalClicked(object sender, RoutedEventArgs e)
        {
            if (!openPortalButton.IsEnabled) return;
            openPortalButton.IsEnabled = false;
            openPortalButton.Content = "正在检测…";
            ThreadPool.QueueUserWorkItem(delegate
            {
                string detail;
                string state;
                try
                {
                    detail = BackgroundRunner.OpenPortalPage();
                    state = detail.StartsWith("网络检测", StringComparison.Ordinal) ? "active" :
                        (detail.StartsWith("本次探测", StringComparison.Ordinal) ? "waiting" : "pending");
                }
                catch
                {
                    detail = "无法打开默认浏览器，请检查 Windows 浏览器设置";
                    state = "error";
                }
                try
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(delegate
                    {
                        openPortalButton.IsEnabled = true;
                        openPortalButton.Content = "打开认证页面";
                        ApplyStatus(state, detail);
                    }));
                }
                catch { }
            });
        }

        private void RefreshStatus()
        {
            string[] status = LocalData.ReadStatus();
            ApplyStatus(status[0], status[1]);
        }

        private void ApplyStatus(string state, string detail)
        {
            if (statusTitle == null) return;
            string title;
            string color;
            if (state == "active")
            {
                title = "连接正常";
                color = "#1B9A77";
            }
            else if (state == "connecting")
            {
                title = "正在连接";
                color = "#D4962F";
            }
            else if (state == "pending")
            {
                title = "正在认证";
                color = "#D4962F";
            }
            else if (state == "waiting")
            {
                title = "等待认证入口";
                color = "#D4962F";
            }
            else if (state == "outside")
            {
                title = "非认证时段";
                color = "#8796A9";
            }
            else if (state == "error")
            {
                title = "需要检查";
                color = "#C75C5C";
            }
            else
            {
                title = "等待连接";
                color = "#8796A9";
            }
            statusTitle.Text = title;
            statusDetail.Text = detail;
            statusDot.Fill = Brush(color);
        }

        public void SetPreviewState(string state)
        {
            if (state == "active") ApplyStatus("active", "网络已连接，可以正常访问互联网");
            else if (state == "pending") ApplyStatus("pending", "正在提交校园网认证");
            else if (state == "connecting") ApplyStatus("connecting", "正在自动连接 i-Zijin");
            else if (state == "waiting") ApplyStatus("waiting", "未取得当前认证链接；可点击“打开认证页面”重新检测");
            else if (state == "outside") ApplyStatus("outside", "当前不在认证时段内（工作日 23:00–06:00）");
            else if (state == "error") ApplyStatus("error", "无法读取账号设置，请重新保存");
            else ApplyStatus("idle", "保存账号后启动认证");
        }
    }
}

