// 하이라이트 영상 압축과 보관, MP4 만들기
//
//  StreamEncoder   인코더 하나를 녹화하는 동안 계속 열어 둔다. 조각마다 새로 열면 Windows 핸들이 조금씩 샌다.
//  PacketBuffer    압축된 영상을 최근 45초만 메모리에 둔다. 디스크에는 아무것도 쓰지 않는다.
//  HighlightMuxer  필요한 구간을 다시 인코딩하지 않고 소리와 함께 MP4로 옮긴다.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace InsertCapture
{
    // 이어 붙일 수 있는지 판단하는 데 쓰는 영상 정보. Header는 H.264 SPS·PPS(시작 코드 포함)
    internal sealed class VideoFormat
    {
        public int Width, Height, Fps;
        public byte[] Header = new byte[0];

        public bool CanJoin(VideoFormat other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (Width != other.Width || Height != other.Height || Fps != other.Fps || Header.Length != other.Header.Length) return false;
            for (int i = 0; i < Header.Length; i++) if (Header[i] != other.Header[i]) return false;
            return true;
        }
    }

    // 압축된 프레임 하나
    internal sealed class Packet
    {
        public long Time; // 절대 시각(Clock)
        public long Duration;
        public bool Key;  // 여기서부터 재생을 시작할 수 있는 프레임
        public byte[] Data;
        public VideoFormat Format;
    }

    // ───────────────────────────── 압축된 영상 보관 ─────────────────────────────
    internal sealed class PacketBuffer
    {
        private readonly List<Packet> packets = new List<Packet>();
        private readonly object sync = new object();

        public void Add(Packet p)
        {
            lock (sync) packets.Add(p);
        }

        // 저장은 이 복사본으로 한다. 그 뒤에 버퍼에서 지워져도 복사본의 데이터는 남는다.
        public List<Packet> Snapshot()
        {
            lock (sync) return new List<Packet>(packets);
        }

        // 가지고 있는 영상의 끝 시각(없으면 0)
        public long End
        {
            get { lock (sync) return packets.Count == 0 ? 0 : packets[packets.Count - 1].Time + packets[packets.Count - 1].Duration; }
        }

        // before 이후를 재생하는 데 필요 없는 앞부분을 버린다. 키프레임 단위로만 버릴 수 있다.
        public void Trim(long before)
        {
            lock (sync)
            {
                if (packets.Count == 0) return;
                Packet last = packets[packets.Count - 1];
                if (last.Time + last.Duration < before) { packets.Clear(); packets.TrimExcess(); return; }
                int cut = 0;
                for (int i = 0; i < packets.Count && packets[i].Time <= before; i++) if (packets[i].Key) cut = i;
                if (cut > 0) packets.RemoveRange(0, cut);
            }
        }

        // [from, to]를 덮는 프레임들. 시작은 키프레임이라야 해서 원하는 시점보다 최대 키프레임 간격만큼 이르다.
        // 해상도 등이 달라 이어 붙일 수 없는 곳이 있으면 그 뒤만 쓴다. 잠깐 끊긴 곳은 넘어가서 이어 붙인다.
        public static List<Packet> Choose(List<Packet> all, long from, long to)
        {
            int end = all.Count;
            while (end > 0 && all[end - 1].Time >= to) end--;
            if (end == 0) return new List<Packet>();

            int low = end - 1;
            while (low > 0 && all[low - 1].Format.CanJoin(all[end - 1].Format)) low--;

            int start = -1;
            for (int i = low; i < end; i++)
                if (all[i].Key && (start < 0 || all[i].Time <= from)) start = i;
            if (start < 0) return new List<Packet>();

            // 고른 부분이 원하는 구간 전에 끊겼으면 다음 키프레임부터
            int next = start + 1;
            while (next < end && !all[next].Key) next++;
            if (all[next - 1].Time + all[next - 1].Duration <= from)
            {
                if (next >= end) return new List<Packet>();
                start = next;
            }
            return all.GetRange(start, end - start);
        }
    }

    // ───────────────────────────── H.264 바이트 읽기 ─────────────────────────────
    internal static class H264
    {
        // 시작 코드(00 00 01)로 나뉜 NAL 단위를 훑어 키프레임(IDR)인지, SPS·PPS가 들어 있는지 본다
        public static bool Inspect(byte[] data, out byte[] header)
        {
            bool key = false;
            List<byte> found = new List<byte>();
            int pos = FindStart(data, 0);
            while (pos >= 0)
            {
                int body = pos + 3;
                if (body >= data.Length) break;
                int type = data[body] & 0x1F;
                if (type == 1 || type == 5) { key = type == 5; break; } // 그림 데이터. 그 뒤는 볼 필요 없다
                int next = FindStart(data, body);
                if (type == 7 || type == 8)
                {
                    int stop = next < 0 ? data.Length : next;
                    while (stop > body && data[stop - 1] == 0) stop--; // 다음 시작 코드 앞의 0
                    found.AddRange(new byte[] { 0, 0, 0, 1 });
                    for (int i = body; i < stop; i++) found.Add(data[i]);
                }
                pos = next;
            }
            header = found.ToArray();
            return key;
        }

        private static int FindStart(byte[] d, int from)
        {
            for (int i = from; i + 2 < d.Length; i++) if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1) return i;
            return -1;
        }
    }

    // ───────────────────────────── 인코더 ─────────────────────────────
    // Sink Writer(하드웨어 인코더 우선)로 압축하고, 결과를 파일 대신 콜백으로 받아 PacketBuffer에 넣는다.
    internal sealed class StreamEncoder : IMFSampleGrabberSinkCallback, IMFClockStateSink, IDisposable
    {
        public const int KeyFrameSeconds = 2;

        public readonly int Width, Height;

        private long start; // 첫 프레임 시각
        private readonly PacketBuffer output;
        private readonly VideoFormat format = new VideoFormat();
        private IMFActivate activate;
        private IMFMediaSink sink;
        private IMFSinkWriter writer;
        private int written, sinceOutput;       // sinceOutput: 결과 없이 넣기만 한 프레임 수
        private long lastKey;
        private volatile bool closed;
        private volatile bool waitingForKey = true;

        public StreamEncoder(IFrameSource source, int fps, PacketBuffer output)
        {
            this.output = output;
            Width = format.Width = source.Width;
            Height = format.Height = source.Height;
            format.Fps = fps;

            // 원하는 설정(High 프로필, 가장 빠른 속도)을 받지 않는 인코더면 기본 설정으로 연다
            try { Open(source, fps, true); }
            catch (Exception ex)
            {
                DebugLog.Write("encoder rejected preferred settings: " + ex.Message.Trim());
                Close();
                try { Open(source, fps, false); }
                catch { Close(); throw; }
            }
        }

        private void Open(IFrameSource source, int fps, bool preferred)
        {
            bool gpu = source.DeviceManager != null;
            long bitrate = Math.Max(4000000L, Math.Min(50000000L, (long)(Width * (double)Height * fps * 0.12)));
            IMFMediaType target = MF.VideoType(MF.VideoFormat_H264, Width, Height, fps);
            IMFMediaType input = MF.VideoType(gpu ? MF.VideoFormat_NV12 : MF.VideoFormat_RGB32, Width, Height, fps);
            IMFAttributes attrs = null, tuning = null;
            try
            {
                IMFAttributes t = (IMFAttributes)target;
                MF.SetU32(t, MF.MT_AVG_BITRATE, (int)bitrate);
                if (preferred) MF.SetU32(t, MF.MT_MPEG2_PROFILE, 100); // High: 같은 용량에서 화질이 조금 더 좋다
                if (gpu)
                {
                    MF.SetBt709(t);
                    MF.SetBt709((IMFAttributes)input);
                }
                else MF.SetU32((IMFAttributes)input, MF.MT_DEFAULT_STRIDE, Width * 4); // 위→아래 순서

                MF.Check(MF.MFCreateSampleGrabberSinkActivate(target, this, out activate));
                MF.SetU32((IMFAttributes)activate, MF.SAMPLEGRABBERSINK_IGNORE_CLOCK, 1);
                Guid iid = typeof(IMFMediaSink).GUID;
                object o;
                MF.Check(activate.ActivateObject(ref iid, out o));
                sink = (IMFMediaSink)o;

                MF.Check(MF.MFCreateAttributes(out attrs, 2));
                MF.SetU32(attrs, MF.READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1);
                if (gpu) MF.SetUnknown(attrs, MF.SINK_WRITER_D3D_MANAGER, source.DeviceManager);
                MF.Check(MF.MFCreateSinkWriterFromMediaSink(sink, attrs, out writer));

                MF.Check(MF.MFCreateAttributes(out tuning, 3));
                MF.SetU32(tuning, MF.AVEncMPVGOPSize, fps * KeyFrameSeconds);
                MF.SetU32(tuning, MF.AVEncMPVDefaultBPictureCount, 0); // 프레임 순서가 바뀌지 않게
                if (preferred) MF.SetU32(tuning, MF.AVEncCommonQualityVsSpeed, 0);
                MF.Check(writer.SetInputMediaType(0, input, tuning));
                MF.Check(writer.BeginWriting());
            }
            finally
            {
                Marshal.ReleaseComObject(target);
                Marshal.ReleaseComObject(input);
                HighlightRecorder.ReleaseCom(ref attrs);
                HighlightRecorder.ReleaseCom(ref tuning);
            }
        }

        public void Write(IMFMediaBuffer buffer, long tick, long duration)
        {
            if (written == 0) start = tick;
            IMFSample sample;
            MF.Check(MF.MFCreateSample(out sample));
            try
            {
                MF.Check(sample.AddBuffer(buffer));
                MF.Check(sample.SetSampleTime(tick - start));
                MF.Check(sample.SetSampleDuration(duration));
                MF.Check(writer.WriteSample(0, sample));
            }
            finally { Marshal.ReleaseComObject(sample); }

            // 인코더가 오류 없이 멈춰 있거나 키프레임을 안 만들면 저장할 수 없는 영상이 된다. 다시 열도록 알린다
            written++;
            if (Interlocked.Increment(ref sinceOutput) > format.Fps * 3)
                throw new InvalidOperationException("인코더가 응답하지 않습니다.");
            long key = Interlocked.Read(ref lastKey);
            if (tick - (key == 0 ? start : key) > (KeyFrameSeconds * 3 + 1) * Clock.Second)
                throw new InvalidOperationException("인코더가 키프레임을 만들지 않습니다.");
        }

        // 인코더 스레드에서 불린다. 예외가 COM 쪽으로 나가지 않게 결과 코드로 돌려준다.
        int IMFSampleGrabberSinkCallback.OnProcessSample(ref Guid majorType, int flags, long time, long duration, IntPtr data, int size)
        {
            if (closed || size <= 0) return 0;
            try
            {
                Interlocked.Exchange(ref sinceOutput, 0);
                Packet p = new Packet();
                p.Data = new byte[size];
                Marshal.Copy(data, p.Data, 0, size);
                p.Time = start + time;
                p.Duration = duration;
                byte[] header;
                p.Key = H264.Inspect(p.Data, out header);
                if (p.Key)
                {
                    if (waitingForKey)
                    {
                        format.Header = header;
                        waitingForKey = false;
                    }
                    Interlocked.Exchange(ref lastKey, p.Time);
                }
                if (waitingForKey) return 0; // 키프레임 전 프레임은 재생할 수 없다
                p.Format = format;
                output.Add(p);
                return 0;
            }
            catch (Exception ex)
            {
                DebugLog.Write("packet lost: " + ex.Message);
                return unchecked((int)0x80004005);
            }
        }

        // 넣은 프레임이 모두 나올 때까지 기다렸다가 닫는다(정상적으로 멈출 때)
        public void Finish()
        {
            if (writer != null && written > 0)
            {
                try { writer.DoFinalize(); }
                catch (Exception ex) { DebugLog.Write("encoder finish: " + ex.Message); }
            }
            Dispose();
        }

        public void Dispose()
        {
            closed = true;
            Close();
        }

        private void Close()
        {
            HighlightRecorder.ReleaseCom(ref writer);
            if (sink != null) { try { sink.Shutdown(); } catch { } }
            HighlightRecorder.ReleaseCom(ref sink);
            if (activate != null) { try { activate.ShutdownObject(); } catch { } }
            HighlightRecorder.ReleaseCom(ref activate);
        }

        int IMFSampleGrabberSinkCallback.OnClockStart(long time, long offset) { return 0; }
        int IMFSampleGrabberSinkCallback.OnClockStop(long time) { return 0; }
        int IMFSampleGrabberSinkCallback.OnClockPause(long time) { return 0; }
        int IMFSampleGrabberSinkCallback.OnClockRestart(long time) { return 0; }
        int IMFSampleGrabberSinkCallback.OnClockSetRate(long time, float rate) { return 0; }
        int IMFSampleGrabberSinkCallback.OnSetPresentationClock(IntPtr clock) { return 0; }
        int IMFSampleGrabberSinkCallback.OnShutdown() { return 0; }
        int IMFClockStateSink.OnClockStart(long time, long offset) { return 0; }
        int IMFClockStateSink.OnClockStop(long time) { return 0; }
        int IMFClockStateSink.OnClockPause(long time) { return 0; }
        int IMFClockStateSink.OnClockRestart(long time) { return 0; }
        int IMFClockStateSink.OnClockSetRate(long time, float rate) { return 0; }
    }

    // ───────────────────────────── 하이라이트 MP4 만들기 ─────────────────────────────
    internal static class HighlightMuxer
    {
        // packets의 첫 프레임 시각이 영상의 0초가 된다. pcm도 같은 시각부터라야 한다.
        public static void Write(List<Packet> packets, long clipEnd, short[] pcm, string outPath)
        {
            MF.Check(MF.MFStartup(MF.Version, 0));
            IMFSinkWriter writer = null;
            try
            {
                VideoFormat f = packets[0].Format;
                long clipStart = packets[0].Time;
                MF.Check(MF.MFCreateSinkWriterFromURL(outPath, IntPtr.Zero, null, out writer));

                int videoStream, audioStream = -1;
                IMFMediaType video = MF.VideoType(MF.VideoFormat_H264, f.Width, f.Height, f.Fps);
                try
                {
                    // 영상은 다시 인코딩하지 않고 그대로 옮긴다(입력 형식 = 출력 형식)
                    if (f.Header.Length > 0) MF.SetBlob((IMFAttributes)video, MF.MT_MPEG_SEQUENCE_HEADER, f.Header);
                    MF.Check(writer.AddStream(video, out videoStream));
                    MF.Check(writer.SetInputMediaType(videoStream, video, null));
                }
                finally { Marshal.ReleaseComObject(video); }

                if (pcm != null)
                {
                    IMFMediaType aac = MF.AudioType(MF.AudioFormat_AAC, AudioRing.Rate, 2);
                    IMFMediaType raw = MF.AudioType(MF.AudioFormat_PCM, AudioRing.Rate, 2);
                    try
                    {
                        MF.Check(writer.AddStream(aac, out audioStream));
                        MF.Check(writer.SetInputMediaType(audioStream, raw, null));
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(aac);
                        Marshal.ReleaseComObject(raw);
                    }
                }
                MF.Check(writer.BeginWriting());

                int audioPos = 0;
                for (int i = 0; i < packets.Count; i++)
                {
                    Packet p = packets[i];
                    long time = p.Time - clipStart;
                    // 녹화가 잠깐 끊긴 곳은 마지막 화면이 멈춘 채로 이어지게 한다
                    long next = i + 1 < packets.Count ? packets[i + 1].Time : Math.Max(p.Time + 1, Math.Min(clipEnd, p.Time + p.Duration));
                    if (audioStream >= 0)
                        audioPos = WriteAudio(writer, audioStream, pcm, audioPos, time + Clock.Second / 2);
                    WriteSample(writer, videoStream, p.Data, p.Data.Length, time, next - p.Time, p.Key);
                }
                if (audioStream >= 0) WriteAudio(writer, audioStream, pcm, audioPos, long.MaxValue);
                MF.Check(writer.DoFinalize());
            }
            finally
            {
                HighlightRecorder.ReleaseCom(ref writer);
                MF.MFShutdown();
            }
        }

        // pcm(48kHz 스테레오)을 0.1초씩, until 시각 전까지 쓴다. 다음에 쓸 위치(프레임)를 돌려준다.
        private static int WriteAudio(IMFSinkWriter writer, int stream, short[] pcm, int pos, long until)
        {
            int total = pcm.Length / 2;
            while (pos < total && (long)pos * Clock.Second / AudioRing.Rate < until)
            {
                int frames = Math.Min(AudioRing.Rate / 10, total - pos);
                byte[] bytes = new byte[frames * 4];
                Buffer.BlockCopy(pcm, pos * 4, bytes, 0, bytes.Length);
                WriteSample(writer, stream, bytes, bytes.Length, (long)pos * Clock.Second / AudioRing.Rate,
                    (long)frames * Clock.Second / AudioRing.Rate, true);
                pos += frames;
            }
            return pos;
        }

        private static void WriteSample(IMFSinkWriter writer, int stream, byte[] data, int length, long time, long duration, bool key)
        {
            IMFMediaBuffer buffer = null;
            IMFSample sample = null;
            try
            {
                MF.Check(MF.MFCreateMemoryBuffer(length, out buffer));
                IntPtr p;
                int max, cur;
                MF.Check(buffer.Lock(out p, out max, out cur));
                try { Marshal.Copy(data, 0, p, length); }
                finally { buffer.Unlock(); }
                MF.Check(buffer.SetCurrentLength(length));
                MF.Check(MF.MFCreateSample(out sample));
                MF.Check(sample.AddBuffer(buffer));
                MF.Check(sample.SetSampleTime(time));
                MF.Check(sample.SetSampleDuration(duration));
                if (key) MF.SetU32((IMFAttributes)sample, MF.SampleExtension_CleanPoint, 1);
                MF.Check(writer.WriteSample(stream, sample));
            }
            finally
            {
                HighlightRecorder.ReleaseCom(ref sample);
                HighlightRecorder.ReleaseCom(ref buffer);
            }
        }
    }

    // ───────────────────────────── COM 인터페이스 ─────────────────────────────
    [ComImport, Guid("7FEE9E9A-4A89-47a6-899C-B6A53A70FB67"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFActivate
    {
        // IMFAttributes의 30개 메서드 자리 (IMFAttributes로 바꿔서 쓴다)
        void A00(); void A01(); void A02(); void A03(); void A04(); void A05(); void A06(); void A07(); void A08(); void A09();
        void A10(); void A11(); void A12(); void A13(); void A14(); void A15(); void A16(); void A17(); void A18(); void A19();
        void A20(); void A21(); void A22(); void A23(); void A24(); void A25(); void A26(); void A27(); void A28(); void A29();
        [PreserveSig] int ActivateObject(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object obj);
        [PreserveSig] int ShutdownObject();
        [PreserveSig] int DetachObject();
    }

    [ComImport, Guid("6ef2a660-47c0-4666-b13d-cbb717f2fa2c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFMediaSink
    {
        void A0(); void A1(); void A2(); void A3(); void A4(); void A5(); void A6(); void A7(); // 부르지 않음
        [PreserveSig] int Shutdown();
    }

    [ComImport, Guid("F6696E82-74F7-4F3D-A178-8A5E09C3659F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFClockStateSink
    {
        [PreserveSig] int OnClockStart(long time, long offset);
        [PreserveSig] int OnClockStop(long time);
        [PreserveSig] int OnClockPause(long time);
        [PreserveSig] int OnClockRestart(long time);
        [PreserveSig] int OnClockSetRate(long time, float rate);
    }

    [ComImport, Guid("8C7B80BF-EE42-4b59-B1DF-55668E1BDCA8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFSampleGrabberSinkCallback
    {
        [PreserveSig] int OnClockStart(long time, long offset);
        [PreserveSig] int OnClockStop(long time);
        [PreserveSig] int OnClockPause(long time);
        [PreserveSig] int OnClockRestart(long time);
        [PreserveSig] int OnClockSetRate(long time, float rate);
        [PreserveSig] int OnSetPresentationClock(IntPtr clock);
        [PreserveSig] int OnProcessSample(ref Guid majorType, int flags, long time, long duration, IntPtr data, int size);
        [PreserveSig] int OnShutdown();
    }
}
