"""Клиент PriceAPI (priceapi.ru): цена, наличие и описание товара по ссылке на его страницу.

Каждый метод сам дожидается загрузки страницы: если API ответил 202 (status "pending"), клиент
спит ``retry_after`` секунд и повторяет тот же запрос, пока не придёт готовый ответ или не истечёт
общий таймаут. Превышение лимита в минуту (429 rate_limited), ответы 5xx и сетевые сбои тоже
повторяются с паузой; остальные ошибки сразу бросаются как :class:`PriceApiError`.
"""

from __future__ import annotations

import json
import time
import urllib.error
import urllib.request
from dataclasses import dataclass, field, fields
from typing import Any, Callable, Dict, Iterable, List, Optional, Tuple

__all__ = [
    "PriceApiClient",
    "PriceApiError",
    "PageError",
    "PendingTimeout",
    "Stock",
    "Price",
    "DetailsResult",
    "Product",
    "Details",
    "Spec",
    "Table",
    "Variant",
    "Offer",
    "PricesItem",
    "ErrorInfo",
    "ApiWarning",
    "WarningCode",
    "SearchItem",
    "SearchResult",
    "CategoryResult",
    "Account",
    "Sites",
    "City",
]

DEFAULT_BASE_URL = "https://priceapi.ru"
# Сколько ссылок API принимает в одном запросе /v1/prices; длинные списки отправляются частями.
MAX_BATCH = 100

# transport(метод, адрес, заголовки, тело, таймаут) -> (код ответа, заголовки с именами в нижнем регистре, тело)
Transport = Callable[[str, str, Dict[str, str], Optional[bytes], float], Tuple[int, Dict[str, str], bytes]]


# ---------------------------------------------------------------- модели ответов


def _build(cls, data: Optional[dict]):
    """Создаёт dataclass из объекта JSON, пропуская незнакомые поля."""
    if data is None:
        return None
    known = {f.name for f in fields(cls)}
    obj = cls(**{k: v for k, v in data.items() if k in known})
    if "raw" in known:
        obj.raw = data
    return obj


@dataclass
class Spec:
    """Одна характеристика товара."""

    name: str = ""
    value: str = ""
    key: Optional[str] = None  # постоянный ключ основной характеристики недвижимости и авто (area, rooms, floor, year, mileage...); None у остальных
    number: Optional[float] = None  # значение числом в одной единице: 64.3 для «64,3 м²»; None, если не число или нет ключа
    code: Optional[str] = None  # значение кодом из короткого списка: at для «автоматическая»; None у остальных


@dataclass
class Table:
    """Таблица размеров или моделей со страницы товара."""

    title: Optional[str] = None
    columns: Optional[List[str]] = None
    rows: Optional[List[List[str]]] = None


@dataclass
class ApiWarning:
    """Предупреждение в обычном ответе: запрос выполнен, но не совсем как просили. Коды — в :class:`WarningCode`."""

    code: str = ""  # city_not_supported, city_not_available, brand_page
    message: Optional[str] = None
    links: Optional[List[str]] = None  # у brand_page — ссылки на категории бренда (их товары — через category()); иначе None


class WarningCode:
    """Коды предупреждений (``ApiWarning.code``)."""

    # параметр city для этого сайта не поддерживается: цена — та, что сайт показывает без выбора города
    CITY_NOT_SUPPORTED = "city_not_supported"
    # сайт цену по городу знает, но не для этого города: цена — для города сайта по умолчанию
    CITY_NOT_AVAILABLE = "city_not_available"
    # поиск (dns-shop.ru): запрос — название бренда, и магазин показал страницу бренда вместо поиска; товары — те немногие,
    # что на этой странице, а ApiWarning.links — ссылки на категории бренда (спросите их через category())
    BRAND_PAGE = "brand_page"


def _warnings(data: dict) -> Optional[List[ApiWarning]]:
    """Предупреждения из ответа; None, если их нет."""
    items = data.get("warnings")
    return [_build(ApiWarning, w) for w in items] if items else None


class Stock:
    """Значения поля ``stock``."""

    IN_STOCK = "in_stock"  # можно купить
    ON_ORDER = "on_order"  # под заказ или предзаказ
    IN_TRANSIT = "in_transit"  # в пути в магазин
    OFFLINE_ONLY = "offline_only"  # только в магазинах сети, не онлайн
    RESERVED = "reserved"  # единственный экземпляр (ресейл) зарезервирован или снят продавцом на время: не продан, может вернуться
    OUT_OF_STOCK = "out_of_stock"  # нет в наличии
    UNKNOWN = "unknown"  # страница не сообщает


