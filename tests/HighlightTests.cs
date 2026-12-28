// 하이라이트 저장 로직 테스트: 프레임 구간 고르기, 소리 구간 꺼내기, 샘플레이트 변환.
// 실제 화면 녹화·인코딩은 GPU와 화면이 필요해서 여기서는 다루지 않는다.

using System;
using System.Collections.Generic;

namespace InsertCapture.Tests
{
    internal static class HighlightTests
    {
        private const long S = Clock.Second;

        public static void Run(Action<bool, string> check)
        {
            ChoosesFramesCoveringClip(check);
            TrimsWholeKeyFrameGroups(check);
            ReadsH264(check);
            AudioExtractFillsGapsWithSilence(check);
            AudioJoinsAreSeamless(check);
            ResamplesToOutputRate(check);
            ScalesToRecordingSize(check);
        }

        private static VideoFormat Format(int w, int h, byte header)
        {
            VideoFormat f = new VideoFormat();
            f.Width = w;
            f.Height = h;
            f.Fps = 10;
            f.Header = new byte[] { 0, 0, 0, 1, header };
            return f;
        }

        // 10fps, 2초마다 키프레임
        private static List<Packet> Frames(double from, double to, VideoFormat f)
        {
            List<Packet> list = new List<Packet>();
            int n = (int)Math.Round((to - from) * 10);
            for (int i = 0; i < n; i++)
            {
                Packet p = new Packet();
                p.Time = (long)(from * S) + i * S / 10;
                p.Duration = S / 10;
                p.Key = i % 20 == 0;
                p.Format = f;
                list.Add(p);
            }
            return list;
        }

        private static long End(List<Packet> list)
        {
            return list[list.Count - 1].Time + list[list.Count - 1].Duration;
        }

        private static void ChoosesFramesCoveringClip(Action<bool, string> check)
        {
            // 0~70초 녹화, 60초에 누름 → 30초~65초가 필요
            List<Packet> got = PacketBuffer.Choose(Frames(0, 70, Format(1920, 1080, 1)), 31 * S, 65 * S);
            check(got[0].Key && got[0].Time == 30 * S, "하이라이트: 직전 30초 지점 바로 앞 키프레임에서 시작 (최대 2초 이르게)");
            check(End(got) == 65 * S, "하이라이트: 이후 5초 지점에서 끝남");

            got = PacketBuffer.Choose(Frames(50, 66, Format(1920, 1080, 1)), 30 * S, 65 * S);
            check(got[0].Time == 50 * S, "하이라이트: 녹화가 30초보다 짧으면 있는 만큼 저장");

            List<Packet> mixed = Frames(0, 40, Format(2560, 1440, 1));
            mixed.AddRange(Frames(40, 70, Format(1920, 1080, 1)));
            check(PacketBuffer.Choose(mixed, 30 * S, 65 * S)[0].Time == 40 * S, "하이라이트: 해상도가 바뀌었으면 바뀐 뒤 구간만");
            mixed = Frames(0, 40, Format(1920, 1080, 1));
            mixed.AddRange(Frames(40, 70, Format(1920, 1080, 2)));
            check(PacketBuffer.Choose(mixed, 30 * S, 65 * S)[0].Time == 40 * S, "하이라이트: 인코딩 정보가 다르면 이어 붙이지 않음");

            // 화면 연결이 잠깐 끊겼다가 같은 설정으로 다시 녹화됨
            List<Packet> gap = Frames(0, 43, Format(1920, 1080, 1));
            gap.AddRange(Frames(45, 70, Format(1920, 1080, 1)));
            got = PacketBuffer.Choose(gap, 30 * S, 65 * S);
            check(got[0].Time == 30 * S && End(got) == 65 * S, "하이라이트: 잠깐 끊겨도 앞 장면을 버리지 않고 이어 붙임");
            gap = Frames(0, 20, Format(1920, 1080, 1));
            gap.AddRange(Frames(50, 70, Format(1920, 1080, 1)));
            check(PacketBuffer.Choose(gap, 30 * S, 65 * S)[0].Time == 50 * S, "하이라이트: 구간보다 한참 전에 끊긴 녹화는 넣지 않음");

            check(PacketBuffer.Choose(new List<Packet>(), 30 * S, 65 * S).Count == 0, "하이라이트: 녹화가 없으면 빈 목록");
            check(PacketBuffer.Choose(Frames(0, 20, Format(1920, 1080, 1)), 30 * S, 65 * S).Count == 0, "하이라이트: 구간 안에 녹화가 없으면 빈 목록");
        }

