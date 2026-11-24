import { useEffect, useState } from "react";
import MarketTabs from "../components/shell/MarketTabs";
import { useLocation } from "react-router-dom";
import ErrorBanner from "../components/ErrorBanner";
import ItemIcon from "../components/inventory/ItemIcon";
import KeyChests from "../components/lootboxes/KeyChests";
import { LootboxDrops, LootboxOdds, WeaponChestContents } from "../components/lootboxes/LootboxPanels";
import { useSession } from "../hooks/useSession";
import type { LootboxDrop, ShopItemView } from "../lib/apiTypes";
import { useBuyLootbox, useLootboxPity } from "../lib/queries/lootboxes";
import { useBuyShopItem, useCheckout, useShop } from "../lib/queries/shop";
import { useWallet } from "../lib/queries/wallet";
import { rarityLabel, rarityStyle } from "../lib/rarity";
import { formatMoment, formatNumber } from "../lib/format";
import { latestError } from "../lib/latestError";
import { GameScreen } from "../components/game/GameUi";
import { t } from "i18next";

const TYPES = ["evolution", "boost", "resources", "teleport", "scoutveil", "feed", "lootbox", "weaponchest", "chestkey"] as const;

function typeLabel(type: string): string {
  return (TYPES as readonly string[]).includes(type) ? t(`items:shopType.${type as (typeof TYPES)[number]}`) : type;
}

function price(cents: number, currency: string): string {
  return formatNumber(cents / 100, { style: "currency", currency: currency.toUpperCase() });
}

interface OfferProps {
  offer: ShopItemView;
  gems: number;
  busy: boolean;
  /** Лічильник гарантії скрині; undefined — не скриня або ще не приїхав. */
  pitySince?: number;
  onBuy: (count: number) => void;
}

function Offer({ offer, gems, busy, pitySince, onBuy }: OfferProps) {
  const [count, setCount] = useState(1);
  const safeCount = Math.min(offer.maxPerPurchase, Math.max(1, count));
  const total = offer.priceGems * safeCount;

  return (
    <div id={offer.itemKey} className="scroll-mt-4 rounded-xl border border-[#335c9a] bg-[#1d3b6f] p-3 target:ring-2 target:ring-violet-400">
      <div className="flex gap-3">
        <ItemIcon itemKey={offer.itemKey} type={offer.type} rarity={offer.rarity} size={48} />
        <div className="min-w-0 flex-1">
          <div className="flex items-baseline justify-between gap-2">
            <span className="truncate font-medium text-white">{offer.displayName}</span>
            <span className="rounded-full bg-violet-500/25 px-2 py-0.5 text-xs text-violet-200">💎 {offer.priceGems}</span>
          </div>
          <div className="mt-1 flex items-center gap-1 text-xs">
            <span className={`rounded px-2 py-0.5 ${rarityStyle(offer.rarity)}`}>{rarityLabel(offer.rarity)}</span>
            <span className="text-sky-100/70">{typeLabel(offer.type)}</span>
            {/* Предмет апу тіру продається лише вікном (GDD §6.1) — кажемо, доки, щоб не прогавили */}
            {offer.onSaleUntil != null && (
              <span className="rounded bg-amber-500/25 px-2 py-0.5 text-amber-200">
                {t("items:shop.onSaleUntil", { until: formatMoment(offer.onSaleUntil) })}
              </span>
            )}
          </div>
        </div>
      </div>

      {offer.description !== "" && <p className="mt-2 text-sm text-slate-200">{offer.description}</p>}

      {offer.type === "lootbox" && <LootboxOdds itemKey={offer.itemKey} since={pitySince} dark />}
      {offer.type === "weaponchest" && <WeaponChestContents itemKey={offer.itemKey} dark />}

      <div className="mt-3 flex items-center gap-2">
        {offer.maxPerPurchase > 1 && (
          <>
            <input
              type="number"
              min={1}
              max={offer.maxPerPurchase}
              value={safeCount}
              onChange={(event) => setCount(Number(event.target.value))}
              className="w-16 rounded-lg border border-[#4a72b0] px-2 py-1 text-sm"
            />
            {/* Скільки дозволяє і пропозиція, і гаманець */}
            <button
              type="button"
              onClick={() => setCount(Math.max(1, Math.min(offer.maxPerPurchase, Math.floor(gems / offer.priceGems))))}
              className="text-sm text-sky-200 hover:underline"
            >
              {t("items:shop.max")}
            </button>
          </>
        )}
        <button
          type="button"
          onClick={() => onBuy(safeCount)}
          disabled={busy || gems < total}
          className="ml-auto rounded-lg bg-violet-600 px-3 py-1 text-sm font-medium text-white hover:bg-violet-700 disabled:opacity-50"
        >
          {gems < total
            ? t("items:shop.notEnough")
            : offer.type === "lootbox"
              ? t("items:shop.openFor", { price: formatNumber(total) })
              : t("items:shop.buyFor", { price: formatNumber(total) })}
        </button>
      </div>
    </div>
  );
}