@dataclass
class Variant:
    """Размер или цвет товара; цены — в валюте ответа."""

    url: Optional[str] = None  # ссылка на вариант (его точная цена — через price()); None, если размер выбирается на той же странице
    color: Optional[str] = None
    size: Optional[str] = None  # размер, как его называет магазин: 48, 42-44
    size_alt: Optional[str] = None  # другое обозначение размера: M для 48
    current: bool = False  # вариант, который открывает запрошенная ссылка
    price: Optional[float] = None
    old_price: Optional[float] = None
    stock: str = Stock.UNKNOWN  # см. Stock
    quantity: Optional[int] = None  # сколько штук у магазина, если он говорит
    image: Optional[str] = None
    specs: Optional[List[Spec]] = None  # параметры именно этого варианта из его строки (единица, масса исполнения), а не товара


@dataclass
class Offer:
    """Предложение продавца на карточке товара; цены — в валюте ответа."""

    url: Optional[str] = None
    seller: Optional[str] = None
    current: bool = False  # предложение, которое открывает запрошенная ссылка
    price: Optional[float] = None
    old_price: Optional[float] = None
    stock: str = Stock.UNKNOWN  # см. Stock
    quantity: Optional[int] = None  # сколько штук у продавца, если он говорит


@dataclass
class Details:
    """Что страница сообщает о товаре; любое поле может быть None."""

    image: Optional[str] = None  # главное фото
    images: Optional[List[str]] = None  # все фото
    description: Optional[str] = None  # описание простым текстом
    brand: Optional[str] = None
    mpn: Optional[str] = None  # артикул производителя
    sku: Optional[str] = None  # артикул магазина
    rating: Optional[float] = None  # оценка покупателей по пятибалльной шкале
    reviews: Optional[int] = None  # сколько отзывов за оценкой (оценок, если магазин сообщает только их)
    specs: Optional[List[Spec]] = None  # характеристики в порядке страницы
    categories: Optional[List[str]] = None  # категории из «хлебных крошек», от самой широкой
    tables: Optional[List[Table]] = None  # таблицы размеров и моделей
    variants: Optional[List[Variant]] = None  # размеры и цвета с ценой и наличием
    offers: Optional[List[Offer]] = None  # предложения других продавцов того же товара

    @classmethod
    def from_json(cls, data: Optional[dict]) -> Optional["Details"]:
        """Создаёт Details из объекта JSON."""
        d = _build(cls, data)
        if d is not None:
            if d.specs is not None:
                d.specs = [_build(Spec, s) for s in d.specs]
            if d.tables is not None:
                d.tables = [_build(Table, t) for t in d.tables]
            if d.variants is not None:
                d.variants = [_build(Variant, v) for v in d.variants]
                for v in d.variants:
                    if v.specs is not None:
                        v.specs = [_build(Spec, s) for s in v.specs]
            if d.offers is not None:
                d.offers = [_build(Offer, o) for o in d.offers]
        return d


@dataclass
class Price:
    """Ответ /v1/price: цена товара по ссылке."""

    url: str = ""  # нормализованная ссылка
    price: Optional[float] = None  # None, если товара нет и цена не показана
    old_price: Optional[float] = None  # зачёркнутая цена до скидки
    currency: Optional[str] = None  # код ISO 4217: RUB, KZT...
    stock: str = Stock.UNKNOWN  # in_stock, on_order, in_transit, offline_only, reserved, out_of_stock, unknown (см. Stock)
    title: Optional[str] = None
    seller: Optional[str] = None  # продавец на маркетплейсе; None на сайте самого магазина или если страница не сообщает
    source: Optional[str] = None  # откуда цена: jsonld, microdata, meta, site, vision
    # почему нет цены, если страница загрузилась без неё: no_price («цена по запросу»), price_not_in_text...
    # Такой ответ лимит не тратит: price None, остальные поля — что нашлось на странице. None, если цена есть.
    price_error: Optional["ErrorInfo"] = None
    city: Optional[str] = None  # город, для которого цена
    # сколько запросов лимита занял ответ: 1, или 2, если применён город (сайт цену по городу знает и это не его
    # город по умолчанию); 0 — ответ лимит не тратит (страница без цены)
    cost: int = 0
    # предупреждения, например что город к этому сайту не применить (city_not_supported, city_not_available); None, если их нет
    warnings: Optional[List[ApiWarning]] = None
    checked_at: Optional[str] = None  # когда загружена страница, ISO 8601, UTC
    raw: Dict[str, Any] = field(default_factory=dict, repr=False)  # исходный JSON

    @classmethod
    def from_json(cls, data: dict) -> "Price":
        """Создаёт Price из объекта JSON."""
        p = _build(cls, data)
        p.price_error = _build(ErrorInfo, data.get("price_error"))
        p.warnings = _warnings(data)
        return p


