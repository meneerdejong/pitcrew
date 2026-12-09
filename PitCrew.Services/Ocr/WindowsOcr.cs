using System.Runtime.InteropServices;
using PitCrewSharp.Core.Setup.Screen;

namespace PitCrewSharp.Services.Ocr;

/// <summary>
/// Windows' own text recognition (Windows.Media.Ocr, in every Windows 10 and 11), called through its COM interfaces.
///
/// The usual way in is the Windows SDK projection, which needs a Windows-10 target framework for the whole app and ships
/// about 25 MB of projection code; this uses the five interfaces it needs directly. The interface ids and the order of
/// their methods come from Windows' own metadata (C:\Windows\System32\WinMetadata, read 22 November 2026):
/// IOcrEngineStatics 5bffa85a [10 TryCreateFromUserProfileLanguages, 6 get_MaxImageDimension], IOcrEngine [6 RecognizeAsync],
/// IOcrResult [6 get_Lines], IOcrLine [6 get_Words], IOcrWord [6 get_BoundingRect, 7 get_Text], ISoftwareBitmapStatics
/// df0385db [9 CreateCopyFromBuffer], ICryptographicBufferStatics 320b7e22 [9 CreateFromByteArray], IAsyncInfo [7 get_Status];
/// IAsyncOperation&lt;T&gt; [8 GetResults] and IVectorView&lt;T&gt; [6 GetAt, 7 get_Size] are used on the pointer as it comes.
///
/// Windows only. Call it from a worker thread: one picture takes 100-400 ms.
/// </summary>
public static class WindowsOcr
{
    private static readonly Guid IidOcrEngineStatics = new("5bffa85a-3384-3540-9940-699120d428a8");
    private static readonly Guid IidSoftwareBitmapStatics = new("df0385db-672f-4a9d-806e-c2442f343e86");
    private static readonly Guid IidCryptographicBufferStatics = new("320b7e22-3cb0-4cdf-8663-1d28910065eb");
    private static readonly Guid IidAsyncInfo = new("00000036-0000-0000-c000-000000000046");