        private static void TrimsWholeKeyFrameGroups(Action<bool, string> check)
        {
            PacketBuffer buffer = new PacketBuffer();
            foreach (Packet p in Frames(0, 60, Format(1920, 1080, 1))) buffer.Add(p);
            List<Packet> before = buffer.Snapshot();
            buffer.Trim(15 * S);
            List<Packet> after = buffer.Snapshot();
            check(after[0].Key && after[0].Time == 14 * S, "버퍼: 오래된 영상은 키프레임 단위로 버림");
            check(before.Count == 600 && before[0].Time == 0, "버퍼: 저장 중인 복사본은 버퍼를 비워도 그대로");
            buffer.Trim(100 * S);
            check(buffer.Snapshot().Count == 0 && buffer.End == 0, "버퍼: 녹화를 쉬면 다 비워짐");
        }

        private static void ReadsH264(Action<bool, string> check)
        {
            byte[] header;
            byte[] idr = { 0, 0, 0, 1, 0x67, 1, 2, 0, 0, 0, 1, 0x68, 3, 0, 0, 1, 0x65, 9, 9 };
            check(H264.Inspect(idr, out header) && BitConverter.ToString(header) == "00-00-00-01-67-01-02-00-00-00-01-68-03", "H.264: 키프레임과 SPS·PPS를 알아봄");
            check(!H264.Inspect(new byte[] { 0, 0, 0, 1, 0x09, 0x10, 0, 0, 0, 1, 0x41, 5 }, out header) && header.Length == 0, "H.264: 일반 프레임은 키프레임이 아님");
            check(!H264.Inspect(new byte[] { 0, 0, 1 }, out header), "H.264: 잘린 데이터에도 멈추지 않음");
        }

        private static void AudioExtractFillsGapsWithSilence(Action<bool, string> check)
        {
            AudioRing ring = new AudioRing();
            // 10초부터 0.5초 동안 값 1000, 11초부터 0.5초 동안 값 2000
            ring.Add(10 * S, Fill(AudioRing.Rate / 2, 1000));
            ring.Add(11 * S, Fill(AudioRing.Rate / 2, 2000));

            short[] pcm = ring.Extract(9 * S, 12 * S);
            int rate = AudioRing.Rate;
            check(pcm.Length == 3 * rate * 2, "소리: 3초 구간 → 3초 분량(48kHz 스테레오)");
            check(pcm[(rate / 2) * 2] == 0, "소리: 소리가 없던 구간은 무음");
            check(pcm[(rate + 100) * 2] == 1000 && pcm[(rate + 100) * 2 + 1] == 1000, "소리: 받은 시각 위치에 정확히 들어감");
            check(pcm[(rate * 2 + 100) * 2] == 2000, "소리: 두 번째 조각도 제 위치");
            check(pcm[(rate + rate / 2 + 100) * 2] == 0, "소리: 조각 사이 빈 곳은 무음");

            ring.Trim(11 * S);
            short[] after = ring.Extract(9 * S, 12 * S);
            check(after[(rate + 100) * 2] == 0 && after[(rate * 2 + 100) * 2] == 2000, "소리: 오래된 조각은 정리됨");
        }

