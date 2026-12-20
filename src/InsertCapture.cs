// Insert 캡처 - 단축키(기본 Insert) 한 번으로 게임 화면을 저장하는 트레이 프로그램
// 빌드: build.bat (Windows 기본 .NET Framework 4 컴파일러 사용, C# 5 문법)
// https://opensource.org/licenses/MIT - LICENSE 파일 참고

using System;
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
[assembly: System.Reflection.AssemblyVersion("1.2.0.0")]

namespace InsertCapture
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool autostart = false, restarting = false;
            foreach (string a in args)
            {
                if (string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase)) autostart = true;
                if (string.Equals(a, "--restart", StringComparison.OrdinalIgnoreCase)) restarting = true;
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

            if (alreadyRunning)
            {
                // 이미 실행 중이면 그쪽의 설정 창을 띄우고 끝낸다
                if (!autostart && showSignal != null)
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

            TrayApp app = new TrayApp(showSignal, autostart);
            if (!app.Failed) Application.Run(app);

            GC.KeepAlive(mutex);
            GC.KeepAlive(showSignal);
        }
    }

    internal enum CaptureMode
    {
        ActiveWindow = 0, // 지금 앞에 있는 창(게임)의 화면 영역만
        Monitor = 1       // 게임이 떠 있는 모니터 전체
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
        private readonly SoundPlayer shutter;
        private ToolStripMenuItem openLastItem;
        private SettingsForm settingsForm;
        private System.Windows.Forms.Timer elevationTimer;
        private readonly System.Collections.Generic.HashSet<uint> warnedPids = new System.Collections.Generic.HashSet<uint>();
        private uint lastForegroundPid;
        private MethodInvoker balloonAction;
        private string lastFile;
        private int sessionCount;
        private bool exiting;

        public TrayApp(EventWaitHandle showSignal, bool autostart)
        {
            Config = Settings.Load();
            AppIconImage = AppIcon.Create();

            invoker = new Control();
            IntPtr forceHandle = invoker.Handle; // UI 스레드로 작업을 넘기기 위한 숨은 컨트롤

            shutter = new SoundPlayer(new MemoryStream(Shutter.BuildWav()));
            try { shutter.Load(); } catch { }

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
                hook.Swallow = Config.SwallowKey;
                hook.Pressed += delegate { invoker.BeginInvoke((MethodInvoker)CaptureNow); };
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
            if (showSignal != null) ListenForShowRequests(showSignal);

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
                    "게임 중에 " + Config.Hotkey + " 키를 누르면 화면이 저장됩니다.\n작업 표시줄의 숨겨진 아이콘(^)을 클릭하면 설정과 종료를 할 수 있습니다.",
                    ToolTipIcon.Info, null);
            }
        }

        internal KeyboardHook Hook { get { return hook; } }

        internal void ApplyHotkey(Hotkey key)
        {
            Config.Hotkey = key;
            Config.Save();
            if (hook != null) hook.Key = key;
            UpdateTooltip();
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

        private void ListenForShowRequests(EventWaitHandle showSignal)
        {
            Thread t = new Thread(delegate()
            {
                try
                {
                    while (true)
                    {
                        showSignal.WaitOne();
                        invoker.BeginInvoke((MethodInvoker)ShowSettings);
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

            string folder = settings.PerGameFolder ? Path.Combine(settings.Folder, source) : settings.Folder;
            string ext = settings.Jpeg ? "jpg" : "png";
            string file = Path.Combine(folder,
                string.Format("{0}_{1:yyyy-MM-dd_HH-mm-ss-fff}.{2}", source, DateTime.Now, ext));
            bool jpeg = settings.Jpeg;

            // 인코딩/저장은 게임이 끊기지 않도록 백그라운드에서
            Task.Factory.StartNew(delegate
            {
                Exception error = null;
                try
                {
                    Directory.CreateDirectory(folder);
                    ImageSaver.Save(shot, file, jpeg);
                }
                catch (Exception ex) { error = ex; }
                finally { shot.Dispose(); }

                try
                {
                    invoker.BeginInvoke((MethodInvoker)delegate
                    {
                        if (exiting) return;
                        if (error != null) { ShowError("저장 실패: " + error.Message); return; }
                        lastFile = file;
                        sessionCount++;
                        UpdateTooltip();
                        if (Config.Notify)
                            ShowBalloon(1500, "캡처 저장됨", Path.GetFileName(file), ToolTipIcon.None,
                                delegate { RevealFile(file); });
                    });
                }
                catch (InvalidOperationException) { } // 종료 중
            });
        }

        internal void PlayShutter()
        {
            try { shutter.Play(); } catch { }
        }

        private void UpdateTooltip()
        {
            string text = (Elevation.IsSelf ? "Insert 캡처(관리자)" : "Insert 캡처") + (sessionCount == 0
                ? " - " + Config.Hotkey + " 키로 캡처"
                : " - 이번에 " + sessionCount + "장 저장함");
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
                Shell("explorer.exe", "\"" + Config.Folder + "\"");
            }
            catch (Exception ex) { ShowError(ex.Message); }
        }

        private void RevealFile(string file)
        {
            if (File.Exists(file)) Shell("explorer.exe", "/select,\"" + file + "\"");
            else OpenCaptureFolder();
        }

        private static void Shell(string target, string args)
        {
            ProcessStartInfo psi = new ProcessStartInfo(target);
            if (args != null) psi.Arguments = args;
            psi.UseShellExecute = true;
            Process.Start(psi);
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
            if (settingsForm != null && !settingsForm.IsDisposed) settingsForm.Close();
            if (hook != null) hook.Dispose();
            tray.Visible = false;
            tray.Dispose();
            ExitThread();
        }
    }

    // ───────────────────────────── 설정 창 ─────────────────────────────
    // 바꾸는 즉시 저장된다. 창을 닫아도 프로그램은 트레이에서 계속 실행된다.
    internal sealed class SettingsForm : Form
    {
        private static readonly Color Accent = Color.FromArgb(38, 132, 255);
        private static readonly Color Muted = Color.FromArgb(110, 110, 110);

        private readonly TrayApp app;
        private readonly TableLayoutPanel root;
        private readonly CheckBox startupBox;
        private readonly TextBox hotkeyBox;
        private readonly Button changeKeyButton;
        private bool recording;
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
            root.ColumnCount = 1;
            root.Dock = DockStyle.Fill;
            root.AutoSize = true;
            root.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Controls.Add(root);

            Label title = new Label();
            title.Text = "Insert 캡처";
            title.Font = new Font(Font.FontFamily, 14F, FontStyle.Bold);
            title.AutoSize = true;
            title.Margin = new Padding(0, 0, 0, 2);
            Add(title);
            Add(Note("게임 중에 단축키를 누르면 지금 화면을 저장합니다."));

            // 단축키
            Add(Section("단축키"));
            TableLayoutPanel keyRow = new TableLayoutPanel();
            keyRow.ColumnCount = 3;
            keyRow.AutoSize = true;
            keyRow.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            keyRow.Margin = new Padding(0);
            hotkeyBox = new TextBox();
            hotkeyBox.ReadOnly = true;
            hotkeyBox.TabStop = false;
            hotkeyBox.BackColor = SystemColors.Window;
            hotkeyBox.Font = new Font(Font.FontFamily, 10F, FontStyle.Bold);
            hotkeyBox.TextAlign = HorizontalAlignment.Center;
            hotkeyBox.Width = 230;
            hotkeyBox.Text = s.Hotkey.ToString();
            hotkeyBox.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            hotkeyBox.Margin = new Padding(0, 1, 6, 0);
            changeKeyButton = Btn("단축키 변경");
            changeKeyButton.Click += delegate { ToggleRecording(); };
            Button resetKey = Btn("기본값 (Insert)");
            resetKey.Click += delegate
            {
                StopRecording();
                app.ApplyHotkey(Hotkey.Default);
                hotkeyBox.Text = Hotkey.Default.ToString();
            };
            keyRow.Controls.Add(hotkeyBox, 0, 0);
            keyRow.Controls.Add(changeKeyButton, 1, 0);
            keyRow.Controls.Add(resetKey, 2, 0);
            Add(keyRow);

            CheckBox swallow = Check("단축키를 다른 프로그램에 전달하지 않기", s.SwallowKey);
            swallow.Margin = new Padding(0, 6, 0, 0);
            swallow.CheckedChanged += delegate { if (!loading) app.SetSwallowKey(swallow.Checked); };
            Add(swallow);
            Label swallowNote = Note("PrintScreen·F12처럼 Windows나 다른 프로그램도 쓰는 키를 고를 때 켜세요.");
            swallowNote.Margin = new Padding(18, 0, 0, 0);
            Add(swallowNote);

            // 캡처 범위
            Add(Section("캡처 범위"));
            RadioButton rbWindow = Radio("게임 창만 (제목 표시줄·테두리 제외)", s.Mode == CaptureMode.ActiveWindow);
            RadioButton rbMonitor = Radio("게임이 떠 있는 모니터 전체", s.Mode == CaptureMode.Monitor);
            rbWindow.CheckedChanged += delegate { if (rbWindow.Checked) { s.Mode = CaptureMode.ActiveWindow; Changed(); } };
            rbMonitor.CheckedChanged += delegate { if (rbMonitor.Checked) { s.Mode = CaptureMode.Monitor; Changed(); } };
            Add(Group(FlowDirection.TopDown, rbWindow, rbMonitor));

            // 저장
            Add(Section("저장"));
            RadioButton rbPng = Radio("PNG (원본 화질)", !s.Jpeg);
            RadioButton rbJpg = Radio("JPG (용량 작게)", s.Jpeg);
            rbPng.CheckedChanged += delegate { if (rbPng.Checked) { s.Jpeg = false; Changed(); } };
            rbJpg.CheckedChanged += delegate { if (rbJpg.Checked) { s.Jpeg = true; Changed(); } };
            Add(Group(FlowDirection.LeftToRight, rbPng, rbJpg));

            CheckBox perGame = Check("게임별 폴더로 나누기", s.PerGameFolder);
            perGame.CheckedChanged += delegate { s.PerGameFolder = perGame.Checked; Changed(); };
            Add(perGame);

            Label folderLabel = Note("저장 폴더");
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
            folderBox.Width = 300;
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

            // 권한
            Add(Section("실행 권한"));
            if (Elevation.IsSelf)
            {
                Add(Note("관리자 권한으로 실행 중입니다. 관리자 권한 게임에서도 단축키가 동작합니다."));
            }
            else
            {
                Label warn = Note("일반 권한으로 실행 중입니다. 관리자 권한으로 실행된 게임\n(온라인 게임 런처로 켠 게임 등)에서는 단축키를 받을 수 없습니다.");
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

            // 기타
            Add(Section("기타"));
            CheckBox sound = Check("셔터 소리", s.Sound);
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

            Label hint = Note("이 창을 닫아도 작업 표시줄의 숨겨진 아이콘(^)에서 계속 실행됩니다.");
            hint.Margin = new Padding(0, 18, 0, 10);
            Add(hint);

            // 하단 버튼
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
            Add(bottom);

            AcceptButton = close;
            CancelButton = close;
            ResumeLayout(true);
            loading = false;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            Size pref = root.GetPreferredSize(Size.Empty);
            ClientSize = new Size(pref.Width + Padding.Horizontal, pref.Height + Padding.Vertical);
        }

        // ── 단축키 입력 받기: 다음에 누르는 키(조합 포함)를 전역 훅으로 가로채 새 단축키로 쓴다
        private void ToggleRecording()
        {
            if (recording) { StopRecording(); return; }
            KeyboardHook hook = app.Hook;
            if (hook == null) return;

            recording = true;
            hotkeyBox.Text = "새 키를 누르세요… (Esc: 취소)";
            hotkeyBox.ForeColor = Accent;
            changeKeyButton.Text = "취소";
            hook.RecordNext(delegate(Hotkey key)
            {
                try { BeginInvoke((MethodInvoker)delegate { OnKeyRecorded(key); }); }
                catch (InvalidOperationException) { } // 창이 이미 닫힘
            });
        }

        private void StopRecording()
        {
            if (app.Hook != null) app.Hook.CancelRecord();
            recording = false;
            changeKeyButton.Text = "단축키 변경";
            hotkeyBox.ForeColor = SystemColors.WindowText;
            hotkeyBox.Text = app.Config.Hotkey.ToString();
        }

        private void OnKeyRecorded(Hotkey key)
        {
            if (!recording || IsDisposed) return;
            StopRecording();

            if (key.Vk == Native.VK_ESCAPE || !key.IsValid) return; // 취소

            if (KeyNames.IsRisky(key))
            {
                DialogResult answer = MessageBox.Show(this,
                    "'" + key + "' 키는 게임 중에 자주 누르는 키라 원하지 않을 때 캡처될 수 있습니다.\n" +
                    "Ctrl, Shift, Alt와 함께 누르는 조합을 추천합니다.\n\n그래도 이 키로 바꿀까요?",
                    "Insert 캡처", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (answer != DialogResult.Yes) return;
            }

            app.ApplyHotkey(key);
            hotkeyBox.Text = key.ToString();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (recording && app.Hook != null) app.Hook.CancelRecord();
            base.OnFormClosed(e);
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

        private void Add(Control c)
        {
            root.Controls.Add(c);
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

        private static bool IsShellWindow(IntPtr hwnd)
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

        public bool IsValid { get { return Vk > 0 && Vk < 0xFF && !KeyNames.IsModifier(Vk) && Vk != Native.VK_ESCAPE; } }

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
        public event EventHandler Pressed;

        public Hotkey Key = Hotkey.Default;
        public bool Swallow;

        private readonly Native.LowLevelKeyboardProc proc; // GC 방지용으로 참조 유지
        private IntPtr hookHandle;
        private bool isDown;
        private int swallowUpVk;
        private Action<Hotkey> recordCallback;

        // 지금 눌려 있는 조합키를 읽는 방법 (테스트에서 바꿔 끼울 수 있게)
        internal Func<HotkeyMods> ModsProvider = ReadModsFromSystem;

        public KeyboardHook() : this(true) { }

        // install = false: 실제 훅 없이 키 판정 로직만 쓴다 (자동 테스트용)
        internal KeyboardHook(bool install)
        {
            proc = Callback;
            if (!install) return;
            hookHandle = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, proc, Native.GetModuleHandle(null), 0);
            if (hookHandle == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        public bool IsRecording { get { return recordCallback != null; } }

        // 다음에 누르는 키(조합키 포함)를 새 단축키로 받는다. 그 키는 다른 프로그램에 전달되지 않는다.
        public void RecordNext(Action<Hotkey> callback)
        {
            recordCallback = callback;
        }

        public void CancelRecord()
        {
            recordCallback = null;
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

            if (recordCallback != null && !KeyNames.IsModifier(vkCode))
            {
                if (down)
                {
                    Action<Hotkey> cb = recordCallback;
                    recordCallback = null;
                    swallowUpVk = vkCode;
                    cb(new Hotkey(vkCode, ModsProvider()));
                }
                return true;
            }

            if (vkCode == Key.Vk)
            {
                if (down)
                {
                    bool matched = Matches();
                    if (!isDown) // 꾹 누르고 있을 때 연사되지 않게
                    {
                        isDown = true;
                        if (matched)
                        {
                            EventHandler h = Pressed;
                            if (h != null) h(this, EventArgs.Empty);
                        }
                    }
                    if (matched && Swallow)
                    {
                        swallowUpVk = vkCode;
                        return true;
                    }
                }
                else if (up)
                {
                    isDown = false;
                }
            }

            if (up && swallowUpVk == vkCode)
            {
                swallowUpVk = 0;
                return true;
            }
            return false;
        }

        private bool Matches()
        {
            HotkeyMods held = ModsProvider();
            // 단일 키: Shift·Alt는 눌려 있어도 허용(달리기 등), Ctrl·Win 조합(복사 등)은 무시
            if (Key.Mods == HotkeyMods.None)
                return (held & (HotkeyMods.Ctrl | HotkeyMods.Win)) == 0;
            // 조합키: 정확히 일치할 때만
            return held == Key.Mods;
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
            if (hookHandle != IntPtr.Zero)
            {
                Native.UnhookWindowsHookEx(hookHandle);
                hookHandle = IntPtr.Zero;
            }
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
                }
            }
            catch { }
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

        public static bool IsEnabled
        {
            get
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(FlagKey))
                {
                    if (k != null && (k.GetValue("AutoStartTask") as int? ?? 0) == 1) return true;
                }
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                {
                    return k != null && k.GetValue(TaskName) != null; // 1.0 버전에서 켠 경우
                }
            }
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
                k.SetValue("AutoStartTask", enabled ? 1 : 0, RegistryValueKind.DWord);
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
                if (k != null) k.DeleteValue(TaskName, false);
        }

        private static void RunSchtasks(string args, bool mustSucceed)
        {
            ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", args);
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

        private static string BuildTaskXml()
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
"    <Priority>7</Priority>\r\n" +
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
