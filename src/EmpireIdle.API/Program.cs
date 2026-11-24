using EmpireIdle.Application;
using EmpireIdle.API.Hubs;
using EmpireIdle.API.Jobs;
using EmpireIdle.API.Middleware;
using EmpireIdle.API.Services;
using EmpireIdle.API.Swagger;
using EmpireIdle.Application.Catalog;
using EmpireIdle.Application.Dev.Commands;
using EmpireIdle.Application.Interfaces;
using EmpireIdle.Domain.Combat;
using EmpireIdle.Domain.Battles;
using EmpireIdle.Domain.Dungeons;
using EmpireIdle.Domain.Tower;
using EmpireIdle.Domain.Services;
using EmpireIdle.Domain.Technologies;
using EmpireIdle.Infrastructure;
using EmpireIdle.Infrastructure.Auth;
using EmpireIdle.API.Configuration;
using Hangfire;
using Hangfire.PostgreSql;
using MediatR;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

//  1. КОНФІГУРАЦІЯ
//  Конфіг гри читається один раз на старті: доменні singleton-и будуються зі знімка,
//  тож гаряче перезавантаження лише створювало б ілюзію й зайві FileSystemWatcher-и.

builder.Configuration
    .AddIndexedJsonFile("game-config.json")
    .AddIndexedJsonFile("Config/resources.json")
    .AddIndexedJsonFile("Config/buildings.json")
    .AddIndexedJsonFile("Config/units.json")
    .AddIndexedJsonFile("Config/monsters.json")
    .AddIndexedJsonFile("Config/map.json")
    .AddIndexedJsonFile("Config/combat.json")
    .AddIndexedJsonFile("Config/monetization.json")
    .AddIndexedJsonFile("Config/shop.json")
    .AddIndexedJsonFile("Config/items.json")
    .AddIndexedJsonFile("Config/quests.json")
    .AddIndexedJsonFile("Config/rating.json")
    .AddIndexedJsonFile("Config/clan.json")
    .AddIndexedJsonFile("Config/heroes.json")
    .AddIndexedJsonFile("Config/dungeons.json")
    .AddIndexedJsonFile("Config/battle.json")
    .AddIndexedJsonFile("Config/tower.json")
    .AddIndexedJsonFile("Config/market.json")
    .AddIndexedJsonFile("Config/chat.json")
    .AddIndexedJsonFile("Config/login-rewards.json")
    .AddIndexedJsonFile("Config/beasts.json")
    .AddIndexedJsonFile("Config/provisions.json")
    .AddIndexedJsonFile("Config/lootboxes.json")
    .AddIndexedJsonFile("Config/technologies.json")
    .AddIndexedJsonFile("Config/locales.en.json");

