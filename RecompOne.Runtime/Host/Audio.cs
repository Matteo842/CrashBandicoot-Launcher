using Silk.NET.OpenAL;
using ALDevice = Silk.NET.OpenAL.Device;
using ALCtx = Silk.NET.OpenAL.Context;

namespace RecompOne.Runtime.Host;

internal static unsafe class Audio
{
    static ALContext? _alc;
    static AL? _al;
    static ALDevice* _device;
    static ALCtx* _context;

    // #250: every queued frame is heard that much later. The old queue (8 x 1024
    // frames = 186 ms, plus SpuStream's 4 vblanks = 67 ms) put a spin sound
    // ~0.4 s behind the button at the speaker. Low latency (default): 4 x 512
    // frames (46 ms) refilled from a 2 ms high-resolution wait and SpuStream at
    // 3 vblanks (50 ms), ~0.15 s sooner. GameConfig.LowLatencyAudio off brings
    // back the deep queue for PCs where that crackles.
    const int MixerWaitMs = 2;
    const int SampleRate = 44100;

    static int _numBuffers = 4;
    static int _framesPerBuffer = 512;
    static uint _source;
    static uint[] _buffers = new uint[4];
    static short[] _sampleBuf = new short[512 * 2];

    static Thread? _mixerThread;
    static Spu? _spu;
    static volatile bool _running;
    static float _masterVolume = 1.0f;
    static bool _ready;
    static volatile bool _paused;

    public static bool IsReady => _ready;

    /// <summary>
    /// Host pause menu: stop the source and stop pulling the SPU, so held notes freeze
    /// instead of droning while the game thread is parked. Resume continues the queue.
    /// </summary>
    public static bool Paused
    {
        get => _paused;
        set => _paused = value;
    }

