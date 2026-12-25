using System.Diagnostics;
using RecompOne.Runtime.Catalogs;
using RecompOne.Runtime.Config;
using RecompOne.Runtime.Context;
using RecompOne.Runtime.Dispatch;
using RecompOne.Runtime.Memory;

namespace RecompOne.Runtime.Host;

public static partial class FramePacing
{
    /// <summary>
    /// GOOL function-pointer updates go through <see cref="Dispatcher.Call"/>.
    /// Direct jals (physics, cam, worlds, GpuUpdate, Gfx mesh, interpret,
    /// change state) are hooked at compile time in CrashBandicoot.json —
    /// MonoMod detours do not exist on Android or in single-file releases.
    /// </summary>
    public static void InstallGameHooks()
    {
        if (_hooksInstalled) return;
        _hooksInstalled = true;

        Dispatcher.CallPre = OnCallPre;
        Dispatcher.CallPost = OnCallPost;
    }

    public static bool PreUpdateObjects(CpuContext c, IMemory m)
    {
        if (_didPreUpdateObjects) return true;
        _didPreUpdateObjects = true;
        _crashDidScale = false;
        // Worlds are drawn; objects use GfxUpdateMatrices' cam_trans_prev copy.
        RestoreHogCamPose(m);
        RestoreLagSlst(m);
        if (UnstickPause(m))
            c.A0 = 1;
        NotePauseClock(m);
        if (IsActive(m))
        {
            EnsureFrameTime(m);
            PublishWallStamps(m);
            RefillSpawnBudget();
        }
        else
        {
            _spawnBudget = 0;
            _spawnAcc = 0;
            if (_spawnCredit.Count > 0)
                _spawnCredit.Clear();
        }
        return true;
    }

    static void RefillSpawnBudget()
    {
        _spawnAcc += _exactTicks;
        while (_spawnAcc >= RefTicks)
        {
            _spawnAcc -= RefTicks;
            _spawnBudget += SpawnBurstMax;
        }
        if (_spawnBudget > SpawnBurstMax + SpawnBurstMax / 2)
            _spawnBudget = SpawnBurstMax + SpawnBurstMax / 2;
    }

    static bool OnCallPre(uint addr, CpuContext c, IMemory m) => _classicGhost || addr switch
    {
        NsInitAddr => PreNsInit(c, m),
        GoolUpdateObjectsAddr => PreUpdateObjects(c, m),
        GpuUpdateAddr => PreGpuUpdate(c, m),
        GoolObjectTransformAddr => PreTransform(c, m),
        GoolObjectPhysicsAddr => PrePhysics(c, m),
        GoolObjectCreateAddr => PreObjectCreate(c, m),
        GfxUpdateMatricesAddr => PreGfxUpdateMatrices(c, m),
        GfxTransformSvtxAddr or GfxTransformCvtxAddr => PreGfxTransformMesh(c, m),
        GfxTransformWorldsAddr or GfxTransformWorldsFogAddr
            or GfxTransformWorldsLightningAddr
            or GfxTransformWorldsDarkAddr
            or GfxTransformWorldsDark2Addr => PreWorlds(c, m),
        GfxTransformWorldsRippleAddr => PreWorldsRipple(c, m),
        LevelUpdateAddr => PreLevelUpdate(c, m),
        GoolSeekAddr => PreGoolSeek(c, m),
        CamFollowAddr or CamUpdateAddr => PreCamFollow(c, m),
        CamDeathAddr => PreCamDeath(c, m),
        ShaderParamsUpdateAddr => PreShaderParams(c, m),
        GoolObjectChangeStateAddr => PreChangeState(c, m),
        GoolObjectUpdateAddr => PreGoolObjectUpdate(c, m),
        GoolObjectInterpretAddr => PreGoolInterpret(c, m),
        _ => true,
    };

