using System.Reflection;
using System.Runtime.InteropServices;
using RevitMCPCommandSet.Driver.Native;

#if NET8_0_OR_GREATER
using System.Threading;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
#endif

namespace RevitMCPCommandSet.Driver.Capture
{
    public sealed class WindowCaptureResult
    {
        // Use set (not init) so net48 / Revit 2024 builds without IsExternalInit.
        public bool Ok { get; set; }
        public string ErrorCode { get; set; }
        public string Message { get; set; }
        public string MimeType { get; set; } = "image/png";
        public string PngBase64 { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    public static class WindowCapture
    {
        public static WindowCaptureResult CaptureMainWindow(int timeoutMs = 5000)
        {
            IntPtr hwnd = RcdRuntime.MainHwnd;
            if (hwnd == IntPtr.Zero || !Win32.IsWindow(hwnd))
            {
                return Fail(CaptureErrorCodes.RevitWindowNotFound,
                    "Revit main window HWND is missing or invalid. Open Revit and ensure the DeepBim-MCP plugin is connected.");
            }
            if (Win32.IsIconic(hwnd))
            {
                return Fail(CaptureErrorCodes.RevitWindowMinimized,
                    "Revit window is minimized. Restore the window and retry.");
            }
            if (!Win32.IsWindowVisible(hwnd))
            {
                return Fail(CaptureErrorCodes.RevitWindowNotFound,
                    "Revit main window is not visible.");
            }

#if NET8_0_OR_GREATER
            return CapturePngBase64(hwnd, timeoutMs);
#else
            // Revit 2024 / net48: WGC WinRT projection is not on this TFM — capture the
            // connected HWND via PrintWindow (same window, still no desktop/ExportImage).
            return CapturePngBase64ViaPrintWindow(hwnd);
#endif
        }

        private static WindowCaptureResult Fail(string code, string message)
            => new WindowCaptureResult { Ok = false, ErrorCode = code, Message = message };

#if !NET8_0_OR_GREATER
        // ── GDI PrintWindow path (Revit ≤2024 / net48) ───────────────────────

        private const uint PW_CLIENTONLY = 0x00000001;
        private const uint PW_RENDERFULLCONTENT = 0x00000002;
        private const int SRCCOPY = 0x00CC0020;
        private const int BI_RGB = 0;
        private const int DIB_RGB_COLORS = 0;

        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindowDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("gdi32.dll")]
        private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int width, int height,
            IntPtr hdcSrc, int xSrc, int ySrc, int rop);

        [DllImport("gdi32.dll")]
        private static extern int GetDIBits(IntPtr hdc, IntPtr hbmp, uint uStartScan, uint cScanLines,
            byte[] lpvBits, ref BITMAPINFO lpbi, uint uUsage);

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFOHEADER
        {
            public int biSize;
            public int biWidth;
            public int biHeight;
            public short biPlanes;
            public short biBitCount;
            public int biCompression;
            public int biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public int biClrUsed;
            public int biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public int bmiColors;
        }

