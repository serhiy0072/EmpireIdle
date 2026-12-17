using EmpireIdle.Application.Map.ReadModels;
using EmpireIdle.Application.Interfaces;
using EmpireIdle.Domain.Enums;
using EmpireIdle.Domain.Services;
using MediatR;

namespace EmpireIdle.Application.Map.Queries
{
    /// <summary>Ділянка карти поточного світу навколо центру: місцевість і зайняті клітини.</summary>
    public record GetMapAreaQuery(int CenterX, int CenterY, int Radius) : IRequest<MapAreaView>;

    public sealed class GetMapAreaQueryHandler : IRequestHandler<GetMapAreaQuery, MapAreaView>
    {
        public const int MaxRadius = 40; // 81×81 клітин: мапу можна віддалити, але не вивантажити пів світу

        private readonly IMapRepository _mapRepository;
        private readonly IMonsterRepository _monsterRepository;
        private readonly IClanStructureRepository _structureRepository;
        private readonly IClanRepository _clanRepository;
        private readonly IMarchRepository _marchRepository;
        private readonly TerrainGenerator _terrain;
        private readonly GameCatalog _catalog;
        private readonly IServerContext _serverContext;
        private readonly LocaleTexts _texts;

        public GetMapAreaQueryHandler(IMapRepository mapRepository, IMonsterRepository monsterRepository,
            IClanStructureRepository structureRepository, IClanRepository clanRepository, IMarchRepository marchRepository,
            TerrainGenerator terrain, GameCatalog catalog, IServerContext serverContext, LocaleTexts texts)
        {
            _texts = texts;
            _serverContext = serverContext;
            _mapRepository = mapRepository;
            _monsterRepository = monsterRepository;
            _structureRepository = structureRepository;
            _clanRepository = clanRepository;
            _marchRepository = marchRepository;
            _terrain = terrain;
            _catalog = catalog;
        }

        public async Task<MapAreaView> Handle(GetMapAreaQuery request, CancellationToken cancellationToken)
        {
            if (request.Radius < 0 || request.Radius > MaxRadius)
                throw new ArgumentOutOfRangeException(nameof(request.Radius), $"Radius must be between 0 and {MaxRadius}.");

            var (minX, minY) = ((int)Math.Max(int.MinValue, (long)request.CenterX - request.Radius), (int)Math.Max(int.MinValue, (long)request.CenterY - request.Radius));
            var (maxX, maxY) = ((int)Math.Min(int.MaxValue, (long)request.CenterX + request.Radius), (int)Math.Min(int.MaxValue, (long)request.CenterY + request.Radius));

            var serverId = _serverContext.ServerId;
            var occupants = await OccupantsAsync(serverId, minX, minY, maxX, maxY, cancellationToken);
            var camps = await _marchRepository.GetCampsInAreaAsync(minX, minY, maxX, maxY, cancellationToken);

            return new MapAreaView(minX, minY, maxX, maxY, Terrain(serverId, minX, minY, maxX, maxY, cancellationToken), occupants, camps);
        }

        private List<MapTerrainTile> Terrain(int serverId, int minX, int minY, int maxX, int maxY,
            CancellationToken cancellationToken)
        {
            var map = _catalog.Config.Map;
            minX = Math.Max(0, minX);
            minY = Math.Max(0, minY);
            maxX = Math.Min(map.Width - 1, maxX);
            maxY = Math.Min(map.Height - 1, maxY);
            if (minX > maxX || minY > maxY)
                return [];

            var tiles = new List<MapTerrainTile>((maxX - minX + 1) * (maxY - minY + 1));
            for (var x = minX; x <= maxX; x++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (var y = minY; y <= maxY; y++)
                {
                    var cell = _terrain.GetTerrain(serverId, x, y);
                    tiles.Add(new MapTerrainTile(x, y, cell.Type, cell.Passable, cell.Habitable));
                }
            }

            return tiles;
        }

        private async Task<List<MapAreaOccupant>> OccupantsAsync(int serverId, int minX, int minY, int maxX, int maxY,
            CancellationToken cancellationToken)
        {
            var cells = await _mapRepository.GetAreaAsync(serverId, minX, minY, maxX, maxY, cancellationToken);

            // Монстри — одним запитом на всі клітини ділянки, а не по одному на клітину
            var monsterIds = cells
                .Where(c => c.OccupantType == MapOccupantType.Monster)
                .Select(c => c.OccupantId)
                .ToList();

            var monsters = monsterIds.Count == 0
                ? []
                : (await _monsterRepository.GetByIdsAsync(monsterIds, cancellationToken)).ToDictionary(m => m.Id);

            // Споруди й теги їхніх кланів — теж пакетом
            var structures = cells.Any(c => c.OccupantType == MapOccupantType.ClanStructure)
                ? (await _structureRepository.GetInAreaAsync(minX, minY, maxX, maxY, cancellationToken))
                    .ToDictionary(s => s.Id)
                : [];

            var clans = structures.Count == 0
                ? []
                : await _clanRepository.GetCardsAsync(structures.Values.Select(s => s.ClanId).Distinct().ToList(), cancellationToken);

            return cells
                .Select(c =>
                {
                    // Монстр міг зникнути між двома запитами — клітина тоді без типу, а не помилка
                    var monster = c.OccupantType == MapOccupantType.Monster ? monsters.GetValueOrDefault(c.OccupantId) : null;
                    var structure = c.OccupantType == MapOccupantType.ClanStructure ? structures.GetValueOrDefault(c.OccupantId) : null;

                    var clanTag = structure is null ? null : clans.GetValueOrDefault(structure.ClanId)?.Tag;
                    var name = monster is null ? clanTag
                        : _catalog.Monsters.GetValueOrDefault(monster.Type) is { } config ? _texts.Name("monster", config.Key, config.DisplayName)
                        : null;

                    return new MapAreaOccupant(c.X, c.Y, c.OccupantType, c.OccupantId, name, monster?.Type, monster?.Level,
                        structure?.ClanId, clanTag, structure?.CompletesAt);
                })
                .ToList();
        }
    }
}
