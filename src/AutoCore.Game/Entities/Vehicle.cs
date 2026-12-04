using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;

namespace AutoCore.Game.Entities;

using AutoCore.Database.Char;
using AutoCore.Database.Char.Models;
using AutoCore.Game.CloneBases;
using AutoCore.Game.Combat;
using AutoCore.Game.Constants;
using AutoCore.Game.Diagnostics;
using AutoCore.Game.Inventory;
using AutoCore.Game.Managers;
using AutoCore.Game.Map;
using AutoCore.Game.Npc;
using AutoCore.Game.Packets.Sector;
using AutoCore.Game.Physics.Vehicle;
using AutoCore.Game.Structures;
using AutoCore.Game.TNL.Ghost;
using AutoCore.Utils;
using AutoCore.Utils.Logging;
using AutoCore.Utils.Reliability;

public class Vehicle : SimpleObject
{
    private const bool DEBUG_MSG = false;
    #region Properties
    #region Database Vehicle Data
    private VehicleData DBData { get; set; }
    private string _displayName;

    // NPC vehicles have no DB row (no owning character); fall back to defaults rather than NPE.
    // A display name overrides the row so a spawned ghost can read GHOSTGHOST on the wire
    // without inserting a VehicleData row the character database would save.
    public string Name => _displayName ?? DBData?.Name ?? string.Empty;

    internal void SetDisplayName(string name) => _displayName = name;
    public uint PrimaryColor => DBData?.PrimaryColor ?? 0u;
    public uint SecondaryColor => DBData?.SecondaryColor ?? 0u;
    public byte Trim => DBData?.Trim ?? (byte)0;
    #endregion

    #region NPC path / AI fields (NPC.md)
    public long CoidCurrentPath { get; set; } = -1;
    public int ExtraPathId { get; set; } = -1;
    public float PatrolDistance { get; set; }
    public bool PathReversing { get; set; }
    public bool PathIsRoad { get; set; }

    /// <summary>
    /// Handling prefix ids on this vehicle. The native worker applies them before physics.
    /// Empty when the NPC has none. The field on <see cref="SimpleObject"/> stays protected.
    /// </summary>
    public int[] HandlingPrefixes
    {
        get => Prefixes ?? Array.Empty<int>();
        set => Prefixes = value ?? Array.Empty<int>();
    }
    public int TemplateId { get; set; } = -1;
    public long SpawnOwnerCoid { get; set; } = -1;

    /// <summary>Server-side AI runtime state; null for player vehicles.</summary>
    public NpcAiState NpcAi { get; set; }

    /// <summary>
    /// Per-vehicle Havok physics state (Phase 5). Lazy; only for server-owned NPC vehicles
    /// when the physics tier is enabled. Null for players / until first physics step.
    /// </summary>
    public VehiclePhysicsInstance PhysicsInstance { get; private set; }
    #endregion

    public Armor Armor { get; private set; }
    public PowerPlant PowerPlant { get; private set; }
    public SimpleObject Ornament { get; private set; }
    public SimpleObject RaceItem { get; private set; }
    public Weapon WeaponMelee { get; private set; }
    public Weapon WeaponFront { get; private set; }
    public Weapon WeaponTurret { get; private set; }
    public Weapon WeaponRear { get; private set; }
    public WheelSet WheelSet { get; private set; }
    public Vector3 Velocity { get; private set; }
    public Vector3 AngularVelocity { get; private set; }
    public Vector3 TargetPosition { get; private set; }
    public float Acceleration { get; set; }
    public float Steering { get; set; }
    public float WantedTurretDirection { get; set; }
    public byte Firing { get; set; }
    public VehicleMovedFlags VehicleFlags { get; set; }

    /// <summary>
    /// Float compare epsilon for combat aim wire dirtiness (avoid spam on tiny float noise).
    /// </summary>
    private const float CombatAimWireEpsilon = 1e-4f;

    /// <summary>
    /// Updates <see cref="WantedTurretDirection"/> / <see cref="Firing"/> for observers and dirties
    /// <see cref="GhostObject.PositionMask"/> so <c>GhostVehicle</c> packs both (client +0x15c + fire bits).
    /// Call from NPC combat when aiming or firing; also when clearing fire so remotes stop muzzle FX.
    /// </summary>
    internal void SetCombatWeaponWire(float wantedTurretDirection, byte firing)
    {
        var aim = VehicleTurretAim.NormalizeToTwoPi(wantedTurretDirection);
        var aimChanged = MathF.Abs(WantedTurretDirection - aim) > CombatAimWireEpsilon;
        var fireChanged = Firing != firing;

        WantedTurretDirection = aim;
        Firing = firing;

        if (aimChanged || fireChanged)
            Ghost?.SetMaskBits(GhostObject.PositionMask);
    }
    public InventoryManager Inventory => Owner?.GetAsCharacter()?.Inventory;

    public int CurrentShield { get; private set; }
    public int MaxShield { get; private set; }
    public int ShieldRegenRate { get; private set; }

    /// <summary>Current chassis heat (client vehicle+0x150).</summary>
    public int CurrentHeat { get; private set; }

    /// <summary>Heat capacity from power plant (client vehicle+0x244).</summary>
    public int MaxHeat { get; private set; }

    /// <summary>Cool rate per 3000 ms pool pulse (PP CoolRate + vehicle adjust).</summary>
    public int CoolRate { get; private set; }

    /// <summary>Power regen per 3000 ms pool pulse from power plant.</summary>
    public int PowerRegenRate { get; private set; }

    /// <summary>
    /// Cached RaceItem RaceRegenRate (Tribe Locus). Not applied — vehicle HP does not recharge.
    /// </summary>
    public int HpRegenRate { get; private set; }

    /// <summary>Wall-clock ms accumulated toward the next 3000 ms client pool pulse.</summary>
    internal int PoolTickAccumulatorMs { get; set; }

    /// <summary>Empty-shield debounce counter (client action +0x25).</summary>
    internal int ShieldEmptyDebounce { get; set; }

    /// <summary>Heat-at-max debounce counter (client action +0x24).</summary>
    internal int HeatAtMaxDebounce { get; set; }

    /// <inheritdoc />
    /// Vehicles must scope the ghost before dirtying or SetMaskBits is discarded.
    protected override void DirtyHealthMasks(ulong mask) => EnsureGhostMaskDelivery(mask);

    /// <summary>
    /// Absolute CharacterLevel Health snapshot for the owning client (0x2017), matching /power.
    /// Heat/shield stay on ghost masks only.
    /// </summary>
    protected override void NotifyOwnerHealthHud(bool sendPacket = true)
    {
        if (Owner is Character owner)
            CharacterLevelManager.Instance.SyncOwnedCombatHud(owner, sendPacket);
    }

    /// <summary>
    /// Recompute MaxHP/HP from chassis ArmorAdd + equipped armor ArmorFactor + owner Tech/level/race/class.
    /// Retail: <c>Vehicle_CalcMaxHitPoints</c> @ 0x005002D0 (clonebase MaxHitPoint is almost always 1).
    /// </summary>
    /// <param name="refillCurrent">When true, set current HP to the new maximum (login / equip).</param>
    public void RecalculateMaximumHitPoints(bool refillCurrent = true, bool triggerGhostUpdate = true)
    {
        var chassisArmorAdd = (CloneBaseObject as CloneBaseVehicle)?.VehicleSpecific.ArmorAdd ?? 0;
        short armorFactor = 0;
        if (Armor?.CloneBaseArmor?.ArmorSpecific != null)
            armorFactor = Armor.CloneBaseArmor.ArmorSpecific.ArmorFactor;

        var max = 1;
        if (Owner is Character owner)
        {
            byte race = 0;
            byte classId = 0;
            if (owner.CloneBaseObject is CloneBaseCharacter charCb)
            {
                race = charCb.CharacterSpecific.Race;
                classId = charCb.CharacterSpecific.Class;
            }

            max = VehicleHitPointCalculator.CalculatePlayerMaxHp(
                race,
                classId,
                owner.Level,
                owner.AttributeTech,
                armorFactor,
                chassisArmorAdd);
        }
        else
        {
            // NPC / unowned: keep clonebase stub unless armor adds something usable.
            max = Math.Max(1, GetMaximumHP());
            if (armorFactor > 0 || chassisArmorAdd > 0)
                max = Math.Max(1, armorFactor + chassisArmorAdd);
        }

        var ratio = MaxHP > 0 ? (double)HP / MaxHP : 1.0;
        SetMaximumHP(max, triggerGhostUpdate: false);
        if (refillCurrent)
            SetCurrentHP(max, triggerGhostUpdate: false, notifyOwnerHud: false);
        else
            SetCurrentHP((int)Math.Round(max * ratio), triggerGhostUpdate: false, notifyOwnerHud: false);

        if (triggerGhostUpdate)
        {
            DirtyHealthMasks(GhostObject.HealthMask | GhostObject.HealthMaxMask);
            NotifyOwnerHealthHud();
        }
    }

    /// <summary>
    /// Sets current shield. When <paramref name="triggerGhostUpdate"/> is true, dirties
    /// <see cref="GhostVehicle.ShieldMask"/> for observers and sends owner absolute
    /// <see cref="GameOpcode.MultipleStatUpdate"/> (0x2010 type=1 → client
    /// <c>Vehicle_SetCurrentShield</c>).
    /// </summary>
    public void SetCurrentShield(int shield, bool triggerGhostUpdate = true)
    {
        var newShield = Math.Clamp(shield, 0, Math.Max(MaxShield, 0));
        if (CurrentShield == newShield)
            return;

        CurrentShield = newShield;

        if (triggerGhostUpdate)
            NotifyShieldChanged();
    }

    /// <summary>
    /// Owner HUD + ghost replication after current shield changes.
    /// Retail: ghost ShieldMask (32-bit @ vehicle+0x144) for net objects; absolute
    /// MultipleStatUpdate (0x2010) / StatUpdate (0x20AA) type=1 for reliable owner apply
    /// via <c>FUN_0080B3A0</c> → <c>Vehicle_SetCurrentShield</c>. CharacterLevel has no shield field
    /// (HP/power only).
    /// </summary>
    public void NotifyShieldChanged(bool includeMax = false)
    {
        var mask = GhostVehicle.ShieldMask;
        if (includeMax)
            mask |= GhostVehicle.ShieldMaxMask;
        EnsureGhostMaskDelivery(mask);

        if (Owner is Character owner && owner.OwningConnection != null)
        {
            owner.OwningConnection.SendGamePacket(
                MultipleStatUpdatePacket.ForVehicleShield(ObjectId, CurrentShield));
        }
    }

    /// <summary>
    /// Sets maximum shield, clamps current if needed, and dirties shield ghost masks.
    /// </summary>
    public void SetMaximumShield(int maxShield, bool triggerGhostUpdate = true)
    {
        var newMax = Math.Max(maxShield, 0);

        if (MaxShield == newMax)
        {
            if (CurrentShield > MaxShield)
                SetCurrentShield(MaxShield, triggerGhostUpdate);
            return;
        }

        MaxShield = newMax;
        var oldShield = CurrentShield;
        CurrentShield = Math.Clamp(CurrentShield, 0, MaxShield);

        if (!triggerGhostUpdate)
            return;

        EnsureGhostMaskDelivery(GhostVehicle.ShieldMaxMask);
        if (CurrentShield != oldShield)
            NotifyShieldChanged(includeMax: false);
    }

    /// <summary>
    /// Damage hits shield first, then remaining damage reduces HP.
    /// Returns total applied (shield absorbed + HP lost) for floaters / aggro.
    /// </summary>
    /// <remarks>
    /// Retail client <c>FUN_004f62e0</c> also drains shield before HP when MaxShield &gt; 0.
    /// <c>EMSG_Sector_Damage</c> (0x2023) can apply local HP prediction via
    /// <c>FUN_00812A60</c>; after any hit we push absolute owner Health (CharacterLevel +
    /// HealthMask) so shield-absorbed damage does not leave the HP bar stuck low, and we
    /// re-dirty ShieldMax+Shield so the client race-item shield gauge tracks server state.
    /// </remarks>
    public override int TakeDamage(int damage)
    {
        if (IsInvincible || IsCorpse || damage <= 0)
            return 0;

        // Race item may equip after pools were zeroed; re-seed capacity if needed.
        if (MaxShield <= 0 && RaceItem?.CloneBaseObject != null)
            ApplyRaceItemShieldFromEquipped(startAtFull: true);

        var shieldBefore = CurrentShield;
        var shieldAbsorb = 0;
        if (CurrentShield > 0 && MaxShield > 0)
        {
            shieldAbsorb = Math.Min(damage, CurrentShield);
            // Ghost notify deferred until after full resolution so we can send Max+Current together.
            SetCurrentShield(CurrentShield - shieldAbsorb, triggerGhostUpdate: false);
        }

        var remainder = damage - shieldAbsorb;
        var hpDamage = remainder > 0 ? base.TakeDamage(remainder) : 0;

        if (shieldAbsorb > 0)
        {
            // Ghost max+current for observers; MultipleStatUpdate absolute current for owner HUD.
            NotifyShieldChanged(includeMax: true);
        }

        // Shield-only hits skip SimpleObject.TakeDamage (no CharacterLevel / HealthMask).
        // Client DamagePacket prediction still lowers local HP — push absolute truth.
        if (shieldAbsorb > 0 && hpDamage == 0)
        {
            DirtyHealthMasks(GhostObject.HealthMask);
            NotifyOwnerHealthHud();
        }

        if (shieldAbsorb > 0 || hpDamage > 0)
        {
            if (DEBUG_MSG)
            {
                Logger.WriteLog(LogType.Debug,
                    "TakeDamage: vehicle coid={0} dmg={1} shield {2}->{3}/{4} absorb={5} hpNow={6}/{7} hpDmg={8}",
                    ObjectId.Coid,
                    damage,
                    shieldBefore,
                    CurrentShield,
                    MaxShield,
                    shieldAbsorb,
                    GetCurrentHP(),
                    GetMaximumHP(),
                    hpDamage);
            }
        }

        return shieldAbsorb + hpDamage;
    }

