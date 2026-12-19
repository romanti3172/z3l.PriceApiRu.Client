/**
 * Client of PriceAPI (priceapi.ru): price, stock and details of a product by its page URL.
 *
 * Every method waits for pages that are still loading (HTTP 202 / status "pending"): it pauses
 * `retry_after` seconds and repeats the same request until the answer is ready or the overall
 * timeout runs out. Rate limits (429 rate_limited), 5xx and network failures are retried with a
 * pause too; any other error is thrown at once as PriceApiError.
 */

export type Stock = "in_stock" | "on_order" | "in_transit" | "out_of_stock" | "unknown";

export interface Spec { name: string; value: string }
export interface Table { title: string | null; columns: string[]; rows: string[][] }

/** What the page tells about the product; any field may be null. */
export interface Details {
  image?: string | null;
  images?: string[] | null;
  description?: string | null;
  brand?: string | null;
  /** The maker's part number. */
  mpn?: string | null;
  /** The store's own article number. */
  sku?: string | null;
  specs?: Spec[] | null;
  /** Categories from the breadcrumb, the widest first. */
  categories?: string[] | null;
  tables?: Table[] | null;
}

/** The answer of /v1/price. */
export interface Price {
  url: string;
  price: number | null;
  old_price: number | null;
  currency: string | null;
  in_stock: boolean | null;
  stock: Stock;
  title: string | null;
  details: Details | null;
  /** jsonld, microdata, meta, site or vision. */
  source: string;
  city: string | null;
  /** ISO 8601, UTC. */
  checked_at: string;
  cached: boolean;
}

export interface ErrorInfo { code: string; message?: string; page_title?: string | null }

/** One URL of /v1/prices: status "ok" carries the price fields, "error" carries `error`. */
export interface PricesItem extends Partial<Omit<Price, "url">> {
  url: string;
  status: "ok" | "error";
  error?: ErrorInfo;
}

export interface SearchItem {
  url: string;
  title: string | null;
  brand: string | null;
  price: number | null;
  old_price: number | null;
  currency: string | null;
  in_stock: boolean | null;
  stock: Stock;
  rating: number | null;
  reviews: number | null;
  seller: string | null;
}

/** The answer of /v1/search. */
export interface SearchResult {
  site: string;
  query: string;
  page: number;
  city: string | null;
  total: number | null;
  items: SearchItem[];
  /** Responses of the quota this answer took. */
  cost: number;
  checked_at: string;
  cached: boolean;
}

/** The answer of /v1/category. */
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

/** The answer of /v1/sites. */
export interface Sites {
  categories: string[];
  search: string[];
  cities: { key: string; name: string }[];
  city_sites: string[];
}

/** The answer of /v1/account. */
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

export interface ClientOptions {
  /** https://priceapi.ru by default; https://urltoprice.com for the international site. */
  baseUrl?: string;
  /** Overall milliseconds for one call, waiting for pending pages and retries included. Default 300000 (5 min). */
  timeoutMs?: number;
  /** Seconds the server holds one request waiting for the page (0..120). Default 60. */
  wait?: number;
  /** Pause before a retry when the API does not say how long to wait, ms. Default 5000. */
  retryDelayMs?: number;
  /** Replaces fetch (tests, proxies). */
  fetch?: typeof fetch;
  /** Replaces the pause (tests). */
  sleep?: (ms: number) => Promise<void>;
  /** Replaces the clock (tests), ms. */
  now?: () => number;
}

export interface PriceOptions {
  /** Seconds a stored result counts as fresh (300..604800). */
  maxAge?: number;
  /** City key, see sites(). */
  city?: string;
  /** Overall milliseconds for this call. */
  timeoutMs?: number;
  signal?: AbortSignal;
}

export interface ListOptions {
  page?: number;
  /** Seconds a stored page counts as fresh (60..3600). */
  maxAge?: number;
  city?: string;
  timeoutMs?: number;
  signal?: AbortSignal;
}

/** An error answer of the API (4xx/5xx) or a failure to get one. */
export class PriceApiError extends Error {
  /** HTTP status; 0 when no answer came. */
  readonly status: number;
  /** invalid_key, no_subscription, quota_exceeded, invalid_url, no_price, timeout... */
  readonly code: string;
  readonly body: unknown;

  constructor(status: number, code: string, message: string, body?: unknown) {
    super(message);
    this.name = "PriceApiError";
    this.status = status;
    this.code = code;
    this.body = body;
  }
}

/** 422: the page did not load or has no price. `partial` holds what was found on it. */
export class PageError extends PriceApiError {
  readonly partial: Partial<Price> | null;
  readonly pageTitle: string | null;

  constructor(code: string, message: string, partial: Partial<Price> | null, pageTitle: string | null, body: unknown) {
    super(422, code, message, body);
    this.name = "PageError";
    this.partial = partial;
    this.pageTitle = pageTitle;
  }
}

/** The overall timeout ran out while the page was still loading. */
export class PendingTimeoutError extends PriceApiError {
  /** For a batch: the URLs that did finish (ok or error), in the order given. */
  readonly partialResults: PricesItem[] | null;

  constructor(message: string, partialResults: PricesItem[] | null = null) {
    super(0, "timeout", message);
    this.name = "PendingTimeoutError";
    this.partialResults = partialResults;
  }
}

/** The API takes up to 100 URLs in one /v1/prices request; longer lists are sent in parts. */
export const MAX_BATCH = 100;

type RawItem = Omit<PricesItem, "status"> & { status: "ok" | "error" | "pending" };

