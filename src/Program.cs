using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: AssemblyTitle("远控听写")]
[assembly: AssemblyDescription("在远程控制画面里按住输入法语音键说话，松开粘贴到远端")]
[assembly: AssemblyVersion("1.1.1.0")]
[assembly: AssemblyFileVersion("1.1.1.0")]
[assembly: AssemblyCopyright("MIT License. Based on DoubaoVoiceBridge (c) 2026 yupeng316888-create.")]

namespace RemoteDictation
{
    internal static class Program
    {
        internal const string Version = "1.1.1";
        [STAThread]
        private static int Main(string[] args)
        {
            Native.SetProcessDPIAware();
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            if (args.Length == 1 && args[0] == "--shutdown") return Native.SignalRunningBridge(Native.WM_BRIDGE_EXIT) ? 0 : 1;
            if (args.Length == 2 && args[0] == "--autostart")
            {
                try { if (args[1] == "on") AutoStart.Enable(); else AutoStart.Disable(); return 0; }
                catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
            }
            if (args.Length == 2 && args[0] == "--self-test") return SelfTests.Run(args[1]);
            if (args.Length == 2 && args[0] == "--diagnostics")
            {
                var windows = RemoteWindow.FindAll();
                int detectedVoiceKey; string voiceMessage;
                bool voiceReadable = DoubaoShortcut.TryRead(out detectedVoiceKey, out voiceMessage);
                File.WriteAllText(args[1], new JavaScriptSerializer().Serialize(new {
                    appVersion = Version, executable = Assembly.GetExecutingAssembly().Location, elevated = AutoStart.Elevated,
                    autoStart = AutoStart.Enabled, autoStartPointsHere = AutoStart.PointsHere(), supportedRemoteWindows = windows.Count,
                    toDeskWindows = windows.FindAll(delegate(RemoteWindow item) { return item.ProviderName == "ToDesk"; }).Count,
                    holdArmedInstances = Native.CountArmedBridges(), holdTriggers = Native.CountHoldTriggers(),
                    doubaoVoiceConfigurationReadable = voiceReadable, detectedVoiceKeyIndex = detectedVoiceKey
                })); return 0;
            }
            if (args.Length == 2 && (args[0] == "--integration-test" || args[0] == "--hold-smoke"))
            {
                MainForm preview = new MainForm(true);
                preview.Shown += async delegate
                {
                    try
                    {
                        SelfTests.FocusOwnedWindow(preview, null);
                        await System.Threading.Tasks.Task.Delay(300);
                        if (args[0] == "--integration-test") await SelfTests.Integration(preview, args[1]);
                        if (args[0] == "--hold-smoke") await SelfTests.HoldIntegration(preview, args[1]);
                    }
                    catch (Exception error) { File.WriteAllText(Path.Combine(args[1], "ui-error.txt"), error.ToString()); Environment.ExitCode = 1; }
                    finally { preview.Close(); }
                };
                Application.Run(preview); return Environment.ExitCode;
            }
            // ToDesk 以管理员权限运行；本程序权限更低时收不到它前台的按键，也发不了粘贴。
            // 手动双击启动且已设置开机自启时，改由计划任务以最高权限启动，不弹 UAC。
            if (args.Length == 0)
            {
                // 正在运行的是别的文件夹里的另一份（通常是旧版）：先让它退出，换成这一份。
                int runningPid = Native.RunningBridgeProcessId();
                string runningPath = runningPid == 0 ? null : Native.ProcessPath(runningPid);
                if (runningPath != null && !AutoStart.SamePath(runningPath, Assembly.GetExecutingAssembly().Location))
                {
                    Native.SignalRunningBridge(Native.WM_BRIDGE_EXIT);
                    try { using (Process old = Process.GetProcessById(runningPid)) old.WaitForExit(8000); } catch { }
                }
                if (Native.SignalRunningBridge(Native.WM_BRIDGE_SHOW)) return 0;
                if (!AutoStart.Elevated && AutoStart.Enabled)
                {
                    // 开机自启任务指向的就是这一份：交给任务以最高权限启动，不弹 UAC。
                    // 指向别处（比如下载了新版放到新文件夹）：不能去启动旧版，改为请求管理员权限运行这一份，启动后会把任务改指向这里。
                    if (AutoStart.PointsHere()) { if (AutoStart.RunNow()) return 0; }
                    else if (AutoStart.RelaunchElevated()) return 0;
                }
            }
            bool created; Mutex mutex;
            try { mutex = new Mutex(true, "Local\\RemoteDictation.v1", out created); }
            catch (UnauthorizedAccessException) { Native.SignalRunningBridge(Native.WM_BRIDGE_SHOW); return 0; }
            using (mutex)
            {
                if (!created) { Native.SignalRunningBridge(Native.WM_BRIDGE_SHOW); return 0; }
                Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
                { MessageBox.Show("程序遇到错误：" + e.Exception.Message + "\n请关闭后重新打开。", "远控听写"); };
                Responsiveness.Apply();
                AutoStart.UpgradeTask();
                Application.Run(new MainForm(false));
                mutex.ReleaseMutex();
            }
            return 0;
        }
    }

