# z3l-priceapiru-client — клиент PriceAPI для JavaScript и TypeScript

Цена, наличие, фото и характеристики товара по ссылке с любого сайта через [PriceAPI](https://priceapi.ru).
Node.js 20+ (или любая среда с `fetch`), без зависимостей, типы в комплекте.

## Установка

```
npm install z3l-priceapiru-client
```

## Цена по ссылке

Клиент сам дожидается загрузки страницы. Пока API отвечает `202 pending`, клиент ждёт `retry_after`
секунд и повторяет запрос. Наружу приходит либо цена, либо исключение.

```ts
import { PriceApiClient, PageError, PendingTimeoutError, PriceApiError } from "z3l-priceapiru-client";

const api = new PriceApiClient("pa_ваш_ключ", { timeoutMs: 180_000 }); // сколько всего ждать

try {
  const p = await api.price("https://www.wildberries.ru/catalog/1859943327/detail.aspx");
  console.log(p.title, p.price, p.currency, "было", p.old_price, p.stock, p.details?.brand);
} catch (e) {
  if (e instanceof PageError) console.log("нет цены:", e.code, e.partial?.title); // no_price, not_loaded...
  else if (e instanceof PendingTimeoutError) console.log("страница не успела загрузиться");
  else if (e instanceof PriceApiError) console.log(e.status, e.code, e.message); // invalid_key, quota_exceeded...
  else throw e;
}
```

## Много ссылок

Список любой длины: клиент делит его на части по 100. Запрос повторяется только для ссылок
в статусе pending, пока все не будут готовы.

```ts
const items = await api.prices(["https://...", "https://..."]);
for (const item of items) console.log(item.url, item.status === "ok" ? item.price : item.error?.code);
```

Если таймаут истёк, а часть страниц ещё грузится, клиент бросает `PendingTimeoutError`.
Готовые ссылки лежат в `partialResults`.

## Поиск, категории, лимит

```ts
const found = await api.search("wildberries.ru", "ноутбук", { page: 1 });
const category = await api.category("https://www.dns-shop.ru/catalog/17a8a01d16404e77/smartfony/");
const { requests_left } = await api.account();
const sites = await api.sites();
```

Город: `api.price(url, { city: "spb" })`. Отмена: `{ signal }` из `AbortController`.

## Настройки

`new PriceApiClient(apiKey, { baseUrl, timeoutMs, wait, retryDelayMs, fetch })`:

- `baseUrl`: по умолчанию `https://priceapi.ru`, `https://urltoprice.com` — международный сайт;
- `timeoutMs`: общее время на вызов, 300000;
- `wait`: сколько секунд сервер держит один запрос (0..120), 60;
- `retryDelayMs`: пауза, если API не сказал, сколько ждать, 5000;
- `fetch`: своя реализация fetch (прокси, тесты).

## Сборка и тесты

```
npm install
npm test        # node --test, на подменённом fetch: к priceapi.ru не обращается
npm run build   # dist/
```