@dataclass
class ErrorInfo:
    """Описание ошибки из ответа API."""

    code: str = ""  # no_price, no_details, not_loaded, invalid_url...
    message: Optional[str] = None
    page_title: Optional[str] = None  # заголовок загруженной страницы (<title>)


@dataclass
class DetailsResult:
    """Ответ /v1/details: описание товара по ссылке (та же загрузка страницы, что и для цены)."""

    url: str = ""
    title: Optional[str] = None
    seller: Optional[str] = None  # продавец на маркетплейсе
    currency: Optional[str] = None  # валюта цен размеров и предложений; None, если на странице нет цены
    # фото, описание, бренд, артикулы, оценка, категории, характеристики, размеры, предложения продавцов.
    # Если страница загрузилась, а описания на ней нет, — то немногое, что нашлось (категории, артикул), или None,
    # а details_error говорит почему
    details: Optional[Details] = None
    # почему нет описания, если страница загрузилась без него: no_details (или no_price — нет ни цены, ни описания).
    # Такой ответ лимит не тратит. None, если описание есть.
    details_error: Optional[ErrorInfo] = None
    city: Optional[str] = None
    cost: int = 0  # сколько запросов лимита занял ответ: 1; 0 — ответ лимит не тратит (описания нет)
    # предупреждения, например что город к этому сайту не применить (city_not_supported, city_not_available); None, если их нет
    warnings: Optional[List[ApiWarning]] = None
    checked_at: Optional[str] = None
    raw: Dict[str, Any] = field(default_factory=dict, repr=False)

    @classmethod
    def from_json(cls, data: dict) -> "DetailsResult":
        """Создаёт DetailsResult из объекта JSON."""
        d = _build(cls, data)
        d.details = Details.from_json(data.get("details"))
        d.details_error = _build(ErrorInfo, data.get("error"))
        d.warnings = _warnings(data)
        return d


@dataclass
class Product:
    """Ответ /v1/product: цена и описание одним ответом.

    Если нашлось только одно из двух, другое None, а ``price_error`` говорит, почему нет цены.
    """

    url: str = ""
    price: Optional[float] = None  # None, если цены нет (см. price_error) или товара нет в наличии
    old_price: Optional[float] = None
    currency: Optional[str] = None
    stock: str = Stock.UNKNOWN  # in_stock, on_order, in_transit, offline_only, reserved, out_of_stock, unknown (см. Stock)
    title: Optional[str] = None
    seller: Optional[str] = None  # продавец на маркетплейсе
    source: Optional[str] = None  # откуда цена; None, если цены нет
    # фото, описание, оценка, характеристики, размеры...; без описания — то немногое, что нашлось (категории, артикул), или None
    details: Optional[Details] = None
    # почему нет цены: no_price, price_not_in_text...; нет ни цены, ни описания — ответ лимит не тратит
    price_error: Optional[ErrorInfo] = None
    city: Optional[str] = None
    # сколько запросов лимита занял ответ: за цену 1 (2, если применён город) и 1 за описание, каждое — только если
    # оно есть; 0 — ответ лимит не тратит (нет ни цены, ни описания)
    cost: int = 0
    # предупреждения, например что город к этому сайту не применить (city_not_supported, city_not_available); None, если их нет
    warnings: Optional[List[ApiWarning]] = None
    checked_at: Optional[str] = None
    raw: Dict[str, Any] = field(default_factory=dict, repr=False)

    @classmethod
    def from_json(cls, data: dict) -> "Product":
        """Создаёт Product из объекта JSON."""
        p = _build(cls, data)
        p.details = Details.from_json(data.get("details"))
        p.price_error = _build(ErrorInfo, data.get("price_error"))
        p.warnings = _warnings(data)
        return p


