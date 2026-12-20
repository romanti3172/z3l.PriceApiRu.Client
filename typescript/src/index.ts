/**
 * Клиент PriceAPI (priceapi.ru): цена, наличие и описание товара по ссылке на его страницу.
 *
 * Каждый метод сам дожидается загрузки страницы: если API ответил 202 (status "pending"), клиент
 * ждёт `retry_after` секунд и повторяет тот же запрос, пока не придёт готовый ответ или не истечёт
 * общий таймаут. Превышение лимита в минуту (429 rate_limited), ответы 5xx и сетевые сбои тоже
 * повторяются с паузой; остальные ошибки сразу бросаются как PriceApiError.
 */

/**
 * Наличие: in_stock — можно купить; on_order — под заказ или предзаказ; in_transit — в пути в магазин;
 * offline_only — только в магазинах сети, не онлайн; out_of_stock — нет; unknown — страница не сообщает.
 */
export type Stock = "in_stock" | "on_order" | "in_transit" | "offline_only" | "out_of_stock" | "unknown";

/** Значения поля stock. */
export const Stock = {
  InStock: "in_stock",
  OnOrder: "on_order",
  InTransit: "in_transit",
  OfflineOnly: "offline_only",
  OutOfStock: "out_of_stock",
  Unknown: "unknown",
} as const satisfies Record<string, Stock>;

/** Одна характеристика товара. */
export interface Spec { name: string; value: string }
/** Таблица размеров или моделей со страницы товара. */
export interface Table { title: string | null; columns: string[]; rows: string[][] }

/** Размер или цвет товара; цены — в валюте ответа. */
export interface Variant {
  /** Ссылка на вариант (его точная цена — через price()); null, если размер выбирается на той же странице. */
  url: string | null;
  color: string | null;
  /** Размер, как его называет магазин: 48, 42-44. */
  size: string | null;
  /** Другое обозначение размера: M для 48. */
  size_alt: string | null;
  /** true — вариант, который открывает запрошенная ссылка. */
  current: boolean;
  price: number | null;
  old_price: number | null;
  stock: Stock;
  /** Сколько штук у магазина, если он говорит. */
  quantity: number | null;
  image: string | null;
}

/** Предложение продавца на карточке товара; цены — в валюте ответа. */
export interface Offer {
  url: string | null;
  seller: string | null;
  /** true — предложение, которое открывает запрошенная ссылка. */
  current: boolean;
  price: number | null;
  old_price: number | null;
  stock: Stock;
  /** Сколько штук у продавца, если он говорит. */
  quantity: number | null;
}

/** Что страница сообщает о товаре; любое поле может быть null. */
export interface Details {
  /** Главное фото. */
  image?: string | null;
  /** Все фото. */
  images?: string[] | null;
  /** Описание простым текстом. */
  description?: string | null;
  brand?: string | null;
  /** Артикул производителя, одинаковый во всех магазинах. */
  mpn?: string | null;
  /** Собственный артикул магазина. */
  sku?: string | null;
  /** Оценка покупателей по пятибалльной шкале. */
  rating?: number | null;
  /** Сколько отзывов за оценкой (оценок, если магазин сообщает только их). */
  reviews?: number | null;
  /** Характеристики в порядке страницы. */
  specs?: Spec[] | null;
  /** Категории из «хлебных крошек», от самой широкой. */
  categories?: string[] | null;
  /** Таблицы размеров и моделей. */
  tables?: Table[] | null;
  /** Размеры и цвета с ценой и наличием; что заполнено, зависит от магазина. */
  variants?: Variant[] | null;
  /** Предложения других продавцов того же товара. */
  offers?: Offer[] | null;
}

