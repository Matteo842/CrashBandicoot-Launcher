using System.Diagnostics;
using System.Reflection;
using RecompOne.Runtime.Catalogs;
using RecompOne.Runtime.Config;
using RecompOne.Runtime.Context;
using RecompOne.Runtime.Dispatch;
using RecompOne.Runtime.Memory;
using RecompOne.Runtime.Modding;

namespace RecompOne.Runtime.Host;

public static partial class FramePacing
{
    public static bool IsActive(IMemory? m)
    {
        if (GameRegion.IsPal || !WantsUnlock || m == null || _inNsInit) return false;
        // Interpolated FPS: the logic is the original 30 FPS one, never delta-timed.
        if (_interpOn) return false;
        if (!_levelReady) return false;
        try
        {
            uint id = m.ReadU32(Catalog.LevelIdAddr);
            if (!AllowsUnlock(m, id) || WantsOriginalPad(m))
            {
                DropToOriginalPad(m, id);
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Attract-mode demo. Each GpuUpdate replays the recorded ticks_elapsed
    /// and PadUpdate one recorded pad per game loop, so the recording only
    /// stays in sync at the original 30 Hz loop (#103).
    /// </summary>
    static bool IsDemoPlayback(IMemory m) => m.ReadU32(PbakStateAddr) != 0;

    /// <summary>
    /// The CardC save UI (Tawna / Cortex bonus, Warp_Out) used to drop the
    /// whole level to this pad. It runs unlocked now: CardC is gated like any
    /// GOOL and reads the pad through <see cref="ApplyCardTaps"/>, Warp_Out is
    /// land-locked like Warp_In.
    /// </summary>
    static bool WantsOriginalPad(IMemory m)
    {
        try
        {
            return IsDemoPlayback(m);
        }
        catch
        {
            // overlay swap
            return false;
        }
    }

    static void DropToOriginalPad(IMemory m, uint id)
    {
        if (!_levelReady) return;
        _levelReady = false;
        _frameTicks = RefTicks;
        _exactTicks = RefTicks;
        WriteAllTicks(m, RefTicks);
        ResetWaterClock();
        PaceLog($"original pad lid={id}");
    }

    /// <summary>
    /// FrameRate combo / hotkey, VSync, graphics preset. Sim dt is wall time,
    /// so a new refresh cap between unlocked rates keeps the armed clock and
    /// all per-object pacing: no 30 FPS dip, no re-rolled gate phase, no
    /// stashed ride carry. Only original ↔ unlocked needs <see cref="Reset"/>.
    /// </summary>
    public static void OnFrameRateChanged()
    {
        if (_resetUnlocked == WantsUnlock)
        {
            PaceLog($"refresh cap change, clock kept (unlock={WantsUnlock})");
            return;
        }
        Reset();
    }

    public static void Reset()
    {
        _resetUnlocked = WantsUnlock;
        StashRideForReset();
        _guestTicks = 0;
        _frameTicks = 34;
        _tickFrac = 0;
        _exactTicks = 34;
        _stallFrac = 0;
        _simTs = 0;
        _irqTs = 0;
        _clockArmed = false;
        _haveObj = false;
        _crashObj = false;
        _crashHog = false;
        ClearHogCam();
        _hogPathFrac = 0;
        _hogTrotFracX = 0;
        _hogTrotFracY = 0;
        _hogTrotFracZ = 0;
        Array.Clear(_hogMemFrac);
        ClearCrashScaleFrac();
        _solidObj = false;
        _gatedSolid = false;
        _objScaled = false;
        _crashAir = false;
        _crashLandVy = 0;
        ClearAirHang();
        _crashGateState = uint.MaxValue;
        _crashSpawnUsed = false;
        _crashLandAcc = 0;
        ClearObjectPacing();
        _svtxLog = 0;
        _svtxCrashLog = 0;
        _svtxBoxLog = 0;
        _spawnBurst = false;
        _didSpawn = false;
        _spawnFirstFrame = false;
        _platLog = 0;
        _rideLog = 0;
        _objClassLog = 0;
        _stampLog = 0;
        _paceLog = 0;
        _vsyncsInGpu = 0;
        _inGpuUpdate = false;
        _didPresentThisGpu = false;
        _ticksTakenThisLoop = false;
        _frameTimeReady = false;
        _loggedUnlockGpu = false;
        _inNsInit = false;
        _levelReady = false;
        _holdLocked = 0;
        _lastVsyncHleTs = 0;
        _armedThisGpu = false;
        _gpuFinished = false;
        _didPreUpdateObjects = false;
        _wasPaused = false;
        _worldDraw = 0;
        _worldDrawFrac = 0;
        _rippleFrac = 0;
        _ripplePatched = false;
        _inCamFollow = false;
        _camLog = 0;
        ClearDeathCam();
        _dcamLog = 0;
        ResetWaterClock();
        try
        {
            Directory.CreateDirectory(AppPaths.LogsDir);
            File.AppendAllText(Path.Combine(AppPaths.LogsDir, "pacing.txt"),
                $"{DateTime.Now:HH:mm:ss.fff} reset{Environment.NewLine}");
        }
        catch { /* ignore */ }
    }

    /// <summary>
    /// Per-object host state. Must drop on NSInit: the 96-slot pool is
    /// reused and leftover 30 Hz acc never reaches 34 again (crates stick
    /// on the first break frame).
    /// </summary>
    static void ClearObjectPacing()
    {
        _lastBound.Clear();
        _animAcc.Clear();
        _spriteSteps.Clear();
        _animHold.Clear();
        _waitHoldTs.Clear();
        _poseClock.Clear();
        _animPose.Clear();
        _poseHoldLog = 0;
        _gateRot.Clear();
        _dispRotApplied = false;
        _dispTransApplied = false;
        _svtxPatched = false;
        _spawnBudget = 0;
        _spawnAcc = 0;
        _spawnCredit.Clear();
        _simAcc.Clear();
        _gateFrame.Clear();
        _crateFlight.Clear();
        _turtleTouch.Clear();
        _cardPad.Clear();
        _cardPadLog = 0;
        _cardIoFrame = uint.MaxValue;
        _cameraSeekFrac.Clear();
        _cameraProgressFrac = 0;
        _cameraProgressZone = 0;
        _camSpeedFrac = 0;
        _camLagAfter = -1;
        _cameraProgressPath = 0;
        _autoCamDwell = 0;
        _autoCamDwellPath = 0;
        _gateStuckLog = 0;
        _pathHoppers.Clear();
        _platFrac.Clear();
        _platObj = false;
        _stallFrac = 0;
        _spikePushLog = 0;
        _spikePushDist = 0;
        ClearGatedRide();
    }

    /// <summary>
    /// PsyQ VSync(0) calls the wait helper twice. The second helper is not the
    /// game's 30 Hz pad — skipping it skipped the only present and froze after
    /// unlock. Treat extra waits as pad only after this GpuUpdate already presented.
    /// </summary>
    public static bool IsPadCall() => _inGpuUpdate && _didPresentThisGpu;

    public static void NoteGpuVSync()
    {
        if (_inGpuUpdate)
            _vsyncsInGpu++;
    }

    public static void NoteGpuPresent() => _didPresentThisGpu = true;

    /// <summary>
    /// MonoMod does not detour on Android, so PreGpuUpdate never runs. PsyQ
    /// VSync(0) is two HLE waits a few microseconds apart; a new GpuUpdate is
    /// anything after a 0.5 ms gap.
    /// </summary>
    public static void NoteSoftwareVblank()
    {
        if (!WantsUnlock) return;
        long now = Stopwatch.GetTimestamp();
        double ms = _lastVsyncHleTs == 0
            ? 999.0
            : (now - _lastVsyncHleTs) * 1000.0 / Stopwatch.Frequency;
        _lastVsyncHleTs = now;
        if (ms > 0.5)
            BeginGpuUpdate();
    }

    /// <summary>
    /// Called from every host present. Arms delta-time after the settle hold
    /// even when GpuUpdate was a direct jal (no MonoMod, no Dispatcher.Call).
    /// </summary>
    public static void OnHostPresent(IMemory? m)
    {
        if (_inGpuUpdate)
            _didPresentThisGpu = true;
        if (m != null)
            TryArmUnlock(m);
    }

    static void BeginGpuUpdate()
    {
        _inGpuUpdate = true;
        _vsyncsInGpu = 0;
        _didPresentThisGpu = false;
        _armedThisGpu = false;
        _gpuFinished = false;
        // Android: GoolUpdateObjects is a direct jal, so PreUpdateObjects never
        // clears this. Reset here so AdvanceUnlocked can take the wall-clock step.
        // Windows already took dt in PreUpdateObjects — leave the flag alone.
        if (!_didPreUpdateObjects && !_frameTimeReady)
            _ticksTakenThisLoop = false;
    }

    public static void FinishGpuUpdate(IMemory m)
    {
        if (_gpuFinished) return;
        _gpuFinished = true;
        _inGpuUpdate = false;
        RestoreFadeStep(m);
        _vsyncsInGpu = 0;
        _didPresentThisGpu = false;
        _didPreUpdateObjects = false;
        TryArmUnlock(m);
        PatchTicksPerFrame(m);
        CommitWaterDrawCount(m);
        RestoreRippleSpeed(m);
        _waterDoneThisLoop = false;
        _frameTimeReady = false;
        _ticksTakenThisLoop = false;
        _hogGateReady = false;
    }

    // Camera, world effects and objects consume the same wall-time interval.
    // The first participating hook samples it; subsequent hooks only read it.
    static void EnsureFrameTime(IMemory m)
    {
        if (_frameTimeReady || !IsActive(m)) return;
        _ticksTakenThisLoop = false;
        AdvanceWallClock(m);
    }

    /// <summary>
    /// Sim dt from wall time since the last sim step. The FrameRate combo
    /// only caps refresh — never a per-Hz lookup. A hitch longer than one
    /// original 30 Hz frame is dropped, not caught up.
    /// </summary>
    public static uint AdvanceWallClock(IMemory m)
    {
        if (_frameTimeReady)
        {
            PatchTicksPerFrame(m);
            return _guestTicks;
        }
        _frameTimeReady = true;
        long now = Stopwatch.GetTimestamp();
        if (!_clockArmed)
        {
            try { _guestTicks = m.ReadU32(TicksElapsedAddr); }
            catch { _guestTicks = 0; }
            _pauseGuestTicks = _guestTicks;
            _simTs = now;
            _tickFrac = 0;
            // Full original step so the first unlocked frame does not keep
            // 1/34 of a StopAtWalls correction (falls off crate lips).
            _exactTicks = RefTicks;
            _clockArmed = true;
            _frameTicks = RefTicks;
            _ticksTakenThisLoop = true;
            if (_waterArmed)
            {
                _worldDrawBase = _worldDraw;
                _worldDrawGuest0 = _guestTicks;
                _worldDrawPauseHold = false;
            }
            PatchTicksPerFrame(m);
            return _guestTicks;
        }

        // One dt per game loop. Extra PsyQ VSync helpers must not split it.
        if (_ticksTakenThisLoop)
        {
            PatchTicksPerFrame(m);
            return _guestTicks;
        }

        NotePauseClock(m);
        double sec = (now - _simTs) / (double)Stopwatch.Frequency;
        if (sec < MinStepSeconds)
        {
            _exactTicks = 0;
            _frameTicks = 0;
            _ticksTakenThisLoop = true;
            PatchTicksPerFrame(m);
            return _guestTicks;
        }

        _simTs = now;
        if (sec > HitchSeconds)
            sec = HitchSeconds;

        _exactTicks = sec * TicksPerSecond;
        _tickFrac += _exactTicks;
        uint dt = (uint)Math.Floor(_tickFrac);
        _tickFrac -= dt;
        if (dt > RefTicks) dt = RefTicks;

        _frameTicks = dt;
        _guestTicks += dt;
        _ticksTakenThisLoop = true;
        PatchTicksPerFrame(m);
        return _guestTicks;
    }

    public static void PatchTicksPerFrame(IMemory m)
    {
        if (!IsActive(m)) return;
        WriteAllTicks(m, _frameTicks);
    }

    static void WriteAllTicks(IMemory m, uint ticks)
    {
        WriteTicks(m, GfxC1pAddr, ticks);
        WriteTicks(m, GfxC2pAddr, ticks);
        WriteTicks(m, GfxCurAddr, ticks);
    }

    /// <summary>
    /// GOOL waits on frames_elapsed = draw_stamp/34. GpuUpdate copies
    /// ticks_elapsed into draw_stamp after the object tree. If that guest
    /// clock only moves +1 per present, wait=1 lasts 34 displays (~1 Hz at
    /// 60 FPS, faster at 120). Publish wall ticks into ticks_elapsed and
    /// every gfx draw_stamp before GoolUpdateObjects so /34 is 30 Hz at
    /// any refresh.
    /// </summary>
    static void PublishWallStamps(IMemory m)
    {
        try { m.WriteU32(TicksElapsedAddr, _guestTicks); }
        catch { /* overlay swap */ }
        WriteDrawStamp(m, GfxC1pAddr);
        WriteDrawStamp(m, GfxC2pAddr);
        WriteDrawStamp(m, GfxCurAddr);
        PublishWallFrames(m);
        SyncWorldDraw(m);
        if (_stampLog >= 6) return;
        try
        {
            _stampLog++;
            uint fe = m.ReadU32(FramesElapsedAddr);
            PaceLog($"stamp ticks={_guestTicks} fe={fe} wallFe={_guestTicks / RefTicks} dt={_exactTicks:0.00}/{_frameTicks}");
        }
        catch { /* */ }
    }

    /// <summary>
    /// playframe is <c>elapsed_since = frames_elapsed - stamp</c> (signed).
    /// GoolUpdateObjects then overwrites fe from c2 draw_stamp/34; write
    /// again in PreGoolObjectUpdate so a rewound stamp cannot freeze waits.
    /// </summary>
    static void PublishWallFrames(IMemory m)
    {
        try { m.WriteU32(FramesElapsedAddr, _guestTicks / RefTicks); }
        catch { /* overlay swap */ }
    }

    /// <summary>
    /// CoreLoop rewinds ticks_elapsed and draw_stamp to the Start press on
    /// resume, so frames_elapsed (<c>frametime</c>, playanim waits) skips the
    /// paused time. PublishWallStamps rewrote that from the host clock every
    /// present: Cortex bullets (<c>frametime - start &lt; 1.5s</c>) jumped
    /// ahead by the whole pause. Rewind the host clock the same way. The pause
    /// DispC still sees wall time while paused. Callers that publish ticks or
    /// release the draw_count hold run this first, so the rewind always lands
    /// before them.
    /// </summary>
    static void NotePauseClock(IMemory m)
    {
        bool paused = GamePaused(m);
        // UI keeps sampling time during pause. Re-arming here injected a full
        // 34-tick step on resume, irrespective of the current refresh rate.
        if (paused && !_wasPaused)
            _pauseGuestTicks = _guestTicks;
        else if (!paused && _wasPaused)
            _guestTicks = _pauseGuestTicks;
        _wasPaused = paused;
    }

    static void WriteDrawStamp(IMemory m, uint ptrAddr)
    {
        try
        {
            uint ctx = m.ReadU32(ptrAddr);
            if ((ctx & 0xFF000000u) != 0x80000000u) return;
            m.WriteU32(ctx + DrawStampOff, _guestTicks);
            m.WriteU32(ctx + SyncStampOff, _guestTicks);
        }
        catch
        {
            // overlay swap
        }
    }

    /// <summary>
    /// Jump trans does <c>vely = spd(vely, 5454)</c> while X is held.
    /// <c>stateflag</c> 0x8 is AIR (region-safe). Indices cover NTSC-U WillC
    /// when flags are stale. vy&gt;0 is the bounce takeoff present: CODE SETs
    /// vely while GROUNDLAND is still on from the crate. Walk/stance stay
    /// 34+scale when vy≤0 even if leftover fall vy is large.
    /// Willy_Success rises like a jump; only its apex hover is grounded.
    /// </summary>
    static bool CrashAirborne(IMemory m, uint obj)
    {
        try
        {
            if (CrashSuccessHover(m, obj))
                return false;
            if ((m.ReadU32(obj + ObjStateFlagsOff) & FlagStateAir) != 0)
                return true;
            // Bounce/jump CODE SETs vely while GROUNDLAND is still on.
            if ((int)m.ReadU32(obj + ObjVelYOff) > 0
                && (m.ReadU32(obj + ObjStatusAOff) & FlagGroundLand) != 0)
                return true;
            uint state = m.ReadU32(obj + ObjStateOff);
            // Jump / fall-jump / bounce / air spin. Walk is 2. Hang is in 3, 4, 10.
            return state is 3 or 4 or 5 or 6 or 10 or 11 or 14 or 16 or 18 or 20;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Third-mask / 3-Tawna hop (AnimWillySuccess). The rise is a plain
    /// ballistic hop with GRAVITY | PHYSICS_ENGINE on: airborne, so the
    /// 12.6 m SET is kept. Grounded 34+scale kept dt/34 of that SET — a
    /// quarter of the hop at 120 FPS (#110). At the apex CODE clears both
    /// flags and Crash hovers .7 s with no guest motion; airborne there
    /// still added gravity×dt with the floor test off and dropped him
    /// through the floor at dt&lt;34 (#40). Only the hover is grounded.
    /// </summary>
    static bool CrashSuccessHover(IMemory m, uint obj)
    {
        try
        {
            uint flags = m.ReadU32(obj + ObjStateFlagsOff);
            if ((flags & (FlagStateSuccess | FlagStateAir)) != (FlagStateSuccess | FlagStateAir)
                && m.ReadU32(obj + ObjStateOff) != StateWillySuccess)
                return false;
            const uint hop = FlagGravity | FlagTransMotion;
            return (m.ReadU32(obj + ObjStatusBOff) & hop) != hop;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Hog Wild / Whole Hog. Spawn sets TRACK_PATH_SIGN and trans does
    /// <c>pathprog = spd(pathprog, 4)</c> then calcpath — not walk physics.
    /// State indices differ by region; the flag does not. The island map
    /// traveler (IsldC) also has TRACK_PATH_SIGN: not a hog.
    /// </summary>
    static bool CrashOnWarthog(IMemory m, uint obj)
    {
        try
        {
            if (IsLandLockedState(m, obj) || IsScreenMain(m, obj)) return false;
            return (m.ReadU32(obj + ObjStatusBOff) & FlagTrackPathSign) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Hog jump / bounce. GROUNDLAND is still set on the takeoff present
    /// (CODE writes vely, trans is skipped). vy&gt;0 covers that frame;
    /// clear GROUNDLAND covers the hang. Not a WillC state index.
    /// </summary>
    static bool HogNeedsJumpY(IMemory m)
    {
        if (!_crashHog) return false;
        try
        {
            if ((m.ReadU32(_obj + ObjStatusAOff) & FlagGroundLand) == 0)
                return true;
            return (int)m.ReadU32(_obj + ObjVelYOff) > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// WillC spin: Adjust_Time 15, Air_Adjust 16, Spin 17, Spin_Air 18,
    /// Spin_End 19, Spin_Air_End 20. Trans sends EventSpinHit to collider;
    /// crate Bound/PlotObjWalls need Crash inside the AABB.
    /// </summary>
    static bool CrashSpinning(IMemory m, uint obj)
    {
        try
        {
            uint state = m.ReadU32(obj + ObjStateOff);
            return state is 15 or 16 or 17 or 18 or 19 or 20;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Warp_Out is the mirror of Warp_In: <c>playframes</c>, a <c>vely = 20m</c>
    /// SET with no jump hang, the boss Willy_Success hop, then the bonus save
    /// wait (<c>playnull until GLOBALVAL == 0</c>). It used to drop the whole
    /// level to 30 FPS; land-locked it keeps the original steps and the rest of
    /// the frame (camera, CardC save menu) runs unlocked.
    /// </summary>
    static bool IsLandLockedState(IMemory m, uint obj)
    {
        try
        {
            uint state = m.ReadU32(obj + ObjStateOff);
            if (state == StateForceFall || state == StateWarpIn || state == StateWarpOut
                || state == StateDeathFlat || state == StateDeathWarthog
                || (state >= StateDeathFall && state <= StateDeathFast))
                return true;
            // NTSC-U vs J shifts WillC indices; 0x4000 is on the death cine itself.
            return (m.ReadU32(obj + ObjStateFlagsOff) & FlagStateDeathCine) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Warp_In / first-frame must run once so entity is bound before
    /// calcpath. A stuck first-frame flag must not run every present
    /// (that is the FALL_KILL loop).
    /// </summary>
    static bool CrashDeathInitFrame(IMemory m, uint obj)
    {
        if (!_crashObj || !IsLandLockedState(m, obj))
            return false;
        uint st;
        try { st = m.ReadU32(obj + ObjStateOff); }
        catch { return false; }
        bool entered = st != _crashGateState;
        _crashGateState = st;
        bool first = IsFirstFrame(m, obj);
        bool once = first && !_crashSpawnUsed;
        _crashSpawnUsed = first;
        if (entered)
        {
            _stallFrac = 0;
            _deathFadeLog = 0;
            PaceLog($"crash death gate st={st}");
            LogDeathFade(m, obj);
        }
        return entered || once;
    }

    /// <summary>
    /// Death cine / Warp_In / Warp_Out / Force_Fall: one original 34-tick interpret
    /// per 34 wall ticks. Extra presents only draw. Wall dt, not an FPS cap.
    /// </summary>
    static bool CrashLandShouldUpdate(IMemory m, CpuContext c)
    {
        if (GamePaused(m))
        {
            _objScaled = true;
            DrawGatedObject(c, m, _obj);
            c.V0 = GoolSuccess;
            return false;
        }
        if (CrashDeathInitFrame(m, _obj))
        {
            _crashLandAcc = 0;
            _crashLandSteps++;
            return true;
        }
        _crashLandAcc += _exactTicks;
        if (_crashLandAcc < RefTicks)
        {
            _objScaled = true;
            DrawGatedObject(c, m, _obj);
            c.V0 = GoolSuccess;
            return false;
        }
        _crashLandAcc -= RefTicks;
        _crashLandSteps++;
        if (_crashObj)
            LogDeathFade(m, _obj);
        return true;
    }

    /// <summary>Land-locked Crash steps (one per 34 wall ticks); drives the warp mesh blend.</summary>
    static uint _crashLandSteps;
    const uint WarpInStateNtscU = 40;
    static uint _warpMeshFrom, _warpMeshTo, _warpMeshToEntry, _warpMeshStep, _warpMeshSeenStep;

    /// <summary>
    /// #224: Warp_In is <c>playframesback(WILLY_WARP_IN, 20)</c>: the whole
    /// spin is vertex animation and Crash does not move. Land-locked, every
    /// 34 wall ticks he takes one step and the skip presents redraw the same
    /// frame, and Crash's mesh is never blended outside the hog ride (#207),
    /// so the warp-in played at 30 FPS while the rest of the level ran
    /// unlocked. Same trailing blend as <see cref="PatchHogRideMesh"/>: the
    /// previous drawn frame into the current one by the land-lock phase
    /// (<c>_crashLandAcc</c>), at most one original frame behind. Warp_Out is
    /// the mirror. A pose held past its own step is drawn as authored.
    /// Display only.
    /// </summary>
    static void PatchWarpMesh(CpuContext c, IMemory m, uint obj, uint drawn, bool blend = true)
    {
        if ((drawn & 0xFF000000u) != 0x80000000u) return;
        // NTSC-U Warp_In is index 40 (StateDeathWarthog in the gooc numbering), not 41.
        uint state = m.ReadU32(obj + ObjStateOff);
        if ((state != WarpInStateNtscU && state != StateWarpOut)
            || (m.ReadU32(obj + ObjStateFlagsOff) & FlagStateDeathCine) != 0)
        {
            _warpMeshTo = 0;
            return;
        }
        uint step = _crashLandSteps;
        if (drawn != _warpMeshTo)
        {
            // Only blend from the frame drawn on the step right before, while its entry still holds it.
            bool previous = _warpMeshTo != 0 && _warpMeshSeenStep + 1 >= step
                && IsEntryFrame(m, _warpMeshToEntry, _warpMeshTo);
            _warpMeshFrom = previous ? _warpMeshTo : drawn;
            _warpMeshTo = drawn;
            _warpMeshToEntry = TrySvtxEntry(c, m, obj, out uint en, out _) ? en : 0;
            _warpMeshStep = step;
        }
        _warpMeshSeenStep = step;
        if (!blend || _warpMeshFrom == drawn || step != _warpMeshStep) return;
        if (GamePaused(m)) return;
        double t = _crashLandAcc / RefTicks;
        if (t < 0) t = 0;
        if (t >= 0.99) return;
        int n = SvtxVertCount(m, drawn);
        if (n <= 0 || n > SvtxVertMax || n != SvtxVertCount(m, _warpMeshFrom)) return;
        LerpSvtxFrame(m, drawn, _warpMeshFrom, drawn, n, t);
    }

    /// <summary>
    /// GoolObjectUpdate(crash) begins with PadUpdate; skipping the Update
    /// skipped the pad too. CoreLoop then kept seeing the same Start tap
    /// (pause on, off, on… for one frame at death / Warp_In), and paused
    /// in land-lock the pad never refreshed, so Start could not unpause.
    /// </summary>
    static void RunSkippedCrashPad(CpuContext c, IMemory m)
    {
        uint a0 = c.A0, a1 = c.A1, a2 = c.A2, a3 = c.A3, v0 = c.V0, v1 = c.V1;
        try
        {
            Dispatcher.Call(c, m, PadUpdateAddr);
        }
        catch
        {
            // overlay swap
        }
        finally
        {
            c.A0 = a0;
            c.A1 = a1;
            c.A2 = a2;
            c.A3 = a3;
            c.V0 = v0;
            c.V1 = v1;
        }
    }

    /// <summary>
    /// GpuUpdate adds fade_step every present. Death_Fall waits
    /// <c>FADECONTROL == -1</c> on the 30 Hz Crash interpret. At 400 Hz that
    /// hits 0 in 8 presents; if DISPLAY_UNK is set it stays 0 and never
    /// becomes the -1 sentinel. One original step per 34 wall ticks.
    /// Overlay still draws: fade_step=0 holds the current brightness.
    /// </summary>
    static void PaceFade(IMemory m)
    {
        RestoreFadeStep(m);
        if (!IsActive(m))
        {
            _fadeDoneSeen = false;
            return;
        }
        try
        {
            HoldFadeDone(m);
            _fadeAcc += _exactTicks;
            if (_fadeAcc >= RefTicks)
            {
                _fadeAcc -= RefTicks;
                LogDeathFade(m, 0);
                return;
            }
            int fc = (int)m.ReadU32(FadeCounterAddr);
            // -2 → -1 is the done sentinel and does not use fade_step.
            if (fc is -2 or -1) return;
            _fadeStepSaved = m.ReadU32(FadeStepAddr);
            m.WriteU32(FadeStepAddr, 0);
            _fadeHold = true;
        }
        catch
        {
            // overlay swap
        }
    }

    static void RestoreFadeStep(IMemory m)
    {
        RestoreFadeDone(m);
        if (!_fadeHold) return;
        _fadeHold = false;
        try { m.WriteU32(FadeStepAddr, _fadeStepSaved); }
        catch { /* overlay swap */ }
    }

    /// <summary>
    /// The PS1 GpuUpdate turns the -2 sentinel into -1 one frame after the
    /// fade reached black: frame N writes -2, frame N+1 writes -1, and
    /// Death_Fall (which runs before GpuUpdate) sees -1 and respawns in
    /// frame N+2. Unlocked, -2 became -1 on the very next present and
    /// Crash, interpreted every present, respawned in frame N: the hog
    /// death was 8.3 frames instead of 10 and each respawn put the next
    /// ride ~2 frames ahead of the original (oracle, Hog Wild). Keep -2
    /// until frames_elapsed reaches N+2; both values draw the same black.
    /// </summary>
    static void HoldFadeDone(IMemory m)
    {
        int fc = (int)m.ReadU32(FadeCounterAddr);
        if (fc != -2)
        {
            if (fc != -1) _fadeDoneSeen = false;
            return;
        }
        if (_fadeDoneSeen && m.ReadU32(FramesElapsedAddr) - _fadeDoneFrame < 2)
            _fadeDoneHold = true;
    }

    /// <summary>After GpuUpdate: note the frame -2 appeared in, or put the held -2 back.</summary>
    static void RestoreFadeDone(IMemory m)
    {
        try
        {
            int fc = (int)m.ReadU32(FadeCounterAddr);
            if (_fadeDoneHold)
            {
                _fadeDoneHold = false;
                if (fc == -1) m.WriteU32(FadeCounterAddr, unchecked((uint)-2));
            }
            else if (fc == -2 && !_fadeDoneSeen && IsActive(m))
            {
                _fadeDoneSeen = true;
                _fadeDoneFrame = m.ReadU32(FramesElapsedAddr);
            }
        }
        catch
        {
            // overlay swap
        }
    }

    static void LogDeathFade(IMemory m, uint obj)
    {
        if (_deathFadeLog >= 40) return;
        try
        {
            if (obj == 0)
            {
                uint crash = m.ReadU32(CrashPtrAddr);
                if (crash == 0 || (crash & 0xFF000000u) != 0x80000000u) return;
                if (!IsLandLockedState(m, crash)) return;
                obj = crash;
            }
            _deathFadeLog++;
            uint st = m.ReadU32(obj + ObjStateOff);
            int fc = (int)m.ReadU32(FadeCounterAddr);
            int fs = (int)m.ReadU32(FadeStepAddr);
            uint sp = m.ReadU32(obj + ObjSpOff);
            uint wait = 0;
            if ((sp & 0xFF000000u) == 0x80000000u && sp >= 4)
                wait = m.ReadU32(sp - 4) >> 24;
            uint b = m.ReadU32(obj + ObjStatusBOff);
            uint stall = m.ReadU32(obj + ObjAnimCounterOff);
            int y = (int)m.ReadU32(obj + ObjTransOff + 4);
            int anim = (int)m.ReadU32(obj + ObjAnimFrameOff) >> 8;
            PaceLog($"death fade st={st} fc={fc} step={fs} wait={wait} stall={stall} b=0x{b:X} y={y} anim={anim} fe={m.ReadU32(FramesElapsedAddr)}");
        }
        catch
        {
            // object freed
        }
    }

    /// <summary>
    /// playframe waits on a stack tag, not GOOL_FLAG_STALL, so ChangeState
    /// still accepts FALL_KILL during Death_Fall. Kill planes / StopAtZone
    /// restart the cine from the first playframes every 30 Hz — never
    /// FadeToBlack. Same-state death reenter is a no-op.
    /// </summary>
    public static bool PreChangeState(CpuContext c, IMemory m)
    {
        NoteNewObject(c);
        DoubleWumpaCrateFruit(m, c.A0);
        if (!IsActive(m)) return true;
        try
        {
            uint obj = c.A0;
            uint crash = m.ReadU32(CrashPtrAddr);
            if (obj != crash || (obj & 0xFF000000u) != 0x80000000u) return true;
            if (IsScreenMain(m, obj)) return true;
            if (SkipHogWallKill(c, m, obj))
            {
                c.V0 = GoolSuccess;
                return false;
            }
            uint next = c.A1;
            uint cur = m.ReadU32(obj + ObjStateOff);
            if (cur != next) return true;
            if (next < StateDeathFall || next > StateDeathFast) return true;
            if (_deathReenterLog < 8)
            {
                _deathReenterLog++;
                PaceLog($"skip death reenter st={next}");
            }
            c.V0 = GoolSuccess;
            return false;
        }
        catch
        {
            return true;
        }
    }

    static void WriteCrashOrObjectTicks(IMemory m)
    {
        if (_crashObj)
        {
            _crashAir = CrashAirborne(m, _obj);
            // Land→Bounce CODE SETs vely this present; flags/index can lag.
            // The success hover has no guest motion — keep it grounded.
            if (!_crashAir && !CrashSuccessHover(m, _obj))
            {
                int dvy = (int)m.ReadU32(_obj + ObjVelYOff) - _ovy;
                if (dvy > Teleport || dvy < -Teleport)
                    _crashAir = true;
            }
            // Hang spd and StopAtWalls both need a 34-tick step. FinishJumpScale
            // keeps bounce SETs and dt/34 of hang — same as the hog. Wall ticks
            // here made Land→Bounce (still 34 at Pre) then dt gravity (fly).
            WriteAllTicks(m, RefTicks);
            return;
        }
        WriteAllTicks(m, _solidObj ? RefTicks : _frameTicks);
    }

    static void WriteTicks(IMemory m, uint ptrAddr, uint ticks)
    {
        try
        {
            uint ctx = m.ReadU32(ptrAddr);
            if ((ctx & 0xFF000000u) != 0x80000000u) return;
            m.WriteU32(ctx + TicksPerFrameOff, ticks);
        }
        catch
        {
            // overlay swap / unmapped
        }
    }

    public static uint TryReadGuestTicksPerFrame(IMemory? m)
    {
        if (m == null) return 0;
        try
        {
            uint ctx = m.ReadU32(GfxC1pAddr);
            if ((ctx & 0xFF000000u) != 0x80000000u) return 0;
            return m.ReadU32(ctx + TicksPerFrameOff);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Original 30 FPS: one IRQ per present. Unlocked 120/240: extra IRQs so
    /// the sequencer stays at 60 Hz. Never used to advance ticks_elapsed.
    /// </summary>
    public static void PulseVblankIrq()
    {
        if (SpuStream.Enabled)
        {
            SpuStream.PumpVblanks();
            return;
        }
        if (!IsActive(Runtime.Mem))
        {
            Runtime.DispatchIrq(0);
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (_irqTs == 0)
        {
            _irqTs = now;
            Runtime.DispatchIrq(0);
            return;
        }

        // PAL speed presents every 40 ms = 2.4 service slots; two would play
        // the music at 50 Hz (83% tempo) while menus stay at 60.
        int maxCatchUp = FrameClock.TargetHz < 30 ? 3 : 2;
        int n = 0;
        while (now - _irqTs >= IrqPeriod && n < maxCatchUp)
        {
            _irqTs += IrqPeriod;
            Runtime.DispatchIrq(0);
            n++;
        }

        // Drop overdue service slots after the bounded catch-up. Keeping them
        // queued makes later high-refresh presents fast-forward the sequencer.
        if (now - _irqTs >= IrqPeriod)
            _irqTs = now;
    }

    public static void NoteVblankIrq() => _irqTs = Stopwatch.GetTimestamp();

    /// <summary>
    /// The host pause menu parked the game thread for <paramref name="ticks"/> (Stopwatch
    /// ticks): leave that wall time out of the next sim step and the VBlank IRQ clock.
    /// </summary>
    public static void SkipWallTime(long ticks)
    {
        if (ticks <= 0) return;
        if (_simTs != 0) _simTs += ticks;
        if (_irqTs != 0) _irqTs += ticks;
        if (_interpStepTs != 0) _interpStepTs += ticks;
    }

}
