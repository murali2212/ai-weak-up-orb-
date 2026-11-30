// Orb Popup: a small voice-reactive orb that pops up above the Windows taskbar.
// Uses only parts built into Windows. Run build.cmd to rebuild it after an edit.
//
// Sound is only measured on this PC. It is never recorded, saved or sent anywhere.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Speech.Recognition;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace OrbPopup
{
    // ---------- Settings (read from OrbSettings.txt) ----------
    public sealed class Settings
    {
        public int Size = 120;
        public int Gap = 10;
        public double HideAfter = 8;
        public bool VoiceWake = true;
        public string[] WakePhrases = { "hey assistant", "hello assistant" };
        public double WakeConfidence = 0.3;
        public double Sensitivity = 1;
        public double Motion = 1;

        public static Settings Load(string path)
        {
            var s = new Settings();
            if (!File.Exists(path)) return s;
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (line.StartsWith("#") || eq < 1) continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string value = line.Substring(eq + 1).Trim();
                double n;
                bool isNumber = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out n)
                    && !double.IsNaN(n) && !double.IsInfinity(n);
                if (key == "voice_wakeup")
                    s.VoiceWake = value.Equals("on", StringComparison.OrdinalIgnoreCase);
                else if (key == "wake_phrases")
                {
                    var phrases = new List<string>();
                    foreach (string p in value.Split(','))
                        if (p.Trim().Length > 0) phrases.Add(p.Trim().ToLowerInvariant());
                    if (phrases.Count > 0) s.WakePhrases = phrases.ToArray();
                }
                else if (!isNumber) continue;
                else if (key == "size") s.Size = (int)M.Clamp(n, 60, 300);
                else if (key == "gap") s.Gap = (int)M.Clamp(n, 0, 300);
                else if (key == "hide_after") s.HideAfter = M.Clamp(n, 2, 3600);
                else if (key == "wake_confidence") s.WakeConfidence = M.Clamp(n, 0.1, 0.99);
                else if (key == "sensitivity") s.Sensitivity = M.Clamp(n, 0.2, 5);
                else if (key == "motion") s.Motion = M.Clamp(n, 0, 1.2);
            }
            return s;
        }
    }

    public static class M
    {
        public static double Clamp(double x, double lo, double hi) { return x < lo ? lo : x > hi ? hi : x; }
        public static double Lerp(double a, double b, double t) { return a + (b - a) * t; }
        public static double Smooth(double x) { return x * x * (3 - 2 * x); }
        public static double Step(double lo, double hi, double x) { return Smooth(Clamp((x - lo) / (hi - lo), 0, 1)); }

        public static double Hash(int a, int b, int c) // -1 to 1
        {
            unchecked
            {
                int h = (a * 374761393) ^ (b * 668265263) ^ (c * 2147483647);
                h = (h ^ (int)((uint)h >> 13)) * 1274126177;
                return (uint)(h ^ (int)((uint)h >> 16)) / 2147483648.0 - 1;
            }
        }

        public static double Flicker(int k, int seed, double time) // moves smoothly between random kinks
        {
            int i = (int)Math.Floor(time);
            return Lerp(Hash(k, i, seed), Hash(k, i + 1, seed), Smooth(time - i));
        }
    }

    // ---------- Turns microphone sound into movement ----------
    public sealed class VoiceAnalyzer
    {
        public const int Rate = 16000;
        public const int Bands = 6;
        const int Window = 512;
        static readonly double[] Edges = { 90, 250, 500, 1000, 2000, 3500, 6000 }; // Hz, deep to sharp

        readonly object gate = new object();
        readonly double[] ring = new double[Window];
        readonly double[] re = new double[Window], im = new double[Window];
        readonly double[] bands = new double[Bands];
        readonly double sensitivity;
        double floor = -55, lastIn, lastOut, target;
        int at;

        public VoiceAnalyzer(double sensitivity) { this.sensitivity = sensitivity; }

        public void Process(short[] samples, int count)
        {
            if (count <= 0) return;
            for (int i = 0; i < count; i++)
            {
                double x = samples[i] / 32768.0;
                lastOut = 0.965 * (lastOut + x - lastIn); // cuts rumble below about 90 Hz
                lastIn = x;
                ring[at] = lastOut;
                at = (at + 1) % Window;
            }
            double sum = 0;
            for (int i = 0; i < Window; i++)
            {
                double s = ring[(at + i) % Window];
                sum += s * s;
                re[i] = s * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (Window - 1)));
                im[i] = 0;
            }
            double db = 20 * Math.Log10(Math.Max(Math.Sqrt(sum / Window), 1e-5));
            double dt = count / (double)Rate;

            // Learn the room's background noise: drops quickly in pauses, rises slowly.
            floor += db < floor ? (db - floor) * (1 - Math.Exp(-dt / 0.25)) : Math.Min(2 * dt, db - floor);
            floor = M.Clamp(floor, -68, -32);
            double level = M.Clamp((db - floor - 9) / 32 * sensitivity, 0, 1);

            Fft(re, im);
            var found = new double[Bands];
            double loudest = 1e-6, hz = Rate / (double)Window;
            for (int b = 0; b < Bands; b++)
            {
                int from = Math.Max(1, (int)Math.Round(Edges[b] / hz));
                int to = Math.Max(from + 1, (int)Math.Round(Edges[b + 1] / hz));
                double total = 0;
                for (int k = from; k < to; k++)
                {
                    double power = 10 * Math.Log10((re[k] * re[k] + im[k] * im[k]) / (Window * Window / 16.0) + 1e-12);
                    total += M.Clamp((power + 95) / 75, 0, 1);
                }
                found[b] = total / (to - from);
                loudest = Math.Max(loudest, found[b]);
            }
            lock (gate)
            {
                target = level;
                for (int b = 0; b < Bands; b++) bands[b] = level * Math.Pow(found[b] / loudest, 2);
            }
        }

        public double Read(double[] into)
        {
            lock (gate) { Array.Copy(bands, into, Bands); return target; }
        }

        public void Silence()
        {
            lock (gate) { target = 0; Array.Clear(bands, 0, Bands); }
        }

        static void Fft(double[] re, double[] im)
        {
            int n = re.Length;
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                if (i < j)
                {
                    double t = re[i]; re[i] = re[j]; re[j] = t;
                    t = im[i]; im[i] = im[j]; im[j] = t;
                }
            }
            for (int len = 2; len <= n; len <<= 1)
            {
                double step = -2 * Math.PI / len;
                for (int k = 0; k < len / 2; k++)
                {
                    double wr = Math.Cos(step * k), wi = Math.Sin(step * k);
                    for (int i = k; i < n; i += len)
                    {
                        int j = i + len / 2;
                        double xr = re[j] * wr - im[j] * wi, xi = re[j] * wi + im[j] * wr;
                        re[j] = re[i] - xr; im[j] = im[i] - xi;
                        re[i] += xr; im[i] += xi;
                    }
                }
            }
        }
    }

    public sealed class VoiceState
    {
        public double Level;   // fast: drives the shaking
        public double Energy;  // slow: drives the glow, so it does not flash with each syllable
        public double Shake;   // level after the motion settings
        public double Clock;
        public double LastHeard = double.NegativeInfinity;
        public readonly double[] Ripples = new double[VoiceAnalyzer.Bands];
        readonly double[] smooth = new double[VoiceAnalyzer.Bands];
        readonly double[] targets = new double[VoiceAnalyzer.Bands];

        static double Follow(double value, double target, double dt, double rise, double fall)
        {
            double next = target + (value - target) * Math.Exp(-dt / (target > value ? rise : fall));
            return next < 0.0005 ? 0 : next;
        }

        public void Update(VoiceAnalyzer source, double dt, double motion)
        {
            Clock += dt;
            double target = source.Read(targets);
            Level = Follow(Level, target, dt, 0.04, 0.16);
            Energy = Follow(Energy, Level, dt, 0.3, 0.6);
            Shake = Level * motion;
            for (int i = 0; i < Ripples.Length; i++)
            {
                smooth[i] = Follow(smooth[i], targets[i], dt, 0.04, 0.16);
                Ripples[i] = smooth[i] * motion;
            }
            if (Level > 0.12) LastHeard = Clock;
        }
    }

    // ---------- Microphone (only open while the orb is showing) ----------
    public sealed class Microphone
    {
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct Format
        {
            public ushort Tag, Channels;
            public uint Rate, BytesPerSecond;
            public ushort BlockAlign, Bits, Extra;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Header
        {
            public IntPtr Data;
            public uint Length, Recorded;
            public IntPtr User;
            public uint Flags, Loops;
            public IntPtr Next, Reserved;
        }

        [DllImport("winmm.dll")] static extern int waveInOpen(out IntPtr h, uint device, ref Format f, IntPtr callback, IntPtr instance, uint flags);
        [DllImport("winmm.dll")] static extern int waveInPrepareHeader(IntPtr h, IntPtr header, int size);
        [DllImport("winmm.dll")] static extern int waveInUnprepareHeader(IntPtr h, IntPtr header, int size);
        [DllImport("winmm.dll")] static extern int waveInAddBuffer(IntPtr h, IntPtr header, int size);
        [DllImport("winmm.dll")] static extern int waveInStart(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInReset(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInClose(IntPtr h);

        sealed class Session { public volatile bool Stop; }

        readonly VoiceAnalyzer analyzer;
        readonly Action<string> failed;
        Session current;

        public Microphone(VoiceAnalyzer analyzer, Action<string> failed)
        {
            this.analyzer = analyzer;
            this.failed = failed;
        }

        public void Start()
        {
            if (current != null) return;
            var session = new Session();
            current = session;
            var thread = new Thread(delegate() { Run(session); });
            thread.IsBackground = true;
            thread.Name = "Microphone";
            thread.Start();
        }

        public void Stop()
        {
            if (current != null) current.Stop = true;
            current = null;
            analyzer.Silence();
        }

        void Run(Session session)
        {
            const int Buffers = 4, Samples = VoiceAnalyzer.Rate / 50; // 20 ms each
            int headerSize = Marshal.SizeOf(typeof(Header));
            var headers = new IntPtr[Buffers];
            var data = new IntPtr[Buffers];
            IntPtr device = IntPtr.Zero;
            string error = null;
            using (var ready = new AutoResetEvent(false))
            {
                try
                {
                    var f = new Format();
                    f.Tag = 1; f.Channels = 1; f.Rate = VoiceAnalyzer.Rate; f.Bits = 16; f.BlockAlign = 2;
                    f.BytesPerSecond = VoiceAnalyzer.Rate * 2;
                    int code = waveInOpen(out device, 0xFFFFFFFF, ref f, ready.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, 0x50000);
                    if (code != 0)
                    {
                        device = IntPtr.Zero;
                        error = "The orb can't use the microphone (Windows error " + code + "). Check that one is connected and allowed for desktop apps.";
                        return;
                    }
                    for (int i = 0; i < Buffers; i++)
                    {
                        data[i] = Marshal.AllocHGlobal(Samples * 2);
                        headers[i] = Marshal.AllocHGlobal(headerSize);
                        var h = new Header();
                        h.Data = data[i];
                        h.Length = Samples * 2;
                        Marshal.StructureToPtr(h, headers[i], false);
                        if (waveInPrepareHeader(device, headers[i], headerSize) != 0 || waveInAddBuffer(device, headers[i], headerSize) != 0)
                        {
                            error = "The orb couldn't start the microphone.";
                            return;
                        }
                    }
                    if (waveInStart(device) != 0) { error = "The orb couldn't start the microphone."; return; }

                    var samples = new short[Samples];
                    int next = 0, lastData = Environment.TickCount;
                    while (!session.Stop)
                    {
                        ready.WaitOne(100);
                        while (!session.Stop)
                        {
                            var h = (Header)Marshal.PtrToStructure(headers[next], typeof(Header));
                            if ((h.Flags & 1) == 0) break; // this buffer is not full yet
                            int count = Math.Min(Samples, (int)h.Recorded / 2);
                            Marshal.Copy(h.Data, samples, 0, count);
                            if (!session.Stop) analyzer.Process(samples, count);
                            if (waveInAddBuffer(device, headers[next], headerSize) != 0)
                            {
                                error = "The microphone was disconnected.";
                                return;
                            }
                            next = (next + 1) % Buffers;
                            lastData = Environment.TickCount;
                        }
                        if (unchecked(Environment.TickCount - lastData) > 3000)
                        {
                            error = "The microphone stopped sending sound.";
                            return;
                        }
                    }
                }
                finally
                {
                    if (device != IntPtr.Zero)
                    {
                        waveInReset(device);
                        foreach (IntPtr h in headers)
                            if (h != IntPtr.Zero) waveInUnprepareHeader(device, h, headerSize);
                        waveInClose(device);
                    }
                    foreach (IntPtr p in headers) if (p != IntPtr.Zero) Marshal.FreeHGlobal(p);
                    foreach (IntPtr p in data) if (p != IntPtr.Zero) Marshal.FreeHGlobal(p);
                    if (session.Stop || error != null) { if (current == session || current == null) analyzer.Silence(); }
                    if (error != null && !session.Stop) failed(error);
                }
            }
        }
    }

    // ---------- Wake phrase (offline Windows speech recognition) ----------
    public sealed class WakeListener : IDisposable
    {
        readonly Settings settings;
        readonly Action heard;
        readonly Action<string> failed;
        SpeechRecognitionEngine engine;
        volatile bool closing;

        public WakeListener(Settings settings, Action heard, Action<string> failed)
        {
            this.settings = settings;
            this.heard = heard;
            this.failed = failed;
        }

        public static SpeechRecognitionEngine CreateEngine(Settings settings)
        {
            RecognizerInfo best = null;
            foreach (RecognizerInfo info in SpeechRecognitionEngine.InstalledRecognizers())
            {
                if (best == null || (info.Culture.TwoLetterISOLanguageName == "en" && best.Culture.TwoLetterISOLanguageName != "en"))
                    best = info;
            }
            if (best == null) throw new InvalidOperationException("Windows speech recognition is not installed.");

            var result = new SpeechRecognitionEngine(best);
            try
            {
                // Stops Windows from learning from what it hears, so nothing is kept and results stay steady.
                // The last setting passes on uncertain matches too, so wake_confidence decides, not Windows.
                foreach (string name in new[] { "AdaptationOn", "PersistedBackgroundAdaptation", "CFGConfidenceRejectionThreshold" })
                {
                    try { result.UpdateRecognizerSetting(name, 0); }
                    catch (KeyNotFoundException) { } // this recogniser does not have the setting
                }

                var alone = new GrammarBuilder(new Choices(settings.WakePhrases));
                alone.Culture = best.Culture;
                var wake = new Grammar(alone);
                wake.Name = "wake";
                result.LoadGrammar(wake);

                // Also works when you carry on talking: "Hey assistant, what's the time?"
                var continued = new GrammarBuilder(new Choices(settings.WakePhrases));
                continued.Culture = best.Culture;
                continued.AppendDictation();
                var wakeMore = new Grammar(continued);
                wakeMore.Name = "wake-more";
                result.LoadGrammar(wakeMore);

                // Gives ordinary speech something else to match, which cuts false alarms.
                var other = new DictationGrammar();
                other.Name = "other";
                result.LoadGrammar(other);
                result.EndSilenceTimeout = TimeSpan.FromMilliseconds(250);
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }

        // Averages the words in the wake phrase, so one short word like "hey" can't block it.
        // Whatever is said after the phrase is ignored.
        public static double Score(RecognitionResult result, Settings settings)
        {
            if (result == null || result.Grammar == null || result.Grammar.Name == null || !result.Grammar.Name.StartsWith("wake")) return 0;
            foreach (string phrase in settings.WakePhrases)
            {
                if (!result.Text.StartsWith(phrase, StringComparison.OrdinalIgnoreCase)) continue;
                int count = Math.Min(result.Words.Count, phrase.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Length);
                double total = 0;
                for (int i = 0; i < count; i++) total += result.Words[i].Confidence;
                return count == 0 ? 0 : total / count;
            }
            return 0;
        }

        public void Start()
        {
            SpeechRecognitionEngine created = CreateEngine(settings);
            try
            {
                created.SpeechRecognized += delegate(object s, SpeechRecognizedEventArgs e)
                {
                    if (!closing && Score(e.Result, settings) >= settings.WakeConfidence) heard();
                };
                created.RecognizeCompleted += delegate(object s, RecognizeCompletedEventArgs e)
                {
                    if (!closing) failed(e.Error != null ? e.Error.Message : "Listening stopped.");
                };
                created.SetInputToDefaultAudioDevice();
                created.RecognizeAsync(RecognizeMode.Multiple);
                engine = created;
            }
            catch
            {
                closing = true;
                created.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            closing = true;
            if (engine != null) { engine.RecognizeAsyncCancel(); engine.Dispose(); }
            engine = null;
        }
    }

    // ---------- Draws the orb ----------
    public sealed class OrbRenderer : IDisposable
    {
        const int N = 16, MaxLinks = 3, Angles = 1440, Table = 2048;
        const double Extent = 0.76, Fold = 0.67, Peak = Fold * 0.9;
        const double Glow = 0.33, GlowSize = 0.16, MaxDensity = 8;

        sealed class Node
        {
            public int Group;
            public double Reach, X, Y, Z;
            public readonly double[] F1 = new double[3], P1 = new double[3], F2 = new double[3], P2 = new double[3];
        }

        sealed class Arc
        {
            public Node A, B;
            public int Seed;
            public double Strength;
        }

        public readonly int Size; // width and height of the whole picture, including room for the halo
        readonly double radius, layerScale;
        readonly int layerSize;
        readonly Bitmap layer;
        readonly Graphics graphics;
        readonly int[] layerPixels, pixels;
        readonly float[] dirX, dirY, dist;
        readonly short[] angle;
        readonly double[] ripple = new double[Angles];
        readonly double[] bendTable = new double[Table + 1];
        readonly double[] palette = new double[(Table + 1) * 3];
        readonly Node[] nodes = new Node[N];
        readonly double[] nodeX = new double[N], nodeY = new double[N];
        const int FalloffEnd = 7, FalloffSteps = 512;
        readonly double[] falloff = new double[FalloffEnd * FalloffSteps]; // glow strength by distance, worked out once
        readonly ParallelOptions cores = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Math.Min(4, Environment.ProcessorCount - 1)) };

        public OrbRenderer(int diameter)
        {
            radius = diameter / 2.0;
            Size = (int)Math.Ceiling(diameter * 1.42);
            layerSize = Math.Max(200, (int)Math.Ceiling(2 * Extent * radius * 3));
            layerScale = layerSize / (2 * Extent);
            layer = new Bitmap(layerSize, layerSize, PixelFormat.Format32bppPArgb);
            graphics = Graphics.FromImage(layer);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            layerPixels = new int[layerSize * layerSize];
            pixels = new int[Size * Size];
            dirX = new float[pixels.Length];
            dirY = new float[pixels.Length];
            dist = new float[pixels.Length];
            angle = new short[pixels.Length];
            for (int y = 0, i = 0; y < Size; y++)
                for (int x = 0; x < Size; x++, i++)
                {
                    double px = (x + 0.5 - Size / 2.0) / radius, py = (y + 0.5 - Size / 2.0) / radius;
                    double d = Math.Max(Math.Sqrt(px * px + py * py), 1e-5);
                    dirX[i] = (float)(px / d);
                    dirY[i] = (float)(py / d);
                    dist[i] = (float)d;
                    angle[i] = (short)((int)((Math.Atan2(py, px) / (2 * Math.PI) + 1) * Angles) % Angles);
                }

            for (int i = 0; i < falloff.Length; i++) falloff[i] = Math.Exp(-(i + 0.5) / FalloffSteps);
            for (int i = 0; i <= Table; i++)
            {
                // Past the fold, the glass mirrors the image and runs it back through the centre.
                double r = i / (double)Table, v = (r - Fold) / (1 - Fold);
                bendTable[i] = r < Fold ? r - Fold * 0.1 * Math.Pow(r / Fold, 10) : Peak - 0.6 * v * v - 0.2 * Math.Pow(v, 12);

                // Black > plum > mauve > cream > icy blue.
                double d = r * MaxDensity;
                double[] c = { 0.012, 0.004, 0.016 };
                Blend(c, 0.105, 0.060, 0.112, M.Step(0.02, 0.28, d));
                Blend(c, 0.290, 0.208, 0.298, M.Step(0.20, 0.65, d));
                Blend(c, 0.455, 0.345, 0.465, M.Step(0.55, 1.10, d));
                Blend(c, 0.590, 0.470, 0.585, M.Step(1.00, 1.60, d));
                Blend(c, 0.760, 0.685, 0.700, M.Step(1.45, 2.15, d));
                Blend(c, 0.825, 0.795, 0.655, M.Step(1.95, 2.75, d));
                Blend(c, 0.780, 0.905, 0.955, M.Step(2.80, 4.20, d));
                Array.Copy(c, 0, palette, i * 3, 3);
            }

            var random = new Random(7); // repeatable
            for (int i = 0; i < N; i++)
            {
                var n = new Node();
                n.Group = i % 3 == 2 ? 1 : 0;
                n.Reach = i % 7 == 3 ? 1.75 : 1;
                for (int k = 0; k < 3; k++)
                {
                    n.F1[k] = 0.5 + random.NextDouble() * 0.8;
                    n.P1[k] = random.NextDouble() * 6.283;
                    n.F2[k] = 1.2 + random.NextDouble() * 1.1;
                    n.P2[k] = random.NextDouble() * 6.283;
                }
                nodes[i] = n;
            }
        }

        static void Blend(double[] c, double r, double g, double b, double k)
        {
            c[0] = M.Lerp(c[0], r, k); c[1] = M.Lerp(c[1], g, k); c[2] = M.Lerp(c[2], b, k);
        }

        double Bend(double r)
        {
            double x = M.Clamp(r, 0, 1) * Table;
            int i = Math.Min((int)x, Table - 1);
            return M.Lerp(bendTable[i], bendTable[i + 1], x - i);
        }

        static double Wave(Node n, int k, double t)
        {
            return 0.68 * Math.Sin(t * n.F1[k] + n.P1[k]) + 0.32 * Math.Sin(t * n.F2[k] + n.P2[k]);
        }

        void MoveNodes(double t, VoiceState v)
        {
            double b0 = M.Smooth(0.5 + 0.5 * Math.Sin(t * 1.85 - 0.6)), b1 = M.Smooth(0.5 + 0.5 * Math.Sin(t * 1.85 - 1.5));
            double[] gx = { 0.10 * Math.Sin(t * 0.83), 0.24 * Math.Sin(t * 0.71 + 2) };
            double[] gy = { 0.10 * Math.Cos(t * 0.67), 0.24 * Math.Cos(t * 0.93 + 1) };
            double[] spread = { M.Lerp(0.22, 0.46, b0), M.Lerp(0.16, 0.42, b1) };
            double c = Math.Cos(t * 0.35), s = Math.Sin(t * 0.35);
            double open = 1 + 0.3 * v.Energy, buzz = 0.06 * v.Shake;
            for (int i = 0; i < N; i++)
            {
                Node n = nodes[i];
                double a = Wave(n, 0, t), b = Wave(n, 1, t), d = Wave(n, 2, t), size = spread[n.Group] * n.Reach * open;
                double x = gx[n.Group] + (a * c + d * s) * size, y = gy[n.Group] + b * size, z = (d * c - a * s) * size;
                double length = Math.Sqrt(x * x + y * y + z * z);
                if (length > 0.5) // ease points to a stop inside the glass
                {
                    double k = (0.5 + 0.18 * Math.Tanh((length - 0.5) / 0.18)) / length;
                    x *= k; y *= k; z *= k;
                }
                n.X = x + buzz * M.Flicker(i, 41, v.Clock * 20);
                n.Y = y + buzz * M.Flicker(i, 43, v.Clock * 20);
                n.Z = z;
            }
        }

        static double Nearness(double z) { return M.Clamp(0.62 + z / 0.42, 0, 1); }

        static Color DepthColor(double z, double alpha) // back: dusty pink, front: icy white
        {
            double k = Nearness(z);
            return Color.FromArgb((int)(255 * M.Clamp(alpha, 0, 1)), (int)M.Lerp(184, 236, k), (int)M.Lerp(150, 246, k), (int)M.Lerp(160, 255, k));
        }

        float ToLayer(double v) { return (float)(layerSize / 2.0 + v * layerScale); }

        void DrawLayer(double t, VoiceState v)
        {
            graphics.Clear(Color.Transparent);
            var arcs = new List<Arc>();
            double reach = 0.42 + 0.12 * v.Energy;
            for (int i = 0; i < N; i++)
            {
                var near = new List<KeyValuePair<double, int>>();
                for (int j = 0; j < N; j++)
                {
                    if (i == j) continue;
                    double dx = nodes[i].X - nodes[j].X, dy = nodes[i].Y - nodes[j].Y, dz = nodes[i].Z - nodes[j].Z;
                    double d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (d < reach) near.Add(new KeyValuePair<double, int>(d, j));
                }
                near.Sort(delegate(KeyValuePair<double, int> p, KeyValuePair<double, int> q) { return p.Key.CompareTo(q.Key); });
                for (int k = 0; k < Math.Min(MaxLinks, near.Count); k++)
                {
                    var arc = new Arc();
                    arc.A = nodes[i];
                    arc.B = nodes[near[k].Value];
                    arc.Seed = i * 97 + near[k].Value * 13 + 1;
                    arc.Strength = M.Smooth(M.Clamp((reach - near[k].Key) / 0.09, 0, 1));
                    arcs.Add(arc);
                }
            }
            arcs.Sort(delegate(Arc p, Arc q) { return (p.A.Z + p.B.Z).CompareTo(q.A.Z + q.B.Z); });
            // Lines and points are never thinner than a small orb can show.
            double fine = Math.Max(0.0045, 0.33 / radius);
            foreach (Arc arc in arcs) DrawArc(arc, t, v, fine);

            var ordered = (Node[])nodes.Clone();
            Array.Sort(ordered, delegate(Node p, Node q) { return p.Z.CompareTo(q.Z); });
            foreach (Node n in ordered)
            {
                double front = Nearness(n.Z);
                float r = (float)(Math.Max(M.Lerp(0.024, 0.036, front), M.Lerp(1.7, 2.5, front) / radius) * layerScale);
                using (var brush = new SolidBrush(DepthColor(n.Z, M.Lerp(0.6, 1, front))))
                    graphics.FillEllipse(brush, ToLayer(n.X) - r, ToLayer(n.Y) - r, 2 * r, 2 * r);
            }

            BitmapData data = layer.LockBits(new Rectangle(0, 0, layerSize, layerSize), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try { Marshal.Copy(data.Scan0, layerPixels, 0, layerPixels.Length); }
            finally { layer.UnlockBits(data); }
        }

        void DrawArc(Arc arc, double t, VoiceState v, double fine)
        {
            Node a = arc.A, b = arc.B;
            double dx = b.X - a.X, dy = b.Y - a.Y, dz = b.Z - a.Z;
            double flat = Math.Max(Math.Sqrt(dx * dx + dy * dy), 1e-4);
            double distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            int steps = Math.Max(5, (int)Math.Round(distance * 32));
            double time = t * 7 + (arc.Seed % 17) * 0.37, jitter = 0.13 * (1 + 1.1 * v.Shake);
            var points = new PointF[steps + 1];
            for (int k = 0; k <= steps; k++)
            {
                double u = k / (double)steps, q = k / 3.0;
                int i = (int)Math.Floor(q);
                double broad = M.Lerp(M.Flicker(i, arc.Seed, time * 0.5), M.Flicker(i + 1, arc.Seed, time * 0.5), q - i);
                double offset = distance * jitter * Math.Sin(Math.PI * u) * (broad + 0.45 * M.Flicker(k, arc.Seed + 991, time));
                points[k] = new PointF(ToLayer(a.X + dx * u - dy / flat * offset), ToLayer(a.Y + dy * u + dx / flat * offset));
            }
            double z = (a.Z + b.Z) / 2, front = Nearness(z);
            using (var pen = new Pen(DepthColor(z + 0.06, arc.Strength * M.Lerp(0.4, 0.95, front)),
                (float)(M.Lerp(0.8, 1.45, front) * fine * (1 + 0.5 * v.Shake) * 2 * layerScale)))
            {
                pen.LineJoin = LineJoin.Round;
                pen.StartCap = pen.EndCap = LineCap.Round;
                graphics.DrawLines(pen, points);
            }
        }

        void AddSample(double x, double y, double[] sum) // smooth lookup in the arc layer
        {
            double fx = M.Clamp(layerSize / 2.0 + x * layerScale - 0.5, 0, layerSize - 1.001);
            double fy = M.Clamp(layerSize / 2.0 + y * layerScale - 0.5, 0, layerSize - 1.001);
            int ix = (int)fx, iy = (int)fy, at = iy * layerSize + ix;
            double tx = fx - ix, ty = fy - iy;
            AddPixel(layerPixels[at], (1 - tx) * (1 - ty), sum);
            AddPixel(layerPixels[at + 1], tx * (1 - ty), sum);
            AddPixel(layerPixels[at + layerSize], (1 - tx) * ty, sum);
            AddPixel(layerPixels[at + layerSize + 1], tx * ty, sum);
        }

        static void AddPixel(int p, double weight, double[] sum)
        {
            if (p == 0) return;
            sum[0] += ((p >> 16) & 255) * weight;
            sum[1] += ((p >> 8) & 255) * weight;
            sum[2] += (p & 255) * weight;
            sum[3] += ((p >> 24) & 255) * weight;
        }

        // Returns premultiplied ARGB pixels. Anything outside the orb and its halo is fully transparent.
        public int[] Render(double t, VoiceState v, double scale)
        {
            MoveNodes(t, v);
            DrawLayer(t, v);

            // Deep sounds make a few wide waves around the glass, sharp sounds make many small ones.
            double[] modes = { 2, 3, 5, 8, 13, 21 }, speeds = { 7, -9, 12, -15, 19, -24 };
            double[] sizes = { 0.034, 0.030, 0.024, 0.018, 0.013, 0.009 };
            for (int a = 0; a < Angles; a++)
            {
                double theta = a * 2 * Math.PI / Angles, sum = 0;
                for (int m = 0; m < modes.Length; m++)
                    if (v.Ripples[m] > 0) sum += v.Ripples[m] * sizes[m] * Math.Sin(modes[m] * theta + speeds[m] * v.Clock);
                ripple[a] = sum;
            }

            scale = Math.Max(scale, 0.05);
            double soft = 1 / (radius * scale);
            double pulse = Glow * (1 + 0.04 * M.Flicker(0, 5, t * 6)) * (1 + 0.8 * v.Energy);
            double spread = 1 / (2 * GlowSize * GlowSize);
            for (int n = 0; n < N; n++) { nodeX[n] = nodes[n].X; nodeY[n] = nodes[n].Y; }
            if (Size < 260) DrawRows(0, Size, v, scale, soft, pulse, spread); // small orbs need only one CPU core
            else Parallel.For(0, 4, cores, delegate(int part)
            {
                DrawRows(Size * part / 4, Size * (part + 1) / 4, v, scale, soft, pulse, spread);
            });
            return pixels;
        }

        void DrawRows(int from, int to, VoiceState v, double scale, double soft, double pulse, double spread)
        {
            var arcs = new double[4];
            for (int i = from * Size; i < to * Size; i++) DrawPixel(i, v, scale, soft, pulse, spread, arcs);
        }

        void DrawPixel(int i, VoiceState v, double scale, double soft, double pulse, double spread, double[] arcs)
        {
            double flat = dist[i] / scale;
            double r = flat / (1 + 0.07 * v.Shake + ripple[angle[i]] * Math.Min(flat * flat, 1));
            double mask = r >= 1 + soft ? 0 : r <= 1 - soft ? 1 : 1 - M.Step(1 - soft, 1 + soft, r);

            // Soft halo, faded to nothing before the edge of the window.
            double halo = 0;
            if (mask < 1 && v.Energy > 0.015 && dist[i] < 1.38)
            {
                halo = 0.62 * v.Energy * Math.Exp(-Math.Max(r - 1, 0) * 9) * (1 - M.Step(1.12, 1.38, dist[i]));
                if (halo < 0.012) halo = 0;
            }
            if (mask <= 0 && halo <= 0) { pixels[i] = 0; return; }
            double red = 0.62 * halo, green = 0.42 * halo, blue = 0.70 * halo, alpha = halo;

            if (mask > 0)
            {
                double wave = 0;
                if (v.Shake > 0 && flat > 0.05 && flat < 0.85)
                    wave = 0.016 * v.Shake * Math.Sin(flat * 24 - v.Clock * 22) * M.Step(0.05, 0.30, flat) * (1 - M.Step(0.60, 0.85, flat));
                double at = Bend(r) + wave, x = dirX[i] * at, y = dirY[i] * at, density = 0;
                for (int n = 0; n < N; n++)
                {
                    double dx = x - nodeX[n], dy = y - nodeY[n], e = (dx * dx + dy * dy) * spread;
                    if (e < FalloffEnd) density += falloff[(int)(e * FalloffSteps)];
                }
                density *= pulse;
                int p = (int)(Math.Min(density / MaxDensity, 1) * Table) * 3;

                // The edge squeezes a lot of detail into each pixel, so average several samples there.
                int samples = r < 0.6 ? 1 : r < 0.85 ? 2 : 5;
                arcs[0] = arcs[1] = arcs[2] = arcs[3] = 0;
                for (int k = 0; k < samples; k++)
                {
                    double b = samples == 1 ? at : Bend(r + ((k + 0.5) / samples - 0.5) * soft) + wave;
                    AddSample(dirX[i] * b, dirY[i] * b, arcs);
                }
                double f = 1 / (255.0 * samples), cover = arcs[3] * f, icy = cover > 0 ? 0.65 * M.Step(0.9, 2.4, density) : 0;
                double shade = r > 0.96 ? 1 - 0.10 * M.Step(0.96, 1, r) : 1;
                double cr = (palette[p] * (1 - cover) + M.Lerp(arcs[0] * f, cover * 0.80, icy)) * shade;
                double cg = (palette[p + 1] * (1 - cover) + M.Lerp(arcs[1] * f, cover * 0.945, icy)) * shade;
                double cb = (palette[p + 2] * (1 - cover) + M.Lerp(arcs[2] * f, cover, icy)) * shade;
                red = M.Lerp(red, cr, mask); green = M.Lerp(green, cg, mask); blue = M.Lerp(blue, cb, mask);
                alpha = M.Lerp(alpha, 1, mask);
            }
            int aa = (int)(M.Clamp(alpha, 0, 1) * 255 + 0.5);
            pixels[i] = (aa << 24) | (Channel(red, aa) << 16) | (Channel(green, aa) << 8) | Channel(blue, aa);
        }

        static int Channel(double value, int alpha)
        {
            return Math.Max(0, Math.Min(alpha, (int)(value * 255 + 0.5)));
        }

        public void Dispose() { graphics.Dispose(); layer.Dispose(); }
    }

    // ---------- Transparent window above the taskbar ----------
    public sealed class OrbWindow : Form
    {
        const int HotkeyId = 1;

        [StructLayout(LayoutKind.Sequential)] struct PointI { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] struct RectI { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BlendFunction { public byte Op, Flags, Alpha, Format; }
        [StructLayout(LayoutKind.Sequential)]
        struct AppBarData { public int Size; public IntPtr Window; public uint Message, Edge; public RectI Rect; public IntPtr Param; }
        [StructLayout(LayoutKind.Sequential)]
        struct BitmapInfo
        {
            public int Size, Width, Height;
            public short Planes, Bits;
            public int Compression, ImageSize, XPels, YPels, Used, Important, Colors;
        }

        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr w, IntPtr screen, ref PointI to, ref PointI size, IntPtr dc, ref PointI from, int key, ref BlendFunction blend, int flags);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr w, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr w, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr w, int id);
        [DllImport("user32.dll")] static extern bool SystemParametersInfo(uint action, uint param, out int value, uint flags);
        [DllImport("shell32.dll")] static extern IntPtr SHAppBarMessage(uint message, ref AppBarData data);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr item);
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);

        readonly Settings settings;
        readonly OrbRenderer renderer;
        readonly VoiceAnalyzer analyzer;
        readonly VoiceState voice = new VoiceState();
        readonly Microphone microphone;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        readonly System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        readonly int diameter, gap;
        IntPtr dc, bitmap, oldBitmap, bits;
        Point home;
        double time = 2, last, shown, appear;
        bool open, calm;

        public readonly bool HotkeyReady;
        public event Action<string> Problem;

        public OrbWindow(Settings settings)
        {
            this.settings = settings;
            double dpi;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) dpi = g.DpiX / 96.0;
            diameter = (int)Math.Round(settings.Size * dpi);
            gap = (int)Math.Round(settings.Gap * dpi);
            renderer = new OrbRenderer(diameter);
            analyzer = new VoiceAnalyzer(settings.Sensitivity);

            Text = "Orb Popup";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            Size = new Size(renderer.Size, renderer.Size);
            IntPtr handle = Handle; // created now, so other threads can reach the window while it is hidden

            microphone = new Microphone(analyzer, delegate(string message)
            {
                Post(delegate { microphone.Stop(); if (Problem != null) Problem(message); });
            });

            var info = new BitmapInfo();
            info.Size = 40;
            info.Width = renderer.Size;
            info.Height = -renderer.Size; // top row first
            info.Planes = 1;
            info.Bits = 32;
            dc = CreateCompatibleDC(IntPtr.Zero);
            bitmap = CreateDIBSection(dc, ref info, 0, out bits, IntPtr.Zero, 0);
            if (dc == IntPtr.Zero || bitmap == IntPtr.Zero) throw new InvalidOperationException("Windows could not create the orb picture.");
            oldBitmap = SelectObject(dc, bitmap);

            HotkeyReady = RegisterHotKey(handle, HotkeyId, 0x4000 | 0x1 | 0x2, (uint)Keys.O); // Ctrl+Alt+O
            timer.Interval = 15;
            timer.Tick += delegate { Frame(); };
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams p = base.CreateParams;
                p.ExStyle |= 0x80000 | 0x8 | 0x80 | 0x8000000; // layered, always on top, not in Alt+Tab, never takes focus
                return p;
            }
        }

        public void Post(Action action)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); }
            catch (InvalidOperationException) { } // the app is closing
        }

        // Bottom centre of the main screen. Leaves room for the taskbar even when it is set to auto-hide.
        Point FindHome()
        {
            Screen screen = Screen.PrimaryScreen;
            int bottom = screen.WorkingArea.Bottom;
            var bar = new AppBarData();
            bar.Size = Marshal.SizeOf(typeof(AppBarData));
            if (SHAppBarMessage(5, ref bar) != IntPtr.Zero && bar.Edge == 3)
            {
                int height = bar.Rect.Bottom - bar.Rect.Top;
                if (height > 0 && height < screen.Bounds.Height / 3) bottom = Math.Min(bottom, screen.Bounds.Bottom - height);
            }
            int centerY = bottom - gap - (int)Math.Ceiling(diameter / 2.0);
            return new Point(screen.Bounds.Left + (screen.Bounds.Width - renderer.Size) / 2, centerY - renderer.Size / 2);
        }

        public void Open()
        {
            shown = voice.Clock;
            if (!open)
            {
                open = true;
                int animations;
                calm = SystemParametersInfo(0x1042, 0, out animations, 0) && animations == 0;
                home = FindHome();
                last = watch.Elapsed.TotalSeconds;
                microphone.Start();
                if (!Visible)
                {
                    Draw();
                    Show();
                }
                timer.Start();
            }
            SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x1 | 0x2 | 0x10); // back on top, without taking focus
        }

        public void CloseOrb()
        {
            open = false; // Frame() plays the closing animation
            microphone.Stop();
        }

        public void Toggle()
        {
            if (open) CloseOrb(); else Open();
        }

        void Frame()
        {
            double now = watch.Elapsed.TotalSeconds, dt = M.Clamp(now - last, 0, 0.05);
            last = now;
            voice.Update(analyzer, dt, settings.Motion * (calm ? 0.25 : 1));
            time += dt * (calm ? 0.25 : 1 + 0.8 * voice.Energy);
            if (open && voice.Clock - Math.Max(shown, voice.LastHeard) > settings.HideAfter) CloseOrb();

            appear = M.Clamp(appear + (open ? dt / 0.34 : -dt / 0.22), 0, 1);
            if (!open && appear <= 0)
            {
                timer.Stop();
                Hide();
                return;
            }
            Draw();

            // Fewer frames while it is quiet, which saves power.
            int pace = appear < 1 || voice.Level > 0.02 || voice.Energy > 0.05 ? 15 : 30;
            if (timer.Interval != pace) timer.Interval = pace;
        }

        void Draw()
        {
            double k = appear - 1, scale = 1, rise = 0;
            if (!calm)
            {
                scale = open ? 1 + 2.4 * k * k * k + 1.4 * k * k : M.Smooth(appear); // a small bounce as it opens
                scale = M.Lerp(0.25, 1, scale);
                rise = (1 - M.Smooth(appear)) * 14;
            }
            int[] pixels = renderer.Render(time, voice, scale);
            Marshal.Copy(pixels, 0, bits, pixels.Length);

            PointI to, size, from;
            to.X = home.X; to.Y = home.Y + (int)Math.Round(rise);
            size.X = size.Y = renderer.Size;
            from.X = from.Y = 0;
            BlendFunction blend;
            blend.Op = 0; blend.Flags = 0; blend.Format = 1;
            blend.Alpha = (byte)(255 * M.Clamp(appear * 1.8, 0, 1));
            UpdateLayeredWindow(Handle, IntPtr.Zero, ref to, ref size, dc, ref from, 0, ref blend, 2);
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            CloseOrb();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x312 && m.WParam.ToInt32() == HotkeyId) { Toggle(); return; }
            if (m.Msg == 0x21) { m.Result = new IntPtr(3); return; } // a click does not take focus from your app
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose();
                if (microphone != null) microphone.Stop();
                if (IsHandleCreated) UnregisterHotKey(Handle, HotkeyId);
                if (renderer != null) renderer.Dispose();
            }
            if (dc != IntPtr.Zero)
            {
                SelectObject(dc, oldBitmap);
                DeleteObject(bitmap);
                DeleteDC(dc);
                dc = IntPtr.Zero;
            }
            base.Dispose(disposing);
        }
    }

    // ---------- App: icon near the clock, wake phrase and commands ----------
    sealed class OrbApp : ApplicationContext
    {
        readonly Settings settings;
        readonly OrbWindow window;
        readonly NotifyIcon tray = new NotifyIcon();
        readonly MenuItem wakeItem;
        readonly System.Windows.Forms.Timer retry = new System.Windows.Forms.Timer();
        WakeListener wake;
        bool warned;

        public OrbApp(Settings settings, string settingsPath, EventWaitHandle[] signals, bool background)
        {
            this.settings = settings;
            window = new OrbWindow(settings);
            window.Problem += Warn;

            wakeItem = new MenuItem("Listen for wake phrase", delegate { SetWake(!wakeItem.Checked); });
            tray.ContextMenu = new ContextMenu(new[]
            {
                new MenuItem("Show or hide orb\tCtrl+Alt+O", delegate { window.Toggle(); }),
                wakeItem,
                new MenuItem("-"),
                new MenuItem("Edit settings", delegate
                {
                    try { System.Diagnostics.Process.Start("notepad.exe", "\"" + settingsPath + "\""); }
                    catch (Exception e) { Warn(e.Message); }
                }),
                new MenuItem("Exit", delegate { Quit(); })
            });
            tray.Icon = MakeIcon();
            tray.DoubleClick += delegate { window.Open(); };
            tray.Visible = true;

            retry.Interval = 10000;
            retry.Tick += delegate { retry.Stop(); if (wakeItem.Checked) StartWake(); };
            SetWake(settings.VoiceWake);
            if (!window.HotkeyReady) Warn("Another app is already using Ctrl+Alt+O, so the shortcut is off.");

            var thread = new Thread(delegate()
            {
                while (true)
                {
                    int which = WaitHandle.WaitAny(signals);
                    if (which == 0) window.Post(window.Open);
                    else if (which == 1) window.Post(window.CloseOrb);
                    else if (which == 2) window.Post(window.Toggle);
                    else { window.Post(Quit); return; }
                }
            });
            thread.IsBackground = true;
            thread.Start();
            if (!background) window.Open();
        }

        void SetWake(bool on)
        {
            wakeItem.Checked = on;
            warned = false;
            retry.Stop();
            StopWake();
            if (on) StartWake(); else UpdateTip();
        }

        void StopWake()
        {
            if (wake != null) wake.Dispose();
            wake = null;
        }

        void StartWake()
        {
            StopWake();
            WakeListener created = null;
            try
            {
                created = new WakeListener(settings,
                    delegate { window.Post(window.Open); },
                    delegate(string message) { window.Post(delegate { if (wake == created) WakeFailed(message); }); });
                wake = created;
                created.Start();
                warned = false;
            }
            catch (Exception e) { WakeFailed(e.Message); }
            UpdateTip();
        }

        void WakeFailed(string message)
        {
            StopWake();
            if (!warned) Warn("The wake phrase isn't working: " + message + " It will keep trying. Ctrl+Alt+O still opens the orb.");
            warned = true;
            if (wakeItem.Checked) retry.Start();
            UpdateTip();
        }

        void UpdateTip()
        {
            string tip = wake != null ? "Orb: say \"" + settings.WakePhrases[0] + "\"" : "Orb: press Ctrl+Alt+O";
            tray.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        void Warn(string message) { tray.ShowBalloonTip(8000, "Orb Popup", message, ToolTipIcon.Warning); }

        void Quit()
        {
            retry.Stop();
            StopWake();
            tray.Visible = false;
            tray.Dispose();
            window.Dispose();
            ExitThread();
        }

        static Icon MakeIcon()
        {
            using (var b = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(b))
                using (var fill = new SolidBrush(Color.FromArgb(40, 22, 46)))
                using (var rim = new Pen(Color.FromArgb(214, 190, 220), 3))
                using (var core = new SolidBrush(Color.FromArgb(198, 236, 255)))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.FillEllipse(fill, 2, 2, 28, 28);
                    g.DrawEllipse(rim, 3, 3, 26, 26);
                    g.FillEllipse(core, 11, 11, 10, 10);
                }
                return Icon.FromHandle(b.GetHicon()); // used until the app closes
            }
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            string[] commands = { "--show", "--hide", "--toggle", "--exit" };
            var signals = new EventWaitHandle[commands.Length];
            for (int i = 0; i < commands.Length; i++)
                signals[i] = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\OrbPopup" + commands[i]);

            string command = args.Length > 0 ? args[0].ToLowerInvariant() : "--show";
            bool first;
            using (var single = new Mutex(true, @"Local\OrbPopup-running", out first))
            {
                if (!first) // already running: pass the command on
                {
                    int which = Array.IndexOf(commands, command);
                    if (which >= 0) signals[which].Set();
                    return;
                }
                if (command == "--hide" || command == "--exit") return;

                Application.EnableVisualStyles();
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "OrbSettings.txt");
                try { Application.Run(new OrbApp(Settings.Load(path), path, signals, command == "--background")); }
                catch (Exception e) { MessageBox.Show(e.Message, "Orb Popup couldn't start", MessageBoxButtons.OK, MessageBoxIcon.Error); }
                GC.KeepAlive(single);
            }
        }
    }
}
