// Insert 캡처 - 단축키 한 번으로 게임 스크린샷(기본 Insert)과 하이라이트 영상(기본 Alt+Insert)을 저장하는 트레이 프로그램
// 빌드: build.bat (Windows 기본 .NET Framework 4 컴파일러 사용, C# 5 문법)
// https://opensource.org/licenses/MIT - LICENSE 파일 참고

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Media;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("Insert 캡처")]
[assembly: System.Reflection.AssemblyProduct("Insert 캡처")]
[assembly: System.Reflection.AssemblyVersion("1.3.1.0")]
// Windows DLL은 System32에서만 찾는다. exe와 같은 폴더의 dxgi.dll(게임 그래픽 모드 등)을 잘못 불러오지 않게
[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]

namespace InsertCapture
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool autostart = false, restarting = false, wantHighlight = false, wantScreenshot = false;
            foreach (string a in args)
            {
                if (string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase)) autostart = true;
                if (string.Equals(a, "--restart", StringComparison.OrdinalIgnoreCase)) restarting = true;
                if (string.Equals(a, "--highlight", StringComparison.OrdinalIgnoreCase)) wantHighlight = true;
                if (string.Equals(a, "--screenshot", StringComparison.OrdinalIgnoreCase)) wantScreenshot = true;
            }

            // 관리자/일반 권한 인스턴스끼리도 서로 찾을 수 있도록 누구나 열 수 있는 보안 설정으로 만든다
            bool alreadyRunning;
            WaitHandle mutex = SharedHandles.CreateMutex("Local\\InsertCapture_Instance", out alreadyRunning);
            if (alreadyRunning && restarting)
            {
                // 관리자 권한으로 다시 실행하는 중: 이전 인스턴스가 끝날 때까지 기다린다
                for (int i = 0; i < 40 && mutex == null; i++)
                {
                    Thread.Sleep(250);
                    mutex = SharedHandles.CreateMutex("Local\\InsertCapture_Instance", out alreadyRunning);
                }
                if (mutex != null && alreadyRunning)
                {
                    try { alreadyRunning = !mutex.WaitOne(10000); }
                    catch (AbandonedMutexException) { alreadyRunning = false; }
                }
            }

            bool dummy;
            EventWaitHandle showSignal = SharedHandles.CreateEvent("Local\\InsertCapture_Show", out dummy);
            EventWaitHandle shotSignal = SharedHandles.CreateEvent("Local\\InsertCapture_Screenshot", out dummy);
            EventWaitHandle highlightSignal = SharedHandles.CreateEvent("Local\\InsertCapture_Highlight", out dummy);

            if (alreadyRunning)
            {
                // 이미 실행 중이면: --highlight / --screenshot은 그쪽에 저장을 요청하고, 그 밖에는 설정 창을 띄운다
                if (wantHighlight && highlightSignal != null) highlightSignal.Set();
                else if (wantScreenshot && shotSignal != null) shotSignal.Set();
                else if (!autostart && showSignal != null)
                {
                    Native.AllowSetForegroundWindow(uint.MaxValue);
                    showSignal.Set();
                }
                else if (!autostart)
                {
                    MessageBox.Show("Insert 캡처가 이미 실행 중입니다.\n작업 표시줄의 숨겨진 아이콘(^)을 확인하세요.",
                        "Insert 캡처", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return;
            }

            Native.EnableDpiAwareness();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            TrayApp app = new TrayApp(showSignal, shotSignal, highlightSignal, autostart);
            if (!app.Failed) Application.Run(app);

            GC.KeepAlive(mutex);
            GC.KeepAlive(showSignal);
            GC.KeepAlive(shotSignal);
            GC.KeepAlive(highlightSignal);
        }
    }

    internal enum CaptureMode
    {
        ActiveWindow = 0, // 지금 앞에 있는 창(게임)의 화면 영역만
        Monitor = 1       // 게임이 떠 있는 모니터 전체
    }

    internal enum PressKind { First, Double, Ignored }

    // 단축키를 한 번 눌렀는지 빠르게 두 번 눌렀는지 가린다
    internal sealed class DoublePress
    {
        public const long Window = 4 * Clock.Second / 10;
        private long pending, ignoreUntil;

        public PressKind Press(long now)
        {
            if (now < ignoreUntil) return PressKind.Ignored; // 세 번 눌렀을 때 켜자마자 저장하려 들지 않게
            if (pending != 0 && now - pending <= Window)
            {
                pending = 0;
                ignoreUntil = now + Window;
                return PressKind.Double;
            }
            pending = now;
            return PressKind.First;
        }

        // 두 번째 누름을 기다리던 시간이 지났는지
        public bool Expired(long now) { return pending != 0 && now - pending > Window; }

        // 한 번만 누른 것으로 확정하고 누른 시각을 돌려준다. 기다리던 것이 없으면 0
        public long TakeSingle()
        {
            long time = pending;
            pending = 0;
            return time;
        }
    }

    // ───────────────────────────── 트레이 앱 ─────────────────────────────
    internal sealed class TrayApp : ApplicationContext
    {
        private static readonly MethodInfo ShowContextMenuMethod =
            typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic);

        internal readonly Settings Config;
        internal readonly Icon AppIconImage;
        internal readonly bool Failed;

        private readonly NotifyIcon tray;
        private readonly Control invoker;
        private readonly KeyboardHook hook;
        private readonly SoundPlayer shutter, highlightStartSound, highlightDoneSound, recordOnSound, recordOffSound;
        private HighlightRecorder recorder;
        private int highlightsSaving;
        private long lastHighlightPress;
        private readonly DoublePress highlightPresses = new DoublePress();
        private readonly System.Windows.Forms.Timer highlightPressTimer = new System.Windows.Forms.Timer();
        private readonly List<Task> saving = new List<Task>(); // 종료할 때 마저 기다릴 저장 작업
        private readonly EventHandler displayChanged;
        private ToolStripMenuItem openLastItem;
        private SettingsForm settingsForm;
        private System.Windows.Forms.Timer elevationTimer;
        private readonly System.Collections.Generic.HashSet<uint> warnedPids = new System.Collections.Generic.HashSet<uint>();
        private uint lastForegroundPid;
        private MethodInvoker balloonAction;
        private string lastFile;
        private int sessionCount;
        private bool exiting;

        public TrayApp(EventWaitHandle showSignal, EventWaitHandle shotSignal, EventWaitHandle highlightSignal, bool autostart)
        {
            Config = Settings.Load();
            AppIconImage = AppIcon.Create();

            invoker = new Control();
            IntPtr forceHandle = invoker.Handle; // UI 스레드로 작업을 넘기기 위한 숨은 컨트롤

            shutter = LoadSound(Shutter.BuildWav());
            highlightStartSound = LoadSound(Shutter.BuildTones(880));
            highlightDoneSound = LoadSound(Shutter.BuildTones(660, 990));
            recordOnSound = LoadSound(Shutter.BuildTones(523, 659, 784)); // 올라가는 소리: 켜짐
            recordOffSound = LoadSound(Shutter.BuildTones(784, 659, 523)); // 내려가는 소리: 꺼짐
            highlightPressTimer.Interval = (int)(DoublePress.Window / (Clock.Second / 1000));
            highlightPressTimer.Tick += delegate { FinishSinglePress(); };

            tray = new NotifyIcon();
            tray.Icon = AppIconImage;
            tray.ContextMenuStrip = BuildMenu();
            // 숨겨진 아이콘(^)에서 왼쪽 클릭해도 메뉴가 열리게
            tray.MouseUp += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) ShowTrayMenu();
            };
            tray.BalloonTipClicked += delegate
            {
                MethodInvoker action = balloonAction;
                balloonAction = null;
                if (action != null) action();
            };
            UpdateTooltip();

            try
            {
                hook = new KeyboardHook();
                hook.Key = Config.Hotkey;
                hook.HighlightKey = Config.HighlightHotkey;
                hook.Swallow = Config.SwallowKey;
                hook.Pressed += delegate { invoker.BeginInvoke((MethodInvoker)CaptureNow); };
                hook.HighlightPressed += delegate
                {
                    long pressed = Clock.Now(); // UI가 잠깐 밀려도 누른 간격을 정확히 재도록 여기서 기록한다
                    invoker.BeginInvoke((MethodInvoker)delegate { HighlightKeyPressed(pressed); });
                };
            }
            catch (Exception ex)
            {
                MessageBox.Show("키보드 감지를 시작하지 못했습니다.\n" + ex.Message, "Insert 캡처",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                tray.Dispose();
                Failed = true;
                return;
            }

            tray.Visible = true;
            ListenForRequests(showSignal, shotSignal, highlightSignal);
            ApplyHighlightSettings();
            displayChanged = delegate { HighlightRecorder rec = recorder; if (rec != null) rec.DisplayChanged(); };
            SystemEvents.DisplaySettingsChanged += displayChanged;
            if (Elevation.IsSelf) Task.Factory.StartNew(delegate { Startup.Repair(); });

            if (!Elevation.IsSelf)
            {
                // 관리자 권한으로 실행된 게임이 앞에 오면 알려 준다
                elevationTimer = new System.Windows.Forms.Timer();
                elevationTimer.Interval = 1500;
                elevationTimer.Tick += delegate { CheckForegroundElevation(); };
                elevationTimer.Start();
            }

            if (!autostart)
            {
                ShowBalloon(4000, "Insert 캡처 실행 중" + (Elevation.IsSelf ? " (관리자)" : ""),
                    "스크린샷: " + Config.Hotkey + "\n" +
                    (Config.HighlightEnabled ? "하이라이트(직전 30초 + 이후 5초): " + Config.HighlightHotkey + "\n" : "") +
                    "숨겨진 아이콘(^)을 클릭하면 설정과 종료를 할 수 있습니다.",
                    ToolTipIcon.Info, null);
            }
        }

        private static SoundPlayer LoadSound(byte[] wav)
        {
            SoundPlayer p = new SoundPlayer(new MemoryStream(wav));
            try { p.Load(); } catch { }
            return p;
        }

        internal KeyboardHook Hook { get { return hook; } }

        internal void ApplyHotkey(Hotkey key)
        {
            Config.Hotkey = key;
            Config.Save();
            if (hook != null) hook.Key = key;
            UpdateTooltip();
        }

        // ── 하이라이트 ──────────────────────────────────────────

        internal string HighlightStatus
        {
            get
            {
                HighlightRecorder rec = recorder;
                if (rec == null) return "꺼짐";
                return rec.Status;
            }
        }

        internal void ApplyHighlightHotkey(Hotkey key)
        {
            Config.HighlightHotkey = key;
            Config.Save();
            if (hook != null) hook.HighlightKey = key;
        }

        internal void SetHighlight(bool enabled, int fps, bool fullRes, bool audio)
        {
            bool restart = enabled != Config.HighlightEnabled || fps != Config.HighlightFps || audio != Config.HighlightAudio
                || fullRes != Config.HighlightFullRes;
            Config.HighlightEnabled = enabled;
            Config.HighlightFps = fps;
            Config.HighlightAudio = audio;
            Config.HighlightFullRes = fullRes;
            Config.Save();
            if (restart) ApplyHighlightSettings();
        }

        // 설정 창을 열지 않고 녹화만 켜고 끈다(트레이 메뉴, 알림, 단축키 두 번)
        internal void TurnHighlight(bool on)
        {
            if (exiting) return;
            SetHighlight(on, Config.HighlightFps, Config.HighlightFullRes, Config.HighlightAudio);
            if (settingsForm != null && !settingsForm.IsDisposed) settingsForm.SyncHighlight();
            if (Config.Sound) Play(on ? recordOnSound : recordOffSound); // 게임 중에는 알림이 안 보일 수 있다
            if (!on) ShowBalloon(2500, "하이라이트 녹화를 껐습니다", Config.HighlightDoublePress
                ? "다시 켜려면 " + Config.HighlightHotkey + " 키를 빠르게 두 번 누르세요." : "다시 켜려면 트레이 메뉴에서 하이라이트 녹화 켜기를 누르세요.", ToolTipIcon.Info, null);
            else
                ShowBalloon(4000, "하이라이트 녹화를 켰습니다",
                    (Config.HighlightOnlyGames ? "게임을 하는 동안 " : "지금부터 ") + Config.HighlightHotkey + " 키를 누르면 직전 30초와 이후 5초를 저장합니다.",
                    ToolTipIcon.Info, null);
        }

        // 녹화할 때와 게임 목록은 녹화를 멈추지 않고 바꾼다
        internal void SetHighlightTargets(bool onlyGames, string[] games)
        {
            Config.HighlightOnlyGames = onlyGames;
            Config.HighlightGames = games;
            Config.Save();
            if (recorder != null) recorder.SetTargets(onlyGames, games);
        }

        private void RegisterGame(string name)
        {
            if (GameWindow.IsRegistered(name, Config.HighlightGames)) return;
            List<string> names = new List<string>(Config.HighlightGames);
            names.Add(name);
            SetHighlightTargets(Config.HighlightOnlyGames, names.ToArray());
            ShowBalloon(4000, "게임으로 등록했습니다", name + " 창이 앞에 있으면 이제 녹화합니다.", ToolTipIcon.Info, null);
        }

        // 설정에 맞게 백그라운드 녹화를 시작하거나 멈춘다
        private void ApplyHighlightSettings()
        {
            if (recorder != null)
            {
                recorder.Dispose();
                recorder = null;
            }
            if (Config.HighlightEnabled && !exiting)
            {
                recorder = new HighlightRecorder(Config.HighlightFps, Config.HighlightAudio, Config.HighlightFullRes);
                recorder.SetTargets(Config.HighlightOnlyGames, Config.HighlightGames);
                recorder.Start();
            }
        }

        // 한 번: 하이라이트 저장, 빠르게 두 번: 녹화 켜기/끄기(설정에서 끄면 기다리지 않고 바로 저장).
        // 두 번째 누름을 기다리느라 늦게 저장을 시작해도, 처음 누른 시각을 기준으로 저장하므로 영상 구간은 같다.
        private void HighlightKeyPressed(long time)
        {
            if (exiting) return;
            if (highlightPresses.Expired(time) || !Config.HighlightDoublePress) FinishSinglePress();
            if (!Config.HighlightDoublePress)
            {
                SaveHighlight(time);
                return;
            }
            switch (highlightPresses.Press(time))
            {
                case PressKind.First:
                    highlightPressTimer.Stop();
                    highlightPressTimer.Start();
                    break;
                case PressKind.Double:
                    highlightPressTimer.Stop();
                    TurnHighlight(!Config.HighlightEnabled);
                    break;
            }
        }

        private void FinishSinglePress()
        {
            highlightPressTimer.Stop();
            long time = highlightPresses.TakeSingle();
            if (time != 0) SaveHighlight(time);
        }

        private void SaveHighlight(long trigger)
        {
            if (exiting) return;
            HighlightRecorder rec = recorder;
            if (rec == null)
            {
                ShowBalloon(5000, "하이라이트 녹화가 꺼져 있습니다",
                    (Config.HighlightDoublePress ? Config.HighlightHotkey + " 키를 빠르게 두 번 누르거나 " : "") + "이 알림을 클릭하면 켭니다.",
                    ToolTipIcon.Info, delegate { TurnHighlight(true); });
                return;
            }

            if (lastHighlightPress != 0 && trigger - lastHighlightPress < Clock.Second) return; // 실수로 두 번 누름
            string source = ScreenGrabber.CurrentSourceName();
            if (rec.NothingToSave)
            {
                bool desktop = source == "Desktop";
                ShowBalloon(8000, "지금은 녹화하지 않고 있습니다",
                    desktop ? "게임을 전체 화면으로 하면 녹화를 시작합니다."
                        : "전체 화면이 아닌 창이라 녹화하지 않았습니다.\n" + source + "을(를) 게임으로 등록하려면 이 알림을 클릭하세요.",
                    ToolTipIcon.Info, desktop ? (MethodInvoker)ShowSettings : delegate { RegisterGame(source); });
                return;
            }
            lastHighlightPress = trigger;

            string name = string.Format("{0}_{1:yyyy-MM-dd_HH-mm-ss}_하이라이트.mp4", source, DateTime.Now);
            if (Config.Sound) Play(highlightStartSound);
            highlightsSaving++;
            UpdateTooltip();

            // 단축키를 누른 뒤 5초를 더 녹화하고 저장한다
            double seconds = 0;
            SaveInBackground(source, name,
                delegate
                {
                    HighlightClip clip = rec.Collect(trigger, 30 * Clock.Second, 5 * Clock.Second);
                    seconds = clip.Seconds;
                    return clip.Write;
                },
                delegate(string file, Exception error)
                {
                    highlightsSaving--;
                    if (exiting) return;
                    UpdateTooltip();
                    if (error != null)
                    {
                        ShowError("하이라이트 저장 실패: " + error.Message);
                        return;
                    }
                    if (Config.Sound) Play(highlightDoneSound);
                    if (Config.Notify)
                        ShowBalloon(2500, "하이라이트 저장됨 (" + seconds.ToString("0") + "초)", Path.GetFileName(file),
                            ToolTipIcon.None, delegate { RevealFile(file); });
                });
        }

        // 게임이 끊기지 않도록 백그라운드에서 저장하고, 끝나면 UI 스레드에서 done을 부른다.
        // prepare는 저장할 내용을 준비해서 "주어진 경로에 쓰는 함수"를 돌려준다.
        private void SaveInBackground(string source, string name, Func<Action<string>> prepare, Action<string, Exception> done)
        {
            string root = Config.Folder;
            string sub = Config.PerGameFolder ? source : "";
            Task task = new Task(delegate
            {
                Exception error = null;
                string file = null;
                bool usedFallback = false;
                try { file = FileSaver.Save(root, Settings.DefaultFolder, sub, name, prepare(), out usedFallback); }
                catch (Exception ex) { error = ex; }

                try
                {
                    invoker.BeginInvoke((MethodInvoker)delegate
                    {
                        if (error == null)
                        {
                            lastFile = file;
                            sessionCount++;
                        }
                        done(file, error);
                        if (usedFallback && !exiting)
                            ShowBalloon(8000, "저장 폴더를 쓸 수 없습니다",
                                root + "에 저장하지 못해 " + Settings.DefaultFolder + "에 저장했습니다.",
                                ToolTipIcon.Warning, delegate { RevealFile(file); });
                    });
                }
                catch (InvalidOperationException) { } // 종료 중
            }, TaskCreationOptions.LongRunning);
            saving.RemoveAll(delegate(Task t) { return t.IsCompleted; });
            saving.Add(task);
            task.Start(TaskScheduler.Default);
        }

        private static void Play(SoundPlayer player)
        {
            try { player.Play(); } catch { }
        }

        internal void SetSwallowKey(bool swallow)
        {
            Config.SwallowKey = swallow;
            Config.Save();
            if (hook != null) hook.Swallow = swallow;
        }

        private void ShowBalloon(int ms, string title, string text, ToolTipIcon icon, MethodInvoker onClick)
        {
            balloonAction = onClick;
            tray.ShowBalloonTip(ms, title, text, icon);
        }

        private void CheckForegroundElevation()
        {
            if (exiting) return;
            uint pid;
            Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out pid);
            if (pid == 0 || pid == lastForegroundPid) return;
            lastForegroundPid = pid;
            if (warnedPids.Contains(pid) || pid == (uint)Process.GetCurrentProcess().Id) return;
            if (!Elevation.IsProcessElevated(pid)) return;

            warnedPids.Add(pid);
            string name = Elevation.ProcessName(pid);
            ShowBalloon(10000, "이 게임에서는 단축키가 안 먹힙니다",
                name + " 이(가) 관리자 권한으로 실행 중이라 키 입력을 받을 수 없습니다.\n이 알림을 클릭하면 Insert 캡처를 관리자 권한으로 다시 실행합니다.",
                ToolTipIcon.Warning, RestartAsAdmin);
        }

        internal void RestartAsAdmin()
        {
            if (Elevation.IsSelf || exiting) return;
            ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath, "--restart");
            psi.Verb = "runas";
            psi.UseShellExecute = true;
            try { Process.Start(psi); }
            catch (Win32Exception) { return; } // 사용자가 UAC 창에서 '아니요'
            ExitApp();
        }

        private ContextMenuStrip BuildMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip();

            ToolStripMenuItem title = new ToolStripMenuItem("Insert 캡처");
            title.Enabled = false;
            menu.Opening += delegate
            {
                title.Text = "Insert 캡처  ·  " + Config.Hotkey + " 키로 캡처" + (Elevation.IsSelf ? "  (관리자)" : "");
            };
            menu.Items.Add(title);
            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem highlightItem = new ToolStripMenuItem("하이라이트 녹화");
            highlightItem.Click += delegate { TurnHighlight(!Config.HighlightEnabled); };
            menu.Opening += delegate
            {
                highlightItem.Checked = Config.HighlightEnabled;
                highlightItem.Text = Config.HighlightEnabled ? "하이라이트 녹화 켜짐  ·  " + Config.HighlightHotkey + " 키로 저장" : "하이라이트 녹화 켜기";
            };
            menu.Items.Add(highlightItem);
            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem settingsItem = new ToolStripMenuItem("설정...");
            settingsItem.Font = new Font(settingsItem.Font, FontStyle.Bold);
            settingsItem.Click += delegate { ShowSettings(); };
            menu.Items.Add(settingsItem);

            ToolStripMenuItem openFolder = new ToolStripMenuItem("캡처 폴더 열기");
            openFolder.Click += delegate { OpenCaptureFolder(); };
            menu.Items.Add(openFolder);

            openLastItem = new ToolStripMenuItem("마지막 캡처 보기");
            openLastItem.Click += delegate { if (lastFile != null && File.Exists(lastFile)) Shell(lastFile, null); };
            menu.Items.Add(openLastItem);
            menu.Items.Add(new ToolStripSeparator());

            if (!Elevation.IsSelf)
            {
                ToolStripMenuItem adminItem = new ToolStripMenuItem("관리자 권한으로 다시 실행");
                adminItem.Image = SystemIcons.Shield.ToBitmap();
                adminItem.Click += delegate { RestartAsAdmin(); };
                menu.Items.Add(adminItem);
                menu.Items.Add(new ToolStripSeparator());
            }

            ToolStripMenuItem exitItem = new ToolStripMenuItem("종료");
            exitItem.Click += delegate { ExitApp(); };
            menu.Items.Add(exitItem);

            menu.Opening += delegate { openLastItem.Enabled = lastFile != null && File.Exists(lastFile); };
            openLastItem.Enabled = false;
            return menu;
        }

        private void ShowTrayMenu()
        {
            try
            {
                if (ShowContextMenuMethod != null) ShowContextMenuMethod.Invoke(tray, null);
                else tray.ContextMenuStrip.Show(Cursor.Position);
            }
            catch { tray.ContextMenuStrip.Show(Cursor.Position); }
        }

        // 다른 인스턴스(exe를 한 번 더 실행, --screenshot, --highlight)가 보낸 요청
        private void ListenForRequests(EventWaitHandle show, EventWaitHandle shot, EventWaitHandle highlight)
        {
            System.Collections.Generic.List<WaitHandle> handles = new System.Collections.Generic.List<WaitHandle>();
            System.Collections.Generic.List<MethodInvoker> actions = new System.Collections.Generic.List<MethodInvoker>();
            if (show != null) { handles.Add(show); actions.Add(ShowSettings); }
            if (shot != null) { handles.Add(shot); actions.Add(CaptureNow); }
            if (highlight != null) { handles.Add(highlight); actions.Add(delegate { SaveHighlight(Clock.Now()); }); }
            if (handles.Count == 0) return;

            WaitHandle[] waitOn = handles.ToArray();
            Thread t = new Thread(delegate()
            {
                try
                {
                    while (true)
                    {
                        int i = WaitHandle.WaitAny(waitOn);
                        invoker.BeginInvoke(actions[i]);
                    }
                }
                catch { }
            });
            t.IsBackground = true;
            t.Start();
        }

        internal void ShowSettings()
        {
            if (exiting) return;
            if (settingsForm == null || settingsForm.IsDisposed)
            {
                settingsForm = new SettingsForm(this);
                settingsForm.Show();
            }
            else if (settingsForm.WindowState == FormWindowState.Minimized)
            {
                settingsForm.WindowState = FormWindowState.Normal;
            }
            settingsForm.Activate();
        }

        internal void SaveConfig()
        {
            Config.Save();
        }

        private void CaptureNow()
        {
            if (exiting) return;
            Settings settings = Config;
            string source;
            Bitmap shot;
            try
            {
                shot = ScreenGrabber.Capture(settings.Mode, out source);
            }
            catch (Exception ex)
            {
                ShowError("화면을 캡처하지 못했습니다: " + ex.Message);
                return;
            }

            if (settings.Sound) PlayShutter();

            bool jpeg = settings.Jpeg;
            string name = string.Format("{0}_{1:yyyy-MM-dd_HH-mm-ss-fff}.{2}", source, DateTime.Now, jpeg ? "jpg" : "png");
            SaveInBackground(source, name,
                delegate { return delegate(string path) { ImageSaver.Save(shot, path, jpeg); }; },
                delegate(string file, Exception error)
                {
                    shot.Dispose();
                    if (exiting) return;
                    if (error != null) { ShowError("저장 실패: " + error.Message); return; }
                    UpdateTooltip();
                    if (Config.Notify)
                        ShowBalloon(1500, "캡처 저장됨", Path.GetFileName(file), ToolTipIcon.None,
                            delegate { RevealFile(file); });
                });
        }

        internal void PlayShutter()
        {
            try { shutter.Play(); } catch { }
        }

        private void UpdateTooltip()
        {
            string text = (Elevation.IsSelf ? "Insert 캡처(관리자)" : "Insert 캡처") + (highlightsSaving > 0
                ? " - 하이라이트 저장 중…"
                : sessionCount == 0
                ? " - " + Config.Hotkey + " 키로 캡처"
                : " - 이번에 " + sessionCount + "개 저장함");
            tray.Text = text.Length > 63 ? text.Substring(0, 63) : text;
        }

        internal bool ChooseFolder(IWin32Window owner)
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "캡처를 저장할 폴더를 고르세요";
                dlg.SelectedPath = Config.Folder;
                dlg.ShowNewFolderButton = true;
                DialogResult r = owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog();
                if (r == DialogResult.OK && !string.IsNullOrEmpty(dlg.SelectedPath))
                {
                    Config.Folder = dlg.SelectedPath;
                    Config.Save();
                    return true;
                }
            }
            return false;
        }

        internal void OpenCaptureFolder()
        {
            try
            {
                Directory.CreateDirectory(Config.Folder);
                Shell(ExplorerPath, "\"" + Config.Folder + "\"");
            }
            catch (Exception ex) { ShowError(ex.Message); }
        }

        private void RevealFile(string file)
        {
            if (File.Exists(file)) Shell(ExplorerPath, "/select,\"" + file + "\"");
            else OpenCaptureFolder();
        }

        private static string ExplorerPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"); }
        }

        private static void Shell(string target, string args)
        {
            ProcessStartInfo psi = new ProcessStartInfo(target);
            if (args != null) psi.Arguments = args;
            psi.UseShellExecute = true;
            try { Process.Start(psi); }
            catch (Win32Exception) { } // 열 프로그램이 없음
        }

        private void ShowError(string message)
        {
            ShowBalloon(4000, "Insert 캡처", message, ToolTipIcon.Warning, null);
        }

        internal void ExitApp()
        {
            if (exiting) return;
            exiting = true;
            if (elevationTimer != null) elevationTimer.Stop();
            highlightPressTimer.Dispose();
            if (settingsForm != null && !settingsForm.IsDisposed) settingsForm.Close();
            if (hook != null) hook.Dispose();
            tray.Visible = false;
            SystemEvents.DisplaySettingsChanged -= displayChanged;
            if (recorder != null) { recorder.Dispose(); recorder = null; }
            try { Task.WaitAll(saving.ToArray(), 15000); } catch { } // 저장하던 것은 마치고 끝낸다
            tray.Dispose();
            ExitThread();
        }
    }

    // ───────────────────────────── 설정 창 ─────────────────────────────
    // 바꾸는 즉시 저장된다. 창을 닫아도 프로그램은 트레이에서 계속 실행된다.
    // 왼쪽: 단축키, 스크린샷, 저장 / 오른쪽: 하이라이트, 실행 권한, 기타
    internal sealed class SettingsForm : Form
    {
        private static readonly Color Accent = Color.FromArgb(38, 132, 255);
        private static readonly Color Muted = Color.FromArgb(110, 110, 110);

        private sealed class HotkeyRow
        {
            public string Name;
            public TextBox Box;
            public Button Change;
            public Func<Hotkey> Get;
            public Action<Hotkey> Apply;
            public Hotkey Default;
        }

        private readonly TrayApp app;
        private readonly TableLayoutPanel root;
        private TableLayoutPanel column;
        private readonly CheckBox startupBox;
        private readonly List<HotkeyRow> hotkeyRows = new List<HotkeyRow>();
        private HotkeyRow recordingRow;
        private readonly CheckBox highlightOn;
        private readonly Label highlightStatus;
        private readonly System.Windows.Forms.Timer statusTimer;
        private bool loading = true;

        public SettingsForm(TrayApp app)
        {
            this.app = app;
            Settings s = app.Config;

            SuspendLayout();
            Text = "Insert 캡처 설정";
            Icon = app.AppIconImage;
            Font = new Font("맑은 고딕", 9F);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = SystemColors.Window;
            Padding = new Padding(22, 16, 22, 16);

            root = new TableLayoutPanel();
            root.ColumnCount = 2;
            root.Dock = DockStyle.Fill;
            root.AutoSize = true;
            root.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Controls.Add(root);

            Label title = new Label();
            title.Text = "Insert 캡처";
            title.Font = new Font(Font.FontFamily, 14F, FontStyle.Bold);
            title.AutoSize = true;
            title.Margin = new Padding(0, 0, 0, 2);
            AddWide(title);
            Label subtitle = Note("게임 중에 단축키 하나로 스크린샷을 찍고, 방금 있었던 장면을 영상(하이라이트)으로 저장합니다.");
            subtitle.MaximumSize = Size.Empty;
            AddWide(subtitle);

            TableLayoutPanel left = NewColumn(new Padding(0, 0, 28, 0));
            TableLayoutPanel right = NewColumn(new Padding(0));
            root.Controls.Add(left, 0, root.RowCount++);
            root.Controls.Add(right, 1, root.RowCount - 1);

            // ── 왼쪽 ──
            column = left;
            Add(Section("단축키"));
            TableLayoutPanel keys = new TableLayoutPanel();
            keys.ColumnCount = 4;
            keys.AutoSize = true;
            keys.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            keys.Margin = new Padding(0);
            AddHotkeyRow(keys, "스크린샷", delegate { return app.Config.Hotkey; }, app.ApplyHotkey, Hotkey.Default);
            AddHotkeyRow(keys, "하이라이트", delegate { return app.Config.HighlightHotkey; }, app.ApplyHighlightHotkey, Hotkey.DefaultHighlight);
            Add(keys);

            CheckBox swallow = Check("단축키를 다른 프로그램에 전달하지 않기", s.SwallowKey);
            swallow.Margin = new Padding(0, 6, 0, 0);
            swallow.CheckedChanged += delegate { if (!loading) app.SetSwallowKey(swallow.Checked); };
            Add(swallow);
            Label swallowNote = Note("PrintScreen·F12처럼 다른 프로그램도 쓰는 키를 고를 때 켜세요.");
            swallowNote.Margin = new Padding(18, 0, 0, 0);
            Add(swallowNote);
            CheckBox doublePress = Check("하이라이트 키를 두 번 눌러 녹화 켜기/끄기", s.HighlightDoublePress);
            doublePress.CheckedChanged += delegate { s.HighlightDoublePress = doublePress.Checked; Changed(); };
            Add(doublePress);
            Label doubleNote = Note("한 번 누르면 저장, 빠르게 두 번 누르면 녹화를 켜고 끕니다.");
            doubleNote.Margin = new Padding(18, 0, 0, 0);
            Add(doubleNote);

            Add(Section("스크린샷 범위"));
            RadioButton rbWindow = Radio("게임 창만 (제목 표시줄·테두리 제외)", s.Mode == CaptureMode.ActiveWindow);
            RadioButton rbMonitor = Radio("게임이 떠 있는 모니터 전체", s.Mode == CaptureMode.Monitor);
            rbWindow.CheckedChanged += delegate { if (rbWindow.Checked) { s.Mode = CaptureMode.ActiveWindow; Changed(); } };
            rbMonitor.CheckedChanged += delegate { if (rbMonitor.Checked) { s.Mode = CaptureMode.Monitor; Changed(); } };
            Add(Group(FlowDirection.TopDown, rbWindow, rbMonitor));

            Add(Section("저장"));
            RadioButton rbPng = Radio("PNG (원본 화질)", !s.Jpeg);
            RadioButton rbJpg = Radio("JPG (용량 작게)", s.Jpeg);
            rbPng.CheckedChanged += delegate { if (rbPng.Checked) { s.Jpeg = false; Changed(); } };
            rbJpg.CheckedChanged += delegate { if (rbJpg.Checked) { s.Jpeg = true; Changed(); } };
            Add(Group(FlowDirection.LeftToRight, rbPng, rbJpg));

            CheckBox perGame = Check("게임별 폴더로 나누기", s.PerGameFolder);
            perGame.CheckedChanged += delegate { s.PerGameFolder = perGame.Checked; Changed(); };
            Add(perGame);

            Label folderLabel = Note("저장 폴더 (스크린샷·하이라이트)");
            folderLabel.Margin = new Padding(0, 8, 0, 3);
            Add(folderLabel);

            TableLayoutPanel folderRow = new TableLayoutPanel();
            folderRow.ColumnCount = 3;
            folderRow.AutoSize = true;
            folderRow.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            folderRow.Margin = new Padding(0);
            TextBox folderBox = new TextBox();
            folderBox.ReadOnly = true;
            folderBox.BackColor = SystemColors.Window;
            folderBox.Width = 290;
            folderBox.Text = s.Folder;
            folderBox.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            folderBox.Margin = new Padding(0, 2, 6, 0);
            Button change = Btn("변경...");
            change.Click += delegate { if (app.ChooseFolder(this)) folderBox.Text = s.Folder; };
            Button open = Btn("열기");
            open.Click += delegate { app.OpenCaptureFolder(); };
            folderRow.Controls.Add(folderBox, 0, 0);
            folderRow.Controls.Add(change, 1, 0);
            folderRow.Controls.Add(open, 2, 0);
            Add(folderRow);

            // ── 오른쪽 ──
            column = right;
            Add(Section("하이라이트"));
            highlightOn = Check("하이라이트 녹화 켜기", s.HighlightEnabled);
            Add(highlightOn);
            Label highlightNote = Note("백그라운드에서 계속 녹화하다가 단축키를 누르면 직전 30초와 이후 5초를 MP4로 저장합니다. 녹화하는 동안 CPU·GPU를 조금 더 씁니다.");
            highlightNote.Margin = new Padding(18, 0, 0, 4);
            Add(highlightNote);

            RadioButton whenGaming = Radio("게임할 때만 (권장)", s.HighlightOnlyGames);
            RadioButton whenAlways = Radio("항상", !s.HighlightOnlyGames);
            Button gameList = Btn("창 모드 게임 등록...");
            gameList.Margin = new Padding(0);
            FlowLayoutPanel whenGroup = Group(FlowDirection.LeftToRight, whenGaming, whenAlways, gameList);
            whenGroup.Margin = new Padding(15, 0, 0, 0);
            Add(whenGroup);
            Label whenNote = Note("전체 화면이나 테두리 없는 창은 자동으로 알아봅니다. 창 모드로 하는 게임만 등록하면 됩니다.");
            whenNote.MaximumSize = new Size(385, 0);
            whenNote.Margin = new Padding(18, 0, 0, 4);
            Add(whenNote);
            whenGaming.CheckedChanged += delegate
            {
                if (loading) return;
                app.SetHighlightTargets(whenGaming.Checked, s.HighlightGames);
                RefreshHighlightStatus();
            };
            gameList.Click += delegate
            {
                using (GameListForm f = new GameListForm(s.HighlightGames))
                    if (f.ShowDialog(this) == DialogResult.OK) app.SetHighlightTargets(whenGaming.Checked, f.Names);
            };

            RadioButton fps30 = Radio("30fps", s.HighlightFps != 60);
            RadioButton fps60 = Radio("60fps (용량 2배)", s.HighlightFps == 60);
            FlowLayoutPanel fpsGroup = Group(FlowDirection.LeftToRight, fps30, fps60);
            fpsGroup.Margin = new Padding(15, 0, 0, 0);
            Add(fpsGroup);

            RadioButton res1080 = Radio("1080p (권장)", !s.HighlightFullRes);
            RadioButton resFull = Radio("원본 해상도 (GPU 더 사용)", s.HighlightFullRes);
            FlowLayoutPanel resGroup = Group(FlowDirection.LeftToRight, res1080, resFull);
            resGroup.Margin = new Padding(15, 0, 0, 0);
            Add(resGroup);

            CheckBox audioBox = Check("소리도 녹음 (컴퓨터에서 나는 모든 소리, 음성 채팅 포함)", s.HighlightAudio);
            audioBox.Margin = new Padding(18, 2, 0, 2);
            Add(audioBox);

            highlightStatus = Note("");
            highlightStatus.Margin = new Padding(18, 4, 0, 0);
            Add(highlightStatus);

            EventHandler highlightChanged = delegate
            {
                if (loading) return;
                app.SetHighlight(highlightOn.Checked, fps60.Checked ? 60 : 30, resFull.Checked, audioBox.Checked);
                whenGaming.Enabled = whenAlways.Enabled = gameList.Enabled = fps30.Enabled = fps60.Enabled = res1080.Enabled = resFull.Enabled = audioBox.Enabled = highlightOn.Checked;
                RefreshHighlightStatus();
            };
            highlightOn.CheckedChanged += highlightChanged;
            fps60.CheckedChanged += highlightChanged;
            resFull.CheckedChanged += highlightChanged;
            audioBox.CheckedChanged += highlightChanged;
            whenGaming.Enabled = whenAlways.Enabled = gameList.Enabled = fps30.Enabled = fps60.Enabled = res1080.Enabled = resFull.Enabled = audioBox.Enabled = s.HighlightEnabled;

            Add(Section("실행 권한"));
            if (Elevation.IsSelf)
            {
                Add(Note("관리자 권한으로 실행 중입니다. 관리자 권한 게임에서도 단축키가 동작합니다."));
            }
            else
            {
                Label warn = Note("일반 권한으로 실행 중입니다. 관리자 권한으로 실행된 게임(온라인 게임 런처로 켠 게임 등)에서는 단축키를 받을 수 없습니다.");
                warn.ForeColor = Color.FromArgb(190, 90, 0);
                Add(warn);
                Button admin = Btn("관리자 권한으로 다시 실행");
                admin.Image = SystemIcons.Shield.ToBitmap().GetThumbnailImage(16, 16, null, IntPtr.Zero);
                admin.ImageAlign = ContentAlignment.MiddleLeft;
                admin.TextImageRelation = TextImageRelation.ImageBeforeText;
                admin.Margin = new Padding(0, 6, 0, 0);
                admin.Click += delegate { app.RestartAsAdmin(); };
                Add(admin);
            }

            Add(Section("기타"));
            CheckBox sound = Check("셔터 소리 (하이라이트는 '삑' 소리)", s.Sound);
            sound.CheckedChanged += delegate { s.Sound = sound.Checked; Changed(); if (sound.Checked) app.PlayShutter(); };
            Add(sound);

            CheckBox notify = Check("저장할 때마다 알림 표시", s.Notify);
            notify.CheckedChanged += delegate { s.Notify = notify.Checked; Changed(); };
            Add(notify);

            bool startupOn = false;
            try { startupOn = Startup.IsEnabled; } catch { }
            startupBox = Check("Windows 시작 시 관리자 권한으로 자동 실행", startupOn);
            startupBox.CheckedChanged += delegate { ToggleStartup(); };
            Add(startupBox);

            // ── 아래 ──
            Label hint = Note("이 창을 닫아도 작업 표시줄의 숨겨진 아이콘(^)에서 계속 실행됩니다.");
            hint.Margin = new Padding(0, 18, 0, 10);
            AddWide(hint);

            TableLayoutPanel bottom = new TableLayoutPanel();
            bottom.ColumnCount = 2;
            bottom.Dock = DockStyle.Fill;
            bottom.AutoSize = true;
            bottom.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            bottom.Margin = new Padding(0);
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Button exit = Btn("프로그램 종료");
            exit.ForeColor = Color.FromArgb(200, 40, 40);
            exit.Anchor = AnchorStyles.Left;
            exit.Margin = new Padding(0);
            exit.Click += delegate { app.ExitApp(); };
            Button close = Btn("닫기");
            close.Anchor = AnchorStyles.Right;
            close.Margin = new Padding(0);
            close.Click += delegate { Close(); };
            bottom.Controls.Add(exit, 0, 0);
            bottom.Controls.Add(close, 1, 0);
            AddWide(bottom);

            AcceptButton = close;
            CancelButton = close;
            ResumeLayout(true);
            loading = false;

            RefreshHighlightStatus();
            statusTimer = new System.Windows.Forms.Timer();
            statusTimer.Interval = 1000;
            statusTimer.Tick += delegate { RefreshHighlightStatus(); };
            statusTimer.Start();
        }

        // 트레이 메뉴에서 녹화를 켜고 껐을 때 창에도 반영한다
        internal void SyncHighlight()
        {
            highlightOn.Checked = app.Config.HighlightEnabled;
            RefreshHighlightStatus();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Size pref = root.GetPreferredSize(Size.Empty);
            ClientSize = new Size(pref.Width + Padding.Horizontal, pref.Height + Padding.Vertical);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            statusTimer.Stop();
            statusTimer.Dispose();
            if (recordingRow != null && app.Hook != null) app.Hook.CancelRecord();
            base.OnFormClosed(e);
        }

        // 새 단축키를 기다리다가 다른 창으로 가면 취소한다. 안 그러면 거기서 누른 키가 단축키가 된다
        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            StopRecording();
        }

        private void RefreshHighlightStatus()
        {
            highlightStatus.Text = "상태: " + app.HighlightStatus;
        }

        // ── 단축키 입력 받기: 다음에 누르는 키(조합 포함)를 전역 훅으로 가로채 새 단축키로 쓴다

        private void AddHotkeyRow(TableLayoutPanel table, string name, Func<Hotkey> get, Action<Hotkey> apply, Hotkey def)
        {
            HotkeyRow row = new HotkeyRow();
            row.Name = name;
            row.Get = get;
            row.Apply = apply;
            row.Default = def;

            Label label = new Label();
            label.Text = name;
            label.AutoSize = true;
            label.Anchor = AnchorStyles.Left;
            label.Margin = new Padding(0, 0, 8, 0);

            row.Box = new TextBox();
            row.Box.ReadOnly = true;
            row.Box.TabStop = false;
            row.Box.BackColor = SystemColors.Window;
            row.Box.Font = new Font(Font.FontFamily, 10F, FontStyle.Bold);
            row.Box.TextAlign = HorizontalAlignment.Center;
            row.Box.Width = 190;
            row.Box.Text = get().ToString();
            row.Box.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            row.Box.Margin = new Padding(0, 3, 6, 3);

            row.Change = Btn("변경");
            row.Change.Margin = new Padding(0, 2, 4, 2);
            row.Change.Click += delegate { ToggleRecording(row); };

            Button reset = Btn("기본값");
            reset.Margin = new Padding(0, 2, 0, 2);
            reset.Click += delegate
            {
                StopRecording();
                if (Conflicts(row, row.Default)) return;
                row.Apply(row.Default);
                row.Box.Text = row.Default.ToString();
            };

            int r = table.RowCount++;
            table.Controls.Add(label, 0, r);
            table.Controls.Add(row.Box, 1, r);
            table.Controls.Add(row.Change, 2, r);
            table.Controls.Add(reset, 3, r);
            hotkeyRows.Add(row);
        }

        private void ToggleRecording(HotkeyRow row)
        {
            bool sameRow = recordingRow == row;
            StopRecording();
            if (sameRow) return;
            KeyboardHook hook = app.Hook;
            if (hook == null) return;

            recordingRow = row;
            row.Box.Text = "새 키를 누르세요… (Esc: 취소)";
            row.Box.ForeColor = Accent;
            row.Change.Text = "취소";
            hook.RecordNext(delegate(Hotkey key)
            {
                try { BeginInvoke((MethodInvoker)delegate { OnKeyRecorded(row, key); }); }
                catch (InvalidOperationException) { } // 창이 이미 닫힘
            });
        }

        private void StopRecording()
        {
            if (recordingRow == null) return;
            if (app.Hook != null) app.Hook.CancelRecord();
            HotkeyRow row = recordingRow;
            recordingRow = null;
            row.Change.Text = "변경";
            row.Box.ForeColor = SystemColors.WindowText;
            row.Box.Text = row.Get().ToString();
        }

        private void OnKeyRecorded(HotkeyRow row, Hotkey key)
        {
            if (recordingRow != row || IsDisposed) return;
            StopRecording();

            if (key.Vk == Native.VK_ESCAPE || !key.IsValid) return; // 취소
            if (Conflicts(row, key)) return;

            if (KeyNames.IsRisky(key))
            {
                DialogResult answer = MessageBox.Show(this,
                    "'" + key + "' 키는 게임 중에 자주 누르는 키라 원하지 않을 때 저장될 수 있습니다.\n" +
                    "Ctrl, Shift, Alt와 함께 누르는 조합을 추천합니다.\n\n그래도 이 키로 바꿀까요?",
                    "Insert 캡처", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (answer != DialogResult.Yes) return;
            }

            row.Apply(key);
            row.Box.Text = key.ToString();
        }

        private bool Conflicts(HotkeyRow row, Hotkey key)
        {
            foreach (HotkeyRow other in hotkeyRows)
            {
                if (other == row || !other.Get().Equals(key)) continue;
                MessageBox.Show(this, "'" + key + "' 키는 이미 " + other.Name + " 단축키로 쓰고 있습니다.", "Insert 캡처",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return true;
            }
            return false;
        }

        private void ToggleStartup()
        {
            if (loading) return;
            try
            {
                Startup.Set(startupBox.Checked);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "자동 실행 설정을 바꾸지 못했습니다.\n" + ex.Message, "Insert 캡처",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                loading = true;
                startupBox.Checked = !startupBox.Checked;
                loading = false;
            }
        }

        private void Changed()
        {
            if (!loading) app.SaveConfig();
        }

        // ── 배치 도우미

        private static TableLayoutPanel NewColumn(Padding margin)
        {
            TableLayoutPanel p = new TableLayoutPanel();
            p.ColumnCount = 1;
            p.AutoSize = true;
            p.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            p.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            p.Margin = margin;
            return p;
        }

        private void Add(Control c)
        {
            column.Controls.Add(c);
        }

        private void AddWide(Control c)
        {
            root.Controls.Add(c, 0, root.RowCount++);
            root.SetColumnSpan(c, 2);
        }

        private Label Section(string text)
        {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.Font = new Font(Font.FontFamily, 9.5F, FontStyle.Bold);
            l.ForeColor = Accent;
            l.Margin = new Padding(0, 16, 0, 4);
            return l;
        }

        private static Label Note(string text)
        {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.MaximumSize = new Size(400, 0); // 길면 줄바꿈
            l.ForeColor = Muted;
            l.Margin = new Padding(0, 0, 0, 0);
            return l;
        }

        private static RadioButton Radio(string text, bool isChecked)
        {
            RadioButton r = new RadioButton();
            r.Text = text;
            r.AutoSize = true;
            r.Checked = isChecked;
            r.Margin = new Padding(0, 2, 18, 2);
            return r;
        }

        private static CheckBox Check(string text, bool isChecked)
        {
            CheckBox c = new CheckBox();
            c.Text = text;
            c.AutoSize = true;
            c.Checked = isChecked;
            c.Margin = new Padding(0, 2, 0, 2);
            return c;
        }

        private static Button Btn(string text)
        {
            Button b = new Button();
            b.Text = text;
            b.AutoSize = true;
            b.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            b.Padding = new Padding(10, 2, 10, 2);
            b.Margin = new Padding(0, 0, 4, 0);
            b.UseVisualStyleBackColor = true;
            return b;
        }

        private static FlowLayoutPanel Group(FlowDirection direction, params Control[] items)
        {
            FlowLayoutPanel p = new FlowLayoutPanel();
            p.FlowDirection = direction;
            p.WrapContents = false;
            p.AutoSize = true;
            p.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            p.Margin = new Padding(0);
            p.Controls.AddRange(items);
            return p;
        }
    }

    // 창 모드로 하는 게임 목록. 지금 실행 중인 프로그램에서 고른다.
    internal sealed class GameListForm : Form
    {
        private readonly ListBox list = new ListBox();

        public string[] Names
        {
            get
            {
                List<string> names = new List<string>();
                foreach (object o in list.Items) names.Add((string)o);
                return names.ToArray();
            }
        }

        public GameListForm(string[] names)
        {
            SuspendLayout();
            Text = "창 모드 게임 등록";
            Font = new Font("맑은 고딕", 9F);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = SystemColors.Window;
            ClientSize = new Size(380, 262);

            Label note = new Label();
            note.Text = "여기 있는 프로그램은 창 모드여도 앞에 있으면 녹화합니다.";
            note.SetBounds(16, 14, 348, 20);
            list.SetBounds(16, 40, 348, 160);
            list.IntegralHeight = false;
            list.Items.AddRange(names);

            Button add = Make("추가...", 16, 110);
            Button remove = Make("삭제", 132, 70);
            Button ok = Make("확인", 218, 70);
            Button cancel = Make("취소", 294, 70);
            ok.DialogResult = DialogResult.OK;
            cancel.DialogResult = DialogResult.Cancel;
            AcceptButton = ok;
            CancelButton = cancel;
            remove.Enabled = false;
            list.SelectedIndexChanged += delegate { remove.Enabled = list.SelectedIndex >= 0; };
            remove.Click += delegate { if (list.SelectedIndex >= 0) list.Items.RemoveAt(list.SelectedIndex); };
            add.Click += delegate { ShowRunningPrograms(add); };
            Controls.AddRange(new Control[] { note, list, add, remove, ok, cancel });
            ResumeLayout(true);
        }

        private static Button Make(string text, int x, int width)
        {
            Button b = new Button();
            b.Text = text;
            b.SetBounds(x, 216, width, 30);
            b.UseVisualStyleBackColor = true;
            return b;
        }

        private void ShowRunningPrograms(Control anchor)
        {
            SortedDictionary<string, string> found = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int self = Process.GetCurrentProcess().Id;
            foreach (Process p in Process.GetProcesses())
            {
                using (p)
                {
                    try
                    {
                        if (p.Id == self || p.MainWindowHandle == IntPtr.Zero || p.MainWindowTitle.Length == 0) continue;
                        if (!GameWindow.IsRegistered(p.ProcessName, Names)) found[p.ProcessName] = p.MainWindowTitle;
                    }
                    catch { } // 방금 종료된 프로그램
                }
            }

            ContextMenuStrip menu = new ContextMenuStrip();
            foreach (KeyValuePair<string, string> f in found)
            {
                string name = f.Key;
                string title = f.Value.Length > 40 ? f.Value.Substring(0, 40) + "…" : f.Value;
                menu.Items.Add((name + "  ·  " + title).Replace("&", "&&"), null, delegate { list.Items.Add(name); });
            }
            if (found.Count == 0) menu.Items.Add("추가할 프로그램이 없습니다").Enabled = false;
            menu.Show(anchor, new Point(0, anchor.Height));
        }
    }

    // ───────────────────────────── 파일 저장 ─────────────────────────────
    internal static class FileSaver
    {
        // root\sub\name에 저장하고 실제 경로를 돌려준다. root를 쓸 수 없으면(빠진 외장 드라이브, 꽉 찬 디스크 등) fallbackRoot에 저장한다.
        public static string Save(string root, string fallbackRoot, string sub, string name, Action<string> write, out bool usedFallback)
        {
            usedFallback = false;
            try { return SaveIn(Path.Combine(root, sub), name, write); }
            catch (Exception ex)
            {
                if (string.Equals(root.TrimEnd('\\'), fallbackRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) throw;
                DebugLog.Write("cannot save in the chosen folder: " + ex.Message.Trim());
            }
            string file = SaveIn(Path.Combine(fallbackRoot, sub), name, write);
            usedFallback = true;
            return file;
        }

        // 임시 이름으로 다 쓴 다음 이름을 바꾼다. 쓰다가 실패해도 이미 있는 파일은 건드리지 않는다.
        private static string SaveIn(string folder, string name, Action<string> write)
        {
            Directory.CreateDirectory(folder);
            string temp = Path.Combine(folder, "~" + Guid.NewGuid().ToString("N") + Path.GetExtension(name));
            try
            {
                write(temp);
                for (int i = 1; ; i++)
                {
                    string target = Path.Combine(folder, i == 1 ? name
                        : Path.GetFileNameWithoutExtension(name) + " (" + i + ")" + Path.GetExtension(name));
                    if (File.Exists(target)) continue;
                    try { File.Move(temp, target); return target; }
                    catch (IOException) { if (!File.Exists(target)) throw; } // 그 사이 같은 이름이 생김
                }
            }
            catch
            {
                try { File.Delete(temp); } catch { }
                throw;
            }
        }
    }

    // ───────────────────────────── 화면 캡처 ─────────────────────────────
    internal static class ScreenGrabber
    {
        public static Bitmap Capture(CaptureMode mode, out string sourceName)
        {
            IntPtr hwnd = Native.GetForegroundWindow();
            bool shell = hwnd == IntPtr.Zero || IsShellWindow(hwnd);
            sourceName = shell ? "Desktop" : GetSourceName(hwnd);

            Rectangle monitor = shell
                ? Screen.FromPoint(Cursor.Position).Bounds
                : Screen.FromHandle(hwnd).Bounds;

            Rectangle area = Rectangle.Empty;
            if (mode == CaptureMode.ActiveWindow && !shell && !Native.IsIconic(hwnd))
                area = GetClientArea(hwnd);
            if (area.Width < 32 || area.Height < 32)
                area = monitor;

            area = Rectangle.Intersect(area, SystemInformation.VirtualScreen);
            if (area.Width <= 0 || area.Height <= 0)
                area = Screen.PrimaryScreen.Bounds;

            Bitmap bmp = new Bitmap(area.Width, area.Height, PixelFormat.Format24bppRgb);
            try
            {
                using (Graphics g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(area.Location, Point.Empty, area.Size, CopyPixelOperation.SourceCopy);
            }
            catch
            {
                bmp.Dispose();
                throw;
            }
            return bmp;
        }

        private static Rectangle GetClientArea(IntPtr hwnd)
        {
            Native.RECT rc;
            if (!Native.GetClientRect(hwnd, out rc)) return Rectangle.Empty;
            Native.POINT pt = new Native.POINT();
            if (!Native.ClientToScreen(hwnd, ref pt)) return Rectangle.Empty;
            return new Rectangle(pt.X, pt.Y, rc.Right - rc.Left, rc.Bottom - rc.Top);
        }

        // 지금 앞에 있는 프로그램 이름 (파일·폴더 이름용)
        internal static string CurrentSourceName()
        {
            IntPtr hwnd = Native.GetForegroundWindow();
            return hwnd == IntPtr.Zero || IsShellWindow(hwnd) ? "Desktop" : GetSourceName(hwnd);
        }

        internal static bool IsShellWindow(IntPtr hwnd)
        {
            if (hwnd == Native.GetShellWindow() || hwnd == Native.GetDesktopWindow()) return true;
            System.Text.StringBuilder sb = new System.Text.StringBuilder(64);
            Native.GetClassName(hwnd, sb, sb.Capacity);
            string cls = sb.ToString();
            return cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd";
        }

        private static string GetSourceName(IntPtr hwnd)
        {
            string name = null;
            try
            {
                uint pid;
                Native.GetWindowThreadProcessId(hwnd, out pid);
                using (Process p = Process.GetProcessById((int)pid))
                    name = p.ProcessName;
            }
            catch { }

            if (string.IsNullOrEmpty(name))
            {
                System.Text.StringBuilder sb = new System.Text.StringBuilder(256);
                Native.GetWindowText(hwnd, sb, sb.Capacity);
                name = sb.ToString();
            }
            return SafeFileName(name);
        }

        private static string SafeFileName(string s)
        {
            if (string.IsNullOrEmpty(s)) return "Capture";
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            s = s.Trim().TrimEnd('.');
            if (s.Length > 60) s = s.Substring(0, 60);
            return s.Length == 0 ? "Capture" : s;
        }
    }

    internal static class ImageSaver
    {
        public static void Save(Bitmap bmp, string file, bool jpeg)
        {
            if (!jpeg)
            {
                bmp.Save(file, ImageFormat.Png);
                return;
            }
            ImageCodecInfo codec = null;
            foreach (ImageCodecInfo c in ImageCodecInfo.GetImageEncoders())
                if (c.FormatID == ImageFormat.Jpeg.Guid) codec = c;
            using (EncoderParameters ps = new EncoderParameters(1))
            {
                ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 95L);
                bmp.Save(file, codec, ps);
            }
        }
    }

    // ───────────────────────────── 단축키 ─────────────────────────────
    [Flags]
    internal enum HotkeyMods
    {
        None = 0,
        Ctrl = 1,
        Shift = 2,
        Alt = 4,
        Win = 8
    }

    internal struct Hotkey
    {
        public readonly int Vk;
        public readonly HotkeyMods Mods;

        public Hotkey(int vk, HotkeyMods mods)
        {
            Vk = vk;
            Mods = mods;
        }

        public static Hotkey Default { get { return new Hotkey(Native.VK_INSERT, HotkeyMods.None); } }
        public static Hotkey DefaultHighlight { get { return new Hotkey(Native.VK_INSERT, HotkeyMods.Alt); } }
        public static Hotkey None { get { return new Hotkey(0, HotkeyMods.None); } }

        public bool IsValid { get { return Vk > 0 && Vk < 0xFF && !KeyNames.IsModifier(Vk) && Vk != Native.VK_ESCAPE; } }

        // Windows가 쓰는 조합(창 전환 등). 단축키로 받지 않는다
        public bool IsSystemCombo
        {
            get
            {
                if ((Mods & HotkeyMods.Alt) != 0 && (Vk == 0x09 || Vk == 0x73)) return true; // Alt+Tab, Alt+F4
                return (Mods & HotkeyMods.Win) != 0 && (Vk == 0x09 || Vk == 0x4C || Vk == 0x44); // Win+Tab, L, D
            }
        }

        public bool Equals(Hotkey other) { return Vk == other.Vk && Mods == other.Mods; }

        public override string ToString()
        {
            string s = "";
            if ((Mods & HotkeyMods.Ctrl) != 0) s += "Ctrl + ";
            if ((Mods & HotkeyMods.Shift) != 0) s += "Shift + ";
            if ((Mods & HotkeyMods.Alt) != 0) s += "Alt + ";
            if ((Mods & HotkeyMods.Win) != 0) s += "Win + ";
            return s + KeyNames.Name(Vk);
        }
    }

    internal static class KeyNames
    {
        public static string Name(int vk)
        {
            switch (vk)
            {
                case 0x2D: return "Insert";
                case 0x2E: return "Delete";
                case 0x24: return "Home";
                case 0x23: return "End";
                case 0x21: return "PageUp";
                case 0x22: return "PageDown";
                case 0x2C: return "PrintScreen";
                case 0x91: return "ScrollLock";
                case 0x13: return "Pause";
                case 0x20: return "Space";
                case 0x0D: return "Enter";
                case 0x09: return "Tab";
                case 0x08: return "Backspace";
                case 0x1B: return "Esc";
                case 0x14: return "CapsLock";
                case 0x90: return "NumLock";
                case 0x25: return "←";
                case 0x26: return "↑";
                case 0x27: return "→";
                case 0x28: return "↓";
                case 0x5D: return "메뉴 키";
                case 0x15: return "한/영";
                case 0x19: return "한자";
                case 0x6A: return "Num *";
                case 0x6B: return "Num +";
                case 0x6D: return "Num -";
                case 0x6E: return "Num .";
                case 0x6F: return "Num /";
            }
            if ((vk >= 0x30 && vk <= 0x39) || (vk >= 0x41 && vk <= 0x5A)) return ((char)vk).ToString();
            if (vk >= 0x60 && vk <= 0x69) return "Num " + (vk - 0x60);
            if (vk >= 0x70 && vk <= 0x87) return "F" + (vk - 0x6F);

            // ; = , - . / ` [ \ ] ' 같은 기호 키는 키보드 배열에 맞는 글자로
            uint ch = Native.MapVirtualKey((uint)vk, 2 /* MAPVK_VK_TO_CHAR */) & 0x7FFF;
            if (ch > 32) return ((char)ch).ToString();
            return ((Keys)vk).ToString();
        }

        public static bool IsModifier(int vk)
        {
            return vk == 0x10 || vk == 0x11 || vk == 0x12 || (vk >= 0xA0 && vk <= 0xA5) || vk == 0x5B || vk == 0x5C;
        }

        // 조합키 없이 누르면 게임 중 실수로 눌리기 쉬운 키
        public static bool IsRisky(Hotkey k)
        {
            if (k.Mods != HotkeyMods.None) return false;
            int vk = k.Vk;
            return (vk >= 0x30 && vk <= 0x39) || (vk >= 0x41 && vk <= 0x5A) || (vk >= 0x60 && vk <= 0x69)
                || (vk >= 0x25 && vk <= 0x28) || vk == 0x20 || vk == 0x0D || vk == 0x09 || vk == 0x08;
        }
    }

    // ───────────────────────────── 키 감지 ─────────────────────────────
    // 저수준 키보드 훅: 게임이 포커스를 가져도 키를 감지한다.
    // 기본은 키 입력을 그대로 전달하고, Swallow를 켜면 단축키를 다른 프로그램에 넘기지 않는다.
    internal sealed class KeyboardHook : IDisposable
    {
        private const uint RenewInterval = 5000; // ms

        public event EventHandler Pressed;          // 스크린샷
        public event EventHandler HighlightPressed; // 하이라이트

        private readonly object sync = new object(); // 설정은 UI 스레드에서, 키는 훅 스레드에서 들어온다
        private Hotkey key = Hotkey.Default, highlightKey = Hotkey.None;
        private bool swallow;

        public Hotkey Key { get { lock (sync) return key; } set { lock (sync) key = value; } }
        public Hotkey HighlightKey { get { lock (sync) return highlightKey; } set { lock (sync) highlightKey = value; } }
        public bool Swallow { get { lock (sync) return swallow; } set { lock (sync) swallow = value; } }

        private readonly Native.LowLevelKeyboardProc proc; // GC 방지용으로 참조 유지
        private IntPtr hookHandle;
        private Thread thread;
        private uint threadId;
        private readonly Dictionary<int, int> downKeys = new Dictionary<int, int>(); // 눌려 있는 단축키 → 마지막으로 눌림 신호가 온 시각(ms)
        private readonly HashSet<int> heldAtRecord = new HashSet<int>();
        private int swallowUpVk;
        private Action<Hotkey> recordCallback;

        // 지금 눌려 있는 키를 읽는 방법과 시계 (테스트에서 바꿔 끼울 수 있게)
        internal Func<HotkeyMods> ModsProvider = ReadModsFromSystem;
        internal Func<int, bool> HeldProvider = IsHeld;
        internal Func<int> TickProvider = delegate { return Environment.TickCount; };

        public KeyboardHook() : this(true) { }

        // install = false: 실제 훅 없이 키 판정 로직만 쓴다 (자동 테스트용)
        internal KeyboardHook(bool install)
        {
            proc = Callback;
            if (!install) return;

            // 전용 스레드에서 받는다. 캡처나 설정 창 때문에 UI가 잠깐 멈춰도 PC 전체의 키 입력이 늦어지지 않는다.
            int error = 0;
            ManualResetEvent ready = new ManualResetEvent(false);
            thread = new Thread(delegate()
            {
                threadId = Native.GetCurrentThreadId();
                hookHandle = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, proc, Native.GetModuleHandle(null), 0);
                if (hookHandle == IntPtr.Zero) error = Marshal.GetLastWin32Error();
                Native.MSG msg;
                Native.PeekMessage(out msg, IntPtr.Zero, 0, 0, 0); // 메시지 큐 만들기 (Dispose의 종료 신호를 받게)
                ready.Set();
                if (hookHandle == IntPtr.Zero) return;
                Native.SetTimer(IntPtr.Zero, IntPtr.Zero, RenewInterval, IntPtr.Zero);
                while (Native.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
                    if (msg.Message == 0x0113 /* WM_TIMER */) Renew();
                Native.UnhookWindowsHookEx(hookHandle);
            });
            thread.IsBackground = true;
            thread.Name = "Keyboard hook";
            thread.Priority = ThreadPriority.Highest;
            thread.Start();
            ready.WaitOne();
            if (hookHandle == IntPtr.Zero) throw new Win32Exception(error);
        }

        // PC가 버벅여 훅의 응답이 늦으면 Windows가 알리지 않고 훅을 떼어 버린다. 떼였는지 알 방법이 없어서 주기적으로 새로 건다.
        // 훅 스레드에서만 부른다. 이 안에서는 키가 들어오지 않으므로 잠깐 둘 다 걸려 있어도 두 번 처리되지 않는다.
        private void Renew()
        {
            IntPtr fresh = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, proc, Native.GetModuleHandle(null), 0);
            if (fresh == IntPtr.Zero) return; // 다음에 다시
            if (!Native.UnhookWindowsHookEx(hookHandle)) DebugLog.Write("keyboard hook was removed by Windows; installed again");
            hookHandle = fresh;
        }

        // 다음에 누르는 키(조합키 포함)를 새 단축키로 받는다. 그 키는 다른 프로그램에 전달되지 않는다.
        // Alt+Tab처럼 Windows가 쓰는 조합이면 그대로 통과시키고 Hotkey.None을 돌려준다(취소).
        public void RecordNext(Action<Hotkey> callback)
        {
            lock (sync)
            {
                heldAtRecord.Clear(); // "변경" 단추를 누르는 데 쓴 키는 떼었다가 다시 눌러야 받는다
                foreach (int vk in new[] { 0x0D, 0x20 }) if (HeldProvider(vk)) heldAtRecord.Add(vk);
                recordCallback = callback;
            }
        }

        public bool IsRecording { get { lock (sync) return recordCallback != null; } }

        public void CancelRecord()
        {
            lock (sync) recordCallback = null;
        }

        private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                int vkCode = Marshal.ReadInt32(lParam); // KBDLLHOOKSTRUCT.vkCode
                if (HandleKey(vkCode, wParam.ToInt32()))
                    return new IntPtr(1); // 다른 프로그램에 전달하지 않음
            }
            return Native.CallNextHookEx(hookHandle, nCode, wParam, lParam);
        }

        // 키 이벤트 하나를 처리한다. true를 돌려주면 그 키를 삼킨다.
        internal bool HandleKey(int vkCode, int msg)
        {
            bool down = msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN;
            bool up = msg == Native.WM_KEYUP || msg == Native.WM_SYSKEYUP;
            lock (sync)
            {
                if (up) heldAtRecord.Remove(vkCode);
                if (down && recordCallback != null && !KeyNames.IsModifier(vkCode))
                {
                    if (heldAtRecord.Contains(vkCode)) return false;
                    Action<Hotkey> cb = recordCallback;
                    recordCallback = null;
                    Hotkey pressed = new Hotkey(vkCode, ModsProvider());
                    if (pressed.IsSystemCombo)
                    {
                        cb(Hotkey.None);
                        return false;
                    }
                    swallowUpVk = vkCode;
                    cb(pressed);
                    return true;
                }

                if (vkCode == key.Vk || vkCode == highlightKey.Vk)
                {
                    if (down)
                    {
                        EventHandler matched = Resolve(vkCode);
                        // 꾹 누르고 있을 때 연사되지 않게. 단, 눌림 신호가 1초 넘게 끊겼으면 뗀 신호를 놓친 것으로 보고 새로 누른 것으로 친다
                        int now = TickProvider(), last;
                        bool held = downKeys.TryGetValue(vkCode, out last) && unchecked(now - last) <= 1000;
                        downKeys[vkCode] = now;
                        if (!held && matched != null) matched(this, EventArgs.Empty);
                        if (matched != null && swallow)
                        {
                            swallowUpVk = vkCode;
                            return true;
                        }
                    }
                    else if (up) downKeys.Remove(vkCode);
                }

                if (up && swallowUpVk == vkCode)
                {
                    swallowUpVk = 0;
                    return true;
                }
                return false;
            }
        }

        // 지금 누른 키에 맞는 단축키의 이벤트(없으면 null).
        // 조합까지 정확히 맞는 쪽이 먼저다: 스크린샷 Insert + 하이라이트 Alt+Insert일 때 Alt+Insert는 하이라이트만.
        private EventHandler Resolve(int vk)
        {
            HotkeyMods held = ModsProvider();
            if (key.Vk == vk && key.Mods == held) return Pressed;
            if (highlightKey.Vk == vk && highlightKey.Mods == held) return HighlightPressed;
            // 단일 키: Shift·Alt는 눌려 있어도 허용(달리기 등), Ctrl·Win 조합(복사 등)은 무시
            bool loose = (held & (HotkeyMods.Ctrl | HotkeyMods.Win)) == 0;
            if (loose && key.Vk == vk && key.Mods == HotkeyMods.None) return Pressed;
            if (loose && highlightKey.Vk == vk && highlightKey.Mods == HotkeyMods.None) return HighlightPressed;
            return null;
        }

        private static HotkeyMods ReadModsFromSystem()
        {
            HotkeyMods m = HotkeyMods.None;
            if (IsHeld(Native.VK_CONTROL)) m |= HotkeyMods.Ctrl;
            if (IsHeld(Native.VK_SHIFT)) m |= HotkeyMods.Shift;
            if (IsHeld(Native.VK_MENU)) m |= HotkeyMods.Alt;
            if (IsHeld(Native.VK_LWIN) || IsHeld(Native.VK_RWIN)) m |= HotkeyMods.Win;
            return m;
        }

        private static bool IsHeld(int key)
        {
            return (Native.GetAsyncKeyState(key) & 0x8000) != 0;
        }

        public void Dispose()
        {
            if (thread == null) return;
            Native.PostThreadMessage(threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
            thread.Join(1000);
            thread = null;
        }
    }

    // ───────────────────────────── 설정 ─────────────────────────────
    internal sealed class Settings
    {
        private const string KeyPath = @"Software\InsertCapture";

        public CaptureMode Mode = CaptureMode.ActiveWindow;
        public bool Jpeg = false;
        public bool Sound = true;
        public bool Notify = false;
        public bool PerGameFolder = true;
        public string Folder = DefaultFolder;
        public Hotkey Hotkey = Hotkey.Default;
        public bool SwallowKey = false;
        public bool HighlightDoublePress = true;
        public bool HighlightEnabled = true;
        public Hotkey HighlightHotkey = Hotkey.DefaultHighlight;
        public int HighlightFps = 30;
        public bool HighlightAudio = true;
        public bool HighlightFullRes = false; // false: 1080p로 줄여서 녹화
        public bool HighlightOnlyGames = true;
        public string[] HighlightGames = new string[0]; // 창 모드로 하는 게임(프로세스 이름)

        public static string DefaultFolder
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "GameCaptures");
            }
        }

        public static Settings Load()
        {
            Settings s = new Settings();
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(KeyPath))
                {
                    if (k != null)
                    {
                        s.Mode = ReadInt(k, "Mode", 0) == 1 ? CaptureMode.Monitor : CaptureMode.ActiveWindow;
                        s.Jpeg = ReadInt(k, "Jpeg", 0) != 0;
                        s.Sound = ReadInt(k, "Sound", 1) != 0;
                        s.Notify = ReadInt(k, "Notify", 0) != 0;
                        s.PerGameFolder = ReadInt(k, "PerGameFolder", 1) != 0;
                        string folder = k.GetValue("Folder") as string;
                        if (!string.IsNullOrEmpty(folder)) s.Folder = folder;
                        Hotkey hk = new Hotkey(ReadInt(k, "HotkeyVk", Native.VK_INSERT), (HotkeyMods)(ReadInt(k, "HotkeyMods", 0) & 0xF));
                        if (hk.IsValid) s.Hotkey = hk;
                        s.SwallowKey = ReadInt(k, "SwallowKey", 0) != 0;
                        s.HighlightDoublePress = ReadInt(k, "HighlightDoublePress", 1) != 0;
                        s.HighlightEnabled = ReadInt(k, "HighlightEnabled", 1) != 0;
                        Hotkey hl = new Hotkey(ReadInt(k, "HighlightVk", Native.VK_INSERT), (HotkeyMods)(ReadInt(k, "HighlightMods", (int)HotkeyMods.Alt) & 0xF));
                        s.HighlightHotkey = PickHighlightKey(hl, s.Hotkey);
                        s.HighlightFps = ReadInt(k, "HighlightFps", 30) == 60 ? 60 : 30;
                        s.HighlightAudio = ReadInt(k, "HighlightAudio", 1) != 0;
                        s.HighlightFullRes = ReadInt(k, "HighlightFullRes", 0) != 0;
                        s.HighlightOnlyGames = ReadInt(k, "HighlightOnlyGames", 1) != 0;
                        s.HighlightGames = k.GetValue("HighlightGames") as string[] ?? new string[0];
                    }
                }
            }
            catch { }
            return s;
        }

        public void Save()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(KeyPath))
                {
                    k.SetValue("Mode", (int)Mode, RegistryValueKind.DWord);
                    k.SetValue("Jpeg", Jpeg ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("Sound", Sound ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("Notify", Notify ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("PerGameFolder", PerGameFolder ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("Folder", Folder, RegistryValueKind.String);
                    k.SetValue("HotkeyVk", Hotkey.Vk, RegistryValueKind.DWord);
                    k.SetValue("HotkeyMods", (int)Hotkey.Mods, RegistryValueKind.DWord);
                    k.SetValue("SwallowKey", SwallowKey ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("HighlightDoublePress", HighlightDoublePress ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("HighlightEnabled", HighlightEnabled ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("HighlightVk", HighlightHotkey.Vk, RegistryValueKind.DWord);
                    k.SetValue("HighlightMods", (int)HighlightHotkey.Mods, RegistryValueKind.DWord);
                    k.SetValue("HighlightFps", HighlightFps, RegistryValueKind.DWord);
                    k.SetValue("HighlightAudio", HighlightAudio ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("HighlightFullRes", HighlightFullRes ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("HighlightOnlyGames", HighlightOnlyGames ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("HighlightGames", HighlightGames, RegistryValueKind.MultiString);
                }
            }
            catch { }
        }

        // 하이라이트 단축키가 스크린샷과 겹치면(1.2에서 Alt+Insert를 스크린샷에 쓰던 경우 등) 겹치지 않는 기본값을 쓴다
        internal static Hotkey PickHighlightKey(Hotkey saved, Hotkey screenshot)
        {
            if (saved.IsValid && !saved.Equals(screenshot)) return saved;
            if (!Hotkey.DefaultHighlight.Equals(screenshot)) return Hotkey.DefaultHighlight;
            return new Hotkey(Native.VK_INSERT, HotkeyMods.Ctrl | HotkeyMods.Shift);
        }

        private static int ReadInt(RegistryKey k, string name, int fallback)
        {
            object v = k.GetValue(name);
            return v is int ? (int)v : fallback;
        }
    }

    // 자동 실행: 관리자 권한 게임에서도 동작하도록 작업 스케줄러에 "가장 높은 권한"으로 등록한다.
    // (레지스트리 Run 키로는 관리자 권한 프로그램을 로그인 때 띄울 수 없음)
    internal static class Startup
    {
        private const string TaskName = "InsertCapture";
        private const string FlagKey = @"Software\InsertCapture";
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const int TaskVersion = 2; // 2: 보통 우선순위로 실행 (1은 낮은 우선순위라 게임 중 녹화가 끊길 수 있었음)

        public static bool IsEnabled
        {
            get
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(FlagKey))
                {
                    if (k != null && (k.GetValue("AutoStartTask") as int? ?? 0) == 1)
                    {
                        // exe를 옮겨서 등록된 파일이 없어졌으면 꺼진 것으로 보여 준다(다시 켜면 새 위치로 등록)
                        string path = k.GetValue("AutoStartPath") as string;
                        return path == null || File.Exists(path);
                    }
                }
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                {
                    return k != null && k.GetValue(TaskName) != null; // 1.0 버전에서 켠 경우
                }
            }
        }

        // 관리자 권한으로 켜졌을 때, 예전 방식이거나 exe 위치가 바뀐 등록을 조용히 고친다
        public static void Repair()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(FlagKey))
                {
                    if (k == null || (k.GetValue("AutoStartTask") as int? ?? 0) != 1) return;
                    string path = k.GetValue("AutoStartPath") as string;
                    bool missing = path != null && !File.Exists(path);
                    bool outdated = (k.GetValue("AutoStartVersion") as int? ?? 1) < TaskVersion
                        && (path == null || string.Equals(path, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase));
                    if (!missing && !outdated) return;
                }
                Set(true);
            }
            catch (Exception ex) { DebugLog.Write("autostart repair: " + ex.Message); }
        }

        public static void Set(bool enabled)
        {
            if (enabled)
            {
                string xmlPath = Path.Combine(Path.GetTempPath(), "InsertCapture_task.xml");
                File.WriteAllText(xmlPath, BuildTaskXml(), System.Text.Encoding.Unicode);
                try { RunSchtasks("/Create /TN \"" + TaskName + "\" /XML \"" + xmlPath + "\" /F", true); }
                finally { try { File.Delete(xmlPath); } catch { } }
            }
            else
            {
                RunSchtasks("/Delete /TN \"" + TaskName + "\" /F", false);
            }

            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(FlagKey))
            {
                k.SetValue("AutoStartTask", enabled ? 1 : 0, RegistryValueKind.DWord);
                k.SetValue("AutoStartPath", Application.ExecutablePath, RegistryValueKind.String);
                k.SetValue("AutoStartVersion", TaskVersion, RegistryValueKind.DWord);
            }
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                if (k != null) k.DeleteValue(TaskName, false);
        }

        private static void RunSchtasks(string args, bool mustSucceed)
        {
            ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args);
            if (Elevation.IsSelf)
            {
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
            }
            else
            {
                psi.UseShellExecute = true;
                psi.Verb = "runas"; // 관리자 승인 창이 뜬다
                psi.WindowStyle = ProcessWindowStyle.Hidden;
            }

            Process p;
            try { p = Process.Start(psi); }
            catch (Win32Exception) { throw new Exception("관리자 승인이 취소되었습니다."); }
            using (p)
            {
                p.WaitForExit(20000);
                if (mustSucceed && (!p.HasExited || p.ExitCode != 0))
                    throw new Exception("작업 스케줄러 등록에 실패했습니다.");
            }
        }

        internal static string BuildTaskXml()
        {
            string user = System.Security.SecurityElement.Escape(System.Security.Principal.WindowsIdentity.GetCurrent().Name);
            string exe = System.Security.SecurityElement.Escape(Application.ExecutablePath);
            return
"<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
"<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
"  <RegistrationInfo><Description>Insert 캡처 자동 실행</Description></RegistrationInfo>\r\n" +
"  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + user + "</UserId><Delay>PT5S</Delay></LogonTrigger></Triggers>\r\n" +
"  <Principals><Principal id=\"Author\"><UserId>" + user + "</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\r\n" +
"  <Settings>\r\n" +
"    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
"    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
"    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
"    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
"    <Priority>4</Priority>\r\n" +
"  </Settings>\r\n" +
"  <Actions Context=\"Author\"><Exec><Command>" + exe + "</Command><Arguments>--autostart</Arguments></Exec></Actions>\r\n" +
"</Task>\r\n";
        }
    }

    // ───────────────────────────── 권한 확인 ─────────────────────────────
    internal static class Elevation
    {
        private static readonly bool self = CheckSelf();

        public static bool IsSelf { get { return self; } }

        private static bool CheckSelf()
        {
            try
            {
                return new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent())
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch { return false; }
        }

        public static bool IsProcessElevated(uint pid)
        {
            IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return false;
            try
            {
                IntPtr token;
                if (!Native.OpenProcessToken(h, Native.TOKEN_QUERY, out token))
                    return Marshal.GetLastWin32Error() == 5; // 접근 거부 = 더 높은 권한
                try
                {
                    int elevated, len;
                    return Native.GetTokenInformation(token, 20 /* TokenElevation */, out elevated, 4, out len) && elevated != 0;
                }
                finally { Native.CloseHandle(token); }
            }
            finally { Native.CloseHandle(h); }
        }

        public static string ProcessName(uint pid)
        {
            IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return "이 게임";
            try
            {
                System.Text.StringBuilder sb = new System.Text.StringBuilder(1024);
                int size = sb.Capacity;
                if (Native.QueryFullProcessImageName(h, 0, sb, ref size))
                    return Path.GetFileNameWithoutExtension(sb.ToString());
                return "이 게임";
            }
            finally { Native.CloseHandle(h); }
        }
    }

    // 관리자 권한 인스턴스가 만든 객체도 일반 권한 인스턴스가 열 수 있도록 보안 설정을 직접 지정
    internal static class SharedHandles
    {
        private const string Sddl = "D:(A;;GA;;;WD)S:(ML;;NW;;;LW)"; // 모두 허용 + 낮은 무결성 레이블

        private sealed class RawHandle : WaitHandle
        {
            public RawHandle(Microsoft.Win32.SafeHandles.SafeWaitHandle h) { SafeWaitHandle = h; }
        }

        public static WaitHandle CreateMutex(string name, out bool alreadyExists)
        {
            IntPtr sd;
            Native.SECURITY_ATTRIBUTES sa = MakeAttributes(out sd);
            try
            {
                Microsoft.Win32.SafeHandles.SafeWaitHandle h = Native.CreateMutex(ref sa, true, name);
                int err = Marshal.GetLastWin32Error();
                if (h.IsInvalid)
                {
                    alreadyExists = true; // 열 수 없음 = 다른 권한으로 이미 실행 중
                    return null;
                }
                alreadyExists = err == 183; // ERROR_ALREADY_EXISTS
                return new RawHandle(h);
            }
            finally { Native.LocalFree(sd); }
        }

        public static EventWaitHandle CreateEvent(string name, out bool alreadyExists)
        {
            IntPtr sd;
            Native.SECURITY_ATTRIBUTES sa = MakeAttributes(out sd);
            try
            {
                Microsoft.Win32.SafeHandles.SafeWaitHandle h = Native.CreateEvent(ref sa, false, false, name);
                alreadyExists = Marshal.GetLastWin32Error() == 183;
                if (h.IsInvalid) return null;
                EventWaitHandle ev = new EventWaitHandle(false, EventResetMode.AutoReset);
                ev.SafeWaitHandle = h;
                return ev;
            }
            finally { Native.LocalFree(sd); }
        }

        private static Native.SECURITY_ATTRIBUTES MakeAttributes(out IntPtr sd)
        {
            uint size;
            if (!Native.ConvertStringSecurityDescriptorToSecurityDescriptor(Sddl, 1, out sd, out size))
                sd = IntPtr.Zero;
            Native.SECURITY_ATTRIBUTES sa = new Native.SECURITY_ATTRIBUTES();
            sa.nLength = Marshal.SizeOf(typeof(Native.SECURITY_ATTRIBUTES));
            sa.lpSecurityDescriptor = sd;
            sa.bInheritHandle = false;
            return sa;
        }
    }

    // ───────────────────────────── 아이콘 / 소리 ─────────────────────────────
    internal static class AppIcon
    {
        public static Icon Create()
        {
            Bitmap b = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(b))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                using (SolidBrush body = new SolidBrush(Color.FromArgb(255, 38, 132, 255)))
                using (SolidBrush dark = new SolidBrush(Color.FromArgb(255, 18, 32, 56)))
                {
                    using (GraphicsPath top = RoundRect(new Rectangle(10, 4, 12, 8), 2)) g.FillPath(body, top);
                    using (GraphicsPath main = RoundRect(new Rectangle(1, 8, 30, 21), 5)) g.FillPath(body, main);
                    g.FillEllipse(Brushes.White, 8, 11, 16, 16);
                    g.FillEllipse(dark, 11, 14, 10, 10);
                    g.FillEllipse(Brushes.White, 13, 16, 3, 3);
                }
            }
            return Icon.FromHandle(b.GetHicon());
        }

        private static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            int d = radius * 2;
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    internal static class Shutter
    {
        // 짧은 "삑" 소리들 (하이라이트 시작/완료 알림)
        public static byte[] BuildTones(params int[] freqs)
        {
            const int rate = 22050;
            int tone = rate * 8 / 100, gap = rate * 4 / 100;
            int samples = freqs.Length * (tone + gap);
            MemoryStream ms = new MemoryStream();
            BinaryWriter w = new BinaryWriter(ms);
            int dataLen = samples * 2;
            w.Write(new[] { 'R', 'I', 'F', 'F' }); w.Write(36 + dataLen);
            w.Write(new[] { 'W', 'A', 'V', 'E' });
            w.Write(new[] { 'f', 'm', 't', ' ' }); w.Write(16);
            w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2);
            w.Write((short)2); w.Write((short)16);
            w.Write(new[] { 'd', 'a', 't', 'a' }); w.Write(dataLen);
            foreach (int f in freqs)
            {
                for (int i = 0; i < tone; i++)
                {
                    double env = Math.Sin(Math.PI * i / tone); // 부드럽게 시작·끝
                    w.Write((short)(Math.Sin(2 * Math.PI * f * i / rate) * env * 0.22 * 32767));
                }
                for (int i = 0; i < gap; i++) w.Write((short)0);
            }
            w.Flush();
            return ms.ToArray();
        }

        // 짧은 "찰칵" 소리를 메모리에서 합성 (외부 파일 불필요)
        public static byte[] BuildWav()
        {
            const int rate = 22050;
            int samples = rate * 11 / 100;
            Random rnd = new Random(7);
            MemoryStream ms = new MemoryStream();
            BinaryWriter w = new BinaryWriter(ms);
            int dataLen = samples * 2;
            w.Write(new[] { 'R', 'I', 'F', 'F' }); w.Write(36 + dataLen);
            w.Write(new[] { 'W', 'A', 'V', 'E' });
            w.Write(new[] { 'f', 'm', 't', ' ' }); w.Write(16);
            w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2);
            w.Write((short)2); w.Write((short)16);
            w.Write(new[] { 'd', 'a', 't', 'a' }); w.Write(dataLen);
            for (int i = 0; i < samples; i++)
            {
                double t = i / (double)rate;
                double env = Math.Exp(-t * 140);
                double t2 = t - 0.045;
                if (t2 >= 0) env += 0.8 * Math.Exp(-t2 * 160);
                double v = (rnd.NextDouble() * 2 - 1) * env * 0.30;
                w.Write((short)(Math.Max(-1.0, Math.Min(1.0, v)) * 32767));
            }
            w.Flush();
            return ms.ToArray();
        }
    }

    // ───────────────────────────── Win32 ─────────────────────────────
    internal static class Native
    {
        public const int WH_KEYBOARD_LL = 13;
        public const int WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101, WM_SYSKEYDOWN = 0x0104, WM_SYSKEYUP = 0x0105;
        public const int VK_INSERT = 0x2D, VK_CONTROL = 0x11, VK_SHIFT = 0x10, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C, VK_ESCAPE = 0x1B;

        [DllImport("user32.dll")]
        public static extern uint MapVirtualKey(uint code, uint mapType);

        public delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc fn, IntPtr hMod, uint threadId);
        [DllImport("user32.dll")]
        public static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")]
        public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int vKey);

        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, TOKEN_QUERY = 0x0008;

        [StructLayout(LayoutKind.Sequential)]
        public struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public bool bInheritHandle; }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern Microsoft.Win32.SafeHandles.SafeWaitHandle CreateMutex(ref SECURITY_ATTRIBUTES sa, bool initialOwner, string name);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern Microsoft.Win32.SafeHandles.SafeWaitHandle CreateEvent(ref SECURITY_ATTRIBUTES sa, bool manualReset, bool initialState, string name);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out IntPtr sd, out uint size);
        [DllImport("kernel32.dll")]
        public static extern IntPtr LocalFree(IntPtr mem);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll")]
        public static extern bool CloseHandle(IntPtr h);
        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        public static extern bool GetTokenInformation(IntPtr token, int infoClass, out int value, int length, out int returned);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool QueryFullProcessImageName(IntPtr process, int flags, System.Text.StringBuilder name, ref int size);

        [DllImport("user32.dll")]
        public static extern bool AllowSetForegroundWindow(uint processId);

        [StructLayout(LayoutKind.Sequential)]
        public struct MONITORINFO { public int cbSize; public int Left, Top, Right, Bottom; public int WorkLeft, WorkTop, WorkRight, WorkBottom; public int Flags; }

        [DllImport("user32.dll")]
        public static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);
        [DllImport("user32.dll")]
        public static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
        [DllImport("user32.dll")]
        public static extern bool IsZoomed(IntPtr hwnd);
        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")]
        public static extern int GetWindowLong(IntPtr hwnd, int index);

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG { public IntPtr Hwnd; public uint Message; public IntPtr WParam, LParam; public uint Time; public POINT Point; }

        [DllImport("user32.dll")]
        public static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
        [DllImport("user32.dll")]
        public static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
        [DllImport("user32.dll")]
        public static extern IntPtr SetTimer(IntPtr hwnd, IntPtr id, uint interval, IntPtr callback);
        [DllImport("user32.dll")]
        public static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("winmm.dll")]
        public static extern int timeBeginPeriod(int ms);
        [DllImport("winmm.dll")]
        public static extern int timeEndPeriod(int ms);
        [DllImport("kernel32.dll", EntryPoint = "RtlZeroMemory")]
        public static extern void ZeroMemory(IntPtr dest, UIntPtr size);
        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        public static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")]
        public static extern IntPtr GetDesktopWindow();
        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")]
        public static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")]
        public static extern bool ClientToScreen(IntPtr hwnd, ref POINT pt);
        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder sb, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr hwnd, System.Text.StringBuilder sb, int max);

        [DllImport("user32.dll")]
        private static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        // 고해상도/배율(125%, 150%) 모니터에서도 실제 픽셀 그대로 캡처되도록
        public static void EnableDpiAwareness()
        {
            try
            {
                if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; // Per-Monitor V2
            }
            catch (EntryPointNotFoundException) { }
            try { SetProcessDPIAware(); } catch { }
        }
    }
}