    static bool PreGoolObjectUpdate(CpuContext c, IMemory m)
    {
        _haveObj = false;
        _crashObj = false;
        _crashHog = false;
        _solidObj = false;
        _gatedSolid = false;
        _objScaled = false;
        _crashAir = false;
        _turnPaced = false;
        _haveTransY = false;
        _spawnBurst = false;
        _didSpawn = false;
        _spawnFirstFrame = false;
        _newObj = false;
        _platObj = false;
        _platFirst = false;
        _platChild = false;
        _platCarry = false;
        _padRan = false;
        _padLatchOwner = 0;
        _spikePre = false;
        RestorePadSpin(m);
        RestoreCrashStamp(m);
        _inCrashUpdate = false;
        // Interpolated FPS: a draw-only pass draws the object and runs nothing.
        if (_interpRender) return InterpDrawObject(c, m);
        NoteWumpaCrateFruit(m, c.A0);
        if (_interpOn)
        {
            _interpObj = c.A0;
            if (_interpEngaged) InterpMark(17, c.A0);
        }
        NoteBoxDropUpdate(c.A0);
        NoteMapSwapUpdate(c.A0);
        HideGemParade(m, c.A0);
        ApplyOversightShadow(m, c.A0);
        // Hold / NSInit run GOOL with pacing off. Hoppers Wait then Jump
        // (may OR SOLID_TOP). If we do not record them here, unlock treats
        // them as pillars and i+=1 runs every present until Crash dies and
        // they spawn again while unlocked.
        if (!IsActive(m))
        {
            IsPathHopper(m, c.A0);
            return true;
        }
        PublishWallFrames(m);
        // Carry belongs to the support's motion, not Crash's own dt-scaled
        // physics. Apply it before the snapshot so wall/floor tests start at
        // the ridden position; the later calls apply only any remaining delta.
        if (TryReadCrash(m, out uint rider) && c.A0 == rider && !IsFirstFrame(m, rider))
            RideAfterCrash(m);
        SnapshotObject(m, c.A0);
        _newObj = _newObjs.Remove(c.A0) && _haveObj && IsFirstFrame(m, c.A0);
        _inCrashUpdate = _crashObj;
        if (_haveObj && !_crashObj && IsBoxObj(m, c.A0))
            NoteCrateFlight(m, c.A0);
        bool crateBreak = _haveObj && IsCrateBreakStep(m, c.A0);
        if (_haveObj && IsFirstFrame(m, c.A0) && !crateBreak)
        {
            ResetObjectPacing(c.A0);
            if (_crashObj) ClearCrashScaleFrac();
        }
        _solidObj = _haveObj && !_crashObj && !KeepRealDt(m, c.A0);
        if (_crashObj)
        {
            if (!IsLandLockedState(m, _obj))
            {
                if (_crashGateState != uint.MaxValue)
                    _stallFrac = 0;
                _crashGateState = uint.MaxValue;
                _crashLandAcc = 0;
                if (!IsFirstFrame(m, _obj))
                    _crashSpawnUsed = false;
                _simAcc.Remove(_obj);
            }
            else if (!CrashLandShouldUpdate(m, c))
            {
                RunSkippedCrashPad(c, m);
                _padRan = true;
                return false;
            }
            else
            {
                WriteAllTicks(m, RefTicks);
                _objScaled = true;
            }
        }
        _platObj = _haveObj && !_crashObj && !_solidObj && IsPlatformObj(m, c.A0);
        _platFirst = _platObj && IsFirstFrame(m, c.A0);
        _platChild = _platObj && IsPacedPlatformChild(m, c.A0);
        LogObjectClass(m, c.A0);
        if (_solidObj)
        {
            // Trans runs every display frame. >>=2, ReactSolid, setvel, spawn
            // in trans are per-call not per-tick — 34+scale cannot fix that.
            // Run one original 34-tick update per 34 wall ticks; still draw.
            // First frame always runs so box_link / stall init is not delayed.
            // A crate break waits for the next gate (see IsCrateBreakStep).
            if (DeferHogNewborn(m))
            {
                // Not drawn yet either: the original shows it from that frame on.
                _newObjs.Add(c.A0);
                c.V0 = GoolSuccess;
                return false;
            }
            if (IsFirstFrame(m, _obj) && !crateBreak)
            {
                LagCrashStampForEntity(m, _obj);
                SeedObjectGate(_obj);
                WriteAllTicks(m, RefTicks);
                FlushGatedRide(m, _obj);
                SnapshotGatedCarry(m, _obj);
            }
            else if (GamePaused(m))
            {
                // Display still runs every present. Do not accumulate skip
                // t or let wait=0 GOOL fire at refresh rate.
                _gatedSolid = true;
                DrawGatedObject(c, m, _obj);
                c.V0 = GoolSuccess;
                RunSkippedMapPad(c, m);
                return false;
            }
            else if (!GatedShouldInterpret(m, _obj))
            {
                _gatedSolid = true;
                DrawGatedObject(c, m, _obj);
                c.V0 = GoolSuccess;
                RunSkippedMapPad(c, m);
                return false;
            }
            else
            {
                LagCrashStampForEntity(m, _obj);
                BeginSpikeLogStep(m, _obj);
                WriteAllTicks(m, RefTicks);
                FlushGatedRide(m, _obj);
                SnapshotGatedCarry(m, _obj);
            }
        }
        else if (!(_crashObj && IsLandLockedState(m, _obj)))
        {
            WriteCrashOrObjectTicks(m);
            // Gated objects already run one Update per 34 wall ticks.
            // wait=0 on Crash / path TNT is next present — hold to wall dt.
            if (_haveObj)
                HoldAnimWait(m, c.A0);
            if (_platObj)
            {
                // Original 34-tick spd()/Euler, then Post keeps dt/34.
                // Children of a paced parent only need ticks=34 for spd(force).
                if (!_platChild)
                    SnapshotPlatform(m, c.A0);
                WriteAllTicks(m, RefTicks);
            }
        }
        // Land-lock already runs one Update per 34 wall ticks; that
        // decrement is the stall clock. Adding back here froze Warp_In
        // and Death_Spin (playframes never left STALL).
        if (_crashObj && !IsLandLockedState(m, _obj))
            HoldCrashStall(m, c.A0);
        if (!_crashObj)
            ClampAnimFrame(m, c.A0);
        if (_haveObj)
            ArmSpawnBurst(m, c.A0);
        if (_haveObj && !_crashObj)
            TryFillTemplePlatCollider(m, c.A0);
        if (_solidObj)
            FillTurtleShellTouch(m, c.A0);
        ApplyCardTaps(m, c.A0);
        // GoolObjectUpdate(crash) starts with PadUpdate. On the completion
        // screen crash is the gated GamOC Willy: only its runs sample the pad.
        _padRan = TryReadCrash(m, out uint padOwner) && c.A0 == padOwner;
        // The map traveler gets its taps after that PadUpdate (first interpret).
        _padLatchOwner = _padRan && IsMapTraveler(m, c.A0) ? c.A0 : 0;
        return true;
    }