export class PriceApiClient {
  private readonly apiKey: string;
  private readonly baseUrl: string;
  private readonly timeoutMs: number;
  private readonly wait: number;
  private readonly retryDelayMs: number;
  private readonly fetchFn: typeof fetch;
  private readonly sleep: (ms: number) => Promise<void>;
  private readonly now: () => number;

  /** @param apiKey the key from https://priceapi.ru/cabinet/keys (pa_...) */
  constructor(apiKey: string, options: ClientOptions = {}) {
    if (!apiKey || !apiKey.trim()) throw new Error("API key is required");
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
   * Price, stock and details by a product page URL (POST /v1/price).
   * @throws PageError 422: the page did not load or has no price (`partial` has title, stock, details)
   * @throws PendingTimeoutError the page was still loading when the timeout ran out
   * @throws PriceApiError any other error
   */
  async price(url: string, options: PriceOptions = {}): Promise<Price> {
    if (!url) throw new Error("URL is required");
    return (await this.send("POST", "/v1/price",
      (wait) => ({ url, max_age: options.maxAge, wait, city: options.city }),
      this.deadline(options.timeoutMs), options.signal)) as Price;
  }

  /**
   * Prices of many URLs (POST /v1/prices, by 100). Waits until no URL is pending, repeating the request
   * only for the pending ones. Every URL comes back once, with status ok or error, in the order given
   * (`url` is the normalized URL).
   * @throws PendingTimeoutError some URLs were still loading; the finished ones are in `partialResults`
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
          throw new PendingTimeoutError(`PriceAPI: ${pending.length} page(s) were still loading when the timeout ran out`, result);
        }
      }
      result.push(...(order as PricesItem[]));
    }
    return result;
  }

  /** A page of a store's own search results (POST /v1/search). */
  async search(site: string, query: string, options: ListOptions = {}): Promise<SearchResult> {
    if (!site || !query) throw new Error("site and query are required");
    return (await this.send("POST", "/v1/search",
      (wait) => ({ site, query, page: options.page, city: options.city, max_age: options.maxAge, wait }),
      this.deadline(options.timeoutMs), options.signal)) as SearchResult;
  }

  /** A page of the products of a store's category by its link (POST /v1/category). */
  async category(url: string, options: ListOptions = {}): Promise<CategoryResult> {
    if (!url) throw new Error("URL is required");
    return (await this.send("POST", "/v1/category",
      (wait) => ({ url, page: options.page, city: options.city, max_age: options.maxAge, wait }),
      this.deadline(options.timeoutMs), options.signal)) as CategoryResult;
  }

  /** Sites of search and categories, city keys (GET /v1/sites). Free. */
  async sites(): Promise<Sites> {
    return (await this.send("GET", "/v1/sites", null, this.deadline())) as Sites;
  }

  /** The plan and the responses left this month (GET /v1/account). Free. */
  async account(): Promise<Account> {
    return (await this.send("GET", "/v1/account", null, this.deadline())) as Account;
  }

  private deadline(timeoutMs?: number): number {
    return this.now() + (timeoutMs ?? this.timeoutMs);
  }

  /** Waits unless the pause would go past the deadline; false then. */
  private async pause(ms: number, deadline: number): Promise<boolean> {
    ms = Math.max(0, ms);
    if (this.now() + ms >= deadline) return false;
    await this.sleep(ms);
    return true;
  }

  private backoff(failures: number): number {
    return Math.min(30_000, this.retryDelayMs * 2 ** Math.min(failures - 1, 5));
  }

  private async send(method: "GET" | "POST", path: string, makeBody: ((wait: number) => object) | null,
    deadline: number, signal?: AbortSignal): Promise<unknown> {
    let failures = 0;
    for (;;) {
      const left = deadline - this.now();
      if (left <= 0) throw new PendingTimeoutError("PriceAPI: the timeout ran out");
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
        // network failure or a hung connection: retry with a growing pause
        failures++;
        if (!(await this.pause(this.backoff(failures), deadline)))
          throw new PendingTimeoutError(`PriceAPI: no answer before the timeout: ${(e as Error).message}`);
        continue;
      }

      const data = parse(text);
      if (status === 200) {
        if (data === undefined) throw new PriceApiError(200, "invalid_answer", `PriceAPI: the answer is not JSON: ${short(text)}`);
        return data;
      }

      const obj = (data && typeof data === "object" ? data : {}) as Record<string, unknown>;
      const error = (obj.error && typeof obj.error === "object" ? obj.error : {}) as ErrorInfo;
      const retryAfterMs = typeof obj.retry_after === "number"
        ? obj.retry_after * 1000
        : retryAfterHeader !== null && !isNaN(Number(retryAfterHeader)) ? Number(retryAfterHeader) * 1000 : null;

      if (status === 202) {
        // the page is still loading: wait as asked and repeat the same request
        if (!(await this.pause(retryAfterMs ?? this.retryDelayMs, deadline)))
          throw new PendingTimeoutError("PriceAPI: the page was still loading when the timeout ran out");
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

function parse(text: string): unknown {
  try {
    return text ? JSON.parse(text) : undefined;
  } catch {
    return undefined;
  }
}

function short(text: string): string {
  return text.length > 300 ? text.slice(0, 300) + "..." : text;
}

function toError(status: number, error: ErrorInfo, body: Record<string, unknown>, text: string, path: string): PriceApiError {
  const code = error.code || `http_${status}`;
  const message = `PriceAPI ${status} ${code}: ${error.message ?? short(text)}`;
  if (status === 422 && path === "/v1/price")
    return new PageError(code, message, body.url ? (body as Partial<Price>) : null, error.page_title ?? null, body);
  return new PriceApiError(status, code, message, body);
}