/** Ответ /v1/price: цена товара по ссылке. */
export interface Price {
  /** Нормализованная ссылка: без меток отслеживания и якоря. */
  url: string;
  /** Текущая цена; null, если товара нет и цена не показана. */
  price: number | null;
  /** Зачёркнутая цена до скидки; null, если её нет. */
  old_price: number | null;
  /** Код валюты ISO 4217: RUB, KZT, USD... */
  currency: string | null;
  /** Наличие, см. Stock. */
  stock: Stock;
  /** Название товара. */
  title: string | null;
  /** Продавец на маркетплейсе; null на сайте самого магазина или если страница не сообщает. */
  seller: string | null;
  /** Откуда цена: jsonld, microdata, meta, site или vision; null, если цены нет. */
  source: string | null;
  /**
   * Почему нет цены, если страница загрузилась без неё: no_price («цена по запросу»), price_not_in_text...
   * Такой ответ лимит не тратит: price null, остальные поля — что нашлось на странице. null, если цена есть.
   */
  price_error: ErrorInfo | null;
  /** Город, для которого цена; null, если неизвестен. */
  city: string | null;
  /** Когда загружена страница: ISO 8601, UTC. */
  checked_at: string;
  /** true — ответ из сохранённой загрузки не старше max_age. */
  cached: boolean;
}

/** Описание ошибки из ответа API: код (no_price, not_loaded...), текст, заголовок загруженной страницы (<title>). */
export interface ErrorInfo { code: string; message?: string; page_title?: string | null }

/** Ответ /v1/details: описание товара по ссылке (та же загрузка страницы, что и для цены). */
export interface DetailsResult {
  url: string;
  title: string | null;
  /** Продавец на маркетплейсе. */
  seller: string | null;
  /** Валюта цен размеров и предложений; null, если на странице нет цены. */
  currency: string | null;
  /** Фото, описание, характеристики, размеры, предложения продавцов; null, если описания нет (такой ответ лимит не тратит). */
  details: Details | null;
  city: string | null;
  checked_at: string;
  cached: boolean;
}

/**
 * Ответ /v1/product: цена и описание одним ответом. Если нашлось только одно из двух, другое null,
 * а price_error говорит, почему нет цены.
 */
export interface Product {
  url: string;
  /** Текущая цена; null, если её нет (см. price_error) или товара нет в наличии. */
  price: number | null;
  old_price: number | null;
  currency: string | null;
  stock: Stock;
  title: string | null;
  seller: string | null;
  /** Откуда цена; null, если цены нет. */
  source: string | null;
  /** null, если описания нет. */
  details: Details | null;
  /** Почему нет цены: no_price, price_not_in_text...; null, если цена есть. Нет ни цены, ни описания — ответ лимит не тратит. */
  price_error: ErrorInfo | null;
  city: string | null;
  checked_at: string;
  cached: boolean;
}

/** Одна ссылка из /v1/prices: статус "ok" — поля цены, "error" — поле `error`. */
export interface PricesItem extends Partial<Omit<Price, "url">> {
  url: string;
  status: "ok" | "error";
  error?: ErrorInfo;
}

/** Товар на странице поиска или категории; price — цена из карточки в выдаче. */
export interface SearchItem {
  url: string;
  title: string | null;
  brand: string | null;
  price: number | null;
  old_price: number | null;
  currency: string | null;
  stock: Stock;
  rating: number | null;
  reviews: number | null;
  seller: string | null;
}

/** Ответ /v1/search: страница результатов поиска магазина. */
export interface SearchResult {
  site: string;
  query: string;
  page: number;
  city: string | null;
  total: number | null;
  items: SearchItem[];
  /** Сколько ответов лимита занял этот ответ. */
  cost: number;
  checked_at: string;
  cached: boolean;
}

/** Ответ /v1/category: страница товаров категории. */
export interface CategoryResult {
  site: string;
  url: string;
  page: number;
  city: string | null;
  total: number | null;
  items: SearchItem[];
  cost: number;
  checked_at: string;
  cached: boolean;
}

/** Ответ /v1/sites: где работают поиск и категории, ключи городов. */
export interface Sites {
  categories: string[];
  search: string[];
  cities: { key: string; name: string }[];
  city_sites: string[];
}

/** Ответ /v1/account: тариф и остаток лимита (requests_left). */
export interface Account {
  plan: string | null;
  active: boolean;
  paid_until?: string | null;
  month_start?: string;
  month_end?: string;
  requests_limit?: number;
  requests_used?: number;
  requests_left?: number;
  per_minute?: number;
}