        private static WindowCaptureResult CapturePngBase64ViaPrintWindow(IntPtr hwnd)
        {
            IntPtr windowDc = IntPtr.Zero;
            IntPtr memDc = IntPtr.Zero;
            IntPtr bitmap = IntPtr.Zero;
            IntPtr oldBitmap = IntPtr.Zero;
            try
            {
                if (!Win32.GetWindowRect(hwnd, out var rect))
                    return Fail(CaptureErrorCodes.CaptureFailed, "GetWindowRect failed for Revit main window.");

                int width = rect.Right - rect.Left;
                int height = rect.Bottom - rect.Top;
                if (width <= 0 || height <= 0)
                    return Fail(CaptureErrorCodes.CaptureFailed, $"Invalid window size {width}x{height}.");

                windowDc = GetWindowDC(hwnd);
                if (windowDc == IntPtr.Zero)
                    return Fail(CaptureErrorCodes.CaptureFailed, "GetWindowDC failed.");

                memDc = CreateCompatibleDC(windowDc);
                if (memDc == IntPtr.Zero)
                    return Fail(CaptureErrorCodes.CaptureFailed, "CreateCompatibleDC failed.");

                bitmap = CreateCompatibleBitmap(windowDc, width, height);
                if (bitmap == IntPtr.Zero)
                    return Fail(CaptureErrorCodes.CaptureFailed, "CreateCompatibleBitmap failed.");

                oldBitmap = SelectObject(memDc, bitmap);

                // Prefer full composited content when available; fall back to classic PrintWindow.
                bool printed = PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT);
                if (!printed)
                    printed = PrintWindow(hwnd, memDc, 0);
                if (!printed)
                {
                    // Last resort: BitBlt from the window DC (may be blank if not composited).
                    if (!BitBlt(memDc, 0, 0, width, height, windowDc, 0, 0, SRCCOPY))
                        return Fail(CaptureErrorCodes.CaptureFailed, "PrintWindow/BitBlt failed for Revit window.");
                }

                string base64 = EncodeHbitmapToPngBase64(memDc, bitmap, width, height);
                RcdRuntime.Log($"WindowCapture(PrintWindow) ok: width={width} height={height}");
                return new WindowCaptureResult
                {
                    Ok = true,
                    PngBase64 = base64,
                    Width = width,
                    Height = height
                };
            }
            catch (Exception ex)
            {
                RcdRuntime.Log("WindowCapture(PrintWindow) failed: " + ex.GetType().Name + ": " + ex.Message);
                return Fail(CaptureErrorCodes.CaptureFailed, ex.Message);
            }
            finally
            {
                if (memDc != IntPtr.Zero && oldBitmap != IntPtr.Zero)
                {
                    try { SelectObject(memDc, oldBitmap); } catch { }
                }
                if (bitmap != IntPtr.Zero)
                {
                    try { DeleteObject(bitmap); } catch { }
                }
                if (memDc != IntPtr.Zero)
                {
                    try { DeleteDC(memDc); } catch { }
                }
                if (windowDc != IntPtr.Zero)
                {
                    try { ReleaseDC(hwnd, windowDc); } catch { }
                }
            }
        }

        private static string EncodeHbitmapToPngBase64(IntPtr hdc, IntPtr hbitmap, int width, int height)
        {
            var info = new BITMAPINFO();
            info.bmiHeader.biSize = Marshal.SizeOf<BITMAPINFOHEADER>();
            info.bmiHeader.biWidth = width;
            info.bmiHeader.biHeight = -height; // top-down
            info.bmiHeader.biPlanes = 1;
            info.bmiHeader.biBitCount = 32;
            info.bmiHeader.biCompression = BI_RGB;

            var pixels = new byte[width * height * 4];
            int lines = GetDIBits(hdc, hbitmap, 0, (uint)height, pixels, ref info, DIB_RGB_COLORS);
            if (lines == 0)
                throw new InvalidOperationException("GetDIBits failed while encoding PNG.");

            // BGRA → PNG via WPF (project already has UseWPF on net48).
            var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(
                width,
                height,
                96,
                96,
                System.Windows.Media.PixelFormats.Bgra32,
                null,
                pixels,
                width * 4);

            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var ms = new System.IO.MemoryStream();
            encoder.Save(ms);
            return Convert.ToBase64String(ms.ToArray());
        }
#endif

#if NET8_0_OR_GREATER

        // ── Win32 / WinRT interop surface needed to build a GraphicsCaptureItem from an HWND ──

        [DllImport("combase.dll", PreserveSig = false)]
        private static extern void RoInitialize(uint initType);

        private const uint RO_INIT_MULTITHREADED = 1;

