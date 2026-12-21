using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace z3l.PriceApiRu.Client;

/// <summary>Цена товара по ссылке: ответ /v1/price.</summary>
public sealed class PriceResult
{
    /// <summary>Нормализованная ссылка: без меток отслеживания (utm_* и т. п.) и якоря.</summary>
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    /// <summary>Текущая цена; null, если товара нет в наличии и цена на странице не показана.</summary>
    [JsonPropertyName("price")] public decimal? Price { get; set; }
    /// <summary>Зачёркнутая цена до скидки; null, если её нет.</summary>
    [JsonPropertyName("old_price")] public decimal? OldPrice { get; set; }
    /// <summary>Код валюты ISO 4217 (RUB, KZT, USD...); null, если магазин её не указал.</summary>
    [JsonPropertyName("currency")] public string? Currency { get; set; }
    /// <summary>Наличие: in_stock (можно купить), on_order (под заказ, предзаказ), in_transit (в пути), offline_only (только в магазинах сети, не онлайн), reserved (единственный экземпляр зарезервирован или снят продавцом на время, может вернуться в продажу), out_of_stock (нет), unknown (страница не сообщает); константы — в <see cref="StockStates"/>.</summary>
    [JsonPropertyName("stock")] public string Stock { get; set; } = StockStates.Unknown;
    /// <summary>Название товара.</summary>
    [JsonPropertyName("title")] public string? Title { get; set; }
    /// <summary>Продавец на маркетплейсе; null на собственном сайте магазина или если страница не сообщает.</summary>
    [JsonPropertyName("seller")] public string? Seller { get; set; }
    /// <summary>Откуда взята цена: jsonld, microdata, meta, site (данные самого сайта) или vision (со снимка страницы).</summary>
    [JsonPropertyName("source")] public string? Source { get; set; }
    /// <summary>
    /// Почему нет цены, если страница загрузилась, а цены на ней нет: no_price («цена по запросу»), price_not_in_text...
    /// Такой ответ лимит не тратит; Price = null, остальные поля — что нашлось на странице. null, если цена есть.
    /// </summary>
    [JsonPropertyName("price_error")] public ApiErrorInfo? PriceError { get; set; }
    /// <summary>Город, для которого цена; null, если неизвестен.</summary>
    [JsonPropertyName("city")] public string? City { get; set; }
    /// <summary>
    /// Сколько запросов лимита занял ответ: цена — 1, или 2, если применён город (сайт цену по городу знает и это не его
    /// город по умолчанию); 0 — ответ лимит не тратит (страница без цены).
    /// </summary>
    [JsonPropertyName("cost")] public int Cost { get; set; }
    /// <summary>Предупреждения, например что город к этому сайту не применить (city_not_supported, city_not_available); null, если их нет.</summary>
    [JsonPropertyName("warnings")] public List<ApiWarning>? Warnings { get; set; }
    /// <summary>Когда страница была загружена, UTC.</summary>
    [JsonPropertyName("checked_at")] public DateTimeOffset? CheckedAt { get; set; }
}