// Наповненість секцій і межі окремих полів. Узгодженість між секціями —
// у GameConfigValidator (кличе GameCatalog): правило пошуку однозначне, і два списки не розійдуться.
builder.Services.AddOptions<GameConfig>()
    .Bind(builder.Configuration.GetSection("GameConfig"))
    .Validate(c => c.Resources.Count > 0, "GameConfig.Resources is empty — check Config/resources.json.")
    .Validate(c => c.Buildings.Count > 0, "GameConfig.Buildings is empty — check Config/buildings.json.")
    .Validate(c => c.Units.Count > 0, "GameConfig.Units is empty — check Config/units.json.")
    .Validate(c => c.Monsters.Count > 0, "GameConfig.Monsters is empty — check Config/monsters.json.")
    .Validate(c => c.Items.Count > 0, "GameConfig.Items is empty — check Config/items.json.")
    .Validate(c => c.Quests.Count > 0, "GameConfig.Quests is empty — check Config/quests.json.")
    .Validate(c => c.Quests.All(q => q.Objectives.Count > 0), "GameConfig has a quest without objectives.")
    .Validate(c => c.Items.Where(i => i.Type == "heroxp").All(i => i.HeroExperience > 0), "GameConfig has a hero experience jar without HeroExperience.")
    .Validate(c => c.Items.Where(i => i.Type == "wrench").All(i => i.ArtifactExperience > 0), "GameConfig has a wrench without ArtifactExperience.")
    .Validate(c => c.Quests.Where(q => q.Scope == EmpireIdle.Domain.Enums.QuestScope.Server).All(q => q.Rewards.Count > 0),
        "GameConfig has a server quest without Rewards — every player of the world gets them by mail.")
    .Validate(c => c.Quests.SelectMany(q => q.Rewards.Concat(q.RewardTiers.SelectMany(t => t.Rewards))).All(r => r.Amount > 0), "GameConfig has a quest reward with non-positive Amount.")
    .Validate(c => c.Shop.GemPacks.Count > 0, "GameConfig.Shop.GemPacks is empty — check Config/shop.json.")
    .Validate(c => c.Shop.Items.All(i => i.PriceGems > 0 && i.MaxPerPurchase is >= 1 and <= 100), "GameConfig.Shop.Items has an offer with a non-positive price or MaxPerPurchase outside 1–100.")
    .Validate(c => c.StartingResources.Count > 0, "GameConfig.StartingResources is empty.")
    .Validate(c => c.ActiveServerIds.Count > 0, "GameConfig.ActiveServerIds is empty.")
    .Validate(c => c.Map.Terrains.Any(t => t.Weight > 0), "GameConfig.Map has no terrain with positive weight.")
    .Validate(c => c.Map.Width > 0 && c.Map.Height > 0, "GameConfig.Map has non-positive dimensions.")
    .Validate(c => c.Map.TerrainPatchSize >= 1, "GameConfig.Map.TerrainPatchSize must be at least 1 cell.")
    .Validate(c => c.Map.CellsPerMonster > 0, "GameConfig.Map.CellsPerMonster must be positive.")
    .Validate(c => c.Map.FullyOpenAtLevel >= 1, "GameConfig.Map.FullyOpenAtLevel must be at least 1.")
    .Validate(c => c.Map.Evolution.DaysPerLevel > 0, "GameConfig.Map.Evolution.DaysPerLevel must be positive — the world would never grow.")
    .Validate(c => c.MaxBuildingLevel > 0 && c.BuildingLevelsPerTier > 0, "GameConfig.MaxBuildingLevel and BuildingLevelsPerTier must be positive.")
    .Validate(c => c.Combat.Scouting.Speed > 0, "GameConfig.Combat.Scouting.Speed must be positive.")
    .Validate(c => c.ScanBatchSize > 0, "GameConfig.ScanBatchSize must be greater than zero.")
    .Validate(c => c.AutoCollectSeconds > 0, "GameConfig.AutoCollectSeconds must be positive.")
    .Validate(c => c.Monetization.SpeedUpFloorSeconds.Values.All(seconds => seconds >= 0), "GameConfig.Monetization.SpeedUpFloorSeconds cannot be negative.")
    .Validate(c => c.Monetization.MarchSpeedUps.Count > 0
        && c.Monetization.MarchSpeedUps.All(o => o.Percent is >= 1 and <= 99 && o.Gems > 0)
        && c.Monetization.MarchSpeedUps.Select(o => o.Percent).Distinct().Count() == c.Monetization.MarchSpeedUps.Count,
        "GameConfig.Monetization.MarchSpeedUps must list distinct percents of 1–99 with a positive gem price.")
    .Validate(c => c.Monetization.SpeedUpFactor > 0, "GameConfig.Monetization.SpeedUpFactor must be positive.")
    .Validate(c => c.Monetization.VipThresholds.All(gems => gems > 0)
        && c.Monetization.VipThresholds.Zip(c.Monetization.VipThresholds.Skip(1)).All(pair => pair.First < pair.Second),
        "GameConfig.Monetization.VipThresholds must be positive and strictly growing — otherwise a VIP level is skipped or free.")
    .Validate(c => c.Monetization.VipLevelsPerExtraMarch >= 1, "GameConfig.Monetization.VipLevelsPerExtraMarch must be at least 1.")
    .Validate(c => c.Technologies.MaxMealUpkeepCut is >= 0 and < 1,
        "GameConfig.Technologies.MaxMealUpkeepCut must be in [0, 1): the village always eats something.")
    .Validate(c => c.Technologies.Personal is { BaseMinutes: > 0, RowTimeGrowth: >= 1, LevelTimeGrowth: >= 1, CostPerMinutePerTownHall: > 0, CostRounding: >= 1 },
        "GameConfig.Technologies.Personal needs a positive base time and cost, growth of at least 1 and a rounding of at least 1.")
    .Validate(c => c.Technologies.Personal.MaxHelps >= 0 && c.Technologies.Personal.HelpShare >= 0
        && c.Technologies.Personal.MaxHelps * c.Technologies.Personal.HelpShare < 1,
        "GameConfig.Technologies.Personal help must not be negative and all helps together must leave some research time.")
    .Validate(c => c.Technologies.PowerWeights.Values.All(weight => weight >= 0)
        && c.Technologies.Personal.Tiers.Concat(c.Technologies.Clan.Tiers).All(tier => tier.PowerPerLevel >= 0),
        "GameConfig.Technologies power weights and PowerPerLevel must not be negative: a learned level cannot weaken a player.")
    .Validate(c => c.Technologies.Clan is { BasePoints: > 0, RowGrowth: >= 1, LevelGrowth: >= 1, PointsRounding: >= 1 },
        "GameConfig.Technologies.Clan needs positive base points, growth of at least 1 and a rounding of at least 1.")
    .Validate(c => c.Technologies.Clan.Offering is { MaxAttempts: >= 1, AttemptRechargeSeconds: >= 1, AttemptCost: >= 1, CostRounding: >= 1, MarkedBonus: >= 0, PointsPerAttempt: >= 1, GemPoints: >= 1, GemPriceBase: >= 1, GemPriceBatch: >= 1, GemPriceGrowth: >= 1, GemDailyLimit: >= 0 }
        && c.Technologies.Clan.Offering.GemPriceAtLimit <= int.MaxValue,
        "GameConfig.Technologies.Clan.Offering needs positive attempts, recharge, attempt cost and rounding, a non-negative mark bonus, points and gem prices, and the last offering of a day must have a representable price.")
    .Validate(c => c.Technologies.Clan.Coins.BaseAmount >= 1
        && c.Technologies.Clan.Coins.Multipliers.All(m => m.Multiplier >= 1 && m.Weight > 0),
        "GameConfig.Technologies.Clan.Coins needs a positive base and multipliers of at least ×1 with positive weights.")
    .Validate(c => c.Monetization.SpeedUpExponent is > 0 and <= 1, "GameConfig.Monetization.SpeedUpExponent must be above 0 and at most 1 — otherwise long timers become unaffordable.")
    .Validate(c => c.Combat.PreviewOddsThresholds.Count == Enum.GetValues<EmpireIdle.Domain.Enums.BattleOdds>().Length - 1,
        "GameConfig.Combat.PreviewOddsThresholds needs one entry fewer than BattleOdds bands — otherwise previews skip bands or return values outside the enum.")
    .Validate(c => c.Combat.RandomMin > 0 && c.Combat.RandomMin <= c.Combat.RandomMax && c.Combat.RandomSigma >= 0,
        "GameConfig.Combat random roll must satisfy 0 < RandomMin ≤ RandomMax and RandomSigma ≥ 0.")
    .Validate(c => c.Map.Geometry.RingMultipliers.Count > 0 && c.Map.Geometry.RingMultipliers.All(m => m > 0),
        "GameConfig.Map.Geometry.RingMultipliers must be non-empty and positive — every cell takes its production multiplier from a ring.")
    .Validate(c => c.Clan.Capacity > 0, "GameConfig.Clan.Capacity must be positive — nobody could join a clan.")
    .Validate(c => c.Clan.MaxRoles >= 6, "GameConfig.Clan.MaxRoles must cover the six built-in roles every clan starts with.")
    .Validate(c => c.Clan.Territory.MaxTechnologyCostCut is >= 0 and < 1,
        "GameConfig.Clan.Territory.MaxTechnologyCostCut must be within 0..1 — a structure must keep some price.")
    .Validate(c => c.Clan.Territory.Radius > 0, "GameConfig.Clan.Territory.Radius must be positive — a structure would cover nothing.")
    .Validate(c => c.Clan.Territory.MaxStructures > 0 && c.Clan.Territory.StartingSlots >= 0,
        "GameConfig.Clan.Territory needs a positive MaxStructures and non-negative StartingSlots.")
    .Validate(c => c.Clan.Territory.StructureCostPoints >= 0 && c.Clan.Territory.BuildMinutes >= 0,
        "GameConfig.Clan.Territory structure cost and build time cannot be negative.")
    .Validate(c => c.Clan.Territory.BuildSharePerPower >= 0
                   && c.Clan.Territory.MaxBuildShare > 0 && c.Clan.Territory.MaxBuildShare <= 1,
        "GameConfig.Clan.Territory.BuildSharePerPower must be non-negative and MaxBuildShare within (0; 1].")
    .Validate(c => c.Clan.Territory.GarrisonCapacity > 0, "GameConfig.Clan.Territory.GarrisonCapacity must be positive — no march could garrison a structure.")
    .Validate(c => c.Clan.Territory.AttackBonus >= 0 && c.Clan.Territory.DefenceBonus >= 0,
        "GameConfig.Clan.Territory bonuses cannot be negative — territory would weaken its own clan.")
    .Validate(c => c.Clan.Territory.MonsterLootCashbackShare is >= 0 and <= 1,
        "GameConfig.Clan.Territory.MonsterLootCashbackShare must be a share within [0; 1].")
    .Validate(c => c.Heroes.Count > 0, "GameConfig.Heroes is empty — check Config/heroes.json.")
    .Validate(c => c.Equipment.ArtifactSets.All(s => !string.IsNullOrWhiteSpace(s.DisplayName)), "GameConfig.Equipment.ArtifactSets must all have a DisplayName — the sets screen shows it to players.")
    .Validate(c => c.Equipment.LevelExperienceBase > 0 && c.Equipment.LevelExperienceCoefficient >= 0 && c.Equipment.LevelExperienceExponent > 0,
        "GameConfig.Equipment level experience curve must be positive — otherwise a level costs nothing.")
    .Validate(c => c.Equipment.ArtifactBase.Values.All(b => b.Hero >= 0 && b.HeroPerLevel >= 0 && b.HeroHealth >= 0
            && b.HeroHealthPerLevel >= 0 && b.Unit >= 0 && b.UnitPerLevel >= 0),
        "GameConfig.Equipment.ArtifactBase cannot be negative — a level would weaken the artifact.")
    .Validate(c => c.Equipment.ArtifactClassMultipliers.Values.All(m => m.Attack > 0 && m.Defense > 0),
        "GameConfig.Equipment.ArtifactClassMultipliers must be positive.")
    .Validate(c => c.Equipment.HeroStatPower >= 0 && c.Equipment.UnitStatPower >= 0 && c.Equipment.ArtifactBonuses.All(b => b.PowerPerPercent >= 0),
        "GameConfig.Equipment power weights cannot be negative.")
    .Validate(c => c.Equipment.BonusStepChances.Count > 0 && c.Equipment.BonusStepChances.All(p => p is >= 0 and <= 1)
                   && Math.Abs(c.Equipment.BonusStepChances.Sum() - 1) < 1e-6,
        "GameConfig.Equipment.BonusStepChances must be shares within [0; 1] that sum to 1.")
    .Validate(c => c.HeroSettings.SkillBookCosts.All(cost => cost > 0),
        "GameConfig.HeroSettings.SkillBookCosts must be positive.")
    .Validate(c => c.HeroSettings.StatPowerWeights.Values.All(w => w >= 0)
            && (c.HeroSettings.StatPowerWeights.Count == 0 || c.HeroSettings.StatPowerWeights.Values.Any(w => w > 0)),
        "GameConfig.HeroSettings.StatPowerWeights must not be negative, and at least one must be positive.")
    .Validate(c => c.Equipment.MasteryStoneCosts.All(cost => cost > 0)
                   && c.Equipment.MasteryStoneCosts.Zip(c.Equipment.MasteryStoneCosts.Skip(1)).All(pair => pair.Second >= pair.First),
        "GameConfig.Equipment.MasteryStoneCosts must be positive and must not fall with mastery.")
    .Validate(c => c.Equipment.MasterySuccessChances.All(p => p is > 0 and <= 1),
        "GameConfig.Equipment.MasterySuccessChances must be within (0; 1] — a zero chance is a wall nobody passes.")
    .Validate(c => c.Equipment.MasteryBreakChances.All(p => p is >= 0 and <= 1) && c.Equipment.BrokenStatShare is >= 0 and <= 1,
        "GameConfig.Equipment.MasteryBreakChances and BrokenStatShare must be shares within [0; 1].")
    .Validate(c => c.Equipment.RepairGemsPerMastery >= 0, "GameConfig.Equipment.RepairGemsPerMastery cannot be negative.")
    .Validate(c => c.Equipment.ArtifactTierMultipliers.All(m => m > 0), "GameConfig.Equipment.ArtifactTierMultipliers must be positive — otherwise higher-tier artifacts roll zero stats.")
    .Validate(c => c.Mail.LetterRetentionDays > 0 && c.Mail.AnnouncementRetentionDays > 0 && c.Mail.RewardRetentionDays > 0,
        "GameConfig.Mail retention must be positive.")
    .Validate(c => c.Chat.MaxLength > 0 && c.Chat.RateLimitCount > 0 && c.Chat.RateLimitWindowSeconds > 0 && c.Chat.RetentionDays > 0, "GameConfig.Chat limits must be positive.")
    .Validate(c => c.Market.ListingTaxShare is >= 0 and < 1, "GameConfig.Market.ListingTaxShare must be within [0; 1) — a tax of the whole price leaves the seller nothing.")
    .Validate(c => c.Market.ListingHours > 0 && c.Market.MedianWindowHours > 0 && c.Market.ResaleCooldownHours >= 0, "GameConfig.Market hours must be positive (the resale cooldown may be zero).")
    .Validate(c => c.Market.ListingLimit >= 1, "GameConfig.Market must allow at least one listing.")
    .Validate(c => c.Market.CorridorShare is > 0 and < 1, "GameConfig.Market.CorridorShare must be within (0; 1) — otherwise the corridor is empty or allows free giveaways.")
    .Validate(c => c.Market.MinSalesForMedian >= 1 && c.Market.OutlierTrimShare is >= 0 and < 0.5, "GameConfig.Market needs at least one sale for a median and must trim less than half of the sales on each side.")
    .Validate(c => c.Market.MedianMinAnchorShare is > 0 and <= 1 && c.Market.MedianMaxAnchorShare >= 1, "GameConfig.Market anchor band must contain the anchor itself: MedianMinAnchorShare ≤ 1 ≤ MedianMaxAnchorShare.")
    .Validate(c => c.Market.GoldPerGem > 0 && c.Market.GoldPerPower.Values.All(v => v > 0), "GameConfig.Market anchors must be positive.")
    .Validate(c => c.HeroSettings.MonsterExperiencePerLevel >= 0, "GameConfig.HeroSettings.MonsterExperiencePerLevel must not be negative.")
    .Validate(c => c.Dungeons.HeroExperiencePerRun >= 0, "GameConfig.Dungeons.HeroExperiencePerRun must not be negative.")
    .Validate(c => c.UnitLevelStatBonus >= 0, "GameConfig.UnitLevelStatBonus must not be negative — a higher unit level must not weaken it.")
    .Validate(c => c.UnitBatchMin >= 1 && c.UnitBatchMax >= c.UnitBatchMin,
        "GameConfig.UnitBatchMin must be at least 1 and not above UnitBatchMax.")
    .Validate(c => c.UnitCapacityMin >= c.UnitBatchMax && c.UnitCapacityMax >= c.UnitCapacityMin,
        "GameConfig.UnitCapacityMin must hold a full batch and not exceed UnitCapacityMax.")
    .Validate(c => c.Beasts.FodderUpkeep is { PerPenLevelPerHour: >= 0, PerBeastPerHour: >= 0, PerBeastLevelPerHour: >= 0 },
        "GameConfig.Beasts.FodderUpkeep needs non-negative rates.")
    .Validate(c => c.Provisions.MealPerBuildingLevelPerHour >= 0
            && c.Provisions.HungerDefenceMultiplier is > 0 and <= 1
            && c.Provisions.HungerProductionMultiplier is > 0 and <= 1,
        "GameConfig.Provisions needs a non-negative meal rate and hunger multipliers in (0, 1].")
    .Validate(c => c.Combat.HeroHealthScale > 0, "GameConfig.Combat.HeroHealthScale must be positive — otherwise every hero in a battle is wounded.")
    .Validate(c => c.Shop.Banners.All(b => b.WindowDays is null or > 0), "GameConfig.Shop.Banners WindowDays must be positive when set.")
    .Validate(c => c.Dungeons.RefillPricesGems.All(p => p > 0) && c.Dungeons.RefillPricesGems.Zip(c.Dungeons.RefillPricesGems.Skip(1)).All(p => p.First <= p.Second),
        "GameConfig.Dungeons.RefillPricesGems must be positive and must not fall from one refill to the next.")
    .Validate(c => new[] { c.Dungeons.MaxCritChance, c.Dungeons.MaxLifesteal, c.Dungeons.MaxDamageReduction, c.Dungeons.MaxBlockChance,
            c.Dungeons.BaseBlockPower, c.Dungeons.MaxBlockPower, c.Dungeons.MaxWard, c.Dungeons.MaxAttackSpeed,
            c.Dungeons.MaxCooldownReduction }.All(v => v is >= 0 and < 1),
        "GameConfig.Dungeons stat caps and BaseBlockPower must be shares in [0, 1) — a cap of 1 would make a hero immortal or always critical.")
    .Validate(c => c.HeroSettings.GarrisonDefenders > 0, "GameConfig.HeroSettings.GarrisonDefenders must be positive — a village always has heroes to defend it.")
    .Validate(c => c.HeroSettings.MaxHeroesPerMarch is >= 1 and <= EmpireIdle.Application.Marches.Validators.SendMarchCommandValidator.MaxHeroIds,
        "GameConfig.HeroSettings.MaxHeroesPerMarch must be at least 1 and within the request limit — every march needs a hero.")
    .Validate(c => c.Dungeons.WardTurns > 0, "GameConfig.Dungeons.WardTurns must be positive — a ward shield has to last at least one turn.")
    .Validate(c => c.Dungeons.AutoHealBelowShare is > 0 and <= 1, "GameConfig.Dungeons.AutoHealBelowShare must be a share within (0; 1].")
    .Validate(c => c.Dungeons.MaxRoundsPerWave > 0, "GameConfig.Dungeons.MaxRoundsPerWave must be positive — otherwise every battle times out on its first turn.")
    .Validate(c => c.RealtimeBattle.TickMilliseconds > 0 && c.RealtimeBattle.MaxBattleSeconds * 1000 >= c.RealtimeBattle.TickMilliseconds,
        "GameConfig.RealtimeBattle needs a positive tick that fits into MaxBattleSeconds.")
    .Validate(c => c.RealtimeBattle.MeleeApproachSeconds >= 0 && c.RealtimeBattle.RangedApproachSeconds >= 0 && c.RealtimeBattle.LineAdvanceSeconds >= 0
            && c.RealtimeBattle.MeleeApproachSeconds < c.RealtimeBattle.MaxBattleSeconds && c.RealtimeBattle.RangedApproachSeconds < c.RealtimeBattle.MaxBattleSeconds
            && c.RealtimeBattle.LineAdvanceSeconds < c.RealtimeBattle.MaxBattleSeconds,
        "GameConfig.RealtimeBattle approach and line advance times must be non-negative and shorter than the battle.")
    .Validate(c => c.RealtimeBattle.DefensePerHalfDamage > 0, "GameConfig.RealtimeBattle.DefensePerHalfDamage must be positive — otherwise any defense blocks every hit.")
    .Validate(c => new[] { c.RealtimeBattle.HeroHealthScale, c.RealtimeBattle.ConvoyAttackScale, c.RealtimeBattle.ConvoyHealthScale, c.RealtimeBattle.ConvoyDefenseScale }.All(v => v > 0),
        "GameConfig.RealtimeBattle hero and convoy scales must be positive — a fighter without health or attack never ends a battle.")
    .Validate(c => c.RealtimeBattle.HeroAttackIntervals.Values.Concat(c.RealtimeBattle.UnitAttackIntervals.Values).All(v => v > 0),
        "GameConfig.RealtimeBattle attack intervals must be positive.")
    .Validate(c => c.RealtimeBattle.TypeAdvantageMultiplier >= 1, "GameConfig.RealtimeBattle.TypeAdvantageMultiplier must be at least 1 — below it the advantage turns into a weakness.")
    .Validate(c => c.RealtimeBattle.SecondsPerTurn > 0 && c.RealtimeBattle.WardSeconds > 0,
        "GameConfig.RealtimeBattle.SecondsPerTurn and WardSeconds must be positive.")
    .Validate(c => c.RealtimeBattle.PoisonTickSeconds > 0 && c.RealtimeBattle.PoisonTickSeconds * 1000 >= c.RealtimeBattle.TickMilliseconds,
        "GameConfig.RealtimeBattle.PoisonTickSeconds must be positive and not shorter than a tick.")
    .Validate(c => new[] { c.RealtimeBattle.FirstCastShare, c.RealtimeBattle.AoeShare }.All(v => v is > 0 and <= 1),
        "GameConfig.RealtimeBattle.FirstCastShare and AoeShare must be shares in (0, 1].")
    .Validate(c => new[] { c.RealtimeBattle.CooldownReductionPerTurn, c.RealtimeBattle.MaxCooldownReduction }.All(v => v is >= 0 and < 1) && c.RealtimeBattle.MaxAttackSpeed >= 0,
        "GameConfig.RealtimeBattle cooldown reduction must be a share in [0, 1) — a full one would cast skills every tick.")
    .Validate(c => c.RealtimeBattle.SquadSize > 0, "GameConfig.RealtimeBattle.SquadSize must be positive.")
    .Validate(c => c.RealtimeBattle.HeroLines.Values.All(line => line >= 0), "GameConfig.RealtimeBattle.HeroLines counts lines from 0 — the front.")
    .Validate(c => c.Tower.MaxFloor >= 1 && c.Tower.RequiresMainBuildingLevel >= 1, "GameConfig.Tower needs at least one floor and a town hall level from 1.")
    .Validate(c => c.Tower.BossEvery >= 1 && c.Tower.BossHealthScale >= 1, "GameConfig.Tower.BossEvery must be positive and BossHealthScale at least 1 — a boss is never weaker than a plain hero.")
    .Validate(c => c.Combat.WoundedShareMin >= 0 && c.Combat.WoundedShareMin <= c.Combat.WoundedShareMax
            && c.Combat.RecoverableShare >= 0 && c.Combat.WoundedShareMax + c.Combat.RecoverableShare <= 1,
        "GameConfig.Combat needs 0 ≤ WoundedShareMin ≤ WoundedShareMax and WoundedShareMax + RecoverableShare ≤ 1 — otherwise the hospital takes in more units than were lost.")
    .Validate(c => c.Combat.NoLossShareThreshold is >= 0 and < 1, "GameConfig.Combat.NoLossShareThreshold must be a share within [0; 1).")
    .Validate(c => c.Combat.RecoveryWindowHours > 0 && c.Combat.NewbieShieldTownHallLevel >= 0,
        "GameConfig.Combat.RecoveryWindowHours must be positive and NewbieShieldTownHallLevel non-negative.")
    .Validate(c => new[] { c.Combat.AttackerWinLosses, c.Combat.AttackerLossLosses, c.Combat.DefenderWinLosses, c.Combat.DefenderLossLosses }
            .All(b => b.Min >= 0 && b.Min <= b.Max && b.Max <= 1),
        "GameConfig.Combat loss bands must satisfy 0 ≤ Min ≤ Max ≤ 1.")
    .Validate(c => c.Combat.CityFall is { DefeatsToEvict: >= 1, FirstDefeatRandomBuildings: >= 0, NextDefeatRandomBuildings: >= 0, RepairHours: > 0, ShieldHours: >= 0 }
            && c.Combat.CityFall.DamagedProductionMultiplier is >= 0 and <= 1
            && c.Combat.CityFall.DefenceLossPerDamage is >= 0 and <= 1
            && c.Combat.CityFall.RepairCostShare >= 0,
        "GameConfig.Combat.CityFall needs DefeatsToEvict ≥ 1, positive RepairHours, non-negative counts and costs, and multipliers within [0; 1].")
    .Validate(c => c.Clan.MaxHelpShareWithTechnologies >= c.Clan.MaxHelpShare && c.Clan.MaxHelpShareWithTechnologies < 1,
        "GameConfig.Clan.MaxHelpShareWithTechnologies must be at least MaxHelpShare and below 1 — help must never erase a whole timer.")
    .Validate(c => c.Clan.HelpSharePerPlayer > 0 && c.Clan.MaxHelpShare is > 0 and <= 1 && c.Clan.MaxHelpShare >= c.Clan.HelpSharePerPlayer,
        "GameConfig.Clan needs 0 < HelpSharePerPlayer ≤ MaxHelpShare ≤ 1 — otherwise help is broken or cuts more than the whole timer.")
    .Validate(c => c.Clan.HelpRequestLifetimeHours > 0 && c.Clan.RequestLifetimeHours > 0 && c.Clan.RejectedCooldownHours >= 0 && c.Clan.LeaderInactivityDays > 0,
        "GameConfig.Clan lifetimes and LeaderInactivityDays must be positive (the rejection cooldown may be zero) — a zero inactivity would demote every leader daily.")
    .Validate(c => c.Dungeons is { MaxLevel: >= 1, TeamSize: >= 1, BaseWaves: >= 1 } && c.Dungeons.RegenHours > 0,
        "GameConfig.Dungeons needs at least one level, team slot and wave, and a positive RegenHours.")
    .Validate(c => c.Dungeons.DefenseSoftening > 0 && c.Dungeons.MinDamageShare is > 0 and <= 1
            && c.Dungeons.BaseCritChance is >= 0 and < 1 && c.Dungeons.CritMultiplier >= 1,
        "GameConfig.Dungeons needs positive DefenseSoftening, MinDamageShare within (0; 1], BaseCritChance within [0; 1) and CritMultiplier ≥ 1.")
    .Validate(c => c.Units.All(u => u.BaseTrainSeconds > 0 && u.TrainTimeGrowth >= 1 && u.LevelUpCostGrowth >= 1 && u.RecoverCostGems >= 0),
        "GameConfig.Units need a positive BaseTrainSeconds, growths of at least 1 and a non-negative RecoverCostGems.")
    .Validate(c => c.Buildings.All(b => b.BaseProductionPerMinute >= 0 && b.BaseStorage >= 0 && b.BaseBuildMinutes >= 0
            && (b.BuildTimeGrowth == 0 || b.BuildTimeGrowth >= 1) && b.EarlyTaxStrength >= 0 && b.EarlyTaxDecay > 0),
        "GameConfig.Buildings production, storage and build time cannot be negative, BuildTimeGrowth is 0 or at least 1, and the early tax needs a non-negative strength and a positive decay.")
    .Validate(c => c.Shop.GemPacks.All(p => p.Gems > 0 && p.PriceCents > 0 && p.BonusPercent >= 0),
        "GameConfig.Shop.GemPacks need positive Gems and PriceCents and a non-negative BonusPercent — Stripe refuses a free checkout.")
    .Validate(c => c.Monetization.HealGemsPerUnit >= 0, "GameConfig.Monetization.HealGemsPerUnit cannot be negative.")
    .Validate(c => c.Monetization.HealResourceCostShare is > 0 and <= 1,
        "GameConfig.Monetization.HealResourceCostShare must be a share within (0; 1] — healing for free or above a new unit makes no sense.")
    .Validate(c => new[] { c.Rating.PointsPerMonster, c.Rating.PointsPerBattleWon, c.Rating.PointsPerQuest, c.Rating.PointsPerContribution }.All(p => p >= 0),
        "GameConfig.Rating activity points cannot be negative.")
    .Validate(c => c.Map.Terrains.All(t => t.MoveCost > 0), "GameConfig.Map.Terrains MoveCost must be positive — a march over it would take no time.")
    .Validate(c => c.Map.TravelSpeedMultiplier > 0, "GameConfig.Map.TravelSpeedMultiplier must be above zero.")
    .Validate(c => c.Beasts.TameTravelSpeedMultiplier > 0, "GameConfig.Beasts.TameTravelSpeedMultiplier must be above zero.")
    .Validate(c => c.MaxUnitLevel >= 1, "GameConfig.MaxUnitLevel must be at least 1 — no unit could be trained.")
    .Validate(c => c.Map.Geometry.RingsAtFirstLevel is > 0 and <= 1,
        "GameConfig.Map.Geometry.RingsAtFirstLevel must be within (0; 1] — it is the share of the full ring width on level 1.")
    .Validate(c => c.Map.Evolution.DensityThreshold is > 0 and <= 1,
        "GameConfig.Map.Evolution.DensityThreshold must be within (0; 1] — it is a share of the fog area.")
    .Validate(c => c.Monsters.All(m => m.MinLevel >= 1 && m.MaxLevel >= m.MinLevel && m.UnitGrowth >= 1 && m.RewardGrowth >= 1),
        "GameConfig.Monsters need 1 ≤ MinLevel ≤ MaxLevel and UnitGrowth/RewardGrowth of at least 1 — a stronger monster must not get weaker or poorer.")
    .Validate(c => c.Dungeons.Dungeons.All(d => d.Waves.All(e => e.Wave >= 1)),
        "GameConfig.Dungeons wave enemies need Wave of at least 1 — wave 1 is the first fight.")
    .Validate(c => c.Heroes.All(h => h.StatGrowth.Values.All(g => g >= 0)),
        "GameConfig.Heroes StatGrowth cannot be negative — a hero must not weaken with level.")
    .Validate(c => c.Shop.GemPacks.All(p => !string.IsNullOrWhiteSpace(p.Key))
            && c.Shop.GemPacks.Select(p => p.Key).Distinct().Count() == c.Shop.GemPacks.Count,
        "GameConfig.Shop.GemPacks need unique non-empty keys — checkout finds a pack by its key.")
    .Validate(c => c.Buildings.Where(b => b.Upgradable).All(b => b.UpgradeCostGrowth >= 1),
        "GameConfig.Buildings: an upgradable building needs UpgradeCostGrowth of at least 1 — 0 makes upgrades free, below 1 cheaper with level.")
    .Validate(c => c.Map.ImpassableMoveMultiplier >= 1,"GameConfig.Map.ImpassableMoveMultiplier must be at least 1 — an impassable cell is never faster than a passable one.")
    .Validate(c => c.Retention is { BattleReportDays: > 0, ScoutReportDays: > 0, FinishedDungeonRunDays: > 0, ClosedMarketListingDays: > 0, ResolvedClanRequestDays: > 0, ExpiredEffectHours: > 0 },
        "GameConfig.Retention days must all be positive — a zero would delete history the moment it is written.")
    .ValidateOnStart();

