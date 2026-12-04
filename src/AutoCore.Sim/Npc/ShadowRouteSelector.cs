using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Map;
using AutoCore.Game.Structures;

namespace AutoCore.Sim.Npc;

/// <summary>Selects a live native-driver source for an observer session.</summary>
internal static class ShadowRouteSelector
{
    public static Vehicle Select(SectorMap map, byte layer, Vector3 observerPosition)
    {
        if (map == null || !float.IsFinite(observerPosition.X) || !float.IsFinite(observerPosition.Z))
            return null;

        var pathDistances = new Dictionary<long, double>();
        Vehicle selected = null;
        (double PathDistance, long PathId, double VehicleDistance, long VehicleId) best = default;
        foreach (var entity in map.NpcAiEntities)
        {
            if (entity is not Vehicle vehicle || !ReferenceEquals(vehicle.Map, map) || vehicle.Layer != layer ||
                vehicle.IsCorpse || vehicle.Owner is not Creature or Character ||
                vehicle.NpcAi?.Profile?.AiCode != HBAICode.Driver)
                continue;

            var pathId = vehicle.CoidCurrentPath;
            if (!pathDistances.TryGetValue(pathId, out var pathDistance))
            {
                pathDistance = map.TryGetMapPath(pathId, out var path) && path.Points.Count >= 2
                    ? DistanceToPathSquared(observerPosition, path)
                    : double.PositiveInfinity;
                pathDistances.Add(pathId, pathDistance);
            }

            var vehicleDistance = HorizontalDistanceSquared(observerPosition, vehicle.Position);
            if (!double.IsFinite(pathDistance) || !double.IsFinite(vehicleDistance))
                continue;

            var score = (pathDistance, pathId, vehicleDistance, vehicle.ObjectId.Coid);
            if (selected == null || score.CompareTo(best) < 0)
            {
                selected = vehicle;
                best = score;
            }
        }

        return selected;
    }

    private static double DistanceToPathSquared(Vector3 observer, MapPathTemplate path)
    {
        var points = path.Points;
        var minimum = double.PositiveInfinity;
        for (var index = 1; index < points.Count; index++)
            IncludeSegment(points[index - 1].Position, points[index].Position);
        if (!path.ReverseDirection && points.Count > 2)
            IncludeSegment(points[^1].Position, points[0].Position);
        return minimum;

        void IncludeSegment(Vector3 start, Vector3 end)
        {
            var dx = (double)end.X - start.X;
            var dz = (double)end.Z - start.Z;
            var lengthSquared = dx * dx + dz * dz;
            var offsetX = (double)observer.X - start.X;
            var offsetZ = (double)observer.Z - start.Z;
            var t = lengthSquared == 0 ? 0 : Math.Clamp((offsetX * dx + offsetZ * dz) / lengthSquared, 0, 1);
            var nearX = offsetX - t * dx;
            var nearZ = offsetZ - t * dz;
            var distance = nearX * nearX + nearZ * nearZ;
            if (distance < minimum)
                minimum = distance;
        }
    }

    private static double HorizontalDistanceSquared(Vector3 left, Vector3 right)
    {
        var x = (double)left.X - right.X;
        var z = (double)left.Z - right.Z;
        return x * x + z * z;
    }
}
