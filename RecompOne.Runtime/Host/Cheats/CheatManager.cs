using System.Diagnostics;
using RecompOne.Runtime.Catalogs;
using RecompOne.Runtime.Context;
using RecompOne.Runtime.Hardware;
using RecompOne.Runtime.Memory;

namespace RecompOne.Runtime.Host.Cheats;

/// <summary>
/// Applies cheat RAM writes and the Dev Menu warp. NTSC-U (SCUS-94900) addresses,
/// PAL (SCES-00344) ones from <see cref="GameRegion"/>.
/// </summary>
public static class CheatManager
{
    // In a level, lives and Wumpa are WillC process vars (LifeCount, FruitCount), so
    // they live in Crash's object: the per-level GameShark addresses were just where
    // that object usually lands. It can land elsewhere (Whole Hog right after the
    // title/map), and a fixed list then matched Crash's scale: 99.0 there turned
    // Crash and the hog upside down (#143).
    const uint ObjFruitCountOff = 0x160u;
    const uint ObjLifeCountOff = 0x164u;

    static uint MapLivesAddr => GameRegion.GoolGlobal(0x800618ECu);
    static uint MapMaskAddr => GameRegion.GoolGlobal(0x800618F0u);
    static uint LevelSelectAddr => GameRegion.GoolGlobal(0x80061948u);
    // GOOL globals (wurlyfox/c1 globals.h): item_pool2 holds the map keys,
    // map_key_links only draws the key paths and is copied from item_pool2 on map spawn.
    static uint ItemPool2Addr => GameRegion.GoolGlobal(0x800619ACu);
    static uint MapKeyLinksAddr => GameRegion.GoolGlobal(0x800619B8u);
    const uint KeyBits = 1u << 10 | 1u << 20; // Jaws of Darkness key | Sunset Vista key
    // goolstdlib ITEM_GEM1..26: item_pool1 holds 24 of them (colored: green 12, red 24,
    // orange 20, blue 21, purple 25, yellow 29), item_pool2 the last two clear gems.
    static uint ItemPool1Addr => GameRegion.GoolGlobal(0x80061988u);
    const uint GemBits1 =
        1u << 1 | 1u << 2 | 1u << 3 | 1u << 4 | 1u << 5 | 1u << 7 | 1u << 8 | 1u << 9
        | 1u << 10 | 1u << 12 | 1u << 13 | 1u << 14 | 1u << 15 | 1u << 16 | 1u << 18 | 1u << 19
        | 1u << 20 | 1u << 21 | 1u << 23 | 1u << 24 | 1u << 25 | 1u << 26 | 1u << 27 | 1u << 29;
    const uint GemBits2 = 1u << 8 | 1u << 18;
    // Checkpoint copies of the pools (c1 globals.h) — restored on death.
    static uint SavedItemPool1Addr => GameRegion.GoolGlobal(0x80061A1Cu);
    static uint SavedItemPool2Addr => GameRegion.GoolGlobal(0x80061A20u);
    // GOOL counters are 24.8 fixed-point (HUD prints value >> 8): 99 lives = 0x6300.
    const uint One = 0x100u;
    const uint Count99 = 99u * One;
    // NTSC-U heap address with no PAL mapping yet: the button is off on PAL.
    const uint InstantSaveMenuAddr = 0x800A264C;
    public static bool InstantSaveMenuSupported => !GameRegion.IsPal;
    // Current level ID (cbhacks / GpuHle): 0x80056710 NTSC-U. Prefer Catalog.LevelIdAddr at runtime.
    public static uint LevelIdAddr => GameRegion.LevelIdAddr;
    // c1 ns.c next_lid: GOOL loadlevel writes it, the main loop loads it when != -1.
    static uint NextLevelIdAddr => GameRegion.NextLevelIdAddr;
    // c1 level.c bonus_return: the main loop sets it before NSInit when next_lid is -2.
    static uint BonusReturnAddr => GameRegion.BonusReturnAddr;
    // c1 level.c savestate.lid (level_state at 0x80057974). Crash's spawn saves it;
    // a bonus round's loadcheckpoint reloads that level at the saved zone.
    static uint SaveStateLidAddr => GameRegion.SaveStateLidAddr;
    // c1 globals.h game_state: DispC sets PLAYING (WillC EventStatus 5) before a bonus round.
    static uint GameStateAddr => GameRegion.GoolGlobal(0x800618D0u);
    const uint GameStatePlaying = 0x100u;
    // GOOL globals the warp map sets before loadlevel (IsldC) and the engine
    // resets when loading LID_TITLE (c1 main.c) — a direct warp skips both.
    static uint RespawnCountAddr => GameRegion.GoolGlobal(0x800618A0u);
    static uint TitleStateAddr => GameRegion.GoolGlobal(0x800618D4u);
    static uint SavedTitleStateAddr => GameRegion.GoolGlobal(0x800618D8u);
    static uint CurMapLevelAddr => GameRegion.GoolGlobal(0x800618DCu);
    static uint CortexCountAddr => GameRegion.GoolGlobal(0x800618F8u);
    static uint BrioCountAddr => GameRegion.GoolGlobal(0x800618FCu);
    static uint TawnaCountAddr => GameRegion.GoolGlobal(0x80061900u);
    static uint MapLevelEnteredAddr => GameRegion.GoolGlobal(0x8006194Cu);
    static uint BonusRoundAddr => GameRegion.GoolGlobal(0x8006197Cu);
    static uint CheckpointIdAddr => GameRegion.GoolGlobal(0x800619A0u);
    static uint DeathCountAddr => GameRegion.GoolGlobal(0x80061A3Cu);
    const uint TitleStateMap = 15u;
    // Stormy Ascent: cut level, still on the disc. Map slots 32–39 have no map node
    // (IsldC GotoIslandProg skips them) and no gem of their own, so finishing it
    // neither unlocks levels nor takes another level's gem.
    public const uint LidStormyAscent = 34u;
    public const uint StormyAscentMapLevel = 34u;
    const uint LidMap = 25u;
    const uint LidLevelEnd = 45u;
    // Its Cortex tokens have no round in DispC SelectBonusRound: use Slippery Climb's
    // Brio round (BonoC layout 20) — no save, key or progress attached.
    const uint LidBonusBrio = 37u;
    const uint StormyBonusRound = 20u;
    // c1 level.c: a new game starts the map at 99 (IsldC turns it into slot 1).
    const uint NewGameMapLevel = 99u;
    static uint CrashPtrAddr => GameRegion.CrashPtrAddr;
    static uint FramesElapsedAddr => GameRegion.FramesElapsedAddr;
    // c1 level.c cur_zone: the camera's zone entry, always resident.
    static uint CurZoneAddr => GameRegion.CurZoneAddr;
    const uint ObjZoneOff = 0x28u;
    const uint ObjStateOff = 0x2Cu;
    const uint ObjTransOff = 0x80u;
    const uint ObjRotOff = 0x8Cu;
    const uint ObjVelXOff = 0xA4u;
    const uint ObjVelYOff = 0xA8u;
    const uint ObjVelZOff = 0xACu;
    const uint ObjStatusBOff = 0xCCu;
    const uint ObjStateFlagsOff = 0x120u;
    const uint ObjInvincibleOff = 0x128u;
    const uint ObjInvincibleStampOff = 0x12Cu;
    const uint FlagGravity = 0x20u;
    const uint FlagDpadControl = 0x80u;
    const uint FlagStateDeathCine = 0x4000u;
    /// <summary>WillC engine hit-block (states 2–4). Also sends EventHitInvincible to bats.</summary>
    const uint InvincibleHit = 4u;
    const int Meter = 0x19000;
    const int FlyMetersPerSecond = 8;