    static void OnCallPost(uint addr, CpuContext c, IMemory m)
    {
        // #243 classic box counter: borrowed HUD object, nothing to pace or restore.
        if (_classicGhost) return;
        switch (addr)
        {
            case NsInitAddr:
                PostNsInit(c, m);
                return;
            case GpuUpdateAddr:
                PostGpuUpdate(c, m);
                return;
            case GoolObjectPhysicsAddr:
                PostObjectPhysics(c, m);
                return;
            case GfxTransformWorldsAddr:
            case GfxTransformWorldsFogAddr:
            case GfxTransformWorldsLightningAddr:
            case GfxTransformWorldsDarkAddr:
            case GfxTransformWorldsDark2Addr:
                PostWorlds(c, m);
                return;
            case GfxTransformWorldsRippleAddr:
                PostWorldsRipple(c, m);
                return;
            case CamFollowAddr:
            case CamUpdateAddr:
                PostCamFollow(c, m);
                return;
            case GoolObjectTransformAddr:
                RestoreGatedDisplayRot(m, c.A0);
                return;
            case GfxTransformSvtxAddr:
            case GfxTransformCvtxAddr:
                RestoreSvtx(m);
                RestoreNativeWideObjectFrustum(m);
                return;
            case GoolObjectInterpretAddr:
                RestorePadSpin(m);
                return;
            case GoolObjectUpdateAddr:
                RestoreGemParade(m);
                if (_interpRender) return;
                if (_interpOn) InterpCapturePose(m);
                ApplySingleBoxDrop(m);
                // A0 is not preserved across the call: use the noted fruit.
                DoubleWumpaCrateFruit(m, _wumpaCrateFruit);
                ApplyMapLevelSwap(m);
                RestorePadSpin(m);
                RestoreCrashStamp(m);
                RestoreCardTaps(m);
                _padLatchOwner = 0;
                // Crash's Update began with PadUpdate; a land-locked skip ran
                // it in RunSkippedCrashPad. Either way this is its one sample.
                if (_padRan)
                    NoteCardPadTaps(m);
                _padRan = false;
                _inCrashUpdate = false;
                break;
            default:
                return;
        }
        NoteSpawnUsed();
        if (_haveObj)
            RestoreGatedDisplayRot(m, _obj);
        if (_solidObj && !_gatedSolid && _haveObj)
        {
            CaptureGateRot(m, _obj);
            CaptureBound(m, _obj);
            PaceGatedCarry(m, _obj);
            NoteSpikeLogPush(m, _obj);
        }
        if (_crashObj && !_objScaled && _haveObj)
            FinishPacedScale(m);
        else if (_platObj && !_platFirst && !_platChild && _haveObj)
            PacePlatform(m);
        else if (!_crashObj && !_solidObj && _haveObj)
        {
            PaceSpriteAnim(m);
            PaceExtraTrans(m);
        }
        if (_crashObj && _haveObj && IsActive(m))
            HoldSpikeLogPush(m);
        if (IsActive(m))
            WriteAllTicks(m, _frameTicks);
    }

