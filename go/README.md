# Клиент PriceAPI для Go

Цена, наличие, описание, размеры и предложения продавцов товара по ссылке с любого сайта через [PriceAPI](https://priceapi.ru).
Go 1.22+, только стандартная библиотека.

## Установка

```
go get github.com/romanti3172/z3l.PriceApiRu.Client/go
```

## Цена по ссылке

Клиент сам дожидается загрузки страницы. Пока API отвечает `202 pending`, клиент ждёт `retry_after`
секунд и повторяет запрос. Наружу приходит либо цена, либо ошибка `*priceapi.Error`.

```go
package main

import (
	"context"
	"fmt"
	"time"

	priceapi "github.com/romanti3172/z3l.PriceApiRu.Client/go"
)

func main() {
	api := priceapi.New("pa_ваш_ключ", &priceapi.Options{Timeout: 3 * time.Minute})

	p, err := api.Price(context.Background(), "https://www.wildberries.ru/catalog/1859943327/detail.aspx", nil)
	if e, ok := priceapi.AsError(err); ok {
		switch {
		case e.IsTimeout():
			fmt.Println("страница не успела загрузиться — повторите позже")
		case e.Status == 422: // страница не загрузилась (not_loaded), защита от ботов (invalid_page), нет такой (not_found)
			fmt.Println("не загрузилась:", e.Code, e.PageTitle)
		default: // 401 invalid_key, 402 no_subscription, 429 quota_exceeded...
			fmt.Println(e)
		}
		return
	} else if err != nil {
		panic(err) // отмена контекста
	}
	if p.PriceError != nil {
		// страница загрузилась, но цены нет («цена по запросу»); лимит такой ответ не тратит
		fmt.Println("нет цены:", p.PriceError.Code, p.Stock)
	} else if p.Price != nil {
		fmt.Println(*p.Title, *p.Price, *p.Currency, p.Stock)
	}
	if p.Seller != nil {
		fmt.Println("продавец:", *p.Seller)
	}
	fmt.Println("потрачено запросов:", p.Cost) // 1, или 2 за цену с применённым городом; 0 — без цены
	if p.Stock == priceapi.StockInStock {
		fmt.Println("можно купить")
	}
}
```

Поля, которые API может вернуть как `null`, — указатели. `Stock` — одно из `in_stock`, `on_order` (под заказ),
`in_transit` (в пути), `offline_only` (только в магазинах сети), `reserved` (единственный экземпляр зарезервирован или снят продавцом на время, может вернуться в продажу), `out_of_stock`,
`unknown`; константы `Stock*`.
`Cost` — сколько запросов лимита занял ответ. `Warnings` — предупреждения обычного ответа (например, город
к сайту не применить: `WarningCityNotSupported`, `WarningCityNotAvailable`); `nil`, если их нет.

## Описание товара

`Details` — фото, текст, бренд, артикулы, категории, характеристики, таблицы размеров, размеры и цвета
с ценой и наличием, предложения других продавцов. `Product` — цена и описание одним ответом.
Все три метода берут одну и ту же загрузку страницы: после цены описание той же ссылки приходит сразу.
Цена тратит 1 запрос (2 с применённым городом), описание — 1; `Product` — цену и ещё 1 за описание, если оно есть.
Сколько потрачено — в `Cost`. Страница без описания — обычный ответ: `DetailsError` с причиной (`no_details`),
в `Details` — то немногое, что нашлось (категории, артикул), или `nil`; бесплатно. В `Product` без цены —
`Price == nil` и `PriceError` с причиной. У характеристик недвижимости и авто есть ещё `Key` (area, year, mileage...)
и значение числом (`Number`) или кодом (`Code`).

```go
d, err := api.Details(ctx, url, nil)
if err == nil && d.DetailsError == nil {
	for _, v := range d.Details.Variants { // поля-указатели могут быть nil; цены — в валюте d.Currency
		if v.Size != nil && v.Price != nil {
			fmt.Println(*v.Size, *v.Price, v.Stock)
		}
	}
	for _, o := range d.Details.Offers {
		if o.Seller != nil && o.Price != nil {
			fmt.Println(*o.Seller, *o.Price)
		}
	}
}

both, err := api.Product(ctx, url, nil)
if err == nil && both.Price == nil {
	fmt.Println("цены нет:", both.PriceError.Code)
}
```

## Много ссылок

Список любой длины: клиент делит его на части по 100. Запрос повторяется только для ссылок
в статусе pending, пока все не будут готовы. Каждая ссылка со статусом ok тратит 1 запрос (2 с применённым
городом, `it.Cost`).

```go
items, err := api.Prices(ctx, []string{"https://...", "https://..."}, nil)
for _, it := range items {
	if it.Status == "ok" && it.Price != nil { // ok без цены — товара нет в наличии
		fmt.Println(it.URL, *it.Price, it.Cost)
	} else {
		fmt.Println(it.URL, it.Error.Code)
	}
}
```

Если таймаут истёк, а часть страниц ещё грузится, клиент возвращает ошибку с `IsTimeout()`.
Готовые ссылки лежат в `e.PartialResults`.

## Поиск, категории, лимит

```go
found, err := api.Search(ctx, "wildberries.ru", "ноутбук", &priceapi.ListOptions{Page: 1})
category, err := api.Category(ctx, "https://www.dns-shop.ru/catalog/17a8a01d16404e77/smartfony/", nil)
account, err := api.Account(ctx) // account.RequestsLeft
sites, err := api.Sites(ctx)
```

Поиск и категория тратят 1 запрос за каждые 10 товаров страницы, вдвое больше с применённым городом (`Cost`).
Если запрос — название бренда и магазин (dns-shop.ru) показал страницу бренда вместо поиска, в `found.Warnings` —
предупреждение `WarningBrandPage`: в `Items` — те немногие товары, что на этой странице, а в `Links`
предупреждения — ссылки на категории бренда (их товары — через `Category`).

Город: `&priceapi.PriceOptions{City: "spb"}` (у поиска и категорий — `ListOptions.City`). Он работает только
на сайтах из `sites.CitySites`; на остальных ответ приходит без города, с предупреждением в `Warnings`.
Цена для города, отличного от города сайта по умолчанию, стоит 2 запроса. На urltoprice.com городов нет.

## Настройки

`priceapi.Options`: `BaseURL` (по умолчанию `https://priceapi.ru`), `Timeout` (5 минут), `Wait` (60 с,
сколько сервер держит один запрос), `RetryDelay` (5 с), `HTTPClient`.

## Тесты

```
go test ./...
```

Тесты работают на локальном `httptest`-сервере, к priceapi.ru не обращаются.
