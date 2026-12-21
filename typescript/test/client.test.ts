// Тесты на подменённом fetch: к priceapi.ru ничего не уходит, паузы только сдвигают поддельные часы.
// Запуск: npm test (node --test; Node 22.18+ запускает TypeScript как есть)
import { test } from "node:test";
import assert from "node:assert/strict";
import { PageError, PendingTimeoutError, PriceApiClient, PriceApiError, Stock, WarningCode } from "../src/index.ts";

const URL_ = "https://shop.example.ru/product/1";
const PRICE = {
  url: URL_, price: 12990, old_price: 15990, currency: "RUB", stock: "in_stock", title: "Phone",
  seller: "Acme Store", source: "jsonld", city: null,
  checked_at: "2026-10-31T20:15:04Z",
};

/** Поддельный ответ сервера; status 0 — сетевой сбой. */
type Answer = { status: number; body?: unknown; retryAfter?: number };

/** Поддельный API: очередь ответов, записанные запросы, поддельные часы и клиент на них. */
function fake() {
  const answers: Answer[] = [];
  const requests: { method: string; url: string; headers: Record<string, string>; body: any }[] = [];
  const pauses: number[] = [];
  let now = 0;
  const fetchFn = (async (url: string, init: RequestInit) => {
    requests.push({ method: init.method!, url, headers: init.headers as Record<string, string>, body: init.body ? JSON.parse(init.body as string) : null });
    const a = answers.shift();
    if (!a) throw new Error("поддельные ответы кончились");
    if (a.status === 0) throw new TypeError("fetch failed");
    const headers: Record<string, string> = { "content-type": "application/json" };
    if (a.retryAfter !== undefined) headers["retry-after"] = String(a.retryAfter);
    return new Response(JSON.stringify(a.body), { status: a.status, headers });
  }) as unknown as typeof fetch;
  const client = (timeoutMs = 300_000) => new PriceApiClient("pa_test", {
    timeoutMs, fetch: fetchFn, now: () => now, sleep: async (ms) => { pauses.push(ms); now += ms; },
  });
  return { answers, requests, pauses, client };
}

test("цена: ждёт pending и повторяет тот же запрос", async () => {
  const f = fake();
  f.answers.push({ status: 202, body: { url: URL_, status: "pending", retry_after: 7 }, retryAfter: 7 });
  f.answers.push({ status: 202, body: { url: URL_, status: "pending", retry_after: 3 }, retryAfter: 3 });
  f.answers.push({ status: 200, body: PRICE });

  const price = await f.client().price(URL_, { city: "spb" });

  assert.equal(price.price, 12990);
  assert.equal(price.old_price, 15990);
  assert.equal(price.stock, Stock.InStock);
  assert.equal(price.seller, "Acme Store");
  assert.deepEqual(f.pauses, [7000, 3000]);
  assert.equal(f.requests.length, 3);
  for (const r of f.requests) {
    assert.equal(r.method, "POST");
    assert.ok(r.url.endsWith("/v1/price"));
    assert.equal(r.headers.Authorization, "Bearer pa_test");
    assert.deepEqual(r.body, { url: URL_, wait: 60, city: "spb" });
  }
});

test("pending дольше таймаута — ошибка timeout", async () => {
  const f = fake();
  for (let i = 0; i < 10; i++) f.answers.push({ status: 202, body: { status: "pending", retry_after: 10 }, retryAfter: 10 });
  await assert.rejects(f.client(25_000).price(URL_), (e: unknown) => e instanceof PendingTimeoutError && e.code === "timeout");
  assert.equal(f.requests.length, 3);
});

test("нет цены — обычный ответ: price null, причина в price_error", async () => {
  const f = fake();
  f.answers.push({ status: 422, body: { url: URL_, price: null, stock: "in_stock", title: "Price on request",
    seller: null, error: { code: "no_price", message: "No price", page_title: "Price on request" } } });
  const p = await f.client().price(URL_);
  assert.equal(p.price, null);
  assert.equal(p.price_error?.code, "no_price");
  assert.equal(p.price_error?.page_title, "Price on request");
  assert.equal(p.title, "Price on request");
  assert.equal(p.stock, Stock.InStock);
  assert.ok(!("error" in p));
  assert.equal(f.requests.length, 1);
});

