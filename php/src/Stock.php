<?php

declare(strict_types=1);

namespace Z3l\PriceApiRu;

/** Значения поля stock в ответах. */
final class Stock
{
    /** Можно купить. */
    public const IN_STOCK = 'in_stock';
    /** Под заказ или предзаказ. */
    public const ON_ORDER = 'on_order';
    /** В пути в магазин. */
    public const IN_TRANSIT = 'in_transit';
    /** Только в магазинах сети, не онлайн. */
    public const OFFLINE_ONLY = 'offline_only';
    /** Единственный экземпляр (ресейл, например OSKELLY) зарезервирован в заказе или снят продавцом на время: не продан, может вернуться в продажу. */
    public const RESERVED = 'reserved';
    /** Нет в наличии. */
    public const OUT_OF_STOCK = 'out_of_stock';
    /** Страница не сообщает. */
    public const UNKNOWN = 'unknown';
}