    /// <summary>
    /// Seeds shield capacity from equipped race-item clonebase fields (or zeroes if none).
    /// Also caches HP regen rate from the same RaceItem (Tribe Locus).
    /// </summary>
    public void ApplyRaceItemShieldFromEquipped(bool startAtFull = true)
    {
        if (RaceItem?.CloneBaseObject != null)
        {
            var so = RaceItem.CloneBaseObject.SimpleObjectSpecific;
            MaxShield = Math.Max(0, (int)so.RaceShieldFactor);
            ShieldRegenRate = Math.Max(0, (int)so.RaceShieldRegenerate);
            HpRegenRate = Math.Max(0, (int)so.RaceRegenRate);
            CurrentShield = startAtFull ? MaxShield : Math.Clamp(CurrentShield, 0, MaxShield);
        }
        else
        {
            MaxShield = 0;
            CurrentShield = 0;
            ShieldRegenRate = 0;
            HpRegenRate = 0;
        }

        ShieldEmptyDebounce = 0;
    }

    /// <summary>
    /// Seeds heat capacity / cool rate and character power pool from the equipped power plant.
    /// Client: equip PP → heat via FUN_004f7360; power via FUN_004f74c0 (Theory + class + plant).
    /// </summary>
    public void ApplyPowerPlantCapacities(bool startPowerAtFull = true, bool clearHeat = true)
    {
        var specific = PowerPlant?.CloneBasePowerPlant?.PowerPlantSpecific;
        if (specific != null)
        {
            CoolRate = Math.Max(0, (int)specific.CoolRate);
            PowerRegenRate = Math.Max(0, (int)specific.PowerRegenRate);
        }
        else
        {
            CoolRate = 1; // client FUN_004f3840 default when no PP
            PowerRegenRate = 1;
        }

        // Retail: Vehicle_CalcHeatMaximum (tech + race/class + PP HeatMaximum + HeatMaxAdd).
        RecalculateMaximumHeat(triggerGhostUpdate: false);

        if (clearHeat)
        {
            CurrentHeat = 0;
            HeatAtMaxDebounce = 0;
        }
        else
        {
            CurrentHeat = Math.Clamp(CurrentHeat, 0, GetHeatHardCap());
        }

        RecalculateMaximumPower(startPowerAtFull: startPowerAtFull, triggerGhostUpdate: true);
        EnsureGhostMaskDelivery(GhostVehicle.HeatMask);
    }

    /// <summary>
    /// Recompute max power from owner Theory, class, level, and power plant.
    /// Retail core of <c>CalculateMaximumMana</c> @ 0x4f74c0.
    /// </summary>
    public void RecalculateMaximumPower(bool startPowerAtFull = false, bool triggerGhostUpdate = true)
    {
        if (Owner is not Character owner)
            return;

        var specific = PowerPlant?.CloneBasePowerPlant?.PowerPlantSpecific;
        var ppPower = specific?.PowerMaximum ?? 0;
        byte classId = 0;
        if (owner.CloneBaseObject is CloneBaseCharacter charCb)
            classId = charCb.CharacterSpecific.Class;

        var max = VehiclePowerCalculator.CalculatePlayerMaxPower(
            classId,
            owner.Level,
            owner.AttributeTheory,
            ppPower);
        var maxShort = (short)Math.Clamp(max, 0, short.MaxValue);
        CharacterLevelManager.Instance.SetMaxMana(owner, maxShort, sendPacket: false);
        if (startPowerAtFull)
            CharacterLevelManager.Instance.SetCurrentMana(owner, maxShort, sendPacket: false);
        if (triggerGhostUpdate)
            EnsureGhostMaskDelivery(GhostVehicle.PowerMask);
    }

    /// <summary>
    /// Recompute MaxHeat from power plant, chassis HeatMaxAdd, owner Tech/level/race/class.
    /// Retail: <c>Vehicle_CalcHeatMaximum</c> @ 0x004F7360.
    /// </summary>
    public void RecalculateMaximumHeat(bool triggerGhostUpdate = true)
    {
        var specific = PowerPlant?.CloneBasePowerPlant?.PowerPlantSpecific;
        var ppHeat = specific?.HeatMaximum ?? 0;
        var heatMaxAdd = (CloneBaseObject as CloneBaseVehicle)?.VehicleSpecific.HeatMaxAdd ?? 0;

        int maxHeat;
        if (Owner is Character owner)
        {
            byte race = 0;
            byte classId = 0;
            if (owner.CloneBaseObject is CloneBaseCharacter charCb)
            {
                race = charCb.CharacterSpecific.Race;
                classId = charCb.CharacterSpecific.Class;
            }

            maxHeat = VehicleHeatCalculator.CalculatePlayerMaxHeat(
                race,
                classId,
                owner.Level,
                owner.AttributeTech,
                ppHeat,
                heatMaxAdd);
        }
        else
        {
            // NPC / unowned: power-plant heat only (no Tech term).
            maxHeat = Math.Max(0, ppHeat + heatMaxAdd);
        }

        SetMaximumHeat(maxHeat, triggerGhostUpdate);
    }

    /// <summary>Hard cap is 2× max heat (client FUN_004f7210).</summary>
    public int GetHeatHardCap() => Math.Max(0, MaxHeat * 2);

    /// <summary>
    /// Absolute heat set. Clamps to [0, 2×MaxHeat] (or ≥0 when max is unset) and dirties HeatMask.
    /// </summary>
    public void SetCurrentHeat(int heat, bool triggerGhostUpdate = true)
    {
        var hardCap = GetHeatHardCap();
        var newHeat = hardCap > 0 ? Math.Clamp(heat, 0, hardCap) : Math.Max(0, heat);

        if (CurrentHeat == newHeat)
            return;

        CurrentHeat = newHeat;

        // Client arms the 2-tick hold only when heat equals max (not when already over max).
        if (MaxHeat > 0 && CurrentHeat == MaxHeat)
            HeatAtMaxDebounce = Combat.VehicleCombatPool.EmptyShieldDebounceTicks;

        if (triggerGhostUpdate)
            EnsureGhostMaskDelivery(GhostVehicle.HeatMask);
    }

    public void SetMaximumHeat(int maxHeat, bool triggerGhostUpdate = true)
    {
        MaxHeat = Math.Max(0, maxHeat);
        var hardCap = GetHeatHardCap();
        if (hardCap > 0 && CurrentHeat > hardCap)
            SetCurrentHeat(hardCap, triggerGhostUpdate);
        else if (triggerGhostUpdate)
            EnsureGhostMaskDelivery(GhostVehicle.HeatMask);
    }

    /// <summary>Add (or subtract) heat; used by weapons and the cool tick.</summary>
    public void AddHeat(int delta, bool triggerGhostUpdate = true)
    {
        if (delta == 0)
            return;
        SetCurrentHeat(CurrentHeat + delta, triggerGhostUpdate);
    }

    internal void SetCoolRateForTests(int rate) => CoolRate = Math.Max(0, rate);
    internal void SetPowerRegenRateForTests(int rate) => PowerRegenRate = Math.Max(0, rate);
    internal void SetHpRegenRateForTests(int rate) => HpRegenRate = Math.Max(0, rate);
    internal void SetShieldRegenRateForTests(int rate) => ShieldRegenRate = Math.Max(0, rate);

    // Server-side combat state (very lightweight)
    private long _nextFireAtMsFront;
    private long _nextFireAtMsTurret;
    private long _nextFireAtMsRear;

    // Persistent combat RNG. Per-cycle new Random(nowMs ^ Coid) correlated every slot's first
    // roll within a tick and repeated whole sequences for same-millisecond cycles.
    private Random _combatRng;

    /// <summary>Per-vehicle hit/crit roll source (seeded once, independent across vehicles).</summary>
    internal Random CombatRng => _combatRng ??= new Random(Random.Shared.Next());

    /// <summary>Test seam: deterministic hit/damage rolls (SS-37 ordering tests).</summary>
    internal void SetCombatRngForTests(Random rng) => _combatRng = rng;

    // Retail floating numbers use EMSG_Sector_Damage (0x2023) → combat-event list (game+0xAA8).
    // Broadcast freeform floaters use a different list (game+0xAC0) and do not reliably render.
    // SS-33: keyed per (attacker, victim) TFID pair — attacker-only keying ate the floaters for
    // every OTHER target hit inside the window. SS-39: suppressed amounts accumulate in
    // PendingAmount and fold into the next shipped packet — discarding them hid up to half the
    // real damage at 20 Hz fire ("health drains out of nowhere"). ConcurrentDictionary because
    // this is mutated from both the sector tick and packet-handler paths.
    // SS-47: PendingSinceMs ages the accumulator independently of the send stamp. Pending is only
    // drained by a later packet for the same pair, so without an expiry a suppressed splash hit
    // survived a disconnect / map change and folded onto a fresh hit minutes later (COIDs are
    // stable across a relog), displaying more damage than was applied.
    private readonly record struct CombatThrottleEntry(long LastSentMs, int PendingAmount, long PendingSinceMs);

    /// <summary>How long a suppressed amount may wait for a packet to ride out on (SS-47).</summary>
    private static long CombatPendingExpiryMs(int windowMs) => Math.Max(windowMs, 1) * 10L;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<
        (long AttackerCoid, bool AttackerGlobal, long VictimCoid, bool VictimGlobal), CombatThrottleEntry>
        _lastCombatMsgByAttackerVictimMs = new();

    private const int CombatThrottlePruneThreshold = 4096;

    /// <summary>Test seam: throttle clock (SS-39 deterministic window tests).</summary>
    internal static Func<long> CombatThrottleClock = static () => Environment.TickCount64;

    /// <summary>Clears the damage-packet throttle so tests don't leak state across runs.</summary>
    internal static void ClearCombatThrottleForTests()
    {
        _lastCombatMsgByAttackerVictimMs.Clear();
        CombatThrottleClock = static () => Environment.TickCount64;
    }

    // NPC attackers have no OwningConnection, so a victim-only send is required for the hit to be
    // visible to the player being shot. Deliver to both the attacker's and the victim's connections
    // (deduped), rate-limited by the ATTACKER VEHICLE COID so multiple weapons don't spam floaters.
    internal static void TrySendDamagePacket(
        Character? attacker,
        ClonedObjectBase victim,
        TFID source,
        int actualDamage,
        DamagePacket.DamageEntryFlags flags = default)
    {
        var packet = new DamagePacket { Source = source ?? new TFID() };
        packet.AddHit(victim?.ObjectId ?? new TFID(), actualDamage, flags);
        TrySendDamagePacketMulti(attacker, packet, source, new[] { victim });
    }