    public static bool PreTransform(CpuContext c, IMemory m)
    {
        if (_classicGhost) return true;
        if (!DrawBoxDropObject(m, c.A0)) return false;
        NoteNativeWideHudTransform(m, c.A0);
        if (IsActive(m))
        {
            ClampAnimFrame(m, c.A0);
            HoldAnimPose(m, c.A0);
        }
        ApplyGatedDisplayPose(c, m, c.A0);
        // Display lerp may have moved a flying icon; the shift follows that pose.
        NoteNativeWideHudAnchor(m, c.A0);
        // Crash look is patched in PreGfxTransformMesh on the real SVTX
        // pointer (A0). PreTransform is too early and a second patch here
        // made PreGfx skip the buffer Gfx actually reads.
        // Mesh interpolation runs only in PreGfxTransformMesh, after the guest
        // has resolved the actual frame. Looking it up here duplicated both
        // NSLookup and vertex work, only to restore and repeat it at that hook.
        return true;
    }

    public static bool PrePhysics(CpuContext c, IMemory m)
    {
        RestorePadSpin(m);
        // Any frame rate, also Original 30 FPS.
        AnalogMovement.PrePhysics(m, c.A0);
        if (!IsActive(m)) return true;
        // CODE may have Warp_In → hog spawn (calcpath) or EventHit → death.
        // Snapshot ran on the previous state, so re-read the ride flag.
        if (_crashObj)
            _crashHog = CrashOnWarthog(m, _obj);
        if (_crashObj)
            BeginHogWallSubstep(m);
        // Death is already a 30 Hz GoolObjectUpdate. Do not 34+scale or
        // skip physics on that step (that stacked to ~4 Hz Force_Fall).
        if (_crashObj && IsLandLockedState(m, _obj))
            return true;
        if (_crashObj)
            SyncRiddenBound(m);
        if (_crashObj && !_crashAir)
            LiftOntoDropPlatTop(m);
        WriteCrashOrObjectTicks(m);
        if (_crashObj)
            PrepareCrashTurn(m);
        if (_crashObj && _crashAir)
            DropStalePathPlatCollider(m, _obj);
        // Keep the full XZ wall query, but give Y collision the same dt-scaled
        // hang velocity and integer displacement that FinishPacedScale commits.
        // A land-locked update (_objScaled at Pre) is one original 34-tick
        // step and FinishPacedScale never restores vy. Mask hit: Death_Spin /
        // Death_Flat TakeDamage → Willy_Hurt SETs vely 12.6 m in that same
        // update; dt-encoding it left dt/34 of the hurt hop (#110).
        if (_crashObj && (_crashAir || HogNeedsJumpY(m)) && !_objScaled)
        {
            PrepareAirborneY(m);
            WriteAllTicks(m, RefTicks);
        }
        else if (_crashObj)
            ClearAirHang();
        return true;
    }

    public static void PostObjectPhysics(CpuContext c, IMemory m)
    {
        AnalogMovement.PostPhysics(m);
        RestoreCrashTurnSpeed(m);
        if (_crashObj)
            _hogWallSubstep = false;
        if (_crashObj && IsActive(m))
            FinishPacedScale(m);
    }

    public static bool PreGpuUpdate(CpuContext c, IMemory m)
    {
        BeginGpuUpdate();
        // The last HUD object's range must end before GpuUpdate allocates its
        // own primitives (fade quads) into the same prims buffer.
        CloseNativeWideHudRange(m);
        // #243: after the HUD range, so the shift of the side counters leaves it alone.
        DrawClassicBoxCounter(c, m);
        // After the whole object tree: skip-frame plat acc matches the
        // drawn lerp. FinishPacedScale may have used last present's t.
        RideAfterCrash(m);
        PaceFade(m);
        GateCardIo(m);
        NoteIntroOnNewGame(m);
        if (_levelReady && !_loggedUnlockGpu)
        {
            _loggedUnlockGpu = true;
            PaceLog("first unlocked GpuUpdate");
        }
        return true;
    }

    public static void PostGpuUpdate(CpuContext c, IMemory m)
    {
        RestoreCardIo(m);
        FinishGpuUpdate(m);
        // Interpolated FPS: a draw-only pass ends here, its guest state is put back
        // and its picture presented. Everything below sees the real state.
        bool drawOnly = InterpFinishRender(c, m);
        if (!drawOnly)
        {
            UpdatePityMask(c, m);
            UpdateMapWrap(m);
        }
        // Quick save / load (#130) only where the recompiled call chain is fixed.
        SaveStates.AtSafePoint(c, m);
        InterpPlan(c, m, drawOnly);
    }