/// <summary>Описание товара по ссылке: ответ /v1/details (та же загрузка страницы, что и для цены).</summary>
public sealed class DetailsResult
{
    /// <summary>Нормализованная ссылка.</summary>
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    /// <summary>Название товара.</summary>
    [JsonPropertyName("title")] public string? Title { get; set; }
    /// <summary>Продавец на маркетплейсе; null на собственном сайте магазина или если страница не сообщает.</summary>
    [JsonPropertyName("seller")] public string? Seller { get; set; }
    /// <summary>Валюта цен размеров и предложений (ISO 4217); null, если на странице нет цены.</summary>
    [JsonPropertyName("currency")] public string? Currency { get; set; }
    /// <summary>
    /// Фото, описание, бренд, артикулы, оценка, категории, характеристики, размеры, предложения продавцов. Если страница
    /// загрузилась, а описания на ней нет, — то немногое, что нашлось (категории, артикул), или null, а
    /// <see cref="DetailsError"/> говорит почему.
    /// </summary>
    [JsonPropertyName("details")] public ProductDetails? Details { get; set; }
    /// <summary>
    /// Почему нет описания, если страница загрузилась, а описания на ней нет: no_details (или no_price — нет ни цены,
    /// ни описания). Такой ответ лимит не тратит. null, если описание есть.
    /// </summary>
    [JsonIgnore] public ApiErrorInfo? DetailsError { get; set; }
    /// <summary>Город, для которого цены; null, если неизвестен.</summary>
    [JsonPropertyName("city")] public string? City { get; set; }
    /// <summary>Сколько запросов лимита занял ответ: 1; 0 — ответ лимит не тратит (описания нет).</summary>
    [JsonPropertyName("cost")] public int Cost { get; set; }
    /// <summary>Предупреждения, например что город к этому сайту не применить (city_not_supported, city_not_available); null, если их нет.</summary>
    [JsonPropertyName("warnings")] public List<ApiWarning>? Warnings { get; set; }
    /// <summary>Когда страница была загружена, UTC.</summary>
    [JsonPropertyName("checked_at")] public DateTimeOffset? CheckedAt { get; set; }
}

/// <summary>
/// Цена и описание товара одним ответом: /v1/product. Если нашлось только одно из двух, другое null,
/// а <see cref="PriceError"/> говорит, почему нет цены.
/// </summary>
public sealed class ProductResult
{
    /// <summary>Нормализованная ссылка.</summary>
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    /// <summary>Текущая цена; null, если её нет (тогда см. <see cref="PriceError"/>) или товара нет в наличии.</summary>
    [JsonPropertyName("price")] public decimal? Price { get; set; }
    /// <summary>Зачёркнутая цена до скидки; null, если её нет.</summary>
    [JsonPropertyName("old_price")] public decimal? OldPrice { get; set; }
    /// <summary>Код валюты ISO 4217; null, если магазин её не указал.</summary>
    [JsonPropertyName("currency")] public string? Currency { get; set; }
    /// <summary>Наличие: in_stock (можно купить), on_order (под заказ, предзаказ), in_transit (в пути), offline_only (только в магазинах сети, не онлайн), reserved (единственный экземпляр зарезервирован или снят продавцом на время, может вернуться в продажу), out_of_stock (нет), unknown (страница не сообщает); константы — в <see cref="StockStates"/>.</summary>
    [JsonPropertyName("stock")] public string Stock { get; set; } = StockStates.Unknown;
    /// <summary>Название товара.</summary>
    [JsonPropertyName("title")] public string? Title { get; set; }
    /// <summary>Продавец на маркетплейсе; null на собственном сайте магазина или если страница не сообщает.</summary>
    [JsonPropertyName("seller")] public string? Seller { get; set; }
    /// <summary>Откуда взята цена; null, если цены нет.</summary>
    [JsonPropertyName("source")] public string? Source { get; set; }
    /// <summary>Фото, описание, бренд, артикулы, оценка, характеристики, размеры, предложения продавцов; без описания — то немногое, что нашлось (категории, артикул), или null.</summary>
    [JsonPropertyName("details")] public ProductDetails? Details { get; set; }
    /// <summary>Почему нет цены (no_price, price_not_in_text...); null, если цена есть. Нет ни цены, ни описания — ответ лимит не тратит.</summary>
    [JsonPropertyName("price_error")] public ApiErrorInfo? PriceError { get; set; }
    /// <summary>Город, для которого цена; null, если неизвестен.</summary>
    [JsonPropertyName("city")] public string? City { get; set; }
    /// <summary>
    /// Сколько запросов лимита занял ответ: за цену 1 (2, если применён город) и 1 за описание, каждое — только если
    /// оно есть; 0 — ответ лимит не тратит (нет ни цены, ни описания).
    /// </summary>
    [JsonPropertyName("cost")] public int Cost { get; set; }
    /// <summary>Предупреждения, например что город к этому сайту не применить (city_not_supported, city_not_available); null, если их нет.</summary>
    [JsonPropertyName("warnings")] public List<ApiWarning>? Warnings { get; set; }
    /// <summary>Когда страница была загружена, UTC.</summary>
    [JsonPropertyName("checked_at")] public DateTimeOffset? CheckedAt { get; set; }
}

