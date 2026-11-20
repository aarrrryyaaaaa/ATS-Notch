using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace VNotch.Services;

/// <summary>
/// Captures system audio via WASAPI Loopback and drives Lenovo ITE 4-zone RGB keyboards
/// (VID_048D, UsagePage 0xFF89, Usage 0x00CC, 33-byte Feature Report) with Notch-style
/// wave, simultaneous, alternating, and 4-band spectrum animations + custom colors.
/// </summary>
internal static partial class KeyboardRgbSpectrumService
{
    private const string LogCategory = "KB-RGB";
    private const ushort IteVendorId = 0x048D;
    private const ushort RgbUsagePage = 0xFF89;
    private const ushort RgbUsage = 0x00CC;
    private const int RgbFeatureReportLength = 33;

    private static readonly object LifecycleLock = new();
    private static Thread? _workerThread;
    private static volatile bool _running;
    private static volatile string _palette = "cyberpunk";
    private static volatile string _mode = "notch_wave";
    private static volatile string _customHex = "#38BDF8";
    private static volatile int _speed = 5;
    private static volatile bool _enabled;
    private static volatile int _lastTypedZone = 1;
    private static long _lastKeyTickMs;

    internal static bool IsSupportedDevicePresent()
    {
        using var handle = OpenRgbHidDevice();
        return handle != null && !handle.IsInvalid;
    }

    internal static void NotifyKeyPressed(int vkCode)
    {
        if (!_enabled) return;
        int zone = vkCode switch
        {
            // Left zone (WASD, Q-R, A-F, Z-V, Tab, Caps, LShift, LCtrl, 1-4)
            0x09 or 0x14 or 0xA0 or 0xA2 or 0x5B or 0xC0 or
            0x31 or 0x32 or 0x33 or 0x34 or
            0x51 or 0x57 or 0x45 or 0x52 or
            0x41 or 0x53 or 0x44 or 0x46 or
            0x5A or 0x58 or 0x43 or 0x56 => 0,
            // Center-left (5-7, T-U, G-J, B-N)
            0x35 or 0x36 or 0x37 or
            0x54 or 0x59 or 0x55 or
            0x47 or 0x48 or 0x4A or
            0x42 or 0x4E => 1,
            // Center-right (8-0, I-P, K-L, M, Enter, Backspace, Space)
            0x38 or 0x39 or 0x30 or 0x20 or 0x08 or 0x0D or
            0x49 or 0x4F or 0x50 or
            0x4B or 0x4C or 0x4D or
            0xBA or 0xBB or 0xBC or 0xBD or 0xBE or 0xBF or 0xDB or 0xDC or 0xDD or 0xDE => 2,
            // Right / Numpad / Arrows
            _ => 3
        };
        _lastTypedZone = zone;
        Volatile.Write(ref _lastKeyTickMs, Environment.TickCount64);
    }

    internal static void Configure(bool enabled, string? palette, string? mode = null, string? customHex = null, int speed = 5)
    {
        _palette = NormalizePalette(palette);
        _mode = NormalizeMode(mode);
        _customHex = NormalizeHex(customHex);
        _speed = Math.Clamp(speed, 1, 10);
        if (_enabled == enabled) return;
        _enabled = enabled;

        if (enabled) Start();
        else Stop();
    }

    internal static string NormalizePalette(string? palette)
    {
        return (palette ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "cyberpunk" => "cyberpunk",
            "rainbow" => "rainbow",
            "fire" => "fire",
            "ocean" => "ocean",
            "aurora" => "aurora",
            "sunset" => "sunset",
            "white" => "white",
            "custom" => "custom",
            _ => "cyberpunk"
        };
    }

    internal static string NormalizeMode(string? mode)
    {
        return (mode ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "off" => "off",
            "notch_wave" => "notch_wave",
            "running_bounce" => "running_bounce",
            "running_loop" => "running_loop",
            "comet_trail" => "comet_trail",
            "dual_collision" => "dual_collision",
            "alternate_pairs" => "alternate_pairs",
            "light_show" => "light_show",
            "typing_reactive" => "typing_reactive",
            "simultaneous" => "simultaneous",
            "alternating" => "alternating",
            "center_out" => "center_out",
            "sparkle" => "sparkle",
            "strobe_beat" => "strobe_beat",
            "rainbow_flow" => "rainbow_flow",
            "spectrum" => "spectrum",
            _ => "notch_wave"
        };
    }

