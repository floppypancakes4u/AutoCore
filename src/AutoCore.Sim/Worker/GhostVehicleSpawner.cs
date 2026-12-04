using AutoCore.Game.CloneBases;
using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using AutoCore.Game.Map;
using AutoCore.Utils;

namespace AutoCore.Sim.Worker;

/// <summary>
/// Same-type vehicle as the source, named GHOSTGHOST. The source route is copied so the
/// client draws the body. It spawns on the source pose. No combat AI, so the NPC ticker
/// does not drive it. Movement is applied later from worker snapshots.
/// Wheelset and driver follow the clone spawn path so an unmodified client can draw the body.
/// </summary>
internal static class GhostVehicleSpawner
{
    public const string DisplayName = "GHOSTGHOST";

    public static Vehicle Spawn(Vehicle source, int extraPathId, bool pathIsRoad)
    {
        if (source?.Map == null)
            throw new InvalidOperationException("The source vehicle is not on a map.");
        if (source.CBID <= 0)
            throw new InvalidOperationException("The source vehicle has no chassis.");

        var map = source.Map;
        var ghost = new Vehicle();
        AssignIdentity(map, ghost);
        ghost.SetDisplayName(DisplayName);
        ghost.TemplateId = source.TemplateId;
        ghost.LoadCloneBase(source.CBID);
        ghost.SetupCBFields();
        ghost.Layer = source.Layer;
        ghost.Rotation = source.Rotation;
        ghost.Position = source.Position;
        // The client drops a foreign vehicle whose create has no path. Copy the source route
        // so the body is drawn and pose updates keep streaming. NpcAi stays null, so NpcTicker
        // does not drive this vehicle; worker snapshots do.
        ghost.CoidCurrentPath = source.CoidCurrentPath;
        ghost.ExtraPathId = extraPathId;
        ghost.PatrolDistance = source.PatrolDistance;
        ghost.PathReversing = source.PathReversing;
        ghost.PathIsRoad = pathIsRoad;
        ghost.SetInvincible(true);
        EquipWheelSet(map, ghost, source);
        var driver = BuildDriver(map, ghost);
        if (driver != null)
            ghost.SetOwner(driver);
        ghost.SetMap(map);
        ghost.CreateGhost();
        Logger.WriteLog(LogType.Debug,
            "Ghost vehicle coid={0} template={1} path={2} at ({3:0.#},{4:0.#},{5:0.#}) for source {6}",
            ghost.ObjectId.Coid, ghost.TemplateId, ghost.CoidCurrentPath,
            ghost.Position.X, ghost.Position.Y, ghost.Position.Z, source.ObjectId.Coid);
        return ghost;
    }

    public static void Despawn(Vehicle ghost)
    {
        if (ghost == null)
            return;
        ghost.SetMap(null);
        ghost.ClearGhost();
    }

    private static void AssignIdentity(SectorMap map, ClonedObjectBase entity)
    {
        var counter = map.LocalCoidCounter;
        var objectId = MapNpcIdentity.AllocateCoid(ref counter);
        map.LocalCoidCounter = counter;
        entity.SetCoid(objectId.Coid, objectId.Global);
    }

    private static void EquipWheelSet(SectorMap map, Vehicle ghost, Vehicle source)
    {
        var wheelsetCbid = source.WheelSet?.CBID
            ?? (ghost.CloneBaseObject as CloneBaseVehicle)?.VehicleSpecific.DefaultWheelset
            ?? 0;
        if (wheelsetCbid <= 0)
            return;

        var wheelSet = new WheelSet();
        AssignIdentity(map, wheelSet);
        wheelSet.LoadCloneBase(wheelsetCbid);
        wheelSet.SetupCBFields();
        if (!ghost.TryEquipItem(VehicleEquipmentSlot.WheelSet, wheelSet, out _))
        {
            Logger.WriteLog(LogType.Error,
                $"GhostVehicleSpawner: failed to equip wheelset cbid={wheelsetCbid} on ghost of {source.CBID}");
        }
    }

    private static Creature BuildDriver(SectorMap map, Vehicle ghost)
    {
        var driverCbid = (ghost.CloneBaseObject as CloneBaseVehicle)?.VehicleSpecific.DefaultDriver ?? 0;
        if (driverCbid <= 0)
            return null;

        var driver = new Creature();
        AssignIdentity(map, driver);
        driver.LoadCloneBase(driverCbid);
        driver.SetupCBFields();
        driver.Level = (byte)((driver.CloneBaseObject as CloneBaseCreature)?.CreatureSpecific.BaseLevel ?? 1);
        driver.Position = ghost.Position;
        driver.Rotation = ghost.Rotation;
        driver.Layer = ghost.Layer;
        return driver;
    }
}