/** Настройки клиента; значения по умолчанию подходят. */
export interface ClientOptions {
  /** Адрес API: по умолчанию https://priceapi.ru, для международного сайта — https://urltoprice.com. */
  baseUrl?: string;
  /** Сколько всего миллисекунд длится один вызов, с ожиданием загрузки и повторами. По умолчанию 300000 (5 минут). */
  timeoutMs?: number;
  /** Сколько секунд сервер держит один запрос, ожидая страницу (0..120). По умолчанию 60. */
  wait?: number;
  /** Пауза перед повтором, если API не сказал, сколько ждать, мс. По умолчанию 5000. */
  retryDelayMs?: number;
  /** Замена fetch (прокси, тесты). */
  fetch?: typeof fetch;
  /** Замена паузы (тесты). */
  sleep?: (ms: number) => Promise<void>;
  /** Замена часов (тесты), мс. */
  now?: () => number;
}

/** Параметры price(), details(), product() и prices(). */
export interface PriceOptions {
  /** Сколько секунд сохранённый ответ считается свежим (300..604800). */
  maxAge?: number;
  /** Ключ города, см. sites(). */
  city?: string;
  /** Сколько всего ждать этот вызов, мс. */
  timeoutMs?: number;
  /** Отмена вызова. */
  signal?: AbortSignal;
}

/** Параметры search() и category(). */
export interface ListOptions {
  /** Номер страницы, 1..50. */
  page?: number;
  /** Сколько секунд сохранённая страница считается свежей (60..3600). */
  maxAge?: number;
  city?: string;
  timeoutMs?: number;
  signal?: AbortSignal;
}

/** Ошибка API (ответ 4xx/5xx) или не удалось получить ответ. */
export class PriceApiError extends Error {
  /** HTTP-код ответа; 0, если ответа не было. */
  readonly status: number;
  /** Код ошибки API: invalid_key, no_subscription, quota_exceeded, invalid_url, no_price, timeout... */
  readonly code: string;
  /** Ответ с ошибкой. */
  readonly body: unknown;

  constructor(status: number, code: string, message: string, body?: unknown) {
    super(message);
    this.name = "PriceApiError";
    this.status = status;
    this.code = code;
    this.body = body;
  }
}

/**
 * 422 запроса по ссылке на товар: страница не загрузилась (not_loaded, no_answer, too_large), это защита от ботов
 * (invalid_page) или сайт говорит, что такой страницы нет (not_found). Страница, которая загрузилась без цены или
 * описания, — не исключение, а обычный ответ (см. Price.price_error).
 */
export class PageError extends PriceApiError {
  /** Заголовок загруженной страницы (<title>), если он есть: видно, что пришло вместо товара. */
  readonly pageTitle: string | null;

  constructor(code: string, message: string, pageTitle: string | null, body: unknown) {
    super(422, code, message, body);
    this.name = "PageError";
    this.pageTitle = pageTitle;
  }
}

/** Общий таймаут истёк, а страница ещё грузилась. */
export class PendingTimeoutError extends PriceApiError {
  /** Для пакета ссылок: готовые ссылки (ok или error) в порядке запроса. */
  readonly partialResults: PricesItem[] | null;

  constructor(message: string, partialResults: PricesItem[] | null = null) {
    super(0, "timeout", message);
    this.name = "PendingTimeoutError";
    this.partialResults = partialResults;
  }
}

/** Сколько ссылок API принимает в одном запросе /v1/prices; длинные списки отправляются частями. */
export const MAX_BATCH = 100;

/** Элемент ответа /v1/prices, включая статус pending. */
type RawItem = Omit<PricesItem, "status"> & { status: "ok" | "error" | "pending" };

/** Клиент PriceAPI. */
export class PriceApiClient {
  private readonly apiKey: string;
  private readonly baseUrl: string;
  private readonly timeoutMs: number;
  private readonly wait: number;
  private readonly retryDelayMs: number;
  private readonly fetchFn: typeof fetch;
  private readonly sleep: (ms: number) => Promise<void>;
  private readonly now: () => number;