    public static void Initialize()
    {
        const int MaxAttempts = 3;
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                if (TryInitialize())
                    return;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"[Host] audio init attempt {attempt}/{MaxAttempts} failed: {e.Message}");
                CleanupPartialInit();
                if (attempt == MaxAttempts)
                    return;
                Thread.Sleep(100 * attempt);
            }
        }
    }

    static bool TryInitialize()
    {
        _alc = ALContext.GetApi(true);
        _al = AL.GetApi(true);

        _device = OpenDeviceWithFallback(_alc);
        if (_device == null)
        {
            Console.Error.WriteLine("[Host] no audio device, audio disabled");
            return false;
        }

        _context = _alc.CreateContext(_device, null);
        if (_context == null || !_alc.MakeContextCurrent(_context))
        {
            Console.Error.WriteLine("[Host] failed to create OpenAL context, audio disabled");
            _alc.CloseDevice(_device);
            _device = null;
            return false;
        }

        _source = _al.GenSource();
        _al.SetSourceProperty(_source, SourceFloat.Gain, _masterVolume);

        bool lowLatency = Config.ConfigManager.Game.LowLatencyAudio;
        _numBuffers = lowLatency ? 4 : 8;
        _framesPerBuffer = lowLatency ? 512 : 1024;
        _buffers = new uint[_numBuffers];
        fixed (uint* ptr = _buffers)
            _al.GenBuffers(_numBuffers, ptr);

        // #218: a new buffer, not the previous session's. After Return to Launcher
        // the old one still held its last block, and priming the queue with it
        // played that block 8 times in a row: a buzz when the game started again.
        _sampleBuf = new short[_framesPerBuffer * 2];
        for (int i = 0; i < _buffers.Length; i++)
        {
            _al.BufferData(_buffers[i], BufferFormat.Stereo16, _sampleBuf, SampleRate);
            uint b = _buffers[i];
            _al.SourceQueueBuffers(_source, 1, &b);
        }

        _al.SourcePlay(_source);

        // #215: render the SPU per VBlank (exactly 735 frames per sequencer tick)
        // instead of mixing 1024-frame blocks on pull. The pull mixer heard each
        // tick at the next block start, so ticks 16.7 ms apart came out 0 / 23 / 46 ms
        // apart and the music sped up and slowed down. Same path as Android (#23).
        SpuStream.TargetVblanks = lowLatency ? 3 : 4;
        SpuStream.ResetConsumer();
        SpuStream.Enabled = true;
        // Drop CD-XA left queued by a previous embedded session (#218).
        XaAudio.Reset();

        _running = true;
        _ready = true;
        _mixerThread = new Thread(MixerLoop)
        {
            IsBackground = true,
            Name = "spu-mixer",
            Priority = ThreadPriority.AboveNormal,
        };
        _mixerThread.Start();
        return true;
    }

    static void CleanupPartialInit()
    {
        SpuStream.Enabled = false;
        _running = false;
        _ready = false;
        try { _mixerThread?.Join(200); } catch { /* ignore */ }
        _mixerThread = null;
        try
        {
            if (_al != null && _source != 0)
            {
                _al.SourceStop(_source);
                _al.DeleteSource(_source);
                _al.DeleteBuffers(_buffers);
            }
        }
        catch { /* ignore */ }
        _source = 0;
        try
        {
            if (_alc != null)
            {
                if (_context != null) _alc.DestroyContext(_context);
                if (_device != null) _alc.CloseDevice(_device);
            }
        }
        catch { /* ignore */ }
        _context = null;
        _device = null;
        _alc = null;
        _al = null;
    }

    static ALDevice* OpenDeviceWithFallback(ALContext alc)
    {
        // Retry: single-file first launch can race Soft native extract / device ready.
        for (int attempt = 0; attempt < 5; attempt++)
        {
            ALDevice* device = alc.OpenDevice("");
            if (device != null) return device;
            Thread.Sleep(50 * (attempt + 1));
        }

        return null;
    }

    public static void Attach(Spu? spu)
    {
        if (spu != null) _spu = spu;
    }

    public static void SetMasterVolume(float volume)
    {
        _masterVolume = Math.Clamp(volume, 0f, 1f);
        if (_ready && _al != null && _source != 0)
            _al.SetSourceProperty(_source, SourceFloat.Gain, _masterVolume);
    }

    static bool _mixerFailed;

    static void MixerLoop()
    {
        // One buffer ≈ 11.6 ms (low latency): wake every 2 ms (high-resolution timer;
        // Thread.Sleep can round up to the 15.6 ms system tick) so the queue never runs dry.
        using var wait = new MixerWait();
        while (_running)
        {
            try
            {
                var spu = _spu;
                if (_ready && _paused)
                    HoldSource();
                else if (spu != null && _ready)
                    FillBuffers(spu);
            }
            catch (Exception e)
            {
                // An exception that leaves this thread ends the whole game.
                if (!_mixerFailed) Console.Error.WriteLine($"[Host] audio mixer: {e}");
                _mixerFailed = true;
            }

            wait.Sleep(MixerWaitMs);
        }
    }

    /// <summary>
    /// The mixer thread's own high-resolution waitable timer (a timer handle must
    /// not be shared with the game thread's <see cref="PreciseSleep"/>).
    /// Thread.Sleep elsewhere, or when the flag is rejected.
    /// </summary>
    sealed class MixerWait : IDisposable
    {
        readonly nint _timer;
        bool _periodRaised;

        public MixerWait()
        {
            if (!OperatingSystem.IsWindows()) return;
            try { _timer = CreateWaitableTimerExW(0, 0, 0x2 /* HIGH_RESOLUTION */, 0x1F0003); }
            catch { _timer = 0; }
            if (_timer != 0) return;
            try { _periodRaised = timeBeginPeriod(1) == 0; }
            catch { _periodRaised = false; }
        }

        public void Sleep(int ms)
        {
            if (_timer != 0)
            {
                long due = -ms * 10_000L; // relative, 100 ns units
                if (SetWaitableTimer(_timer, ref due, 0, 0, 0, false))
                {
                    WaitForSingleObject(_timer, (uint)ms + 50);
                    return;
                }
            }
            Thread.Sleep(ms);
        }

        public void Dispose()
        {
            if (_timer != 0) CloseHandle(_timer);
            if (_periodRaised) timeEndPeriod(1);
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern nint CreateWaitableTimerExW(nint attributes, nint name, uint flags, uint access);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern bool SetWaitableTimer(nint timer, ref long dueTime, int period,
            nint completionRoutine, nint completionArg, bool resume);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern uint WaitForSingleObject(nint handle, uint milliseconds);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        static extern bool CloseHandle(nint handle);
        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        static extern uint timeBeginPeriod(uint period);
        [System.Runtime.InteropServices.DllImport("winmm.dll")]
        static extern uint timeEndPeriod(uint period);
    }

    /// <summary>Paused: FillBuffers sees the source stopped on resume and plays it again.</summary>
    static void HoldSource()
    {
        _al!.GetSourceProperty(_source, GetSourceInteger.SourceState, out int state);
        if (state == (int)SourceState.Playing)
            _al.SourcePause(_source);
    }

    static int FillBuffers(Spu spu)
    {
        _al!.GetSourceProperty(_source, GetSourceInteger.BuffersProcessed, out int processed);
        int filled = 0;
        while (processed > 0)
        {
            uint buf = 0;
            _al.SourceUnqueueBuffers(_source, 1, &buf);

            if (SpuStream.Enabled)
                SpuStream.ReadResampled(_sampleBuf, _framesPerBuffer, SampleRate);
            else
                spu.Mix(_sampleBuf, _framesPerBuffer);

            _al.BufferData(buf, BufferFormat.Stereo16, _sampleBuf, SampleRate);
            _al.SourceQueueBuffers(_source, 1, &buf);
            processed--;
            filled++;
        }

        _al.GetSourceProperty(_source, GetSourceInteger.BuffersQueued, out int queued);
        _al.GetSourceProperty(_source, GetSourceInteger.SourceState, out int state);
        if (queued > 0 && state != (int)SourceState.Playing)
            _al.SourcePlay(_source);

        return filled;
    }

    public static void Shutdown()
    {
        if (_alc == null) return;
        SpuStream.Enabled = false;
        _running = false;
        _ready = false;
        _mixerThread?.Join(500);
        if (_al != null && _source != 0)
        {
            _al.SourceStop(_source);
            _al.DeleteSource(_source);
            _al.DeleteBuffers(_buffers);
            _source = 0;
        }
        if (_context != null) _alc.DestroyContext(_context);
        if (_device != null) _alc.CloseDevice(_device);
        _context = null;
        _device = null;
        // Embedded launcher starts a new session in this process: forget the old
        // session's SPU and pause flag so the next one starts like a first launch.
        _spu = null;
        _paused = false;
    }
}