test("страница не загрузилась — PageError с заголовком того, что пришло", async () => {
  const f = fake();
  f.answers.push({ status: 422, body: { url: URL_, error: { code: "invalid_page", message: "Bot protection", page_title: "Just a moment..." } } });
  await assert.rejects(f.client().price(URL_), (e: unknown) =>
    e instanceof PageError && e.status === 422 && e.code === "invalid_page" && e.pageTitle === "Just a moment..." && !("partial" in e));
});

test("ответ с ценой — price_error null", async () => {
  const f = fake();
  f.answers.push({ status: 200, body: { url: URL_, price: 100, currency: "RUB", stock: "in_stock", title: "X", seller: null, source: "jsonld" } });
  assert.equal((await f.client().price(URL_)).price_error, null);
});

test("наличие reserved: единственный экземпляр зарезервирован", async () => {
  const f = fake();
  f.answers.push({ status: 200, body: { ...PRICE, stock: "reserved" } });
  assert.equal((await f.client().price(URL_)).stock, Stock.Reserved);
});

test("описание: размеры, предложения, таблицы; запрос — POST /v1/details", async () => {
  const f = fake();
  f.answers.push({ status: 200, body: {
    url: URL_, title: "Dress", seller: "Shop", currency: "RUB",
    details: { image: "https://i/1.jpg", images: ["https://i/1.jpg"], description: "Text", brand: "Acme", mpn: null, sku: "A1", rating: 4.7, reviews: 55,
      categories: ["Women", "Dresses"], specs: [{ name: "Material", value: "Cotton" }],
      tables: [{ title: "Sizes", columns: ["RU", "INT"], rows: [["48", "M"]] }],
      variants: [{ url: null, color: "Red", size: "48", size_alt: "M", current: true, price: 1990, old_price: 2990, stock: "offline_only", quantity: 3, image: null, specs: [{ name: "Масса, кг", value: "8.7" }] }],
      offers: [{ url: URL_ + "?seller=2", seller: "Other", current: false, price: 2100, old_price: null, stock: "in_stock", quantity: null }] },
    city: "moscow", checked_at: "2026-12-20T10:00:00Z" } });

  const d = await f.client().details(URL_);

  assert.ok(f.requests[0].url.endsWith("/v1/details"));
  assert.equal(d.title, "Dress");
  assert.equal(d.seller, "Shop");
  assert.equal(d.details?.brand, "Acme");
  assert.equal(d.details?.tables?.[0].rows[0][1], "M");
  assert.equal(d.details?.rating, 4.7);
  assert.equal(d.details?.reviews, 55);
  const v = d.details!.variants![0];
  assert.equal(v.current, true);
  assert.equal(v.size_alt, "M");
  assert.equal(v.specs?.[0].value, "8.7");
  assert.equal(v.stock, Stock.OfflineOnly);
  assert.equal(v.quantity, 3);
  const o = d.details!.offers![0];
  assert.equal(o.seller, "Other");
  assert.equal(o.price, 2100);
});

test("страница без описания — обычный ответ с details null", async () => {
  const f = fake();
  f.answers.push({ status: 422, body: { url: URL_, currency: "RUB", title: "Phone", seller: null, details: null, city: null,
    error: { code: "no_details", message: "No description" } } });
  const d = await f.client().details(URL_);
  assert.equal(d.title, "Phone");
  assert.equal(d.details, null);
  assert.equal(d.details_error?.code, "no_details");
  assert.equal(d.cost, 0);
});

test("без описания страница может нести немногое найденное: категории, артикул", async () => {
  const f = fake();
  f.answers.push({ status: 422, body: { url: URL_, currency: null, title: "Phone", seller: null,
    details: { image: null, sku: "A-1", categories: ["Phones"], specs: null, variants: null, offers: null }, city: null,
    error: { code: "no_details", message: "No description" }, checked_at: "2026-12-20T10:00:00Z" } });
  const d = await f.client().details(URL_);
  assert.deepEqual(d.details?.categories, ["Phones"]);
  assert.equal(d.details?.sku, "A-1");
  assert.equal(d.details_error?.code, "no_details");
  assert.equal("error" in d, false);
});

test("цена с городом: cost 2; город, которого у сайта нет, — предупреждение, а не ошибка", async () => {
  const f = fake();
  f.answers.push({ status: 200, body: { ...PRICE, city: "spb", cost: 2 } });
  f.answers.push({ status: 200, body: { ...PRICE, cost: 1,
    warnings: [{ code: "city_not_supported", message: "The city parameter is not supported for shop.example.ru" }] } });
  const spb = await f.client().price(URL_, { city: "spb" });
  const other = await f.client().price(URL_, { city: "spb" });
  assert.equal(spb.cost, 2);
  assert.equal(spb.warnings, undefined);
  assert.equal(other.cost, 1);
  assert.equal(other.warnings?.length, 1);
  assert.equal(other.warnings?.[0].code, WarningCode.CityNotSupported);
});

