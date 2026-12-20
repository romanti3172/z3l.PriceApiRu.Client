# Клиенты PriceAPI — z3l.PriceApiRu.Client

Официальные клиентские библиотеки для [PriceAPI](https://priceapi.ru): по ссылке на товар с любого сайта
API отдаёт цену, старую цену, валюту, наличие, название и продавца, а отдельным запросом — описание:
фото, характеристики, размеры и цвета, предложения других продавцов. Всё в JSON.

| Язык | Папка | Пакет | Установка |
|---|---|---|---|
| C# / .NET | [csharp](csharp) | NuGet `z3l.PriceApiRu.Client` | `dotnet add package z3l.PriceApiRu.Client` |
| Python | [python](python) | PyPI `z3l-priceapiru-client` | `pip install z3l-priceapiru-client` |
| JavaScript / TypeScript | [typescript](typescript) | npm `z3l-priceapiru-client` | `npm install z3l-priceapiru-client` |
| PHP | [php](php) | Packagist `z3l/priceapiru-client` | `composer require z3l/priceapiru-client` |
| Go | [go](go) | `github.com/romanti3172/z3l.PriceApiRu.Client/go` | `go get github.com/romanti3172/z3l.PriceApiRu.Client/go` |
| 1С:Предприятие 8.3 | [1c](1c) | общий модуль `ПрайсАПИ` | скопировать модуль в конфигурацию |

## Что умеют все клиенты

- **Цена по ссылке** — `/v1/price`: цена, старая цена, валюта, наличие (`stock`), название, продавец.
- **Описание по ссылке** — `/v1/details`: фото, текст, бренд, артикулы, категории, характеристики, таблицы
  размеров, размеры и цвета (`variants`) с ценой и наличием, предложения продавцов (`offers`).
- **Цена и описание одним ответом** — `/v1/product`. Все три берут одну загрузку страницы и тратят
  по 1 запросу за цену и за описание.
- **Пакет ссылок** — `/v1/prices`. Длинный список клиент сам делит на части по 100.
- **Поиск по сайту магазина** — `/v1/search`.
- **Товары категории** — `/v1/category`.
- **Остаток лимита** — `/v1/account`; **сайты и города** — `/v1/sites`.

**Главное: клиент сам дожидается загрузки страницы.** Если страница ещё грузится, API отвечает
`202` со `status: "pending"` и `retry_after`. Клиент ждёт `retry_after` секунд и повторяет тот же
запрос, пока не придёт готовый ответ или не истечёт общий таймаут, который вы задаёте (по умолчанию
5 минут). Вызывающий код получает либо готовый ответ, либо ошибку — `pending` наружу не выходит.

В пакете ссылок клиент повторяет запрос **только для ссылок в статусе pending**. Если повторить весь
список, готовые ссылки засчитаются в лимит ещё раз.

Остальные ответы:

| Ответ | Что делает клиент |
|---|---|
| `200` | отдаёт ответ |
| `202` pending | ждёт `retry_after` и повторяет тот же запрос |
| `429 rate_limited` | ждёт `Retry-After` и повторяет |
| `5xx`, сетевой сбой | повторяет с растущей паузой (5, 10, 20, 30 с) |
| `422` страница загрузилась, но на ней нет цены (или описания) | обычный ответ: цена `null`, причина в `price_error` (`no_price`...), остальные поля — что нашлось на странице; лимит не тратится |
| `422` страница не загрузилась или это не товар | ошибка со своим кодом (`not_loaded`, `invalid_page`, `not_found`...) и заголовком загруженной страницы |
| `400`, `401`, `402`, `429 quota_exceeded` | ошибка сразу, без повторов |
| таймаут истёк, а страница ещё грузится | ошибка с кодом `timeout`; для пакета — с уже готовыми ссылками |

Наличие — одно поле `stock`: `in_stock` (можно купить), `on_order` (под заказ), `in_transit` (в пути),
`offline_only` (только в магазинах сети, не онлайн), `out_of_stock`, `unknown` (страница не сообщает).

Ответы `202`, `4xx` и `5xx` в лимит не засчитываются. Ключ передаётся в заголовке
`Authorization: Bearer pa_...`. Ключи создаются в [кабинете](https://priceapi.ru/cabinet/keys):
после регистрации и подтверждения почты дают 1000 бесплатных ответов.

Полная документация API: https://priceapi.ru/docs.

## Тесты

Тесты работают на подменённом HTTP: ни одного запроса к priceapi.ru, лимит не тратится.

```
cd csharp && dotnet test
cd python && python -m unittest discover -s tests
cd typescript && npm install && npm test
php php/tests/run.php
cd go && go test ./...
```

## Выпуск

Одна версия на все пакеты. Поднять версию в `csharp/src/z3l.PriceApiRu.Client/z3l.PriceApiRu.Client.csproj`,
`python/pyproject.toml`, `python/src/priceapiru/__init__.py`, `typescript/package.json`, дописать CHANGELOG.md,
закоммитить и запушить теги `vX.Y.Z` и `go/vX.Y.Z`. Workflow publish.yml публикует NuGet, PyPI и npm;
Packagist и Go забирают тег сами.

## Лицензия

MIT.