@dataclass
class PricesItem:
    """Одна ссылка из /v1/prices: статус "ok" — поля цены, "error" — поле ``error``."""

    url: str = ""
    status: str = ""
    price: Optional[float] = None
    old_price: Optional[float] = None
    currency: Optional[str] = None
    stock: Optional[str] = None  # см. Stock; None у ссылки, которая не загрузилась
    title: Optional[str] = None
    seller: Optional[str] = None
    source: Optional[str] = None
    city: Optional[str] = None
    cost: int = 0  # сколько запросов лимита заняла ссылка: 1, или 2, если применён город; 0 у ссылки с ошибкой
    warnings: Optional[List[ApiWarning]] = None  # предупреждения по этой ссылке (city_not_supported, city_not_available)
    error: Optional[ErrorInfo] = None
    checked_at: Optional[str] = None
    raw: Dict[str, Any] = field(default_factory=dict, repr=False)

    @property
    def ok(self) -> bool:
        """Есть ответ с ценой или «нет в наличии»."""
        return self.status == "ok"

    @classmethod
    def from_json(cls, data: dict) -> "PricesItem":
        """Создаёт PricesItem из объекта JSON."""
        p = _build(cls, data)
        p.error = _build(ErrorInfo, data.get("error"))
        p.warnings = _warnings(data)
        return p


@dataclass
class SearchItem:
    """Товар на странице поиска или категории."""

    url: str = ""
    title: Optional[str] = None
    brand: Optional[str] = None
    price: Optional[float] = None  # цена, которую показывает карточка в выдаче
    old_price: Optional[float] = None
    currency: Optional[str] = None
    stock: Optional[str] = None  # см. Stock
    rating: Optional[float] = None
    reviews: Optional[int] = None  # число отзывов
    seller: Optional[str] = None  # продавец


@dataclass
class SearchResult:
    """Ответ /v1/search: страница результатов поиска магазина."""

    site: str = ""
    query: str = ""
    page: int = 1
    city: Optional[str] = None
    total: Optional[int] = None  # сколько всего товаров нашёл сайт
    items: List[SearchItem] = field(default_factory=list)
    cost: int = 0  # сколько запросов лимита занял ответ: 1 за каждые 10 товаров страницы, вдвое больше с применённым городом
    # предупреждения, например что город к этому сайту не применить (city_not_supported, city_not_available) или что
    # вместо поиска показана страница бренда (brand_page, ссылки на категории бренда — в links); None, если их нет
    warnings: Optional[List[ApiWarning]] = None
    checked_at: Optional[str] = None
    raw: Dict[str, Any] = field(default_factory=dict, repr=False)

    @classmethod
    def from_json(cls, data: dict) -> "SearchResult":
        """Создаёт SearchResult из объекта JSON."""
        r = _build(cls, data)
        r.items = [_build(SearchItem, i) for i in data.get("items") or []]
        r.warnings = _warnings(data)
        return r


@dataclass
class CategoryResult:
    """Ответ /v1/category: страница товаров категории."""

    site: str = ""
    url: str = ""  # ссылка на категорию без номера страницы
    page: int = 1
    city: Optional[str] = None
    total: Optional[int] = None  # сколько товаров в категории
    items: List[SearchItem] = field(default_factory=list)
    cost: int = 0  # 1 запрос за каждые 10 товаров страницы, вдвое больше с применённым городом
    warnings: Optional[List[ApiWarning]] = None  # предупреждения (city_not_supported, city_not_available); None, если их нет
    checked_at: Optional[str] = None
    raw: Dict[str, Any] = field(default_factory=dict, repr=False)

    @classmethod
    def from_json(cls, data: dict) -> "CategoryResult":
        """Создаёт CategoryResult из объекта JSON."""
        r = _build(cls, data)
        r.items = [_build(SearchItem, i) for i in data.get("items") or []]
        r.warnings = _warnings(data)
        return r


@dataclass
class City:
    """Город: ключ для параметра city и название."""

    key: str = ""
    name: str = ""