/// <summary>Значения поля stock.</summary>
public static class StockStates
{
    /// <summary>Можно купить.</summary>
    public const string InStock = "in_stock";
    /// <summary>Под заказ или предзаказ.</summary>
    public const string OnOrder = "on_order";
    /// <summary>В пути в магазин.</summary>
    public const string InTransit = "in_transit";
    /// <summary>Только в магазинах сети, не онлайн.</summary>
    public const string OfflineOnly = "offline_only";
    /// <summary>Единственный экземпляр (ресейл, например OSKELLY) зарезервирован в заказе или снят продавцом на время: не продан, может вернуться в продажу.</summary>
    public const string Reserved = "reserved";
    /// <summary>Нет в наличии.</summary>
    public const string OutOfStock = "out_of_stock";
    /// <summary>Страница не сообщает.</summary>
    public const string Unknown = "unknown";
}

/// <summary>Что страница сообщает о товаре; любое поле может быть null.</summary>
public sealed class ProductDetails
{
    /// <summary>Главное фото.</summary>
    [JsonPropertyName("image")] public string? Image { get; set; }
    /// <summary>Все фото: сначала фото товара, затем картинки из описания.</summary>
    [JsonPropertyName("images")] public List<string>? Images { get; set; }
    /// <summary>Описание простым текстом.</summary>
    [JsonPropertyName("description")] public string? Description { get; set; }
    /// <summary>Бренд.</summary>
    [JsonPropertyName("brand")] public string? Brand { get; set; }
    /// <summary>Артикул производителя, одинаковый во всех магазинах.</summary>
    [JsonPropertyName("mpn")] public string? Mpn { get; set; }
    /// <summary>Собственный артикул магазина.</summary>
    [JsonPropertyName("sku")] public string? Sku { get; set; }
    /// <summary>Оценка покупателей по пятибалльной шкале, как её показывает страница товара.</summary>
    [JsonPropertyName("rating")] public decimal? Rating { get; set; }
    /// <summary>Сколько отзывов за оценкой (оценок, если магазин сообщает только их).</summary>
    [JsonPropertyName("reviews")] public int? Reviews { get; set; }
    /// <summary>Основные характеристики в порядке страницы.</summary>
    [JsonPropertyName("specs")] public List<ProductSpec>? Specs { get; set; }
    /// <summary>Категории из «хлебных крошек», от самой широкой.</summary>
    [JsonPropertyName("categories")] public List<string>? Categories { get; set; }
    /// <summary>Таблицы размеров и моделей товара, который выпускается в нескольких вариантах.</summary>
    [JsonPropertyName("tables")] public List<ProductTable>? Tables { get; set; }
    /// <summary>Размеры и цвета товара с ценой и наличием; что заполнено, зависит от магазина.</summary>
    [JsonPropertyName("variants")] public List<ProductVariant>? Variants { get; set; }
    /// <summary>Предложения других продавцов того же товара, если карточка их перечисляет.</summary>
    [JsonPropertyName("offers")] public List<ProductOffer>? Offers { get; set; }
}

/// <summary>Размер или цвет товара; цены — в валюте ответа.</summary>
public sealed class ProductVariant
{
    /// <summary>Ссылка на вариант (его точная цена — через /v1/price); null, если размер выбирается на той же странице.</summary>
    [JsonPropertyName("url")] public string? Url { get; set; }
    /// <summary>Цвет.</summary>
    [JsonPropertyName("color")] public string? Color { get; set; }
    /// <summary>Размер, как его называет магазин: 48, 42-44.</summary>
    [JsonPropertyName("size")] public string? Size { get; set; }
    /// <summary>Другое обозначение размера: M для 48.</summary>
    [JsonPropertyName("size_alt")] public string? SizeAlt { get; set; }
    /// <summary>true — вариант, который открывает запрошенная ссылка.</summary>
    [JsonPropertyName("current")] public bool Current { get; set; }
    /// <summary>Цена.</summary>
    [JsonPropertyName("price")] public decimal? Price { get; set; }
    /// <summary>Зачёркнутая цена.</summary>
    [JsonPropertyName("old_price")] public decimal? OldPrice { get; set; }
    /// <summary>Наличие, см. <see cref="StockStates"/>.</summary>
    [JsonPropertyName("stock")] public string Stock { get; set; } = StockStates.Unknown;
    /// <summary>Сколько штук у магазина, если он говорит.</summary>
    [JsonPropertyName("quantity")] public int? Quantity { get; set; }
    /// <summary>Фото варианта.</summary>
    [JsonPropertyName("image")] public string? Image { get; set; }
    /// <summary>Параметры именно этого варианта из его строки на странице (единица, масса исполнения), а не товара.</summary>
    [JsonPropertyName("specs")] public List<ProductSpec>? Specs { get; set; }
}

