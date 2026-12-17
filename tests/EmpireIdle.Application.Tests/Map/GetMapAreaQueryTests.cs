using EmpireIdle.Application.Clans.ReadModels;
using EmpireIdle.Application.Interfaces;
using EmpireIdle.Application.Map.Queries;
using EmpireIdle.Application.Map.ReadModels;
using EmpireIdle.Domain.Entities;
using EmpireIdle.Domain.Enums;
using EmpireIdle.Domain.Services;
using EmpireIdle.Domain.Services.Config;
using EmpireIdle.TestKit;
using NSubstitute;

namespace EmpireIdle.Application.Tests.Map;

public class GetMapAreaQueryTests
{
    private static readonly DateTime Now = new(2026, 9, 22, 12, 0, 0, DateTimeKind.Utc);

    private readonly IMapRepository _map = Substitute.For<IMapRepository>();
    private readonly IMonsterRepository _monsters = Substitute.For<IMonsterRepository>();
    private readonly IClanStructureRepository _structures = Substitute.For<IClanStructureRepository>();
    private readonly IClanRepository _clans = Substitute.For<IClanRepository>();
    private readonly IMarchRepository _marches = Substitute.For<IMarchRepository>();

    private static readonly GameConfig Config = BuildConfig();

    private static GameConfig BuildConfig()
    {
        var config = new GameConfigBuilder().WithBuildings().WithMap().Build();
        config.Monsters = [new MonsterConfig { Key = "wolf", DisplayName = "Сірий вовк" }];

        return config;
    }

    private static IServerContext ServerOne()
    {
        var context = Substitute.For<IServerContext>();
        context.ServerId.Returns(1);

        return context;
    }

    private GetMapAreaQueryHandler Handler()
        => new(_map, _monsters, _structures, _clans, _marches, new TerrainGenerator(Config.Map), new GameCatalog(Config), ServerOne(),
            new LocaleTexts(Config, "uk"));

    /// <summary>Табори приходять тим самим запитом і з тими самими межами вікна, що й окупанти.</summary>
    [Fact]
    public async Task Handle_ShouldIncludeTheCampsOfTheSameWindow()
    {
        var camp = new CampOnMap(Guid.NewGuid(), 11, 12, Guid.NewGuid(), "Табір", null, null);
        _map.GetAreaAsync(1, 5, 5, 15, 15, Arg.Any<CancellationToken>()).Returns([]);
        _marches.GetCampsInAreaAsync(5, 5, 15, 15, Arg.Any<CancellationToken>()).Returns([camp]);

        var area = await Handler().Handle(new GetMapAreaQuery(10, 10, 5), CancellationToken.None);

        Assert.Equal([camp], area.Camps);
    }

    /// <summary>Споруда несе свій клан, тег і момент готовності — клієнт малює радіус і відрізняє свою територію.</summary>
    [Fact]
    public async Task Handle_ShouldAttachClanAndReadiness_ToStructureCells()
    {
        var clanId = Guid.NewGuid();
        var structure = new ClanStructure(Guid.NewGuid(), 1, clanId, 1, 1, Guid.NewGuid(), Guid.NewGuid(),
            TimeSpan.FromHours(2), Now);

        _map.GetAreaAsync(1, -2, -2, 2, 2, Arg.Any<CancellationToken>()).Returns(
            [new MapCell(Guid.NewGuid(), 1, 1, 1, MapOccupantType.ClanStructure, structure.Id)]);
        _structures.GetInAreaAsync(-2, -2, 2, 2, Arg.Any<CancellationToken>()).Returns([structure]);
        _clans.GetCardsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns(
            new Dictionary<Guid, ClanCard> { [clanId] = new(clanId, "Northern Watch", "NW", "", ClanJoinPolicy.Open, 3, Now) });

        var occupant = Assert.Single((await Handler().Handle(new GetMapAreaQuery(0, 0, 2), CancellationToken.None)).Occupants);

        Assert.Equal(clanId, occupant.ClanId);
        Assert.Equal("NW", occupant.ClanTag);
        Assert.Equal("NW", occupant.Name);
        Assert.Equal(Now.AddHours(2), occupant.ReadyAt);
    }

    /// <summary>Монстри ділянки збагачуються типом і рівнем одним запитом за всіма ідентифікаторами.</summary>
    [Fact]
    public async Task Handle_ShouldAttachMonsterTypeAndLevel_ToMonsterCells()
    {
        var wolfId = Guid.NewGuid();
        var villageId = Guid.NewGuid();

        _map.GetAreaAsync(1, -2, -2, 2, 2, Arg.Any<CancellationToken>()).Returns(
        [
            new MapCell(Guid.NewGuid(), 1, 0, 0, MapOccupantType.Monster, wolfId),
            new MapCell(Guid.NewGuid(), 1, 1, 1, MapOccupantType.Village, villageId)
        ]);

        _monsters.GetByIdsAsync(Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Single() == wolfId), Arg.Any<CancellationToken>())
            .Returns([new Monster(wolfId, 1, "wolf", 3, 0, 0, Now)]);