test("характеристики с постоянным ключом несут значение числом или кодом", async () => {
  const f = fake();
  f.answers.push({ status: 200, body: { url: URL_, currency: "RUB", title: "Car", seller: null, city: null, cost: 1,
    checked_at: "2026-12-20T10:00:00Z",
    details: { specs: [
      { name: "Пробег", value: "64 300 км", key: "mileage", number: 64300 },
      { name: "Коробка", value: "автоматическая", key: "transmission", code: "at" },
      { name: "Цвет", value: "белый" }] } } });
  const d = await f.client().details(URL_);
  const specs = d.details!.specs!;
  assert.deepEqual([specs[0].key, specs[0].number], ["mileage", 64300]);
  assert.deepEqual([specs[1].key, specs[1].code], ["transmission", "at"]);
  assert.equal(specs[2].key, undefined);
  assert.equal(d.details_error, null);
  assert.equal(d.cost, 1);
});

test("ни цены, ни описания — обычный ответ product с price_error из error", async () => {
  const f = fake();
  f.answers.push({ status: 422, body: { url: URL_, price: null, currency: null, stock: "on_order", title: "Fan", seller: null, details: null,
    city: null, error: { code: "no_price", message: "Price on request" } } });
  const p = await f.client().product(URL_);
  assert.equal(p.price, null);
  assert.equal(p.details, null);
  assert.equal(p.stock, Stock.OnOrder);
  assert.equal(p.price_error?.code, "no_price");
});

test("цена и описание: без цены price null и price_error", async () => {
  const f = fake();
  f.answers.push({ status: 200, body: { url: URL_, price: null, old_price: null, currency: null, stock: "unknown", title: "Machine",
    seller: null, details: { brand: "Acme", specs: [{ name: "Power", value: "5 kW" }] }, source: null,
    price_error: { code: "no_price", message: "Price on request" }, city: null, checked_at: "2026-12-20T10:00:00Z" } });
  const p = await f.client().product(URL_);
  assert.ok(f.requests[0].url.endsWith("/v1/product"));
  assert.equal(p.price, null);
  assert.equal(p.stock, Stock.Unknown);
  assert.equal(p.price_error?.code, "no_price");
  assert.equal(p.details?.specs?.[0].value, "5 kW");
});

test("ошибки бросаются сразу, без повторов", async () => {
  for (const [status, code] of [[401, "invalid_key"], [402, "no_subscription"], [400, "invalid_url"], [429, "quota_exceeded"]] as const) {
    const f = fake();
    f.answers.push({ status, body: { error: { code, message: "m" } } });
    await assert.rejects(f.client().price(URL_), (e: unknown) =>
      e instanceof PriceApiError && !(e instanceof PageError) && e.status === status && e.code === code);
    assert.equal(f.requests.length, 1);
    assert.deepEqual(f.pauses, []);
  }
});

test("лимит в минуту, ошибка сервера и сетевой сбой повторяются", async () => {
  const f = fake();
  f.answers.push({ status: 429, body: { error: { code: "rate_limited", message: "m" } }, retryAfter: 4 });
  f.answers.push({ status: 503, body: { error: { code: "unavailable", message: "m" } }, retryAfter: 6 });
  f.answers.push({ status: 0 });
  f.answers.push({ status: 200, body: PRICE });

  const price = await f.client().price(URL_);

  assert.equal(price.price, 12990);
  assert.equal(f.requests.length, 4);
  assert.deepEqual(f.pauses.slice(0, 2), [4000, 6000]);
});