  /**
   * Создаёт клиент.
   * @param apiKey ключ из кабинета https://priceapi.ru/cabinet/keys (pa_...)
   * @param options адрес, таймаут, ожидание
   */
  constructor(apiKey: string, options: ClientOptions = {}) {
    if (!apiKey || !apiKey.trim()) throw new Error("Нужен ключ API");
    this.apiKey = apiKey.trim();
    this.baseUrl = (options.baseUrl ?? "https://priceapi.ru").replace(/\/+$/, "");
    this.timeoutMs = options.timeoutMs ?? 300_000;
    this.wait = options.wait ?? 60;
    this.retryDelayMs = options.retryDelayMs ?? 5_000;
    this.fetchFn = options.fetch ?? ((input, init) => fetch(input, init));
    this.sleep = options.sleep ?? ((ms) => new Promise((resolve) => setTimeout(resolve, ms)));
    this.now = options.now ?? (() => Date.now());
  }

  /**
   * Цена, наличие, название и продавец товара по ссылке на его страницу (POST /v1/price). Тратит 1 запрос.
   * Если страница загрузилась, а цены на ней нет («цена по запросу»), это обычный ответ: price = null,
   * price_error говорит почему, остальные поля — что нашлось; лимит такой ответ не тратит.
   * @param url ссылка на страницу товара
   * @param options город, max_age, таймаут, отмена
   * @throws PageError 422: страница не загрузилась или это не страница товара (not_loaded, invalid_page, not_found...)
   * @throws PendingTimeoutError страница ещё грузилась, когда истёк таймаут
   * @throws PriceApiError любая другая ошибка
   */
  async price(url: string, options: PriceOptions = {}): Promise<Price> {
    return (await this.productPage("/v1/price", url, options)) as unknown as Price;
  }

  /**
   * Описание товара по ссылке (POST /v1/details): фото, текст, бренд, артикулы, категории, характеристики,
   * таблицы размеров, размеры и цвета с ценой и наличием, предложения других продавцов. Та же загрузка
   * страницы, что и для цены: после price() той же ссылки ответ приходит сразу. Тратит 1 запрос.
   * Страница загрузилась, а описания на ней нет — обычный ответ с details = null, лимит не тратит.
   * @throws PageError 422: страница не загрузилась или это не страница товара
   * @throws PendingTimeoutError страница ещё грузилась, когда истёк таймаут
   * @throws PriceApiError любая другая ошибка
   */
  async details(url: string, options: PriceOptions = {}): Promise<DetailsResult> {
    return (await this.productPage("/v1/details", url, options)) as unknown as DetailsResult;
  }

  /**
   * Цена и описание товара одним ответом (POST /v1/product). Тратит 1 запрос за цену и 1 за описание,
   * каждый — только если он есть. Если цены нет, а описание есть, price = null и price_error говорит почему.
   * Нет ни цены, ни описания — тоже обычный ответ: price и details null, price_error говорит почему; лимит не тратит.
   * @throws PageError 422: страница не загрузилась или это не страница товара
   * @throws PendingTimeoutError страница ещё грузилась, когда истёк таймаут
   * @throws PriceApiError любая другая ошибка
   */
  async product(url: string, options: PriceOptions = {}): Promise<Product> {
    return (await this.productPage("/v1/product", url, options)) as unknown as Product;
  }

  /** Один запрос по ссылке на товар: /v1/price, /v1/details или /v1/product. */
  private async productPage(path: string, url: string, options: PriceOptions): Promise<Record<string, unknown>> {
    if (!url) throw new Error("Нужна ссылка");
    const answer = (await this.send("POST", path,
      (wait) => ({ url, max_age: options.maxAge, wait, city: options.city }),
      this.deadline(options.timeoutMs), options.signal)) as Record<string, unknown>;
    // страница, что загрузилась без цены или описания, приходит как 422 с error: причина — в price_error
    const error = answer.error ?? null;
    delete answer.error;
    if (path !== "/v1/details") answer.price_error = answer.price_error ?? error;
    return answer;
  }