export default function ShopPage() {
  const session = useSession();
  const playerId = session?.playerId ?? "";

  const shop = useShop();
  const wallet = useWallet(playerId);
  const buy = useBuyShopItem(playerId);
  const buyLootbox = useBuyLootbox(playerId);
  const pity = useLootboxPity(playerId);
  const checkout = useCheckout(playerId);
  const [drops, setDrops] = useState<LootboxDrop[] | null>(null);
  // Остання куплена скриня — «ще раз» у вікні нагород купує й відкриває стільки ж
  const [lastBuy, setLastBuy] = useState<{ itemKey: string; count: number; price: number } | null>(null);
  const location = useLocation();

  // Посилання на конкретну пропозицію (/shop#chest_supply): вітрина малюється після запиту,
  // тож браузер сам до якоря не докрутить
  useEffect(() => {
    if (shop.data === undefined || location.hash === "") return;
    document.getElementById(decodeURIComponent(location.hash.slice(1)))?.scrollIntoView({ behavior: "smooth", block: "center" });
  }, [shop.data, location.hash]);

  if (shop.isPending) {
    return <p className="text-slate-500">{t("items:shop.loading")}</p>;
  }

  if (shop.isError) {
    return <ErrorBanner error={shop.error} />;
  }

  const gems = wallet.data?.gemBalance ?? 0;

  return (
    <GameScreen
      title={t("items:shop.title")}
      actions={
        <p className="text-sm text-sky-100/70">💎 {formatNumber(gems)}</p>
      }
    >
      <div className="space-y-6">
        <MarketTabs />

        <ErrorBanner error={latestError([buy, buyLootbox, checkout])} />

        {drops !== null && (
          <LootboxDrops
            drops={drops}
            onClose={() => setDrops(null)}
            pending={buyLootbox.isPending}
            error={buyLootbox.error}
            again={
              lastBuy === null
                ? undefined
                : {
                    label: t("items:banners.again", { count: lastBuy.count, price: formatNumber(lastBuy.price * lastBuy.count) }),
                    disabled: gems < lastBuy.price * lastBuy.count,
                    onClick: () =>
                      buyLootbox.mutate(
                        { itemKey: lastBuy.itemKey, count: lastBuy.count },
                        { onSuccess: (result) => setDrops(result.drops) },
                      ),
                  }
            }
          />
        )}

        <KeyChests playerId={playerId} />

        <section className="space-y-2">
          <h2 className="text-sm font-medium uppercase tracking-wide text-sky-100/70">{t("items:shop.forGems")}</h2>
          <div className="grid gap-3 sm:grid-cols-2">
            {shop.data.items.map((offer) => (
              <Offer
                key={offer.itemKey}
                offer={offer}
                gems={gems}
                busy={buy.isPending || buyLootbox.isPending}
                pitySince={pity.data?.find((p) => p.lootboxKey === offer.itemKey)?.since}
                onBuy={(count) =>
                  // Скриня з крамниці відкривається одразу — показуємо, що випало
                  offer.type === "lootbox"
                    ? buyLootbox.mutate(
                        { itemKey: offer.itemKey, count },
                        {
                          onSuccess: (result) => {
                            setDrops(result.drops);
                            setLastBuy({ itemKey: offer.itemKey, count, price: offer.priceGems });
                          },
                        },
                      )
                    : buy.mutate({ itemKey: offer.itemKey, count })
                }
              />
            ))}
          </div>
        </section>

        <section className="space-y-2">
          <h2 className="text-sm font-medium uppercase tracking-wide text-sky-100/70">{t("items:shop.gems")}</h2>
          {wallet.data !== undefined && (
            <p className="text-sm text-slate-200">
              {wallet.data.nextVipThreshold == null
                ? t("items:shop.vipMax", { level: wallet.data.vipLevel })
                : t("items:shop.vipProgress", {
                    level: wallet.data.vipLevel,
                    next: wallet.data.vipLevel + 1,
                    left: formatNumber(wallet.data.nextVipThreshold - wallet.data.purchasedGems),
                  })}
            </p>
          )}
          <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
            {shop.data.gemPacks.map((pack) => (
              <div key={pack.key} className="flex flex-col rounded-xl border border-violet-400/50 bg-[#1d3b6f] p-3">
                <span className="font-medium text-white">{pack.displayName}</span>
                <span className="mt-1 text-2xl font-semibold text-violet-200">💎 {formatNumber(pack.gems)}</span>
                {pack.bonusPercent > 0 && <span className="text-xs text-emerald-200">{t("items:shop.bonus", { percent: pack.bonusPercent })}</span>}
                {/* Оплата йде на сторінку Stripe: тут лише перехід, жодних платіжних даних */}
                <button
                  type="button"
                  onClick={() =>
                    checkout.mutate(pack.key, {
                      onSuccess: (result) => window.location.assign(result.checkoutUrl),
                    })
                  }
                  disabled={checkout.isPending}
                  className="mt-3 rounded-lg border border-violet-400/50 px-3 py-1.5 text-sm font-medium text-violet-200 hover:bg-violet-500/15 disabled:opacity-50"
                >
                  {price(pack.priceCents, shop.data.currency)}
                </button>
              </div>
            ))}
          </div>
        </section>
      </div>
    </GameScreen>
  );
}