/// <summary>Предложение продавца на карточке товара; цены — в валюте ответа.</summary>
public sealed class ProductOffer
{
    /// <summary>Ссылка на предложение.</summary>
    [JsonPropertyName("url")] public string? Url { get; set; }
    /// <summary>Продавец.</summary>
    [JsonPropertyName("seller")] public string? Seller { get; set; }
    /// <summary>true — предложение, которое открывает запрошенная ссылка.</summary>
    [JsonPropertyName("current")] public bool Current { get; set; }
    /// <summary>Цена.</summary>
    [JsonPropertyName("price")] public decimal? Price { get; set; }
    /// <summary>Зачёркнутая цена.</summary>
    [JsonPropertyName("old_price")] public decimal? OldPrice { get; set; }
    /// <summary>Наличие, см. <see cref="StockStates"/>.</summary>
    [JsonPropertyName("stock")] public string Stock { get; set; } = StockStates.Unknown;
    /// <summary>Сколько штук у продавца, если он говорит.</summary>
    [JsonPropertyName("quantity")] public int? Quantity { get; set; }
}

/// <summary>Одна характеристика товара.</summary>
public sealed class ProductSpec
{
    /// <summary>Название характеристики.</summary>
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    /// <summary>Значение.</summary>
    [JsonPropertyName("value")] public string Value { get; set; } = "";
    /// <summary>Постоянный ключ основной характеристики недвижимости и авто (area, rooms, floor, year, mileage...); null у остальных.</summary>
    [JsonPropertyName("key")] public string? Key { get; set; }
    /// <summary>Значение числом в одной единице: 64.3 для «64,3 м²»; null, если значение не число или у характеристики нет ключа.</summary>
    [JsonPropertyName("number")] public decimal? Number { get; set; }
    /// <summary>Значение кодом из короткого списка: at для «автоматическая»; null у остальных.</summary>
    [JsonPropertyName("code")] public string? Code { get; set; }
}

/// <summary>Таблица размеров или моделей со страницы товара.</summary>
public sealed class ProductTable
{
    /// <summary>Заголовок перед таблицей.</summary>
    [JsonPropertyName("title")] public string? Title { get; set; }
    /// <summary>Названия столбцов; заголовок из нескольких строк склеен через « / ».</summary>
    [JsonPropertyName("columns")] public List<string>? Columns { get; set; }
    /// <summary>Строки таблицы: значения текстом, по одному на столбец.</summary>
    [JsonPropertyName("rows")] public List<List<string>>? Rows { get; set; }
}

