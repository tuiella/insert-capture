// 하이라이트 소리: 스피커로 나가는 소리를 WASAPI 루프백으로 받아 메모리에 보관한다.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace InsertCapture
{
    // ───────────────────────────── 소리 보관 ─────────────────────────────
    // 48kHz 16비트 스테레오 PCM을 받은 시각과 함께 보관한다. 소리가 없던 구간은 꺼낼 때 무음으로 채운다.
    internal sealed class AudioRing
    {
        public const int Rate = 48000;
        private const long KeepFrames = HighlightRecorder.KeepLength / Clock.Second * Rate;
        private const int MaxDrift = Rate / 100;       // 시각이 이만큼(10ms)까지 어긋나면 이어지는 소리로 본다
        private const int CorrectDrift = Rate / 2000;  // 0.5ms 넘게 벌어지면 조금씩 맞춘다

        private sealed class Chunk
        {
            public long Start;   // 48kHz 프레임 번호
            public short[] Data; // 좌우 번갈아
            public long End { get { return Start + Data.Length / 2; } }
        }

        private readonly List<Chunk> chunks = new List<Chunk>();
        private readonly object sync = new object();

        // 이어지는 소리 조각은 앞 조각 바로 뒤에 붙인다. 받은 시각은 조각마다 조금씩 흔들려서 그대로 쓰면
        // 이음새마다 한 샘플씩 비거나 겹쳐 잡음이 된다. 장치 시계와 벌어진 만큼은 한 샘플씩 늘이거나 줄여 따라간다.
        public void Add(long start, short[] data)
        {
            if (data.Length < 2) return;
            Chunk c = new Chunk();
            c.Start = ToFrame(start);
            c.Data = data;
            lock (sync)
            {
                if (chunks.Count > 0)
                {
                    long next = chunks[chunks.Count - 1].End;
                    long drift = c.Start - next;
                    if (Math.Abs(drift) <= MaxDrift)
                    {
                        if (Math.Abs(drift) >= CorrectDrift && data.Length >= 200) c.Data = Stretch(data, data.Length / 2 + Math.Sign(drift));
                        c.Start = next;
                    }
                }
                chunks.Add(c);

                int old = 0;
                while (old < chunks.Count && chunks[old].End < c.End - KeepFrames) old++;
                if (old > 0) chunks.RemoveRange(0, old);
            }
        }

        public void Trim(long before)
        {
            long frame = ToFrame(before);
            lock (sync) chunks.RemoveAll(delegate(Chunk c) { return c.End < frame; });
        }

        public short[] Extract(long from, long to)
        {
            int frames = (int)((to - from) * Rate / Clock.Second);
            if (frames <= 0) return new short[0];
            short[] result = new short[frames * 2];
            long origin = ToFrame(from);
            lock (sync)
            {
                foreach (Chunk c in chunks)
                {
                    long offset = c.Start - origin;
                    long srcStart = Math.Max(0, -offset);
                    long dstStart = Math.Max(0, offset);
                    long count = Math.Min(c.Data.Length / 2 - srcStart, frames - dstStart);
                    if (count > 0)
                        Array.Copy(c.Data, srcStart * 2, result, dstStart * 2, count * 2);
                }
            }
            return result;
        }

        private static long ToFrame(long time)
        {
            return time / Clock.Second * Rate + (time % Clock.Second * Rate + Clock.Second / 2) / Clock.Second;
        }

        // 길이를 frames로 바꾼다(한두 샘플 차이라 들리지 않는다)
        private static short[] Stretch(short[] data, int frames)
        {
            int old = data.Length / 2;
            short[] result = new short[frames * 2];
            for (int i = 0; i < frames; i++)
            {
                double pos = (double)i * (old - 1) / (frames - 1);
                int a = (int)pos, b = Math.Min(a + 1, old - 1);
                double t = pos - a;
                for (int ch = 0; ch < 2; ch++)
                    result[i * 2 + ch] = (short)Math.Round(data[a * 2 + ch] + (data[b * 2 + ch] - data[a * 2 + ch]) * t);
            }
            return result;
        }
    }

    // ───────────────────────────── 소리 녹음 ─────────────────────────────
    // Windows 10 2004부터는 이 프로그램이 내는 소리(찰칵, 삑)를 빼고 녹음한다. 그보다 오래된 Windows에서는 전체를 녹음한다.
    internal sealed class AudioLoopback : IDisposable
    {
        private static readonly Guid ClsidEnumerator = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        private static readonly Guid IidAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        private static readonly Guid IidCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
        private static readonly Guid SubtypeFloat = new Guid("00000003-0000-0010-8000-00aa00389b71");

        private readonly AudioRing ring;
        private Thread thread;
        private bool excludeSelf = true;
        private volatile bool stopping;
        private volatile bool paused;
        private volatile string status = "소리 준비 중";

        public AudioLoopback(AudioRing ring)
        {
            this.ring = ring;
        }

        public string Status { get { return status; } }
        internal bool ExcludesSelf { get { return excludeSelf; } }

        // 녹화를 쉬는 동안에는 소리도 받지 않는다
        public bool Paused { set { paused = value; } }

        public void Start()
        {
            thread = new Thread(Run);
            thread.IsBackground = true;
            thread.Name = "Highlight audio";
            thread.Priority = ThreadPriority.AboveNormal;
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void Dispose()
        {
            stopping = true;
            if (thread != null) thread.Join(2000);
        }

        private void Run()
        {
            while (!stopping)
            {
                if (paused) { Thread.Sleep(50); continue; }
                bool wasExcluding = excludeSelf;
                try { CaptureUntilDeviceChanges(); }
                catch (Exception ex)
                {
                    DebugLog.Write("audio (exclude self=" + wasExcluding + "): " + ex.Message.Trim());
                    status = "소리 녹음 안 됨 (" + ex.Message.Trim() + ")";
                }
                if (wasExcluding != excludeSelf) continue; // 전체 녹음 방식으로 바로 다시 시도
                for (int i = 0; i < 20 && !stopping && !paused; i++) Thread.Sleep(50);
            }
        }

        private void CaptureUntilDeviceChanges()
        {
            IMMDeviceEnumerator enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidEnumerator));
            IMMDevice device = null;
            IAudioClient client = null;
            IAudioCaptureClient capture = null;
            IntPtr fmt = IntPtr.Zero;
            try
            {
                MF.Check(enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 0 /* eConsole */, out device));
                string deviceId;
                MF.Check(device.GetId(out deviceId));

                object o;
                if (excludeSelf)
                {
                    try
                    {
                        client = ProcessLoopback.ActivateExcluding(Process.GetCurrentProcess().Id);
                        fmt = ProcessLoopback.PcmFormat(AudioRing.Rate);
                        MF.Check(client.Initialize(0 /* SHARED */, 0x00020000 /* LOOPBACK */, Clock.Second, 0, fmt, IntPtr.Zero));
                    }
                    catch
                    {
                        excludeSelf = false;
                        throw;
                    }
                }
                else
                {
                    Guid iid = IidAudioClient;
                    MF.Check(device.Activate(ref iid, 0x17 /* CLSCTX_ALL */, IntPtr.Zero, out o));
                    client = (IAudioClient)o;
                    MF.Check(client.GetMixFormat(out fmt));
                    MF.Check(client.Initialize(0 /* SHARED */, 0x00020000 /* LOOPBACK */, Clock.Second, 0, fmt, IntPtr.Zero));
                }

                int tag = Marshal.ReadInt16(fmt, 0) & 0xFFFF;
                int channels = Marshal.ReadInt16(fmt, 2);
                int rate = Marshal.ReadInt32(fmt, 4);
                int bits = Marshal.ReadInt16(fmt, 14);
                bool isFloat = tag == 3;
                if (tag == 0xFFFE)
                {
                    byte[] sub = new byte[16];
                    Marshal.Copy(new IntPtr(fmt.ToInt64() + 24), sub, 0, 16);
                    isFloat = new Guid(sub) == SubtypeFloat;
                }

                Guid iidCapture = IidCaptureClient;
                MF.Check(client.GetService(ref iidCapture, out o));
                capture = (IAudioCaptureClient)o;
                MF.Check(client.Start());
                status = "소리 녹음 중";

                long lastDeviceCheck = Clock.Now();
                long nextExpected = 0;
                while (!stopping && !paused)
                {
                    Thread.Sleep(10);
                    int packet;
                    MF.Check(capture.GetNextPacketSize(out packet));
                    while (packet > 0)
                    {
                        IntPtr data;
                        int frames, flags;
                        long devicePos, qpc;
                        MF.Check(capture.GetBuffer(out data, out frames, out flags, out devicePos, out qpc));
                        try
                        {
                            if (frames > 0)
                            {
                                long start = (flags & 0x4) != 0 && nextExpected != 0 ? nextExpected : qpc; // 0x4: 시각 오류
                                short[] pcm = (flags & 0x2) != 0 // 0x2: 무음
                                    ? new short[(int)((long)frames * AudioRing.Rate / rate) * 2]
                                    : Convert(data, frames, channels, bits, isFloat, rate);
                                ring.Add(start, pcm);
                                nextExpected = start + (long)frames * Clock.Second / rate;
                            }
                        }
                        finally { capture.ReleaseBuffer(frames); }
                        MF.Check(capture.GetNextPacketSize(out packet));
                    }

                    // 기본 출력 장치가 바뀌면(헤드셋 연결 등) 새 장치로 다시 연결
                    if (Clock.Now() - lastDeviceCheck > 2 * Clock.Second)
                    {
                        lastDeviceCheck = Clock.Now();
                        IMMDevice current;
                        if (enumerator.GetDefaultAudioEndpoint(0, 0, out current) >= 0)
                        {
                            string id;
                            current.GetId(out id);
                            Marshal.ReleaseComObject(current);
                            if (id != deviceId) return;
                        }
                    }
                }
            }
            finally
            {
                if (fmt != IntPtr.Zero) Marshal.FreeCoTaskMem(fmt);
                if (client != null) { try { client.Stop(); } catch { } }
                HighlightRecorder.ReleaseCom(ref capture);
                HighlightRecorder.ReleaseCom(ref client);
                HighlightRecorder.ReleaseCom(ref device);
                HighlightRecorder.ReleaseCom(ref enumerator);
            }
        }

        // 장치 형식(보통 32비트 float, 채널 수 다양) → 48kHz 16비트 스테레오
        internal static short[] Convert(IntPtr data, int frames, int channels, int bits, bool isFloat, int rate)
        {
            int bytesPerSample = bits / 8;
            float[] left = new float[frames];
            float[] right = new float[frames];
            byte[] raw = new byte[frames * channels * bytesPerSample];
            Marshal.Copy(data, raw, 0, raw.Length);
            for (int i = 0; i < frames; i++)
            {
                int baseIndex = i * channels * bytesPerSample;
                float l = Sample(raw, baseIndex, bytesPerSample, isFloat);
                float r = channels > 1 ? Sample(raw, baseIndex + bytesPerSample, bytesPerSample, isFloat) : l;
                if (channels > 2) // 가운데 채널(대사)은 양쪽에 섞는다
                {
                    float c = Sample(raw, baseIndex + 2 * bytesPerSample, bytesPerSample, isFloat) * 0.7f;
                    l += c;
                    r += c;
                }
                left[i] = l;
                right[i] = r;
            }
            return Resample(left, right, rate);
        }

        private static float Sample(byte[] raw, int i, int bytes, bool isFloat)
        {
            if (isFloat && bytes == 4) return BitConverter.ToSingle(raw, i);
            if (bytes == 2) return BitConverter.ToInt16(raw, i) / 32768f;
            if (bytes == 3) return ((raw[i] << 8 | raw[i + 1] << 16 | raw[i + 2] << 24) >> 8) / 8388608f;
            if (bytes == 4) return BitConverter.ToInt32(raw, i) / 2147483648f;
            return 0f;
        }

        internal static short[] Resample(float[] left, float[] right, int rate)
        {
            int inFrames = left.Length;
            int outFrames = rate == AudioRing.Rate ? inFrames : (int)((long)inFrames * AudioRing.Rate / rate);
            short[] result = new short[outFrames * 2];
            for (int i = 0; i < outFrames; i++)
            {
                float l, r;
                if (rate == AudioRing.Rate)
                {
                    l = left[i];
                    r = right[i];
                }
                else
                {
                    double pos = (double)i * rate / AudioRing.Rate;
                    int a = (int)pos;
                    int b = Math.Min(a + 1, inFrames - 1);
                    float t = (float)(pos - a);
                    l = left[a] + (left[b] - left[a]) * t;
                    r = right[a] + (right[b] - right[a]) * t;
                }
                result[i * 2] = ToShort(l);
                result[i * 2 + 1] = ToShort(r);
            }
            return result;
        }

        private static short ToShort(float v)
        {
            if (v > 1f) v = 1f;
            if (v < -1f) v = -1f;
            return (short)(v * 32767f);
        }
    }

    // 특정 프로세스만 빼고(또는 특정 프로세스만) 녹음하는 Windows 10 2004 이상의 기능
    internal static class ProcessLoopback
    {
        [DllImport("mmdevapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int ActivateAudioInterfaceAsync(string devicePath, ref Guid riid, IntPtr activationParams,
            IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation operation);

        private sealed class Handler : IActivateAudioInterfaceCompletionHandler, IAgileObject
        {
            public readonly ManualResetEvent Done = new ManualResetEvent(false);
            int IActivateAudioInterfaceCompletionHandler.ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
            {
                Done.Set();
                return 0;
            }
        }

        public static IAudioClient ActivateExcluding(int processId)
        {
            IntPtr args = Marshal.AllocCoTaskMem(12);  // AUDIOCLIENT_ACTIVATION_PARAMS
            IntPtr prop = Marshal.AllocCoTaskMem(24);  // PROPVARIANT(VT_BLOB)
            IActivateAudioInterfaceAsyncOperation operation = null;
            Handler handler = new Handler();
            try
            {
                Marshal.WriteInt32(args, 0, 1);         // PROCESS_LOOPBACK
                Marshal.WriteInt32(args, 4, processId);
                Marshal.WriteInt32(args, 8, 1);         // EXCLUDE_TARGET_PROCESS_TREE
                for (int i = 0; i < 24; i += 4) Marshal.WriteInt32(prop, i, 0);
                Marshal.WriteInt16(prop, 0, 65);        // VT_BLOB
                Marshal.WriteInt32(prop, 8, 12);
                Marshal.WriteIntPtr(prop, 8 + IntPtr.Size, args);

                Guid iid = typeof(IAudioClient).GUID;
                MF.Check(ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref iid, prop, handler, out operation));
                if (!handler.Done.WaitOne(5000)) throw new TimeoutException("소리 장치가 응답하지 않습니다.");
                int hr;
                object client;
                MF.Check(operation.GetActivateResult(out hr, out client));
                MF.Check(hr);
                return (IAudioClient)client;
            }
            finally
            {
                HighlightRecorder.ReleaseCom(ref operation);
                Marshal.FreeCoTaskMem(prop);
                Marshal.FreeCoTaskMem(args);
            }
        }

        // 16비트 스테레오 PCM WAVEFORMATEX (다 쓰면 FreeCoTaskMem)
        public static IntPtr PcmFormat(int rate)
        {
            IntPtr f = Marshal.AllocCoTaskMem(18);
            Marshal.WriteInt16(f, 0, 1);
            Marshal.WriteInt16(f, 2, 2);
            Marshal.WriteInt32(f, 4, rate);
            Marshal.WriteInt32(f, 8, rate * 4);
            Marshal.WriteInt16(f, 12, 4);
            Marshal.WriteInt16(f, 14, 16);
            Marshal.WriteInt16(f, 16, 0);
            return f;
        }
    }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object instance);
    }

    // 어느 스레드에서 불러도 된다는 표시. 완료 콜백에 필요하다
    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAgileObject
    {
    }
}