        private static void AudioJoinsAreSeamless(Action<bool, string> check)
        {
            // 10ms 조각의 시각이 ±1샘플씩 흔들리고, 장치 시계가 0.01% 빠른 경우를 40초 동안
            AudioRing ring = new AudioRing();
            const int n = 480;
            double real = 0;
            for (int i = 0; i < 4000; i++)
            {
                long at = 100 * S + (long)(real * S) + (i % 3 - 1) * 208;
                ring.Add(at, Fill(n, 1000));
                real += n / (AudioRing.Rate * 1.0001);
            }
            short[] pcm = ring.Extract(101 * S, 139 * S);
            int holes = 0;
            foreach (short v in pcm) if (v != 1000) holes++;
            check(holes == 0, "소리: 시각이 조금 흔들려도 이음새에 빈 샘플이 없음");

            ring = new AudioRing();
            real = 0;
            for (int i = 0; i < 4000; i++)
            {
                ring.Add(100 * S + (long)(real * S), Fill(n, i == 3900 ? (short)5000 : (short)0));
                real += n / (AudioRing.Rate * 1.0005);
            }
            pcm = ring.Extract(100 * S, 145 * S);
            int first = 0;
            while (first < pcm.Length / 2 && pcm[first * 2] < 4000) first++;
            double expected = 3900 * n / (AudioRing.Rate * 1.0005);
            check(Math.Abs(first / (double)AudioRing.Rate - expected) < 0.002, "소리: 장치 시계가 어긋나도 영상과 2ms 안으로 맞음");

            ring = new AudioRing();
            for (int i = 0; i < 12000; i++) ring.Add(i * S / 100, Fill(n, 1));
            check(ring.Extract(0, 60 * S)[0] == 0 && ring.Extract(110 * S, 111 * S)[0] == 1, "소리: 영상 녹화가 안 돼도 오래된 소리는 쌓이지 않음");
        }

        private static void ResamplesToOutputRate(Action<bool, string> check)
        {
            float[] l = new float[441], r = new float[441];
            for (int i = 0; i < 441; i++) { l[i] = 0.5f; r[i] = -0.5f; }
            short[] same = AudioLoopback.Resample(l, r, 48000);
            check(same.Length == 441 * 2, "샘플레이트: 48kHz는 그대로");
            short[] up = AudioLoopback.Resample(l, r, 44100);
            check(up.Length == 480 * 2, "샘플레이트: 44.1kHz 10ms → 48kHz 10ms (480프레임)");
            check(Math.Abs(up[100] - 16383) <= 1 && Math.Abs(up[101] + 16383) <= 1, "샘플레이트: 좌우 값 유지");

            float[] loud = { 2f };
            short[] clipped = AudioLoopback.Resample(loud, loud, 48000);
            check(clipped[0] == 32767, "샘플레이트: 너무 큰 소리는 잘라서 깨지지 않게");
        }

        private static void ScalesToRecordingSize(Action<bool, string> check)
        {
            check(GpuConverter.ScaledSize(2560, 1440, 1080) == new System.Drawing.Size(1920, 1080), "해상도: 1440p → 1080p");
            check(GpuConverter.ScaledSize(3440, 1440, 1080) == new System.Drawing.Size(2580, 1080), "해상도: 울트라와이드는 비율 유지");
            check(GpuConverter.ScaledSize(1920, 1080, 1080) == new System.Drawing.Size(1920, 1080), "해상도: 1080p는 그대로");
            check(GpuConverter.ScaledSize(1280, 720, 1080) == new System.Drawing.Size(1280, 720), "해상도: 작은 화면을 키우지 않음");
            check(GpuConverter.ScaledSize(2560, 1440, 0) == new System.Drawing.Size(2560, 1440), "해상도: 원본 설정이면 그대로");
            check(GpuConverter.ScaledSize(1440, 2560, 1080) == new System.Drawing.Size(1080, 1920), "해상도: 세로 모니터도 짧은 변 기준");
            System.Drawing.Size big = GpuConverter.ScaledSize(7680, 4320, 0);
            check(big.Width * big.Height <= 4096 * 2304 && Math.Abs(big.Width / (double)big.Height - 16 / 9.0) < 0.02, "해상도: 인코더 한계를 넘는 8K 원본은 한계에 맞춰 줄임");
            check(GpuConverter.ScaledSize(3840, 2160, 0) == new System.Drawing.Size(3840, 2160), "해상도: 4K 원본은 그대로");
            check(GpuConverter.ScaledSize(1367, 769, 0) == new System.Drawing.Size(1366, 768), "해상도: 홀수 크기는 짝수로");
        }

        private static short[] Fill(int frames, short value)
        {
            short[] a = new short[frames * 2];
            for (int i = 0; i < a.Length; i++) a[i] = value;
            return a;
        }
    }
}
