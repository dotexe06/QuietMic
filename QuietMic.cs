// QuietMic - real-time microphone noise canceller for Windows.
// Mic (WASAPI) -> DeepFilterNet (deep_filter.dll) -> gate -> output device (e.g. VB-CABLE).
// Targets the C# 5 compiler that ships with Windows, so no SDK is needed.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace QuietMic
{
    // ---------------------------------------------------------------- WASAPI

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        void GetCount(out uint count);
        void Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        void Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object obj);
        void OpenPropertyStore(int access, out IPropertyStore store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out int state);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey { public Guid FmtId; public int Pid; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct PropVariant
    {
        [FieldOffset(0)] public ushort Vt;
        [FieldOffset(8)] public IntPtr Ptr;
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient
    {
        void Initialize(int shareMode, uint flags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long defaultPeriod, out long minPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioCaptureClient
    {
        void GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePos, out ulong qpcPos);
        void ReleaseBuffer(uint frames);
        void GetNextPacketSize(out uint frames);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient
    {
        void GetBuffer(uint frames, out IntPtr data);
        void ReleaseBuffer(uint frames, uint flags);
    }

    class AudioDevice
    {
        public string Id;
        public string Name;
        // VB-CABLE's playback side is "CABLE Input" or "Speakers", depending on the version.
        public bool IsCable
        {
            get
            {
                return Name.IndexOf("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase) >= 0
                    && Name.Replace(" ", "").IndexOf("16ch", StringComparison.OrdinalIgnoreCase) < 0;
            }
        }
        public override string ToString() { return Name; }
    }

    static class Wasapi
    {
        public const int Render = 0, Capture = 1;
        const uint EventCallback = 0x00040000;
        const uint AutoConvert = 0x80000000;
        const uint SrcQuality = 0x08000000;

        [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant pv);

        public static List<AudioDevice> List(int flow)
        {
            var result = new List<AudioDevice>();
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            IMMDeviceCollection col;
            en.EnumAudioEndpoints(flow, 1, out col);
            uint n;
            col.GetCount(out n);
            for (uint i = 0; i < n; i++)
            {
                IMMDevice d;
                col.Item(i, out d);
                var dev = new AudioDevice();
                d.GetId(out dev.Id);
                dev.Name = NameOf(d);
                result.Add(dev);
            }
            return result;
        }

        public static string DefaultId(int flow)
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            IMMDevice d;
            if (en.GetDefaultAudioEndpoint(flow, 0, out d) != 0 || d == null) return null;
            string id;
            d.GetId(out id);
            return id;
        }

        static string NameOf(IMMDevice d)
        {
            IPropertyStore store;
            d.OpenPropertyStore(0, out store);
            var key = new PropertyKey();
            key.FmtId = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"); // PKEY_Device_FriendlyName
            key.Pid = 14;
            PropVariant pv;
            store.GetValue(ref key, out pv);
            string name = pv.Vt == 31 ? Marshal.PtrToStringUni(pv.Ptr) : "Unknown device";
            PropVariantClear(ref pv);
            return name;
        }

        // Opens a shared-mode 48 kHz float stream; Windows converts to the device's own format.
        public static IAudioClient Open(string id, int channels, int bufferMs, IntPtr evt)
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            IMMDevice d;
            en.GetDevice(id, out d);
            var iid = typeof(IAudioClient).GUID;
            object o;
            d.Activate(ref iid, 23, IntPtr.Zero, out o);
            var client = (IAudioClient)o;

            IntPtr fmt = Marshal.AllocHGlobal(18);
            try
            {
                Marshal.WriteInt16(fmt, 0, 3); // IEEE float
                Marshal.WriteInt16(fmt, 2, (short)channels);
                Marshal.WriteInt32(fmt, 4, Engine.Rate);
                Marshal.WriteInt32(fmt, 8, Engine.Rate * channels * 4);
                Marshal.WriteInt16(fmt, 12, (short)(channels * 4));
                Marshal.WriteInt16(fmt, 14, 32);
                Marshal.WriteInt16(fmt, 16, 0);
                uint flags = AutoConvert | SrcQuality;
                if (evt != IntPtr.Zero) flags |= EventCallback;
                client.Initialize(0, flags, bufferMs * 10000L, 0, fmt, IntPtr.Zero);
            }
            finally { Marshal.FreeHGlobal(fmt); }
            if (evt != IntPtr.Zero) client.SetEventHandle(evt);
            return client;
        }

        public static T Service<T>(IAudioClient client)
        {
            var iid = typeof(T).GUID;
            object o;
            client.GetService(ref iid, out o);
            return (T)o;
        }
    }

    // ---------------------------------------------------------- DeepFilterNet

    // Hosts the DeepFilterNet LADSPA plugin. Its worker thread never exits,
    // so one instance is created per process and reused.
    class DeepFilter
    {
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr LoadLibraryW(string path);
        [DllImport("kernel32", CharSet = CharSet.Ansi, SetLastError = true)]
        static extern IntPtr GetProcAddress(IntPtr module, string name);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr DescriptorFn(ulong index);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr InstantiateFn(IntPtr desc, ulong rate);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void ConnectFn(IntPtr handle, ulong port, IntPtr data);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void ActivateFn(IntPtr handle);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void RunFn(IntPtr handle, ulong samples);

        // The plugin adds 10 ms of delay after each slow frame and aborts the whole
        // process at 1 s. Track that delay and start a fresh instance well before then.
        const int MaxSlowFrames = 20;
        readonly Stopwatch timer = new Stopwatch();
        int slowFrames, sinceChange;
        public int Resets;

        IntPtr descriptor, handle, inBuf, outBuf, controls;
        RunFn run;
        float[] last = new float[6];

        public static string DllPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "deep_filter.dll"); }
        }

        public DeepFilter()
        {
            if (!File.Exists(DllPath))
                throw new FileNotFoundException("The AI model file deep_filter.dll is missing from the app folder.");
            IntPtr lib = LoadLibraryW(DllPath);
            if (lib == IntPtr.Zero)
                throw new Exception("Could not load deep_filter.dll (Windows error " + Marshal.GetLastWin32Error() + ").");
            IntPtr entry = GetProcAddress(lib, "ladspa_descriptor");
            if (entry == IntPtr.Zero) throw new Exception("deep_filter.dll is not a LADSPA plugin.");
            IntPtr desc = Fn<DescriptorFn>(entry)(0); // 0 = mono
            if (desc == IntPtr.Zero) throw new Exception("deep_filter.dll has no mono plugin.");
            if (Marshal.ReadInt32(desc, 48) != 8) throw new Exception("Unexpected deep_filter.dll version.");

            descriptor = desc;
            run = Fn<RunFn>(Marshal.ReadIntPtr(desc, 112));
            inBuf = Marshal.AllocHGlobal(Engine.Frame * 4);
            outBuf = Marshal.AllocHGlobal(Engine.Frame * 4);
            controls = Marshal.AllocHGlobal(6 * 4);
            // attenuation limit, min / max ERB / max DF thresholds, buffer frames, post-filter
            Marshal.Copy(new float[] { 100f, -15f, 35f, 35f, 0f, 0f }, 0, controls, 6);

            NewInstance();
        }

        void NewInstance()
        {
            handle = Fn<InstantiateFn>(Marshal.ReadIntPtr(descriptor, 88))(descriptor, Engine.Rate);
            if (handle == IntPtr.Zero) throw new Exception("The AI model failed to start.");
            var connect = Fn<ConnectFn>(Marshal.ReadIntPtr(descriptor, 96));
            connect(handle, 0, inBuf);
            connect(handle, 1, outBuf);
            for (int i = 0; i < 6; i++) connect(handle, (ulong)(2 + i), IntPtr.Add(controls, i * 4));
            IntPtr activate = Marshal.ReadIntPtr(descriptor, 104);
            if (activate != IntPtr.Zero) Fn<ActivateFn>(activate)(handle);
            slowFrames = sinceChange = 0;
        }

        static T Fn<T>(IntPtr p) { return (T)(object)Marshal.GetDelegateForFunctionPointer(p, typeof(T)); }

        public void Process(float[] input, float[] output, float attenuationDb, bool extraClean)
        {
            last[0] = attenuationDb; last[1] = -15f; last[2] = 35f; last[3] = 35f; last[4] = 0f;
            last[5] = extraClean ? 0.03f : 0f;
            Marshal.Copy(last, 0, controls, 6);
            Marshal.Copy(input, 0, inBuf, Engine.Frame);
            timer.Restart();
            run(handle, (ulong)Engine.Frame);
            double ms = timer.Elapsed.TotalMilliseconds;
            Marshal.Copy(outBuf, output, 0, Engine.Frame);

            sinceChange++;
            if (ms >= 10) { slowFrames++; sinceChange = 0; }
            else if (slowFrames > 0 && ms < 5 && sinceChange > 1000) { slowFrames--; sinceChange = 0; }
            if (slowFrames >= MaxSlowFrames) { Resets++; NewInstance(); }
        }
    }

    // Mutes everything quieter than a chosen level: leftover clicks between words and,
    // with a higher level, voices that are far from the microphone.
    class Gate
    {
        public const float QuietDb = -48f;
        const int OpenFrames = 2;   // a click is shorter than two 10 ms frames
        const int HoldFrames = 25;
        int loud, hold;
        float gain;
        float[] previous = new float[Engine.Frame];

        // Delays audio by one frame so the start of a word is not cut off.
        public void Process(float[] buf, bool enabled, float openDb)
        {
            float rms = Engine.Rms(buf);
            float open = (float)Math.Pow(10, openDb / 20), close = open * 0.56f; // 5 dB lower
            if (rms > open) loud++; else loud = 0;
            if (loud >= OpenFrames) hold = HoldFrames;
            else if (hold > 0 && rms < close) hold--;
            float target = !enabled || hold > 0 ? 1f : 0f;
            float step = (target > gain ? 1f : -0.1f) / Engine.Frame;
            for (int i = 0; i < Engine.Frame; i++)
            {
                if (gain != target)
                {
                    gain += step;
                    if ((step > 0 && gain > target) || (step < 0 && gain < target)) gain = target;
                }
                float x = previous[i];
                previous[i] = buf[i];
                buf[i] = x * gain;
            }
        }

        // Slider 0 = off, 1-100 = -45 to -15 dB.
        public static float DistanceDb(int slider) { return slider == 0 ? QuietDb : -45f + 0.3f * slider; }
    }
    // Bass, clarity and treble. Each filter is a standard "cookbook" biquad.
    class Tone
    {
        class Biquad
        {
            double b0 = 1, b1, b2, a1, a2, x1, x2, y1, y2;

            public void Design(int kind, double freq, double db) // -1 low shelf, 0 peak, 1 high shelf
            {
                double A = Math.Pow(10, db / 40), w = 2 * Math.PI * freq / Engine.Rate;
                double cos = Math.Cos(w), sin = Math.Sin(w), a0;
                if (kind == 0)
                {
                    double alpha = sin / (2 * 0.9);
                    b0 = 1 + alpha * A; b1 = -2 * cos; b2 = 1 - alpha * A;
                    a0 = 1 + alpha / A; a1 = -2 * cos; a2 = 1 - alpha / A;
                }
                else
                {
                    double c = -kind * cos, k = 2 * Math.Sqrt(A) * sin / 2 * Math.Sqrt(2);
                    b0 = A * ((A + 1) - (A - 1) * c + k);
                    b1 = -kind * 2 * A * ((A - 1) - (A + 1) * c);
                    b2 = A * ((A + 1) - (A - 1) * c - k);
                    a0 = (A + 1) + (A - 1) * c + k;
                    a1 = kind * 2 * ((A - 1) + (A + 1) * c);
                    a2 = (A + 1) + (A - 1) * c - k;
                }
                b0 /= a0; b1 /= a0; b2 /= a0; a1 /= a0; a2 /= a0;
            }

            public double Next(double x)
            {
                double y = b0 * x + b1 * x1 + b2 * x2 - a1 * y1 - a2 * y2;
                x2 = x1; x1 = x; y2 = y1; y1 = y;
                return y;
            }
        }

        readonly Biquad low = new Biquad(), mid = new Biquad(), high = new Biquad();
        float bass, clarity, treble;

        public void Process(float[] buf, float bassDb, float clarityDb, float trebleDb)
        {
            if (bassDb != bass) low.Design(-1, 180, bass = bassDb);
            if (clarityDb != clarity) mid.Design(0, 2800, clarity = clarityDb);
            if (trebleDb != treble) high.Design(1, 6000, treble = trebleDb);
            for (int i = 0; i < buf.Length; i++)
            {
                double x = high.Next(mid.Next(low.Next(buf[i] + 1e-20)));
                // Round off peaks above 0.8 so boosting cannot cause harsh clipping.
                double m = Math.Abs(x);
                if (m > 0.8) x = Math.Sign(x) * (0.8 + 0.19 * Math.Tanh((m - 0.8) / 0.19));
                buf[i] = (float)x;
            }
        }
    }

    // Changes pitch and voice size separately. The voice is cut into short grains, one per
    // vibration of the vocal cords. Spacing the grains differently changes the pitch;
    // stretching each grain changes the apparent size of the speaker (PSOLA).
    // Adds 25 ms of delay while shifting, and none while off.
    class VoiceChanger
    {
        public const int None = 0, Robot = 1, Radio = 2, Alien = 4, Cave = 8, Whisper = 16, Shaky = 32,
            Rasp = 64, Muffled = 128, Warm = 256; // can be added together
        const int Size = 8192, Mask = Size - 1, Delay = 1200;
        const int Hop = 240;                            // grain spacing for sounds without pitch, like "s"
        const int Down = 4, MinLag = 24, MaxLag = 171;  // 500 to 70 Hz, at a quarter of the sample rate
        const int Window = 300, LowSize = 1024;
        const double RobotHz = 110;

        struct Mark { public long At; public double Period; public bool Voiced; }

        readonly float[] x = new float[Size], sum = new float[Size], low = new float[LowSize];
        readonly double[] lin = new double[Window + MaxLag + 1], score = new double[MaxLag + 2];
        readonly Mark[] marks = new Mark[128];
        long now, markCount, lowCount;
        double lp1, lp2, period, nextGrain;
        bool voiced, active;
        int sign;

        readonly float[] echo = new float[288]; // 6 ms, gives the robot its metallic ring
        int echoAt;
        double hp1, hp2, rl1, rl2;
        float shiftMix, robotMix, radioMix, alienMix, caveMix, whisperMix, maskMix, warmMix;
        readonly float[] tube = new float[130]; // 2.7 ms, the hollow sound of a mask
        int tubeAt;
        double mk1, mk2, warm;
        bool weak;
        double buzz, shake, wh1, wh2;
        readonly Random random = new Random();
        readonly float[][] walls = { new float[2399], new float[2851], new float[3307], new float[3793] }; // 50 to 79 ms
        readonly float[] damp = new float[4];
        readonly int[] wallAt = new int[4];

        // pitch and size are ratios: pitch 2 = one octave up, size 1.2 = a 20 % bigger speaker.
        public void Process(float[] buf, float pitch, float size, int effect)
        {
            bool shift = pitch != 1f || size != 1f || (effect & (Robot | Whisper | Shaky | Rasp)) != 0;
            if (shift || shiftMix > 0)
            {
                if (!active) Reset();
                shake = (shake + 2 * Math.PI * 6 * buf.Length / Engine.Rate) % (2 * Math.PI);
                double p = (effect & Shaky) != 0 ? pitch * Math.Pow(2, Math.Sin(shake) / 12) : pitch;
                Shift(buf, p, 1.0 / size, effect, shift);
            }
            else active = false;
            if ((effect & Whisper) != 0 || whisperMix > 0) Thin(buf, (effect & Whisper) != 0);
            if ((effect & Robot) != 0 || robotMix > 0) Ring(buf, (effect & Robot) != 0);
            if ((effect & Alien) != 0 || alienMix > 0) Buzz(buf, (effect & Alien) != 0);
            if ((effect & Muffled) != 0 || maskMix > 0) Muffle(buf, (effect & Muffled) != 0);
            if ((effect & Warm) != 0 || warmMix > 0) Warmth(buf, (effect & Warm) != 0);
            if ((effect & Radio) != 0 || radioMix > 0) Narrow(buf, (effect & Radio) != 0);
            if ((effect & Cave) != 0 || caveMix > 0) Reverb(buf, (effect & Cave) != 0);
        }

        static float Ramp(float mix, bool on) { return on ? Math.Min(1f, mix + 1f / Engine.Frame) : Math.Max(0f, mix - 1f / Engine.Frame); }

        void Reset()
        {
            Array.Clear(x, 0, Size); Array.Clear(sum, 0, Size); Array.Clear(low, 0, LowSize);
            now = Size; lowCount = LowSize; markCount = 0;
            lp1 = lp2 = 0; voiced = false; period = Hop; nextGrain = now;
            AddMark(now, Hop, false);
            active = true;
        }

        void AddMark(long at, double p, bool v)
        {
            var m = new Mark(); m.At = at; m.Period = p; m.Voiced = v;
            marks[markCount++ % marks.Length] = m;
        }

        void Shift(float[] buf, double pitch, double stretch, int effect, bool on)
        {
            long start = now;
            foreach (float v in buf)
            {
                x[now & Mask] = v;
                lp1 += (v - lp1) * 0.11; lp2 += (lp1 - lp2) * 0.11; // about 900 Hz
                if (now % Down == 0) low[lowCount++ % LowSize] = (float)lp2;
                now++;
            }
            FindPitch();
            FindMarks();
            AddGrains(start, pitch, stretch, (effect & Robot) != 0, (effect & Whisper) != 0, (effect & Rasp) != 0);
            for (int i = 0; i < buf.Length; i++)
            {
                long at = (start + i) & Mask;
                shiftMix = Ramp(shiftMix, on);
                buf[i] += (sum[at] - buf[i]) * shiftMix;
                sum[at] = 0;
            }
        }

        // Compares the last 25 ms with slightly older sound to find how often it repeats.
        void FindPitch()
        {
            for (int i = 0; i < lin.Length; i++) lin[i] = low[(lowCount - lin.Length + i) % LowSize];
            int first = MaxLag + 1;
            double e0 = 1e-12, all = 0, best = 0;
            for (int i = first; i < lin.Length; i++) e0 += lin[i] * lin[i];
            for (int i = 1; i <= Window * Down; i++) { double v = x[(now - i) & Mask]; all += v * v; }
            bool was = voiced;
            voiced = false;
            if (e0 / Window < 1e-7 || e0 * Down < 0.06 * all) return; // silence or hiss
            for (int lag = MinLag - 1; lag <= MaxLag + 1; lag++)
            {
                double c = 0, e = 1e-12;
                for (int i = first; i < lin.Length; i++) { double v = lin[i - lag]; c += lin[i] * v; e += v * v; }
                score[lag] = c / Math.Sqrt(e0 * e);
            }
            for (int lag = MinLag; lag <= MaxLag; lag++) if (IsPeak(lag)) best = Math.Max(best, score[lag]);
            if (best < (was ? 0.5 : 0.62)) return;
            // The shortest good match, or the pitch would sometimes be an octave too low.
            for (int lag = MinLag; lag <= MaxLag; lag++)
            {
                if (!IsPeak(lag) || score[lag] < best * 0.9) continue;
                double a = score[lag - 1], b = score[lag], c = score[lag + 1], d = a - 2 * b + c;
                period = (lag + (d < 0 ? 0.5 * (a - c) / d : 0)) * Down;
                voiced = true;
                return;
            }
        }

        bool IsPeak(int lag) { return score[lag] >= score[lag - 1] && score[lag] >= score[lag + 1]; }

        // Marks the same point in every vibration, so grains line up when moved.
        void FindMarks()
        {
            while (true)
            {
                Mark last = marks[(markCount - 1) % marks.Length];
                if (!voiced)
                {
                    if (last.At + 2 * Hop > now) return;
                    AddMark(last.At + Hop, Hop, false);
                    continue;
                }
                if (last.At + 1.7 * period + 4 > now) return;
                long at = last.At;
                double best = double.MinValue;
                if (!last.Voiced)
                {
                    for (long c = last.At + 1; c <= last.At + (long)period; c++)
                    {
                        float v = x[c & Mask];
                        if (Math.Abs(v) > best) { best = Math.Abs(v); at = c; sign = v < 0 ? -1 : 1; }
                    }
                }
                else
                {
                    int half = (int)(period / 2);
                    long from = last.At + (long)(0.8 * period), to = last.At + (long)(1.2 * period);
                    double peak = 1e-9;
                    for (long c = from; c <= to; c++) peak = Math.Max(peak, Math.Abs(x[c & Mask]));
                    for (long c = from; c <= to; c++)
                    {
                        double s = 0, e = 1e-12, f = 1e-12;
                        for (int k = -half; k <= half; k += 2)
                        {
                            double a = x[(last.At + k) & Mask], b = x[(c + k) & Mask];
                            s += a * b; e += b * b; f += a * a;
                        }
                        // The small bonus keeps marks from slowly drifting off the peaks.
                        s = s / Math.Sqrt(e * f) + 0.1 * sign * x[c & Mask] / peak;
                        if (s > best) { best = s; at = c; }
                    }
                }
                AddMark(at, period, true);
            }
        }

        void AddGrains(long start, double pitch, double stretch, bool robot, bool whisper, bool rasp)
        {
            while (true)
            {
                // Nearest mark to the wanted moment whose grain has fully arrived.
                double want = nextGrain - Delay, nearest = double.MaxValue;
                var m = new Mark();
                for (long i = markCount - 1; i >= 0 && i > markCount - marks.Length; i--)
                {
                    Mark c = marks[i % marks.Length];
                    if (c.At + c.Period + 3 > now) continue;
                    double d = Math.Abs(c.At - want);
                    if (d >= nearest) break;
                    nearest = d; m = c;
                }
                bool v = m.Voiced;
                double p = v ? m.Period : Hop, centre = v ? m.At : Math.Min(want, now - Hop - 3);
                double right = p / stretch;
                if (nextGrain - right >= now) return;
                double left = Math.Min(right, nextGrain - start); // the past is already playing
                double step = !v ? Hop : robot ? Engine.Rate / (RobotHz * pitch) : p / pitch;
                // Grains at random moments have no pitch left, only breath.
                if (v && whisper) step = 96 + 144 * random.NextDouble();
                double gain = (v && whisper && random.Next(2) == 0 ? -1 : 1) * Math.Sqrt(step * stretch / p); // keeps the loudness the same
                if (v && rasp)
                {
                    // Uneven vibrations, every second one weaker, are what makes a voice gravelly.
                    weak = !weak;
                    gain *= (weak ? 0.68 : 1.25) + 0.2 * (random.NextDouble() - 0.5);
                    step *= 1 + 0.05 * (random.NextDouble() - 0.5);
                }
                long end = (long)Math.Floor(nextGrain + right);
                for (long i = (long)Math.Ceiling(nextGrain - left); i <= end; i++)
                {
                    double d = i - nextGrain;
                    double w = 0.5 + 0.5 * Math.Cos(Math.PI * d / (d < 0 ? left : right));
                    sum[i & Mask] += (float)(gain * w * Read(centre + d * stretch));
                }
                nextGrain += step;
            }
        }

        double Read(double at)
        {
            long i = (long)Math.Floor(at);
            double p = at - i, z = x[(i - 1) & Mask], a = x[i & Mask], b = x[(i + 1) & Mask], c = x[(i + 2) & Mask];
            double m0 = (b - z) / 2, m1 = (c - a) / 2;
            return a + p * (m0 + p * (3 * (b - a) - 2 * m0 - m1 + p * (2 * (a - b) + m0 + m1)));
        }

        void Ring(float[] buf, bool on)
        {
            for (int i = 0; i < buf.Length; i++)
            {
                robotMix = Ramp(robotMix, on);
                float y = buf[i] + 0.55f * echo[echoAt] + 1e-20f;
                echo[echoAt] = y;
                echoAt = (echoAt + 1) % echo.Length;
                buf[i] += (0.8f * y - buf[i]) * robotMix;
            }
            if (robotMix == 0) Array.Clear(echo, 0, echo.Length);
        }

        // A real whisper has little below 500 Hz.
        void Thin(float[] buf, bool on)
        {
            for (int i = 0; i < buf.Length; i++)
            {
                whisperMix = Ramp(whisperMix, on);
                double v = buf[i] + 1e-20;
                wh1 += (v - wh1) * 0.063; v -= wh1;
                wh2 += (v - wh2) * 0.063; v -= wh2;
                buf[i] += (float)(1.4 * v - buf[i]) * whisperMix;
            }
        }

        void Muffle(float[] buf, bool on)
        {
            for (int i = 0; i < buf.Length; i++)
            {
                maskMix = Ramp(maskMix, on);
                float y = buf[i] + 0.6f * tube[tubeAt] + 1e-20f;
                tube[tubeAt] = y;
                tubeAt = (tubeAt + 1) % tube.Length;
                mk1 += (y - mk1) * 0.3; mk2 += (mk1 - mk2) * 0.3; // dulls everything above about 2.7 kHz
                buf[i] += (float)(0.85 * mk2 - buf[i]) * maskMix;
            }
            if (maskMix == 0) Array.Clear(tube, 0, tube.Length);
        }

        // More low end and gentle saturation, like talking close to a studio microphone.
        void Warmth(float[] buf, bool on)
        {
            for (int i = 0; i < buf.Length; i++)
            {
                warmMix = Ramp(warmMix, on);
                warm += (buf[i] + 1e-20 - warm) * 0.026; // 200 Hz
                double y = 0.75 * Math.Tanh(1.3 * (buf[i] + 0.8 * warm));
                buf[i] += (float)(y - buf[i]) * warmMix;
            }
        }

        void Buzz(float[] buf, bool on)
        {
            for (int i = 0; i < buf.Length; i++)
            {
                alienMix = Ramp(alienMix, on);
                buzz += 2 * Math.PI * 45 / Engine.Rate;
                if (buzz > 2 * Math.PI) buzz -= 2 * Math.PI;
                buf[i] += (float)(1.35 * Math.Sin(buzz) * buf[i] - buf[i]) * alienMix;
            }
        }

        // Four echoes of different lengths, each repeat duller than the last.
        void Reverb(float[] buf, bool on)
        {
            for (int i = 0; i < buf.Length; i++)
            {
                caveMix = Ramp(caveMix, on);
                float wet = 0;
                for (int k = 0; k < 4; k++)
                {
                    float e = walls[k][wallAt[k]];
                    damp[k] += (e - damp[k]) * 0.4f;
                    walls[k][wallAt[k]] = buf[i] + 0.78f * damp[k] + 1e-20f;
                    wallAt[k] = (wallAt[k] + 1) % walls[k].Length;
                    wet += e;
                }
                buf[i] += (0.75f * buf[i] + 0.22f * wet - buf[i]) * caveMix;
            }
            if (caveMix == 0) foreach (var w in walls) Array.Clear(w, 0, w.Length);
        }

        // Keeps about 400-2800 Hz and overdrives it, like a walkie-talkie.
        void Narrow(float[] buf, bool on)
        {
            for (int i = 0; i < buf.Length; i++)
            {
                radioMix = Ramp(radioMix, on);
                double v = buf[i] + 1e-20;
                hp1 += (v - hp1) * 0.051; v -= hp1;
                hp2 += (v - hp2) * 0.051; v -= hp2;
                rl1 += (v - rl1) * 0.307; rl2 += (rl1 - rl2) * 0.307;
                buf[i] += (float)(0.35 * Math.Tanh(rl2 * 7) - buf[i]) * radioMix;
            }
        }
    }

    class VoicePreset
    {
        public readonly string Name;
        public readonly int Pitch, Size, Effect; // pitch and size in semitones
        VoicePreset(string name, int pitch, int size, int effect) { Name = name; Pitch = pitch; Size = size; Effect = effect; }
        public override string ToString() { return Name; }

        public static readonly VoicePreset[] All = {
            new VoicePreset("Off", 0, 0, VoiceChanger.None),
            new VoicePreset("Slightly deeper", -2, 1, VoiceChanger.None),
            new VoicePreset("Deeper", -4, 2, VoiceChanger.None),
            new VoicePreset("Giant", -12, 6, VoiceChanger.None),
            new VoicePreset("Monster", -8, 5, VoiceChanger.None),
            new VoicePreset("Demon", -7, 3, VoiceChanger.Alien),
            new VoicePreset("Slightly higher", 2, -1, VoiceChanger.None),
            new VoicePreset("Higher", 5, -2, VoiceChanger.None),
            new VoicePreset("Child", 8, -3, VoiceChanger.None),
            new VoicePreset("Chipmunk", 10, -5, VoiceChanger.None),
            new VoicePreset("Helium", 3, -6, VoiceChanger.None),
            new VoicePreset("Shaky", 0, -1, VoiceChanger.Shaky),
            new VoicePreset("Whisper", 0, 0, VoiceChanger.Whisper),
            new VoicePreset("Ghost", 0, 2, VoiceChanger.Whisper | VoiceChanger.Cave),
            new VoicePreset("Robot", 0, 0, VoiceChanger.Robot),
            new VoicePreset("Giant robot", -7, 4, VoiceChanger.Robot),
            new VoicePreset("Alien", 4, -3, VoiceChanger.Alien),
            new VoicePreset("Radio", 0, 0, VoiceChanger.Radio),
            new VoicePreset("Cave", 0, 0, VoiceChanger.Cave),
            new VoicePreset("Movie trailer", -5, 3, VoiceChanger.Rasp | VoiceChanger.Warm),
            new VoicePreset("Action hero", -3, 1, VoiceChanger.Rasp),
            new VoicePreset("Masked villain", -5, 2, VoiceChanger.Muffled),
            new VoicePreset("Old wizard", -2, 1, VoiceChanger.Rasp | VoiceChanger.Shaky),
            new VoicePreset("Evil witch", 5, -2, VoiceChanger.Rasp | VoiceChanger.Shaky),
            new VoicePreset("Cartoon sidekick", 7, 2, VoiceChanger.None),
            new VoicePreset("Custom", 0, 0, VoiceChanger.None) }; // Off is first and Custom is last

        public static int Find(string name)
        {
            for (int i = 0; i < All.Length; i++) if (All[i].Name == name) return i;
            return 0;
        }
        public static float Ratio(int semitones) { return semitones == 0 ? 1f : (float)Math.Pow(2, semitones / 12.0); }
    }

    // Speeds audio up or slows it down very slightly (cubic interpolation), so a queue
    // can be shortened or lengthened without cutting anything out.
    class Stretcher
    {
        readonly float[] h = new float[4]; // the last four input samples
        double pos; // 0..1 between h[1] and h[2]

        public int Process(float[] input, double speed, float[] output)
        {
            int n = 0;
            foreach (float x in input)
            {
                h[0] = h[1]; h[1] = h[2]; h[2] = h[3]; h[3] = x;
                while (pos < 1)
                {
                    double p = pos, a = h[1], b = h[2];
                    double m0 = (h[2] - h[0]) / 2, m1 = (h[3] - h[1]) / 2;
                    double y = a + p * (m0 + p * (3 * (b - a) - 2 * m0 - m1 + p * (2 * (a - b) + m0 + m1)));
                    output[n++] = (float)y;
                    pos += speed;
                }
                pos -= 1;
            }
            return n;
        }
    }

    // One playback device being fed 10 ms frames.
    class Playback
    {
        const int Ms = Engine.Rate / 1000;
        readonly IAudioClient client;
        readonly IAudioRenderClient ren;
        readonly uint size;
        readonly Stretcher stretcher = new Stretcher();
        readonly float[] mono2 = new float[Engine.Frame + 32];
        readonly float[] stereo = new float[(Engine.Frame + 32) * 2];
        int written;
        int reserve = 35 * Ms; // sound kept queued; grows if this PC turns out to stall
        double average;
        public int Skips;

        public Playback(string id)
        {
            client = Wasapi.Open(id, 2, 300, IntPtr.Zero);
            ren = Wasapi.Service<IAudioRenderClient>(client);
            client.GetBufferSize(out size);
            Silence(reserve);
            average = reserve;
            client.Start();
        }

        void Silence(int frames)
        {
            IntPtr p;
            ren.GetBuffer((uint)frames, out p);
            ren.ReleaseBuffer((uint)frames, 2);
        }

        public void Write(float[] mono)
        {
            uint queued;
            client.GetCurrentPadding(out queued);
            if (queued == 0)
            {
                if (written > 10) { Skips++; reserve = Math.Min(reserve + 20 * Ms, 95 * Ms); }
                Silence(reserve - 10 * Ms);
                queued = (uint)(reserve - 10 * Ms);
                average = queued;
            }
            // Only reached if the device stops playing altogether.
            if (queued + mono2.Length > size) { Skips++; return; }

            // Late sound is kept and caught up at most 1.5 % faster. This also absorbs the
            // small speed difference between the mic's clock and the output's clock.
            average += (queued - average) * 0.05;
            double off = average - reserve;
            double speed = Math.Abs(off) < 6 * Ms ? 1 : 1 + Math.Max(-0.015, Math.Min(0.015, off / (40.0 * Ms) * 0.015));
            int n = stretcher.Process(mono, speed, mono2);
            for (int i = 0; i < n; i++)
            {
                float v = Math.Max(-1f, Math.Min(1f, mono2[i]));
                stereo[2 * i] = v;
                stereo[2 * i + 1] = v;
            }
            IntPtr dst;
            ren.GetBuffer((uint)n, out dst);
            Marshal.Copy(stereo, 0, dst, 2 * n);
            ren.ReleaseBuffer((uint)n, 0);
            written++;
        }

        public void Close()
        {
            try { client.Stop(); } catch (Exception) { }
            Marshal.ReleaseComObject(ren);
            Marshal.ReleaseComObject(client);
        }
    }
    // ---------------------------------------------------------------- Engine

    class Engine
    {
        public const int Rate = 48000;
        public const int Frame = 480; // 10 ms

        [DllImport("avrt.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr AvSetMmThreadCharacteristicsW(string task, ref uint index);
        [DllImport("avrt.dll")]
        static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);

        // Set by the UI, read by the audio thread.
        public volatile bool Bypass, Mute;
        public volatile bool TestTone, TestMute; // test commands only
        public volatile int TestStallMs;
        public volatile bool ExtraClean;
        public volatile bool UseGate = true;
        public volatile float AttenuationDb = 100f;
        public volatile float BassDb, ClarityDb, TrebleDb, GateDb = Gate.QuietDb;
        public volatile float VoicePitch = 1f, VoiceSize = 1f;
        public volatile int VoiceEffect;

        // Written by the audio thread, read by the UI.
        public volatile float InLevel, OutLevel, VoiceLevel, ProcessMs;
        public volatile float ToneLevel; // 1 kHz part of the input, --listen-test only
        public volatile int FramesDone, Skips;
        public volatile string Error;

        readonly DeepFilter filter;
        Thread thread;
        class StopFlag { public volatile bool Set; }
        StopFlag stop = new StopFlag(); // one per run, so a stuck old run can never be revived by the next

        readonly object recLock = new object();
        List<float> recRaw, recClean;
        int recWanted;

        public Engine(DeepFilter f) { filter = f; } // null = pass-through (engine test only)

        public bool Running { get { return thread != null && thread.IsAlive; } }

        public void Start(string micId, string outId)
        {
            Stop();
            var flag = stop = new StopFlag();
            Error = null;
            FramesDone = Skips = 0;
            thread = new Thread(delegate() { Run(micId, outId, flag); });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.MTA);
            thread.Start();
        }

        public void Stop()
        {
            Listen(null);
            stop.Set = true;
            if (thread != null) thread.Join(2000);
            thread = null;
            InLevel = OutLevel = 0;
        }

        // Live listening: a second copy of the output. It is opened on another thread, and
        // its failures are kept separate, so it can never disturb the main output.
        readonly object listenLock = new object();
        Playback listener;
        int listenTicket;
        public volatile string ListenError;

        public void Listen(string deviceId) // null = off
        {
            Playback old;
            int ticket;
            lock (listenLock) { old = listener; listener = null; ticket = ++listenTicket; ListenError = null; }
            if (old == null && deviceId == null) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                if (old != null) old.Close();
                if (deviceId == null) return;
                try
                {
                    var p = new Playback(deviceId);
                    bool current;
                    lock (listenLock) { current = ticket == listenTicket; if (current) listener = p; }
                    if (!current) p.Close();
                }
                catch (Exception ex) { lock (listenLock) { if (ticket == listenTicket) ListenError = Explain(ex); } }
            });
        }

        void FeedListener(float[] frame)
        {
            lock (listenLock)
            {
                if (listener == null) return;
                try { listener.Write(frame); }
                catch (Exception ex)
                {
                    var dead = listener;
                    listener = null;
                    ListenError = Explain(ex);
                    ThreadPool.QueueUserWorkItem(delegate { dead.Close(); });
                }
            }
        }

        public void Record(int seconds)
        {
            lock (recLock)
            {
                recWanted = seconds * Rate;
                recRaw = new List<float>(recWanted);
                recClean = new List<float>(recWanted);
            }
        }

        public void CancelRecording() { lock (recLock) { recWanted = 0; } }

        // Returns true once the requested recording is complete.
        public bool TakeRecording(out float[] raw, out float[] clean)
        {
            raw = clean = null;
            lock (recLock)
            {
                if (recWanted == 0 || recRaw.Count < recWanted) return false;
                raw = recRaw.ToArray();
                clean = recClean.ToArray();
                recWanted = 0;
                recRaw = recClean = null;
                return true;
            }
        }

        static float OneKilohertz(float[] b)
        {
            double c = 0, s = 0;
            for (int i = 0; i < b.Length; i++) { double w = i * 2 * Math.PI * 1000 / Rate; c += b[i] * Math.Cos(w); s += b[i] * Math.Sin(w); }
            return (float)(Math.Sqrt(2 * (c * c + s * s)) / b.Length);
        }

        public static float Rms(float[] b)
        {
            double s = 0;
            for (int i = 0; i < b.Length; i++) s += b[i] * b[i];
            return (float)Math.Sqrt(s / b.Length);
        }

        // A broken sample from a driver would otherwise stay in the filters for good.
        public static void Clean(float[] b)
        {
            for (int i = 0; i < b.Length; i++) if (!(Math.Abs(b[i]) <= 8f)) b[i] = 0f; // also true for NaN
        }

        void Run(string micId, string outId, StopFlag stop)
        {
            uint task = 0;
            IntPtr mm = AvSetMmThreadCharacteristicsW("Pro Audio", ref task);
            IAudioClient mic = null;
            Playback main = null;
            var evt = new AutoResetEvent(false);
            try
            {
                mic = Wasapi.Open(micId, 1, 300, evt.SafeWaitHandle.DangerousGetHandle());
                var cap = Wasapi.Service<IAudioCaptureClient>(mic);
                if (outId != null) main = new Playback(outId);
                int micSkips = 0;

                var gate = new Gate();
                var changer = new VoiceChanger();
                var tone = new Tone();
                var pending = new Queue<float>(Rate);
                float[] input = new float[Frame], output = new float[Frame];
                float[] temp = new float[Rate];
                var watch = new Stopwatch();
                int silentWaits = 0;
                float volume = Mute ? 0f : 1f;
                mic.Start();

                while (!stop.Set)
                {
                    if (!evt.WaitOne(200))
                    {
                        if (++silentWaits > 15) throw new Exception("The microphone stopped sending audio.");
                        continue;
                    }
                    silentWaits = 0;
                    if (TestStallMs > 0) { Thread.Sleep(TestStallMs); TestStallMs = 0; }

                    uint packet;
                    cap.GetNextPacketSize(out packet);
                    while (packet > 0)
                    {
                        IntPtr data; uint n, flags; ulong p1, p2;
                        cap.GetBuffer(out data, out n, out flags, out p1, out p2);
                        if (temp.Length < n) temp = new float[n];
                        bool silent = (flags & 2) != 0;
                        if (!silent) Marshal.Copy(data, temp, 0, (int)n);
                        for (int i = 0; i < n; i++) pending.Enqueue(silent ? 0f : temp[i]);
                        cap.ReleaseBuffer(n);
                        cap.GetNextPacketSize(out packet);
                    }

                    // After a stall, skip old audio instead of staying behind.
                    while (pending.Count > Rate / 4)
                    {
                        for (int i = 0; i < Frame; i++) pending.Dequeue();
                        micSkips++;
                    }

                    while (pending.Count >= Frame && !stop.Set)
                    {
                        for (int i = 0; i < Frame; i++) input[i] = pending.Dequeue();
                        Clean(input);
                        watch.Restart();
                        // The model runs even while bypassed so switching back on is seamless.
                        if (filter != null) lock (filter) filter.Process(input, output, AttenuationDb, ExtraClean);
                        else Array.Copy(input, output, Frame);
                        Clean(output);
                        ProcessMs = (float)watch.Elapsed.TotalMilliseconds;
                        VoiceLevel = Math.Max(Rms(output), VoiceLevel * 0.85f);
                        gate.Process(output, UseGate, GateDb);
                        changer.Process(output, VoicePitch, VoiceSize, VoiceEffect);
                        tone.Process(output, BassDb, ClarityDb, TrebleDb);
                        Tap(input, output);
                        if (Bypass) Array.Copy(input, output, Frame);
                        if (TestTone) for (int i = 0; i < Frame; i++) output[i] = 0.05f * (float)Math.Sin(i * 2 * Math.PI * 1000 / Rate);
                        float target = Mute ? 0f : 1f;
                        if (volume != target || target == 0f)
                            for (int i = 0; i < Frame; i++) output[i] *= volume + (target - volume) * (i + 1) / Frame; // fades, so there is no click
                        volume = target;
                        InLevel = Math.Max(Rms(input), InLevel * 0.85f);
                        if (filter == null) ToneLevel = OneKilohertz(input);
                        OutLevel = Math.Max(Rms(output), OutLevel * 0.85f);
                        FramesDone++;

                        if (TestMute) Array.Clear(output, 0, Frame);
                        FeedListener(output);
                        if (main != null) main.Write(output);
                        Skips = micSkips + (main != null ? main.Skips : 0);
                    }
                }
            }
            catch (Exception ex) { Error = Explain(ex); }
            finally
            {
                try { if (mic != null) mic.Stop(); } catch (Exception) { }
                if (mic != null) Marshal.ReleaseComObject(mic);
                if (main != null) main.Close();
                evt.Close();
                if (mm != IntPtr.Zero) AvRevertMmThreadCharacteristics(mm);
                InLevel = OutLevel = 0;
            }
        }

        void Tap(float[] raw, float[] clean)
        {
            lock (recLock)
            {
                if (recWanted == 0 || recRaw.Count >= recWanted) return;
                recRaw.AddRange(raw);
                recClean.AddRange(clean);
            }
        }

        static string Explain(Exception ex)
        {
            int hr = Marshal.GetHRForException(ex);
            if (hr == unchecked((int)0x88890004)) return "An audio device was unplugged or changed. Click Start to try again.";
            if (hr == unchecked((int)0x8889000A)) return "Another app has exclusive use of that audio device.";
            if (hr == unchecked((int)0x80070005)) return "Windows is blocking microphone access. Check Settings > Privacy & security > Microphone.";
            return ex.Message;
        }
    }

    // ------------------------------------------------------------------- WAV

    static class Wav
    {
        public static byte[] Encode(float[] mono)
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            int bytes = mono.Length * 2;
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + bytes);
            w.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16);
            w.Write((short)1); w.Write((short)1);
            w.Write(Engine.Rate); w.Write(Engine.Rate * 2);
            w.Write((short)2); w.Write((short)16);
            w.Write(Encoding.ASCII.GetBytes("data")); w.Write(bytes);
            foreach (float f in mono) w.Write((short)(Math.Max(-1f, Math.Min(1f, f)) * 32767f));
            w.Flush();
            return ms.ToArray();
        }

        // Reads 48 kHz mono 16-bit files; only used by the command-line test.
        public static float[] Decode(byte[] b)
        {
            int pos = 12;
            while (pos + 8 <= b.Length)
            {
                string id = Encoding.ASCII.GetString(b, pos, 4);
                int size = BitConverter.ToInt32(b, pos + 4);
                pos += 8;
                if (id == "fmt " && (BitConverter.ToInt16(b, pos + 2) != 1 || BitConverter.ToInt32(b, pos + 4) != Engine.Rate
                    || BitConverter.ToInt16(b, pos + 14) != 16)) throw new Exception("Need a 48 kHz mono 16-bit WAV file.");
                if (id == "data")
                {
                    var f = new float[Math.Min(size, b.Length - pos) / 2];
                    for (int i = 0; i < f.Length; i++) f[i] = BitConverter.ToInt16(b, pos + 2 * i) / 32768f;
                    return f;
                }
                pos += size + (size & 1);
            }
            throw new Exception("No audio found in the WAV file.");
        }
    }

    // -------------------------------------------------------------- Settings

    class Settings
    {
        public string Mic = "", Output = "", Voice = "Off", LastVoice = "Deeper";
        public int Strength = 100, Bass, Clarity, Treble, Distance, Pitch, Size, LastPitch = -4, LastSize = 2;
        public bool Gate = true, Extra = false, On = false, Shortcuts = true;

        static string FilePath { get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.ini"); } }

        public static Settings Load()
        {
            var s = new Settings();
            try
            {
                if (!File.Exists(FilePath)) return s;
                foreach (string line in File.ReadAllLines(FilePath))
                {
                    int eq = line.IndexOf('=');
                    if (eq < 0) continue;
                    string k = line.Substring(0, eq), v = line.Substring(eq + 1);
                    if (k == "mic") s.Mic = v;
                    else if (k == "output") s.Output = v;
                    else if (k == "strength") { int n; if (int.TryParse(v, out n)) s.Strength = Math.Max(0, Math.Min(100, n)); }
                    else if (k == "distance") { int n; if (int.TryParse(v, out n)) s.Distance = Math.Max(0, Math.Min(100, n)); }
                    else if (k == "bass") s.Bass = ToneValue(v);
                    else if (k == "clarity") s.Clarity = ToneValue(v);
                    else if (k == "treble") s.Treble = ToneValue(v);
                    else if (k == "voice") s.Voice = v;
                    else if (k == "pitch") s.Pitch = ToneValue(v);
                    else if (k == "size") s.Size = ToneValue(v);
                    else if (k == "lastvoice") s.LastVoice = v;
                    else if (k == "lastpitch") s.LastPitch = ToneValue(v);
                    else if (k == "lastsize") s.LastSize = ToneValue(v);
                    else if (k == "shortcuts") s.Shortcuts = v == "1";
                    else if (k == "gate") s.Gate = v == "1";
                    else if (k == "extra") s.Extra = v == "1";
                    else if (k == "on") s.On = v == "1";
                }
            }
            catch (IOException) { }
            return s;
        }

        static int ToneValue(string v) { int n; return int.TryParse(v, out n) ? Math.Max(-12, Math.Min(12, n)) : 0; }

        public void Save()
        {
            try
            {
                File.WriteAllLines(FilePath, new string[] {
                    "mic=" + Mic, "output=" + Output, "strength=" + Strength,
                    "distance=" + Distance, "bass=" + Bass, "clarity=" + Clarity, "treble=" + Treble,
                    "voice=" + Voice, "pitch=" + Pitch, "size=" + Size,
                    "lastvoice=" + LastVoice, "lastpitch=" + LastPitch, "lastsize=" + LastSize, "shortcuts=" + (Shortcuts ? 1 : 0),
                    "gate=" + (Gate ? 1 : 0), "extra=" + (Extra ? 1 : 0), "on=" + (On ? 1 : 0) });
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // -------------------------------------------------------------------- UI

    static class Theme
    {
        public static readonly Color Back = Color.FromArgb(24, 26, 31), Card = Color.FromArgb(35, 38, 45),
            Raised = Color.FromArgb(54, 58, 68), Track = Color.FromArgb(62, 67, 78), Ink = Color.FromArgb(236, 238, 242),
            Dim = Color.FromArgb(160, 166, 178), Green = Color.FromArgb(52, 178, 116), GreenButton = Color.FromArgb(34, 128, 82),
            Red = Color.FromArgb(178, 62, 62), Amber = Color.FromArgb(222, 160, 70);

        public static void Round(Graphics g, Color color, RectangleF r, float radius)
        {
            if (r.Width <= 0 || r.Height <= 0) return;
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            using (var p = new GraphicsPath())
            using (var b = new SolidBrush(color))
            {
                p.AddArc(r.X, r.Y, d, d, 180, 90);
                p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                p.CloseFigure();
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.FillPath(b, p);
            }
        }

        // A microphone on a round badge: green while running, grey while off.
        public static Bitmap Logo(int size, bool on) { return Logo(size, on ? GreenButton : Color.FromArgb(96, 102, 114)); }
        public static Bitmap Logo(int size, Color badge)
        {
            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            using (var pen = new Pen(Color.White, size * 0.065f))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float u = size / 32f;
                Round(g, badge, new RectangleF(0, 0, size - 0.5f, size - 0.5f), size);
                Round(g, Color.White, new RectangleF(12.5f * u, 6 * u, 7 * u, 13 * u), 3.5f * u);
                g.DrawArc(pen, 9 * u, 9 * u, 14 * u, 13 * u, 0, 180);
                g.DrawLine(pen, 16 * u, 22 * u, 16 * u, 26 * u);
            }
            return bmp;
        }

        public static Icon MakeIcon(bool on) { return MakeIcon(on ? GreenButton : Color.FromArgb(96, 102, 114)); }
        public static Icon MakeIcon(Color badge) { using (var b = Logo(32, badge)) return Icon.FromHandle(b.GetHicon()); }
    }

    class Card : Panel
    {
        public Card() { DoubleBuffered = true; ResizeRedraw = true; BackColor = Theme.Card; }
        protected override void OnPaintBackground(PaintEventArgs e)
        {
            e.Graphics.Clear(Theme.Back);
            Theme.Round(e.Graphics, Theme.Card, new RectangleF(0, 0, Width - 1, Height - 1), 10);
        }
    }

    class SoftButton : Button
    {
        bool hover;
        Color fill = Theme.Raised;
        public Color Fill { get { return fill; } set { fill = value; Invalidate(); } }
        public SoftButton() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); Cursor = Cursors.Hand; }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent.BackColor);
            var r = new RectangleF(1, 1, Width - 3, Height - 3);
            if (Focused && ShowFocusCues) { Theme.Round(g, Theme.Ink, new RectangleF(0, 0, Width - 1, Height - 1), 8); }
            Theme.Round(g, !Enabled ? Color.FromArgb(43, 46, 54) : hover ? ControlPaint.Light(fill, 0.25f) : fill, r, 7);
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, Enabled ? Theme.Ink : Color.FromArgb(120, 125, 136),
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        }
    }

    class Toggle : CheckBox
    {
        public Toggle() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); AutoSize = false; Cursor = Cursors.Hand; }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent.BackColor);
            float y = (Height - 18) / 2f;
            if (Focused && ShowFocusCues) Theme.Round(g, Theme.Ink, new RectangleF(0, y - 2, 38, 22), 11);
            Theme.Round(g, Checked ? Theme.Green : Theme.Track, new RectangleF(2, y, 34, 18), 9);
            Theme.Round(g, Color.White, new RectangleF(Checked ? 20 : 4, y + 2, 14, 14), 7);
            TextRenderer.DrawText(g, Text, Font, new Rectangle(44, 0, Width - 44, Height), Theme.Ink,
                TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    // Text holds the slider's name so screen readers can announce it.
    class Slider : Control
    {
        int min, max, value;
        public bool FromCentre;
        public event EventHandler ValueChanged;

        public Slider(string name, int lo, int hi)
        {
            Text = AccessibleName = name;
            AccessibleRole = AccessibleRole.Slider;
            min = lo; max = hi;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable | ControlStyles.ResizeRedraw, true);
            TabStop = true;
            Cursor = Cursors.Hand;
        }

        public int Value
        {
            get { return value; }
            set
            {
                int v = Math.Max(min, Math.Min(max, value));
                if (v == this.value) return;
                this.value = v;
                AccessibleDescription = v.ToString();
                Invalidate();
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
            }
        }

        float X(int v) { return 9 + (Width - 18f) * (v - min) / (max - min); }
        void FromMouse(int x) { Value = (int)Math.Round(min + (x - 9.0) * (max - min) / (Width - 18)); }

        protected override void OnMouseDown(MouseEventArgs e) { Focus(); if (e.Button == MouseButtons.Left) FromMouse(e.X); base.OnMouseDown(e); }
        protected override void OnMouseMove(MouseEventArgs e) { if (e.Button == MouseButtons.Left) FromMouse(e.X); base.OnMouseMove(e); }
        protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
        protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
        protected override bool IsInputKey(Keys k) { return k == Keys.Left || k == Keys.Right || k == Keys.Up || k == Keys.Down || base.IsInputKey(k); }
        protected override void OnKeyDown(KeyEventArgs e)
        {
            int page = Math.Max(1, (max - min) / 10);
            if (e.KeyCode == Keys.Right || e.KeyCode == Keys.Up) Value++;
            else if (e.KeyCode == Keys.Left || e.KeyCode == Keys.Down) Value--;
            else if (e.KeyCode == Keys.PageUp) Value += page;
            else if (e.KeyCode == Keys.PageDown) Value -= page;
            else if (e.KeyCode == Keys.Home) Value = min;
            else if (e.KeyCode == Keys.End) Value = max;
            base.OnKeyDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent.BackColor);
            float y = Height / 2f, x = X(value), from = FromCentre ? X((min + max) / 2) : X(min);
            Theme.Round(g, Theme.Track, new RectangleF(9, y - 2, Width - 18, 4), 2);
            Theme.Round(g, Theme.Green, new RectangleF(Math.Min(x, from), y - 2, Math.Abs(x - from), 4), 2);
            if (Focused) Theme.Round(g, Color.FromArgb(90, Theme.Green), new RectangleF(x - 9, y - 9, 18, 18), 9);
            Theme.Round(g, Color.White, new RectangleF(x - 7, y - 7, 14, 14), 7);
        }
    }

    class Picker : ComboBox
    {
        public Picker()
        {
            DropDownStyle = ComboBoxStyle.DropDownList;
            DrawMode = DrawMode.OwnerDrawFixed;
            FlatStyle = FlatStyle.Flat;
            ItemHeight = 24;
            BackColor = Theme.Raised;
            ForeColor = Theme.Ink;
        }
        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            bool list = (e.State & DrawItemState.ComboBoxEdit) == 0;
            bool hot = list && (e.State & DrawItemState.Selected) != 0;
            using (var b = new SolidBrush(hot ? Theme.GreenButton : Theme.Raised)) e.Graphics.FillRectangle(b, e.Bounds);
            if (e.Index >= 0) TextRenderer.DrawText(e.Graphics, Items[e.Index].ToString(), Font, new Rectangle(e.Bounds.X + 4, e.Bounds.Y, e.Bounds.Width - 4, e.Bounds.Height),
                Theme.Ink, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg != 0x000F) return; // WM_PAINT: cover the light system arrow and border
            using (var g = Graphics.FromHwnd(Handle))
            using (var fill = new SolidBrush(Theme.Raised))
            using (var edge = new Pen(Focused ? Theme.Green : Theme.Track))
            using (var arrow = new Pen(Theme.Dim, 1.8f))
            {
                g.FillRectangle(fill, Width - 24, 1, 23, Height - 2);
                g.DrawRectangle(edge, 0, 0, Width - 1, Height - 1);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float x = Width - 14, y = Height / 2f;
                g.DrawLines(arrow, new PointF[] { new PointF(x - 4, y - 2), new PointF(x, y + 2), new PointF(x + 4, y - 2) });
            }
        }
    }

    class Meter : Control
    {
        float level;
        public Color Bar = Theme.Green;
        public float MarkDb = float.NaN; // draws a line; the bar is grey below it
        public Meter() { SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true); TabStop = false; }
        public void Set(float rms)
        {
            float next = Position(rms > 0.00001f ? (float)(20 * Math.Log10(rms)) : -100f);
            if (Math.Abs(next - level) < 0.002f) return;
            level = next;
            Invalidate();
        }
        static float Position(float db) { return Math.Max(0f, Math.Min(1f, (db + 60f) / 55f)); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Parent.BackColor);
            float top = Height / 2f - 4;
            Theme.Round(g, Theme.Track, new RectangleF(0, top, Width - 1, 8), 4);
            bool marked = !float.IsNaN(MarkDb);
            Color c = marked && level < Position(MarkDb) ? Color.FromArgb(125, 131, 143) : Bar;
            if (level > 0.01f) Theme.Round(g, c, new RectangleF(0, top, Math.Max(8, (Width - 1) * level), 8), 4);
            if (marked) Theme.Round(g, Color.White, new RectangleF((Width - 4) * Position(MarkDb), 0, 3, Height), 1);
        }
    }

    // The per-user "Run" entry, which Windows Settings > Apps > Startup also shows.
    static class AutoStart
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static string Command { get { return "\"" + Application.ExecutablePath + "\" --tray"; } }
        public static bool Enabled
        {
            get
            {
                using (var k = Registry.CurrentUser.OpenSubKey(Key))
                    return k != null && string.Equals(k.GetValue("QuietMic") as string, Command, StringComparison.OrdinalIgnoreCase);
            }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(Key))
                    if (value) k.SetValue("QuietMic", Command); else k.DeleteValue("QuietMic", false);
            }
        }
    }

    class MainForm : Form
    {
        const int TestSeconds = 8;
        readonly Settings settings = Settings.Load();
        readonly Picker mic = new Picker(), output = new Picker(), voice = new Picker();
        readonly SoftButton power = new SoftButton(), refresh = new SoftButton(), record = new SoftButton(), listen = new SoftButton(),
            playRaw = new SoftButton(), playClean = new SoftButton(), learn = new SoftButton(), resetTone = new SoftButton(), mute = new SoftButton();
        readonly Slider strength = new Slider("Noise removal strength", 0, 100), distance = new Slider("Ignore distant voices", 0, 100),
            bass = new Slider("Bass", -12, 12), clarity = new Slider("Clarity", -12, 12), treble = new Slider("Treble", -12, 12),
            pitch = new Slider("Pitch", -12, 12), size = new Slider("Voice size", -6, 6);
        readonly Label strengthText = new Label(), distanceText = new Label(), bassText = new Label(), clarityText = new Label(),
            trebleText = new Label(), pitchText = new Label(), sizeText = new Label(), status = new Label(), state = new Label();
        readonly Toggle gate = new Toggle(), extra = new Toggle(), bypass = new Toggle(), autoStart = new Toggle(), shortcuts = new Toggle();
        readonly Meter inMeter = new Meter(), outMeter = new Meter(), voiceMeter = new Meter();
        readonly PictureBox logo = new PictureBox();
        readonly ToolTip tips = new ToolTip();
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly NotifyIcon tray = new NotifyIcon();
        readonly MenuItem trayPower = new MenuItem("Stop"), trayMute = new MenuItem("Mute");
        readonly Icon onIcon = Theme.MakeIcon(true), offIcon = Theme.MakeIcon(false), muteIcon = Theme.MakeIcon(Theme.Red);
        readonly SoundPlayer player = new SoundPlayer(), cue = new SoundPlayer();
        bool cues = true;
        readonly EventWaitHandle showRequest;
        readonly List<float> learned = new List<float>();
        DateTime learnEnds = DateTime.MaxValue, saveAt = DateTime.MaxValue, recordEnds, noticeEnds, retryAt, waitForMicUntil;
        Engine engine;
        byte[] rawWav, cleanWav;
        bool recording, loading = true, startHidden, choosingVoice;
        bool wantOn;           // the user's choice; the engine is restarted while this is set
        string notice;
        AudioDevice listenTo;  // null = not listening; never saved, to avoid surprise echo

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);

        // Ctrl+Alt with a function key: Ctrl+Alt with a letter types characters on many keyboards.
        static readonly Keys[] HotKeys = { Keys.F8, Keys.F9, Keys.F10, Keys.F11 };

        public MainForm(bool hidden, EventWaitHandle show)
        {
            startHidden = hidden;
            showRequest = show;
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            Text = "QuietMic";
            Font = new Font("Segoe UI", 9.5f);
            BackColor = Theme.Back;
            ForeColor = Theme.Ink;
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(780, 736);

            // Header
            logo.SizeMode = PictureBoxSizeMode.StretchImage;
            Put(this, logo, 20, 18, 44, 44);
            var title = Text_(this, "QuietMic", 76, 14, 200, 30, Theme.Ink);
            title.Font = new Font("Segoe UI Semibold", 15f);
            Setup(state, "Off", Theme.Dim); Put(this, state, 78, 43, 400, 22);
            Button_(this, mute, "Mute", 490, 19, 100, 42);
            power.Font = new Font("Segoe UI Semibold", 11f);
            Button_(this, power, "Start", 600, 19, 160, 42); power.Fill = Theme.GreenButton;

            // Devices
            var a = Card_("Devices", 20, 82, 360, 230);
            Button_(a, refresh, "Refresh", 268, 10, 78, 28);
            Text_(a, "Microphone", 16, 42, 200, 20, Theme.Dim); Put(a, mic, 16, 64, 328, 30); mic.AccessibleName = "Microphone";
            Text_(a, "Send clean sound to", 16, 104, 200, 20, Theme.Dim); Put(a, output, 16, 126, 328, 30); output.AccessibleName = "Send clean sound to";
            Text_(a, "Mic in", 16, 170, 74, 20, Theme.Dim); Put(a, inMeter, 92, 172, 252, 16); inMeter.Bar = Theme.Amber;
            Text_(a, "Clean out", 16, 196, 74, 20, Theme.Dim); Put(a, outMeter, 92, 198, 252, 16);

            // Hear yourself
            var b = Card_("Hear yourself", 20, 324, 360, 208);
            Button_(b, listen, "Listen live", 16, 44, 328, 38);
            Text_(b, "Before / after test", 16, 92, 200, 20, Theme.Dim);
            Button_(b, record, "Record " + TestSeconds + " seconds", 16, 114, 140, 34);
            Button_(b, playRaw, "Play before", 164, 114, 86, 34);
            Button_(b, playClean, "Play after", 258, 114, 86, 34);
            Toggle_(b, bypass, "Bypass (send the original sound)", 16, 164, 328);
            playRaw.Enabled = playClean.Enabled = false;

            // Noise removal
            var c = Card_("Noise removal", 400, 82, 360, 290);
            Text_(c, "Strength", 16, 42, 200, 20, Theme.Dim); Value_(c, strengthText, 42); Put(c, strength, 8, 60, 344, 26);
            Text_(c, "Ignore distant voices", 16, 94, 200, 20, Theme.Dim); Value_(c, distanceText, 94); Put(c, distance, 8, 112, 344, 26);
            Text_(c, "Voice level", 16, 146, 80, 20, Theme.Dim); Put(c, voiceMeter, 100, 148, 244, 16);
            Button_(c, learn, "Set from my voice", 16, 176, 328, 34);
            Toggle_(c, gate, "Silence between words", 16, 222, 328);
            Toggle_(c, extra, "Extra clean (thinner voice)", 16, 252, 328);
            tips.SetToolTip(gate, "Mutes leftover clicks while you are not talking.");
            tips.SetToolTip(voiceMeter, "Sound left of the white line is muted.");

            // Voice tone
            var d = Card_("Voice tone", 400, 384, 360, 148);
            Button_(d, resetTone, "Reset", 278, 10, 68, 28);
            Tone_(d, "Bass", bass, bassText, 46);
            Tone_(d, "Clarity", clarity, clarityText, 78);
            Tone_(d, "Treble", treble, trebleText, 110);

            // Voice changer
            var v = Card_("Voice changer", 20, 544, 740, 92);
            Put(v, voice, 16, 46, 328, 30); voice.AccessibleName = "Voice changer";
            foreach (var p in VoicePreset.All) voice.Items.Add(p);
            voice.MaxDropDownItems = VoicePreset.All.Length;
            Tone_(v, "Pitch", pitch, pitchText, 20, 380);
            Tone_(v, "Voice size", size, sizeText, 54, 380);
            tips.SetToolTip(pitch, "How high or low your voice is.");
            tips.SetToolTip(size, "Right sounds like a bigger person, left like a smaller one.");

            // Footer
            Setup(status, "", Theme.Dim); Put(this, status, 22, 646, 520, 62);
            Toggle_(this, autoStart, "Start with Windows", 582, 648, 178);
            Toggle_(this, shortcuts, "Keyboard shortcuts", 582, 676, 178);
            Text_(this, "Ctrl+Alt+F8: mute     Ctrl+Alt+F9: voice on / off     Ctrl+Alt+F10 / F11: previous / next voice", 22, 710, 738, 20, Theme.Dim);
            tips.SetToolTip(shortcuts, "They work in games and while QuietMic is hidden. A short sound, which others cannot hear, confirms each one.");
            tips.SetToolTip(autoStart, "Opens near the clock and turns on when you sign in.");
            ResumeLayout(false);
            PerformLayout();

            strength.Value = settings.Strength;
            distance.Value = settings.Distance;
            bass.Value = settings.Bass; clarity.Value = settings.Clarity; treble.Value = settings.Treble;
            voice.SelectedIndex = VoicePreset.Find(settings.Voice);
            if (voice.SelectedIndex > 0) { pitch.Value = settings.Pitch; size.Value = settings.Size; }
            gate.Checked = settings.Gate;
            extra.Checked = settings.Extra;
            autoStart.Checked = AutoStart.Enabled;
            shortcuts.Checked = settings.Shortcuts;
            FillDevices();
            Apply();
            loading = false;

            foreach (var s in new Slider[] { strength, distance, bass, clarity, treble }) s.ValueChanged += delegate { Apply(); };
            voice.SelectedIndexChanged += delegate { ChooseVoice(); };
            foreach (var s in new Slider[] { pitch, size }) s.ValueChanged += delegate { AdjustVoice(); };
            foreach (var t in new Toggle[] { gate, extra, bypass }) t.CheckedChanged += delegate { Apply(); };
            shortcuts.CheckedChanged += delegate { settings.Shortcuts = shortcuts.Checked; SetHotKeys(); Remember(); };
            mute.Click += delegate { ToggleMute(); };
            trayMute.Click += delegate { ToggleMute(); };
            autoStart.CheckedChanged += delegate { ChangeAutoStart(); };
            mic.SelectedIndexChanged += delegate { DeviceChanged(); };
            // "none" only when chosen by hand; otherwise a newly installed cable is picked automatically.
            output.SelectionChangeCommitted += delegate { var o = output.SelectedItem as AudioDevice; if (o != null && o.Id == "") settings.Output = "none"; };
            output.SelectedIndexChanged += delegate { DeviceChanged(); };
            refresh.Click += delegate { FillDevices(); DeviceChanged(); };
            power.Click += delegate { TogglePower(); };
            learn.Click += delegate { BeginLearning(); };
            resetTone.Click += delegate { bass.Value = clarity.Value = treble.Value = 0; };
            listen.Click += delegate { if (listenTo != null) StopListening(); else StartListening(); };
            record.Click += delegate { BeginRecording(); };
            playRaw.Click += delegate { Play(rawWav); };
            playClean.Click += delegate { Play(cleanWav); };

            trayPower.Click += delegate { TogglePower(); };
            var open = new MenuItem("Open QuietMic", delegate { ShowWindow(); });
            open.DefaultItem = true;
            tray.ContextMenu = new ContextMenu(new MenuItem[] { open, trayMute, trayPower, new MenuItem("-"), new MenuItem("Quit", delegate { Close(); }) });
            tray.DoubleClick += delegate { ShowWindow(); };
            Resize += delegate { if (WindowState == FormWindowState.Minimized) { tray.Visible = true; Hide(); } };
            FormClosing += delegate { Program.ExitWithin(3000); Remember(); tray.Visible = false; player.Stop(); if (engine != null) engine.Stop(); };

            ShowState();
            Say("Click Start to clean up your microphone.");
            if (hidden || settings.On)
            {
                // Right after sign-in the USB mic can take a while to appear.
                wantOn = true;
                waitForMicUntil = DateTime.Now.AddSeconds(hidden ? 60 : 5);
            }
            tray.Visible = hidden;
            timer.Interval = 50;
            timer.Tick += delegate { Tick(); };
            timer.Start();
        }

        // Lets the app start in the notification area without its window flashing up.
        protected override void SetVisibleCore(bool value)
        {
            if (startHidden) { startHidden = false; if (!IsHandleCreated) CreateHandle(); value = false; }
            base.SetVisibleCore(value);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int dark = 1;
            DwmSetWindowAttribute(Handle, 20, ref dark, 4); // dark title bar
            SetHotKeys();
        }

        // On small screens the window gets a scroll bar instead of losing its lower part.
        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FitTo(Screen.FromControl(this).WorkingArea);
        }

        void FitTo(Rectangle area)
        {
            if (Height <= area.Height) return;
            AutoScroll = true;
            AutoScrollMinSize = new Size(0, ClientSize.Height);
            SetBounds(area.X + Math.Max(0, (area.Width - Width) / 2), area.Y, Math.Min(area.Width, Width + SystemInformation.VerticalScrollBarWidth), area.Height);
        }

        // ---- keyboard shortcuts
        void SetHotKeys()
        {
            if (!IsHandleCreated) return;
            string taken = "";
            for (int i = 0; i < HotKeys.Length; i++)
            {
                UnregisterHotKey(Handle, i + 1);
                if (settings.Shortcuts && !RegisterHotKey(Handle, i + 1, 0x4003, (uint)HotKeys[i])) // Ctrl + Alt, no repeat
                    taken += (taken == "" ? "" : ", ") + "Ctrl+Alt+" + HotKeys[i];
            }
            if (taken != "") Notice("Another program already uses " + taken + ", so it will not work here.", 10);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x0312) HotKey((int)m.WParam); // WM_HOTKEY
        }

        void HotKey(int id)
        {
            if (id == 1)
            {
                if (!ToggleMute()) return;
                if (engine.Mute) Cue(660, 440); else Cue(440, 660);
                return;
            }
            int last = VoicePreset.All.Length - 2, now = voice.SelectedIndex; // skips Off and Custom
            if (id == 2 && now > 0) voice.SelectedIndex = 0;
            else if (id == 2)
            {
                int p = settings.LastPitch, s = settings.LastSize;
                voice.SelectedIndex = Math.Max(1, VoicePreset.Find(settings.LastVoice));
                pitch.Value = p; size.Value = s;
            }
            else if (id == 3) voice.SelectedIndex = now <= 1 ? last : now - 1;
            else voice.SelectedIndex = now >= last ? 1 : now + 1;
            Notice("Voice: " + Voice.Name, 3);
            if (voice.SelectedIndex == 0) Cue(880, 880); else Cue(880);
        }

        bool ToggleMute()
        {
            if (engine == null || !wantOn) { Notice("QuietMic is off, so there is nothing to mute.", 4); return false; }
            engine.Mute = !engine.Mute;
            ShowState();
            return true;
        }

        // Plays on the normal Windows sound output, never on the virtual cable that others hear.
        void Cue(params int[] notes)
        {
            if (!cues) return;
            string id = Wasapi.DefaultId(Wasapi.Render);
            foreach (AudioDevice d in output.Items) if (d.Id == id && d.Name.IndexOf("VB-Audio", StringComparison.OrdinalIgnoreCase) >= 0) return;
            const int length = Engine.Rate * 9 / 100;
            var sound = new float[notes.Length * length];
            for (int i = 0; i < sound.Length; i++)
            {
                int k = i % length;
                sound[i] = 0.12f * (float)(Math.Sin(2 * Math.PI * notes[i / length] * k / Engine.Rate) * Math.Sin(Math.PI * k / length));
            }
            cue.Stream = new MemoryStream(Wav.Encode(sound));
            cue.Play();
        }

        void ShowWindow() { Show(); WindowState = FormWindowState.Normal; tray.Visible = false; Activate(); }

        // ---- layout helpers
        static void Put(Control parent, Control c, int x, int y, int w, int h) { c.SetBounds(x, y, w, h); parent.Controls.Add(c); }
        static void Setup(Label l, string text, Color color) { l.Text = text; l.ForeColor = color; l.AutoSize = false; l.UseMnemonic = false; }
        static Label Text_(Control p, string text, int x, int y, int w, int h, Color color) { var l = new Label(); Setup(l, text, color); Put(p, l, x, y, w, h); return l; }
        static void Value_(Control p, Label l, int y) { Setup(l, "", Theme.Ink); l.TextAlign = ContentAlignment.TopRight; Put(p, l, 254, y, 90, 20); }
        static void Button_(Control p, SoftButton b, string text, int x, int y, int w, int h) { b.Text = text; Put(p, b, x, y, w, h); }
        static void Toggle_(Control p, Toggle t, string text, int x, int y, int w) { t.Text = text; Put(p, t, x, y, w, 26); }
        Card Card_(string title, int x, int y, int w, int h)
        {
            var c = new Card();
            Put(this, c, x, y, w, h);
            Text_(c, title, 16, 13, 200, 24, Theme.Ink).Font = new Font("Segoe UI Semibold", 10.5f);
            return c;
        }
        static void Tone_(Control p, string name, Slider s, Label value, int y, int x = 0)
        {
            Text_(p, name, x + 16, y, x == 0 ? 60 : 72, 20, Theme.Dim);
            s.FromCentre = true;
            Put(p, s, x + (x == 0 ? 76 : 88), y - 3, x == 0 ? 206 : 194, 26);
            Setup(value, "", Theme.Ink); value.TextAlign = ContentAlignment.TopRight; Put(p, value, x + 284, y, 60, 20);
        }
        static string Db(int v) { return (v > 0 ? "+" : "") + v + " dB"; }

        // ---- devices and settings
        void FillDevices()
        {
            bool was = loading;
            loading = true;
            var m = mic.SelectedItem as AudioDevice;
            var o = output.SelectedItem as AudioDevice;
            // Prefer the saved choice, so a mic that comes back is picked again.
            string wantMic = settings.Mic != "" ? settings.Mic : m != null ? m.Id : "", wantOut = o != null && o.Id != "" ? o.Id : settings.Output;
            try
            {
                mic.Items.Clear();
                foreach (var d in Wasapi.List(Wasapi.Capture)) if (!d.IsCable) mic.Items.Add(d);
                Select(mic, wantMic);
                if (mic.SelectedIndex < 0) Select(mic, Wasapi.DefaultId(Wasapi.Capture));
                if (mic.SelectedIndex < 0 && mic.Items.Count > 0) mic.SelectedIndex = 0;

                output.Items.Clear();
                var none = new AudioDevice(); none.Id = ""; none.Name = "Nowhere (test only)";
                output.Items.Add(none);
                int cable = -1;
                foreach (var d in Wasapi.List(Wasapi.Render))
                {
                    int i = output.Items.Add(d);
                    if (d.IsCable) cable = i;
                }
                Select(output, wantOut == "none" ? "" : wantOut);
                if (output.SelectedIndex < 0 || (wantOut == "" && cable > 0)) output.SelectedIndex = Math.Max(0, cable);
            }
            catch (Exception ex) { Say("Could not list audio devices: " + ex.Message); }
            loading = was;
        }

        static void Select(ComboBox box, string id)
        {
            for (int i = 0; i < box.Items.Count; i++)
                if (((AudioDevice)box.Items[i]).Id == id) { box.SelectedIndex = i; return; }
        }

        bool SavedMicPresent()
        {
            try
            {
                foreach (var d in Wasapi.List(Wasapi.Capture)) if (d.Id == settings.Mic || (settings.Mic == "" && !d.IsCable)) return true;
            }
            catch (Exception) { }
            return false;
        }

        void DeviceChanged()
        {
            if (loading) return;
            var m = mic.SelectedItem as AudioDevice;
            var o = output.SelectedItem as AudioDevice;
            if (m != null) settings.Mic = m.Id;
            if (o != null && o.Id != "") settings.Output = o.Id;
            Remember();
            if (engine != null && engine.Running) { StopRecording(); TurnOn(); }
        }

        VoicePreset Voice { get { return VoicePreset.All[Math.Max(0, voice.SelectedIndex)]; } }

        // Choosing a voice moves the sliders. Custom keeps them where they are.
        void ChooseVoice()
        {
            if (choosingVoice) return;
            choosingVoice = true;
            if (voice.SelectedIndex < VoicePreset.All.Length - 1) { pitch.Value = Voice.Pitch; size.Value = Voice.Size; }
            choosingVoice = false;
            Apply();
        }

        // Moving a slider turns a plain voice into Custom; voices with an effect keep it.
        void AdjustVoice()
        {
            if (choosingVoice) return;
            choosingVoice = true;
            if (Voice.Effect == VoiceChanger.None) voice.SelectedIndex = VoicePreset.All.Length - 1;
            choosingVoice = false;
            Apply();
        }

        void Apply()
        {
            strengthText.Text = strength.Value >= 100 ? "Maximum" : strength.Value + "%";
            distanceText.Text = distance.Value == 0 ? "Off" : distance.Value + "%";
            voiceMeter.MarkDb = distance.Value == 0 ? float.NaN : Gate.DistanceDb(distance.Value);
            voiceMeter.Invalidate();
            bassText.Text = Db(bass.Value);
            clarityText.Text = Db(clarity.Value);
            trebleText.Text = Db(treble.Value);
            pitchText.Text = (pitch.Value > 0 ? "+" : "") + pitch.Value;
            sizeText.Text = (size.Value > 0 ? "+" : "") + size.Value;
            if (voice.SelectedIndex > 0) { settings.LastVoice = Voice.Name; settings.LastPitch = pitch.Value; settings.LastSize = size.Value; }
            if (!loading) saveAt = DateTime.Now.AddSeconds(1);
            if (engine == null) return;
            // 0-100 % maps to 0-40 dB of reduction; 100 % removes the limit.
            engine.AttenuationDb = strength.Value >= 100 ? 100f : Math.Max(0.5f, strength.Value * 0.4f);
            engine.UseGate = gate.Checked || distance.Value > 0;
            engine.GateDb = Gate.DistanceDb(distance.Value);
            engine.ExtraClean = extra.Checked;
            engine.Bypass = bypass.Checked;
            engine.BassDb = bass.Value;
            engine.ClarityDb = clarity.Value;
            engine.TrebleDb = treble.Value;
            engine.VoicePitch = VoicePreset.Ratio(pitch.Value);
            engine.VoiceSize = VoicePreset.Ratio(size.Value);
            engine.VoiceEffect = Voice.Effect;
        }

        // Device choices are stored in DeviceChanged only, so a temporary stand-in
        // for an unplugged mic never replaces the saved one.
        void Remember()
        {
            saveAt = DateTime.MaxValue;
            settings.Strength = strength.Value;
            settings.Distance = distance.Value;
            settings.Bass = bass.Value;
            settings.Clarity = clarity.Value;
            settings.Treble = treble.Value;
            settings.Voice = Voice.Name;
            settings.Pitch = pitch.Value;
            settings.Size = size.Value;
            settings.Gate = gate.Checked;
            settings.Extra = extra.Checked;
            settings.On = wantOn;
            settings.Save();
        }

        void ChangeAutoStart()
        {
            if (loading) return;
            try
            {
                AutoStart.Enabled = autoStart.Checked;
                Notice(autoStart.Checked ? "QuietMic will open near the clock and turn on when you sign in to Windows." : "QuietMic will no longer start with Windows.", 6);
            }
            catch (Exception ex)
            {
                Notice("Could not change the startup setting: " + ex.Message, 8);
                loading = true; autoStart.Checked = !autoStart.Checked; loading = false;
            }
        }

        // ---- on and off
        void TogglePower()
        {
            notice = null;
            if (wantOn) TurnOff(); else { if (!SavedMicPresent()) FillDevices(); TurnOn(); }
            Remember();
        }

        void TurnOn()
        {
            var m = mic.SelectedItem as AudioDevice;
            var o = output.SelectedItem as AudioDevice;
            if (m == null) { Notice("No microphone found. Plug one in and click Refresh.", 8); return; }
            if (engine == null)
            {
                Say("Loading the AI model...");
                Cursor = Cursors.WaitCursor;
                Update();
                try { engine = new Engine(new DeepFilter()); }
                catch (Exception ex) { wantOn = false; ShowState(); Notice(ex.Message, 30); return; }
                finally { Cursor = Cursors.Default; }
            }
            Apply();
            engine.Start(m.Id, o == null || o.Id == "" ? null : o.Id);
            if (listenTo != null) engine.Listen(listenTo.Id);
            wantOn = true;
            ShowState();
        }

        void TurnOff()
        {
            wantOn = false;
            StopRecording();
            StopListening();
            if (engine != null) { engine.Stop(); engine.Mute = false; }
            ShowState();
            Say("Other apps get no sound from QuietMic while it is off.");
        }

        void ShowState()
        {
            bool on = engine != null && engine.Running;
            power.Text = trayPower.Text = wantOn ? "Stop" : "Start";
            power.Fill = wantOn ? Theme.Red : Theme.GreenButton;
            string changed = voice.SelectedIndex > 0 && !bypass.Checked ? Voice.Name : null; // shown so nobody forgets it is on
            bool muted = on && engine.Mute;
            mute.Enabled = trayMute.Enabled = wantOn;
            mute.Text = trayMute.Text = muted ? "Unmute" : "Mute";
            Color fill = muted ? Theme.Red : Theme.Raised;
            if (mute.Fill != fill) mute.Fill = fill;
            state.Text = muted ? "Muted - others cannot hear you" : on ? (bypass.Checked ? "On, but bypassed" : "On - cleaning your microphone" + (changed != null ? ", voice: " + changed : "")) : wantOn ? "Waiting for the microphone" : "Off";
            state.ForeColor = on && !muted && !bypass.Checked ? Theme.Green : wantOn ? Theme.Amber : Theme.Dim;
            Icon icon = muted ? muteIcon : on ? onIcon : offIcon;
            string tip = !on ? "QuietMic - off" : muted ? "QuietMic - muted" : "QuietMic - on" + (changed != null ? ", voice: " + changed : "");
            if (tray.Text != tip) tray.Text = tip;
            if (tray.Icon == icon) return;
            tray.Icon = Icon = icon;
            var old = logo.Image;
            logo.Image = muted ? Theme.Logo(88, Theme.Red) : Theme.Logo(88, on);
            if (old != null) old.Dispose();
        }

        // ---- listening
        void StartListening()
        {
            // Listen on the normal Windows playback device. If the main output is already a real
            // device, listen there and hand the main output back to the virtual cable.
            AudioDevice target = null;
            int cable = -1;
            string id = Wasapi.DefaultId(Wasapi.Render);
            for (int i = 0; i < output.Items.Count; i++)
            {
                var d = (AudioDevice)output.Items[i];
                if (d.IsCable) cable = i;
                else if (d.Id != "" && d.Id == id) target = d;
            }
            var main = output.SelectedItem as AudioDevice;
            if (main != null && main.Id != "" && !main.IsCable) target = main;
            if (target == null || target.Name.IndexOf("VB-Audio", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                Notice("Set your headphones as the default sound output in Windows, then click Refresh.", 8);
                return;
            }
            if (main == target)
            {
                if (cable < 0) { Notice("You are already hearing yourself on " + target.Name + ".", 8); return; }
                output.SelectedIndex = cable;
            }
            if (engine == null || !engine.Running) TurnOn();
            if (engine == null || !engine.Running) return;
            listenTo = target;
            engine.Listen(target.Id);
            listen.Text = "Stop listening";
            listen.Fill = Theme.GreenButton;
        }

        void StopListening()
        {
            listenTo = null;
            if (engine != null) engine.Listen(null);
            listen.Text = "Listen live";
            listen.Fill = Theme.Raised;
        }

        // ---- learning the user's voice level
        void BeginLearning()
        {
            if (engine == null || !engine.Running) TurnOn();
            if (engine == null || !engine.Running) return;
            learned.Clear();
            learnEnds = DateTime.Now.AddSeconds(5);
            learn.Enabled = false;
        }

        // Puts the line 12 dB below the user's normal speaking level.
        void Learn()
        {
            if (learnEnds == DateTime.MaxValue) return;
            float db = (float)(20 * Math.Log10(Math.Max(engine.VoiceLevel, 0.00001f)));
            if (db > -50f) learned.Add(db);
            if (DateTime.Now < learnEnds && engine.Running)
            {
                learn.Text = "Talk normally... " + Math.Max(1, (int)Math.Ceiling((learnEnds - DateTime.Now).TotalSeconds));
                Notice("Talk at your usual distance, with nobody else talking.", 1);
                return;
            }
            learnEnds = DateTime.MaxValue;
            learn.Text = "Set from my voice";
            learn.Enabled = true;
            if (learned.Count < 25) { Notice("I could not hear enough of your voice. Check the mic is not muted and try again.", 8); return; }
            learned.Sort();
            float normal = learned[learned.Count * 6 / 10];
            distance.Value = Math.Max(1, Math.Min(100, (int)Math.Round((normal - 12f + 45f) / 0.3f)));
            Notice("Set to " + distance.Value + "%. If your own words get cut off, lower it. If distant voices get through, raise it.", 8);
        }

        // ---- before / after test
        void BeginRecording()
        {
            if (engine == null || !engine.Running) TurnOn();
            if (engine == null || !engine.Running) return;
            player.Stop();
            engine.Record(TestSeconds);
            recording = true;
            recordEnds = DateTime.Now.AddSeconds(TestSeconds);
            record.Enabled = playRaw.Enabled = playClean.Enabled = false;
        }

        void StopRecording()
        {
            if (!recording) return;
            recording = false;
            engine.CancelRecording();
            record.Text = "Record " + TestSeconds + " seconds";
            record.Enabled = true;
            playRaw.Enabled = playClean.Enabled = rawWav != null;
        }

        void Play(byte[] wav)
        {
            if (wav == null) return;
            player.Stop();
            player.Stream = new MemoryStream(wav);
            player.Play();
        }

        // ---- status line
        void Say(string text) { if (status.Text != text) status.Text = text; }
        void Notice(string text, int seconds) { notice = text; noticeEnds = DateTime.Now.AddSeconds(seconds); Say(text); }

        void Tick()
        {
            if (showRequest.WaitOne(0)) ShowWindow();
            if (DateTime.Now >= saveAt) Remember();
            bool running = engine != null && engine.Running;
            string error = null;

            if (wantOn && !running && DateTime.Now >= retryAt)
            {
                retryAt = DateTime.Now.AddSeconds(3);
                if (SavedMicPresent() || DateTime.Now > waitForMicUntil) { FillDevices(); TurnOn(); }
                running = engine != null && engine.Running;
            }
            if (engine != null)
            {
                inMeter.Set(engine.InLevel);
                outMeter.Set(engine.OutLevel);
                voiceMeter.Set(engine.VoiceLevel);
                if (!running) { error = engine.Error; StopRecording(); }
                Learn();
                if (listenTo != null && engine.ListenError != null)
                {
                    Notice("Listening stopped: " + engine.ListenError, 8);
                    StopListening();
                }
            }
            ShowState();

            if (recording)
            {
                float[] raw, clean;
                if (engine.TakeRecording(out raw, out clean))
                {
                    rawWav = Wav.Encode(raw);
                    cleanWav = Wav.Encode(clean);
                    StopRecording();
                }
                else record.Text = "Talk and click... " + Math.Max(1, (int)Math.Ceiling((recordEnds - DateTime.Now).TotalSeconds));
            }

            if (notice != null)
            {
                if (DateTime.Now < noticeEnds) { Say(notice); return; }
                notice = null;
                if (!wantOn) Say("Other apps get no sound from QuietMic while it is off.");
            }
            if (!wantOn) return;
            if (!running)
            {
                Say((error ?? "Your microphone is not connected yet.") + Environment.NewLine + "Trying again automatically.");
                return;
            }
            var o = output.SelectedItem as AudioDevice;
            string where = o == null || o.Id == "" ? "Test only: no app can hear this yet."
                : o.IsCable
                    ? "In Discord or your game, choose \"CABLE Output\" as the microphone."
                    : "Playing to " + o.Name + ". Use headphones to avoid echo.";
            Say(where + Environment.NewLine + "Audio skips: " + engine.Skips
                + (listenTo != null ? Environment.NewLine + "Listening on " + listenTo.Name + ". Use headphones." : ""));
        }
    }

    // --------------------------------------------------------------- Program

    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
        [DllImport("kernel32.dll")]
        static extern bool SetProcessInformation(IntPtr process, int infoClass, uint[] info, int size);

        // The model polls with short sleeps, so it needs 1 ms timers, including while the
        // window is hidden (Windows 11 otherwise ignores the request and may use slow cores).
        // A stuck audio driver or the AI model's own thread must not keep a closed app running.
        public static void ExitWithin(int ms)
        {
            var t = new Thread(delegate() { Thread.Sleep(ms); Process.GetCurrentProcess().Kill(); });
            t.IsBackground = true;
            t.Start();
        }

        static void UseRealtimeTiming()
        {
            var me = Process.GetCurrentProcess();
            try { SetProcessInformation(me.Handle, 4, new uint[] { 1, 5, 0 }, 12); }
            catch (EntryPointNotFoundException) { }
            timeBeginPeriod(1);
            me.PriorityClass = ProcessPriorityClass.High;
        }

        [STAThread]
        static int Main(string[] args)
        {
            UseRealtimeTiming();
            bool hidden = args.Length == 1 && args[0] == "--tray"; // used when starting with Windows
            if (args.Length > 0 && !hidden) return Command(args);
            bool first;
            using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, "QuietMic.Show"))
            using (new Mutex(true, "QuietMic.SingleInstance", out first))
            {
                if (!first) { if (!hidden) show.Set(); return 0; } // bring the running one to the front
                SetProcessDPIAware();
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new MainForm(hidden, show));
            }
            return 0;
        }

        // Returns the gain in dB for a sine wave, and the loudest output sample.
        static double[] ToneGain(int hz, float level, int[] s)
        {
            var tone = new Tone();
            var b = new float[Engine.Frame];
            double sum = 0, peak = 0;
            for (int f = 0; f < 200; f++)
            {
                for (int i = 0; i < b.Length; i++) b[i] = level * (float)Math.Sin((f * Engine.Frame + i) * 2.0 * Math.PI * hz / Engine.Rate);
                tone.Process(b, s[0], s[1], s[2]);
                foreach (float v in b) { peak = Math.Max(peak, Math.Abs(v)); if (f >= 100) sum += v * v; }
            }
            return new double[] { 20 * Math.Log10(Math.Sqrt(sum / (100 * Engine.Frame)) / (level / Math.Sqrt(2))), peak };
        }

        // Plain autocorrelation, kept separate from the voice changer so it can check its result.
        static double MedianPitch(float[] x)
        {
            var found = new List<double>();
            for (int at = 0; at + 4000 < x.Length; at += 2400)
            {
                double best = 0, e0 = 0; var r = new double[961];
                for (int i = 0; i < 2400; i += 2) e0 += x[at + i] * x[at + i];
                if (e0 / 1200 < 1e-4) continue;
                for (int lag = 60; lag <= 960; lag++)
                {
                    double c = 0, e = 1e-12;
                    for (int i = 0; i < 2400; i += 2) { double v = x[at + i + lag]; c += x[at + i] * v; e += v * v; }
                    r[lag] = c / Math.Sqrt(e0 * e);
                    best = Math.Max(best, r[lag]);
                }
                if (best < 0.75) continue;
                for (int lag = 61; lag < 960; lag++) if (r[lag] > 0.88 * best && r[lag] >= r[lag - 1] && r[lag] >= r[lag + 1]) { found.Add((double)Engine.Rate / lag); break; }
            }
            found.Sort();
            return found.Count == 0 ? double.NaN : found[found.Count / 2];
        }

        // Test commands. The last argument is a log file, because a windowed app has no console.
        //   --clean in.wav out.wav strengthDb gate(0/1) extra(0/1) distance(0-100) log.txt
        //   --voice in.wav out.wav pitch size effect(0-511) log.txt      (pitch and size in semitones)
        //   --engine-test seconds log.txt      (opens the mic, saves no audio)
        static int Command(string[] a)
        {
            var log = new StringBuilder();
            int code = 0;
            try
            {
                if (a[0] == "--clean" && a.Length == 8)
                {
                    float[] x = Wav.Decode(File.ReadAllBytes(a[1]));
                    var load = Stopwatch.StartNew();
                    var df = new DeepFilter();
                    log.AppendLine("load ms: " + load.ElapsedMilliseconds);
                    var g = new Gate();
                    var y = new float[x.Length - x.Length % Engine.Frame];
                    float[] i = new float[Engine.Frame], o = new float[Engine.Frame];
                    var sw = Stopwatch.StartNew();
                    for (int p = 0; p < y.Length; p += Engine.Frame)
                    {
                        Array.Copy(x, p, i, 0, Engine.Frame);
                        df.Process(i, o, float.Parse(a[3], System.Globalization.CultureInfo.InvariantCulture), a[5] == "1");
                        g.Process(o, a[4] == "1", Gate.DistanceDb(int.Parse(a[6])));
                        Array.Copy(o, 0, y, p, Engine.Frame);
                    }
                    log.AppendLine("ms per 10 ms frame: " + (sw.Elapsed.TotalMilliseconds / (y.Length / Engine.Frame)).ToString("0.00") + "  resets: " + df.Resets);
                    File.WriteAllBytes(a[2], Wav.Encode(y));
                }
                else if (a[0] == "--engine-test" && a.Length == 3)
                {
                    foreach (var d in Wasapi.List(Wasapi.Capture)) log.AppendLine("mic: " + d.Name);
                    foreach (var d in Wasapi.List(Wasapi.Render)) log.AppendLine("out: " + d.Name);
                    var e = new Engine(File.Exists(DeepFilter.DllPath) ? new DeepFilter() : null);
                    e.Start(Wasapi.DefaultId(Wasapi.Capture), null);
                    Thread.Sleep(int.Parse(a[1]) * 1000);
                    log.AppendLine("frames: " + e.FramesDone + "  skips: " + e.Skips + "  error: " + (e.Error ?? "none"));
                    if (e.Error != null || e.FramesDone == 0) code = 1;
                    e.Stop();
                }
                else if (a[0] == "--tone-test" && a.Length == 2)
                {
                    foreach (var s in new int[][] { new int[] { 0, 0, 0 }, new int[] { 12, 0, 0 }, new int[] { -12, 0, 0 }, new int[] { 0, 6, 0 }, new int[] { 0, 0, 12 }, new int[] { 0, 0, -12 } })
                    {
                        log.Append(string.Format("bass {0,3} clarity {1,3} treble {2,3}:", s[0], s[1], s[2]));
                        foreach (int hz in new int[] { 50, 100, 300, 1000, 2800, 6000, 12000 }) log.Append(string.Format("  {0}Hz {1:+0.0;-0.0;0.0}", hz, ToneGain(hz, 0.05f, s)[0]));
                        log.AppendLine();
                    }
                    log.AppendLine("loudest sample, full-volume input, all +12: " + ToneGain(100, 1f, new int[] { 12, 12, 12 })[1].ToString("0.000"));
                }
                else if (a[0] == "--voice" && a.Length == 7)
                {
                    float[] x = Wav.Decode(File.ReadAllBytes(a[1])), i = new float[Engine.Frame];
                    var y = new float[x.Length - x.Length % Engine.Frame];
                    var vc = new VoiceChanger();
                    double slowest = 0;
                    var all = Stopwatch.StartNew();
                    for (int p = 0; p < y.Length; p += Engine.Frame)
                    {
                        Array.Copy(x, p, i, 0, Engine.Frame);
                        double t = all.Elapsed.TotalMilliseconds;
                        vc.Process(i, VoicePreset.Ratio(int.Parse(a[3])), VoicePreset.Ratio(int.Parse(a[4])), int.Parse(a[5]));
                        if (p > 0) slowest = Math.Max(slowest, all.Elapsed.TotalMilliseconds - t);
                        Array.Copy(i, 0, y, p, Engine.Frame);
                    }
                    double average = all.Elapsed.TotalMilliseconds / (y.Length / Engine.Frame);
                    double jumpIn = 0, jumpOut = 0, peak = 0;
                    for (int k = 1; k < y.Length; k++) { jumpIn = Math.Max(jumpIn, Math.Abs(x[k] - x[k - 1])); jumpOut = Math.Max(jumpOut, Math.Abs(y[k] - y[k - 1])); peak = Math.Max(peak, Math.Abs(y[k])); }
                    double before = MedianPitch(x), after = MedianPitch(y);
                    log.AppendLine(string.Format("pitch {0:0.0} -> {1:0.0} Hz ({2:+0.0;-0.0;0.0} semitones), level {3:+0.0;-0.0;0.0} dB, peak {4:0.00}, biggest step {5:0.000} -> {6:0.000}, ms per frame {7:0.00}, slowest {8:0.00}",
                        before, after, 12 * Math.Log(after / before, 2), 20 * Math.Log10(Engine.Rms(y) / Engine.Rms(x)), peak, jumpIn, jumpOut, average, slowest));
                    File.WriteAllBytes(a[2], Wav.Encode(y));
                }
                else if (a[0] == "--listen-test" && a.Length == 2)
                {
                    // Sends the main output and the live-listen copy into the same virtual cable (silent
                    // to the user). When both work, the two tones add up to twice the level.
                    AudioDevice to = null, from = null;
                    foreach (var d in Wasapi.List(Wasapi.Render)) if (d.IsCable) to = d;
                    foreach (var d in Wasapi.List(Wasapi.Capture)) if (d.IsCable) from = d;
                    if (to == null || from == null) throw new Exception("VB-CABLE not found");
                    var e = new Engine(new DeepFilter());
                    var ear = new Engine(null);
                    ear.UseGate = false;
                    e.TestTone = true;
                    e.Start(Wasapi.DefaultId(Wasapi.Capture), to.Id);
                    ear.Start(from.Id, null);
                    Thread.Sleep(1200);
                    int before = e.Skips;
                    log.AppendLine("main only:  " + ear.ToneLevel.ToString("0.0000"));
                    // The tone repeats every 1 ms, so the copies can partly cancel; report the highest of several tries.
                    float best = 0;
                    for (int k = 0; k < 6; k++)
                    {
                        e.Listen(to.Id);
                        Thread.Sleep(500);
                        best = Math.Max(best, ear.ToneLevel);
                        e.Listen(null);
                        Thread.Sleep(250);
                    }
                    log.AppendLine("both:       " + best.ToString("0.0000"));
                    log.AppendLine("after off:  " + ear.ToneLevel.ToString("0.0000"));
                    var wait = Stopwatch.StartNew();
                    e.Listen("not-a-device");
                    while (e.ListenError == null && wait.ElapsedMilliseconds < 4000) Thread.Sleep(5);
                    log.AppendLine("bad device after " + wait.ElapsedMilliseconds + " ms: " + (e.ListenError ?? "NO ERROR REPORTED") + " | main still running: " + e.Running);
                    for (int k = 0; k < 40; k++) { e.Listen(k % 2 == 0 ? to.Id : null); Thread.Sleep(15); }
                    e.Listen(null);
                    Thread.Sleep(400);
                    log.AppendLine("after 40 fast switches: " + ear.ToneLevel.ToString("0.0000") + " | extra skips in main: " + (e.Skips - before) + " | error: " + (e.Error ?? "none"));
                    if (e.Error != null || ear.Error != null) code = 1;
                    e.Stop(); ear.Stop();
                }
                else if (a[0] == "--icon" && a.Length == 3)
                {
                    // Writes the .ico file that build.ps1 embeds.
                    int[] sizes = { 16, 24, 32, 48, 256 };
                    using (var w = new BinaryWriter(File.Create(a[1])))
                    {
                        w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
                        var images = new List<byte[]>();
                        int at = 6 + 16 * sizes.Length;
                        foreach (int size in sizes)
                        {
                            var ms = new MemoryStream();
                            using (var b = Theme.Logo(size, true)) b.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                            images.Add(ms.ToArray());
                            w.Write((byte)(size % 256)); w.Write((byte)(size % 256)); w.Write((short)0);
                            w.Write((short)1); w.Write((short)32); w.Write((int)ms.Length); w.Write(at);
                            at += (int)ms.Length;
                        }
                        foreach (var image in images) w.Write(image);
                    }
                    log.AppendLine("icon written");
                }
                else if (a[0] == "--stretch-test" && a.Length == 2)
                {
                    // A clean sine must stay smooth and keep its level while the speed changes.
                    foreach (int hz in new int[] { 300, 3000, 8000 })
                    {
                        var st = new Stretcher();
                        float[] i = new float[Engine.Frame], o = new float[Engine.Frame + 32];
                        double jump = 0, sum = 0, last = 0; int count = 0, most = 0, total = 0;
                        for (int f = 0; f < 600; f++)
                        {
                            for (int k = 0; k < i.Length; k++) i[k] = 0.5f * (float)Math.Sin((f * Engine.Frame + k) * 2.0 * Math.PI * hz / Engine.Rate);
                            int n = st.Process(i, f < 200 ? 1 : f < 400 ? 1.015 : 0.985, o);
                            most = Math.Max(most, n); total += n;
                            for (int k = 0; k < n; k++) { if (f > 0) { jump = Math.Max(jump, Math.Abs(o[k] - last)); sum += o[k] * o[k]; count++; } last = o[k]; }
                        }
                        log.AppendLine(string.Format("{0} Hz: level {1:0.00} dB, biggest step {2:0.000} (a perfect sine at +1.5% has {3:0.000}), samples in {4} out {5}, largest frame {6} of {7}",
                            hz, 20 * Math.Log10(Math.Sqrt(sum / count) / (0.5 / Math.Sqrt(2))), jump, Math.Sin(Math.PI * hz * 1.015 / Engine.Rate), 600 * Engine.Frame, total, most, o.Length));
                    }
                }
                else if (a[0] == "--stall-test" && a.Length == 2)
                {
                    // Freezes the audio thread on purpose; output is muted.
                    AudioDevice to = null;
                    foreach (var d in Wasapi.List(Wasapi.Render)) if (d.IsCable) to = d;
                    if (to == null) throw new Exception("VB-CABLE not found");
                    var e = new Engine(new DeepFilter());
                    e.TestMute = true;
                    e.Start(Wasapi.DefaultId(Wasapi.Capture), to.Id);
                    Thread.Sleep(3000);
                    log.AppendLine("no stall: skips " + e.Skips);
                    foreach (int ms in new int[] { 25, 50, 100, 100, 100 })
                    {
                        int before = e.Skips;
                        e.TestStallMs = ms;
                        Thread.Sleep(3500);
                        log.AppendLine(ms + " ms stall: skips " + (e.Skips - before));
                    }
                    log.AppendLine("error: " + (e.Error ?? "none"));
                    e.Stop();
                }
                else if (a[0] == "--loop-test" && a.Length == 3)
                {
                    // Mic -> AI -> VB-CABLE, then listens to the cable's other end. A 1 kHz tone replaces
                    // the mic in the second half, so the check works even with a muted mic.
                    AudioDevice to = null, from = null;
                    foreach (var d in Wasapi.List(Wasapi.Render)) if (d.IsCable) to = d;
                    foreach (var d in Wasapi.List(Wasapi.Capture)) if (d.IsCable) from = d;
                    if (to == null || from == null) throw new Exception("VB-CABLE not found");
                    log.AppendLine("using: " + to.Name + " -> " + from.Name);
                    int half = int.Parse(a[1]) * 500;
                    var e = new Engine(new DeepFilter());
                    var listen = new Engine(null);
                    listen.UseGate = false;
                    e.Start(Wasapi.DefaultId(Wasapi.Capture), to.Id);
                    listen.Start(from.Id, null);
                    for (int pass = 0; pass < 2; pass++)
                    {
                        e.TestTone = pass == 1;
                        Thread.Sleep(500);
                        float micMax = 0, cableMax = 0, slowest = 0;
                        for (int t = 0; t < half; t += 10)
                        {
                            micMax = Math.Max(micMax, e.InLevel);
                            cableMax = Math.Max(cableMax, listen.InLevel);
                            slowest = Math.Max(slowest, e.ProcessMs);
                            Thread.Sleep(10);
                        }
                        log.AppendLine(string.Format("{0}: mic {1:0.00000} cable {2:0.00000} slowest AI frame {3:0.0} ms", pass == 0 ? "cleaned" : "tone", micMax, cableMax, slowest));
                    }
                    log.AppendLine("frames " + e.FramesDone + " skips " + e.Skips + " errors " + (e.Error ?? "none") + "/" + (listen.Error ?? "none"));
                    if (e.Error != null || listen.Error != null) code = 1;
                    e.Stop(); listen.Stop();
                }
                else { log.AppendLine("Unknown command"); code = 2; }
            }
            catch (Exception ex) { log.AppendLine("ERROR " + ex); code = 1; }
            File.WriteAllText(a[a.Length - 1], log.ToString());
            return code;
        }
    }
}