        [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
        private static extern IntPtr RoGetActivationFactory(
            [MarshalAs(UnmanagedType.HString)] string activatableClassId,
            [In] ref Guid iid);

        [ComImport]
        [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IGraphicsCaptureItemInterop
        {
            IntPtr CreateForWindow([In] IntPtr window, [In] ref Guid iid);
            IntPtr CreateForMonitor([In] IntPtr monitor, [In] ref Guid iid);
        }

        private static readonly Guid IID_IGraphicsCaptureItemInterop = new Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
        private static readonly Guid IID_IGraphicsCaptureItem = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        private static readonly Guid IID_IDXGIDevice = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C");

        [DllImport("d3d11.dll", EntryPoint = "D3D11CreateDevice", CallingConvention = CallingConvention.StdCall)]
        private static extern int D3D11CreateDevice(
            IntPtr pAdapter,
            uint driverType,
            IntPtr software,
            uint flags,
            IntPtr pFeatureLevels,
            uint featureLevels,
            uint sdkVersion,
            out IntPtr ppDevice,
            out int pFeatureLevel,
            out IntPtr ppImmediateContext);

        [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", CallingConvention = CallingConvention.StdCall)]
        private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

        private const uint D3D_DRIVER_TYPE_HARDWARE = 1;
        private const uint D3D_DRIVER_TYPE_WARP = 5;
        private const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;

        private static IDirect3DDevice CreateDirect3DDevice()
        {
            IntPtr d3dDevicePtr = CreateD3D11Device(D3D_DRIVER_TYPE_HARDWARE);
            if (d3dDevicePtr == IntPtr.Zero)
            {
                // Hardware adapter unavailable (e.g. remote session without a GPU) — fall back to WARP.
                d3dDevicePtr = CreateD3D11Device(D3D_DRIVER_TYPE_WARP);
            }
            if (d3dDevicePtr == IntPtr.Zero)
                throw new InvalidOperationException("D3D11CreateDevice failed (hardware and WARP).");

            try
            {
                Guid iidDxgi = IID_IDXGIDevice;
                int hr = Marshal.QueryInterface(d3dDevicePtr, ref iidDxgi, out IntPtr dxgiDevicePtr);
                if (hr < 0) throw Marshal.GetExceptionForHR(hr);

                try
                {
                    hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevicePtr, out IntPtr graphicsDevicePtr);
                    if (hr < 0) throw Marshal.GetExceptionForHR(hr);

                    try
                    {
                        return WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(graphicsDevicePtr);
                    }
                    finally
                    {
                        Marshal.Release(graphicsDevicePtr);
                    }
                }
                finally
                {
                    Marshal.Release(dxgiDevicePtr);
                }
            }
            finally
            {
                Marshal.Release(d3dDevicePtr);
            }
        }

        private static IntPtr CreateD3D11Device(uint driverType)
        {
            int hr = D3D11CreateDevice(
                IntPtr.Zero,
                driverType,
                IntPtr.Zero,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                IntPtr.Zero,
                0,
                7, // D3D11_SDK_VERSION
                out IntPtr device,
                out _,
                out IntPtr context);

            if (context != IntPtr.Zero) Marshal.Release(context);
            return hr < 0 ? IntPtr.Zero : device;
        }

        private static GraphicsCaptureItem CreateItemForWindow(IntPtr hwnd)
        {
            Guid interopIid = IID_IGraphicsCaptureItemInterop;
            IntPtr factoryPtr = RoGetActivationFactory("Windows.Graphics.Capture.GraphicsCaptureItem", ref interopIid);
            try
            {
                var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryPtr);
                Guid itemIid = IID_IGraphicsCaptureItem;
                IntPtr itemPtr = interop.CreateForWindow(hwnd, ref itemIid);
                try
                {
                    return WinRT.MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);
                }
                finally
                {
                    Marshal.Release(itemPtr);
                }
            }
            finally
            {
                Marshal.Release(factoryPtr);
            }
        }