    public static bool PreNsInit(CpuContext c, IMemory m)
    {
        InterpPromoteToStep();
        InterpReset();
        FreeCam.Stop();
        // May redirect A1 (Stormy Ascent bonus) — before the log below.
        Cheats.CheatManager.OnLevelLoad(c, m);
        IntroOnNewGameLevelLoad(c, m);
        RestoreNativeWideObjectFrustum(m);
        ResetNativeWideRenderer();
        // NSInit rebuilds the object pool; nothing left to terminate.
        _nativeWidePickupZones.Clear();
        _inNsInit = true;
        _frameTimeReady = false;
        _ticksTakenThisLoop = false;
        _levelReady = false;
        _holdLocked = 0;
        _loggedUnlockGpu = false;
        ResetWaterClock();
        _fadeAcc = 0;
        _fadeHold = false;
        _hogGridResidue = -1;
        _fadeDoneSeen = false;
        _fadeDoneHold = false;
        _deathReenterLog = 0;
        _deathFadeLog = 0;
        _svtxLog = 0;
        _svtxCrashLog = 0;
        _svtxBoxLog = 0;
        _stampLog = 0;
        _platLog = 0;
        _rideLog = 0;
        _wallEscapeLog = 0;
        _wasPaused = false;
        ClearObjectPacing();
        DropResetCarry();
        try
        {
            m.WriteU32(PausedAddr, 0);
            m.WriteU32(PauseStatusAddr, 0);
            m.WriteU32(PauseObjAddr, 0);
        }
        catch { /* overlay swap */ }
        RestoreHogCamPose(m);
        ClearHogCam();
        _hogPathFrac = 0;
        _hogTrotFracX = 0;
        _hogTrotFracY = 0;
        _hogTrotFracZ = 0;
        Array.Clear(_hogMemFrac);
        ClearCrashScaleFrac();
        ClearDeathCam();
        ClearAirHang();
        _crashGateState = uint.MaxValue;
        _crashSpawnUsed = false;
        _crashLandAcc = 0;
        PaceLog($"NSInit start lid=0x{c.A1:X}");
        return true;
    }

    public static void PostNsInit(CpuContext c, IMemory m)
    {
        _inNsInit = false;
        _clockArmed = false;
        _frameTimeReady = false;
        _ticksTakenThisLoop = false;
        PaceLog("NSInit end");
    }

    static void TryArmUnlock(IMemory m)
    {
        if (_levelReady || !WantsUnlock || _inNsInit) return;
        if (_armedThisGpu) return;
        try
        {
            uint id = m.ReadU32(Catalog.LevelIdAddr);
            if (!AllowsUnlock(m, id) || IsDemoPlayback(m))
            {
                _holdLocked = 0;
                return;
            }

            int skip = (int)m.ReadU32(DrawSkipAddr);
            uint crash = m.ReadU32(CrashPtrAddr);
            if (skip > 0 || (crash & 0xFF000000u) != 0x80000000u)
                return;

            uint type = m.ReadU32(crash);
            if (type is 0 or 2) return;

            _armedThisGpu = true;
            if (_holdLocked == 0)
            {
                _holdLocked = ArmSettlePresents;
                PaceLog($"first draw lid={id} crash=0x{crash:X8} — 30 FPS × {ArmSettlePresents}");
            }

            _holdLocked--;
            PaceLog($"hold {_holdLocked}");
            if (_holdLocked > 0) return;

            // Warp_In does not wait: unlocked, it is land-locked like a death
            // respawn (one original step per 34 wall ticks, CrashLandShouldUpdate).
            // The old Warp_In hold also restarted the 30-present count, so
            // level entry stayed at 30 FPS for up to ~2 s.
            _levelReady = true;
            _clockArmed = false;
            _frameTimeReady = false;
            _ticksTakenThisLoop = false;
            // The map re-arms without NSInit (menu zone and back): no stale taps.
            _cardPad.Clear();
            ResetWaterClock();
            PaceLog($"unlock armed lid={id} crash=0x{crash:X8}");
        }
        catch
        {
            // overlay swap
        }
    }

    static void PaceLog(string msg)
    {
        if (!ConfigManager.View.GetBool("Diagnostics.FramePacing")) return;
        Console.WriteLine("[FramePacing] " + msg);
        try
        {
            Directory.CreateDirectory(AppPaths.LogsDir);
            File.AppendAllText(Path.Combine(AppPaths.LogsDir, "pacing.txt"),
                $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}");
        }
        catch
        {
            // ignore
        }
    }