test("пакет: повторяются только ссылки в pending, порядок сохраняется", async () => {
  const f = fake();
  f.answers.push({ status: 200, body: { results: [
    { url: "https://a.ru/1", status: "ok", price: 100, cost: 1, warnings: [{ code: "city_not_available", message: "m" }] },
    { url: "https://b.ru/2", status: "pending" },
    { url: "https://c.ru/3", status: "error", error: { code: "not_loaded", message: "m" } },
  ], pending: 1, retry_after: 10 } });
  f.answers.push({ status: 200, body: { results: [{ url: "https://b.ru/2", status: "ok", price: 200 }], pending: 0, retry_after: null } });

  const items = await f.client().prices(["https://a.ru/1", "https://b.ru/2", "https://c.ru/3"]);

  assert.deepEqual(items.map((x) => x.url), ["https://a.ru/1", "https://b.ru/2", "https://c.ru/3"]);
  assert.deepEqual(items.map((x) => x.status), ["ok", "ok", "error"]);
  assert.equal(items[1].price, 200);
  assert.equal(items[0].cost, 1);
  assert.equal(items[0].warnings?.[0].code, WarningCode.CityNotAvailable);
  assert.equal(items[2].cost, 0);
  assert.equal("price_error" in items[0], false);
  assert.equal(items[2].error?.code, "not_loaded");
  assert.deepEqual(f.pauses, [10000]);
  assert.deepEqual(f.requests[1].body.urls, ["https://b.ru/2"]);
});

test("пакет: при таймауте отдаются готовые ссылки", async () => {
  const f = fake();
  for (let i = 0; i < 5; i++)
    f.answers.push({ status: 200, body: { results: [{ url: "https://a.ru/1", status: "ok", price: 1 }, { url: "https://b.ru/2", status: "pending" }], pending: 1, retry_after: 10 } });
  await assert.rejects(f.client().prices(["https://a.ru/1", "https://b.ru/2"], { timeoutMs: 15_000 }), (e: unknown) =>
    e instanceof PendingTimeoutError && e.partialResults?.length === 1 && e.partialResults[0].url === "https://a.ru/1");
});

test("пакет отправляется частями по 100", async () => {
  const f = fake();
  const urls = Array.from({ length: 150 }, (_, i) => `https://a.ru/${i}`);
  for (const part of [urls.slice(0, 100), urls.slice(100)])
    f.answers.push({ status: 200, body: { results: part.map((url) => ({ url, status: "ok", price: 1 })), pending: 0 } });
  const items = await f.client().prices(urls);
  assert.deepEqual(items.map((x) => x.url), urls);
  assert.equal(f.requests.length, 2);
});

test("поиск ждёт pending", async () => {
  const f = fake();
  f.answers.push({ status: 202, body: { site: "wildberries.ru", query: "ноутбук", page: 1, status: "pending", retry_after: 5 }, retryAfter: 5 });
  f.answers.push({ status: 200, body: { site: "wildberries.ru", query: "ноутбук", page: 1, total: 1000, cost: 2,
    warnings: [{ code: "city_not_available", message: "m" }],
    items: [{ url: "https://www.wildberries.ru/catalog/1/detail.aspx", title: "Laptop", price: 50000 }] } });
  const result = await f.client().search("wildberries.ru", "ноутбук");
  assert.equal(result.total, 1000);
  assert.equal(result.cost, 2);
  assert.equal(result.warnings?.[0].code, WarningCode.CityNotAvailable);
  assert.equal(result.items[0].price, 50000);
  assert.equal(f.requests.length, 2);
});

test("поиск по названию бренда: предупреждение brand_page со ссылками на категории бренда", async () => {
  const f = fake();
  f.answers.push({ status: 200, body: { site: "dns-shop.ru", query: "casio", page: 1, total: 3, cost: 1,
    warnings: [{ code: "brand_page", message: "m", links: ["https://www.dns-shop.ru/catalog/x/y/?brand=casio"] }],
    items: [{ url: "https://www.dns-shop.ru/product/1/", title: "Watch", price: 5000 }] } });
  const result = await f.client().search("dns-shop.ru", "casio");
  assert.equal(result.warnings?.[0].code, WarningCode.BrandPage);
  assert.deepEqual(result.warnings?.[0].links, ["https://www.dns-shop.ru/catalog/x/y/?brand=casio"]);
});

test("ошибка категории — обычная PriceApiError", async () => {
  const f = fake();
  f.answers.push({ status: 422, body: { site: "dns-shop.ru", url: "https://www.dns-shop.ru/catalog/x/", error: { code: "no_products", message: "m" } } });
  await assert.rejects(f.client().category("https://www.dns-shop.ru/catalog/x/"), (e: unknown) =>
    e instanceof PriceApiError && !(e instanceof PageError) && e.code === "no_products");
});

test("аккаунт", async () => {
  const f = fake();
  f.answers.push({ status: 200, body: { plan: "trial", active: true, requests_left: 990 } });
  const account = await f.client().account();
  assert.equal(account.requests_left, 990);
  assert.equal(f.requests[0].method, "GET");
});