builder.Services.AddOptions<JwtSettings>()
    .Bind(builder.Configuration.GetSection(nameof(JwtSettings)))
    .Validate(s => !string.IsNullOrWhiteSpace(s.Issuer) && !string.IsNullOrWhiteSpace(s.Audience),
        "JwtSettings.Issuer and Audience are required — tokens without them pass any validator that skips the check.")
    .Validate(s => s.AccessTokenExpirationMinutes > 0 && s.RefreshTokenExpirationDays > 0,
        "JwtSettings token lifetimes must be positive — a zero lifetime logs everyone out instantly.")
    .ValidateOnStart();

// Знімки конфігу для сінглтонів — читаються тут, використовуються нижче
var gameConfig = builder.Configuration.GetSection("GameConfig").Get<GameConfig>()
    ?? throw new InvalidOperationException("GameConfig section is missing or invalid.");

var jwtSettings = builder.Configuration.GetSection(nameof(JwtSettings)).Get<JwtSettings>()
    ?? throw new InvalidOperationException("JWT settings not configured.");

// HS256 з коротким ключем падає на першому логіні, а не на старті
if (Encoding.UTF8.GetByteCount(jwtSettings.Secret) < 32)
    throw new InvalidOperationException("JwtSettings.Secret must be at least 32 bytes for HS256.");

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("ConnectionString 'DefaultConnection' not found. Check User Secrets.");