    internal static class AppIcon
    {
        // app.ico 由 tools/MakeIcon.cs 生成，编译时同时作为程序图标和内嵌资源。
        internal static Icon Load(int size)
        {
            try
            {
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("RemoteDictation.app.ico"))
                    if (stream != null) return new Icon(stream, new Size(size, size));
            }
            catch { }
            return SystemIcons.Application;
        }
    }

    // 开机自启：任务计划程序“登录时、最高权限”启动，后台进托盘。不用启动文件夹，因为那样只能普通权限运行。
    internal static class AutoStart
    {
        private const string TaskName = "RemoteDictation";
        internal static bool Elevated
        { get { using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator); } }
        internal static bool Enabled { get { return Schtasks("/Query /TN " + TaskName) == 0; } }
        internal static bool RunNow() { return Schtasks("/Run /TN " + TaskName) == 0; }
        internal static void Disable() { if (Enabled && Schtasks("/Delete /TN " + TaskName + " /F") != 0) throw new InvalidOperationException("无法取消开机自启。"); }
        internal static void Enable()
        {
            if (!Elevated) throw new InvalidOperationException("设置开机自启需要管理员权限运行本程序。");
            string exe = Assembly.GetExecutingAssembly().Location, user = Environment.UserDomainName + "\\" + Environment.UserName;
            string xml = "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">" +
                "<RegistrationInfo><Description>RemoteDictation：登录后在托盘运行</Description></RegistrationInfo>" +
                "<Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + SecurityElement.Escape(user) + "</UserId><Delay>PT5S</Delay></LogonTrigger></Triggers>" +
                "<Principals><Principal id=\"Author\"><UserId>" + SecurityElement.Escape(user) + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>" +
                "<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" +
                "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><ExecutionTimeLimit>PT0S</ExecutionTimeLimit><Priority>4</Priority></Settings>" +
                "<Actions Context=\"Author\"><Exec><Command>" + SecurityElement.Escape(exe) + "</Command><WorkingDirectory>" +
                SecurityElement.Escape(Path.GetDirectoryName(exe)) + "</WorkingDirectory></Exec></Actions></Task>";
            string file = Path.Combine(Path.GetTempPath(), "RemoteDictation-task.xml");
            File.WriteAllText(file, xml, Encoding.Unicode);
            try { if (Schtasks("/Create /TN " + TaskName + " /XML \"" + file + "\" /F") != 0) throw new InvalidOperationException("无法设置开机自启。"); }
            finally { try { File.Delete(file); } catch { } }
        }
        // 1.0.9 及以前建的任务是 Priority 7（任务计划程序的默认值，导出时不显示）：程序会以“低于正常”优先级、低内存/磁盘优先级运行，
        // 电脑一忙就整个卡住几秒到一分钟（日志里粘贴前停了 12～55 秒）。已开自启的话，启动时在后台把任务改成正常优先级。
        internal static void UpgradeTask()
        {
            if (!Elevated) return;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string xml;
                    // 优先级不是 4（导出的 XML 省略默认值 7），或任务指向的不是正在运行的这一份（换了文件夹的新版），都重建任务。
                    if (Schtasks("/Query /TN " + TaskName + " /XML", out xml) == 0 && (!xml.Contains("<Priority>4</Priority>") || !SamePath(TaskCommand(xml), CurrentExe))) Enable();
                }
                catch { }
            });
        }
        private static string CurrentExe { get { return Assembly.GetExecutingAssembly().Location; } }
        private static string TaskCommand(string xml)
        {
            int start = xml.IndexOf("<Command>", StringComparison.Ordinal), end = xml.IndexOf("</Command>", StringComparison.Ordinal);
            if (start < 0 || end <= start) return "";
            return System.Net.WebUtility.HtmlDecode(xml.Substring(start + 9, end - start - 9).Trim().Trim('"'));
        }
        internal static bool SamePath(string a, string b)
        {
            try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }
        internal static bool PointsHere()
        {
            string xml;
            if (Schtasks("/Query /TN " + TaskName + " /XML", out xml) != 0) return false;
            return SamePath(TaskCommand(xml), CurrentExe);
        }
        internal static bool RelaunchElevated()
        {
            try
            {
                using (Process.Start(new ProcessStartInfo(CurrentExe) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(CurrentExe) })) { }
                return true;
            }
            catch { return false; } // 用户在 UAC 里点了“否”：照常以普通权限运行
        }
        private static int Schtasks(string arguments) { string unused; return Schtasks(arguments, out unused); }
        private static int Schtasks(string arguments, out string output)
        {
            ProcessStartInfo info = new ProcessStartInfo("schtasks.exe", arguments) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            using (Process process = Process.Start(info)) { output = process.StandardOutput.ReadToEnd(); process.StandardError.ReadToEnd(); process.WaitForExit(10000); return process.HasExited ? process.ExitCode : -1; }
        }
    }

    // 按键监听和切浮窗都要“立刻”响应：进程用略高于正常的优先级，内存、磁盘优先级恢复正常，并关掉系统的节能降频。
    // 本程序平时几乎不占 CPU，提高优先级不会影响别的程序。
    internal static class Responsiveness
    {
        [StructLayout(LayoutKind.Sequential)] private struct PowerThrottling { public uint Version, ControlMask, StateMask; }
        [StructLayout(LayoutKind.Sequential)] private struct MemoryPriority { public uint Value; }
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] private static extern bool SetPriorityClass(IntPtr process, uint priority);
        [DllImport("kernel32.dll")] private static extern bool SetProcessInformation(IntPtr process, int kind, ref PowerThrottling value, int size);
        [DllImport("kernel32.dll")] private static extern bool SetProcessInformation(IntPtr process, int kind, ref MemoryPriority value, int size);
        [DllImport("ntdll.dll")] private static extern int NtSetInformationProcess(IntPtr process, int kind, ref int value, int size);
        internal static void Apply()
        {
            IntPtr self = GetCurrentProcess();
            try { SetPriorityClass(self, 0x8000); } catch { }                       // ABOVE_NORMAL_PRIORITY_CLASS
            try { MemoryPriority memory = new MemoryPriority { Value = 5 };         // MEMORY_PRIORITY_NORMAL
                  SetProcessInformation(self, 0, ref memory, Marshal.SizeOf(typeof(MemoryPriority))); } catch { }
            try { int io = 2; NtSetInformationProcess(self, 33, ref io, 4); } catch { } // ProcessIoPriority = Normal
            try { PowerThrottling power = new PowerThrottling { Version = 1, ControlMask = 1 | 4, StateMask = 0 }; // 不降频、不放宽计时器
                  SetProcessInformation(self, 4, ref power, Marshal.SizeOf(typeof(PowerThrottling))); } catch { }
        }
    }

    internal static class Memory
    {
        [DllImport("kernel32.dll")] private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimum, IntPtr maximum);
        // 空闲时回收托管内存。不再把整个工作集清空：清空后下一次按语音键要重新调回内存页，切浮窗会变慢，偶尔超时要按第二次。
        internal static void Trim()
        { try { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); } catch { } }
    }
}