    private const int Bgra8 = 87;  // BitmapPixelFormat.Bgra8
    private const int AsyncStarted = 0, AsyncCompleted = 1;

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoInitialize(int initType);
    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);
    [DllImport("combase.dll", PreserveSig = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, int length, out IntPtr hstring);
    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);
    [DllImport("combase.dll", PreserveSig = true)]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out int length);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetPtr(IntPtr self, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetUInt(IntPtr self, out uint result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetInt(IntPtr self, out int result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetAt(IntPtr self, uint index, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int GetRect(IntPtr self, out WinRect result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int WithPtr(IntPtr self, IntPtr arg, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int FromBytes(IntPtr self, uint length, byte[] data, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int CopyFromBuffer(IntPtr self, IntPtr buffer, int format, int width, int height, out IntPtr result);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] private delegate int QueryInterface(IntPtr self, ref Guid iid, out IntPtr result);

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect { public float X, Y, Width, Height; }

    private static T Slot<T>(IntPtr obj, int slot) where T : Delegate
    {
        var vtable = Marshal.ReadIntPtr(obj);
        return Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(vtable, slot * IntPtr.Size));
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new InvalidOperationException($"Windows OCR: {what} failed (0x{hr:X8}).");
    }

    private static void Release(IntPtr p)
    {
        if (p != IntPtr.Zero) Marshal.Release(p);
    }

    private static IntPtr Factory(string className, Guid iid)
    {
        Check(WindowsCreateString(className, className.Length, out var name), "class name");
        try
        {
            Check(RoGetActivationFactory(name, ref iid, out var factory), className);
            return factory;
        }
        finally { WindowsDeleteString(name); }
    }

    private static string HString(IntPtr h)
    {
        if (h == IntPtr.Zero) return "";
        var raw = WindowsGetStringRawBuffer(h, out int len);
        var s = Marshal.PtrToStringUni(raw, len);
        WindowsDeleteString(h);
        return s;
    }

    /// <summary>Is Windows OCR there (Windows 10 or later, with at least one OCR language installed)?</summary>
    public static bool Available
    {
        get
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return false;
            try { using var e = new Engine(); return true; }
            catch (Exception) { return false; }
        }
    }

    /// <summary>
    /// Reads the text in a picture of <paramref name="width"/> x <paramref name="height"/> pixels, BGRA, four bytes each,
    /// rows top to bottom. A picture larger than the engine takes is refused; scale it first (<see cref="MaxDimension"/>).
    /// </summary>
    public static ScreenText Read(byte[] bgra, int width, int height, TimeSpan? timeout = null)
    {
        using var engine = new Engine();
        return engine.Read(bgra, width, height, timeout ?? TimeSpan.FromSeconds(10));
    }

    public static int MaxDimension
    {
        get { using var e = new Engine(); return e.MaxDimension; }
    }

    /// <summary>One OCR engine in the language of the Windows profile.</summary>
    private sealed class Engine : IDisposable
    {
        private IntPtr _engine;
        public int MaxDimension { get; }

        public Engine()
        {
            RoInitialize(1);  // multithreaded; "already initialised" is fine
            var statics = Factory("Windows.Media.Ocr.OcrEngine", IidOcrEngineStatics);
            try
            {
                Check(Slot<GetUInt>(statics, 6)(statics, out uint max), "MaxImageDimension");
                MaxDimension = (int)max;
                Check(Slot<GetPtr>(statics, 10)(statics, out _engine), "TryCreateFromUserProfileLanguages");
                if (_engine == IntPtr.Zero) throw new InvalidOperationException("Windows OCR: no OCR language installed.");
            }
            finally { Release(statics); }
        }

        public ScreenText Read(byte[] bgra, int width, int height, TimeSpan timeout)
        {
            if (bgra.Length < width * height * 4) throw new ArgumentException("Picture is shorter than width x height x 4.");
            if (width > MaxDimension || height > MaxDimension)
                throw new ArgumentException($"Picture {width}x{height} is larger than Windows OCR takes ({MaxDimension}).");

            IntPtr crypto = IntPtr.Zero, buffer = IntPtr.Zero, bmpStatics = IntPtr.Zero, bitmap = IntPtr.Zero;
            IntPtr op = IntPtr.Zero, info = IntPtr.Zero, result = IntPtr.Zero, lines = IntPtr.Zero;
            try
            {
                crypto = Factory("Windows.Security.Cryptography.CryptographicBuffer", IidCryptographicBufferStatics);
                Check(Slot<FromBytes>(crypto, 9)(crypto, (uint)(width * height * 4), bgra, out buffer), "CreateFromByteArray");
                bmpStatics = Factory("Windows.Graphics.Imaging.SoftwareBitmap", IidSoftwareBitmapStatics);
                Check(Slot<CopyFromBuffer>(bmpStatics, 9)(bmpStatics, buffer, Bgra8, width, height, out bitmap), "CreateCopyFromBuffer");

                Check(Slot<WithPtr>(_engine, 6)(_engine, bitmap, out op), "RecognizeAsync");
                var iid = IidAsyncInfo;
                Check(Slot<QueryInterface>(op, 0)(op, ref iid, out info), "IAsyncInfo");
                var until = DateTime.UtcNow + timeout;
                while (true)
                {
                    Check(Slot<GetInt>(info, 7)(info, out int status), "Status");
                    if (status == AsyncCompleted) break;
                    if (status != AsyncStarted) throw new InvalidOperationException($"Windows OCR: recognition ended with status {status}.");
                    if (DateTime.UtcNow > until) throw new TimeoutException("Windows OCR took too long.");
                    Thread.Sleep(10);
                }
                Check(Slot<GetPtr>(op, 8)(op, out result), "GetResults");
                Check(Slot<GetPtr>(result, 6)(result, out lines), "Lines");
                return new ScreenText(width, height, ReadLines(lines));
            }
            finally
            {
                Release(lines); Release(result); Release(info); Release(op);
                Release(bitmap); Release(bmpStatics); Release(buffer); Release(crypto);
            }
        }

        private static List<ScreenLine> ReadLines(IntPtr lines)
        {
            var outp = new List<ScreenLine>();
            Check(Slot<GetUInt>(lines, 7)(lines, out uint count), "Lines.Size");
            for (uint i = 0; i < count && i < 2000; i++)
            {
                IntPtr line = IntPtr.Zero, words = IntPtr.Zero;
                try
                {
                    Check(Slot<GetAt>(lines, 6)(lines, i, out line), "Lines.GetAt");
                    Check(Slot<GetPtr>(line, 6)(line, out words), "Words");
                    Check(Slot<GetUInt>(words, 7)(words, out uint n), "Words.Size");
                    var list = new List<ScreenWord>();
                    for (uint k = 0; k < n && k < 500; k++)
                    {
                        IntPtr word = IntPtr.Zero;
                        try
                        {
                            Check(Slot<GetAt>(words, 6)(words, k, out word), "Words.GetAt");
                            Check(Slot<GetRect>(word, 6)(word, out var r), "BoundingRect");
                            Check(Slot<GetPtr>(word, 7)(word, out var text), "Word.Text");
                            list.Add(new ScreenWord(HString(text), r.X, r.Y, r.Width, r.Height));
                        }
                        finally { Release(word); }
                    }
                    outp.Add(new ScreenLine(list));
                }
                finally { Release(words); Release(line); }
            }
            return outp;
        }

        public void Dispose()
        {
            Release(_engine);
            _engine = IntPtr.Zero;
        }
    }
}
