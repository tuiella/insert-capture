// 녹화 대상 고르기, GPU 재시도, 파일 저장, 설정 이전, 자동 실행 등록 내용 테스트

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace InsertCapture.Tests
{
    internal static class AppTests
    {
        private const long S = Clock.Second;
        private static readonly IntPtr A = new IntPtr(1), B = new IntPtr(2);

        public static void Run(Action<bool, string> check)
        {
            RecordsOnlyGames(check);
            AlwaysModeFollowsMonitor(check);
            GpuRetriesWithBackoff(check);
            SavesWithoutLosingFiles(check);
            HighlightKeyDoesNotCollide(check);
            TellsSingleFromDoublePress(check);

            check(GameWindow.IsRegistered("mygame", new[] { "Other", "MyGame" }), "게임 등록: 대소문자 구분 없이 찾음");
            check(!GameWindow.IsRegistered("mygame2", new[] { "MyGame" }), "게임 등록: 이름이 정확히 같아야 함");
            check(Startup.BuildTaskXml().Contains("<Priority>4</Priority>"), "자동 실행: 보통 우선순위로 등록");
        }

        private static void RecordsOnlyGames(Action<bool, string> check)
        {
            RecordingTarget t = new RecordingTarget();
            t.Update(0, true, A, false, false);
            t.Update(60 * S, true, A, false, false);
            check(t.Monitor == IntPtr.Zero, "게임할 때만: 일반 창이 앞에 있으면 녹화하지 않음");

            t.Update(61 * S, true, A, true, false);
            check(t.Monitor == IntPtr.Zero, "게임할 때만: 전체 화면이 잠깐 스치면 시작하지 않음");
            check(t.Update(62 * S, true, A, true, false) && t.Monitor == A, "게임할 때만: 게임이 앞에 온 지 1초 뒤 시작");

            for (int s = 63; s < 300; s++) t.Update(s * S, true, B, false, true);
            check(t.Monitor == A, "게임할 때만: 게임이 보이는 채로 옆 모니터를 쓰면 계속 녹화");
            t.Update(320 * S, true, A, false, false);
            check(t.Monitor == A, "게임할 때만: 잠깐 다른 창을 봐도 계속 녹화");
            check(t.Update(330 * S, true, A, false, false) && t.Monitor == IntPtr.Zero, "게임할 때만: 게임에서 나온 지 30초가 지나면 쉼");
        }

        private static void AlwaysModeFollowsMonitor(Action<bool, string> check)
        {
            RecordingTarget t = new RecordingTarget();
            check(t.Update(100 * S, false, A, false, false) && t.Monitor == A, "항상: 바로 시작");
            t.Update(101 * S, false, B, false, false);
            t.Update(105 * S, false, B, false, false);
            check(t.Monitor == A, "항상: 옆 모니터를 잠깐 봐도 유지");
            t.Update(112 * S, false, B, false, false);
            check(t.Monitor == B, "항상: 10초 넘게 머물면 그 모니터로");
            t.Update(113 * S, false, A, true, false);
            t.Update(114 * S, false, A, true, false);
            check(t.Monitor == A, "항상: 전체 화면 게임이 앞에 오면 1초 뒤 바로");
            check(t.Update(115 * S, true, B, false, false) && t.Monitor == IntPtr.Zero, "항상 → 게임할 때만으로 바꾸면 바로 쉼");
        }

        private static void GpuRetriesWithBackoff(Action<bool, string> check)
        {
            GpuBackoff g = new GpuBackoff();
            check(g.Allowed(0), "GPU: 처음에는 사용");
            g.Started(0);
            g.Failed(5 * S);
            check(g.Allowed(5 * S), "GPU: 첫 실패는 바로 다시 시도");
            g.Started(6 * S);
            g.Failed(7 * S);
            check(!g.Allowed(60 * S) && g.Allowed(67 * S), "GPU: 이어서 또 실패하면 1분 뒤 다시 시도");
            for (int i = 0; i < 20; i++) g.Failed(100 * S);
            check(!g.Allowed((100 + 29 * 60) * S) && g.Allowed((100 + 30 * 60) * S), "GPU: 계속 실패해도 30분마다 다시 시도");
            g.Started(5000 * S);
            g.Failed(5100 * S);
            check(g.Allowed(5100 * S), "GPU: 한동안 잘 됐으면 처음부터 다시 셈");
        }

        private static void SavesWithoutLosingFiles(Action<bool, string> check)
        {
            string dir = Path.Combine(Path.GetTempPath(), "InsertCaptureTest_" + Guid.NewGuid().ToString("N"));
            string missing = Path.Combine(dir, "not-a-folder");
            string good = Path.Combine(dir, "good");
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(missing, ""); // 같은 이름의 파일이 있어서 폴더로 쓸 수 없다
                bool fallback;

                Task<string>[] both = new Task<string>[2];
                for (int i = 0; i < 2; i++)
                {
                    string text = "clip" + i;
                    both[i] = Task.Factory.StartNew<string>(delegate
                    {
                        bool f;
                        return FileSaver.Save(good, good, "game", "a.mp4", delegate(string p) { File.WriteAllText(p, text); Thread.Sleep(50); }, out f);
                    });
                }
                Task.WaitAll(both);
                check(both[0].Result != both[1].Result && File.ReadAllText(both[0].Result) == "clip0" && File.ReadAllText(both[1].Result) == "clip1",
                    "저장: 같은 이름으로 동시에 저장해도 둘 다 남음");

                bool threw = false;
                try { FileSaver.Save(good, good, "game", "a.mp4", delegate(string p) { File.WriteAllText(p, "half"); throw new IOException("disk full"); }, out fallback); }
                catch (IOException) { threw = true; }
                check(threw && File.ReadAllText(Path.Combine(good, "game", "a.mp4")).StartsWith("clip") && Directory.GetFiles(Path.Combine(good, "game")).Length == 2,
                    "저장: 쓰다가 실패해도 기존 파일은 그대로, 쓰다 만 파일은 지움");

                string file = FileSaver.Save(missing, good, "game", "b.png", delegate(string p) { File.WriteAllText(p, "x"); }, out fallback);
                check(fallback && file == Path.Combine(good, "game", "b.png") && File.Exists(file), "저장: 폴더를 쓸 수 없으면 기본 폴더에 저장");
            }
            finally { Directory.Delete(dir, true); }
        }

        private static void TellsSingleFromDoublePress(Action<bool, string> check)
        {
            long ms = S / 1000;
            DoublePress p = new DoublePress();
            check(p.Press(10 * S) == PressKind.First && p.TakeSingle() == 10 * S && p.TakeSingle() == 0, "두 번 누르기: 한 번이면 처음 누른 시각으로 한 번만 저장");
            check(p.Press(20 * S) == PressKind.First && p.Press(20 * S + 200 * ms) == PressKind.Double && p.TakeSingle() == 0, "두 번 누르기: 빠르게 두 번이면 저장하지 않고 켜기/끄기");
            check(p.Press(20 * S + 400 * ms) == PressKind.Ignored && p.TakeSingle() == 0, "두 번 누르기: 이어서 세 번째는 무시");
            check(p.Press(21 * S) == PressKind.First && p.Press(21 * S + 200 * ms) == PressKind.Double, "두 번 누르기: 잠시 뒤 다시 두 번 누르면 또 바뀜");
            check(p.Press(30 * S) == PressKind.First && p.Expired(30 * S + 600 * ms) && p.TakeSingle() == 30 * S && p.Press(30 * S + 600 * ms) == PressKind.First,
                "두 번 누르기: 천천히 두 번은 따로 누른 것으로 봄");
        }

        private static void HighlightKeyDoesNotCollide(Action<bool, string> check)
        {
            Hotkey none = Hotkey.None, altInsert = Hotkey.DefaultHighlight;
            check(Settings.PickHighlightKey(none, Hotkey.Default).Equals(altInsert), "설정: 하이라이트 기본값은 Alt+Insert");
            Hotkey picked = Settings.PickHighlightKey(altInsert, altInsert);
            check(picked.IsValid && !picked.Equals(altInsert), "설정: 스크린샷이 이미 Alt+Insert면 다른 기본값(" + picked + ")");
        }
    }
}