    /// <summary>
    /// Multi-hit TacArc / splash packet: one 0x2023 with N entries to attacker ∪ all victims.
    /// Throttled once per attacker vehicle COID (full multi-hit payload still sent together).
    /// </summary>
    internal static void TrySendDamagePacketMulti(
        Character? attacker,
        DamagePacket packet,
        TFID source,
        IReadOnlyList<ClonedObjectBase> victims)
    {
        if (packet == null || packet.Entries.Count == 0)
            return;

        try
        {
            var connections = new HashSet<TNL.TNLConnection>();
            var attackerConn = attacker?.OwningConnection;
            if (attackerConn != null)
                connections.Add(attackerConn);

            if (victims != null)
            {
                foreach (var victim in victims)
                {
                    var victimConn = victim?.GetSuperCharacter(false)?.OwningConnection;
                    if (victimConn != null)
                        connections.Add(victimConn);
                }
            }

            if (connections.Count == 0)
                return;

            var now = CombatThrottleClock();
            var windowMs = Diagnostics.ServerConfig.DamagePacketThrottleMs;
            if (windowMs > 0 && source is { Coid: > 0 })
            {
                // Send if ANY victim pair is outside its window — or contains a killing blow
                // (SS-39: a dead victim's final floater must never be throttled away; also
                // backstops the SS-37 flush-before-death ordering).
                var anyFresh = victims == null || victims.Count == 0;
                if (victims != null)
                {
                    foreach (var victim in victims)
                    {
                        if (victim?.ObjectId == null)
                            continue;
                        var pair = (source.Coid, source.Global, victim.ObjectId.Coid, victim.ObjectId.Global);
                        if (!_lastCombatMsgByAttackerVictimMs.TryGetValue(pair, out var entry)
                            || now - entry.LastSentMs >= windowMs
                            || victim.GetCurrentHP() <= 0)
                        {
                            anyFresh = true;
                        }
                    }
                }

                if (!anyFresh)
                {
                    // SS-39: suppressed, not discarded — accumulate each entry's amount so the
                    // next shipped packet for the pair displays the true total.
                    var expiryMs = CombatPendingExpiryMs(windowMs);
                    foreach (var hit in packet.Entries)
                    {
                        if (hit.Target == null)
                            continue;
                        var pair = (source.Coid, source.Global, hit.Target.Coid, hit.Target.Global);
                        var amount = (int)hit.Amount;
                        _lastCombatMsgByAttackerVictimMs.AddOrUpdate(
                            pair,
                            _ => new CombatThrottleEntry(now, amount, now),
                            (_, entry) =>
                            {
                                // SS-47: a pending amount older than the expiry belongs to a
                                // finished fight — start a fresh accumulation instead of adding
                                // to it, so nothing carries across a disconnect or map change.
                                var stale = entry.PendingAmount != 0
                                    && now - entry.PendingSinceMs >= expiryMs;
                                var carried = stale ? 0 : entry.PendingAmount;
                                return entry with
                                {
                                    PendingAmount = Math.Clamp(
                                        carried + amount,
                                        DamagePacket.MinDisplayAmount,
                                        DamagePacket.MaxDisplayAmount),
                                    PendingSinceMs = carried == 0 ? now : entry.PendingSinceMs,
                                };
                            });
                    }

                    return;
                }

                // Shipping: fold any pending suppressed damage into the matching entries, then
                // stamp every pair's window and zero its pending. SS-47: the fold is atomic — the
                // read-modify-write below used to be able to lose a concurrent accumulation.
                var foldExpiryMs = CombatPendingExpiryMs(windowMs);
                foreach (var hit in packet.Entries)
                {
                    if (hit.Target == null)
                        continue;
                    var pair = (source.Coid, source.Global, hit.Target.Coid, hit.Target.Global);
                    var folded = 0;
                    _lastCombatMsgByAttackerVictimMs.AddOrUpdate(
                        pair,
                        _ => new CombatThrottleEntry(now, 0, 0),
                        (_, entry) =>
                        {
                            if (entry.PendingAmount != 0 && now - entry.PendingSinceMs < foldExpiryMs)
                                folded = entry.PendingAmount;
                            else if (entry.PendingAmount != 0)
                            {
                                Logger.WriteLog(LogType.Debug,
                                    "Combat floater: dropped {0} stale pending damage for attacker={1} victim={2} (SS-47)",
                                    entry.PendingAmount, pair.Item1, pair.Item3);
                            }

                            return new CombatThrottleEntry(now, 0, 0);
                        });

                    if (folded != 0)
                    {
                        hit.Amount = (short)Math.Clamp(
                            hit.Amount + folded,
                            DamagePacket.MinDisplayAmount,
                            DamagePacket.MaxDisplayAmount);
                    }
                }

                // Bounded state: prune stale pairs so a long-lived sector cannot grow unboundedly.
                if (_lastCombatMsgByAttackerVictimMs.Count > CombatThrottlePruneThreshold)
                {
                    foreach (var kvp in _lastCombatMsgByAttackerVictimMs)
                    {
                        if (now - kvp.Value.LastSentMs < CombatPendingExpiryMs(windowMs))
                            continue;

                        // SS-47: evicting a pair that still owes a floater loses that damage from
                        // the display. It is already past its expiry, but say so rather than
                        // silently reintroducing "health drains out of nowhere".
                        if (kvp.Value.PendingAmount != 0)
                        {
                            Logger.WriteLog(LogType.Debug,
                                "Combat floater: pruned {0} unsent pending damage for attacker={1} victim={2} (SS-47)",
                                kvp.Value.PendingAmount, kvp.Key.AttackerCoid, kvp.Key.VictimCoid);
                        }

                        _lastCombatMsgByAttackerVictimMs.TryRemove(kvp.Key, out _);
                    }
                }
            }

            // SS-24: isolate per connection. One bad connection used to abort the send for every
            // other player in scope, and the outer catch then hid that it had happened at all.
            Guard.ForEach(
                connections,
                "combat packet send",
                conn => conn.SendGamePacket(packet, skipOpcode: true),
                describe: DescribeConnection,
                onError: (_, ex) => NoteCombatSendFailure(ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Never let combat networking break the fire loop — but never hide it either.
            NoteCombatSendFailure(ex);
        }
    }

    private static string DescribeConnection(TNL.TNLConnection connection)
    {
        try
        {
            return $"coid={connection?.GetPlayerCOID()}";
        }
        catch (Exception ex)
        {
            return $"<describe failed: {ex.GetType().Name}>";
        }
    }

    private static long _combatSendFailures;
    private static long _lastCombatSendWarnMs;

    /// <summary>Combat packet sends that failed since process start.</summary>
    internal static long CombatSendFailureCount => Interlocked.Read(ref _combatSendFailures);

    /// <summary>Test seam: clears combat-send failure tracking.</summary>
    internal static void ResetCombatSendFailureTrackingForTests()
    {
        Interlocked.Exchange(ref _combatSendFailures, 0);
        Interlocked.Exchange(ref _lastCombatSendWarnMs, 0);
    }

    /// <summary>
    /// Records a failed combat send.
    /// <para>
    /// SS-24: this path used to be a bare <c>catch</c> with no logging, so "my shots don't
    /// register" reports arrived with zero server-side evidence. Firing is a hot path, so the
    /// warning is throttled and carries the accumulated count rather than logging per shot.
    /// </para>
    /// </summary>
    private static void NoteCombatSendFailure(Exception ex)
    {
        var total = Interlocked.Increment(ref _combatSendFailures);
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastCombatSendWarnMs);

        if (last != 0 && now - last < CombatSendWarnIntervalMs)
            return;

        Interlocked.Exchange(ref _lastCombatSendWarnMs, now);

        Logger.WriteException(
            LogType.Warning,
            $"combat packet send (total failures since start: {total}; further failures suppressed for {CombatSendWarnIntervalMs}ms)",
            ex);
    }

    private const int CombatSendWarnIntervalMs = 5000;
    #endregion

    public Vehicle()
        : base(GraphicsObjectType.GraphicsPhysics)
    {
    }

    public override Vehicle GetAsVehicle() => this;

    /// <summary>
    /// Minimum speed (linear or angular, units/s or rad/s) that arms network pose extrapolation.
    /// Matches <see cref="GhostVehicle.IsMovingForPoseStream"/> epsilon family.
    /// </summary>
    internal const float NetworkPoseMotionEpsilon = 0.05f;

    /// <summary>
    /// Dead-reckons this vehicle's pose for one sector tick so TNL keep-dirty rebroadcasts
    /// an <b>advancing</b> pose between C2S <c>VehicleMoved</c> packets. Without this, remotes
    /// hard-snap (client <c>FUN_0053EEC0</c> full-physics path) to the same frozen server pose
    /// every send period and fight local Havok — the choppy remote-player look.
    /// Preserves last C2S throttle/steer. Safe before ghost exists. Returns true when pose moved.
    /// </summary>
    /// <param name="dt">Seconds since last tick; must be in (0, 1).</param>
    public bool AdvanceNetworkPose(float dt)
    {
        if (dt <= 0f || dt >= 1f)
            return false;

        if (IsCorpse)
            return false;

        var v = Velocity;
        var w = AngularVelocity;
        var speedSq = (v.X * v.X) + (v.Y * v.Y) + (v.Z * v.Z);
        var angSq = (w.X * w.X) + (w.Y * w.Y) + (w.Z * w.Z);
        var eps = NetworkPoseMotionEpsilon;
        if (speedSq <= eps * eps && angSq <= eps * eps)
            return false;

        if (speedSq > eps * eps)
        {
            Position = new Vector3(
                Position.X + (v.X * dt),
                Position.Y + (v.Y * dt),
                Position.Z + (v.Z * dt));
        }

        // Integrate yaw about world Y from angular velocity (C2S typically fills Y only).
        // Compose a yaw delta so pitch/roll from the last C2S pose are preserved.
        if (MathF.Abs(w.Y) > eps)
        {
            var half = w.Y * dt * 0.5f;
            var yawDelta = new Quaternion(0f, MathF.Sin(half), 0f, MathF.Cos(half));
            Rotation = MultiplyQuaternion(yawDelta, Rotation);
        }

        Ghost?.SetMaskBits(GhostObject.PositionMask);
        return true;
    }

    private static Quaternion MultiplyQuaternion(Quaternion a, Quaternion b)
    {
        return new Quaternion(
            (a.W * b.X) + (a.X * b.W) + (a.Y * b.Z) - (a.Z * b.Y),
            (a.W * b.Y) - (a.X * b.Z) + (a.Y * b.W) + (a.Z * b.X),
            (a.W * b.Z) + (a.X * b.Y) - (a.Y * b.X) + (a.Z * b.W),
            (a.W * b.W) - (a.X * b.X) - (a.Y * b.Y) - (a.Z * b.Z));
    }

    /// <summary>
    /// Applies a server-authoritative pose/velocity update (NPC movement tick) and marks the
    /// ghost's PositionMask dirty so it reaches observers on the next update. Safe to call
    /// before the ghost exists.
    /// When <paramref name="dt"/> &gt; 0, fills angular velocity / steering / acceleration from
    /// the previous pose so client interpolation is less steppy (movement smoothness M2).
    /// </summary>
    public void ApplyServerMove(Vector3 position, Quaternion rotation, Vector3 velocity, float dt = 0f)
        => ApplyServerMove(position, rotation, velocity, dt, driveThrottle: null, driveSteering: null, sharpTurn: null, angularVelocity: null);

    /// <summary>
    /// Server pose update with optional explicit drive axes (client <c>MoveToTarget3DPoint</c> /
    /// ghost +0x614/+0x618/+0x61c). When drive inputs are provided, they override dYaw-derived
    /// steering so wheels turn even when pose already faces the path.
    /// </summary>
    public void ApplyServerMove(
        Vector3 position,
        Quaternion rotation,
        Vector3 velocity,
        float dt,
        float? driveThrottle,
        float? driveSteering,
        byte? sharpTurn)
        => ApplyServerMove(position, rotation, velocity, dt, driveThrottle, driveSteering, sharpTurn, angularVelocity: null);

    /// <summary>
    /// Server pose update with optional sim angular velocity (physics tier).
    /// When <paramref name="angularVelocity"/> is set, it is used instead of quat-delta estimate.
    /// </summary>
    public void ApplyServerMove(
        Vector3 position,
        Quaternion rotation,
        Vector3 velocity,
        float dt,
        float? driveThrottle,
        float? driveSteering,
        byte? sharpTurn,
        Vector3? angularVelocity)
    {
        if (dt > 0f && dt < 1f)
        {
            var prevYaw = YawFromQuaternion(Rotation);
            var nextYaw = YawFromQuaternion(rotation);
            var dYaw = NormalizeRadians(nextYaw - prevYaw);
            // Full angular velocity (pitch/roll too) so client soft-buffer integrate keeps slope tilt
            // between packs (FUN_0053eb90 uses angVel × dt on the rotation buffer).
            AngularVelocity = angularVelocity ?? EstimateAngularVelocity(Rotation, rotation, dt);

            if (driveSteering.HasValue)
                Steering = Math.Clamp(driveSteering.Value, -1f, 1f);
            else
                Steering = Math.Clamp(dYaw / (MathF.PI * 0.5f * Math.Max(dt, 1e-3f)), -1f, 1f);

            var prevSpeed = MathF.Sqrt((Velocity.X * Velocity.X) + (Velocity.Y * Velocity.Y) + (Velocity.Z * Velocity.Z));
            var nextSpeed = MathF.Sqrt((velocity.X * velocity.X) + (velocity.Y * velocity.Y) + (velocity.Z * velocity.Z));
            if (driveThrottle.HasValue)
                Acceleration = Math.Clamp(driveThrottle.Value, -1f, 1f);
            else
                Acceleration = ResolvePathThrottle(prevSpeed, nextSpeed, MathF.Abs(dYaw) / Math.Max(dt, 1e-3f));
        }
        else
        {
            // Prefer sim angVel when supplied even if dt is out of the estimate window.
            if (angularVelocity.HasValue)
                AngularVelocity = angularVelocity.Value;
            else
                AngularVelocity = default;
        }

        if (driveThrottle.HasValue)
            Acceleration = Math.Clamp(driveThrottle.Value, -1f, 1f);
        if (driveSteering.HasValue)
            Steering = Math.Clamp(driveSteering.Value, -1f, 1f);

        // Phase 6: sharp/handbrake-assist → VehicleFlags.Handbreak → ghost byte #2 bit0 →
        // client vehicle+0x61c (calcWheelTorque rear cut + PushDriveAxes). Must not confuse
        // with Firing (ghost byte #1). Only touch the bit when the mover supplies a value.
        if (sharpTurn.HasValue)
            ApplySharpTurnToVehicleFlags(sharpTurn.Value);

        // Discontinuous external teleport: drop stale sim so next physics Apply recreates + ReGrounds.
        // Continuous streaming (path ticks) keeps the instance. Controller recovery publish keeps it
        // when the body is already at the new pose (dual-check inside MaybeClear...).
        MaybeClearPhysicsOnDiscontinuousMove(position);

        Position = position;
        Rotation = rotation;
        Velocity = velocity;

        if (!ShouldSuppressPatrolPoseGhost())
            Ghost?.SetMaskBits(GhostObject.PositionMask);
    }

    /// <summary>
    /// Maps AI/physics sharp byte to <see cref="VehicleMovedFlags.Handbreak"/> for ghost pack.
    /// Non-zero → set bit; zero → clear bit (path NPCs must not stick handbrake on).
    /// </summary>
    internal void ApplySharpTurnToVehicleFlags(byte sharpTurn)
    {
        if (sharpTurn != 0)
            VehicleFlags |= VehicleMovedFlags.Handbreak;
        else
            VehicleFlags &= ~VehicleMovedFlags.Handbreak;
    }

    /// <summary>
    /// Lazy-create <see cref="PhysicsInstance"/> from CBID / clonebase. Returns null if no
    /// vehicle data can be resolved (fail closed on the ticker — never throw).
    /// </summary>
    public VehiclePhysicsInstance GetOrCreatePhysicsInstance()
    {
        if (PhysicsInstance != null)
            return PhysicsInstance;

        var cbid = CBID;
        HkVehicleData data = null;
        if (cbid > 0 && HkVehicleDataCache.TryGet(cbid, out var cached))
            data = cached;
        else if (CloneBaseObject is CloneBaseVehicle cv)
        {
            // Cache miss: inject SimpleObjectSpecific.Mass (rlMass) — same source as WAD cache build.
            data = HkVehicleDataCache.GetOrCompute(
                cbid > 0 ? cbid : 0,
                cv.VehicleSpecific,
                ServerConfig.Gravity,
                mass: cv.SimpleObjectSpecific.Mass);
        }

        if (data == null)
            return null;

        PhysicsInstance = new VehiclePhysicsInstance(data);
        SyncPhysicsInstanceFromEntity();
        return PhysicsInstance;
    }

    /// <summary>
    /// Squared-distance threshold (world units) beyond which a pose write is treated as a
    /// discontinuous teleport and drops <see cref="PhysicsInstance"/>. Matches path-divergence
    /// scale (<c>NpcVehiclePhysicsController.ResyncDriftThreshold</c> default 8).
    /// Continuous streaming ApplyServerMove deltas stay well under this.
    /// </summary>
    public const float PhysicsDiscontinuityDistance = 8f;

    /// <summary>Drop sim state (despawn / teleport / death). Next physics step recreates.</summary>
    public void ClearPhysicsInstance() => PhysicsInstance = null;

    /// <summary>
    /// Direct discontinuous reposition (respawn / map transfer / script teleport). Clears
    /// stale physics when the jump exceeds <see cref="PhysicsDiscontinuityDistance"/>, then
    /// writes <see cref="ClonedObjectBase.Position"/>. Prefer this over assigning Position
    /// when the vehicle may own a <see cref="PhysicsInstance"/>.
    /// </summary>
    public void SetPosition(Vector3 position)
    {
        MaybeClearPhysicsOnDiscontinuousMove(position);
        Position = position;
    }

    /// <summary>
    /// Clears <see cref="PhysicsInstance"/> when both the entity pose and the sim body are
    /// discontinuous from <paramref name="newPosition"/> (true external teleport). Keeps the
    /// instance when the body is already at the new pose (controller recovery publish) or when
    /// the entity move is continuous streaming.
    /// </summary>
    internal void MaybeClearPhysicsOnDiscontinuousMove(Vector3 newPosition)
    {
        if (PhysicsInstance == null)
            return;

        if (!IsPhysicsDiscontinuous(Position, newPosition))
            return;

        var body = PhysicsInstance.Body;
        var bodyPos = new Vector3(body.PosX, body.PosY, body.PosZ);
        if (!IsPhysicsDiscontinuous(bodyPos, newPosition))
            return;

        ClearPhysicsInstance();
    }

    /// <summary>True when |from − to| exceeds <see cref="PhysicsDiscontinuityDistance"/>.</summary>
    internal static bool IsPhysicsDiscontinuous(Vector3 from, Vector3 to)
    {
        float dx = from.X - to.X;
        float dy = from.Y - to.Y;
        float dz = from.Z - to.Z;
        float thr = PhysicsDiscontinuityDistance;
        return (dx * dx) + (dy * dy) + (dz * dz) > thr * thr;
    }

    /// <summary>Copy entity pose/velocity into the physics body (spawn / resync).</summary>
    public void SyncPhysicsInstanceFromEntity()
    {
        if (PhysicsInstance == null)
            return;
        var r = Rotation;
        PhysicsInstance.SetPose(Position.X, Position.Y, Position.Z, r.X, r.Y, r.Z, r.W);
        PhysicsInstance.Body.LinVelX = Velocity.X;
        PhysicsInstance.Body.LinVelY = Velocity.Y;
        PhysicsInstance.Body.LinVelZ = Velocity.Z;
        PhysicsInstance.Body.AngVelX = AngularVelocity.X;
        PhysicsInstance.Body.AngVelY = AngularVelocity.Y;
        PhysicsInstance.Body.AngVelZ = AngularVelocity.Z;
    }

    /// <summary>
    /// Approximate world angular velocity from two chassis orientations (rad/s).
    /// Used so pitch/roll tilt is carried in the ghost soft-buffer path between pose packs.
    /// </summary>
    internal static Vector3 EstimateAngularVelocity(Quaternion from, Quaternion to, float dt)
    {
        dt = Math.Max(dt, 1e-4f);
        // qDelta = to * conjugate(from)
        var conjX = -from.X;
        var conjY = -from.Y;
        var conjZ = -from.Z;
        var conjW = from.W;
        var dx = (to.W * conjX) + (to.X * conjW) + (to.Y * conjZ) - (to.Z * conjY);
        var dy = (to.W * conjY) - (to.X * conjZ) + (to.Y * conjW) + (to.Z * conjX);
        var dz = (to.W * conjZ) + (to.X * conjY) - (to.Y * conjX) + (to.Z * conjW);
        var dw = (to.W * conjW) - (to.X * conjX) - (to.Y * conjY) - (to.Z * conjZ);

        // Prefer shortest path
        if (dw < 0f)
        {
            dx = -dx;
            dy = -dy;
            dz = -dz;
            dw = -dw;
        }

        var sinHalf = MathF.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
        if (sinHalf < 1e-6f)
            return default;

        var angle = 2f * MathF.Atan2(sinHalf, dw);
        var inv = angle / (sinHalf * dt);
        return new Vector3(dx * inv, dy * inv, dz * inv);
    }

    /// <summary>
    /// Throttle for network pose: accelerate hard, cruise mid, ease off when braking/turning.
    /// Client Havok needs non-zero throttle while moving (see docs/nullWheels.md M2).
    /// </summary>
    internal static float ResolvePathThrottle(float prevSpeed, float nextSpeed, float absYawRate)
    {
        const float movingEps = 0.05f;
        if (nextSpeed <= movingEps)
            return 0f;

        var delta = nextSpeed - prevSpeed;
        // Hard turn: lift off slightly so the client does not fight the pose with full thr.
        var turnEase = absYawRate > 1.2f ? 0.55f : 1f;

        if (delta > 0.35f)
            return Math.Clamp(1f * turnEase, 0f, 1f);
        if (delta < -0.35f)
            return Math.Clamp(0.25f * turnEase, 0f, 1f); // coast/brake — avoid reverse thr
        return Math.Clamp(0.85f * turnEase, 0f, 1f); // cruise
    }

    /// <summary>
    /// True when continuous pose ghosting should be withheld so the retail client can drive
    /// the vehicle along its assigned path at frame rate (see
    /// <see cref="GhostVehicle.EnableClientSidePathVisual"/>).
    /// </summary>
    internal bool ShouldSuppressPatrolPoseGhost()
    {
        if (!GhostVehicle.EnableClientSidePathVisual)
            return false;
        if (CoidCurrentPath <= 0)
            return false;
        // Only suppress genuine idle patrol; engage/combat still need authoritative pose.
        return NpcAi == null || NpcAi.CombatState == HBAICombatState.IdlePatrol;
    }

    private static float YawFromQuaternion(Quaternion q)
    {
        // Yaw about Y from standard unit quaternion (XZ plane heading).
        var siny = 2f * ((q.W * q.Y) + (q.X * q.Z));
        var cosy = 1f - (2f * ((q.Y * q.Y) + (q.X * q.X)));
        return MathF.Atan2(siny, cosy);
    }

    private static float NormalizeRadians(float a)
    {
        while (a > MathF.PI)
            a -= MathF.PI * 2f;
        while (a < -MathF.PI)
            a += MathF.PI * 2f;
        return a;
    }

    /// <summary>
    /// Applies a wad.xml <c>tVehicleTemplate.intBaseHP</c> override at spawn time. No-op for
    /// non-positive values so callers can pass a template field unconditionally.
    /// </summary>
    internal void ApplyTemplateBaseHp(int baseHp)
    {
        if (baseHp <= 0)
            return;

        HP = MaxHP = baseHp;
    }

    public bool TryFindEquippedItem(long coid, out VehicleEquipmentSlot slot, out SimpleObject item)
    {
        if (TryMatchEquippedItem(Armor, VehicleEquipmentSlot.Armor, coid, out slot, out item) ||
            TryMatchEquippedItem(PowerPlant, VehicleEquipmentSlot.PowerPlant, coid, out slot, out item) ||
            TryMatchEquippedItem(Ornament, VehicleEquipmentSlot.Ornament, coid, out slot, out item) ||
            TryMatchEquippedItem(RaceItem, VehicleEquipmentSlot.RaceItem, coid, out slot, out item) ||
            TryMatchEquippedItem(WeaponMelee, VehicleEquipmentSlot.WeaponMelee, coid, out slot, out item) ||
            TryMatchEquippedItem(WeaponFront, VehicleEquipmentSlot.WeaponFront, coid, out slot, out item) ||
            TryMatchEquippedItem(WeaponTurret, VehicleEquipmentSlot.WeaponTurret, coid, out slot, out item) ||
            TryMatchEquippedItem(WeaponRear, VehicleEquipmentSlot.WeaponRear, coid, out slot, out item) ||
            TryMatchEquippedItem(WheelSet, VehicleEquipmentSlot.WheelSet, coid, out slot, out item))
        {
            return true;
        }

        slot = default;
        item = null;
        return false;
    }

    public bool TryFindEquippedItem(long coid, int cbid, out VehicleEquipmentSlot slot, out SimpleObject item)
    {
        if (coid > 0 && TryFindEquippedItem(coid, out slot, out item))
            return true;

        if (cbid > 0 && TryFindEquippedItemByCbid(cbid, out slot, out item))
            return true;

        slot = default;
        item = null;
        return false;
    }

    public bool TryUnequipItem(long coid, out VehicleEquipmentSlot slot, out SimpleObject item)
    {
        if (!TryFindEquippedItem(coid, out slot, out item))
            return false;

        return ClearEquipmentSlot(slot);
    }

    /// <summary>
    /// Equips <paramref name="item"/> into <paramref name="slot"/>, replacing any occupant.
    /// Returns the previous occupant (if any) so callers can move it to cargo.
    /// Rejects C# type mismatches and wrong clonebase / weapon hardpoint (logs loudly).
    /// </summary>
    public bool TryEquipItem(VehicleEquipmentSlot slot, SimpleObject item, out SimpleObject previousItem)
    {
        previousItem = null;
        if (item == null)
            return false;

        if (!IsCompatibleWithEquipmentSlot(slot, item, out var rejectReason))
        {
            Logger.WriteLog(LogType.Error,
                "TryEquipItem BLOCKED: slot={0} itemCoid={1} itemCbid={2} itemType={3} cloneType={4} reason={5}",
                slot,
                item.ObjectId.Coid,
                item.CBID,
                item.GetType().Name,
                item.CloneBaseObject?.GetType().Name ?? "null",
                rejectReason);
            return false;
        }

        previousItem = GetEquippedItem(slot);
        if (!AssignEquipmentSlot(slot, item))
        {
            previousItem = null;
            Logger.WriteLog(LogType.Error,
                "TryEquipItem BLOCKED: AssignEquipmentSlot failed slot={0} itemCoid={1} itemCbid={2} itemType={3}",
                slot, item.ObjectId.Coid, item.CBID, item.GetType().Name);
            return false;
        }

        return true;
    }

    /// <summary>
    /// True when <paramref name="item"/> may occupy <paramref name="slot"/> (runtime type + clonebase).
    /// Clonebase null is allowed (unit tests / pre-load); wrong clonebase type is not.
    /// Hardpoint Flags still apply: front-only weapons cannot occupy the turret slot.
    /// </summary>
    public static bool IsCompatibleWithEquipmentSlot(
        VehicleEquipmentSlot slot,
        SimpleObject item,
        out string rejectReason)
    {
        rejectReason = null;
        if (item == null)
        {
            rejectReason = "item is null";
            return false;
        }

        // global:: types: this class has properties named Armor/PowerPlant/WheelSet/Weapon*.
        // Clonebase match uses Type enum (not only as-cast) so typed WAD rows and test fakes both work;
        // wrong Type (e.g. Item on a Weapon entity) is blocked.
        switch (slot)
        {
            case VehicleEquipmentSlot.Armor:
                if (item is not global::AutoCore.Game.Entities.Armor)
                {
                    rejectReason = "runtime type is not Armor";
                    return false;
                }
                return CloneBaseTypeMatchesSlot(item, CloneBaseObjectType.Armor, out rejectReason);

            case VehicleEquipmentSlot.PowerPlant:
                if (item is not global::AutoCore.Game.Entities.PowerPlant)
                {
                    rejectReason = "runtime type is not PowerPlant";
                    return false;
                }
                return CloneBaseTypeMatchesSlot(item, CloneBaseObjectType.PowerPlant, out rejectReason);

            case VehicleEquipmentSlot.WheelSet:
                if (item is not global::AutoCore.Game.Entities.WheelSet)
                {
                    rejectReason = "runtime type is not WheelSet";
                    return false;
                }
                return CloneBaseTypeMatchesSlot(item, CloneBaseObjectType.WheelSet, out rejectReason);

            case VehicleEquipmentSlot.WeaponMelee:
            case VehicleEquipmentSlot.WeaponFront:
            case VehicleEquipmentSlot.WeaponTurret:
            case VehicleEquipmentSlot.WeaponRear:
                if (item is not global::AutoCore.Game.Entities.Weapon weapon)
                {
                    rejectReason = "runtime type is not Weapon";
                    return false;
                }
                if (!CloneBaseTypeMatchesSlot(weapon, CloneBaseObjectType.Weapon, out rejectReason))
                    return false;
                if (weapon.CloneBaseWeapon != null
                    && !WeaponCloneMatchesHardpoint(slot, weapon.CloneBaseWeapon, out rejectReason))
                {
                    return false;
                }
                return true;

            case VehicleEquipmentSlot.Ornament:
            case VehicleEquipmentSlot.RaceItem:
                // SimpleObject / Item subtype hardpoints — any non-null graphics object is accepted.
                return true;

            default:
                rejectReason = "unknown equipment slot";
                return false;
        }
    }

    private static bool CloneBaseTypeMatchesSlot(
        SimpleObject item,
        CloneBaseObjectType expected,
        out string rejectReason)
    {
        rejectReason = null;
        if (item.CloneBaseObject == null)
            return true; // unit tests / pre-load

        if (item.CloneBaseObject.Type == expected)
            return true;

        rejectReason =
            $"clonebase Type={item.CloneBaseObject.Type} (cbid={item.CBID}) does not match slot expected {expected}";
        return false;
    }

    /// <summary>
    /// Hardpoint flags from client equip helpers (0x02 front, 0x10 turret, 0x04 rear).
    /// SubType 9 is a cargo <em>auto-resolve</em> hint for melee (VehicleEquipmentSlotResolver),
    /// not a requirement for explicit template/player equip into the melee slot — retail templates
    /// often put ordinary weapons (SubType 0, Flags 0) on WeaponMelee (e.g. CBID 14070 / Template 884).
    /// Flags==0 means unspecified — allow the requested ranged hardpoint.
    /// </summary>
    private static bool WeaponCloneMatchesHardpoint(
        VehicleEquipmentSlot slot,
        CloneBaseWeapon weapon,
        out string rejectReason)
    {
        rejectReason = null;
        var subType = weapon.WeaponSpecific.SubType;
        var flags = weapon.WeaponSpecific.Flags;

        // Explicit equip to melee: any weapon clonebase is valid.
        if (slot == VehicleEquipmentSlot.WeaponMelee)
            return true;

        // Melee-only subtype should not sit on front/turret/rear when flags are absent.
        if (subType == 9 && flags == 0)
        {
            rejectReason = "melee SubType 9 cannot equip on ranged hardpoint";
            return false;
        }

        if (flags == 0)
            return true;

        var ok = slot switch
        {
            VehicleEquipmentSlot.WeaponFront => (flags & VehicleEquipmentSlotResolver.WeaponFlagFront) != 0,
            VehicleEquipmentSlot.WeaponTurret => (flags & VehicleEquipmentSlotResolver.WeaponFlagTurret) != 0,
            VehicleEquipmentSlot.WeaponRear => (flags & VehicleEquipmentSlotResolver.WeaponFlagRear) != 0,
            _ => false,
        };
        if (ok)
            return true;

        rejectReason = $"weapon Flags=0x{flags:X2} SubType={subType} does not match slot {slot}";
        return false;
    }

    public SimpleObject GetEquippedItem(VehicleEquipmentSlot slot)
    {
        return slot switch
        {
            VehicleEquipmentSlot.Armor => Armor,
            VehicleEquipmentSlot.PowerPlant => PowerPlant,
            VehicleEquipmentSlot.Ornament => Ornament,
            VehicleEquipmentSlot.RaceItem => RaceItem,
            VehicleEquipmentSlot.WeaponMelee => WeaponMelee,
            VehicleEquipmentSlot.WeaponFront => WeaponFront,
            VehicleEquipmentSlot.WeaponTurret => WeaponTurret,
            VehicleEquipmentSlot.WeaponRear => WeaponRear,
            VehicleEquipmentSlot.WheelSet => WheelSet,
            _ => null
        };
    }

    public VehicleEquipmentSnapshot CreateEquipmentSnapshot()
    {
        return new VehicleEquipmentSnapshot(
            Ornament?.ObjectId.Coid ?? DBData?.Ornament ?? 0,
            RaceItem?.ObjectId.Coid ?? DBData?.RaceItem ?? 0,
            PowerPlant?.ObjectId.Coid ?? DBData?.PowerPlant ?? 0,
            WheelSet?.ObjectId.Coid ?? DBData?.Wheelset ?? 0,
            Armor?.ObjectId.Coid ?? DBData?.Armor ?? 0,
            WeaponMelee?.ObjectId.Coid ?? DBData?.MeleeWeapon ?? 0,
            WeaponFront?.ObjectId.Coid ?? DBData?.Front ?? 0,
            WeaponTurret?.ObjectId.Coid ?? DBData?.Turret ?? 0,
            WeaponRear?.ObjectId.Coid ?? DBData?.Rear ?? 0);
    }

    private bool ClearEquipmentSlot(VehicleEquipmentSlot slot)
    {
        switch (slot)
        {
            case VehicleEquipmentSlot.Armor:
                Armor = null;
                if (DBData != null) DBData.Armor = 0;
                RecalculateMaximumHitPoints(refillCurrent: false, triggerGhostUpdate: true);
                EnsureGhostMaskDelivery(GhostVehicle.ChangeArmor);
                return true;

            case VehicleEquipmentSlot.PowerPlant:
                PowerPlant = null;
                if (DBData != null) DBData.PowerPlant = 0;
                ApplyPowerPlantCapacities(startPowerAtFull: false, clearHeat: false);
                return true;

            case VehicleEquipmentSlot.Ornament:
                Ornament = null;
                if (DBData != null) DBData.Ornament = 0;
                EnsureGhostMaskDelivery(GhostVehicle.OrnamentMask);
                return true;

            case VehicleEquipmentSlot.RaceItem:
                RaceItem = null;
                if (DBData != null) DBData.RaceItem = 0;
                ApplyRaceItemShieldFromEquipped(startAtFull: false);
                EnsureGhostMaskDelivery(GhostVehicle.ShieldMaxMask | GhostVehicle.ShieldMask);
                return true;

            case VehicleEquipmentSlot.WeaponMelee:
                WeaponMelee = null;
                if (DBData != null) DBData.MeleeWeapon = 0;
                EnsureGhostMaskDelivery(GhostVehicle.MeleeWeaponMask);
                return true;

            case VehicleEquipmentSlot.WeaponFront:
                WeaponFront = null;
                if (DBData != null) DBData.Front = 0;
                EnsureGhostMaskDelivery(GhostVehicle.FrontWeaponMask);
                return true;

            case VehicleEquipmentSlot.WeaponTurret:
                WeaponTurret = null;
                if (DBData != null) DBData.Turret = 0;
                EnsureGhostMaskDelivery(GhostVehicle.TurretWeaponMask);
                return true;

            case VehicleEquipmentSlot.WeaponRear:
                WeaponRear = null;
                if (DBData != null) DBData.Rear = 0;
                EnsureGhostMaskDelivery(GhostVehicle.RearWeaponMask);
                return true;

            case VehicleEquipmentSlot.WheelSet:
                WheelSet = null;
                if (DBData != null) DBData.Wheelset = 0;
                EnsureGhostMaskDelivery(GhostVehicle.WheelSetMask);
                return true;

            default:
                return false;
        }
    }

    private bool AssignEquipmentSlot(VehicleEquipmentSlot slot, SimpleObject item)
    {
        var coid = item.ObjectId.Coid;
        switch (slot)
        {
            case VehicleEquipmentSlot.Armor:
                if (item is not Armor armor)
                    return false;
                Armor = armor;
                if (DBData != null) DBData.Armor = coid;
                RecalculateMaximumHitPoints(refillCurrent: false, triggerGhostUpdate: true);
                EnsureGhostMaskDelivery(GhostVehicle.ChangeArmor);
                return true;

            case VehicleEquipmentSlot.PowerPlant:
                if (item is not PowerPlant powerPlant)
                    return false;
                PowerPlant = powerPlant;
                if (DBData != null) DBData.PowerPlant = coid;
                ApplyPowerPlantCapacities(startPowerAtFull: true, clearHeat: true);
                return true;

            case VehicleEquipmentSlot.Ornament:
                Ornament = item;
                if (DBData != null) DBData.Ornament = coid;
                EnsureGhostMaskDelivery(GhostVehicle.OrnamentMask);
                return true;

            case VehicleEquipmentSlot.RaceItem:
                RaceItem = item;
                if (DBData != null) DBData.RaceItem = coid;
                ApplyRaceItemShieldFromEquipped(startAtFull: true);
                EnsureGhostMaskDelivery(GhostVehicle.ShieldMaxMask | GhostVehicle.ShieldMask);
                return true;

            case VehicleEquipmentSlot.WeaponMelee:
                if (item is not Weapon melee)
                    return false;
                WeaponMelee = melee;
                if (DBData != null) DBData.MeleeWeapon = coid;
                EnsureGhostMaskDelivery(GhostVehicle.MeleeWeaponMask);
                return true;

            case VehicleEquipmentSlot.WeaponFront:
                if (item is not Weapon front)
                    return false;
                WeaponFront = front;
                if (DBData != null) DBData.Front = coid;
                EnsureGhostMaskDelivery(GhostVehicle.FrontWeaponMask);
                return true;

            case VehicleEquipmentSlot.WeaponTurret:
                if (item is not Weapon turret)
                    return false;
                WeaponTurret = turret;
                if (DBData != null) DBData.Turret = coid;
                EnsureGhostMaskDelivery(GhostVehicle.TurretWeaponMask);
                return true;

            case VehicleEquipmentSlot.WeaponRear:
                if (item is not Weapon rear)
                    return false;
                WeaponRear = rear;
                if (DBData != null) DBData.Rear = coid;
                EnsureGhostMaskDelivery(GhostVehicle.RearWeaponMask);
                return true;

            case VehicleEquipmentSlot.WheelSet:
                if (item is not WheelSet wheelSet)
                    return false;
                WheelSet = wheelSet;
                if (DBData != null) DBData.Wheelset = coid;
                EnsureGhostMaskDelivery(GhostVehicle.WheelSetMask);
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Marks a ghost mask dirty only after ensuring this vehicle ghost has a connection
    /// GhostInfo ref. Without that ref, SetMaskBits is collapsed and discarded.
    /// </summary>
    public void EnsureGhostMaskDelivery(ulong mask)
    {
        if (Ghost == null)
            CreateGhost();

        if (Owner?.GetAsCharacter()?.OwningConnection is TNL.TNLConnection connection && Ghost != null)
        {
            if (Ghost.GetFirstObjectRef() == null)
                connection.ObjectLocalScopeAlways(Ghost);
            else
                connection.ObjectInScope(Ghost);
        }

        Ghost?.SetMaskBits(mask);
    }

    private static bool TryMatchEquippedItem(
        SimpleObject equippedItem,
        VehicleEquipmentSlot candidateSlot,
        long coid,
        out VehicleEquipmentSlot slot,
        out SimpleObject item)
    {
        if (equippedItem?.ObjectId.Coid == coid)
        {
            slot = candidateSlot;
            item = equippedItem;
            return true;
        }

        slot = default;
        item = null;
        return false;
    }

    private bool TryFindEquippedItemByCbid(int cbid, out VehicleEquipmentSlot slot, out SimpleObject item)
    {
        foreach (var (candidateSlot, equippedItem) in EnumerateEquippedItems())
        {
            if (equippedItem?.CBID == cbid)
            {
                slot = candidateSlot;
                item = equippedItem;
                return true;
            }
        }

        slot = default;
        item = null;
        return false;
    }

    public IEnumerable<(VehicleEquipmentSlot Slot, SimpleObject Item)> EnumerateEquippedItems()
    {
        yield return (VehicleEquipmentSlot.Armor, Armor);
        yield return (VehicleEquipmentSlot.PowerPlant, PowerPlant);
        yield return (VehicleEquipmentSlot.Ornament, Ornament);
        yield return (VehicleEquipmentSlot.RaceItem, RaceItem);
        yield return (VehicleEquipmentSlot.WeaponMelee, WeaponMelee);
        yield return (VehicleEquipmentSlot.WeaponFront, WeaponFront);
        yield return (VehicleEquipmentSlot.WeaponTurret, WeaponTurret);
        yield return (VehicleEquipmentSlot.WeaponRear, WeaponRear);
        yield return (VehicleEquipmentSlot.WheelSet, WheelSet);
    }

    [ExcludeFromCodeCoverage]
    public override bool LoadFromDB(CharContext context, long coid, bool isInCharacterSelection = false)
    {
        SetCoid(coid, true);

        DBData = context.Vehicles.Include(v => v.SimpleObjectBase).FirstOrDefault(v => v.Coid == coid);

        if (DBData == null)
            return false;

        // SS-31 residual: same identity overwrite as Character — refuse vehicle rows whose
        // simple_object was clobbered to item/weapon/etc. before CreateVehicle hits the wire.
        if (DBData.SimpleObjectBase == null)
        {
            AutoCore.Utils.Logger.WriteLog(AutoCore.Utils.LogType.Error,
                "Vehicle.LoadFromDB: coid={0} has no simple_object row — skipping (SS-31)",
                coid);
            return false;
        }

        if (DBData.SimpleObjectBase.Type != 0
            && DBData.SimpleObjectBase.Type != (byte)CloneBaseObjectType.Vehicle)
        {
            AutoCore.Utils.Logger.WriteLog(AutoCore.Utils.LogType.Error,
                "Vehicle.LoadFromDB: coid={0} simple_object.Type={1} cbid={2} (expected Vehicle={3}) — " +
                "skipping corrupt identity (SS-31; client would AV at 0x0080A62A)",
                coid, DBData.SimpleObjectBase.Type, DBData.SimpleObjectBase.CBID,
                (byte)CloneBaseObjectType.Vehicle);
            return false;
        }

        if (DBData.SimpleObjectBase.CBID <= 0)
        {
            AutoCore.Utils.Logger.WriteLog(AutoCore.Utils.LogType.Error,
                "Vehicle.LoadFromDB: coid={0} cbid={1} — skipping (SS-31 placeholder/corrupt identity)",
                coid, DBData.SimpleObjectBase.CBID);
            return false;
        }

        LoadCloneBase(DBData.SimpleObjectBase.CBID);

        if (Type != CloneBaseObjectType.Vehicle)
        {
            AutoCore.Utils.Logger.WriteLog(AutoCore.Utils.LogType.Error,
                "Vehicle.LoadFromDB: coid={0} cbid={1} resolved to clonebase kind={2} (expected Vehicle) — " +
                "skipping corrupt identity (SS-31)",
                coid, DBData.SimpleObjectBase.CBID, Type);
            return false;
        }

        Position = new(DBData.PositionX, DBData.PositionY, DBData.PositionZ);
        Rotation = new(DBData.RotationX, DBData.RotationY, DBData.RotationZ, DBData.RotationW);
        HP = MaxHP = CloneBaseObject.SimpleObjectSpecific.MaxHitPoint;

        WheelSet = new WheelSet();
        if (!WheelSet.LoadFromDB(context, DBData.Wheelset))
        {
            return false;
        }

        if (DBData.MeleeWeapon != 0)
        {
            WeaponMelee = new Weapon();
            if (!WeaponMelee.LoadFromDB(context, DBData.MeleeWeapon))
            {
                return false;
            }
        }

        if (DBData.Front != 0)
        {
            WeaponFront = new Weapon();
            if (!WeaponFront.LoadFromDB(context, DBData.Front))
            {
                return false;
            }
        }

        if (DBData.Turret != 0)
        {
            WeaponTurret = new Weapon();
            if (!WeaponTurret.LoadFromDB(context, DBData.Turret))
            {
                return false;
            }
        }

        if (DBData.Rear != 0)
        {
            WeaponRear = new Weapon();
            if (!WeaponRear.LoadFromDB(context, DBData.Rear))
            {
                return false;
            }
        }

        // Skip loading other unnecessary stuff from the DB, if we are displaying this Vehicle in the character selection
        // TODO: or maybe just load/send everything always and no such workarounds are needed?
        if (isInCharacterSelection)
            return true;

        if (DBData.Armor != 0)
        {
            Armor = new Armor();
            if (!Armor.LoadFromDB(context, DBData.Armor))
            {
                return false;
            }
        }

        if (DBData.Ornament != 0)
        {
            Ornament = new SimpleObject(GraphicsObjectType.Graphics);
            if (!Ornament.LoadFromDB(context, DBData.Ornament))
            {
                return false;
            }
        }

        if (DBData.RaceItem != 0)
        {
            RaceItem = new SimpleObject(GraphicsObjectType.Graphics);
            if (!RaceItem.LoadFromDB(context, DBData.RaceItem))
            {
                return false;
            }
        }

        // Shield from equipped shielding (RaceItem) RaceShieldFactor, or 0.
        ApplyRaceItemShieldFromEquipped(startAtFull: true);

        if (DBData.PowerPlant != 0)
        {
            PowerPlant = new PowerPlant();
            if (!PowerPlant.LoadFromDB(context, DBData.PowerPlant))
            {
                return false;
            }
        }

        // Heat/power capacity from PP (owner Character may be attached later at sector enter).
        ApplyPowerPlantCapacities(startPowerAtFull: true, clearHeat: true);

        // Chassis MaxHitPoint is almost always 1 in WAD; real max needs owner + armor.
        // Owner is set by Character.LoadCurrentVehicle before LoadFromDB.
        if (Owner is Character)
            RecalculateMaximumHitPoints(refillCurrent: true, triggerGhostUpdate: false);

        return true;
    }

    [ExcludeFromCodeCoverage]
    public override void CreateGhost()
    {
        if (Ghost != null)
            return;

        Ghost = new GhostVehicle();
        Ghost.SetParent(this);
        FlushPendingGhostMasks();
    }

    /// <summary>
    /// Ensures a clonebase DefaultWheelset is equipped before CreateVehicle serialization.
    /// Path A client capture: nested wheel CBID must be &gt; 0 or SetWheelset never runs and +0x258 stays null.
    /// </summary>
    /// <returns>True when <see cref="WheelSet"/> is present with CBID &gt; 0 after the call.</returns>
    public bool EnsureDefaultWheelSetForWire()
    {
        if (WheelSet != null && WheelSet.CBID > 0)
            return true;

        var defaultWheelsetCbid = (CloneBaseObject as CloneBaseVehicle)?.VehicleSpecific.DefaultWheelset ?? 0;
        if (defaultWheelsetCbid <= 0)
        {
            Logger.WriteLog(LogType.Error,
                "EnsureDefaultWheelSetForWire: vehicle coid={0} cbid={1} has no DefaultWheelset",
                ObjectId?.Coid ?? 0, CBID);
            return false;
        }

        var wheelSet = new WheelSet();
        // Nested TFID must use map-NPC identity space (client ResolveObjectTarget before GiveItemByCbid).
        if (Map != null)
        {
            var counter = Map.LocalCoidCounter;
            var id = MapNpcIdentity.AllocateCoid(ref counter);
            Map.LocalCoidCounter = counter;
            wheelSet.SetCoid(id.Coid, id.Global);
        }
        else
        {
            wheelSet.SetCoid(MapNpcIdentity.CoidBase + Math.Abs(ObjectId?.Coid ?? CBID), true);
        }

        try
        {
            wheelSet.LoadCloneBase(defaultWheelsetCbid);
            wheelSet.SetupCBFields();
        }
        catch (Exception ex)
        {
            Logger.WriteLog(LogType.Error,
                "EnsureDefaultWheelSetForWire: failed LoadCloneBase wheelsetCbid={0} for vehicle cbid={1}: {2}",
                defaultWheelsetCbid, CBID, ex.Message);
            return false;
        }

        if (!TryEquipItem(VehicleEquipmentSlot.WheelSet, wheelSet, out _))
        {
            Logger.WriteLog(LogType.Error,
                "EnsureDefaultWheelSetForWire: equip failed vehicle cbid={0} wheelsetCbid={1}",
                CBID, defaultWheelsetCbid);
            return false;
        }

        return WheelSet != null && WheelSet.CBID > 0;
    }

    [ExcludeFromCodeCoverage]
    public override void WriteToPacket(CreateSimpleObjectPacket packet)
    {
        base.WriteToPacket(packet);

        if (packet is CreateVehiclePacket vehiclePacket)
        {
            // Last-chance equip so foreign CreateVehicle never wires nested wheel CBID 0 / empty when clonebase has a default.
            EnsureDefaultWheelSetForWire();

            // The client links driverCreature+0x250 = vehicle (and the vehicle-side owner ptr)
            // ONLY from this field: Vehicle_applyCreatePacket resolves +0xd8 → Creature::SetVehicle
            // (004c49d0). The ghost CurrentOwner block is parsed but ignored on the bind-only path
            // because CreateVehicle pre-creates the object. Owner 0 → target-frame HP text never
            // renders for NPC vehicles (blank cur/max, 2026-07-11 live).
            vehiclePacket.CoidCurrentOwner = DBData?.CharacterCoid ?? Owner?.ObjectId.Coid ?? 0;
            // CreateVehiclePacket.CoidSpawnOwner is a 32-bit field; map-NPC COIDs are high 64-bit.
            // Ghost carries spawn-owner separately (20-bit). Keep create payload at -1 for now.
            vehiclePacket.CoidSpawnOwner = -1;

            for (var i = 0; i < 8; ++i)
                vehiclePacket.Tricks[i] = -1;

            vehiclePacket.PrimaryColor = PrimaryColor;
            vehiclePacket.SecondaryColor = SecondaryColor;
            var vehicleSpecific = (CloneBaseObject as CloneBaseVehicle)?.VehicleSpecific;
            vehiclePacket.ArmorAdd = vehicleSpecific?.ArmorAdd ?? 0;
            vehiclePacket.PowerMaxAdd = vehicleSpecific?.PowerMaxAdd ?? 0;
            vehiclePacket.HeatMaxAdd = vehicleSpecific?.HeatMaxAdd ?? 0;
            vehiclePacket.CooldownAdd = vehicleSpecific?.CooldownAdd ?? 0;
            InventoryPacketFactory.ConfigureVehicleCargo(vehiclePacket, Inventory);
            vehiclePacket.MaxWeightWeaponFront = 0.0f;
            vehiclePacket.MaxWeightWeaponTurret = 0.0f;
            vehiclePacket.MaxWeightWeaponRear = 0.0f;
            vehiclePacket.MaxWeightArmor = 0.0f;
            vehiclePacket.MaxWeightPowerPlant = 0.0f;
            vehiclePacket.SpeedAdd = 1.0f;
            vehiclePacket.BrakesMaxTorqueFrontMultiplier = 1.0f;
            vehiclePacket.BrakesMaxTorqueRearAdjustMultiplier = 1.0f;
            vehiclePacket.SteeringMaxAngleMultiplier = 1.0f;
            vehiclePacket.SteeringFullSpeedLimitMultiplier = 1.0f;
            vehiclePacket.AVDNormalSpinDampeningMultiplier = 1.0f;
            vehiclePacket.AVDCollisionSpinDampeningMultiplier = 1.0f;
            vehiclePacket.KMTravelled = 0.0f;
            vehiclePacket.IsTrailer = false;
            vehiclePacket.IsInventory = false;
            // Active field vehicles without a wheelset arm client Havok without +0x258 → AV 0x004F5566.
            // NOTE: Do NOT force IsActive=false for NPCs — live test 2026-07-11 froze all NPC motion.
            var hasWheelset = WheelSet != null && WheelSet.CBID > 0;
            vehiclePacket.IsActive = hasWheelset
                && Map != null
                && !Map.MapData.ContinentObject.IsTown;
            if (!hasWheelset && Map != null && !Map.MapData.ContinentObject.IsTown)
            {
                Logger.WriteLog(LogType.Error,
                    "CreateVehicle: forcing IsActive=false; missing wheelset coid={0} vehicleCbid={1}",
                    ObjectId?.Coid ?? 0, CBID);
            }

            vehiclePacket.Trim = Trim;

            if (Ornament != null)
            {
                vehiclePacket.CreateOrnament = new CreateSimpleObjectPacket();
                Ornament.WriteToPacket(vehiclePacket.CreateOrnament);
            }

            if (RaceItem != null)
            {
                vehiclePacket.CreateRaceItem = new CreateSimpleObjectPacket();
                RaceItem.WriteToPacket(vehiclePacket.CreateRaceItem);
            }

            if (PowerPlant != null)
            {
                vehiclePacket.CreatePowerPlant = new CreatePowerPlantPacket();
                PowerPlant.WriteToPacket(vehiclePacket.CreatePowerPlant);
            }

            if (WheelSet != null && WheelSet.CBID > 0)
            {
                vehiclePacket.CreateWheelSet = new CreateWheelSetPacket();
                WheelSet.WriteToPacket(vehiclePacket.CreateWheelSet);
                // Client GiveItemByCbid(0) fails and never SetWheelset; empty path must stay CBID=-1.
                if (vehiclePacket.CreateWheelSet.CBID <= 0)
                {
                    Logger.WriteLog(LogType.Error,
                        "CreateVehicle: nested wheel CBID became {0} after WriteToPacket for vehicle cbid={1}; forcing empty nested",
                        vehiclePacket.CreateWheelSet.CBID, CBID);
                    vehiclePacket.CreateWheelSet = null;
                }
            }
            else if (WheelSet != null)
            {
                Logger.WriteLog(LogType.Error,
                    "CreateVehicle: WheelSet present but CBID={0} for vehicle cbid={1}; emitting empty nested wheelset",
                    WheelSet.CBID, CBID);
            }

            if (Armor != null)
            {
                vehiclePacket.CreateArmor = new CreateArmorPacket();
                Armor.WriteToPacket(vehiclePacket.CreateArmor);
            }

            // Skip non-weapon clonebases (WriteToPacket logs + ignores); empty nest = CBID -1 on wire.
            if (WeaponMelee?.CloneBaseWeapon != null)
            {
                vehiclePacket.CreateWeaponMelee = new CreateWeaponPacket();
                WeaponMelee.WriteToPacket(vehiclePacket.CreateWeaponMelee);
            }

            if (WeaponFront?.CloneBaseWeapon != null)
            {
                vehiclePacket.CreateWeapons[0] = new CreateWeaponPacket();
                WeaponFront.WriteToPacket(vehiclePacket.CreateWeapons[0]);
            }

            if (WeaponTurret?.CloneBaseWeapon != null)
            {
                vehiclePacket.CreateWeapons[1] = new CreateWeaponPacket();
                WeaponTurret.WriteToPacket(vehiclePacket.CreateWeapons[1]);
            }

            if (WeaponRear?.CloneBaseWeapon != null)
            {
                vehiclePacket.CreateWeapons[2] = new CreateWeaponPacket();
                WeaponRear.WriteToPacket(vehiclePacket.CreateWeapons[2]);
            }

            vehiclePacket.CurrentPathId = (int)CoidCurrentPath;
            vehiclePacket.ExtraPathId = ExtraPathId;
            vehiclePacket.PatrolDistance = PatrolDistance;
            vehiclePacket.PathReversing = PathReversing;
            vehiclePacket.PathIsRoad = PathIsRoad;
            vehiclePacket.TemplateId = TemplateId;
            vehiclePacket.MurdererCoid = -1L;
            vehiclePacket.WeaponsCBID[0] = WeaponFront?.CBID ?? -1;
            vehiclePacket.WeaponsCBID[1] = WeaponTurret?.CBID ?? -1;
            vehiclePacket.WeaponsCBID[2] = WeaponRear?.CBID ?? -1;
            vehiclePacket.Name = Name;
        }
    }

    [ExcludeFromCodeCoverage]
    public void EnterMap(SectorMap map, Vector3? position = null)
    {
        Position = position.Value;
        Rotation = Quaternion.Default;

        DBData.PositionX = Position.X;
        DBData.PositionY = Position.Y;
        DBData.PositionZ = Position.Z;
        DBData.RotationX = Rotation.X;
        DBData.RotationY = Rotation.Y;
        DBData.RotationZ = Rotation.Z;
        DBData.RotationW = Rotation.W;
    }

    /// <summary>
    /// Writes pose into attached <see cref="VehicleData"/>. No DB I/O.
    /// </summary>
    public void CaptureWorldStateToDb(Vector3 position, Quaternion rotation)
    {
        if (DBData == null)
            return;

        DBData.PositionX = position.X;
        DBData.PositionY = position.Y;
        DBData.PositionZ = position.Z;
        DBData.RotationX = rotation.X;
        DBData.RotationY = rotation.Y;
        DBData.RotationZ = rotation.Z;
        DBData.RotationW = rotation.W;
    }

    /// <summary>
    /// Captures live HP/shield/power/heat into a snapshot and attached <see cref="VehicleData"/>.
    /// No DB I/O — caller persists via world-state save.
    /// </summary>
    public VehicleCombatStateSnapshot CaptureCombatState(Character owner)
    {
        var power = owner != null
            ? (int)CharacterLevelManager.Instance.GetCurrentMana(owner.ObjectId.Coid)
            : -1;

        var snap = new VehicleCombatStateSnapshot(
            GetCurrentHP(),
            CurrentShield,
            power,
            CurrentHeat);

        if (DBData != null)
        {
            DBData.CurrentHP = snap.CurrentHP;
            DBData.CurrentShield = snap.CurrentShield;
            DBData.CurrentPower = snap.CurrentPower;
            DBData.CurrentHeat = snap.CurrentHeat;
        }

        return snap;
    }

    /// <summary>
    /// Applies combat-pool currents after maxes have been recalculated (login).
    /// Values of <c>-1</c> leave the current (typically full) pools unchanged.
    /// </summary>
    public void ApplyCombatState(VehicleCombatStateSnapshot state, Character owner)
    {
        if (state.CurrentHP >= 0)
            SetCurrentHP(state.CurrentHP, triggerGhostUpdate: false, notifyOwnerHud: false);

        if (state.CurrentShield >= 0)
            SetCurrentShield(state.CurrentShield, triggerGhostUpdate: false);

        if (state.CurrentHeat >= 0)
            SetCurrentHeat(state.CurrentHeat, triggerGhostUpdate: false);

        if (state.CurrentPower >= 0 && owner != null)
        {
            var power = (short)Math.Clamp(state.CurrentPower, 0, short.MaxValue);
            CharacterLevelManager.Instance.SetCurrentMana(owner, power, sendPacket: false);
        }
    }

    /// <summary>
    /// Restores combat pools from attached <see cref="VehicleData"/> after max recalculation.
    /// </summary>
    public void RestoreCombatStateFromDb(Character owner)
    {
        if (DBData == null)
            return;

        ApplyCombatState(
            new VehicleCombatStateSnapshot(
                DBData.CurrentHP,
                DBData.CurrentShield,
                DBData.CurrentPower,
                DBData.CurrentHeat),
            owner);
    }

    internal void AttachTestDataForTests(string name = "TestVehicle")
    {
        DBData = new VehicleData
        {
            Coid = ObjectId.Coid,
            Name = name
        };
    }

    internal void SetDbCombatStateForTests(int currentHP, int currentShield, int currentPower, int currentHeat)
    {
        if (DBData == null)
            AttachTestDataForTests();

        DBData.CurrentHP = currentHP;
        DBData.CurrentShield = currentShield;
        DBData.CurrentPower = currentPower;
        DBData.CurrentHeat = currentHeat;
    }

    internal float GetDbPositionXForTests() => DBData?.PositionX ?? float.NaN;
    internal float GetDbPositionZForTests() => DBData?.PositionZ ?? float.NaN;
    internal float GetDbRotationYForTests() => DBData?.RotationY ?? float.NaN;
    internal float GetDbRotationWForTests() => DBData?.RotationW ?? float.NaN;
    internal int GetDbCurrentHPForTests() => DBData?.CurrentHP ?? -1;
    internal int GetDbCurrentShieldForTests() => DBData?.CurrentShield ?? -1;
    internal int GetDbCurrentPowerForTests() => DBData?.CurrentPower ?? -1;
    internal int GetDbCurrentHeatForTests() => DBData?.CurrentHeat ?? -1;

    /// <summary>Test hook: stamps angular velocity without going through ApplyServerMove.</summary>
    internal void SetAngularVelocityForTests(Vector3 angularVelocity) => AngularVelocity = angularVelocity;

    /// <summary>Test hook: stamps linear velocity without going through ApplyServerMove.</summary>
    internal void SetVelocityForTests(Vector3 velocity) => Velocity = velocity;

    /// <summary>Retail boost writes the rigid-body linear velocity and the pose the client packs.</summary>
    public void SetLinearVelocity(Vector3 velocity)
    {
        Velocity = velocity;
        if (PhysicsInstance == null)
            return;
        PhysicsInstance.Body.LinVelX = velocity.X;
        PhysicsInstance.Body.LinVelY = velocity.Y;
        PhysicsInstance.Body.LinVelZ = velocity.Z;
    }

    [ExcludeFromCodeCoverage]
    public void HandleMovement(VehicleMovedPacket packet)
    {
        if (packet.ObjectId != ObjectId)
            throw new Exception("WTF? Someone else moves me?");

        // Snapshot before apply — ram uses position delta when packet velocity is near-zero.
        var previousPosition = Position;

        // Update position (even if ghost is not ready — exploration must still track travel).
        Position = packet.Location;
        Rotation = packet.Rotation;
        Velocity = packet.Velocity;
        AngularVelocity = packet.AngularVelocity;
        TargetPosition = packet.TargetPosition;
        Acceleration = packet.Acceleration;
        Steering = packet.Steering;
        WantedTurretDirection = packet.TurretDirection;
        VehicleFlags = packet.VehicleFlags;
        Firing = packet.Firing;

        ExplorationManager.Instance.OnVehicleMoved(this);

        // Server-side ram: client DoVehicleCollision is LOCAL ONLY (no C2S collision packet).
        // Must run even when Ghost is null so props die + loot while ghosting is not ready.
        Combat.VehicleMapPropRam.Process(this, previousPosition);

        if (Ghost == null)
            return;

        Ghost.SetMaskBits(GhostObject.PositionMask);

        // Update target - check map first (for local NPCs/creatures), then ObjectManager (for global objects)
        if (Target != null)
        {
            if (packet.Target.Coid == -1)
            {
                Target = null;

                Ghost.SetMaskBits(GhostObject.TargetMask);
            }
            else if (packet.Target != Target.ObjectId)
            {
                // TFID-exact hard-target latch — COID-only lookups bind the wrong entity when a
                // global player COID collides with an authored local map COID (SS-31).
                Target = Combat.CombatTargetResolver.Resolve(Map, packet.Target);

                Ghost.SetMaskBits(GhostObject.TargetMask);
            }
        }
        else if (packet.Target.Coid != -1)
        {
            Target = Combat.CombatTargetResolver.Resolve(Map, packet.Target);

            Ghost.SetMaskBits(GhostObject.TargetMask);
        }

        ProcessCombatIfFiring();
    }

    // Called from both movement packets AND the server tick, so holding fire works even if VehicleMoved packets are sparse.
    // Hard Target is OPTIONAL — TacArc soft acquisition handles cone fire (client multi-slot model).
    [ExcludeFromCodeCoverage]
    public void ProcessCombatIfFiring()
    {
        if (Ghost == null)
            return;

        if (Firing > 0)
            ProcessCombatInternal();
    }

    /// <summary>
    /// Multi-slot TacArc combat: fire every armed slot into its own cone; accumulate multi-hit 0x2023.
    /// Client anchors: SetWeaponsFiring @0x5021d0, FindDistanceToTarget @0x4e9aa0, OnFire @0x56e000.
    /// </summary>
    [ExcludeFromCodeCoverage]
    private void ProcessCombatInternal()
    {
        if (Firing <= 0)
            return;

        // Overheat lock: client FUN_0056aca0 blocks fire while heat >= max (all slots).
        if (MaxHeat > 0 && CurrentHeat >= MaxHeat)
            return;

        var nowMs = Environment.TickCount64;
        var attackerLevel = Owner?.GetAsCreature()?.GetLevel() ?? 1;
        var attackerChar = Owner?.GetAsCharacter();
        var combat = attackerChar?.AttributeCombat ?? (short)1;
        var theory = attackerChar?.AttributeTheory ?? (short)1;
        var atkPerception = attackerChar?.AttributePerception ?? (short)1;
        var attackerClass = -1;
        if (attackerChar?.CloneBaseObject is CloneBaseCharacter atkCb)
            attackerClass = atkCb.CharacterSpecific.Class;

        var vehicleYaw = TacArcGeometry.YawFromQuaternion(Rotation.X, Rotation.Y, Rotation.Z, Rotation.W);
        var ownerCoid = Owner?.ObjectId.Coid;
        // Client hostility uses owner-chain faction (vfunc+0x298 / GetIDFaction), not chassis Faction.
        // NPC vehicles often share a chassis clonebase faction with the player while the driver is hostile.
        var shooterFaction = GetIDFaction();
        var candidates = BuildFireCandidates();
        // Hard lock must address a vehicle/foot NPC, never a player Character body.
        var hardLock = Target is Character hardChar && hardChar.CurrentVehicle != null
            ? hardChar.CurrentVehicle
            : Target;
        var hardEligible = hardLock is { IsCorpse: false, IsInvincible: false }
            && IsWeaponCombatantTarget(hardLock);
        var hardCoid = hardEligible ? hardLock.ObjectId.Coid : (long?)null;
        var hardGlobal = hardEligible && hardLock.ObjectId.Global;

        var packet = new DamagePacket { Source = ObjectId };
        var victimsHit = new List<ClonedObjectBase>();
        var rng = CombatRng;

        // Independent slots: front / turret / rear (not exclusive if/else-if).
        TryFireSlot(0x01, WeaponFront, vehicleYaw + 0f, includeHardTarget: false, ref _nextFireAtMsFront);
        TryFireSlot(0x02, WeaponTurret, vehicleYaw + WantedTurretDirection, includeHardTarget: true, ref _nextFireAtMsTurret);
        TryFireSlot(0x04, WeaponRear, vehicleYaw + MathF.PI, includeHardTarget: false, ref _nextFireAtMsRear);

        if (packet.Entries.Count > 0)
            TrySendDamagePacketMulti(attackerChar, packet, ObjectId, victimsHit);

        // SS-37: deaths drain AFTER the damage flush so the removal packet never precedes the
        // killing blow's floater on the ordered stream. IsCorpse dedupes repeated victims.
        // SS-46: isolate each death — OnDeath runs authored work (loot, mission credit, spawn
        // trigger events, SetMap). One throwing victim must not strand the rest of the volley's
        // dead at 0 HP with IsCorpse false: such an entity is never re-acquired (candidates need
        // HP > 0), never re-killable (TakeDamage returns 0 at 0 HP) and never respawns.
        Guard.ForEach(
            victimsHit,
            "SS-37 volley death drain",
            victim =>
            {
                if (victim.GetCurrentHP() <= 0 && !victim.IsCorpse)
                    victim.OnDeath(DeathType.Violent);
            },
            describe: victim => $"coid={victim?.ObjectId?.Coid}");

        void TryFireSlot(byte bit, Weapon weapon, float aimYaw, bool includeHardTarget, ref long lastFireMs)
        {
            if ((Firing & bit) == 0 || weapon?.CloneBaseWeapon == null)
                return;

            // Re-check heat BEFORE the schedule advance: earlier slots may have added heat this
            // tick, and a heat block must not consume a scheduled shot.
            if (MaxHeat > 0 && CurrentHeat >= MaxHeat)
                return;

            var weaponSpec = weapon.CloneBaseWeapon.WeaponSpecific;
            var cooldownMs = weaponSpec.RechargeTime > 0 ? weaponSpec.RechargeTime : 500;
            // Schedule-based refire: the 50 ms tick is a latency floor, not a rate error.
            if (!Combat.WeaponRefireSchedule.TryFire(ref lastFireMs, nowMs, cooldownMs))
                return;

            if (weaponSpec.Heat > 0)
                AddHeat(weaponSpec.Heat);

            var aim = TacArcGeometry.AimFromYaw(aimYaw);
            var hits = WeaponFireTargetAcquisition.Acquire(
                Position,
                aim,
                shooterFaction,
                ObjectId.Coid,
                ownerCoid,
                weaponSpec,
                candidates,
                hardCoid,
                includeHardTarget,
                hardTargetGlobal: hardGlobal,
                shooterGlobal: ObjectId.Global,
                ownerGlobal: Owner?.ObjectId.Global ?? false);

            if (hits.Count == 0)
                return;

            Vector3? primaryPos = hits[0].Position;
            var alreadyHit = new HashSet<(long Coid, bool Global)>();

            for (var i = 0; i < hits.Count; i++)
            {
                var hit = hits[i];
                if (!TryResolveTarget(new TFID(hit.Coid, hit.Global), out var tgt))
                    continue;

                var isSpray = i > 0;
                var falloffDist = isSpray && primaryPos.HasValue
                    ? primaryPos.Value.Dist(hit.Position)
                    : 0f;
                ApplyWeaponHit(tgt, weaponSpec, attackerLevel, attackerClass, combat, theory, atkPerception,
                    attackerChar, rng, isSpray, falloffDist, packet, victimsHit);
                alreadyHit.Add((hit.Coid, hit.Global));
            }

            // Explosion splash (omnidirectional around primary impact).
            if (weaponSpec.ExplosionRadius > 0f && primaryPos.HasValue)
            {
                var splash = WeaponFireTargetAcquisition.AcquireExplosion(
                    primaryPos.Value,
                    weaponSpec.ExplosionRadius,
                    shooterFaction, // SS-36/RC2: owner-chain faction, never chassis Faction (−1 for players)
                    ObjectId.Coid,
                    ownerCoid,
                    candidates,
                    alreadyHit,
                    shooterGlobal: ObjectId.Global,
                    ownerGlobal: Owner?.ObjectId.Global ?? false);

                foreach (var s in splash)
                {
                    if (!TryResolveTarget(new TFID(s.Coid, s.Global), out var splashTgt))
                        continue;
                    ApplyWeaponHit(splashTgt, weaponSpec, attackerLevel, attackerClass, combat, theory, atkPerception,
                        attackerChar, rng, isSprayTarget: true, distFromPrimary: s.DistanceFromShooter,
                        packet, victimsHit);
                }
            }
        }
    }

    /// <summary>Retail max weapon range — absolute cap for TacArc soft-target spatial queries.</summary>
    public const float AbsoluteMaxWeaponRange = 120f;

    [ThreadStatic]
    private static List<ClonedObjectBase> _fireCandidateQueryBuffer;

    /// <summary>
    /// True for entities weapons may soft/hard target. Excludes <see cref="Character"/> —
    /// players are always hit via their vehicle. Character is a Creature, so a naive
    /// <c>is Creature</c> check would let NPCs kill the player body, LeaveMap them, reset the
    /// sector world, and freeze NPC ticks / break /warp while the client still shows a live car.
    /// </summary>
    internal static bool IsWeaponCombatantTarget(ClonedObjectBase obj) =>
        obj is Vehicle || (obj is Creature && obj is not Character);

    /// <summary>
    /// Max <c>RangeMax</c> among equipped front/turret/rear weapons, clamped to
    /// <see cref="AbsoluteMaxWeaponRange"/>. Used as the TacArc soft-target spatial query radius.
    /// </summary>
    internal float GetMaxEquippedWeaponRange()
    {
        var max = 0f;
        Consider(WeaponFront);
        Consider(WeaponTurret);
        Consider(WeaponRear);
        if (max <= 0f)
            return AbsoluteMaxWeaponRange;
        return Math.Clamp(max, 0f, AbsoluteMaxWeaponRange);

        void Consider(Weapon weapon)
        {
            if (weapon?.CloneBaseWeapon == null)
                return;
            var r = weapon.CloneBaseWeapon.WeaponSpecific.RangeMax;
            if (r > max)
                max = r;
        }
    }

    /// <summary>Clamp helper for tests / fire-candidate query radius.</summary>
    internal static float ClampFireQueryRange(float maxEquippedRange) =>
        Math.Clamp(maxEquippedRange <= 0f ? AbsoluteMaxWeaponRange : maxEquippedRange, 0f, AbsoluteMaxWeaponRange);

    private List<WeaponFireTargetAcquisition.Candidate> BuildFireCandidates()
    {
        var list = new List<WeaponFireTargetAcquisition.Candidate>();
        if (Map?.Objects == null)
            return list;

        // Spatial query at max equipped weapon range (≤ 120) — not a full map walk.
        var queryRange = GetMaxEquippedWeaponRange();
        var buffer = _fireCandidateQueryBuffer ??= new List<ClonedObjectBase>(128);
        Map.Grid.QueryRadius(Position, queryRange, buffer);

        foreach (var obj in buffer)
        {
            if (obj == null)
                continue;

            // Combatants: foot NPCs + vehicles only (never player Character bodies).
            // Faction = owner-chain GetIDFaction (driver/character root), not chassis Faction.
            if (IsWeaponCombatantTarget(obj))
            {
                list.Add(new WeaponFireTargetAcquisition.Candidate(
                    obj.ObjectId.Coid,
                    obj.Position,
                    obj.GetIDFaction(),
                    obj.IsCorpse,
                    obj.IsInvincible,
                    isDamageable: obj.GetCurrentHP() > 0,
                    isCombatant: true,
                    ignoresHostility: false,
                    global: obj.ObjectId.Global));
                continue;
            }

            // Same set as VehicleMapPropRam: collidable pure GraphicsObject scenery
            // (rails, fences, billboards). Skip faction hostility so map faction == player still hits.
            if (Combat.VehicleMapPropRam.IsRamEligibleMapProp(obj) && obj.GetCurrentHP() > 0)
            {
                list.Add(new WeaponFireTargetAcquisition.Candidate(
                    obj.ObjectId.Coid,
                    obj.Position,
                    obj.GetIDFaction(),
                    obj.IsCorpse,
                    obj.IsInvincible,
                    isDamageable: true,
                    isCombatant: false,
                    ignoresHostility: true,
                    global: obj.ObjectId.Global));
            }
        }

        // Ensure hard Target is present even if not in Map.Objects / outside query radius.
        // Prefer the vehicle if the client latched a Character TFID.
        var hardEntity = Target is Character ch && ch.CurrentVehicle != null
            ? ch.CurrentVehicle
            : Target;
        if (hardEntity is { IsCorpse: false } hard &&
            IsWeaponCombatantTarget(hard) &&
            list.TrueForAll(c => c.Coid != hard.ObjectId.Coid || c.Global != hard.ObjectId.Global))
        {
            list.Add(new WeaponFireTargetAcquisition.Candidate(
                hard.ObjectId.Coid,
                hard.Position,
                hard.GetIDFaction(),
                hard.IsCorpse,
                hard.IsInvincible,
                hard.GetCurrentHP() > 0,
                isCombatant: true,
                ignoresHostility: false,
                global: hard.ObjectId.Global));
        }

        return list;
    }

    internal bool TryResolveTarget(TFID id, out ClonedObjectBase target)
    {
        target = Combat.CombatTargetResolver.Resolve(Map, id);
        return target != null;
    }

    internal void ApplyWeaponHit(
        ClonedObjectBase target,
        CloneBases.Specifics.WeaponSpecific weaponSpec,
        int attackerLevel,
        int attackerClass,
        short combat,
        short theory,
        short atkPerception,
        Character attackerChar,
        Random rng,
        bool isSprayTarget,
        float distFromPrimary,
        DamagePacket packet,
        List<ClonedObjectBase> victimsHit)
    {
        if (target == null || target.IsCorpse || target.IsInvincible)
            return;

        // Never weapon-kill a player Character body (see IsWeaponCombatantTarget).
        if (target is Character)
            return;

        // SS-36: entity-level recheck of the unified hostility gate. Acquisition already
        // filtered candidates, but this computes the effective faction from the live entities,
        // so a wrong faction at a call site (the RC2 chassis-faction splash bug) cannot land.
        if (!Combat.CombatEligibility.CanDamage(
                this, target,
                isSprayTarget ? Combat.DamageContext.Splash : Combat.DamageContext.WeaponFire))
            return;

        // Inanimate / non-creature always hit (client AutoHit); creatures/vehicles roll.
        if (target is Creature || target is Vehicle)
        {
            var victimLevel = 1;
            short victimPerception = 1;
            var targetDefenseBonus = 0;

            if (target is Vehicle targetVeh)
            {
                victimLevel = targetVeh.Owner?.GetAsCreature()?.GetLevel() ?? 1;
                var vicChar = targetVeh.Owner?.GetAsCharacter();
                if (vicChar != null)
                    victimPerception = vicChar.AttributePerception;
                else if (targetVeh.Owner?.GetAsCreature()?.CloneBaseObject is CloneBaseCreature creCb)
                    victimPerception = creCb.CreatureSpecific.AttributePerception;

                if (targetVeh.Armor?.CloneBaseArmor?.ArmorSpecific != null)
                    targetDefenseBonus = targetVeh.Armor.CloneBaseArmor.ArmorSpecific.DefenseBonus;
            }
            else if (target is Creature cre)
            {
                victimLevel = cre.GetLevel();
                if (cre.CloneBaseObject is CloneBaseCreature cbc)
                {
                    victimPerception = cbc.CreatureSpecific.AttributePerception;
                    targetDefenseBonus = cbc.CreatureSpecific.DefensiveBonus;
                }
            }

            var hitChance = CombatHitChanceCalculator.Calculate(
                attackerLevel,
                combat,
                weaponSpec.OffenseBonus,
                weaponSpec.HitBonusPerLevel,
                weaponSpec.AccucaryModifier,
                victimLevel,
                victimPerception,
                targetDefenseBonus);

            var roll = rng.NextDouble();
            var hit = roll <= hitChance;
            CombatDebugLog.LogHitChanceRoll(
                this,
                target,
                hitChance,
                roll,
                hit);
            if (!hit)
                return;
        }

        short[] resists = null;
        if (target is Vehicle tv && tv.Armor?.CloneBaseArmor?.ArmorSpecific != null)
            resists = tv.Armor.CloneBaseArmor.ArmorSpecific.Resistances?.Damage;
        else
            resists = target.CloneBaseObject?.SimpleObjectSpecific.DamageArmor?.Damage;

        var dmgResult = CombatDamageCalculator.Compute(
            attackerLevel,
            attackerClass,
            theory,
            atkPerception,
            weaponSpec.MinMin.Damage,
            weaponSpec.MaxMax.Damage,
            weaponSpec.DmgMinMin,
            weaponSpec.DmgMaxMax,
            weaponSpec.DamageBonusPerLevel,
            weaponSpec.DamageScalar,
            resists,
            rng);

        var damage = dmgResult.Damage;
        var falloff = TacArcGeometry.SprayFalloff(isSprayTarget, distFromPrimary, weaponSpec.RangeMax);
        damage = Math.Max(1, (int)MathF.Round(damage * falloff));

        var actualDamage = target.TakeDamage(damage, this);
        if (actualDamage <= 0)
            return;

        var flags = dmgResult.IsCrit ? DamagePacket.DamageEntryFlags.Crit : default;
        packet.AddHit(target.ObjectId, actualDamage, flags);
        victimsHit.Add(target);
        CombatDebugLog.LogWeaponDamage(this, target, actualDamage, dmgResult.IsCrit);

        if (target.GetCurrentHP() <= 0)
        {
            // SS-37: stamp the murderer now (loot/XP read it in OnDeath) but DEFER OnDeath —
            // its removal broadcast (InitCreateObject doDeath / DestroyObject) must not beat
            // the volley's DamagePacket onto the wire, or the client tears the object down and
            // drops the killing blow's floater. ProcessCombatInternal drains deaths post-flush.
            target.SetMurderer(this);
        }
    }

    /// <summary>
    /// NPC-vehicle death: roll <c>tVehicleTemplate</c> loot, leave the map, and broadcast a destroy
    /// so clients remove the wreck (mirrors <see cref="Creature.OnDeath"/>). Player vehicles keep the
    /// base behavior (corpse state only; no map removal).
    /// </summary>
    public override void OnDeath(DeathType deathType)
    {
        // Drop stale sim immediately — corpse / leave-map must not keep a free-running body.
        ClearPhysicsInstance();

        LogFilters.WriteIf(
            LogFilters.OnDeath,
            LogType.Debug,
            "Vehicle.OnDeath coid={0} cbid={1} templateId={2} npcAi={3} murderer={4} inv={5} hp={6}/{7}",
            ObjectId.Coid,
            CBID,
            TemplateId,
            NpcAi != null ? 1 : 0,
            Murderer?.Coid ?? -1,
            IsInvincible ? 1 : 0,
            GetCurrentHP(),
            GetMaximumHP());

        if (NpcAi == null)
        {
            base.OnDeath(deathType);

            // Phase 3F: combat tick is outside packet LogContext — attach identity explicitly.
            // Never throw from audit (DBData may be unset in unit tests).
            try
            {
                var victim = Owner?.GetAsCharacter();
                if (victim != null)
                {
                    string victimName = null;
                    try { victimName = victim.Name; } catch { /* DBData may be null in tests */ }

                    GameLog.Audit("PlayerDied",
                        ("CharacterId", victim.ObjectId.Coid),
                        ("CharacterName", victimName),
                        ("AccountId", victim.OwningConnection?.Account?.Id),
                        ("SessionId", victim.OwningConnection?.SessionId),
                        ("KillerId", Murderer.Coid),
                        ("DeathType", deathType.ToString()),
                        ("VehicleCoid", ObjectId.Coid),
                        ("MapId", Map?.ContinentId));
                }
            }
            catch
            {
                // logging must never break death
            }

            // Ghidra: VehicleNet_UnpackGhostVehicle reads the HealthMask block as
            // currentHP + corpse, invokes the live HP setter, then sets vehicle state bit
            // +0x17c/0x100. Re-sending CreateVehicle allocates/materializes an object and does
            // not perform that transition. Scope and dirty the ghost only after base has made
            // IsCorpse true so the client receives one coherent HP=0/corpse=true update.
            EnsureGhostMaskDelivery(GhostObject.HealthMask | GhostObject.HealthMaxMask);

            var ownerConnection = Owner?.GetAsCharacter()?.OwningConnection;
            ownerConnection?.FlushDeathGhostUpdate();
            LogFilters.WriteIf(
                LogFilters.PlayerDeathGhost,
                LogType.Network,
                "PlayerDeathGhost coid={0} hp={1}/{2} corpse={3} ghost={4} scoped={5} ghosting={6}",
                ObjectId.Coid,
                GetCurrentHP(),
                GetMaximumHP(),
                IsCorpse ? 1 : 0,
                Ghost != null ? 1 : 0,
                Ghost?.GetFirstObjectRef() != null ? 1 : 0,
                ownerConnection?.IsGhosting() == true ? 1 : 0);
            return;
        }

        // base sets corpse/HealthMask and credits the kill objective; SimpleObject's
        // RemoveFromMapOnDeath=false means it does NOT remove the vehicle — we do that below.
        base.OnDeath(deathType);

        var vehicleObjectId = ObjectId;
        var map = Map;
        if (map == null)
            return;

        Character killerCharacter = null;
        if (Murderer.Coid > 0)
            killerCharacter = ObjectManager.Instance.GetObject(Murderer)?.GetSuperCharacter(false);

        if (killerCharacter != null)
        {
            GameLog.Info("NpcKilled",
                ("VictimCoid", ObjectId.Coid),
                ("VictimCbid", CBID),
                ("KillerId", killerCharacter.ObjectId.Coid),
                ("DeathType", deathType.ToString()),
                ("MapId", map.ContinentId));
        }

        // SpawnPoint TriggerEvents (pad Create after combat vehicle dies, etc.) before leave-map.
        NotifySpawnOwnerTriggerEventsOnDeath(map, killerCharacter);

        GenerateAndSpawnTemplateLoot(killerCharacter);

        // Vehicle path: DestroyObject with DeathType only (same CompletelyDestroyObject
        // death FX as creatures). InitCreateObject DoDeath is for map props only.
        BroadcastDeath(map, vehicleObjectId, deathType, Murderer, Ghost, useInitCreateDeath: false);
        SetMap(null);
    }

    void NotifySpawnOwnerTriggerEventsOnDeath(SectorMap map, Character killerCharacter)
    {
        if (SpawnOwnerCoid <= 0)
            return;

        if (map.GetObjectByCoid(SpawnOwnerCoid) is not SpawnPoint spawn)
            return;

        ClonedObjectBase activator = killerCharacter?.CurrentVehicle != null
            ? killerCharacter.CurrentVehicle
            : killerCharacter != null
                ? killerCharacter
                : this;
        spawn.NotifySpawnedChildDied(this, activator);
    }

    private void GenerateAndSpawnTemplateLoot(Character killerCharacter)
    {
        if (TemplateId < 0)
            return;

        var template = AssetManager.Instance.GetVehicleTemplate(TemplateId);
        if (template == null)
            return;

        var level = Owner?.GetAsCreature()?.GetLevel() ?? 1;
        var lootItems = LootManager.Instance.GenerateLoot(
            template.LootTableId, template.LootChance, template.LootRolls, level);
        if (lootItems.Count == 0)
            return;

        var random = new Random();
        foreach (var cbid in lootItems)
        {
            // Equipment can't be ground-picked by the client, so auto-loot it to the killer when known.
            if (LootManager.Instance.RequiresAutoLoot(cbid) && killerCharacter != null)
                LootManager.Instance.AutoLootItem(cbid, killerCharacter);
            else
                SpawnLootOnGround(cbid, random);
        }
    }

    private void SpawnLootOnGround(int cbid, Random random)
    {
        var angle = (float)(random.NextDouble() * 2.0 * Math.PI);
        var distance = 1.0f + (float)random.NextDouble(); // 1-2 units
        var lootPosition = new Vector3(
            Position.X + (float)(Math.Cos(angle) * distance),
            Position.Y,
            Position.Z + (float)(Math.Sin(angle) * distance));

        LootManager.Instance.SpawnLootItem(cbid, lootPosition, Rotation, Map);
    }
}