var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? throw new InvalidOperationException("Cors:AllowedOrigins is not configured.");

//  2. ДОМЕННІ СЕРВІСИ
//  Усі через фабрику (sp => new ...): без цього об'єкт створюється
//  в момент реєстрації й падає раніше за ValidateOnStart.

builder.Services.AddSingleton(sp => new GameCatalog(gameConfig));

// Каталог — і з ним міжсекційна валідація — будується на старті, а не на першому запиті
builder.Services.AddHostedService<GameCatalogStartupCheck>();
builder.Services.AddSingleton(sp => new TerrainGenerator(gameConfig.Map));
builder.Services.AddSingleton(sp => new CasualtySplitter(gameConfig.Combat));
builder.Services.AddSingleton(sp => new SpeedUpCalculator(gameConfig.Monetization));
builder.Services.AddSingleton(sp => new VipProgression(gameConfig.Monetization));
builder.Services.AddSingleton(sp => new PersonalTechnologies(gameConfig.Technologies.Personal));
builder.Services.AddSingleton(sp => new ClanTechnologies(gameConfig.Technologies.Clan));
builder.Services.AddSingleton(sp => new ClanShop(gameConfig.Technologies.Clan.Shop));
builder.Services.AddSingleton(sp => new CombatCalculator(gameConfig.Combat, sp.GetRequiredService<GameCatalog>()));
builder.Services.AddSingleton(sp => new MonsterArmyBuilder(sp.GetRequiredService<GameCatalog>()));
builder.Services.AddSingleton(sp => new MonsterSpawner(sp.GetRequiredService<TerrainGenerator>(), gameConfig.Map, sp.GetRequiredService<GameCatalog>(), sp.GetRequiredService<WorldGeometry>(), sp.GetRequiredService<IRandomSource>()));
builder.Services.AddSingleton(sp => new MarchCalculator(sp.GetRequiredService<TerrainGenerator>(), sp.GetRequiredService<GameCatalog>()));
builder.Services.AddSingleton(sp => new SettlementPlacer(sp.GetRequiredService<TerrainGenerator>(), sp.GetRequiredService<WorldGeometry>(), sp.GetRequiredService<IRandomSource>()));
builder.Services.AddSingleton(sp => new WorldGeometry(gameConfig.Map));
builder.Services.AddSingleton(sp => new HeroProgression(gameConfig.HeroSettings));
builder.Services.AddSingleton(sp => new HeroSkills(gameConfig.HeroSettings));
builder.Services.AddSingleton(sp => new HeroConvoys(gameConfig.HeroSettings));
builder.Services.AddSingleton(sp => new EquipmentFit(sp.GetRequiredService<GameCatalog>()));
builder.Services.AddSingleton(sp => new TrainingCampRules(gameConfig.HeroSettings.TrainingCamp));
builder.Services.AddSingleton(sp => new HeroCombatModifiers(sp.GetRequiredService<GameCatalog>()));
builder.Services.AddSingleton(sp => new MasteryRules(gameConfig.Equipment));
builder.Services.AddSingleton(sp => new ArtifactProgression(gameConfig.Equipment));
builder.Services.AddSingleton(sp => new ArtifactRoller(gameConfig.Equipment));
builder.Services.AddSingleton(sp => new BannerRoller(gameConfig.Shop));
builder.Services.AddSingleton(sp => new BattleEngine(gameConfig.Dungeons));
builder.Services.AddSingleton(sp => new BattleBuilder(gameConfig.Dungeons));
builder.Services.AddSingleton(sp => new RealtimeBattleEngine(gameConfig.RealtimeBattle));
builder.Services.AddSingleton(sp => new TowerFloors(sp.GetRequiredService<GameCatalog>()));
builder.Services.AddSingleton(sp => new TowerRewards(gameConfig.Tower));
builder.Services.AddSingleton(sp => new HeroStats(sp.GetRequiredService<HeroProgression>(), sp.GetRequiredService<GameCatalog>()));
builder.Services.AddSingleton(sp => new MarketPricing(gameConfig));
builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddSingleton<DefenceLossAllocator>();
builder.Services.AddSingleton<BattleResolver>();
builder.Services.AddSingleton<VillageCapacities>();
builder.Services.AddSingleton<VillageStatus>();
builder.Services.AddSingleton<BeastTaming>();
builder.Services.AddSingleton<BeastProgression>();
builder.Services.AddSingleton<ClanTerritoryRules>();
builder.Services.AddSingleton<CityFallRules>();
builder.Services.AddSingleton<PlunderCalculator>();