@dataclass
class Sites:
    """Ответ /v1/sites: где работают поиск и категории, ключи городов."""

    categories: List[str] = field(default_factory=list)
    search: List[str] = field(default_factory=list)
    cities: List[City] = field(default_factory=list)
    city_sites: List[str] = field(default_factory=list)  # сайты, где цена зависит от города

    @classmethod
    def from_json(cls, data: dict) -> "Sites":
        """Создаёт Sites из объекта JSON."""
        s = _build(cls, data)
        s.cities = [_build(City, c) for c in data.get("cities") or []]
        return s


@dataclass
class Account:
    """Ответ /v1/account: тариф и остаток лимита."""

    plan: Optional[str] = None  # trial, free или платный тариф; None — тарифа нет
    active: bool = False
    paid_until: Optional[str] = None
    month_start: Optional[str] = None
    month_end: Optional[str] = None
    requests_limit: int = 0  # ответов в месяц
    requests_used: int = 0
    requests_left: int = 0
    per_minute: int = 0  # запросов в минуту


# ---------------------------------------------------------------- ошибки


class PriceApiError(Exception):
    """Ошибка API (ответ 4xx/5xx) или не удалось получить ответ.

    ``status`` — HTTP-код (0, если ответа не было), ``code`` — код ошибки API:
    invalid_key, no_subscription, quota_exceeded, invalid_url, no_price, timeout...
    """

    def __init__(self, status: int, code: str, message: str, body: Optional[dict] = None):
        super().__init__(message)
        self.status = status
        self.code = code
        self.message = message
        self.body = body


class PageError(PriceApiError):
    """422 запроса по ссылке на товар: страница не загрузилась (not_loaded, no_answer, too_large), это защита
    от ботов (invalid_page) или сайт говорит, что такой страницы нет (not_found).

    Страница, которая загрузилась без цены или описания, — не исключение, а обычный ответ
    (см. ``Price.price_error``). В ``page_title`` — заголовок того, что загрузилось вместо товара.
    """

    def __init__(self, code: str, message: str, page_title: Optional[str], body: Optional[dict]):
        super().__init__(422, code, message, body)
        self.page_title = page_title


class PendingTimeout(PriceApiError):
    """Общий таймаут истёк, а страница ещё грузилась.

    Для пакета ссылок в ``partial_results`` — готовые ссылки (ok или error).
    """

    def __init__(self, message: str, partial_results: Optional[List[PricesItem]] = None):
        super().__init__(0, "timeout", message)
        self.partial_results = partial_results


# ---------------------------------------------------------------- HTTP


