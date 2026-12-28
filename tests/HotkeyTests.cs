// 키 판정 로직 자동 테스트. 실제 키보드 훅은 설치하지 않고 가짜 키 이벤트를 넣어 확인한다.
// 실행: build.bat test

using System;
using System.Collections.Generic;

namespace InsertCapture.Tests
{
    internal static class HotkeyTests
    {
        private const int Down = 0x0100, Up = 0x0101, SysDown = 0x0104, SysUp = 0x0105;
        private const int F13 = 0x7C, F14 = 0x7D, Insert = 0x2D, LCtrl = 0xA2, Esc = 0x1B;

        private static int failures;
        private static int passed;

        private static int Main()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;

            SingleKey();
            HoldDoesNotRepeat();
            SingleKeyIgnoresCtrlAndWin();
            ComboNeedsExactModifiers();
            SwallowOnlyWhenEnabled();
            RecordingCapturesNextKey();
            KeyNamesAndValidity();
            HighlightKeySharesInsert();
            LostKeyUpRecovers();
            RecordingIgnoresSystemKeys();
            HighlightTests.Run(Check);
            AppTests.Run(Check);

            Console.WriteLine();
            Console.WriteLine(failures == 0
                ? "모두 통과 (" + passed + "개)"
                : "실패 " + failures + "개 / 통과 " + passed + "개");
            return failures == 0 ? 0 : 1;
        }

        // ── 테스트 ──────────────────────────────────────────────

        private static void SingleKey()
        {
            Harness h = new Harness(new Hotkey(Insert, HotkeyMods.None));
            h.Tap(Insert);
            Check(h.Count == 1, "Insert 단독: 한 번 누르면 한 번 캡처");
            h.Tap(F13);
            Check(h.Count == 1, "다른 키는 무시");
            h.Hook.Key = new Hotkey(F13, HotkeyMods.None);
            h.Tap(F13);
            Check(h.Count == 2, "단축키를 바꾸면 바로 새 키로 동작");
            h.Tap(Insert);
            Check(h.Count == 2, "바꾼 뒤에는 예전 키(Insert)로 캡처되지 않음");
        }

        private static void HoldDoesNotRepeat()
        {
            Harness h = new Harness(new Hotkey(Insert, HotkeyMods.None));
            h.Hook.HandleKey(Insert, Down);
            h.Hook.HandleKey(Insert, Down); // 키 반복 입력
            h.Hook.HandleKey(Insert, Down);
            h.Hook.HandleKey(Insert, Up);
            Check(h.Count == 1, "꾹 누르고 있어도 한 장만");
            h.Tap(Insert);
            Check(h.Count == 2, "뗐다가 다시 누르면 다시 캡처");
        }

        private static void SingleKeyIgnoresCtrlAndWin()
        {
            Harness h = new Harness(new Hotkey(Insert, HotkeyMods.None));
            h.Mods = HotkeyMods.Ctrl;
            h.Tap(Insert);
            Check(h.Count == 0, "Ctrl+Insert(복사)에는 반응하지 않음");
            h.Mods = HotkeyMods.Win;
            h.Tap(Insert);
            Check(h.Count == 0, "Win+Insert에는 반응하지 않음");
            h.Mods = HotkeyMods.Shift;
            h.Tap(Insert);
            Check(h.Count == 1, "Shift를 누른 채(달리기 등)여도 캡처");
            h.Mods = HotkeyMods.Alt;
            h.Tap(Insert, SysDown, SysUp);
            Check(h.Count == 2, "Alt를 누른 채여도 캡처");
        }

        private static void ComboNeedsExactModifiers()
        {
            Harness h = new Harness(new Hotkey(F13, HotkeyMods.Ctrl | HotkeyMods.Shift));
            h.Tap(F13);
            Check(h.Count == 0, "Ctrl+Shift+F13: F13만 누르면 무시");
            h.Mods = HotkeyMods.Ctrl;
            h.Tap(F13);
            Check(h.Count == 0, "Ctrl+Shift+F13: Ctrl+F13은 무시");
            h.Mods = HotkeyMods.Ctrl | HotkeyMods.Shift | HotkeyMods.Alt;
            h.Tap(F13, SysDown, SysUp);
            Check(h.Count == 0, "Ctrl+Shift+F13: Ctrl+Shift+Alt+F13은 무시");
            h.Mods = HotkeyMods.Ctrl | HotkeyMods.Shift;
            h.Tap(F13);
            Check(h.Count == 1, "Ctrl+Shift+F13: 정확히 누르면 캡처");
        }

