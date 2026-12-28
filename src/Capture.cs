// 화면 가져오기: DXGI Desktop Duplication(GPU)이 기본이고, 안 되면 GDI로 대신한다.

using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;

namespace InsertCapture
{
    internal interface IFrameSource : IDisposable
    {
        int Width { get; }
        int Height { get; }
        string Kind { get; }
        bool HasFrame { get; }   // 한 번이라도 화면을 받았는지
        bool Acquire();          // 새 화면이 있으면 true
        void CopyTo(IntPtr dst); // 마지막으로 받은 화면을 Width*4 간격으로 복사 (CPU 방식)
        IMFDXGIDeviceManager DeviceManager { get; } // null이 아니면 GPU 텍스처를 인코더에 바로 넘긴다
        IMFMediaBuffer NewGpuBuffer();              // 마지막으로 받은 화면(NV12 텍스처)
        bool RetryGpu { get; }                      // 지금은 GPU 방식이 아니지만, 나중에 다시 해 볼 만하면 true
    }

    internal sealed class DuplicationLostException : Exception
    {
    }

    internal static class FrameSources
    {
        // allowGpu: 최근에 실패해서 GPU 처리를 잠시 피하는 중이면 false
        // allowGdi: 화면 캡처 연결이 오래 안 되면 true. 그 전에는 DuplicationLostException을 던져 다시 연결하게 한다
        public static IFrameSource Create(IntPtr monitor, int maxShortSide, int fps, bool allowGpu, bool allowGdi)
        {
            DuplicationSource gpu = null;
            try
            {
                gpu = new DuplicationSource(monitor);
                bool gotFrame = gpu.Prime(500); // 첫 프레임으로 형식 확인
                if (gotFrame && allowGpu) gpu.EnableGpuPipeline(maxShortSide, fps);
                if (gpu.Rotated && gpu.DeviceManager == null) throw new InvalidOperationException("회전된 모니터는 GPU에서만 돌릴 수 있음");
                return gpu;
            }
            catch (Exception ex)
            {
                if (gpu != null) gpu.Dispose();
                if (ex is DuplicationLostException && !allowGdi) throw;
                DebugLog.Write("using GDI capture: " + ex.Message.Trim());
                return new GdiSource(monitor, !(ex is NotSupportedException));
            }
        }
    }