def urllib_transport(method: str, url: str, headers: Dict[str, str], body: Optional[bytes], timeout: float):
    """HTTP-запрос через стандартный urllib. Ответы 4xx/5xx возвращает, а не бросает."""
    request = urllib.request.Request(url, data=body, headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            return response.status, {k.lower(): v for k, v in response.headers.items()}, response.read()
    except urllib.error.HTTPError as e:
        return e.code, {k.lower(): v for k, v in (e.headers or {}).items()}, e.read()


# ---------------------------------------------------------------- клиент


class PriceApiClient:
    """Клиент PriceAPI.

    :param api_key: ключ из кабинета https://priceapi.ru/cabinet/keys (``pa_...``)
    :param base_url: https://priceapi.ru или https://urltoprice.com для международного сайта
    :param timeout: сколько всего секунд длится один вызов, с ожиданием загрузки и повторами
    :param wait: сколько секунд сервер держит один запрос, ожидая страницу (0..120)
    :param retry_delay: пауза перед повтором, если API не сказал, сколько ждать
    :param transport: замена HTTP-слоя (прокси, свои сессии, тесты), см. :data:`Transport`
    :param sleep: функция паузы (подменяется в тестах)
    :param clock: монотонные часы в секундах (подменяются в тестах)
    """

    def __init__(
        self,
        api_key: str,
        base_url: str = DEFAULT_BASE_URL,
        timeout: float = 300,
        wait: int = 60,
        retry_delay: float = 5,
        transport: Optional[Transport] = None,
        sleep: Callable[[float], None] = time.sleep,
        clock: Callable[[], float] = time.monotonic,
    ):
        if not api_key or not api_key.strip():
            raise ValueError("Нужен ключ API")
        self.api_key = api_key.strip()
        self.base_url = base_url.rstrip("/")
        self.timeout = timeout
        self.wait = wait
        self.retry_delay = retry_delay
        self._transport = transport or urllib_transport
        self._sleep = sleep
        self._clock = clock

    # ---- методы API

    def price(self, url: str, *, max_age: Optional[int] = None, city: Optional[str] = None, timeout: Optional[float] = None) -> Price:
        """Цена, наличие, название и продавец товара по ссылке на его страницу (POST /v1/price).

        Тратит 1 запрос, или 2 за цену с применённым городом; сколько потрачено — в ``cost``.

        Если страница загрузилась, а цены на ней нет («цена по запросу»), это обычный ответ: ``price`` None,
        ``price_error`` говорит почему, остальные поля — что нашлось; лимит такой ответ не тратит.

        :param url: ссылка на страницу товара
        :param max_age: сколько секунд сохранённый ответ считается свежим (300..604800)
        :param city: ключ города, см. :meth:`sites`. Работает только на сайтах из ``Sites.city_sites``; на остальных
            ответ — без города, с предупреждением в ``warnings``. На urltoprice.com городов нет.
        :param timeout: сколько всего ждать, секунд; по умолчанию — таймаут клиента
        :raises PageError: 422, страница не загрузилась или это не страница товара (not_loaded, invalid_page, not_found...)
        :raises PendingTimeout: страница ещё грузилась, когда истёк таймаут
        :raises PriceApiError: любая другая ошибка
        """
        data = self._product_page("/v1/price", url, max_age, city, timeout)
        price = Price.from_json(data)
        if price.price_error is None:
            price.price_error = _build(ErrorInfo, data.get("error"))
        return price

    def details(self, url: str, *, max_age: Optional[int] = None, city: Optional[str] = None, timeout: Optional[float] = None) -> DetailsResult:
        """Описание товара по ссылке (POST /v1/details). Тратит 1 запрос (``cost``).

        Фото, текст, бренд, артикулы, категории, характеристики, таблицы размеров, размеры и цвета с ценой
        и наличием, предложения других продавцов. Та же загрузка страницы, что и для цены: после :meth:`price`
        той же ссылки ответ приходит сразу.

        Страница загрузилась, а описания на ней нет — обычный ответ: ``details_error`` говорит почему (no_details),
        в ``details`` — то немногое, что нашлось (категории, артикул), или None; лимит не тратит, ``cost`` 0.

        :raises PageError: 422, страница не загрузилась или это не страница товара
        :raises PendingTimeout: страница ещё грузилась, когда истёк таймаут
        :raises PriceApiError: любая другая ошибка
        """
        return DetailsResult.from_json(self._product_page("/v1/details", url, max_age, city, timeout))

    def product(self, url: str, *, max_age: Optional[int] = None, city: Optional[str] = None, timeout: Optional[float] = None) -> Product:
        """Цена и описание товара одним ответом (POST /v1/product).

        Тратит запросы цены (1, или 2 с применённым городом) и 1 за описание, каждое — только если оно есть;
        сколько потрачено — в ``cost``. Если цены нет, а описание есть,
        ``price`` равно None, а ``price_error`` говорит почему.

        Нет ни цены, ни описания — тоже обычный ответ: ``price`` и ``details`` None, ``price_error`` говорит
        почему; лимит не тратит.

        :raises PageError: 422, страница не загрузилась или это не страница товара
        :raises PendingTimeout: страница ещё грузилась, когда истёк таймаут
        :raises PriceApiError: любая другая ошибка
        """
        data = self._product_page("/v1/product", url, max_age, city, timeout)
        product = Product.from_json(data)
        if product.price_error is None:
            product.price_error = _build(ErrorInfo, data.get("error"))
        return product

    def _product_page(self, path: str, url: str, max_age: Optional[int], city: Optional[str], timeout: Optional[float]) -> dict:
        """Один запрос по ссылке на товар: /v1/price, /v1/details или /v1/product."""
        if not url:
            raise ValueError("Нужна ссылка")
        return self._send("POST", path, lambda wait: {"url": url, "max_age": max_age, "wait": wait, "city": city}, self._deadline(timeout))

    def prices(self, urls: Iterable[str], *, max_age: Optional[int] = None, city: Optional[str] = None, timeout: Optional[float] = None) -> List[PricesItem]:
        """Цены по многим ссылкам (POST /v1/prices, частями по 100).

        Ждёт, пока не останется ссылок в статусе pending, повторяя запрос только для них. Каждая ссылка
        возвращается один раз, со статусом "ok" или "error", в порядке запроса (``url`` — нормализованная ссылка).
        Каждая ссылка со статусом "ok" тратит 1 запрос (2 с применённым городом, ``cost``).

        :raises PendingTimeout: часть страниц ещё грузилась; готовые ссылки — в ``partial_results``
        """
        given = [u for u in urls if u]
        deadline = self._deadline(timeout)
        result: List[PricesItem] = []
        for start in range(0, len(given), MAX_BATCH):
            pending = given[start:start + MAX_BATCH]
            order: Optional[List[PricesItem]] = None
            while True:
                send = pending
                data = self._send("POST", "/v1/prices", lambda wait: {"urls": send, "max_age": max_age, "wait": wait, "city": city}, deadline)
                items = [PricesItem.from_json(x) for x in data.get("results") or []]
                if order is None:
                    order = items
                else:
                    # подставляем готовые ответы на место ссылок, которые ждали
                    done = {}
                    for item in items:
                        done.setdefault(item.url, item)
                    order = [done.get(x.url, x) if x.status == "pending" else x for x in order]
                pending = list(dict.fromkeys(x.url for x in order if x.status == "pending"))
                if not pending:
                    break
                pause = data.get("retry_after") or self.retry_delay
                if not self._pause(pause, deadline):
                    result.extend(x for x in order if x.status != "pending")
                    raise PendingTimeout(f"PriceAPI: страниц ещё загружалось, когда истёк таймаут: {len(pending)}", result)
            result.extend(order)
        return result

    def search(self, site: str, query: str, *, page: Optional[int] = None, city: Optional[str] = None,
               max_age: Optional[int] = None, timeout: Optional[float] = None) -> SearchResult:
        """Страница результатов поиска магазина (POST /v1/search).

        Тратит 1 запрос за каждые 10 товаров страницы, вдвое больше с применённым городом (``cost``).

        :param site: домен магазина, например "wildberries.ru"
        :param query: что искать
        :param page: номер страницы, 1..50
        :param city: ключ города; работает только на сайтах из ``Sites.city_sites``, на остальных — предупреждение
            в ``warnings``. На urltoprice.com городов нет.
        """
        if not site or not query:
            raise ValueError("Нужны сайт и текст запроса")
        data = self._send("POST", "/v1/search", lambda wait: {"site": site, "query": query, "page": page, "city": city, "max_age": max_age, "wait": wait},
                          self._deadline(timeout))
        return SearchResult.from_json(data)

    def category(self, url: str, *, page: Optional[int] = None, city: Optional[str] = None,
                 max_age: Optional[int] = None, timeout: Optional[float] = None) -> CategoryResult:
        """Страница товаров категории магазина по её ссылке (POST /v1/category).

        Тратит 1 запрос за каждые 10 товаров страницы, вдвое больше с применённым городом (``cost``).

        :param url: ссылка на категорию, как в браузере
        :param page: номер страницы, 1..50
        :param city: ключ города; работает только на сайтах из ``Sites.city_sites``, на остальных — предупреждение
            в ``warnings``. На urltoprice.com городов нет.
        """
        if not url:
            raise ValueError("Нужна ссылка")
        data = self._send("POST", "/v1/category", lambda wait: {"url": url, "page": page, "city": city, "max_age": max_age, "wait": wait},
                          self._deadline(timeout))
        return CategoryResult.from_json(data)

    def sites(self) -> Sites:
        """Сайты, где работают поиск и категории, и ключи городов (GET /v1/sites). Не тратит лимит."""
        return Sites.from_json(self._send("GET", "/v1/sites", None, self._deadline(None)))

    def account(self) -> Account:
        """Тариф и сколько ответов осталось в этом месяце (GET /v1/account). Не тратит лимит."""
        return _build(Account, self._send("GET", "/v1/account", None, self._deadline(None)))

    # ---- цикл ожидания

    def _deadline(self, timeout: Optional[float]) -> float:
        """Момент по часам клиента, после которого ждать больше нельзя."""
        return self._clock() + (self.timeout if timeout is None else timeout)

    def _pause(self, seconds: float, deadline: float) -> bool:
        """Спит, если пауза не выйдет за срок; иначе возвращает False."""
        seconds = max(0.0, float(seconds))
        if self._clock() + seconds >= deadline:
            return False
        self._sleep(seconds)
        return True

    def _send(self, method: str, path: str, make_body: Optional[Callable[[int], dict]], deadline: float) -> dict:
        """Один вызов API со всем ожиданием.

        202 — пауза retry_after и тот же запрос; 429 rate_limited, 5xx и сетевой сбой — пауза и повтор;
        200 — разобранный JSON; всё остальное — исключение.
        """
        failures = 0
        while True:
            left = deadline - self._clock()
            if left <= 0:
                raise PendingTimeout("PriceAPI: истёк таймаут")
            wait = max(0, min(self.wait, 120, int(left)))
            headers = {"Authorization": "Bearer " + self.api_key, "Accept": "application/json", "User-Agent": "z3l-priceapiru-client-python"}
            body = None
            if make_body is not None:
                payload = {k: v for k, v in make_body(wait).items() if v is not None}
                body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
                headers["Content-Type"] = "application/json; charset=utf-8"

            try:
                status, response_headers, raw = self._transport(method, self.base_url + path, headers, body, wait + 30)
            except (OSError, urllib.error.URLError) as e:
                # сетевой сбой или зависшее соединение: повтор с растущей паузой
                failures += 1
                if not self._pause(self._backoff(failures), deadline):
                    raise PendingTimeout(f"PriceAPI: нет ответа до истечения таймаута: {e}") from e
                continue

            data = _parse(raw)
            if status == 200:
                if not isinstance(data, dict):
                    raise PriceApiError(200, "invalid_answer", "PriceAPI: ответ — не JSON: " + _short(raw))
                return data
            # 422 о странице товара, которая загрузилась без цены или описания: в ответе есть title (у страницы,
            # что не загрузилась, его нет) — это обычный ответ с тем, что нашлось
            if status == 422 and path in _PRODUCT_PATHS and isinstance(data, dict) and "title" in data:
                return data

            error = data.get("error") if isinstance(data, dict) and isinstance(data.get("error"), dict) else {}
            retry_after = _retry_after(data, response_headers)

            if status == 202:
                # страница ещё грузится: ждём, сколько сказал API, и повторяем тот же запрос
                if not self._pause(retry_after if retry_after is not None else self.retry_delay, deadline):
                    raise PendingTimeout("PriceAPI: страница ещё загружалась, когда истёк таймаут")
                continue

            if (status == 429 and error.get("code") == "rate_limited") or status >= 500:
                # лимит в минуту или временная ошибка сервера: пауза и повтор
                failures += 1
                pause = retry_after if retry_after is not None else (10 if status == 429 else self._backoff(failures))
                if not self._pause(pause, deadline):
                    raise _error(status, error, data, raw, path)
                continue

            raise _error(status, error, data, raw, path)

    def _backoff(self, failures: int) -> float:
        """Растущая пауза после сбоя: 5, 10, 20, 30 секунд."""
        return min(30.0, self.retry_delay * 2 ** min(failures - 1, 5))


def _parse(raw: bytes) -> Any:
    """Разбирает JSON ответа; None, если это не JSON."""
    try:
        return json.loads(raw.decode("utf-8")) if raw else None
    except (ValueError, UnicodeDecodeError):
        return None


def _retry_after(data: Any, headers: Dict[str, str]) -> Optional[float]:
    """Сколько ждать перед повтором: retry_after из тела или заголовок Retry-After."""
    if isinstance(data, dict) and isinstance(data.get("retry_after"), (int, float)):
        return float(data["retry_after"])
    try:
        return float(headers.get("retry-after", ""))
    except ValueError:
        return None


def _short(raw: bytes) -> str:
    """Начало длинного ответа для сообщения об ошибке."""
    text = raw.decode("utf-8", "replace")
    return text if len(text) <= 300 else text[:300] + "..."


# Пути запросов по ссылке на товар: их 422 о загрузившейся странице — обычный ответ, остальные — PageError.
_PRODUCT_PATHS = ("/v1/price", "/v1/details", "/v1/product")


def _error(status: int, error: dict, data: Any, raw: bytes, path: str) -> PriceApiError:
    """Исключение по ответу с ошибкой; для 422 товара — PageError с заголовком загруженной страницы."""
    code = error.get("code") or f"http_{status}"
    message = f"PriceAPI {status} {code}: {error.get('message') or _short(raw)}"
    body = data if isinstance(data, dict) else None
    if status == 422 and path in _PRODUCT_PATHS:
        return PageError(code, message, error.get("page_title"), body)
    return PriceApiError(status, code, message, body)
