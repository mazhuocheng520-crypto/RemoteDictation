using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace RemoteDictation
{
    internal static class HoldClock
    {
        private static readonly Stopwatch clock = Stopwatch.StartNew();
        internal static double Now { get { return clock.Elapsed.TotalMilliseconds; } }
    }

    // 诊断记录：只记时间、按键码、窗口类名和字数，不记听写正文。
    internal static class HoldTrace
    {
        private static readonly ConcurrentQueue<string> queue = new ConcurrentQueue<string>();
        private static string path;
        internal static bool Enabled { get { return path != null; } }
        internal static void Init(string file) { path = file; Add("trace start " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")); }
        internal static void Add(string text) { if (path != null && queue.Count < 5000) queue.Enqueue(HoldClock.Now.ToString("F0") + " " + text); }
        internal static void Flush()
        {
            if (path == null || queue.IsEmpty) return;
            StringBuilder lines = new StringBuilder(); string line;
            while (queue.TryDequeue(out line)) lines.AppendLine(line);
            try
            {
                // 满 4 MB 就把旧的改名为 .old 再接着记（以前是满了就不再记，之后出问题查不到）。
                if (File.Exists(path) && new FileInfo(path).Length >= 4 * 1024 * 1024)
                { string old = path + ".old"; if (File.Exists(old)) File.Delete(old); File.Move(path, old); }
                File.AppendAllText(path, lines.ToString(), new UTF8Encoding(false));
            }
            catch { }
        }
    }

    // 低级键盘/鼠标监听跑在独立线程上。
    // 实测 1：ToDesk 每次到前台都会装自己的低级键盘钩子并吞掉物理按键；只有比它晚装的钩子能看到。
    //         所以远控窗口在前台时，本监听会延迟重装一次，并每 3 秒补装一次，保持排在最前。
    // 实测 2：按住 Alt 不会自动重复，整个按住过程只有一次“按下”。豆包只认真实按键，
    //         所以必须在这次“按下”送达之前（钩子回调里）就把前台切到本机听写框，再放行它。
    internal sealed class RemoteHoldHook : IDisposable
    {
        private readonly Native.KeyboardProc keyboardCallback;
        private readonly object gate = new object();
        private readonly HoldSnapshot state = new HoldSnapshot();
        // 进程号会被系统复用，缓存 5 秒后重新判断。
        private readonly Dictionary<uint, KeyValuePair<bool, double>> remotePids = new Dictionary<uint, KeyValuePair<bool, double>>();
        private readonly ManualResetEvent ready = new ManualResetEvent(false);
        private Thread thread;
        private IntPtr keyboardHook;
        private volatile bool stopping;
        private volatile int voiceKey = 0xA4;
        private string startError;
        private IntPtr lastForeground;
        private bool lastForegroundRemote, downRemote;
        private double remoteSince = -1, lastInstall, lastVoiceEventAt = -100000;
        private int installs;
        internal volatile bool Armed;
        // 由控制器提供：同步切到本机听写框（返回是否已切过去）；Alt+其他键时撤回并切回远控。
        internal Func<IntPtr, int, bool> PreSwitch;
        internal Func<bool> ComboAbort;
        internal int Installs { get { return installs; } }
        internal int VoiceKey { get { return voiceKey; } set { voiceKey = value; lock (gate) { state.Held = false; state.Alone = false; } } }

        internal RemoteHoldHook() { keyboardCallback = Keyboard; }

        internal void Start()
        {
            if (thread != null) return;
            thread = new Thread(Run) { IsBackground = true, Name = "RemoteHoldHook", Priority = ThreadPriority.Highest };
            thread.SetApartmentState(ApartmentState.STA); thread.Start();
            ready.WaitOne(3000);
            if (startError != null) throw new InvalidOperationException(startError);
        }
        internal HoldSnapshot Snapshot()
        {
            lock (gate)
                return new HoldSnapshot { Held = state.Held, Alone = state.Alone, DownAt = state.DownAt, UpAt = state.UpAt,
                    DownForeground = state.DownForeground, PressSerial = state.PressSerial, EscapeSerial = state.EscapeSerial };
        }
        private void Run()
        {
            if (!Install()) { startError = "按键监听未能启用，仍可打开控制面板手动粘贴。"; ready.Set(); return; }
            ready.Set();
            using (System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 100 })
            {
                timer.Tick += delegate { Maintain(); };
                timer.Start();
                Application.Run();
            }
            Remove();
        }
        private bool Install()
        {
            Remove();
            IntPtr module = Native.GetModuleHandle(null);
            keyboardHook = Native.SetWindowsHookEx(13, keyboardCallback, module, 0);
            lastInstall = HoldClock.Now; installs++;
            if (installs > 1) HoldTrace.Add("hook reinstall #" + installs);
            return keyboardHook != IntPtr.Zero;
        }
        private void Remove()
        {
            if (keyboardHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(keyboardHook); keyboardHook = IntPtr.Zero; }
        }
        private void Maintain()
        {
            if (stopping) { Application.ExitThread(); return; }
            double now = HoldClock.Now;
            IntPtr foreground = Native.GetForegroundWindow();
            bool remote = IsRemote(foreground);
            if (foreground != lastForeground)
            {
                lastForeground = foreground; remoteSince = remote ? now : -1;
                if (HoldTrace.Enabled) HoldTrace.Add("fg " + ProcessName(foreground) + " remote=" + (remote ? 1 : 0));
            }
            lastForegroundRemote = remote;
            bool reinstall = remote && remoteSince >= 0 && now - remoteSince >= 300 && (lastInstall < remoteSince + 300 || now - lastInstall >= 3000);
            // 刚按下或松开语音键的一小会儿不重装，避免正好漏掉这次按键。
            // 不再用“是否按住”来挡：远控软件吞掉抬起时“按住”会一直卡着，以前会导致之后再也不重装、按键全被吞。
            bool recentVoice = now - lastVoiceEventAt < 1500;
            if (!recentVoice && (reinstall || now - lastInstall >= 30000)) Install();
        }
        private static string ProcessName(IntPtr hwnd)
        {
            uint pid; Native.GetWindowThreadProcessId(hwnd, out pid);
            try { using (Process process = Process.GetProcessById((int)pid)) return process.ProcessName; } catch { return "?"; }
        }
        internal bool IsRemote(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            uint pid; Native.GetWindowThreadProcessId(Native.GetAncestor(hwnd, 2), out pid);
            double now = HoldClock.Now; KeyValuePair<bool, double> cached;
            lock (remotePids) if (remotePids.TryGetValue(pid, out cached) && now - cached.Value < 5000) return cached.Key;
            bool known;
            try { using (Process process = Process.GetProcessById((int)pid)) known = RemoteWindow.IsSupportedProcess(process.ProcessName); }
            catch { known = false; }
            lock (remotePids) { if (remotePids.Count > 256) remotePids.Clear(); remotePids[pid] = new KeyValuePair<bool, double>(known, now); }
            return known;
        }
        private bool ForegroundIsRemote(IntPtr foreground)
        { return foreground == lastForeground ? lastForegroundRemote : IsRemote(foreground); }
        private IntPtr Keyboard(int code, IntPtr message, IntPtr data)
        {
            try
            {
                if (code >= 0)
                {
                    Native.KeyboardData value = (Native.KeyboardData)Marshal.PtrToStructure(data, typeof(Native.KeyboardData));
                    if ((value.flags & 0x10) == 0 && value.extra != Native.InputMarker)
                    {
                        int kind = message.ToInt32(); bool down = kind == 0x100 || kind == 0x104, up = kind == 0x101 || kind == 0x105;
                        bool requestSwitch = false, requestCombo = false; int serial = 0; IntPtr foreground = IntPtr.Zero; double downAt = 0;
                        lock (gate)
                        {
                            if (value.key == voiceKey)
                            {
                                double previousVoiceEvent = lastVoiceEventAt; lastVoiceEventAt = HoldClock.Now;
                                // 按住修饰键不会连续发“按下”。距上一次语音键事件很久又来一次按下，说明中间的抬起被别的程序吞了，当成新的一次按下。
                                if (down && state.Held && HoldClock.Now - previousVoiceEvent > 600)
                                { state.Held = false; HoldTrace.Add("hook stale-hold-reset"); }
                                if (down && !state.Held)
                                {
                                    foreground = Native.GetForegroundWindow();
                                    state.Held = true; state.Alone = true; state.DownAt = HoldClock.Now;
                                    state.DownForeground = foreground; serial = ++state.PressSerial;
                                    requestSwitch = Armed && ForegroundIsRemote(foreground);
                                    downRemote = requestSwitch;
                                }
                                else if (up && state.Held) { state.Held = false; state.UpAt = HoldClock.Now; HoldTrace.Add("hook up heldMs=" + (state.UpAt - state.DownAt).ToString("F0")); }
                            }
                            else if (down)
                            {
                                if (state.Held)
                                {
                                    state.Alone = false;
                                    // 不依赖切换是否“按时”完成：只要这次按下发生在远控前台，就交给界面判断要不要撤回。
                                    requestCombo = downRemote && HoldClock.Now - state.DownAt < 2500;
                                    downAt = state.DownAt;
                                }
                                if (value.key == 0x1B) state.EscapeSerial++;
                            }
                        }
                        if (requestSwitch && PreSwitch != null)
                        {
                            double started = HoldClock.Now;
                            bool switched = PreSwitch(foreground, serial);
                            HoldTrace.Add("hook down preSwitch=" + (switched ? 1 : 0) + " cost=" + (HoldClock.Now - started).ToString("F0") + " budget=" + OneKeyController.SwitchBudgetMilliseconds);
                        }
                        if (requestCombo && ComboAbort != null && ComboAbort())
                        {
                            // Alt+其他键是给 Mac 的 Option 组合：已切回远控，按原顺序补发 Alt 按下和这个键，吞掉原始这一下。
                            downRemote = false;
                            Native.Replay(Native.Key((ushort)voiceKey, false), Native.RawKey(value.key, value.scanCode, (value.flags & 1) != 0, false));
                            HoldTrace.Add("hook combo-replay key=" + value.key.ToString("X"));
                            return new IntPtr(1);
                        }
                    }
                }
            }
            catch { }
            return Native.CallNextHookEx(keyboardHook, code, message, data);
        }
        // 以前还监听鼠标：按住语音键时点鼠标、滚滚轮就当成 Mac 的 Option+点击，撤回听写。
        // 实际用起来滚一下滚轮听写就没了，1.1.1 起不再监听鼠标，听写中点鼠标、滚滚轮都不打断。
        public void Dispose()
        {
            stopping = true; Armed = false;
            if (thread != null && thread.IsAlive) thread.Join(1000);
            if (thread == null || !thread.IsAlive) Remove();
        }
    }

    internal sealed class OneKeyController : IDisposable
    {
        // 按下瞬间等界面线程切浮窗的上限：取系统低级钩子超时（LowLevelHooksTimeout）减去余量，最少 200、最多 600 毫秒。
        // 原来固定 200 毫秒，闲置一段时间后的第一次按下偶尔要 210 毫秒左右，就会被放弃、要按第二次。
        internal static readonly int SwitchBudgetMilliseconds = ReadSwitchBudget();
        private static int ReadSwitchBudget()
        {
            int timeout = 300; // 没设置时按较保守的值估计
            try
            {
                using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop"))
                {
                    object value = key == null ? null : key.GetValue("LowLevelHooksTimeout");
                    if (value != null) timeout = Convert.ToInt32(value);
                }
            }
            catch { }
            return Math.Max(200, Math.Min(600, timeout - 250));
        }
        private readonly HoldSession session = new HoldSession();
        private readonly RemoteHoldHook hook;
        private readonly Func<HoldSnapshot> snapshotSource;
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private readonly Control owner;
        internal readonly DictationFloat Surface = new DictationFloat();
        private readonly Func<RemoteWindow, OneKeyOptions> optionsFactory;
        private readonly Func<bool> canBegin;
        private readonly Func<string, RemoteWindow, OneKeyOptions, CancellationToken, Action, Task> deliver;
        private readonly bool testMode;
        private CancellationTokenSource cancellation;
        private RemoteWindow target;
        private OneKeyOptions options;
        private int textVersion, lastTriggeredSerial, lastEscapeSerial, triggers;
        private double changedAt, lastImeScan, lostFocusAt = -1, lastRefocus, lastSilentCheck, phantomSince = -1;
        private bool sawPhysicalDown, phantomLogged;
        private volatile bool disposing;
        private bool enabled, composeLogged, textLogged, starting, silentHinted;
        private string lastImeWindows = "";
        internal event Action<bool> ActivityChanged;
        internal event Action<string, bool> StatusChanged;
        internal event Action<RemoteWindow> TargetCaptured;
        internal bool Busy { get { return session.Active; } }
        internal IntPtr SurfaceHandle { get; private set; }
        internal int Triggers { get { return triggers; } }
        internal int HookInstalls { get { return hook == null ? 0 : hook.Installs; } }
        internal bool Enabled { get { return enabled; } set { if (!value) Cancel("远控按住听写已关闭。"); enabled = value; if (hook != null) hook.Armed = value; } }
        private int voiceKeyCode = 0xA4;
        internal int VoiceKey { set { voiceKeyCode = value; if (hook != null) hook.VoiceKey = value; } }

        internal OneKeyController(Control owner, Func<RemoteWindow, OneKeyOptions> optionsFactory, Func<bool> canBegin,
            Func<string, RemoteWindow, OneKeyOptions, CancellationToken, Action, Task> deliver, Func<HoldSnapshot> testSnapshots = null)
        {
            this.owner = owner; this.optionsFactory = optionsFactory; this.canBegin = canBegin; this.deliver = deliver;
            testMode = testSnapshots != null;
            if (!testMode)
            {
                hook = new RemoteHoldHook(); snapshotSource = hook.Snapshot;
                hook.PreSwitch = delegate(IntPtr foreground, int serial)
                {
                    double deadline = HoldClock.Now + SwitchBudgetMilliseconds;
                    return RunOnUi(delegate
                    {
                        if (HoldClock.Now > deadline) return false;
                        bool switched = PreSwitch(foreground, serial);
                        // 切完已经超时：监听那边已经把这次按下给了远控，浮窗不能再留着（否则抬起被本机拿走，Mac 上 Option 会卡住）。
                        if (switched && HoldClock.Now > deadline) { HoldTrace.Add("ui switch-late"); RollBack(foreground); return false; }
                        return switched;
                    });
                };
                hook.ComboAbort = delegate { return RunOnUi(ComboAbort); };
            }
            else snapshotSource = testSnapshots;
            Surface.Editor.TextChanged += delegate { textVersion++; changedAt = HoldClock.Now; };
            Surface.Editor.CompositionFinished += delegate { changedAt = HoldClock.Now; };
            Surface.PasteRequested += ManualPaste;
            Surface.CancelRequested += delegate { Cancel("已取消自动粘贴。文字仍保留。"); if (Surface.Editor.TextLength == 0) Surface.Hide(); };
            Surface.DiscardRequested += delegate { Cancel("已丢弃本次听写。"); if (!session.Active) { Surface.Editor.Clear(); session.Reset(); Surface.Hide(); } };
            timer.Interval = 40; timer.Tick += Tick; timer.Start();
        }
        internal void Start(bool diagnosticLog)
        {
            if (testMode) throw new InvalidOperationException("隔离测试不会安装全局监听。");
            if (diagnosticLog) HoldTrace.Init(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hold-trace.log"));
            IntPtr created = Surface.Handle; created = Surface.Editor.Handle; // 预先建好窗口，按下时只需显示和切前台
            SurfaceHandle = Surface.Handle;
            hook.Start(); enabled = true; hook.Armed = true;
        }
        // 在界面线程上同步执行，最多等 SwitchBudgetMilliseconds；超时就放弃（这次按下照常给远控）。
        private bool RunOnUi(Func<bool> action)
        {
            if (disposing || owner.IsDisposed || !owner.IsHandleCreated) return false;
            ManualResetEvent done = new ManualResetEvent(false); bool result = false;
            try { owner.BeginInvoke(new Action(delegate { try { if (!disposing) result = action(); } catch { } finally { try { done.Set(); } catch (ObjectDisposedException) { } } })); }
            catch { done.Close(); return false; }
            bool finished = done.WaitOne(SwitchBudgetMilliseconds);
            done.Close();
            return finished && result;
        }
        private bool PreSwitch(IntPtr foreground, int serial)
        {
            if (!enabled || session.Active || Native.GetForegroundWindow() != foreground || !IsRemote(foreground)) return false;
            lastTriggeredSerial = serial;
            return Begin(foreground);
        }
        // Alt+其他键：豆包还没开始，就撤回本次听写并切回远控，由监听补发组合键。
        private bool ComboAbort()
        {
            if (session.Phase != HoldPhase.Listening || Surface.Editor.Composing || textVersion != session.StartingTextVersion) return false;
            Abandon(true, false);
            return target != null && Native.GetForegroundWindow() == target.Handle;
        }
        // 豆包输入法听写时会显示一个声波小窗（ImeService 进程的 OimeVoiceWaveWindow）。别的输入法没有这个窗，按“没在听”处理。
        private static bool ImeListening()
        {
            uint ime = 0;
            foreach (Process process in Process.GetProcessesByName("ImeService")) { ime = (uint)process.Id; process.Dispose(); }
            if (ime == 0) return false;
            bool found = false;
            Native.EnumWindows(delegate(IntPtr hwnd, IntPtr unused)
            {
                uint pid; Native.GetWindowThreadProcessId(hwnd, out pid);
                if (pid == ime && Native.IsWindowVisible(hwnd))
                {
                    StringBuilder kind = new StringBuilder(64); Native.GetClassName(hwnd, kind, 64);
                    if (kind.ToString() == "OimeVoiceWaveWindow") { found = true; return false; }
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }
        private void TraceImeWindows()
        {
            if (testMode || !HoldTrace.Enabled) return;
            List<string> windows = new List<string>();
            uint ime = 0;
            foreach (Process process in Process.GetProcessesByName("ImeService")) { ime = (uint)process.Id; process.Dispose(); }
            if (ime == 0) return;
            Native.EnumWindows(delegate(IntPtr hwnd, IntPtr unused)
            {
                uint pid; Native.GetWindowThreadProcessId(hwnd, out pid);
                if (pid == ime && Native.IsWindowVisible(hwnd))
                {
                    StringBuilder kind = new StringBuilder(64); Native.GetClassName(hwnd, kind, 64);
                    Native.RECT r; Native.GetWindowRect(hwnd, out r);
                    windows.Add(kind + ":" + (r.Right - r.Left) + "x" + (r.Bottom - r.Top));
                }
                return true;
            }, IntPtr.Zero);
            windows.Sort(); string joined = string.Join(",", windows.ToArray());
            if (joined != lastImeWindows) { lastImeWindows = joined; HoldTrace.Add("ime-windows " + joined); }
        }
        internal HoldPhase TestPhase { get { return session.Phase; } }
        internal string TestDiagnostics
        { get { return "phase=" + session.Phase + "; focused=" + Surface.Ready + "; composing=" + Surface.Editor.Composing + "; everComposed=" + session.EverComposed +
            "; version=" + textVersion + "/" + session.StartingTextVersion + "; triggers=" + triggers; } }

        private bool IsRemote(IntPtr hwnd)
        {
            if (testMode) return RemoteWindow.Capture(hwnd, true) != null;
            return hook.IsRemote(hwnd);
        }
        private void Announce(string message, bool error)
        { if (StatusChanged != null) StatusChanged(message, error); }

        private void Tick(object sender, EventArgs e)
        {
            if (disposing) return;
            HoldTrace.Flush();
            try
            {
                HoldSnapshot input = snapshotSource();
                double now = HoldClock.Now;
                if (session.Active && now - lastImeScan >= 150) { lastImeScan = now; TraceImeWindows(); }
                if (input.EscapeSerial != lastEscapeSerial)
                {
                    lastEscapeSerial = input.EscapeSerial;
                    if (session.Phase == HoldPhase.Listening || session.Phase == HoldPhase.Finalizing) { Cancel("已取消自动粘贴。文字仍保留。"); return; }
                }
                if (!session.Active)
                {
                    // 真实环境只由监听在按下瞬间同步切换；超时就不再补切（按下已给了远控，补切会让远端 Option 卡住）。
                    // 隔离测试没有监听，用这里模拟触发。
                    if (!testMode || !enabled || input.PressSerial == lastTriggeredSerial) return;
                    IntPtr foreground = Native.GetForegroundWindow();
                    if (!HoldPolicy.ShouldTrigger(input.Held, input.Alone, IsRemote(foreground), foreground == input.DownForeground, true)) return;
                    lastTriggeredSerial = input.PressSerial;
                    HoldTrace.Add("ui fallback-trigger");
                    Begin(foreground);
                    return;
                }
                if (session.Phase == HoldPhase.Delivering || starting) return;
                if (target == null || !target.IsAlive) { Fail("原远控窗口已关闭，听写已取消。"); return; }
                bool nothingYet = !session.EverComposed && !Surface.Editor.Composing && textVersion == session.StartingTextVersion;
                // 抬起被别的程序吞了（锁屏、管理员确认框等）：监听以为还按着，但键其实早松开了。超过半秒就按松开处理，
                // 否则会一直卡在听写里、不停把浮窗拉回前台。
                // 只在本次确实看到过“物理按下”时才判断（个别输入法会拦下按键，那样系统里看不到按下，就不做这个判断）。
                bool held = input.Held, physical = !testMode && Native.KeyDown(voiceKeyCode);
                if (physical) sawPhysicalDown = true;
                if (held && !testMode && sawPhysicalDown && !physical)
                {
                    if (phantomSince < 0) phantomSince = now;
                    else if (now - phantomSince > 500) { held = false; if (!phantomLogged) { phantomLogged = true; HoldTrace.Add("ui phantom-hold"); } }
                }
                else phantomSince = -1;
                if (Surface.Editor.Composing) { session.EverComposed = true; if (!composeLogged) { composeLogged = true; HoldTrace.Add("ui composition-started"); } }
                if (!textLogged && textVersion > session.StartingTextVersion) { textLogged = true; HoldTrace.Add("ui first-text len=" + Surface.Editor.TextLength); }
                if (session.Phase == HoldPhase.Listening)
                {
                    // 按住时按了别的键（Mac 上的 Option 组合），且豆包还没开始：当作不是听写，安静撤回。
                    if (!input.Alone && nothingYet) { Abandon(Surface.Ready, false); return; }
                    // 按住好几秒豆包还没开始听：别让人白说一大段（日志里有按住 43 秒一个字没进的）。
                    // 豆包自己的“正在听”声波窗还在，说明只是你还没开口，不提示。
                    if (nothingYet && held && !silentHinted && now - session.StartedAt >= 2500 && now - lastSilentCheck >= 1000)
                    {
                        lastSilentCheck = now;
                        if (!ImeListening()) { silentHinted = true; HoldTrace.Add("ui ime-silent"); Surface.Status("豆包还没开始听写：松开，再按住语音键试一次", true, false); }
                    }
                    if (silentHinted && !nothingYet) { silentHinted = false; Surface.Status("正在聆听 · 松开自动粘贴 · Esc 取消", false, false); }
                    if (!KeepFocus(now, nothingYet)) return;
                    if (now - session.StartedAt >= HoldPolicy.MaximumHoldMilliseconds) { Fail("单次听写达到 5 分钟，请确认文字后粘贴。"); return; }
                    if (HoldPolicy.Released(held, input.Held ? HoldPolicy.ReleaseDebounceMilliseconds : now - input.UpAt))
                    {
                        // 只是点了一下 Alt：立刻回到远控。
                        if (nothingYet && !input.Held && input.UpAt - input.DownAt < HoldPolicy.TapMilliseconds) { Abandon(true, false); return; }
                        if (session.Release(now)) { Surface.Organizing(); HoldTrace.Add("ui released heldMs=" + (input.UpAt - input.DownAt).ToString("F0")); }
                    }
                    return;
                }
                if (!KeepFocus(now, nothingYet)) return;
                if (session.Phase == HoldPhase.Finalizing)
                {
                    // 又按住了语音键：豆包会继续往本机听写框里追加，松开后再一起判断。
                    if (held) { if (now - session.StartedAt >= HoldPolicy.MaximumHoldMilliseconds) Fail("单次听写达到 5 分钟，请确认文字后粘贴。"); return; }
                    FinishDecision decision = HoldPolicy.Decide(session.EverComposed, Surface.Editor.Composing, Surface.Editor.Text,
                        textVersion > session.StartingTextVersion, now - session.ReleasedAt, now - changedAt);
                    if (decision != FinishDecision.Wait) HoldTrace.Add("ui decision=" + decision + " len=" + Surface.Editor.TextLength + " composed=" + session.EverComposed);
                    if (decision == FinishDecision.Deliver && !Native.ModifiersHeld() && session.TryDeliver(session.Generation)) SendCurrent();
                    else if (decision == FinishDecision.Abandon) Abandon(true, true);
                    else if (decision == FinishDecision.Timeout) Fail("豆包还没给出最终文字，已停止自动粘贴。文字仍保留，可确认后手动粘贴。");
                }
            }
            catch (Exception error) { Fail(error.Message); }
        }
        // 听写还没结束时点了别的窗口：把听写框拉回前台，说完照样贴回原来的远控窗口。
        // 连续 5 秒都拉不回来（比如弹出了管理员确认框）才停下，文字保留在听写框里。
        private bool KeepFocus(double now, bool nothingYet)
        {
            if (Surface.Ready) { lostFocusAt = -1; return true; }
            if (now - session.StartedAt <= HoldPolicy.FocusGraceMilliseconds) return true;
            if (lostFocusAt < 0) lostFocusAt = now;
            if (now - lostFocusAt > 5000)
            {
                if (nothingYet) Abandon(false, false); else Fail("听写框一直被别的窗口挡住，已停止自动粘贴。文字仍保留。");
                return false;
            }
            if (now - lastRefocus >= 250)
            {
                lastRefocus = now; HoldTrace.Add("ui refocus");
                try { Native.ActivateOwnWindow(Surface.Handle); Surface.Editor.Focus(); } catch { }
            }
            return true;
        }
        // 按下瞬间只做最少的事（开会话、显示浮窗、切前台），让这次按下尽快放行给输入法；
        // 识别目标窗口身份、读取设置等放到随后的消息里完成（在下一次 Tick 之前执行）。
        private bool Begin(IntPtr foreground)
        {
            if (disposing || !canBegin()) return false;
            if (session.Phase == HoldPhase.Failed && Surface.Editor.TextLength > 0)
            { Surface.ReviewQuiet("上一次文字仍保留，请粘贴、手动编辑或丢弃后再开始。"); return false; }
            target = null; starting = true;
            session.Begin(HoldClock.Now, textVersion);
            composeLogged = false; textLogged = false; silentHinted = false; lastImeWindows = ""; lostFocusAt = -1; phantomSince = -1; sawPhysicalDown = false; phantomLogged = false;
            Surface.Prepare("");
            bool switched = Native.GetForegroundWindow() == Surface.Handle;
            // 系统没让切到浮窗：这次按下会照常给远控，浮窗不能留着。
            if (!switched && !testMode) { HoldTrace.Add("ui switch-refused"); RollBack(foreground); return false; }
            owner.BeginInvoke(new Action(delegate { FinishBegin(foreground); }));
            return switched;
        }
        private void FinishBegin(IntPtr foreground)
        {
            starting = false;
            if (disposing || session.Phase != HoldPhase.Listening) return;
            RemoteWindow destination = RemoteWindow.Capture(foreground, testMode);
            try { if (destination != null) options = optionsFactory(destination); }
            catch (Exception error) { Announce(error.Message, true); destination = null; }
            if (destination == null || !destination.IsAlive)
            { HoldTrace.Add("ui target-capture-failed"); session.Reset(); Surface.Editor.Clear(); Surface.Hide(); Native.ActivateForeign(foreground); return; }
            target = destination; triggers++;
            if (!testMode) Native.SetProp(owner.Handle, "RemoteDictation.HoldTriggers", new IntPtr(triggers));
            HoldTrace.Add("ui trigger provider=" + target.ProviderName);
            Surface.SetDestination(target.ProviderName);
            if (TargetCaptured != null) TargetCaptured(target);
            if (ActivityChanged != null) ActivityChanged(true);
        }
        private void RollBack(IntPtr foreground)
        {
            starting = false; session.Reset(); Surface.Editor.Clear(); Surface.Hide();
            try { Native.ActivateForeign(foreground); } catch { }
        }
        // 豆包没有开始听写（只是点了一下 Alt、Alt+其他键）：不留痕迹地回到远控窗口。
        private void Abandon(bool returnFocus, bool announce)
        {
            bool ownFocus = Surface.Visible && Native.GetForegroundWindow() == Surface.Handle;
            if (returnFocus && ownFocus && target != null && target.IsAlive) { try { target.Activate(); } catch { } }
            session.Reset(); Surface.Editor.Clear(); Surface.Hide();
            HoldTrace.Add("ui abandon");
            if (announce) Announce("没有识别到文字，已回到远控窗口。", false);
            if (ActivityChanged != null) ActivityChanged(false);
        }
        private async void SendCurrent()
        {
            string text = Surface.Editor.Text.TrimEnd('\r', '\n');
            RemoteWindow destination = target; OneKeyOptions frozen = options;
            cancellation = new CancellationTokenSource();
            CancellationTokenSource current = cancellation;
            Surface.Editor.ReadOnly = true;
            // 必须趁浮窗还在前台（本程序有权切前台）先切回远控窗口，再隐藏浮窗。
            // 先隐藏的话系统可能把前台交给任务栏，之后再切回远控会被拒绝（UU、向日葵上实际出现过）。
            try { destination.Activate(); } catch { }
            HoldTrace.Add("ui activate-target ok=" + (Native.GetForegroundWindow() == destination.Handle ? 1 : 0));
            Surface.Hide();
            // 粘贴键一发出，剩下的只是看画面和还原剪贴板（约 2 秒）：先把会话交还，这时再按语音键能马上说下一句。
            // 以前要等这 2 秒，期间按下会被忽略，得再按一次。
            bool released = false;
            Action pasted = delegate
            {
                if (released) return;
                released = true;
                session.Reset(); Surface.Editor.Clear(); Surface.Editor.ReadOnly = false;
                if (cancellation == current) cancellation = null;
                if (ActivityChanged != null) ActivityChanged(false);
            };
            try
            {
                await deliver(text, destination, frozen, current.Token, pasted);
                if (!released) { session.Reset(); Surface.Editor.Clear(); }
                Announce("已向原远控窗口发出粘贴指令，请在远端检查。", false);
            }
            catch (Exception error)
            {
                HoldTrace.Add("ui deliver-failed " + error.GetType().Name + ": " + error.Message);
                if (!released)
                {
                    session.Fail();
                    if (!disposing) Surface.Review(error is OperationCanceledException ? "本次粘贴已取消，文字仍保留。" : error.Message);
                    Announce("自动粘贴未完成，文字仍保留在本机。", true);
                }
            }
            finally
            {
                current.Dispose(); if (cancellation == current) cancellation = null;
                if (!released)
                {
                    Surface.Editor.ReadOnly = false;
                    if (ActivityChanged != null) ActivityChanged(false);
                }
            }
        }
        private void ManualPaste()
        {
            if (Busy || target == null || options == null) return;
            if (Surface.Editor.Composing || string.IsNullOrWhiteSpace(Surface.Editor.Text))
            { Surface.Status("请等文字完整上屏后再粘贴。", true, true); return; }
            session.BeginManualDelivery(); if (ActivityChanged != null) ActivityChanged(true); SendCurrent();
        }
        private void Fail(string message)
        {
            HoldTrace.Add("ui fail " + message);
            bool wasActive = session.Active;
            session.Fail();
            Announce(message, true);
            if (!disposing) Surface.Review(message);
            if (wasActive && ActivityChanged != null) ActivityChanged(false);
        }
        internal void Cancel(string message)
        {
            if (disposing) return;
            if (session.Phase == HoldPhase.Delivering) { if (cancellation != null) cancellation.Cancel(); return; }
            if (!session.Active) return;
            Fail(message);
        }
        internal void ReviewPending()
        { if (Surface.Editor.TextLength > 0 && !session.Active) Surface.Review("上一次本机听写文字。确认后可重新粘贴。"); }
        internal void HideForSettings()
        {
            Cancel("已切换到控制面板，文字仍保留。");
            if (session.Phase != HoldPhase.Delivering) Surface.Hide();
        }
        public void Dispose()
        {
            if (disposing) return;
            disposing = true; timer.Stop();
            if (hook != null) hook.Dispose();
            if (cancellation != null) cancellation.Cancel();
            HoldTrace.Flush();
            timer.Dispose(); Surface.Shutdown();
        }
    }
}