        private static void SwallowOnlyWhenEnabled()
        {
            Harness h = new Harness(new Hotkey(F13, HotkeyMods.None));
            Check(!h.Hook.HandleKey(F13, Down) && !h.Hook.HandleKey(F13, Up), "기본값: 단축키를 다른 프로그램에 그대로 전달");

            h.Hook.Swallow = true;
            Check(h.Hook.HandleKey(F13, Down), "전달 안 함: 누름 이벤트를 삼킴");
            Check(h.Hook.HandleKey(F13, Up), "전달 안 함: 뗌 이벤트도 삼킴");
            Check(!h.Hook.HandleKey(F14, Down) && !h.Hook.HandleKey(F14, Up), "전달 안 함이어도 다른 키는 그대로");

            h.Mods = HotkeyMods.Ctrl;
            Check(!h.Hook.HandleKey(F13, Down) && !h.Hook.HandleKey(F13, Up), "조건이 안 맞으면(Ctrl+F13) 삼키지 않음");
        }

        private static void RecordingCapturesNextKey()
        {
            Harness h = new Harness(new Hotkey(Insert, HotkeyMods.None));
            List<Hotkey> got = new List<Hotkey>();
            h.Hook.RecordNext(delegate(Hotkey k) { got.Add(k); });
            Check(h.Hook.IsRecording, "단축키 입력 대기 상태가 됨");

            Check(!h.Hook.HandleKey(LCtrl, Down), "대기 중: 조합키(Ctrl)만 누르면 아직 기다림");
            h.Mods = HotkeyMods.Ctrl | HotkeyMods.Alt;
            Check(h.Hook.HandleKey(F14, SysDown), "대기 중: 누른 키는 다른 프로그램에 전달하지 않음");
            Check(got.Count == 1 && got[0].Vk == F14 && got[0].Mods == (HotkeyMods.Ctrl | HotkeyMods.Alt),
                "Ctrl+Alt+F14를 새 단축키로 받음");
            Check(!h.Hook.IsRecording, "한 번 받으면 대기 상태 끝");
            Check(h.Hook.HandleKey(F14, SysUp), "받은 키의 뗌 이벤트도 삼킴");
            Check(h.Count == 0, "대기 중에 누른 키로는 캡처되지 않음");

            h.Mods = HotkeyMods.None;
            h.Hook.RecordNext(delegate(Hotkey k) { got.Add(k); });
            h.Tap(Insert);
            Check(h.Count == 0 && got.Count == 2, "대기 중에는 기존 단축키(Insert)를 눌러도 캡처 대신 새 키로 받음");

            h.Hook.RecordNext(delegate(Hotkey k) { got.Add(k); });
            h.Hook.CancelRecord();
            h.Tap(Insert);
            Check(h.Count == 1 && got.Count == 2, "취소하면 원래대로 캡처");
        }

        private static void KeyNamesAndValidity()
        {
            Check(new Hotkey(Insert, HotkeyMods.None).ToString() == "Insert", "이름: Insert");
            Check(new Hotkey(0x7B, HotkeyMods.Ctrl | HotkeyMods.Shift).ToString() == "Ctrl + Shift + F12", "이름: Ctrl + Shift + F12");
            Check(new Hotkey(0x2C, HotkeyMods.None).ToString() == "PrintScreen", "이름: PrintScreen");
            Check(new Hotkey(0x41, HotkeyMods.Alt).ToString() == "Alt + A", "이름: Alt + A");
            Check(new Hotkey(0x63, HotkeyMods.None).ToString() == "Num 3", "이름: Num 3");

            Check(Hotkey.Default.IsValid, "기본 단축키는 유효");
            Check(!new Hotkey(LCtrl, HotkeyMods.None).IsValid, "Ctrl 키 하나만으로는 단축키가 될 수 없음");
            Check(!new Hotkey(Esc, HotkeyMods.None).IsValid, "Esc는 취소용이라 단축키로 못 씀");

            Check(KeyNames.IsRisky(new Hotkey(0x57, HotkeyMods.None)), "W 단독은 경고 대상");
            Check(KeyNames.IsRisky(new Hotkey(0x20, HotkeyMods.None)), "Space 단독은 경고 대상");
            Check(!KeyNames.IsRisky(new Hotkey(0x57, HotkeyMods.Ctrl)), "Ctrl+W는 경고하지 않음");
            Check(!KeyNames.IsRisky(new Hotkey(0x7B, HotkeyMods.None)), "F12 단독은 경고하지 않음");
        }

