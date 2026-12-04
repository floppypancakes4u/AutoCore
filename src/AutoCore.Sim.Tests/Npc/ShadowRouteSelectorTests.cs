using AutoCore.Database.World.Models;
using AutoCore.Game.Constants;
using AutoCore.Game.Entities;
using AutoCore.Game.EntityTemplates;
using AutoCore.Game.Map;
using AutoCore.Game.Npc;
using AutoCore.Game.Structures;
using AutoCore.Sim.Npc;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AutoCore.Sim.Tests.Npc;

[TestClass]
public sealed class ShadowRouteSelectorTests
{
    [TestMethod]
    public void Select_RanksByDistanceToRouteSegmentBeforeDistanceToVehicle()
    {
        var map = CreateMap();
        AddPath(map, 10, new(-100, 0, 1), new(100, 0, 1));
        AddPath(map, 20, new(-5, 0, 5), new(5, 0, 5));
        var routeTen = AddVehicle(map, 101, 10, new(80, 0, 1));
        AddVehicle(map, 201, 20, new(0, 0, 5));

        Assert.AreSame(routeTen, ShadowRouteSelector.Select(map, 0, default));
    }

    [TestMethod]
    public void Select_BreaksEqualScoresByPathThenVehicleIdentity()
    {
        var map = CreateMap();
        AddPath(map, 20, new(-10, 0, 1), new(10, 0, 1));
        AddPath(map, 10, new(-10, 0, -1), new(10, 0, -1));
        AddVehicle(map, 1, 20, new(0, 0, 1));
        AddVehicle(map, 5, 10, new(0, 0, -1));
        var expected = AddVehicle(map, 3, 10, new(0, 0, -1));

        Assert.AreSame(expected, ShadowRouteSelector.Select(map, 0, default));
    }

    [TestMethod]
    public void Select_RequiresLivingNativeDriverOnResolvablePathInCallerInstanceAndLayer()
    {
        var map = CreateMap();
        var privateMap = CreateMap();
        AddPath(map, 10, new(-1, 0, 0), new(1, 0, 0));
        AddPath(privateMap, 10, new(-1, 0, 0), new(1, 0, 0));
        AddPath(map, 20, new Vector3(0, 0, 0));
        AddVehicle(privateMap, 101, 10, default);
        AddVehicle(map, 102, 10, default, layer: 1);
        AddVehicle(map, 103, 10, default, code: HBAICode.Bot);
        AddVehicle(map, 104, 20, default);
        AddVehicle(map, 105, 10, default, corpse: true);
        AddVehicle(map, 106, 30, default);

        Assert.IsNull(ShadowRouteSelector.Select(map, 0, default));
    }

    [TestMethod]
    public void Select_AcceptsARoadNodeWhenTheIdIsNotAMapPath()
    {
        var map = CreateMap();
        AddPath(map, 10, new(-100, 0, 50), new(100, 0, 50));
        AddVehicle(map, 101, 10, new(0, 0, 50));
        var node = new RoadNode { UniqueId = 5092, Position = new Vector3(0, 0, 1) };
        map.MapData.RoadNodes.Add(node);
        var onRoad = AddVehicle(map, 202, 5092, new(0, 0, 1));

        Assert.AreSame(onRoad, ShadowRouteSelector.Select(map, 0, default));
        Assert.IsTrue(ShadowRouteSelector.TryResolve(map, onRoad, out var route));
        Assert.IsTrue(route.Road);
        Assert.IsNull(route.Path);
    }

    private static SectorMap CreateMap() => SectorMap.CreateForTests(new ContinentObject
    {
        Id = 398,
        MapFileName = "test_patrol",
        DisplayName = "Test Patrol",
    }, new Vector4(0, 0, 0, 0));

    private static void AddPath(SectorMap map, int id, params Vector3[] points)
    {
        var path = new MapPathTemplate { COID = id };
        foreach (var point in points)
            path.Points.Add(new MapPathTemplate.MapPathPoint { Position = point });
        map.MapData.Templates.Add(id, path);
    }

    private static Vehicle AddVehicle(SectorMap map, long id, long path, Vector3 position,
        byte layer = 0, HBAICode code = HBAICode.Driver, bool corpse = false)
    {
        var vehicle = new TestVehicle(corpse)
        {
            CoidCurrentPath = path,
            Position = position,
            Layer = layer,
            NpcAi = new NpcAiState { Profile = new CreatureAiProfile { AiCode = code } },
        };
        vehicle.SetCoid(id, false);
        vehicle.SetOwner(new Creature());
        vehicle.SetMap(map);
        return vehicle;
    }

    private sealed class TestVehicle : Vehicle
    {
        public TestVehicle(bool corpse) => IsCorpse = corpse;
    }
}