    internal static string NormalizeHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return "#38BDF8";
        string s = hex.Trim();
        if (!s.StartsWith('#')) s = "#" + s;
        if (s.Length == 7 && uint.TryParse(s.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
            return s.ToUpperInvariant();
        return "#38BDF8";
    }

    private static (byte R, byte G, byte B) ParseHexRgb(string hex)
    {
        string norm = NormalizeHex(hex);
        byte r = byte.Parse(norm.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        byte g = byte.Parse(norm.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        byte b = byte.Parse(norm.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return (r, g, b);
    }

    private static void Start()
    {
        lock (LifecycleLock)
        {
            if (_running) return;
            _running = true;
            _workerThread = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "ATS-Notch-KbRgbSpectrum",
                Priority = ThreadPriority.BelowNormal
            };
            _workerThread.Start();
        }
    }

    internal static void Stop()
    {
        Thread? toJoin;
        lock (LifecycleLock)
        {
            _enabled = false;
            if (!_running) return;
            _running = false;
            toJoin = _workerThread;
            _workerThread = null;
        }
        try { toJoin?.Join(600); } catch { }
        TurnOffLeds();
    }

    private static void TurnOffLeds()
    {
        try
        {
            using var hid = OpenRgbHidDevice();
            if (hid != null && !hid.IsInvalid)
                SendZonesFeatureReport(hid, new (byte, byte, byte)[4], brightness: 0);
        }
        catch { }
    }

    private static void WorkerLoop()
    {
        SafeFileHandle? hid = null;
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioCaptureClient? captureClient = null;

        try
        {
            hid = OpenRgbHidDevice();
            if (hid == null || hid.IsInvalid)
            {
                RuntimeLog.Warn(LogCategory, "No compatible Lenovo 4-zone ITE RGB keyboard (0x048D / 0xFF89:0x00CC) found.");
                return;
            }

            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            if (enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 0 /* eConsole */, out device) != 0 || device == null)
                return;

            Guid iidAudioClient = typeof(IAudioClient).GUID;
            if (device.Activate(ref iidAudioClient, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var acObj) != 0)
                return;
            audioClient = (IAudioClient)acObj;

            if (audioClient.GetMixFormat(out IntPtr formatPtr) != 0 || formatPtr == IntPtr.Zero)
                return;

            int channels = 2;
            int sampleRate = 48000;
            int bitsPerSample = 32;
            bool isFloat = true;
            try
            {
                var wf = Marshal.PtrToStructure<WAVEFORMATEX>(formatPtr);
                channels = Math.Max(1, (int)wf.nChannels);
                sampleRate = Math.Max(8000, wf.nSamplesPerSec);
                bitsPerSample = wf.wBitsPerSample;
                isFloat = wf.wFormatTag == 3 || (wf.wFormatTag == 0xFFFE && bitsPerSample == 32);
                const uint AudclntStreamflagsLoopback = 0x00020000;
                int hr = audioClient.Initialize(0 /* SHARED */, AudclntStreamflagsLoopback, 400_000 /* 40ms */, 0, formatPtr, IntPtr.Zero);
                if (hr != 0) return;
            }
            finally
            {
                Marshal.FreeCoTaskMem(formatPtr);
            }

            Guid iidCapture = typeof(IAudioCaptureClient).GUID;
            if (audioClient.GetService(ref iidCapture, out var capObj) != 0)
                return;
            captureClient = (IAudioCaptureClient)capObj;

            if (audioClient.Start() != 0) return;

            double[] bandFreqs = [75.0, 260.0, 1100.0, 4200.0];
            double[] bandEnv = new double[4];
            double[] bandPeak = [0.02, 0.02, 0.02, 0.02];
            double[] zoneLevels = new double[4];
            double[] window = new double[256];
            int winPos = 0;

            double smoothedOverall = 0;
            double peakOverall = 0.02;
            double notchWavePhase = 0;
            double rainbowPhase = 0;
            double chasePos = 0;
            bool beatArmed = true;
            int beatStep = 0;
            int showStage = 0;
            long showStageStartMs = Environment.TickCount64;
            long lastAutoStepMs = Environment.TickCount64;
            long lastSendMs = 0;

            while (_running && _enabled)
            {
                Thread.Sleep(25);
                if (!_running || !_enabled) break;

                bool gotAudio = false;
                double frameMax = 0;
                while (captureClient.GetNextPacketSize(out uint packetFrames) == 0 && packetFrames > 0)
                {
                    if (captureClient.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint flags, out _, out _) != 0)
                        break;
                    try
                    {
                        bool silent = (flags & 0x2 /* AUDCLNT_BUFFERFLAGS_SILENT */) != 0;
                        int stride = Math.Max(1, (int)(numFrames / 64));
                        int stepBytes = channels * (bitsPerSample / 8);
                        for (int f = 0; f < numFrames; f += stride)
                        {
                            double mono = 0;
                            if (!silent)
                            {
                                IntPtr framePtr = IntPtr.Add(dataPtr, f * stepBytes);
                                if (isFloat && bitsPerSample == 32)
                                {
                                    float l = Marshal.PtrToStructure<float>(framePtr);
                                    float r = channels > 1 ? Marshal.PtrToStructure<float>(IntPtr.Add(framePtr, 4)) : l;
                                    mono = (l + r) * 0.5;
                                }
                                else if (bitsPerSample == 16)
                                {
                                    short l = Marshal.ReadInt16(framePtr);
                                    short r = channels > 1 ? Marshal.ReadInt16(IntPtr.Add(framePtr, 2)) : l;
                                    mono = (l + r) / 65536.0;
                                }
                            }
                            window[winPos] = mono;
                            winPos = (winPos + 1) & 255;
                            double absM = Math.Abs(mono);
                            if (absM > frameMax) frameMax = absM;
                            if (!silent && absM > 0.0008) gotAudio = true;
                        }
                    }
                    finally
                    {
                        _ = captureClient.ReleaseBuffer(numFrames);
                    }
                }

                long now = Environment.TickCount64;
                if (now - lastSendMs < 30) continue;
                lastSendMs = now;

                double[] mags = new double[4];
                if (gotAudio)
                {
                    for (int b = 0; b < 4; b++)
                    {
                        double k = 2.0 * Math.Cos(2.0 * Math.PI * bandFreqs[b] / Math.Max(8000, sampleRate) * 4.0);
                        double s0 = 0, s1 = 0, s2 = 0;
                        for (int i = 0; i < 256; i++)
                        {
                            double sample = window[(winPos + i) & 255];
                            s0 = sample + k * s1 - s2;
                            s2 = s1;
                            s1 = s0;
                        }
                        mags[b] = Math.Sqrt(Math.Max(0, s1 * s1 + s2 * s2 - k * s1 * s2)) / 128.0;
                    }
                }

                for (int b = 0; b < 4; b++)
                {
                    bandPeak[b] = Math.Max(0.015, Math.Max(mags[b], bandPeak[b] * 0.992));
                    double norm = Math.Clamp(mags[b] / bandPeak[b], 0.0, 1.0);
                    norm = Math.Pow(norm, 0.72);
                    bandEnv[b] = norm > bandEnv[b]
                        ? bandEnv[b] * 0.30 + norm * 0.70
                        : bandEnv[b] * 0.80 + norm * 0.20;
                }

                peakOverall = Math.Max(0.02, Math.Max(frameMax, peakOverall * 0.992));
                double overallNorm = gotAudio ? Math.Clamp(Math.Pow(frameMax / peakOverall, 0.65), 0.0, 1.0) : 0.0;
                smoothedOverall = overallNorm > smoothedOverall
                    ? smoothedOverall * 0.35 + overallNorm * 0.65
                    : smoothedOverall * 0.80 + overallNorm * 0.20;

                double speedMul = 0.45 + (_speed - 1) * (1.55 / 9.0); // 0.45x .. 2.00x
                string activeMode = _mode;
                if (activeMode == "off")
                {
                    Array.Clear(zoneLevels, 0, 4);
                    if (!SendZonesFeatureReport(hid, new (byte, byte, byte)[4], brightness: 0))
                    {
                        hid.Dispose();
                        hid = OpenRgbHidDevice();
                        if (hid == null || hid.IsInvalid) break;
                    }
                    Thread.Sleep(250);
                    continue;
                }
                if (activeMode == "notch_wave")
                {
                    notchWavePhase += (smoothedOverall > 0.04 ? (0.42 + smoothedOverall * 0.35) : 0.16) * speedMul;
                    double baseLevel = 0.34 + smoothedOverall * 0.56;
                    double amp = 0.24 + smoothedOverall * 0.32;
                    double[] mult = [0.80, 1.05, 1.05, 0.80];
                    for (int z = 0; z < 4; z++)
                    {
                        zoneLevels[z] = Math.Clamp(baseLevel * mult[z] + Math.Sin(notchWavePhase + z * 1.15) * amp, 0.10, 1.0);
                    }
                }
                else if (activeMode == "running_bounce")
                {
                    int intervalMs = Math.Max(60, (int)(220 / speedMul));
                    if (now - lastAutoStepMs >= intervalMs)
                    {
                        beatStep = (beatStep + 1) % 6; // 0 -> 1 -> 2 -> 3 -> 2 -> 1
                        lastAutoStepMs = now;
                    }
                    int activeZone = beatStep <= 3 ? beatStep : 6 - beatStep;
                    for (int z = 0; z < 4; z++)
                        zoneLevels[z] = z == activeZone ? 1.0 : 0.0;
                }
                else if (activeMode == "running_loop")
                {
                    int intervalMs = Math.Max(60, (int)(220 / speedMul));
                    if (now - lastAutoStepMs >= intervalMs)
                    {
                        beatStep = (beatStep + 1) % 4; // 0 -> 1 -> 2 -> 3
                        lastAutoStepMs = now;
                    }
                    for (int z = 0; z < 4; z++)
                        zoneLevels[z] = z == beatStep ? 1.0 : 0.0;
                }
                else if (activeMode == "comet_trail")
                {
                    // Smooth Knight Rider / Comet head with fading afterglow tail
                    notchWavePhase += 0.14 * speedMul;
                    double head = 1.5 + 1.5 * Math.Sin(notchWavePhase); // smooth 0.0 .. 3.0 .. 0.0
                    for (int z = 0; z < 4; z++)
                    {
                        double dist = Math.Abs(z - head);
                        double target = dist < 1.15 ? Math.Pow(Math.Max(0, 1.0 - dist / 1.15), 1.35) : 0.0;
                        zoneLevels[z] = target > zoneLevels[z] ? target : zoneLevels[z] * 0.80;
                        if (zoneLevels[z] < 0.02) zoneLevels[z] = 0.0;
                    }
                }
                else if (activeMode == "dual_collision")
                {
                    // Two lights collide in center (1,2) and bounce out to edges (0,3)
                    notchWavePhase += 0.18 * speedMul;
                    double inner = Math.Max(0, Math.Sin(notchWavePhase));
                    double outer = Math.Max(0, -Math.Sin(notchWavePhase));
                    zoneLevels[0] = outer > 0.12 ? outer : 0.0;
                    zoneLevels[3] = zoneLevels[0];
                    zoneLevels[1] = inner > 0.12 ? inner : 0.0;
                    zoneLevels[2] = zoneLevels[1];
                }
                else if (activeMode == "alternate_pairs")
                {
                    notchWavePhase += 0.11 * speedMul;
                    double s = 0.5 + 0.5 * Math.Sin(notchWavePhase);
                    double pair13 = Math.Pow(s, 1.4);
                    double pair24 = Math.Pow(1.0 - s, 1.4);
                    zoneLevels[0] = pair13;
                    zoneLevels[2] = pair13;
                    zoneLevels[1] = pair24;
                    zoneLevels[3] = pair24;
                }
                else if (activeMode == "light_show")
                {
                    int stageDurationMs = Math.Max(5000, (int)(9000 / Math.Sqrt(speedMul)));
                    if (now - showStageStartMs >= stageDurationMs)
                    {
                        showStage = (showStage + 1) % 5;
                        showStageStartMs = now;
                        beatStep = 0;
                        lastAutoStepMs = now;
                    }

                    if (showStage == 0)
                    {
                        // Stage 1: Kanan <-> Kiri Comet Sweep (zona lain benar-benar OFF)
                        notchWavePhase += 0.14 * speedMul;
                        double head = 1.5 + 1.5 * Math.Sin(notchWavePhase);
                        for (int z = 0; z < 4; z++)
                        {
                            double dist = Math.Abs(z - head);
                            double target = dist < 0.85 ? Math.Pow(Math.Max(0, 1.0 - dist / 0.85), 1.35) : 0.0;
                            zoneLevels[z] = target > zoneLevels[z] ? target : zoneLevels[z] * 0.65;
                            if (zoneLevels[z] < 0.08) zoneLevels[z] = 0.0;
                        }
                    }
                    else if (showStage == 1)
                    {
                        // Stage 2: 1+3 & 2+4 Smooth Alternation (pasangan non-aktif benar-benar OFF, tanpa strobo)
                        notchWavePhase += 0.11 * speedMul;
                        double wave = Math.Sin(notchWavePhase);
                        double pair13 = wave > 0.12 ? Math.Pow((wave - 0.12) / 0.88, 1.25) : 0.0;
                        double pair24 = wave < -0.12 ? Math.Pow((-wave - 0.12) / 0.88, 1.25) : 0.0;
                        zoneLevels[0] = pair13;
                        zoneLevels[2] = pair13;
                        zoneLevels[1] = pair24;
                        zoneLevels[3] = pair24;
                    }
                    else if (showStage == 2)
                    {
                        // Stage 3: Wave bolak-balik (Kiri -> Kanan lalu Kanan -> Kiri) dengan zona OFF
                        long stageElapsed = now - showStageStartMs;
                        double dir = stageElapsed < (stageDurationMs / 2) ? 1.0 : -1.0;
                        notchWavePhase += 0.16 * speedMul;
                        for (int z = 0; z < 4; z++)
                        {
                            double w = Math.Sin(notchWavePhase - dir * z * 1.35);
                            zoneLevels[z] = w > 0.10 ? Math.Pow((w - 0.10) / 0.90, 1.15) : 0.0;
                        }
                    }
                    else if (showStage == 3)
                    {
                        // Stage 4: Dual Collision (Tengah <-> Pinggir, pasangan lain benar-benar OFF)
                        notchWavePhase += 0.14 * speedMul;
                        double wave = Math.Sin(notchWavePhase);
                        double inner = wave > 0.12 ? Math.Pow((wave - 0.12) / 0.88, 1.2) : 0.0;
                        double outer = wave < -0.12 ? Math.Pow((-wave - 0.12) / 0.88, 1.2) : 0.0;
                        zoneLevels[0] = outer;
                        zoneLevels[3] = outer;
                        zoneLevels[1] = inner;
                        zoneLevels[2] = inner;
                    }
                    else
                    {
                        // Stage 5: Smooth Curtain Build-Up & Cascade (zona padam benar-benar OFF)
                        int intervalMs = Math.Max(220, (int)(450 / speedMul));
                        if (now - lastAutoStepMs >= intervalMs)
                        {
                            beatStep = (beatStep + 1) % 8; // 0..3 fill, 4..7 clear
                            lastAutoStepMs = now;
                        }
                        for (int z = 0; z < 4; z++)
                        {
                            bool on = beatStep < 4 ? (z <= beatStep) : (z > (beatStep - 4));
                            zoneLevels[z] = on
                                ? Math.Min(1.0, zoneLevels[z] + 0.25)
                                : zoneLevels[z] * 0.65;
                            if (zoneLevels[z] < 0.08) zoneLevels[z] = 0.0;
                        }
                    }
                }
                else if (activeMode == "typing_reactive")
                {
                    // Lights up the typed zone + ripples outward, with gentle idle glow
                    long keyAge = now - Volatile.Read(ref _lastKeyTickMs);
                    if (keyAge < 90)
                    {
                        int tz = Math.Clamp(_lastTypedZone, 0, 3);
                        zoneLevels[tz] = 1.0;
                        if (tz > 0) zoneLevels[tz - 1] = Math.Max(zoneLevels[tz - 1], 0.45);
                        if (tz < 3) zoneLevels[tz + 1] = Math.Max(zoneLevels[tz + 1], 0.45);
                    }
                    else
                    {
                        for (int z = 0; z < 4; z++)
                        {
                            zoneLevels[z] = zoneLevels[z] * 0.86;
                            if (zoneLevels[z] < 0.02) zoneLevels[z] = 0.0;
                        }
                    }
                    // Gentle ambient floor if idle for >2s so keyboard stays softly visible
                    if (keyAge > 2000)
                    {
                        notchWavePhase += 0.08 * speedMul;
                        double ambient = 0.18 + 0.10 * Math.Sin(notchWavePhase);
                        for (int z = 0; z < 4; z++)
                            zoneLevels[z] = Math.Max(zoneLevels[z], ambient);
                    }
                }
                else if (activeMode == "simultaneous")
                {
                    notchWavePhase += smoothedOverall > 0.04 ? 0.25 : 0.10;
                    double idleBreath = 0.38 + 0.26 * Math.Sin(notchWavePhase);
                    double level = Math.Max(idleBreath, smoothedOverall);
                    for (int z = 0; z < 4; z++) zoneLevels[z] = Math.Clamp(level, 0.12, 1.0);
                }
                else if (activeMode == "alternating")
                {
                    double bass = bandEnv[0];
                    bool stepped = false;
                    if (beatArmed && bass > 0.56)
                    {
                        beatStep = (beatStep + 1) % 6;
                        beatArmed = false;
                        lastAutoStepMs = now;
                        stepped = true;
                    }
                    else if (bass < 0.36)
                    {
                        beatArmed = true;
                    }
                    if (!stepped && now - lastAutoStepMs >= 460)
                    {
                        beatStep = (beatStep + 1) % 6;
                        lastAutoStepMs = now;
                    }
                    int activeZone = beatStep <= 3 ? beatStep : 6 - beatStep;
                    chasePos = chasePos * 0.58 + activeZone * 0.42;
                    double drive = Math.Max(0.72, smoothedOverall);
                    for (int z = 0; z < 4; z++)
                    {
                        double dist = Math.Abs(z - chasePos);
                        double weight = Math.Clamp(1.0 - dist * 0.78, 0.12, 1.0);
                        zoneLevels[z] = Math.Clamp(drive * weight, 0.10, 1.0);
                    }
                }
                else if (activeMode == "center_out")
                {
                    notchWavePhase += 0.14 + smoothedOverall * 0.25;
                    double idleCenter = 0.50 + 0.32 * Math.Sin(notchWavePhase);
                    double idleOuter = 0.50 + 0.32 * Math.Sin(notchWavePhase - 1.3);
                    double bass = Math.Max(idleCenter, bandEnv[0] * 0.85 + smoothedOverall * 0.25);
                    double treble = Math.Max(idleOuter, bandEnv[3] * 0.55 + smoothedOverall * 0.45);
                    zoneLevels[1] = Math.Clamp(bass, 0.12, 1.0);
                    zoneLevels[2] = zoneLevels[1];
                    zoneLevels[0] = Math.Clamp(treble, 0.12, 1.0);
                    zoneLevels[3] = zoneLevels[0];
                }
                else if (activeMode == "sparkle")
                {
                    double energy = Math.Max(0.45, Math.Max(smoothedOverall, bandEnv[3]));
                    for (int z = 0; z < 4; z++)
                    {
                        double decay = zoneLevels[z] * 0.84;
                        double chance = smoothedOverall > 0.08 ? 0.34 : 0.12;
                        double burst = Random.Shared.NextDouble() < chance
                            ? Math.Clamp(energy * (0.65 + Random.Shared.NextDouble() * 0.40), 0.20, 1.0)
                            : 0.0;
                        zoneLevels[z] = Math.Clamp(Math.Max(0.14, Math.Max(decay, burst)), 0.14, 1.0);
                    }
                }
                else if (activeMode == "strobe_beat")
                {
                    double bass = bandEnv[0];
                    bool triggered = false;
                    if (beatArmed && bass > 0.62)
                    {
                        beatStep = (beatStep + 1) % 2;
                        beatArmed = false;
                        lastAutoStepMs = now;
                        triggered = true;
                    }
                    else
                    {
                        if (bass < 0.38) beatArmed = true;
                        if (now - lastAutoStepMs >= 520)
                        {
                            beatStep = (beatStep + 1) % 2;
                            lastAutoStepMs = now;
                            triggered = true;
                        }
                    }
                    if (triggered)
                    {
                        for (int z = 0; z < 4; z++)
                            zoneLevels[z] = (z % 2 == beatStep) ? 1.0 : 0.20;
                    }
                    else
                    {
                        for (int z = 0; z < 4; z++)
                            zoneLevels[z] = Math.Clamp(Math.Max(zoneLevels[z] * 0.82, 0.16), 0.16, 1.0);
                    }
                }
                else if (activeMode == "rainbow_flow")
                {
                    notchWavePhase += 0.18 * speedMul;
                    for (int z = 0; z < 4; z++)
                        zoneLevels[z] = Math.Clamp(0.62 + Math.Sin(notchWavePhase + z * 1.1) * 0.28, 0.25, 1.0);
                }
                else
                {
                    notchWavePhase += 0.14;
                    for (int z = 0; z < 4; z++)
                    {
                        double idleFloor = 0.24 + 0.14 * Math.Sin(notchWavePhase + z * 0.95);
                        zoneLevels[z] = Math.Clamp(Math.Max(idleFloor, bandEnv[z]), 0.12, 1.0);
                    }
                }

                bool isNonAudioMode = activeMode is "running_bounce" or "running_loop" or "comet_trail" or "dual_collision" or "alternate_pairs" or "light_show" or "typing_reactive" or "rainbow_flow";
                double rainbowStep = isNonAudioMode ? 0.014 * speedMul : (0.014 + bandEnv[0] * 0.03);
                rainbowPhase = (rainbowPhase + rainbowStep) % 1.0;
                BuildPaletteColors(_palette, _customHex, zoneLevels, rainbowPhase, out var zones);
                if (!SendZonesFeatureReport(hid, zones, brightness: 2))
                {
                    hid.Dispose();
                    hid = OpenRgbHidDevice();
                    if (hid == null || hid.IsInvalid) break;
                }
            }
        }
        catch (Exception ex)
        {
            RuntimeLog.Error(LogCategory, ex, "Keyboard RGB spectrum worker stopped");
        }
        finally
        {
            try { audioClient?.Stop(); } catch { }
            if (captureClient != null) try { Marshal.ReleaseComObject(captureClient); } catch { }
            if (audioClient != null) try { Marshal.ReleaseComObject(audioClient); } catch { }
            if (device != null) try { Marshal.ReleaseComObject(device); } catch { }
            if (enumerator != null) try { Marshal.ReleaseComObject(enumerator); } catch { }
            hid?.Dispose();
        }
    }

    private static void BuildPaletteColors(
        string palette,
        string customHex,
        double[] levels,
        double rainbowPhase,
        out (byte R, byte G, byte B)[] zones)
    {
        zones = new (byte, byte, byte)[4];
        (byte cr, byte cg, byte cb) = palette == "custom" ? ParseHexRgb(customHex) : ((byte)0, (byte)0, (byte)0);

        for (int z = 0; z < 4; z++)
        {
            if (levels[z] <= 0.01)
            {
                zones[z] = (0, 0, 0);
                continue;
            }
            double v = Math.Clamp(0.05 + levels[z] * 0.95, 0.05, 1.0);
            (double r, double g, double b) baseColor = palette switch
            {
                "custom" => (cr, cg, cb),
                "white" => (235, 245, 255),
                "rainbow" => HsvToRgb((rainbowPhase + z * 0.22) % 1.0, 1.0, 1.0),
                "fire" => z switch
                {
                    0 => (255, 24, 12),
                    1 => (255, 92, 0),
                    2 => (255, 168, 0),
                    _ => (255, 232, 60)
                },
                "aurora" => z switch
                {
                    0 => (0, 230, 145),
                    1 => (0, 215, 200),
                    2 => (60, 165, 255),
                    _ => (150, 95, 255)
                },
                "sunset" => z switch
                {
                    0 => (255, 65, 110),
                    1 => (255, 115, 65),
                    2 => (255, 175, 45),
                    _ => (255, 225, 115)
                },
                "ocean" => z switch
                {
                    0 => (16, 72, 255),
                    1 => (0, 168, 255),
                    2 => (0, 235, 210),
                    _ => (140, 245, 255)
                },
                _ => z switch
                {
                    0 => (255, 0, 140),
                    1 => (170, 0, 255),
                    2 => (0, 210, 255),
                    _ => (0, 255, 195)
                }
            };
            zones[z] = (
                (byte)Math.Clamp((int)Math.Round(baseColor.r * v), 0, 255),
                (byte)Math.Clamp((int)Math.Round(baseColor.g * v), 0, 255),
                (byte)Math.Clamp((int)Math.Round(baseColor.b * v), 0, 255));
        }
    }

    private static (double R, double G, double B) HsvToRgb(double h, double s, double v)
    {
        double i = Math.Floor(h * 6.0);
        double f = h * 6.0 - i;
        double p = v * (1.0 - s);
        double q = v * (1.0 - f * s);
        double t = v * (1.0 - (1.0 - f) * s);
        var (r, g, b) = ((int)i % 6) switch
        {
            0 => (v, t, p),
            1 => (q, v, p),
            2 => (p, v, t),
            3 => (p, q, v),
            4 => (t, p, v),
            _ => (v, p, q)
        };
        return (r * 255.0, g * 255.0, b * 255.0);
    }

    private static bool SendZonesFeatureReport(SafeFileHandle hid, (byte R, byte G, byte B)[] zones, byte brightness)
    {
        byte[] buf = new byte[RgbFeatureReportLength];
        buf[0] = 0xCC;
        buf[1] = 0x16;
        buf[2] = 0x01;
        buf[3] = 0x01;
        buf[4] = brightness;
        for (int z = 0; z < 4; z++)
        {
            buf[5 + z * 3] = zones[z].R;
            buf[6 + z * 3] = zones[z].G;
            buf[7 + z * 3] = zones[z].B;
        }
        return HidD_SetFeature(hid, buf, buf.Length);
    }

    private static SafeFileHandle? OpenRgbHidDevice()
    {
        HidD_GetHidGuid(out Guid hidGuid);
        IntPtr devInfo = SetupDiGetClassDevsW(ref hidGuid, null, IntPtr.Zero, 0x12);
        if (devInfo == IntPtr.Zero || devInfo == (IntPtr)(-1)) return null;

        try
        {
            var did = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
            for (int idx = 0; SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hidGuid, idx, ref did); idx++)
            {
                _ = SetupDiGetDeviceInterfaceDetailW(devInfo, ref did, IntPtr.Zero, 0, out int requiredSize, IntPtr.Zero);
                if (requiredSize <= 0) continue;

                IntPtr detailBuf = Marshal.AllocHGlobal(requiredSize);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(devInfo, ref did, detailBuf, requiredSize, out _, IntPtr.Zero))
                        continue;

                    string? path = Marshal.PtrToStringUni(IntPtr.Add(detailBuf, 4));
                    if (string.IsNullOrEmpty(path) ||
                        !path.Contains("vid_048d", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var handle = CreateFileW(path, 0xC0000000, 3,
                        IntPtr.Zero, 3, 0, IntPtr.Zero);
                    if (handle.IsInvalid)
                    {
                        handle.Dispose();
                        continue;
                    }

                    if (HidD_GetAttributes(handle, out var attrs) &&
                        attrs.VendorID == IteVendorId &&
                        HidD_GetPreparsedData(handle, out IntPtr preparsed))
                    {
                        try
                        {
                            if (HidP_GetCaps(preparsed, out var caps) >= 0 &&
                                caps.UsagePage == RgbUsagePage &&
                                caps.Usage == RgbUsage &&
                                caps.FeatureReportByteLength == RgbFeatureReportLength)
                            {
                                return handle;
                            }
                        }
                        finally
                        {
                            _ = HidD_FreePreparsedData(preparsed);
                        }
                    }

                    handle.Dispose();
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            _ = SetupDiDestroyDeviceInfoList(devInfo);
        }

        return null;
    }

    #region Native HID & WASAPI Interop

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public int Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public int nSamplesPerSec;
        public int nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid hidGuid);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool HidD_GetAttributes(SafeFileHandle hidDeviceObject, out HIDD_ATTRIBUTES attributes);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr preparsedData, out HIDP_CAPS capabilities);
    [DllImport("hid.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool HidD_SetFeature(SafeFileHandle hidDeviceObject, byte[] reportBuffer, int reportBufferLength);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, IntPtr hwndParent, int flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, int memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr deviceInfoSet, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData, int deviceInterfaceDetailDataSize, out int requiredSize, IntPtr deviceInfoData);
    [DllImport("setupapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);
        int GetBufferSize(out uint pNumBufferFrames);
        int GetStreamLatency(out long phnsLatency);
        int GetCurrentPadding(out uint pNumPaddingFrames);
        int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);
        int GetMixFormat(out IntPtr ppDeviceFormat);
        int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        int Start();
        int Stop();
        int Reset();
        int SetEventHandle(IntPtr eventHandle);
        int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        int ReleaseBuffer(uint numFramesRead);
        int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    #endregion
}