/// <summary>Одна ссылка из пакета (/v1/prices): статус ok — поля цены, error — объект <see cref="Error"/>.</summary>
public sealed class PricesItem
{
    /// <summary>Нормализованная ссылка.</summary>
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    /// <summary>ok или error (pending вызывающему не приходит: клиент дожидается готового ответа).</summary>
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    /// <summary>Текущая цена.</summary>
    [JsonPropertyName("price")] public decimal? Price { get; set; }
    /// <summary>Зачёркнутая цена до скидки.</summary>
    [JsonPropertyName("old_price")] public decimal? OldPrice { get; set; }
    /// <summary>Код валюты ISO 4217.</summary>
    [JsonPropertyName("currency")] public string? Currency { get; set; }
    /// <summary>Наличие, см. <see cref="StockStates"/>; у ссылки без ответа (ошибка загрузки) — null.</summary>
    [JsonPropertyName("stock")] public string? Stock { get; set; }
    /// <summary>Название товара.</summary>
    [JsonPropertyName("title")] public string? Title { get; set; }
    /// <summary>Продавец на маркетплейсе.</summary>
    [JsonPropertyName("seller")] public string? Seller { get; set; }
    /// <summary>Откуда взята цена.</summary>
    [JsonPropertyName("source")] public string? Source { get; set; }
    /// <summary>Город, для которого цена.</summary>
    [JsonPropertyName("city")] public string? City { get; set; }
    /// <summary>Сколько запросов лимита заняла ссылка: 1, или 2, если применён город; 0 у ссылки с ошибкой.</summary>
    [JsonPropertyName("cost")] public int Cost { get; set; }
    /// <summary>Предупреждения по этой ссылке (city_not_supported, city_not_available); null, если их нет.</summary>
    [JsonPropertyName("warnings")] public List<ApiWarning>? Warnings { get; set; }
    /// <summary>Ошибка по этой ссылке, если статус error.</summary>
    [JsonPropertyName("error")] public ApiErrorInfo? Error { get; set; }
    /// <summary>Когда страница была загружена, UTC.</summary>
    [JsonPropertyName("checked_at")] public DateTimeOffset? CheckedAt { get; set; }

    /// <summary>Есть ответ с ценой или «нет в наличии» (статус ok).</summary>
    [JsonIgnore] public bool IsOk => Status == "ok";
}

/// <summary>Описание ошибки из ответа API.</summary>
public sealed class ApiErrorInfo
{
    /// <summary>Код ошибки: invalid_url, no_price, not_loaded, rate_limited...</summary>
    [JsonPropertyName("code")] public string Code { get; set; } = "";
    /// <summary>Текст ошибки.</summary>
    [JsonPropertyName("message")] public string? Message { get; set; }
    /// <summary>Заголовок страницы, которая загрузилась без цены, если он есть.</summary>
    [JsonPropertyName("page_title")] public string? PageTitle { get; set; }
}

/// <summary>
/// Предупреждение в обычном ответе: запрос выполнен, но не совсем как просили. Коды — в <see cref="WarningCodes"/>.
/// </summary>
public sealed class ApiWarning
{
    /// <summary>Код: city_not_supported, city_not_available, brand_page.</summary>
    [JsonPropertyName("code")] public string Code { get; set; } = "";
    /// <summary>Текст предупреждения.</summary>
    [JsonPropertyName("message")] public string? Message { get; set; }
    /// <summary>У brand_page — ссылки на категории бренда (их товары — через /v1/category); у остальных кодов null.</summary>
    [JsonPropertyName("links")] public List<string>? Links { get; set; }
}

/// <summary>Коды предупреждений (<see cref="ApiWarning.Code"/>).</summary>
public static class WarningCodes
{
    /// <summary>Параметр city для этого сайта не поддерживается: цена — та, что сайт показывает без выбора города.</summary>
    public const string CityNotSupported = "city_not_supported";
    /// <summary>Сайт цену по городу знает, но не для этого города: цена — для города сайта по умолчанию.</summary>
    public const string CityNotAvailable = "city_not_available";
    /// <summary>
    /// Поиск (dns-shop.ru): запрос — название бренда, и магазин показал страницу бренда вместо поиска; товары — те немногие,
    /// что на этой странице, а <see cref="ApiWarning.Links"/> — ссылки на категории бренда (спросите их через /v1/category).
    /// </summary>
    public const string BrandPage = "brand_page";
}