        private static void HighlightKeySharesInsert()
        {
            // 기본값: 스크린샷 Insert, 하이라이트 Alt+Insert
            Harness h = new Harness(Hotkey.Default);
            int highlights = 0;
            h.Hook.HighlightKey = Hotkey.DefaultHighlight;
            h.Hook.HighlightPressed += delegate { highlights++; };

            h.Tap(Insert);
            Check(h.Count == 1 && highlights == 0, "Insert → 스크린샷만");
            h.Mods = HotkeyMods.Alt;
            h.Tap(Insert, SysDown, SysUp);
            Check(h.Count == 1 && highlights == 1, "Alt+Insert → 하이라이트만 (스크린샷 안 찍힘)");
            h.Mods = HotkeyMods.Shift;
            h.Tap(Insert);
            Check(h.Count == 2 && highlights == 1, "Shift+Insert → 스크린샷 (Shift는 허용)");
            h.Mods = HotkeyMods.Ctrl;
            h.Tap(Insert);
            Check(h.Count == 2 && highlights == 1, "Ctrl+Insert → 둘 다 아님");

            h.Mods = HotkeyMods.None;
            h.Hook.HighlightKey = new Hotkey(F14, HotkeyMods.None);
            h.Tap(F14);
            Check(highlights == 2 && h.Count == 2, "하이라이트를 다른 키(F14)로 바꾸면 그 키로 동작");
            h.Hook.HighlightKey = Hotkey.None;
            h.Tap(F14);
            Check(highlights == 2, "하이라이트 단축키가 없으면 반응 없음");

            h.Hook.HighlightKey = new Hotkey(F14, HotkeyMods.None);
            h.Hook.Swallow = true;
            Check(h.Hook.HandleKey(F14, Down) && h.Hook.HandleKey(F14, Up), "전달 안 함 옵션은 하이라이트 키에도 적용");
        }

        private static void LostKeyUpRecovers()
        {
            Harness h = new Harness(Hotkey.Default);
            int time = int.MaxValue - 100; // 시계가 한 바퀴 돌아도 문제없어야 한다
            h.Hook.TickProvider = delegate { return time; };
            h.Hook.HandleKey(Insert, Down); // 관리자 승인 창이 떠서 뗌 신호를 놓침
            time = unchecked(time + 5000);
            h.Tap(Insert);
            Check(h.Count == 2, "키를 뗀 신호를 놓쳐도 다음에 누르면 바로 캡처");

            h.Hook.HandleKey(Insert, Down);
            for (int i = 0; i < 50; i++) { time = unchecked(time + (i == 0 ? 1000 : 33)); h.Hook.HandleKey(Insert, Down); }
            Check(h.Count == 3, "오래 꾹 누르고 있어도(반복 시작이 1초로 느려도) 한 장만");
        }

        private static void RecordingIgnoresSystemKeys()
        {
            const int Tab = 0x09, Enter = 0x0D;
            Harness h = new Harness(Hotkey.Default);
            List<Hotkey> got = new List<Hotkey>();
            h.Hook.RecordNext(delegate(Hotkey k) { got.Add(k); });
            h.Mods = HotkeyMods.Alt;
            Check(!h.Hook.HandleKey(Tab, SysDown), "새 키 대기 중 Alt+Tab: 창 전환은 그대로 동작");
            Check(got.Count == 1 && !got[0].IsValid && !h.Hook.IsRecording, "새 키 대기 중 Alt+Tab: 단축키로 받지 않고 취소");

            h.Mods = HotkeyMods.None;
            h.Hook.HeldProvider = delegate(int vk) { return vk == Enter; }; // Enter로 "변경" 단추를 누름
            h.Hook.RecordNext(delegate(Hotkey k) { got.Add(k); });
            Check(!h.Hook.HandleKey(Enter, Down) && got.Count == 1, "단추를 누른 Enter의 반복 입력은 새 키로 받지 않음");
            Check(!h.Hook.HandleKey(Enter, Up), "그 Enter를 뗀 신호를 삼키지 않음");
            Check(h.Hook.HandleKey(Enter, Down) && got.Count == 2, "떼었다가 다시 누르면 받음");
        }

        // ── 도우미 ──────────────────────────────────────────────

        internal static void Check(bool ok, string name)
        {
            Console.WriteLine((ok ? "  통과  " : "  실패  ") + name);
            if (ok) passed++; else failures++;
        }

        private sealed class Harness
        {
            public readonly KeyboardHook Hook;
            public HotkeyMods Mods = HotkeyMods.None;
            public int Count;

            public Harness(Hotkey key)
            {
                Hook = new KeyboardHook(false);
                Hook.Key = key;
                Hook.ModsProvider = delegate { return Mods; };
                Hook.HeldProvider = delegate { return false; };
                Hook.Pressed += delegate { Count++; };
            }

            public void Tap(int vk)
            {
                Tap(vk, Down, Up);
            }

            public void Tap(int vk, int downMsg, int upMsg)
            {
                Hook.HandleKey(vk, downMsg);
                Hook.HandleKey(vk, upMsg);
            }
        }
    }
}