    // Hold the instant-save poke for a few frames — a single write can be overwritten.
    static int _instantSaveHoldFrames;
    static long _flyTs;
    static bool _warpPending;
    static uint _warpLevelId;
    static uint _warpMapLevel;
    static uint _warpLoadLid = uint.MaxValue;
    static uint _returnMapLevel = NewGameMapLevel;
    // Bonus warp: round loaded once Crash has spawned in the warped level (armed by its NSInit).
    static uint _bonusLid = uint.MaxValue;
    static uint _bonusRound;
    static bool _bonusArmed;
    // Level the last NSInit loaded. cur_lid can't tell at NSInit: NSKill's TitleKill
    // (func_80032298) has already zeroed it. Refreshed every frame for save states.
    static uint _loadedLid = uint.MaxValue;

    public static bool WarpPending => _warpPending || _bonusLid != uint.MaxValue;

    /// <summary>
    /// Queue a direct level load. <paramref name="mapLevel"/> is the warp-map slot
    /// (IsldC MapSetLevelParams: 1–31, 40 Fumbling in the Dark, 50 Whole Hog,
    /// <see cref="StormyAscentMapLevel"/> for the cut level).
    /// </summary>
    public static void RequestWarp(uint levelId, uint mapLevel)
    {
        _warpLevelId = levelId;
        _warpMapLevel = mapLevel;
        _warpPending = true;
        _bonusLid = uint.MaxValue;
        _bonusArmed = false;
    }

