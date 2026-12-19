// Тесты на подменённом fetch: к priceapi.ru ничего не уходит, паузы только сдвигают поддельные часы.
// Запуск: npm test (node --test; Node 22.18+ запускает TypeScript как есть)
import { test } from "node:test";
import assert from "node:assert/strict";
import { PageError, PendingTimeoutError, PriceApiClient, PriceApiError } from "../src/index.ts";

const URL_ = "https://shop.example.ru/product/1";
const PRICE = {
  url: URL_, price: 12990, old_price: 15990, currency: "RUB", in_stock: true, stock: "in_stock", title: "Phone",
  details: { brand: "Acme", specs: [{ name: "Storage", value: "256 GB" }] }, source: "jsonld", city: null,
  checked_at: "2026-10-31T20:15:04Z", cached: false,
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
  assert.equal(price.stock, "in_stock");
  assert.equal(price.details?.brand, "Acme");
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

test("нет цены — PageError с тем, что нашлось на странице", async () => {
  const f = fake();
  f.answers.push({ status: 422, body: { url: URL_, price: null, in_stock: true, stock: "in_stock", title: "Price on request",
    details: { brand: "Acme" }, error: { code: "no_price", message: "No price", page_title: "Price on request" } } });
  await assert.rejects(f.client().price(URL_), (e: unknown) =>
    e instanceof PageError && e.code === "no_price" && e.partial?.title === "Price on request" && e.partial?.details?.brand === "Acme");
  assert.equal(f.requests.length, 1);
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
    { url: "https://a.ru/1", status: "ok", price: 100 },
    { url: "https://b.ru/2", status: "pending" },
    { url: "https://c.ru/3", status: "error", error: { code: "not_loaded", message: "m" } },
  ], pending: 1, retry_after: 10 } });
  f.answers.push({ status: 200, body: { results: [{ url: "https://b.ru/2", status: "ok", price: 200 }], pending: 0, retry_after: null } });

  const items = await f.client().prices(["https://a.ru/1", "https://b.ru/2", "https://c.ru/3"]);

  assert.deepEqual(items.map((x) => x.url), ["https://a.ru/1", "https://b.ru/2", "https://c.ru/3"]);
  assert.deepEqual(items.map((x) => x.status), ["ok", "ok", "error"]);
  assert.equal(items[1].price, 200);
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
  f.answers.push({ status: 200, body: { site: "wildberries.ru", query: "ноутбук", page: 1, total: 1000, cost: 1, cached: false,
    items: [{ url: "https://www.wildberries.ru/catalog/1/detail.aspx", title: "Laptop", price: 50000 }] } });
  const result = await f.client().search("wildberries.ru", "ноутбук");
  assert.equal(result.total, 1000);
  assert.equal(result.items[0].price, 50000);
  assert.equal(f.requests.length, 2);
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