//  3. ЗАСТОСУНОК І ІНФРАСТРУКТУРА
//  Сценарії, MediatR і квести — AddApplication; БД, репозиторії, Identity, Outbox — AddInfrastructure.

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);

//  4. КОНТЕКСТ ЗАПИТУ
//  Хто робить запит і в якому світі. Читається з JWT-клеймів.

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentPlayer, CurrentPlayer>();
builder.Services.AddScoped<IRequestContext, RequestContext>();
builder.Services.AddScoped<IServerContext, ServerContext>();

//  5. АУТЕНТИФІКАЦІЯ ТА АВТОРИЗАЦІЯ

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtSettings.Issuer,
            ValidAudience = jwtSettings.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSettings.Secret))
        };

        // SignalR не вміє слати заголовки при handshake — токен приходить у query string
        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];
                var path = context.HttpContext.Request.Path;

                if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
                    context.Token = accessToken;

                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization(options =>
{
    // Усе, що явно не позначене [AllowAnonymous], вимагає автентифікації.
    // Забути [Authorize] на новому контролері тепер безпечно.
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});

//  6. ЗАХИСТ ПЕРИМЕТРА

// За reverse-proxy RemoteIpAddress — це проксі; без цього всі гравці = один IP
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

    // Довіряти лише своєму проксі: інакше X-Forwarded-For підробляється
    foreach (var proxy in builder.Configuration.GetSection("KnownProxies").Get<string[]>() ?? [])
        options.KnownProxies.Add(System.Net.IPAddress.Parse(proxy));
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // Логін і реєстрація — окремо й жорстко, але ПО КЛІЄНТУ:
    // AddFixedWindowLimiter дав би один глобальний лічильник — 10 чужих спроб
    // блокували б логін усім
    options.AddPolicy("auth", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    // Ротація токенів — окремо від логіну: 512-бітний токен перебором не підібрати, а за
    // одним IP (NAT, кілька вкладок) оновлюються десятки сесій. Лише стеля від зацикленого клієнта
    options.AddPolicy("refresh", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 120,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    // Решта API — по гравцю, а за його відсутності по IP. Ліміт — від активної
    // сесії, а не від бота: збір з усіх будівель, серія роллів і кілька екранів
    // із таймерами за хвилину дають далеко за сотню запитів
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.User.FindFirst("playerId")?.Value
                ?? context.Connection.RemoteIpAddress?.ToString()
                ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 600,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});

