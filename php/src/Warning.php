<?php

declare(strict_types=1);

namespace Z3l\PriceApiRu;

/**
 * Коды предупреждений в поле warnings ответов: запрос выполнен (обычный ответ 200), но не совсем как просили.
 * Каждое предупреждение — массив ['code' => ..., 'message' => ...].
 */
final class Warning
{
    /** Параметр city для этого сайта не поддерживается: цена — та, что сайт показывает без выбора города. */
    public const CITY_NOT_SUPPORTED = 'city_not_supported';
    /** Сайт цену по городу знает, но не для этого города: цена — для города сайта по умолчанию. */
    public const CITY_NOT_AVAILABLE = 'city_not_available';
}