    // GPU에서 바로 화면을 가져온다(게임 성능에 영향이 적음)
    internal sealed class DuplicationSource : IFrameSource
    {
        private static readonly Guid IidFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        private static readonly Guid IidOutput1 = new Guid("00cddea8-939b-4b83-a340-a685226666cc");
        private static readonly Guid IidOutput5 = new Guid("80A07424-AB52-42EB-833C-0C42FD282D98");
        private const int NotCurrentlyAvailable = unchecked((int)0x887A0022);
        private static readonly Guid IidTexture2D = new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        private const int WaitTimeout = unchecked((int)0x887A0027);
        private const int AccessLost = unchecked((int)0x887A0026);
        private const int NotFound = unchecked((int)0x887A0002);
        private const int AccessDenied = unchecked((int)0x80070005); // 잠금 화면, 관리자 승인 창

        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int EnumFn(IntPtr self, int index, out IntPtr item);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int OutputDescFn(IntPtr self, out DxgiOutputDesc desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int DuplicateFn(IntPtr self, IntPtr device, out IntPtr dupl);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int Duplicate1Fn(IntPtr self, IntPtr device, int flags, int count, int[] formats, out IntPtr dupl);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void DuplDescFn(IntPtr self, out DxgiOutDuplDesc desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int AcquireFn(IntPtr self, int timeoutMs, IntPtr frameInfo, out IntPtr resource);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int ReleaseFrameFn(IntPtr self);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CreateTextureFn(IntPtr self, ref D3D11Texture2DDesc desc, IntPtr initial, out IntPtr texture);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void CopyResourceFn(IntPtr self, IntPtr dst, IntPtr src);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void TextureDescFn(IntPtr self, out D3D11Texture2DDesc desc);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int MapFn(IntPtr self, IntPtr resource, int sub, int mapType, int flags, out D3D11Mapped mapped);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate void UnmapFn(IntPtr self, IntPtr resource, int sub);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DxgiOutputDesc
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            public int Left, Top, Right, Bottom;
            public int AttachedToDesktop;
            public int Rotation;
            public IntPtr Monitor;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DxgiOutDuplDesc
        {
            public int Width, Height, RefreshNumerator, RefreshDenominator, Format, ScanlineOrdering, Scaling;
            public int Rotation, DesktopImageInSystemMemory;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11Texture2DDesc
        {
            public int Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct D3D11Mapped
        {
            public IntPtr Data;
            public int RowPitch;
            public int DepthPitch;
        }

        [DllImport("dxgi.dll")]
        private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);

        [DllImport("d3d11.dll")]
        private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, int flags,
            IntPtr featureLevels, int levels, int sdkVersion, out IntPtr device, out int level, out IntPtr context);

        private IntPtr device, context, duplication, staging, frameInfo;
        private readonly AcquireFn acquire;
        private readonly ReleaseFrameFn releaseFrame;
        private readonly CopyResourceFn copyResource;
        private readonly MapFn map;
        private readonly UnmapFn unmap;
        private bool hasFrame;
        private GpuConverter converter;
        private int textureWidth, textureHeight, textureFormat;
        private readonly int rotation; // 0~3: 90도 단위

        public int Width { get; private set; }
        public int Height { get; private set; }
        public string Kind { get { return converter != null ? "GPU" : "GPU 캡처 + CPU 변환"; } }
        public IMFDXGIDeviceManager DeviceManager { get { return converter != null ? converter.Manager : null; } }
        public IMFMediaBuffer NewGpuBuffer() { return converter.Convert(); }
        public bool RetryGpu { get { return converter == null; } }
        public bool Rotated { get { return rotation != 0; } }

        // 첫 프레임을 받은 뒤, 축소·변환·전달을 모두 GPU에서 하도록 바꾼다. 안 되면 CPU 방식 그대로 둔다.
        public void EnableGpuPipeline(int maxShortSide, int fps)
        {
            Size size = rotation % 2 == 0
                ? GpuConverter.ScaledSize(textureWidth, textureHeight, maxShortSide)
                : GpuConverter.ScaledSize(textureHeight, textureWidth, maxShortSide);
            GpuConverter c = null;
            try
            {
                c = new GpuConverter(device, context, textureWidth, textureHeight, textureFormat, size.Width, size.Height, rotation, fps);
                c.SetInput(staging);
                HighlightRecorder.ReleaseComObject(c.Convert()); // 실제로 되는지 한 번 해 본다
                converter = c;
                Width = size.Width;
                Height = size.Height;
                Release(ref staging);
            }
            catch (Exception ex)
            {
                DebugLog.Write("GPU pipeline unavailable: " + ex.Message);
                if (c != null) c.Dispose();
            }
        }

        public bool HasFrame { get { return hasFrame; } }

        public DuplicationSource(IntPtr monitor)
        {
            IntPtr factory = IntPtr.Zero, adapter = IntPtr.Zero, output = IntPtr.Zero, output1 = IntPtr.Zero;
            try
            {
                Guid iid = IidFactory1;
                Check(CreateDXGIFactory1(ref iid, out factory));
                FindOutput(factory, monitor, out adapter, out output);

                Guid iidOut1 = IidOutput1;
                Check(Marshal.QueryInterface(output, ref iidOut1, out output1));
                int level;
                Check(D3D11CreateDevice(adapter, 0 /* UNKNOWN */, IntPtr.Zero, 0x20 | 0x800 /* BGRA | VIDEO */, IntPtr.Zero, 0, 7, out device, out level, out context) >= 0 ? 0 :
                    D3D11CreateDevice(adapter, 0, IntPtr.Zero, 0x20, IntPtr.Zero, 0, 7, out device, out level, out context));

                // 8비트 BGRA로 달라고 요청한다(Windows 10 1703+). HDR 모니터는 그래도 16비트 float로 와서 GDI로 넘어간다
                int hr;
                IntPtr output5;
                Guid iidOut5 = IidOutput5;
                if (Marshal.QueryInterface(output, ref iidOut5, out output5) >= 0)
                {
                    try
                    {
                        int[] formats = { 87 /* B8G8R8A8_UNORM */ };
                        hr = Fn<Duplicate1Fn>(output5, 26)(output5, device, 0, formats.Length, formats, out duplication);
                    }
                    finally { Marshal.Release(output5); }
                    if (hr < 0 && hr != AccessLost && hr != NotCurrentlyAvailable && hr != AccessDenied)
                        hr = Fn<DuplicateFn>(output1, 22)(output1, device, out duplication);
                }
                else hr = Fn<DuplicateFn>(output1, 22)(output1, device, out duplication);
                if (hr == AccessLost || hr == NotCurrentlyAvailable || hr == AccessDenied) throw new DuplicationLostException();
                Check(hr);

                DxgiOutDuplDesc dd;
                Fn<DuplDescFn>(duplication, 7)(duplication, out dd);
                rotation = Math.Max(0, dd.Rotation - 1); // 세로 모니터도 화면은 가로로 온다. GPU에서 돌린다
                Width = dd.Width & ~1;
                Height = dd.Height & ~1;
                // 화면 형식은 실제로 받은 첫 프레임에서 확인한다(HDR이면 변환돼서 올 수 있음)

                acquire = Fn<AcquireFn>(duplication, 8);
                releaseFrame = Fn<ReleaseFrameFn>(duplication, 14);
                copyResource = Fn<CopyResourceFn>(context, 47);
                map = Fn<MapFn>(context, 14);
                unmap = Fn<UnmapFn>(context, 15);
                frameInfo = Marshal.AllocHGlobal(64);
            }
            catch
            {
                Dispose();
                throw;
            }
            finally
            {
                Release(ref output1);
                Release(ref output);
                Release(ref adapter);
                Release(ref factory);
            }
        }

        private static void FindOutput(IntPtr factory, IntPtr monitor, out IntPtr adapter, out IntPtr output)
        {
            EnumFn enumAdapters = Fn<EnumFn>(factory, 12);
            for (int a = 0; ; a++)
            {
                IntPtr ad;
                int hr = enumAdapters(factory, a, out ad);
                if (hr == NotFound) break;
                Check(hr);
                EnumFn enumOutputs = Fn<EnumFn>(ad, 7);
                for (int o = 0; ; o++)
                {
                    IntPtr outp;
                    hr = enumOutputs(ad, o, out outp);
                    if (hr == NotFound) break;
                    Check(hr);
                    DxgiOutputDesc desc;
                    Fn<OutputDescFn>(outp, 7)(outp, out desc);
                    if (desc.Monitor == monitor)
                    {
                        adapter = ad;
                        output = outp;
                        return;
                    }
                    Marshal.Release(outp);
                }
                Marshal.Release(ad);
            }
            throw new InvalidOperationException("모니터를 찾지 못했습니다.");
        }

        public bool Acquire()
        {
            IntPtr resource;
            int hr = acquire(duplication, 0, frameInfo, out resource);
            if (hr == WaitTimeout) return false;
            if (hr == AccessLost) throw new DuplicationLostException();
            Check(hr);
            try
            {
                int accumulated = Marshal.ReadInt32(frameInfo, 16); // AccumulatedFrames
                if (accumulated == 0 && hasFrame) return false;     // 마우스만 움직임
                IntPtr texture;
                Guid iid = IidTexture2D;
                Check(Marshal.QueryInterface(resource, ref iid, out texture));
                try
                {
                    if (converter != null) converter.SetInput(texture);
                    else
                    {
                        if (staging == IntPtr.Zero) CreateStaging(texture);
                        copyResource(context, staging, texture);
                    }
                }
                finally { Marshal.Release(texture); }
                hasFrame = true;
                return true;
            }
            finally
            {
                Marshal.Release(resource);
                releaseFrame(duplication);
            }
        }

        private void CreateStaging(IntPtr texture)
        {
            D3D11Texture2DDesc td;
            Fn<TextureDescFn>(texture, 10)(texture, out td);
            if (td.Format != 87 && td.Format != 91) throw new NotSupportedException("화면 형식 " + td.Format);
            if (rotation % 2 == 0 ? (td.Width & ~1) != Width || (td.Height & ~1) != Height : (td.Height & ~1) != Width || (td.Width & ~1) != Height)
                throw new InvalidOperationException("화면 크기가 다름");
            textureWidth = td.Width;
            textureHeight = td.Height;
            textureFormat = td.Format;
            td.MipLevels = 1;
            td.ArraySize = 1;
            td.SampleCount = 1;
            td.SampleQuality = 0;
            td.Usage = 3;                // STAGING
            td.BindFlags = 0;
            td.CpuAccessFlags = 0x20000; // READ
            td.MiscFlags = 0;
            Check(Fn<CreateTextureFn>(device, 5)(device, ref td, IntPtr.Zero, out staging));
        }

        // 첫 프레임을 받아 형식이 맞는지 확인한다. 받지 못하면 false.
        public bool Prime(int timeoutMs)
        {
            for (int waited = 0; waited <= timeoutMs; waited += 20)
            {
                if (Acquire()) return true;
                Thread.Sleep(20);
            }
            return false;
        }

        public void CopyTo(IntPtr dst)
        {
            D3D11Mapped m;
            Check(map(context, staging, 0, 1 /* READ */, 0, out m));
            try { MF.Check(MF.MFCopyImage(dst, Width * 4, m.Data, m.RowPitch, Width * 4, Height)); }
            finally { unmap(context, staging, 0); }
        }

        public void Dispose()
        {
            if (converter != null) { converter.Dispose(); converter = null; }
            Release(ref staging);
            Release(ref duplication);
            Release(ref context);
            Release(ref device);
            if (frameInfo != IntPtr.Zero) { Marshal.FreeHGlobal(frameInfo); frameInfo = IntPtr.Zero; }
        }

        private static T Fn<T>(IntPtr obj, int slot) where T : class { return Com.Fn<T>(obj, slot); }
        private static void Release(ref IntPtr p) { Com.Release(ref p); }

        private static void Check(int hr)
        {
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        }
    }

    // GPU 캡처가 안 될 때(원격 데스크톱 등) 쓰는 대체 방법
    internal sealed class GdiSource : IFrameSource
    {
        private readonly Rectangle bounds;
        private readonly Bitmap bitmap;

        public int Width { get; private set; }
        public int Height { get; private set; }
        public string Kind { get { return "GDI 캡처"; } }
        public IMFDXGIDeviceManager DeviceManager { get { return null; } }
        public IMFMediaBuffer NewGpuBuffer() { throw new NotSupportedException(); }
        public bool HasFrame { get { return true; } }

        public bool RetryGpu { get; private set; }

        public GdiSource(IntPtr monitor, bool retryGpu)
        {
            RetryGpu = retryGpu;
            Native.MONITORINFO mi = new Native.MONITORINFO();
            mi.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
            if (!Native.GetMonitorInfo(monitor, ref mi)) throw new InvalidOperationException("모니터 정보를 읽지 못했습니다.");
            Width = (mi.Right - mi.Left) & ~1;
            Height = (mi.Bottom - mi.Top) & ~1;
            bounds = new Rectangle(mi.Left, mi.Top, Width, Height);
            bitmap = new Bitmap(Width, Height, PixelFormat.Format32bppRgb);
        }

        public bool Acquire()
        {
            using (Graphics g = Graphics.FromImage(bitmap))
                g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
            return true;
        }

        public void CopyTo(IntPtr dst)
        {
            BitmapData data = bitmap.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try { MF.Check(MF.MFCopyImage(dst, Width * 4, data.Scan0, data.Stride, Width * 4, Height)); }
            finally { bitmap.UnlockBits(data); }
        }

        public void Dispose()
        {
            bitmap.Dispose();
        }
    }
}
