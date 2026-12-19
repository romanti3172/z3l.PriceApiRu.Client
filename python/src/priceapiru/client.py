"""Client of PriceAPI (priceapi.ru): price, stock and details of a product by its page URL.

Every method waits for pages that are still loading (HTTP 202 / status "pending"): it sleeps
``retry_after`` seconds and repeats the same request until the answer is ready or the overall
timeout runs out. Rate limits (429 rate_limited), 5xx and network failures are retried with a
pause too; any other error is raised at once as :class:`PriceApiError`.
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
MAX_BATCH = 100

# transport(method, url, headers, body, timeout) -> (status, headers with lower-case names, body)
Transport = Callable[[str, str, Dict[str, str], Optional[bytes], float], Tuple[int, Dict[str, str], bytes]]


# ---------------------------------------------------------------- models


def _build(cls, data: Optional[dict]):
    """Builds a dataclass from a JSON object, ignoring fields it does not know."""
    if data is None:
        return None
    known = {f.name for f in fields(cls)}
    obj = cls(**{k: v for k, v in data.items() if k in known})
    if "raw" in known:
        obj.raw = data
    return obj


@dataclass
class Spec:
    name: str = ""
    value: str = ""


@dataclass
class Table:
    title: Optional[str] = None
    columns: Optional[List[str]] = None
    rows: Optional[List[List[str]]] = None


@dataclass
class Details:
    """What the page tells about the product; any field may be None."""

    image: Optional[str] = None
    images: Optional[List[str]] = None
    description: Optional[str] = None
    brand: Optional[str] = None
    mpn: Optional[str] = None
    sku: Optional[str] = None
    specs: Optional[List[Spec]] = None
    categories: Optional[List[str]] = None
    tables: Optional[List[Table]] = None

    @classmethod
    def from_json(cls, data: Optional[dict]) -> Optional["Details"]:
        d = _build(cls, data)
        if d is not None:
            if d.specs is not None:
                d.specs = [_build(Spec, s) for s in d.specs]
            if d.tables is not None:
                d.tables = [_build(Table, t) for t in d.tables]
        return d


@dataclass
class Price:
    """The answer of /v1/price."""

    url: str = ""
    price: Optional[float] = None
    old_price: Optional[float] = None
    currency: Optional[str] = None
    in_stock: Optional[bool] = None
    stock: Optional[str] = None  # in_stock, on_order, in_transit, out_of_stock, unknown
    title: Optional[str] = None
    details: Optional[Details] = None
    source: Optional[str] = None  # jsonld, microdata, meta, site, vision
    city: Optional[str] = None
    checked_at: Optional[str] = None  # ISO 8601, UTC
    cached: bool = False
    raw: Dict[str, Any] = field(default_factory=dict, repr=False)

    @classmethod
    def from_json(cls, data: dict) -> "Price":
        p = _build(cls, data)
        p.details = Details.from_json(data.get("details"))
        return p


@dataclass
class ErrorInfo:
    code: str = ""
    message: Optional[str] = None
    page_title: Optional[str] = None


@dataclass
class PricesItem:
    """One URL of /v1/prices: status "ok" carries the price fields, "error" carries ``error``."""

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
        return self.status == "ok"

    @classmethod
    def from_json(cls, data: dict) -> "PricesItem":
        p = _build(cls, data)
        p.details = Details.from_json(data.get("details"))
        p.error = _build(ErrorInfo, data.get("error"))
        return p


@dataclass
class SearchItem:
    url: str = ""
    title: Optional[str] = None
    brand: Optional[str] = None
    price: Optional[float] = None
    old_price: Optional[float] = None
    currency: Optional[str] = None
    in_stock: Optional[bool] = None
    stock: Optional[str] = None
    rating: Optional[float] = None
    reviews: Optional[int] = None
    seller: Optional[str] = None


@dataclass
class SearchResult:
    """The answer of /v1/search."""

    site: str = ""
    query: str = ""
    page: int = 1
    city: Optional[str] = None
    total: Optional[int] = None
    items: List[SearchItem] = field(default_factory=list)
    cost: int = 0
    checked_at: Optional[str] = None
    cached: bool = False
    raw: Dict[str, Any] = field(default_factory=dict, repr=False)

    @classmethod
    def from_json(cls, data: dict) -> "SearchResult":
        r = _build(cls, data)
        r.items = [_build(SearchItem, i) for i in data.get("items") or []]
        return r


@dataclass
class CategoryResult:
    """The answer of /v1/category."""

    site: str = ""
    url: str = ""
    page: int = 1
    city: Optional[str] = None
    total: Optional[int] = None
    items: List[SearchItem] = field(default_factory=list)
    cost: int = 0
    checked_at: Optional[str] = None
    cached: bool = False
    raw: Dict[str, Any] = field(default_factory=dict, repr=False)

    @classmethod
    def from_json(cls, data: dict) -> "CategoryResult":
        r = _build(cls, data)
        r.items = [_build(SearchItem, i) for i in data.get("items") or []]
        return r


@dataclass
class City:
    key: str = ""
    name: str = ""


@dataclass
class Sites:
    """The answer of /v1/sites."""

    categories: List[str] = field(default_factory=list)
    search: List[str] = field(default_factory=list)
    cities: List[City] = field(default_factory=list)
    city_sites: List[str] = field(default_factory=list)

    @classmethod
    def from_json(cls, data: dict) -> "Sites":
        s = _build(cls, data)
        s.cities = [_build(City, c) for c in data.get("cities") or []]
        return s


@dataclass
class Account:
    """The answer of /v1/account."""

    plan: Optional[str] = None
    active: bool = False
    paid_until: Optional[str] = None
    month_start: Optional[str] = None
    month_end: Optional[str] = None
    requests_limit: int = 0
    requests_used: int = 0
    requests_left: int = 0
    per_minute: int = 0


# ---------------------------------------------------------------- errors


class PriceApiError(Exception):
    """An error answer of the API (4xx/5xx) or a failure to get one.

    ``status`` is the HTTP status (0 when no answer came), ``code`` the API's code:
    invalid_key, no_subscription, quota_exceeded, invalid_url, no_price...
    """

    def __init__(self, status: int, code: str, message: str, body: Optional[dict] = None):
        super().__init__(message)
        self.status = status
        self.code = code
        self.message = message
        self.body = body


class PageError(PriceApiError):
    """422: the page did not load or has no price. ``partial`` holds what was found on it."""

    def __init__(self, code: str, message: str, partial: Optional[Price], page_title: Optional[str], body: Optional[dict]):
        super().__init__(422, code, message, body)
        self.partial = partial
        self.page_title = page_title


class PendingTimeout(PriceApiError):
    """The overall timeout ran out while the page was still loading.

    For a batch, ``partial_results`` holds the URLs that did finish (ok or error).
    """

    def __init__(self, message: str, partial_results: Optional[List[PricesItem]] = None):
        super().__init__(0, "timeout", message)
        self.partial_results = partial_results


# ---------------------------------------------------------------- transport


def urllib_transport(method: str, url: str, headers: Dict[str, str], body: Optional[bytes], timeout: float):
    request = urllib.request.Request(url, data=body, headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            return response.status, {k.lower(): v for k, v in response.headers.items()}, response.read()
    except urllib.error.HTTPError as e:
        return e.code, {k.lower(): v for k, v in (e.headers or {}).items()}, e.read()


# ---------------------------------------------------------------- client


class PriceApiClient:
    """Client of PriceAPI.

    :param api_key: the key from https://priceapi.ru/cabinet/keys (``pa_...``)
    :param base_url: https://priceapi.ru, or https://urltoprice.com for the international site
    :param timeout: overall seconds for one call, waiting for pending pages and retries included
    :param wait: seconds the server holds one request waiting for the page (0..120)
    :param retry_delay: pause before a retry when the API does not say how long to wait
    :param transport: replaces the HTTP layer (tests, proxies); see :data:`Transport`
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
            raise ValueError("API key is required")
        self.api_key = api_key.strip()
        self.base_url = base_url.rstrip("/")
        self.timeout = timeout
        self.wait = wait
        self.retry_delay = retry_delay
        self._transport = transport or urllib_transport
        self._sleep = sleep
        self._clock = clock

    # ---- public methods

    def price(self, url: str, *, max_age: Optional[int] = None, city: Optional[str] = None, timeout: Optional[float] = None) -> Price:
        """Price, stock and details by a product page URL (POST /v1/price).

        :raises PageError: 422, the page did not load or has no price (``partial`` has title, stock, details)
        :raises PendingTimeout: the page was still loading when the timeout ran out
        :raises PriceApiError: any other error
        """
        if not url:
            raise ValueError("URL is required")
        data = self._send("POST", "/v1/price", lambda wait: {"url": url, "max_age": max_age, "wait": wait, "city": city}, self._deadline(timeout))
        return Price.from_json(data)

    def prices(self, urls: Iterable[str], *, max_age: Optional[int] = None, city: Optional[str] = None, timeout: Optional[float] = None) -> List[PricesItem]:
        """Prices of many URLs (POST /v1/prices, by 100).

        Waits until no URL is pending, repeating the request only for the pending ones. Every URL
        comes back once, with status "ok" or "error", in the order given (``url`` is normalized).

        :raises PendingTimeout: some URLs were still loading; the finished ones are in ``partial_results``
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
                    raise PendingTimeout(f"PriceAPI: {len(pending)} page(s) were still loading when the timeout ran out", result)
            result.extend(order)
        return result

    def search(self, site: str, query: str, *, page: Optional[int] = None, city: Optional[str] = None,
               max_age: Optional[int] = None, timeout: Optional[float] = None) -> SearchResult:
        """A page of a store's own search results (POST /v1/search)."""
        if not site or not query:
            raise ValueError("site and query are required")
        data = self._send("POST", "/v1/search", lambda wait: {"site": site, "query": query, "page": page, "city": city, "max_age": max_age, "wait": wait},
                          self._deadline(timeout))
        return SearchResult.from_json(data)

    def category(self, url: str, *, page: Optional[int] = None, city: Optional[str] = None,
                 max_age: Optional[int] = None, timeout: Optional[float] = None) -> CategoryResult:
        """A page of the products of a store's category by its link (POST /v1/category)."""
        if not url:
            raise ValueError("URL is required")
        data = self._send("POST", "/v1/category", lambda wait: {"url": url, "page": page, "city": city, "max_age": max_age, "wait": wait},
                          self._deadline(timeout))
        return CategoryResult.from_json(data)

    def sites(self) -> Sites:
        """Sites of search and categories, city keys (GET /v1/sites). Free."""
        return Sites.from_json(self._send("GET", "/v1/sites", None, self._deadline(None)))

    def account(self) -> Account:
        """The plan and the responses left this month (GET /v1/account). Free."""
        return _build(Account, self._send("GET", "/v1/account", None, self._deadline(None)))

    # ---- the waiting loop

    def _deadline(self, timeout: Optional[float]) -> float:
        return self._clock() + (self.timeout if timeout is None else timeout)

    def _pause(self, seconds: float, deadline: float) -> bool:
        """Sleeps unless the pause would go past the deadline; False then."""
        seconds = max(0.0, float(seconds))
        if self._clock() + seconds >= deadline:
            return False
        self._sleep(seconds)
        return True

    def _send(self, method: str, path: str, make_body: Optional[Callable[[int], dict]], deadline: float) -> dict:
        failures = 0
        while True:
            left = deadline - self._clock()
            if left <= 0:
                raise PendingTimeout("PriceAPI: the timeout ran out")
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
                # network failure or a hung connection: retry with a growing pause
                failures += 1
                if not self._pause(self._backoff(failures), deadline):
                    raise PendingTimeout(f"PriceAPI: no answer before the timeout: {e}") from e
                continue

            data = _parse(raw)
            if status == 200:
                if not isinstance(data, dict):
                    raise PriceApiError(200, "invalid_answer", "PriceAPI: the answer is not JSON: " + _short(raw))
                return data

            error = data.get("error") if isinstance(data, dict) and isinstance(data.get("error"), dict) else {}
            retry_after = _retry_after(data, response_headers)

            if status == 202:
                # the page is still loading: wait as asked and repeat the same request
                if not self._pause(retry_after if retry_after is not None else self.retry_delay, deadline):
                    raise PendingTimeout("PriceAPI: the page was still loading when the timeout ran out")
                continue

            if (status == 429 and error.get("code") == "rate_limited") or status >= 500:
                failures += 1
                pause = retry_after if retry_after is not None else (10 if status == 429 else self._backoff(failures))
                if not self._pause(pause, deadline):
                    raise _error(status, error, data, raw, path)
                continue

            raise _error(status, error, data, raw, path)

    def _backoff(self, failures: int) -> float:
        return min(30.0, self.retry_delay * 2 ** min(failures - 1, 5))


def _parse(raw: bytes) -> Any:
    try:
        return json.loads(raw.decode("utf-8")) if raw else None
    except (ValueError, UnicodeDecodeError):
        return None


def _retry_after(data: Any, headers: Dict[str, str]) -> Optional[float]:
    if isinstance(data, dict) and isinstance(data.get("retry_after"), (int, float)):
        return float(data["retry_after"])
    try:
        return float(headers.get("retry-after", ""))
    except ValueError:
        return None


def _short(raw: bytes) -> str:
    text = raw.decode("utf-8", "replace")
    return text if len(text) <= 300 else text[:300] + "..."


def _error(status: int, error: dict, data: Any, raw: bytes, path: str) -> PriceApiError:
    code = error.get("code") or f"http_{status}"
    message = f"PriceAPI {status} {code}: {error.get('message') or _short(raw)}"
    body = data if isinstance(data, dict) else None
    if status == 422 and path == "/v1/price":
        partial = Price.from_json(body) if body else None
        return PageError(code, message, partial, error.get("page_title"), body)
    return PriceApiError(status, code, message, body)