    /// <summary>
    /// Bound-before-trans can clear collider when stamps match. Wait is
    /// <c>if (!collider) statetime = frametime</c>; Active CarryCollider
    /// (and Temple 0.985 / RWaOC wall mill) need the same pointer. Rewrite after Bound.
    /// Any lid: Cortex Power discs are the same PoPlC without 70deg rot.
    /// GemsC Gem_Active too (#112): the ride path only advances
    /// <c>pathprog</c> while <c>collider</c> is Crash, so in that phase the
    /// gem never left its start (Jungle Rollers green gem lift) and
    /// <c>GEMTIME</c> went stale for the gem-path kill blocks.
    /// </summary>
    public static bool PreGoolInterpret(CpuContext c, IMemory m)
    {
        if (!IsActive(m)) return true;
        if (_padLatchOwner != 0 && c.A0 == _padLatchOwner)
        {
            _padLatchOwner = 0;
            ApplyPadLatch(m, c.A0, owner: true);
        }
        MaskSpinForYoungCrate(m, c.A0);
        TryFillTemplePlatCollider(m, c.A0);
        PrimeDropPlatTouch(m, c.A0);
        return true;
    }

    /// <summary>
    /// PoPlC drop plats (Jaws, Cortex Power, …): Touched CODE does
    /// <c>vely = player->groundvel &gt;&gt; 1</c>, the spring dip. Original reads
    /// it on the landing frame. Unlocked, groundvel is the dt-encoded step
    /// and the gated plat interprets up to 34 wall ticks later, after
    /// grounded presents rewrote it — dip ~0, plat sat still then fell.
    /// Hand the landing speed to the Drop trans that sees Crash, once —
    /// only in the plat's own Update, not an event interpret inside Crash's.
    /// </summary>
    static void PrimeDropPlatTouch(IMemory m, uint obj)
    {
        if (_crashLandVy >= 0 || _inCrashUpdate || !_haveObj || _obj != obj) return;
        if (unchecked(_guestTicks - _crashLandTicks) > 2 * RefTicks)
        {
            _crashLandVy = 0;
            return;
        }
        if ((obj & 0xFF000000u) != 0x80000000u) return;
        try
        {
            if (!TryReadGoolClass(m, obj, out uint type, out _) || type != GoolTypePoPl) return;
            if (m.ReadU32(obj + ObjStateOff) != StatePoPlDrop) return;
            if (!TryReadCrash(m, out uint crash) || m.ReadU32(obj + ObjColliderOff) != crash) return;
            m.WriteU32(crash + ObjGroundVelOff, (uint)_crashLandVy);
            _crashLandVy = 0;
        }
        catch
        {
            // object freed
        }
    }

    static void TryFillTemplePlatCollider(IMemory m, uint obj)
    {
        if ((obj & 0xFF000000u) != 0x80000000u) return;
        try
        {
            if (!TryReadGoolClass(m, obj, out uint type, out uint cat)
                || (type != GoolTypePoPl && !IsGatedRwaocMover(m, obj, type)
                    && !IsActiveGem(m, obj, type)
                    && !IsGatedRiverObject(m, type, cat) && !IsRiverRideSurface(m, obj)))
                return;
            uint b = m.ReadU32(obj + ObjStatusBOff);
            if ((b & FlagSolidTop) == 0) return;
            uint crash = m.ReadU32(CrashPtrAddr);
            if (crash == 0 || (crash & 0xFF000000u) != 0x80000000u) return;
            bool standing = CrashStandingOnPlat(m, obj, crash)
                || (type == GoolTypeGems && CrashGroundedOnGem(m, obj, crash))
                || CrashLandingOnPlat(m, obj, crash);
            if (!standing || CrashLeftRide(m, obj, crash)) return;
            m.WriteU32(obj + ObjColliderOff, crash);
            if (_platColLog >= 8) return;
            _platColLog++;
            uint state = m.ReadU32(obj + ObjStateOff);
            PaceLog($"plat col 0x{obj:X8} st={state} spawn={StatePoPlSpawn} wait={StatePoPlWait} crash=0x{crash:X8}");
        }
        catch
        {
            // object freed
        }
    }