/// <summary>Товар на странице результатов поиска или категории.</summary>
public sealed class SearchItem
{
    /// <summary>Ссылка на товар.</summary>
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    /// <summary>Название.</summary>
    [JsonPropertyName("title")] public string? Title { get; set; }
    /// <summary>Бренд.</summary>
    [JsonPropertyName("brand")] public string? Brand { get; set; }
    /// <summary>Цена, которую показывает карточка в выдаче.</summary>
    [JsonPropertyName("price")] public decimal? Price { get; set; }
    /// <summary>Зачёркнутая цена.</summary>
    [JsonPropertyName("old_price")] public decimal? OldPrice { get; set; }
    /// <summary>Код валюты ISO 4217.</summary>
    [JsonPropertyName("currency")] public string? Currency { get; set; }
    /// <summary>Наличие, см. <see cref="StockStates"/>.</summary>
    [JsonPropertyName("stock")] public string? Stock { get; set; }
    /// <summary>Рейтинг.</summary>
    [JsonPropertyName("rating")] public decimal? Rating { get; set; }
    /// <summary>Число отзывов.</summary>
    [JsonPropertyName("reviews")] public int? Reviews { get; set; }
    /// <summary>Продавец.</summary>
    [JsonPropertyName("seller")] public string? Seller { get; set; }
}

/// <summary>Страница результатов поиска магазина: ответ /v1/search.</summary>
public sealed class SearchResult
{
    /// <summary>Сайт, на котором искали.</summary>
    [JsonPropertyName("site")] public string Site { get; set; } = "";
    /// <summary>Текст запроса.</summary>
    [JsonPropertyName("query")] public string Query { get; set; } = "";
    /// <summary>Номер страницы.</summary>
    [JsonPropertyName("page")] public int Page { get; set; }
    /// <summary>Город, для которого цены.</summary>
    [JsonPropertyName("city")] public string? City { get; set; }
    /// <summary>Сколько всего товаров нашёл сайт.</summary>
    [JsonPropertyName("total")] public int? Total { get; set; }
    /// <summary>Товары страницы.</summary>
    [JsonPropertyName("items")] public List<SearchItem> Items { get; set; } = new();
    /// <summary>Сколько запросов лимита занял ответ: 1 за каждые 10 товаров страницы, вдвое больше, если применён город.</summary>
    [JsonPropertyName("cost")] public int Cost { get; set; }
    /// <summary>Предупреждения, например что город к этому сайту не применить (city_not_supported, city_not_available) или что вместо поиска магазин показал страницу бренда (brand_page, со ссылками на категории бренда в Links); null, если их нет.</summary>
    [JsonPropertyName("warnings")] public List<ApiWarning>? Warnings { get; set; }
    /// <summary>Когда страница была загружена, UTC.</summary>
    [JsonPropertyName("checked_at")] public DateTimeOffset? CheckedAt { get; set; }
}

/// <summary>Страница товаров категории: ответ /v1/category.</summary>
public sealed class CategoryResult
{
    /// <summary>Сайт магазина.</summary>
    [JsonPropertyName("site")] public string Site { get; set; } = "";
    /// <summary>Ссылка на категорию без номера страницы и рекламных меток.</summary>
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    /// <summary>Номер страницы.</summary>
    [JsonPropertyName("page")] public int Page { get; set; }
    /// <summary>Город, для которого цены.</summary>
    [JsonPropertyName("city")] public string? City { get; set; }
    /// <summary>Сколько товаров в категории; null, если сайт не сообщает.</summary>
    [JsonPropertyName("total")] public int? Total { get; set; }
    /// <summary>Товары страницы.</summary>
    [JsonPropertyName("items")] public List<SearchItem> Items { get; set; } = new();
    /// <summary>Сколько запросов лимита занял ответ: 1 за каждые 10 товаров страницы, вдвое больше, если применён город.</summary>
    [JsonPropertyName("cost")] public int Cost { get; set; }
    /// <summary>Предупреждения, например что город к этому сайту не применить (city_not_supported, city_not_available); null, если их нет.</summary>
    [JsonPropertyName("warnings")] public List<ApiWarning>? Warnings { get; set; }
    /// <summary>Когда страница была загружена, UTC.</summary>
    [JsonPropertyName("checked_at")] public DateTimeOffset? CheckedAt { get; set; }
}