const string FrontendCors = "FrontendCors";

builder.Services.AddCors(options =>
    options.AddPolicy(FrontendCors, policy =>
        policy.WithOrigins(allowedOrigins)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials()));

//  7. ФОНОВІ ЗАДАЧІ

//  Hangfire живе в тій самій PostgreSQL базі
// У тестах не піднімається взагалі: Hangfire кешує LoggerFactory у статичному
// GlobalJobFilters, а WebApplicationFactory будує хост двічі — статика від
// першого хоста переживає його disposal і падає ObjectDisposedException.
// Прибрати IHostedService недостатньо: падає резолвер IJobFilterProvider.
if (!builder.Environment.IsEnvironment("Testing"))
{
    // Без ретраїв: усі джоби повторювані, наступний прогін прийде за розкладом. Стандартні 10 спроб
    // лише множили б очікувачів на лок, що займають пул воркерів
    builder.Services.AddHangfire(config => config
        .UsePostgreSqlStorage(options => options.UseNpgsqlConnection(connectionString))
        .UseFilter(new AutomaticRetryAttribute { Attempts = 0 }));

    builder.Services.AddHangfireServer();
    builder.Services.AddHostedService<RecurringJobScheduler>();
    builder.Services.AddHostedService<MarchArrivalLoop>();
}