    /// <summary>
    /// Plat <c>collider</c> is written by Crash's physics (GoolCollide on the
    /// landing) and cleared only by the plat's own physics. Original: the plat
    /// trans reads the touch of the last frame. Gated, Crash runs physics every
    /// present and the plat once per 34 wall ticks, so the touch from before a
    /// jump was still set at the next interpret. Wait/Active/Auto then
    /// CarryCollider'd a rising Crash (<c>player->y - y</c> has no upper bound):
    /// GROUNDLAND, Willy_Land in mid-air, X again — chained jumps over the Jaws
    /// up/down plats (#71). Bound-before-trans retests the AABB and hid it; Bound
    /// in physics did not. Which one runs is the gate vs frames_elapsed phase,
    /// re-rolled by every FPS switch. Drop the old touch before each airborne
    /// Crash physics — a real one is written again by that same physics.
    /// Drop states keep it (#70 landing touch).
    /// </summary>
    static void DropStalePathPlatCollider(IMemory m, uint crash)
    {
        foreach (uint obj in _gateFrame.Keys)
        {
            if ((obj & 0xFF000000u) != 0x80000000u) continue;
            try
            {
                if (m.ReadU32(obj + ObjColliderOff) != crash) continue;
                if (m.ReadU32(obj) is 0 or 2) continue;
                if (!TryReadGoolClass(m, obj, out uint type, out _) || type != GoolTypePoPl) continue;
                uint state = m.ReadU32(obj + ObjStateOff);
                if (state < StatePoPlWait || state > StatePoPlAuto) continue;
                m.WriteU32(obj + ObjColliderOff, 0);
            }
            catch
            {
                // object freed
            }
        }
    }

    static bool CrashOnSolidTop(IMemory m, uint obj, uint crash, int slop = EmbedSlop)
    {
        int px = (int)m.ReadU32(obj + ObjTransOff);
        int py = (int)m.ReadU32(obj + ObjTransOff + 4);
        int pz = (int)m.ReadU32(obj + ObjTransOff + 8);
        return CrashOnPlatPos(m, obj, crash, px, py, pz, slop);
    }

    /// <summary>
    /// Logic AABB or the skip-frame visual lerp. Interpret leftover t is ~0
    /// so they match; skip Crash can sit on the drawn pose while trans is Q.
    /// </summary>
    static bool CrashStandingOnPlat(IMemory m, uint obj, uint crash, int slop = EmbedSlop)
    {
        if (CrashOnSolidTop(m, obj, crash, slop)) return true;
        if (!TryGatedSolidVisual(m, obj, out int vx, out int vy, out int vz))
            return false;
        return CrashOnPlatPos(m, obj, crash, vx, vy, vz, slop);
    }

    /// <summary>
    /// #162: the WillC landing squash lifts the bottom of Crash's bound above
    /// his feet (42 units at touchdown, back to 0 about 6 frames later) while
    /// his trans already rests on the plat top. The bottom test then failed
    /// for those Updates. In the same-stamp phase the plat's Bound had cleared
    /// <c>collider</c>, nothing refilled it, CarryCollider skipped, and the plat
    /// slid away under a grounded Crash (Rolling Stones pillars): late carry,
    /// or a fall off the edge. Grounded only; allow that lift as slop.
    /// </summary>
    static bool CrashLandingOnPlat(IMemory m, uint plat, uint crash)
    {
        int slop = LandingSlop(m, crash);
        return slop > EmbedSlop && CrashStandingOnPlat(m, plat, crash, slop);
    }

    /// <summary>
    /// <see cref="EmbedSlop"/> plus the landing-squash lift of Crash's bound
    /// bottom while he is grounded (GROUNDLAND); plain EmbedSlop otherwise.
    /// </summary>
    static int LandingSlop(IMemory m, uint crash)
    {
        if ((m.ReadU32(crash + ObjStatusAOff) & FlagGroundLand) == 0) return EmbedSlop;
        int lift = Math.Min((int)m.ReadU32(crash + ObjBoundOff + 4),
            (int)m.ReadU32(crash + ObjBoundOff + 16));
        return lift <= 0 || lift > HalfMeter ? EmbedSlop : EmbedSlop + lift;
    }

    /// <summary>
    /// GemsC (#146): the ride only goes forward while <c>collider</c> is a
    /// grounded Crash; any other interpret seeks <c>pathprog</c> back. Crash can
    /// stand up to one 30 Hz step above the gem's Q: a hitch present
    /// (dt &gt;= 34) gave him the full carry while the drawn lerp kept its
    /// leftover, and on a reversing gem he stands on the solid of the last
    /// step. The <see cref="EmbedSlop"/> test then failed every interpret, the
    /// gem slid back, Crash fell behind it, and it never climbed again
    /// (Lights Out gem lift stuck near its start).
    /// </summary>
    static bool CrashGroundedOnGem(IMemory m, uint gem, uint crash)
    {
        if ((m.ReadU32(crash + ObjStatusAOff) & FlagGroundLand) == 0) return false;
        if (!_gateRot.TryGetValue(gem, out GatePose pose)) return false;
        int step = Math.Abs(pose.Qy - pose.Py);
        if (step > VelTeleport) return false;
        return CrashOnPlatPos(m, gem, crash,
            (int)m.ReadU32(gem + ObjTransOff),
            (int)m.ReadU32(gem + ObjTransOff + 4),
            (int)m.ReadU32(gem + ObjTransOff + 8),
            EmbedSlop + step);
    }