        var result = (await Handler().Handle(new GetMapAreaQuery(0, 0, 2), CancellationToken.None)).Occupants;

        var wolf = Assert.Single(result, o => o.OccupantType == MapOccupantType.Monster);
        Assert.Equal("wolf", wolf.MonsterType);
        Assert.Equal(3, wolf.MonsterLevel);
        Assert.Equal("Сірий вовк", wolf.Name);

        var village = Assert.Single(result, o => o.OccupantType == MapOccupantType.Village);
        Assert.Null(village.MonsterType);
        Assert.Null(village.MonsterLevel);
    }

    /// <summary>Без монстрів на ділянці репозиторій монстрів не смикається.</summary>
    [Fact]
    public async Task Handle_ShouldNotQueryMonsters_WhenTheAreaHasNone()
    {
        _map.GetAreaAsync(1, -1, -1, 1, 1, Arg.Any<CancellationToken>()).Returns(
        [
            new MapCell(Guid.NewGuid(), 1, 0, 0, MapOccupantType.Village, Guid.NewGuid())
        ]);

        var result = (await Handler().Handle(new GetMapAreaQuery(0, 0, 1), CancellationToken.None)).Occupants;

        Assert.Single(result);
        await _monsters.DidNotReceive().GetByIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Монстр, убитий між двома запитами, лишає клітину без типу — не помилку.</summary>
    [Fact]
    public async Task Handle_ShouldLeaveTypeEmpty_WhenTheMonsterIsGone()
    {
        _map.GetAreaAsync(1, -1, -1, 1, 1, Arg.Any<CancellationToken>()).Returns(
        [
            new MapCell(Guid.NewGuid(), 1, 0, 0, MapOccupantType.Monster, Guid.NewGuid())
        ]);
        _monsters.GetByIdsAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>()).Returns([]);

        var result = (await Handler().Handle(new GetMapAreaQuery(0, 0, 1), CancellationToken.None)).Occupants;

        var cell = Assert.Single(result);
        Assert.Equal(MapOccupantType.Monster, cell.OccupantType);
        Assert.Null(cell.MonsterType);
    }

    /// <summary>
    /// Місцевість рахує запит, а не контролер: вікно біля краю світу віддає лише клітини
    /// в межах карти, а межі вікна — як запитано.
    /// </summary>
    [Fact]
    public async Task Handle_ShouldReturnTerrain_OnlyWithinTheWorld()
    {
        _map.GetAreaAsync(1, -1, -1, 1, 1, Arg.Any<CancellationToken>()).Returns([]);

        var area = await Handler().Handle(new GetMapAreaQuery(0, 0, 1), CancellationToken.None);

        Assert.Equal((-1, -1, 1, 1), (area.MinX, area.MinY, area.MaxX, area.MaxY));
        // З дев'яти клітин вікна у світі лише чотири: (0,0), (0,1), (1,0), (1,1)
        Assert.Equal(4, area.Terrain.Count);
        Assert.All(area.Terrain, t => Assert.True(t.X >= 0 && t.Y >= 0));
        Assert.All(area.Terrain, t => Assert.Equal(TestKeys.Terrain, t.Type));
    }

    [Theory]
    [InlineData(int.MaxValue, 1, int.MaxValue - 1, int.MaxValue)]
    [InlineData(int.MinValue, 1, int.MinValue, int.MinValue + 1)]
    [InlineData(int.MaxValue, 0, int.MaxValue, int.MaxValue)]
    public async Task Handle_ShouldBoundExtremeCoordinates(int center, int radius, int min, int max)
    {
        _map.GetAreaAsync(1, min, min, max, max, Arg.Any<CancellationToken>()).Returns([]);
        _marches.GetCampsInAreaAsync(min, min, max, max, Arg.Any<CancellationToken>()).Returns([]);

        var area = await Handler().Handle(new GetMapAreaQuery(center, center, radius), CancellationToken.None);

        Assert.Equal((min, min, max, max), (area.MinX, area.MinY, area.MaxX, area.MaxY));
        Assert.Empty(area.Terrain);
    }

    [Fact]
    public async Task Handle_ShouldReject_ARadiusBeyondTheCap()
        => await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => Handler().Handle(new GetMapAreaQuery(0, 0, GetMapAreaQueryHandler.MaxRadius + 1), CancellationToken.None));
}