        private static WindowCaptureResult CapturePngBase64(IntPtr hwnd, int timeoutMs)
        {
            Direct3D11CaptureFramePool pool = null;
            GraphicsCaptureSession session = null;
            Direct3D11CaptureFrame frame = null;
            IDirect3DDevice d3dDevice = null;
            try
            {
                try { RoInitialize(RO_INIT_MULTITHREADED); } catch { /* already initialized is fine */ }

                d3dDevice = CreateDirect3DDevice();
                GraphicsCaptureItem item = CreateItemForWindow(hwnd);

                using (var waitHandle = new ManualResetEventSlim(false))
                {
                    Direct3D11CaptureFrame capturedFrame = null;

                    pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                        d3dDevice,
                        DirectXPixelFormat.B8G8R8A8UIntNormalized,
                        1,
                        item.Size);

                    pool.FrameArrived += (sender, args) =>
                    {
                        capturedFrame = sender.TryGetNextFrame();
                        waitHandle.Set();
                    };

                    session = pool.CreateCaptureSession(item);
                    try { session.GetType().GetProperty("IsBorderRequired")?.SetValue(session, false); }
                    catch { /* property not available on all Windows builds */ }
                    session.StartCapture();

                    bool signaled = waitHandle.Wait(timeoutMs);
                    if (!signaled || capturedFrame == null)
                    {
                        if (capturedFrame != null)
                        {
                            try { capturedFrame.Dispose(); } catch { }
                            capturedFrame = null;
                        }

                        RcdRuntime.Log($"WindowCapture timeout: width=? height=? errorCode={CaptureErrorCodes.CaptureFrameTimeout}");
                        return Fail(CaptureErrorCodes.CaptureFrameTimeout,
                            $"Timed out waiting for a captured frame after {timeoutMs}ms.");
                    }

                    frame = capturedFrame;
                    int width = frame.ContentSize.Width;
                    int height = frame.ContentSize.Height;

                    string base64 = EncodeFrameToPngBase64(frame);

                    RcdRuntime.Log($"WindowCapture ok: width={width} height={height}");
                    return new WindowCaptureResult
                    {
                        Ok = true,
                        PngBase64 = base64,
                        Width = width,
                        Height = height
                    };
                }
            }
            catch (Exception ex)
            {
                RcdRuntime.Log("WindowCapture failed: " + ex.GetType().Name + ": " + ex.Message);
                return Fail(CaptureErrorCodes.CaptureFailed, ex.Message);
            }
            finally
            {
                try { frame?.Dispose(); } catch { }
                try { session?.Dispose(); } catch { }
                try { pool?.Dispose(); } catch { }
                try { d3dDevice?.Dispose(); } catch { }
            }
        }

        private static string EncodeFrameToPngBase64(Direct3D11CaptureFrame frame)
        {
            SoftwareBitmap softwareBitmap = SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface).GetAwaiter().GetResult();
            SoftwareBitmap bitmapToEncode = softwareBitmap;
            bool converted = false;
            try
            {
                if (bitmapToEncode.BitmapPixelFormat != BitmapPixelFormat.Bgra8
                    || bitmapToEncode.BitmapAlphaMode == BitmapAlphaMode.Straight)
                {
                    bitmapToEncode = SoftwareBitmap.Convert(
                        softwareBitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                    converted = true;
                }

                using var stream = new InMemoryRandomAccessStream();
                BitmapEncoder encoder = BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).GetAwaiter().GetResult();
                encoder.SetSoftwareBitmap(bitmapToEncode);
                encoder.FlushAsync().GetAwaiter().GetResult();

                var bytes = new byte[stream.Size];
                stream.Seek(0);
                using var reader = new DataReader(stream.GetInputStreamAt(0));
                reader.LoadAsync((uint)stream.Size).GetAwaiter().GetResult();
                reader.ReadBytes(bytes);

                return Convert.ToBase64String(bytes);
            }
            finally
            {
                try { bitmapToEncode?.Dispose(); } catch { }
                if (converted)
                {
                    try { softwareBitmap?.Dispose(); } catch { }
                }
            }
        }
#endif
    }
}