/// <summary>Где работают поиск и категории, ключи городов: ответ /v1/sites.</summary>
public sealed class SitesInfo
{
    /// <summary>Сайты, где работают категории.</summary>
    [JsonPropertyName("categories")] public List<string> Categories { get; set; } = new();
    /// <summary>Сайты, где работает поиск.</summary>
    [JsonPropertyName("search")] public List<string> Search { get; set; } = new();
    /// <summary>Ключи городов с названиями.</summary>
    [JsonPropertyName("cities")] public List<CityInfo> Cities { get; set; } = new();
    /// <summary>Сайты, где цена зависит от города.</summary>
    [JsonPropertyName("city_sites")] public List<string> CitySites { get; set; } = new();
}

/// <summary>Город: ключ для параметра City и название.</summary>
public sealed class CityInfo
{
    /// <summary>Ключ города, например spb.</summary>
    [JsonPropertyName("key")] public string Key { get; set; } = "";
    /// <summary>Название города.</summary>
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

/// <summary>Тариф и остаток лимита: ответ /v1/account.</summary>
public sealed class AccountInfo
{
    /// <summary>Код тарифа: trial (приветственный первый месяц), free или платный; null — тарифа нет.</summary>
    [JsonPropertyName("plan")] public string? Plan { get; set; }
    /// <summary>Действует ли тариф.</summary>
    [JsonPropertyName("active")] public bool Active { get; set; }
    /// <summary>До какого момента оплачено; null на бесплатных тарифах.</summary>
    [JsonPropertyName("paid_until")] public DateTimeOffset? PaidUntil { get; set; }
    /// <summary>Начало текущего месяца лимита.</summary>
    [JsonPropertyName("month_start")] public DateTimeOffset? MonthStart { get; set; }
    /// <summary>Конец текущего месяца лимита.</summary>
    [JsonPropertyName("month_end")] public DateTimeOffset? MonthEnd { get; set; }
    /// <summary>Ответов в месяц по тарифу.</summary>
    [JsonPropertyName("requests_limit")] public int RequestsLimit { get; set; }
    /// <summary>Израсходовано в этом месяце.</summary>
    [JsonPropertyName("requests_used")] public int RequestsUsed { get; set; }
    /// <summary>Осталось в этом месяце.</summary>
    [JsonPropertyName("requests_left")] public int RequestsLeft { get; set; }
    /// <summary>Запросов в минуту по тарифу.</summary>
    [JsonPropertyName("per_minute")] public int PerMinute { get; set; }
}

/// <summary>Параметры /v1/price, /v1/details, /v1/product и /v1/prices.</summary>
public sealed class PriceOptions
{
    /// <summary>Сколько секунд сохранённый ответ считается свежим (300..604800, на сервере по умолчанию 3600).</summary>
    public int? MaxAge { get; set; }
    /// <summary>
    /// Ключ города, см. <see cref="PriceApiClient.GetSitesAsync"/>. Работает только на сайтах из
    /// <see cref="SitesInfo.CitySites"/>; на остальных ответ — без города, с предупреждением в Warnings. Цена для
    /// города, отличного от города сайта по умолчанию, стоит 2 запроса. На urltoprice.com городов нет.
    /// </summary>
    public string? City { get; set; }
    /// <summary>Сколько всего ждать ответа, с учётом догрузки страниц. По умолчанию <see cref="PriceApiClientOptions.Timeout"/>.</summary>
    public TimeSpan? Timeout { get; set; }
}

/// <summary>Параметры /v1/search и /v1/category.</summary>
public sealed class ListOptions
{
    /// <summary>Номер страницы, 1..50.</summary>
    public int? Page { get; set; }
    /// <summary>Сколько секунд сохранённая страница считается свежей (60..3600, на сервере по умолчанию 600).</summary>
    public int? MaxAge { get; set; }
    /// <summary>
    /// Ключ города; работает только на сайтах из <see cref="SitesInfo.CitySites"/>, на остальных — предупреждение в
    /// Warnings. С применённым городом страница стоит вдвое больше. На urltoprice.com городов нет.
    /// </summary>
    public string? City { get; set; }
    /// <summary>Сколько всего ждать ответа. По умолчанию <see cref="PriceApiClientOptions.Timeout"/>.</summary>
    public TimeSpan? Timeout { get; set; }
}