// Раннер створює scope на кожен активний світ — без нього
// query-фільтри не мають що застосувати у фоновому контексті
builder.Services.AddScoped<ServerJobRunner>();
builder.Services.AddScoped<TimerScanJob>();
builder.Services.AddScoped<MonsterSpawnJob>();
builder.Services.AddScoped<OutboxMaintenanceJob>();
builder.Services.AddScoped<DailyQuestResetJob>();
builder.Services.AddScoped<ServerEvolutionJob>();
builder.Services.AddScoped<RatingRecalculationJob>();
builder.Services.AddScoped<ServerQuestTotalsJob>();
builder.Services.AddScoped<ClanLeadershipJob>();
builder.Services.AddScoped<ChatRetentionJob>();
builder.Services.AddScoped<MailRetentionJob>();
builder.Services.AddScoped<MarchRetentionJob>();
builder.Services.AddScoped<HistoryRetentionJob>();
builder.Services.AddScoped<MarketExpiryJob>();
builder.Services.AddScoped<FoodUpkeepJob>();
builder.Services.AddScoped<MarketPricesJob>();

//  8. ВЕБ-ШАР

builder.Services.AddControllers().ConfigureApiBehaviorOptions(options =>
{
    // Кривий JSON чи невідомий enum відсікає ще прив'язка моделі, до FluentValidation.
    // Відповідь та сама, але з errorCode: клієнт розгалужується за ним, не за текстом
    var standard = options.InvalidModelStateResponseFactory;

    options.InvalidModelStateResponseFactory = context =>
    {
        var result = standard(context);

        if (result is ObjectResult { Value: ProblemDetails problem })
            problem.Extensions["errorCode"] = "Validation";

        return result;
    };
})
// Enum на дроті — іменем, а не числом (рішення 16.11.2026): клієнт отримує з OpenAPI перелік назв,
// і значення, вставлене посеред enum, не зсуває чужі таблиці «число → назва»
.AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

