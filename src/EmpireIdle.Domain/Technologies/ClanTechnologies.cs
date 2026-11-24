using EmpireIdle.Domain.Services;
using EmpireIdle.Domain.Services.Config;

namespace EmpireIdle.Domain.Technologies
{
    /// <summary>
    /// Кланові технології (рішення 28.10.2026): дерево, очки підношень на рівень, ціна спроби
    /// ресурсом, ціна gems-підношення за добу і кланові монети з випадковим множником.
    /// </summary>
    public class ClanTechnologies
    {
        private readonly ClanTechnologiesConfig _config;

        public ClanTechnologies(ClanTechnologiesConfig config)
        {
            _config = config;
            Tree = new TechnologyTree(config.Tiers, config.Nodes, TierUnlockRule.LastLayerStarted);
        }

        public TechnologyTree Tree { get; }

        public ClanOfferingConfig Offering => _config.Offering;

        public ClanShopConfig Shop => _config.Shop;

        /// <summary>Очки рівня: база × множник тіру × ріст ряду^(ряд−1) × ріст рівня^(рівень−1), з округленням.</summary>
        public int Points(int tier, TechnologyNodeConfig node, int level)
        {
            var tierConfig = Tree.Tier(tier)
                ?? throw new ArgumentOutOfRangeException(nameof(tier), tier, "No such technology tier.");
            var rounding = Math.Max(_config.PointsRounding, 1);

            var raw = _config.BasePoints
                      * tierConfig.PointsMultiplier
                      * Math.Pow(_config.RowGrowth, node.Row - 1)
                      * Math.Pow(_config.LevelGrowth, Math.Max(level, 1) - 1);

            return (int)Math.Max(rounding, Math.Round(raw / rounding) * rounding);
        }

        /// <summary>
        /// Ціна однієї спроби у вузол на тірі (рішення 12.11): база × множник тіру × курс ресурсу вузла,
        /// з округленням. Ратуша гравця на ціну не впливає. null — вузол не має ціненого ресурсу.
        /// </summary>
        public ResourceCost? AttemptCost(int tier, TechnologyNodeConfig node) => Cost(tier, node.Resource);

        /// <summary>
        /// Бездонна технологія (рішення 24.11.2026): одна на все дерево, відкривається, коли вивчене все дерево
        /// на всіх тірах. Рівнів і ефектів не має — підношення в неї дає лише монети, внесок і денні пороги,
        /// тож магазин клану не відмирає для найактивніших.
        /// </summary>
        public const string EndlessNode = "endless";

        /// <summary>Чи вивчене все дерево: кожен вузол на кожному тірі на найвищому рівні.</summary>
        public bool TreeComplete(IReadOnlyDictionary<string, int> levels)
            => Tree.Tiers.All(tier => Tree.Nodes.All(node => TechnologyTree.LevelOf(levels, tier.Tier, node.Key) >= node.Levels));

        /// <summary>Ціна спроби в бездонну технологію обраним ресурсом — як у вузла останнього тіру; null — ресурс без курсу.</summary>
        public ResourceCost? EndlessCost(string resource) => Cost(Tree.Tiers.Count, resource);

        /// <summary>Ресурси, якими можна підносити в бездонну технологію, — усі з курсом.</summary>
        public IEnumerable<string> EndlessResources => _config.Offering.ResourceRates.Keys;

        private ResourceCost? Cost(int tier, string? resource)
        {
            var offering = _config.Offering;

            if (Tree.Tier(tier) is not { } tierConfig || resource is null
                || !offering.ResourceRates.TryGetValue(resource, out var rate))
                return null;

            var rounding = Math.Max(offering.CostRounding, 1);
            var raw = offering.AttemptCost * tierConfig.AttemptCostMultiplier * rate;

            return new ResourceCost
            {
                Resource = resource,
                Amount = (int)Math.Max(rounding, Math.Round(raw / rounding, MidpointRounding.AwayFromZero) * rounding)
            };
        }

        /// <summary>Стеля спроб гравця: базова плюс технологія клану.</summary>
        public int MaxAttempts(IReadOnlyDictionary<string, int> levels)
            => _config.Offering.MaxAttempts + (int)Tree.Bonuses(levels).Of(TechnologyStat.OfferingAttempts);

        /// <summary>Ціна n-го (від 1) gems-підношення за добу UTC: база × ріст^(номер партії від нуля).</summary>
        public int GemOfferingPrice(int nth)
        {
            var offering = _config.Offering;
            var batch = (Math.Max(nth, 1) - 1) / Math.Max(offering.GemPriceBatch, 1);

            return (int)(offering.GemPriceBase * Math.Pow(offering.GemPriceGrowth, batch));
        }

        /// <summary>Пороги денного внеску, які перетинає зростання денної суми гравця з before до after.</summary>
        public IEnumerable<ClanDailyRewardConfig> DailyRewardsCrossed(int before, int after)
            => _config.DailyContributionRewards.Where(reward => before < reward.Points && reward.Points <= after);

        /// <summary>
        /// Монети за одне підношення: база × множник із таблиці ваг, потім × (1 + бонус монет клану).
        /// </summary>
        public int RollCoins(IRandomSource random, double coinBonus)
        {
            // Без таблиці множників монети йдуть за базою, але кидок однаково робиться
            var multiplier = WeightedPick.ByFraction(_config.Coins.Multipliers, m => m.Weight, random, fallback: null)?.Multiplier ?? 1;

            return (int)Math.Round(_config.Coins.BaseAmount * multiplier * (1 + Math.Max(coinBonus, 0)));
        }
    }
}
