// 하이라이트: 백그라운드 녹화와 "직전 30초 + 이후 5초" 저장
//
//  화면   DXGI Desktop Duplication(GPU)으로 게임이 있는 모니터를 가져온다. 안 되면 GDI로 대신한다. (Capture.cs)
//         축소·색 변환도 GPU에서 하고 인코더에 바로 넘긴다. 안 되면 CPU로 복사해서 넘긴다. (GpuFrames.cs)
//  영상   하드웨어 H.264 인코더 하나를 계속 열어 두고, 압축된 프레임을 최근 45초만 메모리에 둔다. (Encoding.cs)
//  소리   WASAPI 루프백으로 스피커로 나가는 소리를 PCM 그대로 메모리에 보관한다. (Audio.cs)
//  저장   단축키를 누른 뒤 5초를 더 기다렸다가, 필요한 구간을 다시 인코딩하지 않고 소리와 함께 MP4로 만든다.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace InsertCapture
{
    // QPC 기준 100ns 단위 시각. WASAPI가 주는 qpcPosition과 같은 기준이라 소리와 화면을 맞출 수 있다.
    internal static class Clock
    {
        public const long Second = 10000000L;

        public static long Now()
        {
            long ts = Stopwatch.GetTimestamp();
            long f = Stopwatch.Frequency;
            return (ts / f) * Second + (ts % f) * Second / f;
        }
    }

    // 진단 로그: 환경 변수 INSERTCAPTURE_LOG에 파일 경로를 넣으면 녹화 과정을 기록한다(문제 신고용)
    internal static class DebugLog
    {
        private static readonly string path = Environment.GetEnvironmentVariable("INSERTCAPTURE_LOG");
        private static readonly object sync = new object();

        public static bool Enabled { get { return !string.IsNullOrEmpty(path); } }

        public static void Write(string message)
        {
            if (!Enabled) return;
            try
            {
                lock (sync) File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + message + Environment.NewLine);
            }
            catch { }
        }
    }

    // ───────────────────────────── 무엇을 녹화할지 ─────────────────────────────
    // 녹화할 모니터를 고른다. 시각과 창 상태만 받아서 판단한다(자동 테스트용으로 화면과 떼어 놓음).
    //  - "게임할 때만": 게임이 앞에 온 지 1초 뒤 시작. 게임이 아닌 창이 30초 넘게 앞에 있으면 쉰다.
    //    게임은 그대로 보이고 옆 모니터를 쓰는 중이면(디스코드 등) 계속 녹화한다.
    //  - 녹화 중 모니터를 바꾸면 그 앞 구간을 못 이을 수 있어서, 게임이면 1초, 일반 창이면 10초 넘게 머물 때만 바꾼다.
    internal sealed class RecordingTarget
    {
        private const long GameDelay = 1 * Clock.Second;
        private const long WindowDelay = 10 * Clock.Second;
        private const long PauseDelay = 30 * Clock.Second;

        private IntPtr candidate;
        private long candidateSince, lastGame;

        public IntPtr Monitor { get; private set; } // Zero: 쉬는 중

        // front: 앞에 있는 창의 모니터. 녹화할 모니터가 바뀌었으면 true
        public bool Update(long now, bool onlyGames, IntPtr front, bool frontIsGame, bool gameStillVisible)
        {
            IntPtr before = Monitor;
            if (onlyGames)
            {
                if (frontIsGame || (Monitor != IntPtr.Zero && gameStillVisible)) lastGame = now;
                else if (Monitor != IntPtr.Zero && now - lastGame >= PauseDelay) Monitor = IntPtr.Zero;
                if (!frontIsGame)
                {
                    candidate = IntPtr.Zero;
                    return Monitor != before;
                }
            }

            if (front == Monitor) candidate = IntPtr.Zero;
            else
            {
                if (candidate != front) { candidate = front; candidateSince = now; }
                long delay = Monitor == IntPtr.Zero ? (onlyGames ? GameDelay : 0) : frontIsGame ? GameDelay : WindowDelay;
                if (now - candidateSince >= delay) { Monitor = front; candidate = IntPtr.Zero; }
            }
            return Monitor != before;
        }
    }

    // GPU 방식이 실패했을 때 언제 다시 시도할지. 드라이버 재시작 같은 일시적인 오류로 계속 무거운 방식에 머물지 않게 한다.
    // 첫 실패는 바로 다시, 그 뒤로는 1분, 2분, 4분… 최대 30분. 1분 넘게 잘 돌았으면 처음부터 다시 센다.
    internal sealed class GpuBackoff
    {
        private const long Healthy = 60 * Clock.Second;
        private int failures;
        private long startedAt, blockedUntil;

        public bool Allowed(long now) { return now >= blockedUntil; }

        public void Started(long now) { startedAt = now; }

        public void Failed(long now)
        {
            if (startedAt != 0 && now - startedAt >= Healthy) failures = 0;
            startedAt = 0;
            failures++;
            int minutes = failures == 1 ? 0 : Math.Min(30, 1 << Math.Min(failures - 2, 5));
            blockedUntil = now + minutes * 60 * Clock.Second;
        }
    }

    // 저장할 하이라이트. 녹화 버퍼와 떨어져 있어서 녹화가 끝난 뒤에도, 여러 번이라도 쓸 수 있다
    internal sealed class HighlightClip
    {
        public List<Packet> Packets;
        public long End;
        public short[] Pcm; // 소리를 녹음하지 않으면 null

        public double Seconds { get { return (End - Packets[0].Time) / (double)Clock.Second; } }
        public void Write(string path) { HighlightMuxer.Write(Packets, End, Pcm, path); }
    }

    // ───────────────────────────── 녹화기 ─────────────────────────────
    internal sealed class HighlightRecorder : IDisposable
    {
        public const long KeepLength = 45 * Clock.Second; // 직전 30초 + 이후 5초 + 키프레임 간격 + 여유

        public readonly int Fps;
        public readonly bool RecordAudio;
        public readonly bool FullResolution;

        private readonly PacketBuffer video = new PacketBuffer();
        private readonly AudioRing audio = new AudioRing();
        private readonly ManualResetEvent stopSignal = new ManualResetEvent(false);
        private readonly ManualResetEvent videoDone = new ManualResetEvent(false);
        private AudioLoopback audioCapture;
        private Thread videoThread;
        private volatile bool stopping;
        private volatile bool paused;
        private volatile bool displayChanged;
        private volatile bool onlyGames;
        private volatile string[] games = new string[0];
        private volatile string status = "시작하는 중…";

        public HighlightRecorder(int fps, bool recordAudio, bool fullResolution)
        {
            FullResolution = fullResolution;
            Fps = fps == 60 ? 60 : 30;
            RecordAudio = recordAudio;
        }

        public string Status
        {
            get
            {
                string s = status;
                if (RecordAudio && audioCapture != null && !paused) s += " · " + audioCapture.Status;
                return s;
            }
        }

        // 녹화 대상. 녹화 중에 바꿔도 된다. names: 창 모드로 해도 게임으로 볼 프로그램 이름(확장자 없이)
        public void SetTargets(bool onlyWhenGaming, string[] names)
        {
            games = names;
            onlyGames = onlyWhenGaming;
        }

        // 해상도·HDR·회전이 바뀌었을 때. GPU 방식을 못 쓰던 모니터도 다시 확인한다
        public void DisplayChanged() { displayChanged = true; }

        // 쉬는 중이고, 저장할 만한 최근 영상도 없는지
        public bool NothingToSave
        {
            get { return paused && video.End < Clock.Now() - 30 * Clock.Second; }
        }

        public void Start()
        {
            if (RecordAudio)
            {
                audioCapture = new AudioLoopback(audio);
                audioCapture.Paused = true; // 화면 녹화가 시작되면 켠다
                audioCapture.Start();
            }

            videoThread = new Thread(VideoLoop);
            videoThread.IsBackground = true;
            videoThread.Name = "Highlight video";
            videoThread.Priority = ThreadPriority.AboveNormal; // 게임이 CPU를 다 써도 프레임을 놓치지 않게
            videoThread.SetApartmentState(ApartmentState.MTA);
            videoThread.Start();
        }

        // 녹화를 멈춘다. 이미 녹화한 내용은 남아 있어서, 저장하던 하이라이트는 여기까지의 영상으로 마무리된다.
        public void Dispose()
        {
            stopping = true;
            stopSignal.Set();
            if (audioCapture != null) audioCapture.Dispose();
            if (videoThread != null) videoThread.Join(5000);
        }

        // 단축키를 누른 시각(trigger) 기준 [trigger - before, trigger + after]를 모은다. after만큼 기다리므로 백그라운드에서 부를 것.
        public HighlightClip Collect(long trigger, long before, long after)
        {
            long end = trigger + after;
            long wait = end - Clock.Now();
            if (wait > 0) stopSignal.WaitOne((int)(wait / 10000) + 1);

            // 마지막 프레임이 인코더에서 나올 때까지 잠깐 더
            long giveUp = Clock.Now() + 3 * Clock.Second;
            while (!stopping && !paused && video.End < end && Clock.Now() < giveUp) Thread.Sleep(20);
            if (stopping) videoDone.WaitOne(3000);

            List<Packet> clip = PacketBuffer.Choose(video.Snapshot(), trigger - before, end);
            if (clip.Count == 0) throw new InvalidOperationException("녹화된 영상이 없습니다. " + status);

            long clipStart = clip[0].Time;
            Packet last = clip[clip.Count - 1];
            long clipEnd = Math.Min(end, last.Time + last.Duration);
            DebugLog.Write("highlight: " + clip.Count + " frames, " + Rel(clipStart, trigger) + "s to " + Rel(clipEnd, trigger) + "s, " + last.Format.Width + "x" + last.Format.Height);
            HighlightClip result = new HighlightClip();
            result.Packets = clip;
            result.End = clipEnd;
            result.Pcm = RecordAudio ? audio.Extract(clipStart, clipEnd) : null;
            return result;
        }

        private static string Rel(long t, long trigger)
        {
            return ((t - trigger) / (double)Clock.Second).ToString("+0.00;-0.00");
        }

        private void VideoLoop()
        {
            try
            {
                int hr = MF.MFStartup(MF.Version, 0);
                if (hr < 0)
                {
                    status = "Media Foundation을 쓸 수 없습니다 (0x" + hr.ToString("X8") + ")";
                    return;
                }
                try { Record(); }
                finally { MF.MFShutdown(); }
            }
            catch (Exception ex)
            {
                status = "녹화 오류: " + ex.Message.Trim();
                DebugLog.Write("video thread stopped: " + ex);
            }
            finally { videoDone.Set(); }
        }

        private void Record()
        {
            long frameTicks = Clock.Second / Fps;
            RecordingTarget target = new RecordingTarget();
            GpuBackoff gpu = new GpuBackoff();
            IFrameSource source = null;
            StreamEncoder encoder = null;
            IMFMediaBuffer lastBuffer = null;
            IntPtr gameWindow = IntPtr.Zero;
            long lastCheck = 0, lostSince = 0, lastCollect = Clock.Now();
            long nextTick = Clock.Now();
            bool fineTimer = false;

            while (!stopping)
            {
                long now = Clock.Now();
                try
                {
                    if (lastCheck == 0 || now - lastCheck >= Clock.Second / 2)
                    {
                        lastCheck = now;
                        bool changed = UpdateTarget(target, now, ref gameWindow);
                        bool retryGpu = source != null && source.DeviceManager == null && (displayChanged || (source.RetryGpu && gpu.Allowed(now)));
                        displayChanged = false;
                        if (changed || retryGpu)
                        {
                            DebugLog.Write(retryGpu ? "trying GPU capture again" : target.Monitor == IntPtr.Zero ? "paused: no game" : "target monitor changed");
                            Close(ref encoder, ref source, ref lastBuffer, true);
                        }
                        video.Trim(now - KeepLength);
                        if (now - lastCollect > 30 * Clock.Second)
                        {
                            // 버린 영상은 큰 배열이라 그냥 두면 한참 뒤에야 회수되어 메모리가 수백 MB까지 는다
                            lastCollect = now;
                            GC.Collect(2, GCCollectionMode.Forced, false);
                        }
                    }

                    bool idle = target.Monitor == IntPtr.Zero;
                    paused = idle;
                    if (audioCapture != null) audioCapture.Paused = idle;
                    if (fineTimer == idle) // 쉬는 동안에는 Windows 타이머도 원래대로 돌려 놓는다
                    {
                        fineTimer = !idle;
                        if (fineTimer) Native.timeBeginPeriod(1); else Native.timeEndPeriod(1);
                    }
                    if (idle)
                    {
                        status = "대기 중 · 게임을 하면 녹화를 시작합니다";
                        stopSignal.WaitOne(500);
                        nextTick = Clock.Now();
                        continue;
                    }

                    if (source == null)
                    {
                        bool allowGpu = gpu.Allowed(now);
                        bool allowGdi = lostSince != 0 && now - lostSince > 10 * Clock.Second;
                        source = FrameSources.Create(target.Monitor, FullResolution ? 0 : 1080, Fps, allowGpu, allowGdi);
                        lostSince = 0;
                        if (source.DeviceManager != null) gpu.Started(now);
                        else if (source.RetryGpu && allowGpu) gpu.Failed(now);
                        DebugLog.Write("capture source: " + source.Kind + " " + source.Width + "x" + source.Height);
                    }
                    if (encoder == null)
                    {
                        encoder = new StreamEncoder(source, Fps, video);
                        status = "녹화 중 · " + source.Width + "×" + source.Height + " · " + Fps + "fps · " + source.Kind;
                        nextTick = Clock.Now();
                    }

                    bool fresh = source.Acquire();
                    if (fresh || lastBuffer == null)
                    {
                        IMFMediaBuffer buffer = NewFrameBuffer(source, source.HasFrame);
                        ReleaseCom(ref lastBuffer);
                        lastBuffer = buffer;
                    }
                    encoder.Write(lastBuffer, nextTick, frameTicks);
                }
                catch (DuplicationLostException)
                {
                    // 해상도 전환, 잠금 화면, 관리자 승인 창 등. 곧 다시 연결된다
                    status = "화면 캡처 다시 연결 중";
                    if (lostSince == 0) { lostSince = now; DebugLog.Write("screen capture lost"); }
                    Close(ref encoder, ref source, ref lastBuffer, true);
                    stopSignal.WaitOne(now - lostSince < Clock.Second ? 50 : 1000);
                    continue;
                }
                catch (Exception ex)
                {
                    status = "녹화 오류: " + ex.Message.Trim();
                    DebugLog.Write("video loop error: " + ex.GetType().Name + " " + ex.Message.Trim());
                    bool gpuPath = source != null && source.DeviceManager != null;
                    if (gpuPath) gpu.Failed(now);
                    Close(ref encoder, ref source, ref lastBuffer, false);
                    stopSignal.WaitOne(gpuPath ? 200 : 1500);
                    continue;
                }

                // 프레임 간격 맞추기
                nextTick += frameTicks;
                long waitTicks = nextTick - Clock.Now();
                if (waitTicks > 0) Thread.Sleep((int)(waitTicks / 10000));
                else if (waitTicks < -3 * frameTicks) nextTick = Clock.Now(); // 많이 밀리면 다시 맞춤
            }

            Close(ref encoder, ref source, ref lastBuffer, true);
            if (fineTimer) Native.timeEndPeriod(1);
        }

        private bool UpdateTarget(RecordingTarget target, long now, ref IntPtr gameWindow)
        {
            IntPtr front = Native.GetForegroundWindow();
            IntPtr monitor = Native.MonitorFromWindow(front, 2 /* NEAREST */);
            bool isGame = GameWindow.IsGame(front, monitor, games);
            if (isGame) gameWindow = front;
            bool stillVisible = !isGame && gameWindow != IntPtr.Zero && monitor != target.Monitor
                && Native.IsWindowVisible(gameWindow) && !Native.IsIconic(gameWindow)
                && Native.MonitorFromWindow(gameWindow, 2) == target.Monitor;
            return target.Update(now, onlyGames, monitor, isGame, stillVisible);
        }

        private static IMFMediaBuffer NewFrameBuffer(IFrameSource source, bool hasImage)
        {
            if (source.DeviceManager != null) return source.NewGpuBuffer();

            int length = source.Width * source.Height * 4;
            IMFMediaBuffer buffer;
            MF.Check(MF.MFCreateMemoryBuffer(length, out buffer));
            try
            {
                IntPtr p;
                int max, cur;
                MF.Check(buffer.Lock(out p, out max, out cur));
                try
                {
                    if (hasImage) source.CopyTo(p);
                    else Native.ZeroMemory(p, new UIntPtr((uint)length)); // 아직 화면을 못 받았으면 검은 화면
                }
                finally { buffer.Unlock(); }
                MF.Check(buffer.SetCurrentLength(length));
                return buffer;
            }
            catch
            {
                ReleaseCom(ref buffer);
                throw;
            }
        }

        // graceful: 인코더 안에 남은 프레임까지 받아 내고 닫는다. 오류가 났을 때는 응답이 없을 수 있어 바로 닫는다.
        private static void Close(ref StreamEncoder encoder, ref IFrameSource source, ref IMFMediaBuffer lastBuffer, bool graceful)
        {
            if (encoder != null)
            {
                try { if (graceful) encoder.Finish(); else encoder.Dispose(); }
                catch (Exception ex) { DebugLog.Write("encoder close: " + ex.Message.Trim()); }
                encoder = null;
            }
            ReleaseCom(ref lastBuffer);
            if (source != null)
            {
                try { source.Dispose(); } catch { }
                source = null;
            }
        }

        internal static void ReleaseComObject(object obj)
        {
            if (obj != null) Marshal.ReleaseComObject(obj);
        }

        internal static void ReleaseCom<T>(ref T obj) where T : class
        {
            if (obj != null) { try { Marshal.ReleaseComObject(obj); } catch { } obj = null; }
        }
    }

    // ───────────────────────────── 게임 창 판정 ─────────────────────────────
    internal static class GameWindow
    {
        // 전체 화면(테두리 없는 창 포함)이거나 사용자가 등록한 프로그램이면 게임으로 본다
        public static bool IsGame(IntPtr hwnd, IntPtr monitor, string[] registered)
        {
            if (hwnd == IntPtr.Zero || ScreenGrabber.IsShellWindow(hwnd)) return false;
            if (IsFullscreen(hwnd, monitor)) return true;
            if (registered.Length == 0) return false;
            uint pid;
            Native.GetWindowThreadProcessId(hwnd, out pid);
            return IsRegistered(Elevation.ProcessName(pid), registered);
        }

        public static bool IsRegistered(string process, string[] registered)
        {
            foreach (string name in registered) if (string.Equals(name, process, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool IsFullscreen(IntPtr hwnd, IntPtr monitor)
        {
            Native.RECT r;
            if (!Native.GetWindowRect(hwnd, out r)) return false;
            Native.MONITORINFO mi = new Native.MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
            if (!Native.GetMonitorInfo(monitor, ref mi)) return false;
            if (r.Left > mi.Left || r.Top > mi.Top || r.Right < mi.Right || r.Bottom < mi.Bottom) return false;
            // 작업 표시줄이 없는 모니터에서 최대화한 일반 창(브라우저 등)도 모니터를 꽉 채운다
            const int caption = 0x00C00000;
            return !(Native.IsZoomed(hwnd) && (Native.GetWindowLong(hwnd, -16 /* GWL_STYLE */) & caption) == caption);
        }
    }
}
