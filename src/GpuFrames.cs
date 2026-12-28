// 화면을 GPU 밖으로 꺼내지 않고 인코더에 넘긴다.
//
//  받은 화면(BGRA) → D3D11 비디오 프로세서로 축소 + NV12 변환 → 그 텍스처를 그대로 인코더에 전달
//
// CPU로 복사했다가 다시 올리는 방식보다 CPU·GPU를 훨씬 적게 쓴다.
// 드라이버가 지원하지 않으면 예외를 던지고, 부르는 쪽이 CPU 복사 방식으로 돌아간다.

using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace InsertCapture
{
    internal sealed class GpuConverter : IDisposable
    {
        private static readonly Guid IidVideoDevice = new Guid("10EC4D5B-975A-4689-B9E4-D0AAC30FE333");
        private static readonly Guid IidVideoContext = new Guid("61F21C45-3C0E-4a74-9CEA-67100D9AD5E4");
        private static readonly Guid IidMultithread = new Guid("9B7E4E00-342C-4106-A19F-4F2704F689F0");
        private static readonly Guid IidTexture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

        private const int FormatNv12 = 103;
        private const int BindRenderTarget = 0x20;

        [StructLayout(LayoutKind.Sequential)]
        private struct TextureDesc
        {
            public int Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ContentDesc
        {
            public int InputFrameFormat, InputRateNum, InputRateDen, InputWidth, InputHeight;
            public int OutputRateNum, OutputRateDen, OutputWidth, OutputHeight, Usage;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct InputViewDesc { public int FourCC, ViewDimension, MipSlice, ArraySlice; }

        [StructLayout(LayoutKind.Sequential)]
        private struct OutputViewDesc { public int ViewDimension, MipSlice, FirstArraySlice, ArraySize; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessorCaps { public int DeviceCaps, FeatureCaps, FilterCaps, InputFormatCaps, AutoStreamCaps, StereoCaps, RateConversionCapsCount, MaxInputStreams, MaxStreamStates; }

        [StructLayout(LayoutKind.Sequential)]
        private struct VideoStream
        {
            public int Enable, OutputIndex, InputFrameOrField, PastFrames, FutureFrames;
            public IntPtr PastSurfaces, InputSurface, FutureSurfaces, PastSurfacesRight, InputSurfaceRight, FutureSurfacesRight;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int SetProtectedFn(IntPtr self, int value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateTextureFn(IntPtr self, ref TextureDesc desc, IntPtr initial, out IntPtr texture);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyResourceFn(IntPtr self, IntPtr dst, IntPtr src);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateEnumeratorFn(IntPtr self, ref ContentDesc desc, out IntPtr enumerator);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateProcessorFn(IntPtr self, IntPtr enumerator, int rateIndex, out IntPtr processor);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateInputViewFn(IntPtr self, IntPtr resource, IntPtr enumerator, ref InputViewDesc desc, out IntPtr view);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateOutputViewFn(IntPtr self, IntPtr resource, IntPtr enumerator, ref OutputViewDesc desc, out IntPtr view);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetOutputColorFn(IntPtr self, IntPtr processor, ref int colorSpace);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetStreamColorFn(IntPtr self, IntPtr processor, int stream, ref int colorSpace);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetStreamIntFn(IntPtr self, IntPtr processor, int stream, int value);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void SetStreamRotationFn(IntPtr self, IntPtr processor, int stream, int enable, int rotation);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetCapsFn(IntPtr self, out ProcessorCaps caps);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int BltFn(IntPtr self, IntPtr processor, IntPtr outputView, int outputFrame, int streamCount, ref VideoStream stream);

        private readonly IntPtr device, context; // DuplicationSource가 소유
        private IntPtr videoDevice, videoContext, enumerator, processor, input, inputView;
        private readonly int width, height;
        private readonly CreateTextureFn createTexture;
        private readonly CopyResourceFn copyResource;
        private readonly CreateOutputViewFn createOutputView;
        private readonly BltFn blt;
        private IMFDXGIDeviceManager manager;

        public IMFDXGIDeviceManager Manager { get { return manager; } }

        public GpuConverter(IntPtr device, IntPtr context, int inputWidth, int inputHeight, int inputFormat, int width, int height, int rotation, int fps)
        {
            this.device = device;
            this.context = context;
            this.width = width;
            this.height = height;
            try
            {
                // 인코더가 다른 스레드에서 같은 장치를 쓰므로 필요
                IntPtr multithread = Query(device, IidMultithread);
                try { Com.Fn<SetProtectedFn>(multithread, 5)(multithread, 1); }
                finally { Marshal.Release(multithread); }

                videoDevice = Query(device, IidVideoDevice);
                videoContext = Query(context, IidVideoContext);
                createTexture = Com.Fn<CreateTextureFn>(device, 5);
                copyResource = Com.Fn<CopyResourceFn>(context, 47);
                createOutputView = Com.Fn<CreateOutputViewFn>(videoDevice, 9);
                blt = Com.Fn<BltFn>(videoContext, 53);

                ContentDesc cd = new ContentDesc();
                cd.InputRateNum = cd.OutputRateNum = fps;
                cd.InputRateDen = cd.OutputRateDen = 1;
                cd.InputWidth = inputWidth;
                cd.InputHeight = inputHeight;
                cd.OutputWidth = width;
                cd.OutputHeight = height;
                cd.Usage = 1; // OPTIMAL_SPEED
                MF.Check(Com.Fn<CreateEnumeratorFn>(videoDevice, 10)(videoDevice, ref cd, out enumerator));
                MF.Check(Com.Fn<CreateProcessorFn>(videoDevice, 4)(videoDevice, enumerator, 0, out processor));

                input = NewTexture(inputWidth, inputHeight, inputFormat);
                InputViewDesc iv = new InputViewDesc();
                iv.ViewDimension = 1; // TEXTURE2D
                MF.Check(Com.Fn<CreateInputViewFn>(videoDevice, 8)(videoDevice, input, enumerator, ref iv, out inputView));

                int rgbFull = 0;        // RGB 0~255
                int yuv709 = 0x4 | 0x10; // BT.709, 16~235
                Com.Fn<SetStreamIntFn>(videoContext, 27)(videoContext, processor, 0, 0);            // 프로그레시브
                Com.Fn<SetStreamIntFn>(videoContext, 37)(videoContext, processor, 0, 0);            // 자동 화질 보정 끔
                Com.Fn<SetStreamColorFn>(videoContext, 28)(videoContext, processor, 0, ref rgbFull);
                Com.Fn<SetOutputColorFn>(videoContext, 15)(videoContext, processor, ref yuv709);

                if (rotation != 0) // 세로 모니터: 바로 선 모습으로 돌린다
                {
                    int caps = ReadFeatureCaps();
                    if ((caps & 0x40) == 0) throw new NotSupportedException("화면 회전을 지원하지 않는 그래픽 드라이버");
                    Com.Fn<SetStreamRotationFn>(videoContext, 63)(videoContext, processor, 0, 1, rotation);
                }

                int token;
                MF.Check(MF.MFCreateDXGIDeviceManager(out token, out manager));
                MF.Check(manager.ResetDevice(device, token));
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        // 화면을 받은 직후 부른다(받은 텍스처는 곧 돌려줘야 하므로 GPU 안에서 복사해 둔다)
        public void SetInput(IntPtr texture)
        {
            copyResource(context, input, texture);
        }

        // 축소·변환한 새 프레임. 인코더가 언제까지 쓸지 알 수 없어서 텍스처를 재사용하지 않고 매번 새로 만든다.
        public IMFMediaBuffer Convert()
        {
            IntPtr texture = IntPtr.Zero, view = IntPtr.Zero;
            try
            {
                texture = NewTexture(width, height, FormatNv12);
                OutputViewDesc ov = new OutputViewDesc();
                ov.ViewDimension = 1; // TEXTURE2D
                MF.Check(createOutputView(videoDevice, texture, enumerator, ref ov, out view));

                VideoStream stream = new VideoStream();
                stream.Enable = 1;
                stream.InputSurface = inputView;
                MF.Check(blt(videoContext, processor, view, 0, 1, ref stream));

                IMFMediaBuffer buffer;
                Guid iid = IidTexture2D;
                MF.Check(MF.MFCreateDXGISurfaceBuffer(ref iid, texture, 0, false, out buffer));
                int hr = buffer.SetCurrentLength(width * height * 3 / 2);
                if (hr < 0) { HighlightRecorder.ReleaseCom(ref buffer); MF.Check(hr); }
                return buffer;
            }
            finally
            {
                Com.Release(ref view);
                Com.Release(ref texture);
            }
        }

        private int ReadFeatureCaps()
        {
            ProcessorCaps caps;
            MF.Check(Com.Fn<GetCapsFn>(enumerator, 9)(enumerator, out caps));
            return caps.FeatureCaps;
        }

        private IntPtr NewTexture(int w, int h, int format)
        {
            TextureDesc d = new TextureDesc();
            d.Width = w;
            d.Height = h;
            d.MipLevels = 1;
            d.ArraySize = 1;
            d.Format = format;
            d.SampleCount = 1;
            d.BindFlags = BindRenderTarget;
            IntPtr t;
            MF.Check(createTexture(device, ref d, IntPtr.Zero, out t));
            return t;
        }

        private static IntPtr Query(IntPtr obj, Guid iid)
        {
            IntPtr p;
            MF.Check(Marshal.QueryInterface(obj, ref iid, out p));
            return p;
        }

        public void Dispose()
        {
            HighlightRecorder.ReleaseCom(ref manager);
            Com.Release(ref inputView);
            Com.Release(ref input);
            Com.Release(ref processor);
            Com.Release(ref enumerator);
            Com.Release(ref videoContext);
            Com.Release(ref videoDevice);
        }

        // H.264 인코더가 받는 최대 크기(4096×2304만큼의 화소). 5K 이상 모니터는 원본 설정이어도 여기에 맞춘다
        private const double MaxPixels = 4096.0 * 2304.0;

        // 짧은 변이 maxShortSide를 넘지 않게 비율을 유지해 줄인다. 인코더 때문에 짝수로 맞춘다. 0이면 원본 크기.
        public static Size ScaledSize(int width, int height, int maxShortSide)
        {
            double scale = 1;
            int shortSide = Math.Min(width, height);
            if (maxShortSide > 0 && shortSide > maxShortSide) scale = maxShortSide / (double)shortSide;
            if (width * scale * height * scale > MaxPixels) scale = Math.Sqrt(MaxPixels / ((double)width * height));
            if (scale == 1) return new Size(width & ~1, height & ~1);
            bool exact = maxShortSide > 0 && scale == maxShortSide / (double)shortSide;
            return exact
                ? new Size((int)Math.Round(width * scale / 2) * 2, (int)Math.Round(height * scale / 2) * 2)
                : new Size((int)(width * scale / 16) * 16, (int)(height * scale / 16) * 16);
        }
    }

    // vtable 순서로 COM 메서드를 부르는 도우미
    internal static class Com
    {
        public static T Fn<T>(IntPtr obj, int slot) where T : class
        {
            IntPtr fn = Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size);
            return (T)(object)Marshal.GetDelegateForFunctionPointer(fn, typeof(T));
        }

        public static void Release(ref IntPtr p)
        {
            if (p != IntPtr.Zero) { Marshal.Release(p); p = IntPtr.Zero; }
        }
    }

    [ComImport, Guid("eb533d5d-2db6-40f8-97a9-494692014f07"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFDXGIDeviceManager
    {
        void A0(); void A1(); void A2(); void A3(); // CloseDeviceHandle, GetVideoService, LockDevice, OpenDeviceHandle (부르지 않음)
        [PreserveSig] int ResetDevice(IntPtr device, int token);
    }
}