  /**
   * Цены по многим ссылкам (POST /v1/prices, частями по 100). Ждёт, пока не останется ссылок в статусе
   * pending, повторяя запрос только для них. Каждая ссылка возвращается один раз, со статусом ok или error,
   * в порядке запроса (`url` — нормализованная ссылка).
   * @param urls ссылки на страницы товаров
   * @param options город, max_age, таймаут, отмена
   * @throws PendingTimeoutError часть страниц ещё грузилась; готовые ссылки — в `partialResults`
   */
  async prices(urls: string[], options: PriceOptions = {}): Promise<PricesItem[]> {
    const given = urls.filter((x) => !!x);
    const deadline = this.deadline(options.timeoutMs);
    const result: PricesItem[] = [];
    for (let start = 0; start < given.length; start += MAX_BATCH) {
      let pending = given.slice(start, start + MAX_BATCH);
      let order: RawItem[] | null = null;
      for (;;) {
        const send = pending;
        const data = (await this.send("POST", "/v1/prices",
          (wait) => ({ urls: send, max_age: options.maxAge, wait, city: options.city }),
          deadline, options.signal)) as { results?: RawItem[]; retry_after?: number | null };
        const items = data.results ?? [];
        if (order === null) order = items;
        else {
          const done = new Map<string, RawItem>();
          for (const item of items) if (!done.has(item.url)) done.set(item.url, item);
          order = order.map((x) => (x.status === "pending" ? done.get(x.url) ?? x : x));
        }
        pending = [...new Set(order.filter((x) => x.status === "pending").map((x) => x.url))];
        if (pending.length === 0) break;
        const pause = data.retry_after ? data.retry_after * 1000 : this.retryDelayMs;
        if (!(await this.pause(pause, deadline))) {
          result.push(...(order.filter((x) => x.status !== "pending") as PricesItem[]));
          throw new PendingTimeoutError(`PriceAPI: страниц ещё загружалось, когда истёк таймаут: ${pending.length}`, result);
        }
      }
      result.push(...(order as PricesItem[]));
    }
    return result;
  }

  /**
   * Страница результатов поиска магазина (POST /v1/search).
   * @param site домен магазина, например wildberries.ru
   * @param query что искать
   * @param options страница, город, max_age, таймаут
   */
  async search(site: string, query: string, options: ListOptions = {}): Promise<SearchResult> {
    if (!site || !query) throw new Error("Нужны сайт и текст запроса");
    return (await this.send("POST", "/v1/search",
      (wait) => ({ site, query, page: options.page, city: options.city, max_age: options.maxAge, wait }),
      this.deadline(options.timeoutMs), options.signal)) as SearchResult;
  }

  /**
   * Страница товаров категории магазина по её ссылке (POST /v1/category).
   * @param url ссылка на категорию, как в браузере
   * @param options страница, город, max_age, таймаут
   */
  async category(url: string, options: ListOptions = {}): Promise<CategoryResult> {
    if (!url) throw new Error("Нужна ссылка");
    return (await this.send("POST", "/v1/category",
      (wait) => ({ url, page: options.page, city: options.city, max_age: options.maxAge, wait }),
      this.deadline(options.timeoutMs), options.signal)) as CategoryResult;
  }

  /** Сайты, где работают поиск и категории, и ключи городов (GET /v1/sites). Не тратит лимит. */
  async sites(): Promise<Sites> {
    return (await this.send("GET", "/v1/sites", null, this.deadline())) as Sites;
  }

  /** Тариф и сколько ответов осталось в этом месяце (GET /v1/account). Не тратит лимит. */
  async account(): Promise<Account> {
    return (await this.send("GET", "/v1/account", null, this.deadline())) as Account;
  }

  /** Момент, после которого ждать больше нельзя. */
  private deadline(timeoutMs?: number): number {
    return this.now() + (timeoutMs ?? this.timeoutMs);
  }

  /** Ждёт, если пауза не выйдет за срок; иначе возвращает false. */
  private async pause(ms: number, deadline: number): Promise<boolean> {
    ms = Math.max(0, ms);
    if (this.now() + ms >= deadline) return false;
    await this.sleep(ms);
    return true;
  }

  /** Растущая пауза после сбоя: 5, 10, 20, 30 секунд. */
  private backoff(failures: number): number {
    return Math.min(30_000, this.retryDelayMs * 2 ** Math.min(failures - 1, 5));
  }

