using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Map;
using AutoCore.Game.Structures;
using AutoCore.Sim.Worker;

namespace AutoCore.Sim.Npc;

/// <summary>One source route the ghost session can hand to the worker.</summary>
internal readonly struct RouteChoice
{
    public RouteChoice(MapPathTemplate path, bool road, int extraPathId, SimPipeRoutePoint[] points)
    {
        Path = path;
        Road = road;
        ExtraPathId = extraPathId;
        Points = points;
    }

    public MapPathTemplate Path { get; }
    public bool Road { get; }
    public int ExtraPathId { get; }
    public SimPipeRoutePoint[] Points { get; }
}

/// <summary>Selects a live native-driver source for an observer session.</summary>
internal static class ShadowRouteSelector
{
    /// <summary>
    /// A polyline uses its points. A road-node id with no polyline is still a route:
    /// the worker follows that node on the road graph. Rivers are not driveable roads.
    /// </summary>
    public static bool TryResolve(SectorMap map, Vehicle source, out RouteChoice choice)
    {
        choice = default;
        if (map == null || source == null)
            return false;

        var hasPath = TryGetPolyline(map, source.CoidCurrentPath, out var path);
        var roadNode = FindRoad(map, source.CoidCurrentPath);
        if (!hasPath && roadNode == null)
            return false;

        var roadOnly = !hasPath;
        var points = hasPath ? PointsFromPath(path) : PointsFromRoad(map, roadNode);
        if (points.Length < 2)
            return false;

        choice = new RouteChoice(hasPath ? path : null, source.PathIsRoad || roadOnly, WaypointCursor(source, path, roadOnly), points);
        return true;
    }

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
                pathDistance = RouteDistanceSquared(map, pathId, observerPosition);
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

    private static double RouteDistanceSquared(SectorMap map, long pathId, Vector3 observer)
    {
        if (TryGetPolyline(map, pathId, out var path))
            return DistanceToPathSquared(observer, path);
        var road = FindRoad(map, pathId);
        return road == null ? double.PositiveInfinity : HorizontalDistanceSquared(observer, road.Position);
    }

    private static bool TryGetPolyline(SectorMap map, long pathId, out MapPathTemplate path)
    {
        path = null;
        return pathId > 0 && map.TryGetMapPath(pathId, out path) && path.Points != null && path.Points.Count >= 2;
    }

    private static RoadNodeBase FindRoad(SectorMap map, long pathId)
    {
        if (map?.MapData == null || pathId <= 0 || pathId > int.MaxValue)
            return null;
        var id = (int)pathId;
        foreach (var node in map.MapData.RoadNodes)
        {
            if (node == null || node is RiverNode || node.UniqueId != id)
                continue;
            return node;
        }

        return null;
    }

    /// <summary>
    /// Gameplay leaves <see cref="Vehicle.ExtraPathId"/> at -1. <see cref="AutoCore.Game.Npc.NpcAiState.PathIndex"/>
    /// is the waypoint the ticker is on. A road graph uses the extra id as the previous road, not a point index.
    /// </summary>
    private static int WaypointCursor(Vehicle source, MapPathTemplate path, bool roadOnly)
    {
        if (source.ExtraPathId >= 0)
            return source.ExtraPathId;
        if (roadOnly)
            return -1;
        var index = source.NpcAi?.PathIndex ?? -1;
        if (index < 0)
            return -1;
        if (path != null && index >= path.Points.Count)
            return path.Points.Count - 1;
        return index;
    }

    private static SimPipeRoutePoint[] PointsFromPath(MapPathTemplate path)
    {
        var points = new SimPipeRoutePoint[path.Points.Count];
        for (var i = 0; i < points.Length; i++)
        {
            var point = path.Points[i];
            points[i] = new SimPipeRoutePoint(point.Position, point.AcceptDistance, point.WaitTime, point.ReactionCoid);
        }

        return points;
    }

    private static SimPipeRoutePoint[] PointsFromRoad(SectorMap map, RoadNodeBase node)
    {
        var first = new SimPipeRoutePoint(node.Position, 15f, 0, 0);
        foreach (var link in node.NodeIds)
        {
            if (link <= 0)
                continue;
            foreach (var other in map.MapData.RoadNodes)
            {
                if (other == null || other is RiverNode || other.UniqueId != link)
                    continue;
                return new[] { first, new SimPipeRoutePoint(other.Position, 15f, 0, 0) };
            }
        }

        // The pipe requires two points. Road follow uses the graph, not this second point.
        var filler = node.Position;
        filler.X += 1f;
        return new[] { first, new SimPipeRoutePoint(filler, 15f, 0, 0) };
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