    /// <summary>
    /// Queue a bonus round. The level holding its tokens loads first: Crash's spawn
    /// there saves the state the round returns to (WillC loadcheckpoint). Then the
    /// round loads like DispC SelectBonusRound — <paramref name="bonusRound"/> is the
    /// BonoC layout.
    /// </summary>
    public static void RequestBonusWarp(uint levelId, uint mapLevel, uint bonusLevelId, uint bonusRound)
    {
        RequestWarp(levelId, mapLevel);
        _bonusLid = bonusLevelId;
        _bonusRound = bonusRound;
    }

    /// <summary>Drops a queued warp (a loaded save state replaced the level it targeted).</summary>
    public static void CancelWarp()
    {
        _warpPending = false;
        _warpLoadLid = uint.MaxValue;
        _bonusLid = uint.MaxValue;
        _bonusArmed = false;
    }

    /// <summary>BonoC layout of the current bonus round (GOOL BONUSROUND).</summary>
    public static bool TryGetBonusRound(out uint round)
    {
        round = 0;
        var mem = Runtime.Mem;
        if (mem == null) return false;
        try
        {
            round = mem.ReadU32(BonusRoundAddr);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void Apply()
    {
        var mem = Runtime.Mem;
        if (mem == null) return;

        // 0 = cleared by TitleKill between NSKill and NSInit: keep the level being left.
        uint curLid = mem.ReadU32(LevelIdAddr);
        if (curLid != 0)
            _loadedLid = curLid;

        if (_warpPending)
            ApplyWarp(mem);
        else if (_bonusArmed)
            ApplyBonusWarp(mem);

        if (_instantSaveHoldFrames > 0)
        {
            mem.WriteU16(InstantSaveMenuAddr, 4);
            _instantSaveHoldFrames--;
        }

        if (CheatConfig.InfiniteLives)
        {
            // Map / continue stock.
            mem.WriteU32(MapLivesAddr, Count99);
            if (TryFindActiveLevelLives(mem, out uint livesAddr))
                mem.WriteU32(livesAddr, Count99);
        }

        if (CheatConfig.InfiniteWumpa)
        {
            // GameShark: Wumpa is typically 4 bytes before the per-level lives field.
            if (TryFindActiveLevelLives(mem, out uint livesAddr))
                mem.WriteU32(livesAddr - 4, Count99);
        }

        if (CheatConfig.LevelSelect)
        {
            mem.WriteU8(LevelSelectAddr, 0x40);
            // Secret levels (Fumbling in the Dark, Whole Hog) are gated by the keys, not by the unlock count.
            mem.WriteU32(ItemPool2Addr, mem.ReadU32(ItemPool2Addr) | KeyBits);
            mem.WriteU32(MapKeyLinksAddr, mem.ReadU32(MapKeyLinksAddr) | KeyBits);
        }

        if ((CheatConfig.GodMode || CheatConfig.Fly) && !IsOnTitleMenuMap())
            ApplyDebugMovement(mem);
    }

    static void ApplyWarp(IMemory mem)
    {
        // Another load is already queued (death, level end, map) — retry next frame.
        if (mem.ReadU32(NextLevelIdAddr) != uint.MaxValue) return;
        _warpPending = false;

        // Where to put Willy back when leaving a level that has no map node.
        uint fromMapLevel = mem.ReadU32(CurMapLevelAddr);
        if (!IsNodelessMapLevel(fromMapLevel))
            _returnMapLevel = fromMapLevel;

        // Same bookkeeping as the warp map's confirm button (SAVEDSCREEN = GAMESCREEN,
        // GLOBAL_48 = CURRENTLEVEL = slot); title_state 15 = map, so leaving the level
        // lands on the map at this slot even when warping from the title menu.
        mem.WriteU32(TitleStateAddr, TitleStateMap);
        mem.WriteU32(SavedTitleStateAddr, TitleStateMap);
        mem.WriteU32(MapLevelEnteredAddr, _warpMapLevel);
        mem.WriteU32(CurMapLevelAddr, _warpMapLevel);

        // Level → level never passes the map: a stale checkpoint would respawn Crash
        // at the previous level's checkpoint coordinates after a death.
        mem.WriteU32(CheckpointIdAddr, uint.MaxValue);
        mem.WriteU32(RespawnCountAddr, 0);
        mem.WriteU32(DeathCountAddr, 0);
        mem.WriteU32(CortexCountAddr, 0);
        mem.WriteU32(BrioCountAddr, 0);
        mem.WriteU32(TawnaCountAddr, 0);
        mem.WriteU32(BonusRoundAddr, 0);

        _warpLoadLid = _warpLevelId;
        mem.WriteU32(NextLevelIdAddr, _warpLevelId);
    }

    static void ApplyBonusWarp(IMemory mem)
    {
        // Crash's spawn replaces the lid cleared at NSInit — the return state is saved.
        if (mem.ReadU32(LevelIdAddr) != _warpLevelId
            || mem.ReadU32(SaveStateLidAddr) != _warpLevelId
            || mem.ReadU32(NextLevelIdAddr) != uint.MaxValue)
            return;
        _bonusArmed = false;

        // DispC Pickup_Display_Show: EventStatus 5 (GAME_STATE_PLAYING), BonusRoundParams, loadlevel.
        mem.WriteU32(GameStateAddr, GameStatePlaying);
        mem.WriteU32(BonusRoundAddr, _bonusRound);
        mem.WriteU32(NextLevelIdAddr, _bonusLid);
        _bonusLid = uint.MaxValue;
    }

    /// <summary>
    /// NSInit pre-hook: A1 is the level about to load. cur_lid is already 0 here
    /// (TitleKill), so the level being left is <see cref="_loadedLid"/>.
    /// </summary>
    public static void OnLevelLoad(CpuContext c, IMemory m)
    {
        uint lid = c.A1;
        // Kept on a match: the hook may run twice for one NSInit (jal + dispatcher).
        bool warp = lid == _warpLoadLid;
        if (!warp)
            _warpLoadLid = uint.MaxValue;

        // Bonus warp: clear the saved lid so the round waits for Crash's spawn here.
        // Never on a bonus return — its LevelRestart reads that lid right after NSInit.
        if (_bonusLid != uint.MaxValue && !_warpPending && (warp || _bonusArmed))
        {
            _bonusArmed = warp && m.ReadU32(BonusReturnAddr) == 0;
            if (_bonusArmed)
                m.WriteU32(SaveStateLidAddr, uint.MaxValue);
            else
                _bonusLid = uint.MaxValue; // left the level before the round could load
        }

        // Third Cortex token in Stormy Ascent: SelectBonusRound has no branch for it,
        // so loadlevel(BonusLevel) reads a stale field (NSInit on garbage = retail crash).
        // Map, level end and a restart are the only loads the level makes on its own.
        if (_loadedLid == LidStormyAscent && !warp
            && lid is not (LidMap or LidLevelEnd or LidStormyAscent))
        {
            c.A1 = LidBonusBrio;
            m.WriteU32(BonusRoundAddr, StormyBonusRound);
        }
        // After the redirect: a second hook run for the same NSInit leaves it alone.
        _loadedLid = c.A1;

        // The level end screen still needs slot 34 (gem bit); the map does not.
        if (lid == LidMap && IsNodelessMapLevel(m.ReadU32(CurMapLevelAddr)))
        {
            m.WriteU32(CurMapLevelAddr, _returnMapLevel);
            m.WriteU32(MapLevelEnteredAddr, _returnMapLevel);
        }
    }

    static bool IsNodelessMapLevel(uint mapLevel) => mapLevel is >= 32 and <= 39;

    static void ApplyDebugMovement(IMemory mem)
    {
        try
        {
            uint crash = mem.ReadU32(CrashPtrAddr);
            if (crash == 0 || (crash & 0xFF000000u) != 0x80000000u) return;

            uint state = mem.ReadU32(crash + ObjStateOff);
            uint flags = mem.ReadU32(crash + ObjStateFlagsOff);
            // Invincible 2–4 ORs 0x1002 into status_c and skips GoolObjectChangeState
            // when the target state's flags overlap — including Warp_In (0x1022).
            // Keeping it on through a drown/fall cine loops the death anim forever.
            bool cine = (flags & FlagStateDeathCine) != 0 || IsDeathOrWarpState(state);
            if (CheatConfig.GodMode)
                mem.WriteU32(MapLivesAddr, Count99);
            if (cine)
            {
                _flyTs = 0;
                return;
            }

            // Values above InvincibleHit are the game's own timed states: 6 is the
            // knockback after a jump on Papu Papu's head (D-pad control off, restored
            // when its timer ends). Overwriting it left Crash without control,
            // running into the wall for good. He is invincible during those anyway.
            if (CheatConfig.GodMode && mem.ReadU32(crash + ObjInvincibleOff) <= InvincibleHit)
            {
                mem.WriteU32(crash + ObjInvincibleOff, InvincibleHit);
                mem.WriteU32(crash + ObjInvincibleStampOff, mem.ReadU32(FramesElapsedAddr));
            }

            if (!CheatConfig.Fly)
            {
                _flyTs = 0;
                return;
            }

            // Zero velocity skips StopAtZone, the only code that re-homes Crash's zone:
            // it stays on the zone the flight began in, and once the camera moves on its
            // page is reused — ShadC projectzoneshadow then reads colors from garbage.
            uint curZone = mem.ReadU32(CurZoneAddr);
            if ((curZone & 0xFF000000u) == 0x80000000u)
                mem.WriteU32(crash + ObjZoneOff, curZone);

            uint statusB = mem.ReadU32(crash + ObjStatusBOff);
            // Own XZ: GOOL air states barely strafe, and death cine clears DPAD.
            mem.WriteU32(crash + ObjStatusBOff, statusB & ~FlagGravity & ~FlagDpadControl);
            mem.WriteU32(crash + ObjVelXOff, 0);
            mem.WriteU32(crash + ObjVelYOff, 0);
            mem.WriteU32(crash + ObjVelZOff, 0);

            long now = Stopwatch.GetTimestamp();
            double sec = _flyTs == 0 ? 0 : (now - _flyTs) / (double)Stopwatch.Frequency;
            _flyTs = now;
            if (sec < 0) sec = 0;
            if (sec > 0.05) sec = 0.05;
            int step = (int)Math.Round(sec * Meter * FlyMetersPerSecond);
            if (step < 1) step = 1;

            int y = (int)mem.ReadU32(crash + ObjTransOff + 4);
            if (Held(Controller.Cross) || Held(Controller.R1))
                mem.WriteU32(crash + ObjTransOff + 4, (uint)(y + step));
            else if (Held(Controller.L2) || Held(Controller.Triangle))
                mem.WriteU32(crash + ObjTransOff + 4, (uint)(y - step));

            ReadFlyPlanar(out float forward, out float strafe);
            if (forward == 0 && strafe == 0) return;

            int yaw = (int)mem.ReadU32(crash + ObjRotOff + 4) & 0xFFF;
            double a = yaw * (Math.PI / 2048.0);
            float sin = (float)Math.Sin(a);
            float cos = (float)Math.Cos(a);
            int dx = (int)Math.Round(step * (forward * sin + strafe * cos));
            int dz = (int)Math.Round(step * (forward * cos - strafe * sin));
            if (dx != 0)
                mem.WriteU32(crash + ObjTransOff, (uint)((int)mem.ReadU32(crash + ObjTransOff) + dx));
            if (dz != 0)
                mem.WriteU32(crash + ObjTransOff + 8, (uint)((int)mem.ReadU32(crash + ObjTransOff + 8) + dz));
        }
        catch
        {
            // overlay swap / crash ptr recycled
        }
    }

    static bool IsDeathOrWarpState(uint state) =>
        state is >= 22 and <= 31 or 40 or 41;

    static bool Held(ushort button) =>
        (Controller.State & button) == 0
        || (Controller.VirtualButtons & button) != 0
        || (Controller.PhysicalButtons & button) != 0;

    static void ReadFlyPlanar(out float forward, out float strafe)
    {
        forward = 0;
        strafe = 0;
        if (Held(Controller.Up)) forward += 1;
        if (Held(Controller.Down)) forward -= 1;
        if (Held(Controller.Right)) strafe += 1;
        if (Held(Controller.Left)) strafe -= 1;

        float ax = StickAxis(Controller.LeftX);
        float ay = StickAxis(Controller.LeftY);
        if (Controller.PhysicalConnected)
        {
            ax = AbsMax(ax, StickAxis(Controller.PhysicalLeftX));
            ay = AbsMax(ay, StickAxis(Controller.PhysicalLeftY));
        }

        // SDL left-Y: up is negative → byte < 0x80 after AxisToByte.
        strafe += ax;
        forward -= ay;

        float mag = MathF.Sqrt(forward * forward + strafe * strafe);
        if (mag > 1f)
        {
            forward /= mag;
            strafe /= mag;
        }
    }

    static float StickAxis(byte v)
    {
        int d = v - 0x80;
        if (d is > -24 and < 24) return 0;
        return Math.Clamp(d / 128f, -1f, 1f);
    }

    static float AbsMax(float a, float b) =>
        Math.Abs(a) >= Math.Abs(b) ? a : b;

    /// <summary>
    /// Crash's LifeCount in a gameplay or bonus level (Wumpa is the var before it).
    /// Both must hold a whole count of at most 99, else false (never write a guess).
    /// </summary>
    static bool TryFindActiveLevelLives(Memory.IMemory mem, out uint addr)
    {
        addr = 0;
        if (!TryGetLevelId(out uint id) || !Catalog.Levels.TryGet(id, out var info)
            || info.Kind is not (LevelKind.Gameplay or LevelKind.Bonus))
            return false;

        uint crash = mem.ReadU32(CrashPtrAddr);
        if ((crash & 0xFF000000u) != 0x80000000u) return false;
        uint type = mem.ReadU32(crash);
        if (type is 0 or 2) return false;

        if (!IsWholeCount(mem.ReadU32(crash + ObjLifeCountOff))
            || !IsWholeCount(mem.ReadU32(crash + ObjFruitCountOff)))
            return false;
        addr = crash + ObjLifeCountOff;
        return true;
    }

    // GOOL counters are 24.8 fixed-point: 0..99 whole units.
    static bool IsWholeCount(uint v) => v <= Count99 && v % One == 0;

    public static void Give99LivesOnMap()
    {
        Runtime.Mem?.WriteU32(MapLivesAddr, Count99);
    }

    /// <summary>Reset to 2nd Aku Aku mask on the warp map (GameShark 800618F0 0200).</summary>
    public static void Give2ndMaskOnMap()
    {
        Runtime.Mem?.WriteU32(MapMaskAddr, 2u * One);
    }

    /// <summary>
    /// One-shot 99 Wumpa on the active level (livesAddr − 4). No-op if ambiguous.
    /// </summary>
    public static bool Give99Wumpa()
    {
        var mem = Runtime.Mem;
        if (mem == null) return false;
        if (!TryFindActiveLevelLives(mem, out uint livesAddr)) return false;
        mem.WriteU32(livesAddr - 4, Count99);
        return true;
    }

    /// <summary>
    /// Sets or clears every gem bit. Gem objects read the pools when they spawn
    /// (GemsC Gem_Spawn), so reload the level to see the change.
    /// </summary>
    public static void SetAllGems(bool owned)
    {
        var mem = Runtime.Mem;
        if (mem == null) return;
        SetBits(mem, ItemPool1Addr, GemBits1, owned);
        SetBits(mem, ItemPool2Addr, GemBits2, owned);
        SetBits(mem, SavedItemPool1Addr, GemBits1, owned);
        SetBits(mem, SavedItemPool2Addr, GemBits2, owned);
    }

    static void SetBits(IMemory mem, uint addr, uint bits, bool on)
    {
        uint v = mem.ReadU32(addr);
        mem.WriteU32(addr, on ? v | bits : v & ~bits);
    }

    public static void OpenInstantSaveMenu()
    {
        if (!InstantSaveMenuSupported) return;
        _instantSaveHoldFrames = 8;
        Runtime.Mem?.WriteU16(InstantSaveMenuAddr, 4);
    }

    public static bool TryGetLevelId(out uint levelId)
        => Catalog.Levels.TryReadCurrentId(out levelId);

    /// <summary>True on title / menus / warp map / game over (level kind titleMap).</summary>
    public static bool IsOnTitleMenuMap()
    {
        if (!TryGetLevelId(out uint id)) return true;
        return Catalog.Levels.TryGet(id, out var info)
            ? info.Kind == LevelKind.TitleMap
            : id == 0x19u;
    }
}