// Події хаба — тим самим форматом, що й відповіді API
builder.Services.AddSignalR()
    .AddJsonProtocol(options => options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddScoped<IGameNotifier, SignalRGameNotifier>();

builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
builder.Services.AddProblemDetails();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "EmpireIdle API",
        Version = "v1",
        Description = "Browser-based idle empire builder game API"
    });

    // Стабільний operationId: із нього генератор робить ім'я методу клієнта.
    // Без нього Swashbuckle лишає порожньо, і назви залежать від маршруту
    options.CustomOperationIds(api => api.ActionDescriptor is ControllerActionDescriptor descriptor
        ? $"{descriptor.ControllerName}_{descriptor.ActionName}"
        : null);

    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Введи JWT токен (без слова Bearer)"
    });

    options.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("Bearer", document)] = []
    });

    options.OperationFilter<IdempotencyHeaderFilter>();
    // Без цього кожен рядок у схемі позначений nullable, і типи клієнта
    // перетворюють будь-яке поле на "може не прийти"
    options.SupportNonNullableReferenceTypes();
    options.SchemaFilter<RequiredPropertiesSchemaFilter>();
});

var app = builder.Build();

//  9. КОНВЕЄР ЗАПИТУ
//  Порядок критичний: кожен наступний крок покладається на попередній.

// Найперший: далі всі бачать реальний IP клієнта, а не проксі
app.UseForwardedHeaders();

// Специфікацію віддаємо і в Testing: з неї генеруються типи фронту
// й на ній тримається тест на розходження контракту. UI лишається в dev
if (!app.Environment.IsProduction())
    app.UseSwagger();

if (app.Environment.IsDevelopment())
{
    app.UseSwaggerUI(options =>
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "EmpireIdle API v1"));

    // AllowAnonymous обходить FallbackPolicy — доступ вирішує сам фільтр
    app.MapHangfireDashboard("/hangfire", new DashboardOptions
    {
        Authorization = [new HangfireDashboardAuthorizationFilter()]
    }).AllowAnonymous();

    // Сід дев-акаунта. Поза Development маршруту не існує взагалі
    app.MapPost("/api/dev/seed/{playerId:guid}", async (Guid playerId, IMediator mediator, CancellationToken cancellationToken) =>
    {
        await mediator.Send(new SeedDevAccountCommand(playerId), cancellationToken);
        return Results.NoContent();
    }).RequireAuthorization();

    // Оголошення світу. Адмінського інструменту ще немає — публікація лише в розробці
    app.MapPost("/api/dev/announcements", async (EmpireIdle.API.DTOs.PublishAnnouncementRequest request, IMediator mediator,
        CancellationToken cancellationToken)
        => Results.Ok(await mediator.Send(new EmpireIdle.Application.Mail.Commands.PublishAnnouncementCommand(
            request.Kind, request.Title, request.Body, request.ExpiresAt), cancellationToken))).RequireAuthorization();

    // Перегенерація мапи після зміни насіння чи ваг місцевості: монстри заново, села — на придатні клітини
    app.MapPost("/api/dev/reset-map", async (IMediator mediator, IServerContext serverContext, CancellationToken cancellationToken)
        => Results.Ok(await mediator.Send(new ResetMapCommand(serverContext.ServerId), cancellationToken))).RequireAuthorization();
}
else
{
    app.UseHttpsRedirection();
}

app.UseExceptionHandler();
app.UseCors(FrontendCors);

app.UseAuthentication();

// ПІСЛЯ автентифікації: до неї User порожній і партиція завжди падала на IP
app.UseRateLimiter();

app.UseAuthorization();

app.MapControllers();
// Токен перевіряється лише на підключенні: без цього сокет із протухлим (чи вкраденим) JWT
// жив би й отримував особисті події безкінечно. Обрив одразу при виході з акаунта — окрема задача
app.MapHub<GameHub>("/hubs/game", options => options.CloseOnAuthenticationExpiration = true);

app.Run();

/// <summary>Точка входу — public для WebApplicationFactory у тестах.</summary>
public partial class Program { }