  /**
   * Один вызов API со всем ожиданием: 202 — пауза retry_after и тот же запрос; 429 rate_limited, 5xx
   * и сетевой сбой — пауза и повтор; 200 — разобранный JSON; всё остальное — исключение.
   */
  private async send(method: "GET" | "POST", path: string, makeBody: ((wait: number) => object) | null,
    deadline: number, signal?: AbortSignal): Promise<unknown> {
    let failures = 0;
    for (;;) {
      const left = deadline - this.now();
      if (left <= 0) throw new PendingTimeoutError("PriceAPI: истёк таймаут");
      const wait = Math.max(0, Math.min(this.wait, 120, Math.floor(left / 1000)));
      const headers: Record<string, string> = { Authorization: `Bearer ${this.apiKey}`, Accept: "application/json" };
      let body: string | undefined;
      if (makeBody) {
        body = JSON.stringify(makeBody(wait));
        headers["Content-Type"] = "application/json";
      }

      let status: number;
      let text: string;
      let retryAfterHeader: string | null;
      const attempt = AbortSignal.timeout((wait + 30) * 1000);
      try {
        const response = await this.fetchFn(this.baseUrl + path, {
          method, headers, body, signal: signal ? AbortSignal.any([signal, attempt]) : attempt,
        });
        status = response.status;
        text = await response.text();
        retryAfterHeader = response.headers.get("retry-after");
      } catch (e) {
        if (signal?.aborted) throw e;
        // сетевой сбой или зависшее соединение: повтор с растущей паузой
        failures++;
        if (!(await this.pause(this.backoff(failures), deadline)))
          throw new PendingTimeoutError(`PriceAPI: нет ответа до истечения таймаута: ${(e as Error).message}`);
        continue;
      }

      const data = parse(text);
      if (status === 200) {
        if (data === undefined) throw new PriceApiError(200, "invalid_answer", `PriceAPI: ответ — не JSON: ${short(text)}`);
        return data;
      }
      // 422 о странице товара, которая загрузилась без цены или описания: в ответе есть title (у страницы,
      // что не загрузилась, его нет) — это обычный ответ с тем, что нашлось
      if (status === 422 && PRODUCT_PATHS.has(path) && data && typeof data === "object" && "title" in data) return data;

      const obj = (data && typeof data === "object" ? data : {}) as Record<string, unknown>;
      const error = (obj.error && typeof obj.error === "object" ? obj.error : {}) as ErrorInfo;
      const retryAfterMs = typeof obj.retry_after === "number"
        ? obj.retry_after * 1000
        : retryAfterHeader !== null && !isNaN(Number(retryAfterHeader)) ? Number(retryAfterHeader) * 1000 : null;

      if (status === 202) {
        // страница ещё грузится: ждём, сколько сказал API, и повторяем тот же запрос
        if (!(await this.pause(retryAfterMs ?? this.retryDelayMs, deadline)))
          throw new PendingTimeoutError("PriceAPI: страница ещё загружалась, когда истёк таймаут");
        continue;
      }

      if ((status === 429 && error.code === "rate_limited") || status >= 500) {
        failures++;
        const pause = retryAfterMs ?? (status === 429 ? 10_000 : this.backoff(failures));
        if (!(await this.pause(pause, deadline))) throw toError(status, error, obj, text, path);
        continue;
      }

      throw toError(status, error, obj, text, path);
    }
  }
}

/** Разбирает JSON ответа; undefined, если это не JSON. */
function parse(text: string): unknown {
  try {
    return text ? JSON.parse(text) : undefined;
  } catch {
    return undefined;
  }
}

/** Начало длинного ответа для сообщения об ошибке. */
function short(text: string): string {
  return text.length > 300 ? text.slice(0, 300) + "..." : text;
}

/** Пути запросов по ссылке на товар: их 422 о загрузившейся странице — обычный ответ, остальные — PageError. */
const PRODUCT_PATHS = new Set(["/v1/price", "/v1/details", "/v1/product"]);

/** Исключение по ответу с ошибкой; для 422 товара — PageError с заголовком загруженной страницы. */
function toError(status: number, error: ErrorInfo, body: Record<string, unknown>, text: string, path: string): PriceApiError {
  const code = error.code || `http_${status}`;
  const message = `PriceAPI ${status} ${code}: ${error.message ?? short(text)}`;
  if (status === 422 && PRODUCT_PATHS.has(path))
    return new PageError(code, message, error.page_title ?? null, body);
  return new PriceApiError(status, code, message, body);
}
