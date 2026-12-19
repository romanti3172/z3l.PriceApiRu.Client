"""Клиент PriceAPI (priceapi.ru): цена, наличие и характеристики товара по ссылке на его страницу.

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
    "Price",
    "Details",
    "Spec",
    "Table",
    "PricesItem",
    "ErrorInfo",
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


@dataclass
class Table:
    """Таблица размеров или моделей со страницы товара."""

    title: Optional[str] = None
    columns: Optional[List[str]] = None
    rows: Optional[List[List[str]]] = None


@dataclass
class Details:
    """Что страница сообщает о товаре; любое поле может быть None."""

    image: Optional[str] = None  # главное фото
    images: Optional[List[str]] = None  # все фото
    description: Optional[str] = None  # описание простым текстом
    brand: Optional[str] = None
    mpn: Optional[str] = None  # артикул производителя
    sku: Optional[str] = None  # артикул магазина
    specs: Optional[List[Spec]] = None  # характеристики в порядке страницы
    categories: Optional[List[str]] = None  # категории из «хлебных крошек», от самой широкой
    tables: Optional[List[Table]] = None  # таблицы размеров и моделей

    @classmethod
    def from_json(cls, data: Optional[dict]) -> Optional["Details"]:
        """Создаёт Details из объекта JSON."""
        d = _build(cls, data)
        if d is not None:
            if d.specs is not None:
                d.specs = [_build(Spec, s) for s in d.specs]
            if d.tables is not None:
                d.tables = [_build(Table, t) for t in d.tables]
        return d


@dataclass
class Price:
    """Ответ /v1/price: цена товара по ссылке."""

    url: str = ""  # нормализованная ссылка
    price: Optional[float] = None  # None, если товара нет и цена не показана
    old_price: Optional[float] = None  # зачёркнутая цена до скидки
    currency: Optional[str] = None  # код ISO 4217: RUB, KZT...
    in_stock: Optional[bool] = None  # можно ли купить; None — страница не сообщает
    stock: Optional[str] = None  # in_stock, on_order, in_transit, out_of_stock, unknown
    title: Optional[str] = None
    details: Optional[Details] = None
    source: Optional[str] = None  # откуда цена: jsonld, microdata, meta, site, vision
    city: Optional[str] = None  # город, для которого цена
    checked_at: Optional[str] = None  # когда загружена страница, ISO 8601, UTC
    cached: bool = False  # ответ из сохранённой загрузки
    raw: Dict[str, Any] = field(default_factory=dict, repr=False)  # исходный JSON

    @classmethod
    def from_json(cls, data: dict) -> "Price":
        """Создаёт Price из объекта JSON."""
        p = _build(cls, data)
        p.details = Details.from_json(data.get("details"))
        return p


@dataclass
class ErrorInfo:
    """Описание ошибки из ответа API."""

    code: str = ""  # no_price, not_loaded, invalid_url...
    message: Optional[str] = None
    page_title: Optional[str] = None  # заголовок страницы без цены


@dataclass
class PricesItem:
    """Одна ссылка из /v1/prices: статус "ok" — поля цены, "error" — поле ``error``."""

    url: str = ""
    status: str = ""
    price: Optional[float] = None
    old_price: Optional[float] = None
    currency: Optional[str] = None
    in_stock: Optional[bool] = None
    stock: Optional[str] = None
    title: Optional[str] = None
    details: Optional[Details] = None
    source: Optional[str] = None
    city: Optional[str] = None
    error: Optional[ErrorInfo] = None
    checked_at: Optional[str] = None
    cached: bool = False
    raw: Dict[str, Any] = field(default_factory=dict, repr=False)

    @property
    def ok(self) -> bool:
        """Есть ответ с ценой или «нет в наличии»."""
        return self.status == "ok"

    @classmethod
    def from_json(cls, data: dict) -> "PricesItem":
        """Создаёт PricesItem из объекта JSON."""
        p = _build(cls, data)
        p.details = Details.from_json(data.get("details"))
        p.error = _build(ErrorInfo, data.get("error"))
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
    in_stock: Optional[bool] = None
    stock: Optional[str] = None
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
    cost: int = 0  # сколько ответов лимита занял ответ
    checked_at: Optional[str] = None
    cached: bool = False
    raw: Dict[str, Any] = field(default_factory=dict, repr=False)

    @classmethod
    def from_json(cls, data: dict) -> "SearchResult":
        """Создаёт SearchResult из объекта JSON."""
        r = _build(cls, data)
        r.items = [_build(SearchItem, i) for i in data.get("items") or []]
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
    cost: int = 0
    checked_at: Optional[str] = None
    cached: bool = False
    raw: Dict[str, Any] = field(default_factory=dict, repr=False)

    @classmethod
    def from_json(cls, data: dict) -> "CategoryResult":
        """Создаёт CategoryResult из объекта JSON."""
        r = _build(cls, data)
        r.items = [_build(SearchItem, i) for i in data.get("items") or []]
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
    """422: страница не загрузилась или на ней нет цены. В ``partial`` — то, что на ней нашлось."""

    def __init__(self, code: str, message: str, partial: Optional[Price], page_title: Optional[str], body: Optional[dict]):
        super().__init__(422, code, message, body)
        self.partial = partial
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
        """Цена, наличие и характеристики товара по ссылке на его страницу (POST /v1/price).

        :param url: ссылка на страницу товара
        :param max_age: сколько секунд сохранённый ответ считается свежим (300..604800)
        :param city: ключ города, см. :meth:`sites`
        :param timeout: сколько всего ждать, секунд; по умолчанию — таймаут клиента
        :raises PageError: 422, страница не загрузилась или на ней нет цены (в ``partial`` — название, наличие, характеристики)
        :raises PendingTimeout: страница ещё грузилась, когда истёк таймаут
        :raises PriceApiError: любая другая ошибка
        """
        if not url:
            raise ValueError("Нужна ссылка")
        data = self._send("POST", "/v1/price", lambda wait: {"url": url, "max_age": max_age, "wait": wait, "city": city}, self._deadline(timeout))
        return Price.from_json(data)

    def prices(self, urls: Iterable[str], *, max_age: Optional[int] = None, city: Optional[str] = None, timeout: Optional[float] = None) -> List[PricesItem]:
        """Цены по многим ссылкам (POST /v1/prices, частями по 100).

        Ждёт, пока не останется ссылок в статусе pending, повторяя запрос только для них. Каждая ссылка
        возвращается один раз, со статусом "ok" или "error", в порядке запроса (``url`` — нормализованная ссылка).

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

        :param site: домен магазина, например "wildberries.ru"
        :param query: что искать
        :param page: номер страницы, 1..50
        """
        if not site or not query:
            raise ValueError("Нужны сайт и текст запроса")
        data = self._send("POST", "/v1/search", lambda wait: {"site": site, "query": query, "page": page, "city": city, "max_age": max_age, "wait": wait},
                          self._deadline(timeout))
        return SearchResult.from_json(data)

    def category(self, url: str, *, page: Optional[int] = None, city: Optional[str] = None,
                 max_age: Optional[int] = None, timeout: Optional[float] = None) -> CategoryResult:
        """Страница товаров категории магазина по её ссылке (POST /v1/category).

        :param url: ссылка на категорию, как в браузере
        :param page: номер страницы, 1..50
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


def _error(status: int, error: dict, data: Any, raw: bytes, path: str) -> PriceApiError:
    """Исключение по ответу с ошибкой; для 422 цены — с тем, что нашлось на странице."""
    code = error.get("code") or f"http_{status}"
    message = f"PriceAPI {status} {code}: {error.get('message') or _short(raw)}"
    body = data if isinstance(data, dict) else None
    if status == 422 and path == "/v1/price":
        partial = Price.from_json(body) if body else None
        return PageError(code, message, partial, error.get("page_title"), body)
    return PriceApiError(status, code, message, body)