    static bool CrashOnPlatPos(IMemory m, uint plat, uint crash, int px, int py, int pz,
        int slop = EmbedSlop)
    {
        int cy = (int)m.ReadU32(crash + ObjTransOff + 4);
        if (cy - py <= -HalfMeter) return false;
        if (_lastBound.TryGetValue(plat, out BoundSnap bound)
            && _gateRot.TryGetValue(plat, out GatePose pose))
        {
            // Use the same transformed bound as floor collision. Raw object
            // bounds do not include the leaf's scale/rotation.
            bool atQ = GemSnapAtQ(plat);
            int dx = px - (atQ ? pose.Qx : pose.Px);
            int dy = py - (atQ ? pose.Qy : pose.Py);
            int dz = pz - (atQ ? pose.Qz : pose.Pz);
            int bottom = cy + Math.Min((int)m.ReadU32(crash + ObjBoundOff + 4),
                (int)m.ReadU32(crash + ObjBoundOff + 16));
            if (bottom > Math.Max(bound.Y1, bound.Y2) + dy + slop) return false;
            int contactX = (int)m.ReadU32(crash + ObjTransOff);
            int contactZ = (int)m.ReadU32(crash + ObjTransOff + 8);
            int x1 = contactX + (int)m.ReadU32(crash + ObjBoundOff);
            int x2 = contactX + (int)m.ReadU32(crash + ObjBoundOff + 12);
            int z1 = contactZ + (int)m.ReadU32(crash + ObjBoundOff + 8);
            int z2 = contactZ + (int)m.ReadU32(crash + ObjBoundOff + 20);
            return Math.Min(x1, x2) <= Math.Max(bound.X1, bound.X2) + dx
                && Math.Max(x1, x2) >= Math.Min(bound.X1, bound.X2) + dx
                && Math.Min(z1, z2) <= Math.Max(bound.Z1, bound.Z2) + dz
                && Math.Max(z1, z2) >= Math.Min(bound.Z1, bound.Z2) + dz;
        }
        int platTop = py + Math.Max((int)m.ReadU32(plat + ObjBoundOff + 4), (int)m.ReadU32(plat + ObjBoundOff + 16));
        int crashBottom = cy + Math.Min((int)m.ReadU32(crash + ObjBoundOff + 4), (int)m.ReadU32(crash + ObjBoundOff + 16));
        if (crashBottom > platTop + slop) return false;
        int cx = (int)m.ReadU32(crash + ObjTransOff);
        int cz = (int)m.ReadU32(crash + ObjTransOff + 8);
        return AabbOverlapXzAt(m, plat, px, pz, crash, cx, cz);
    }

    static bool AabbOverlapXz(IMemory m, uint a, uint b)
    {
        int ax = (int)m.ReadU32(a + ObjTransOff);
        int az = (int)m.ReadU32(a + ObjTransOff + 8);
        int bx = (int)m.ReadU32(b + ObjTransOff);
        int bz = (int)m.ReadU32(b + ObjTransOff + 8);
        return AabbOverlapXzAt(m, a, ax, az, b, bx, bz);
    }

    static bool AabbOverlapXzAt(IMemory m, uint a, int ax, int az, uint b, int bx, int bz)
    {
        int a1x = ax + (int)m.ReadU32(a + ObjBoundOff);
        int a2x = ax + (int)m.ReadU32(a + ObjBoundOff + 12);
        int a1z = az + (int)m.ReadU32(a + ObjBoundOff + 8);
        int a2z = az + (int)m.ReadU32(a + ObjBoundOff + 20);
        int b1x = bx + (int)m.ReadU32(b + ObjBoundOff);
        int b2x = bx + (int)m.ReadU32(b + ObjBoundOff + 12);
        int b1z = bz + (int)m.ReadU32(b + ObjBoundOff + 8);
        int b2z = bz + (int)m.ReadU32(b + ObjBoundOff + 20);
        int aminX = a1x < a2x ? a1x : a2x;
        int amaxX = a1x < a2x ? a2x : a1x;
        int aminZ = a1z < a2z ? a1z : a2z;
        int amaxZ = a1z < a2z ? a2z : a1z;
        int bminX = b1x < b2x ? b1x : b2x;
        int bmaxX = b1x < b2x ? b2x : b1x;
        int bminZ = b1z < b2z ? b1z : b2z;
        int bmaxZ = b1z < b2z ? b2z : b1z;
        return aminX <= bmaxX && amaxX >= bminX && aminZ <= bmaxZ && amaxZ >= bminZ;
    }

}
