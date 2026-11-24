import { useState } from "react";
import { useNow } from "../../hooks/useNow";
import type { KeyChestView, LootboxDrop } from "../../lib/apiTypes";
import { useCatalog } from "../../lib/queries/catalog";
import { useKeyChests, useLootboxPity, useOpenKeyChest } from "../../lib/queries/lootboxes";
import { formatRemaining } from "../../lib/time";
import ErrorBanner from "../ErrorBanner";
import { LootboxDrops, LootboxOdds } from "./LootboxPanels";
import { formatNumber } from "../../lib/format";
import { t } from "i18next";

/** Скільки скринь відкрити ключами за раз — не більше, ніж ключів, і не більше за ліміт запиту. */
const KEY_BATCH = 10;

interface CardProps {
  chest: KeyChestView;
  since: number | undefined;
  busy: boolean;
  onOpen: (free: boolean, count: number) => void;
}

/** Одна ключова скриня: безкоштовні відкриття з таймером і відкриття ключами. */
function KeyChestCard({ chest, since, busy, onOpen }: CardProps) {
  const catalog = useCatalog();
  const now = useNow();

  // Сервер віддає момент наступного безкоштовного; минув — відкрити можна вже, без перезапиту
  const ready = chest.freeLeftToday > 0 && (chest.nextFreeAt == null || Date.parse(chest.nextFreeAt) <= now);
  const batch = Math.min(chest.keys, KEY_BATCH);

  return (
    <div id={chest.chestKey} className="rounded-xl border border-amber-400/50 bg-gradient-to-b from-amber-500/25 to-[#1d3b6f] p-3">
      <div className="flex items-baseline justify-between gap-2">
        <span className="font-medium text-white">{catalog.itemName(chest.chestKey)}</span>
        <span className="text-xs text-sky-100/70">
          {t("items:keyChests.free", { left: chest.freeLeftToday, perDay: chest.freePerDay, keys: formatNumber(chest.keys) })}
        </span>
      </div>

      <div className="mt-2 flex flex-wrap items-center gap-2">
        <button
          type="button"
          onClick={() => onOpen(true, 1)}
          disabled={busy || !ready}
          className="rounded-lg bg-amber-500 px-3 py-1 text-sm font-medium text-white hover:bg-amber-600 disabled:opacity-50"
        >
          {ready
            ? t("items:keyChests.openFree")
            : chest.nextFreeAt != null
              ? t("items:keyChests.freeIn", { remaining: formatRemaining(chest.nextFreeAt, now) })
              : t("items:keyChests.noFree")}
        </button>
        <button
          type="button"
          onClick={() => onOpen(false, 1)}
          disabled={busy || chest.keys < 1}
          className="rounded-lg border border-amber-400 px-3 py-1 text-sm font-medium text-amber-200 hover:bg-amber-500/15 disabled:opacity-50"
        >
          {t("items:keyChests.withKey")}
        </button>
        {batch > 1 && (
          <button
            type="button"
            onClick={() => onOpen(false, batch)}
            disabled={busy}
            className="rounded-lg border border-amber-400 px-3 py-1 text-sm font-medium text-amber-200 hover:bg-amber-500/15 disabled:opacity-50"
          >
            {t("items:keyChests.withKeys", { count: batch })}
          </button>
        )}
        <a href={`#${chest.keyItemKey}`} className="text-sm text-sky-200 hover:underline">
          {t("items:keyChests.keyInShop", { key: catalog.itemName(chest.keyItemKey) })}
        </a>
      </div>

      <LootboxOdds itemKey={chest.chestKey} since={since} dark />
    </div>
  );
}

/**
 * Ключові скрині (рішення 12.10.2026): кілька безкоштовних відкриттів на добу з перезарядкою,
 * понад них — ключі з крамниці. Кожне відкриття — чотири нагороди.
 */
export default function KeyChests({ playerId }: { playerId: string }) {
  const chests = useKeyChests(playerId);
  const pity = useLootboxPity(playerId);
  const open = useOpenKeyChest(playerId);
  const [drops, setDrops] = useState<LootboxDrop[] | null>(null);
  // Що відкривали останнім — «ще раз» у вікні нагород повторює це ключами
  const [last, setLast] = useState<{ chestKey: string; count: number } | null>(null);

  if (chests.data === undefined || chests.data.length === 0) return null;

  const onOpen = (chestKey: string) => (free: boolean, count: number) =>
    open.mutate(
      { chestKey, free, count },
      {
        onSuccess: (opening) => {
          setDrops(opening.drops);
          setLast({ chestKey, count });
        },
      },
    );

  const lastChest = last === null ? undefined : chests.data.find((chest) => chest.chestKey === last.chestKey);
  const againCount = lastChest === undefined || last === null ? 0 : Math.max(1, Math.min(last.count, lastChest.keys));

  return (
    <section className="space-y-2">
      <h2 className="text-sm font-medium uppercase tracking-wide text-sky-100/70">{t("items:keyChests.title")}</h2>

      <ErrorBanner error={open.error} />
      {drops !== null && (
        <LootboxDrops
          drops={drops}
          onClose={() => setDrops(null)}
          pending={open.isPending}
          error={open.error}
          again={
            lastChest === undefined
              ? undefined
              : {
                  label: t("items:keyChests.again", { count: againCount }),
                  disabled: lastChest.keys < againCount,
                  onClick: () => onOpen(lastChest.chestKey)(false, againCount),
                }
          }
        />
      )}

      <div className="grid gap-3 sm:grid-cols-2">
        {chests.data.map((chest) => (
          <KeyChestCard
            key={chest.chestKey}
            chest={chest}
            since={pity.data?.find((row) => row.lootboxKey === chest.chestKey)?.since}
            busy={open.isPending}
            onOpen={onOpen(chest.chestKey)}
          />
        ))}
      </div>
    </section>
  );
}
