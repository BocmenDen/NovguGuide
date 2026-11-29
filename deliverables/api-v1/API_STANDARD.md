# Стандарт API ИИ-гида, v1 (черновик 2, на одобрение)

Простой контракт между приложением и сервером. Сервер отдаёт **контент** (что рассказать, что показать, куда пойти и почему).
Всё, что считает карта и телефон — расстояния, время в пути, линия маршрута, — делает фронтенд.

Содержание ответа (тексты, блоки, фото, факты, карта точек) — то же, что сейчас в стенде StoryLab; меняется только схема: без служебных полей и дублей.

## 1. Общие правила

- Базовый адрес: `/api/v1`. JSON (UTF-8), поля в camelCase.
- Сервер ничего не хранит о пользователе: профиль и «что уже видел» приходят в запросе.
- Нет данных — поле `null` (или пустой список). Сервер ничего не придумывает.
- Ошибка — всегда одного вида:
  ```json
  { "code": "object_not_found", "message": "Объект не найден.", "traceId": "…" }
  ```
  `bad_request` 400 · `object_not_found` 404 · `rate_limited` 429 · `provider_not_configured` 503 · `timeout` 504.
- Фото, координаты и личные данные в логи сервера не пишутся.

## 2. Эндпоинты

| Метод и путь | Что делает | Вход | Выход |
|---|---|---|---|
| `GET /health` | жив ли сервер, готовы ли источники | — | `{ status, checks[] }` |
| `GET /api/v1/profile/schema?lang=ru` | варианты настроек с подписями для экранов | — | поля профиля |
| `POST /api/v1/objects/recognize` | что за объект на фото | multipart: `photo`, `lat`, `lon` | `{ status, candidates: Place[] }` |
| `GET /api/v1/objects?query=&lat=&lon=` | поиск по названию и/или рядом с точкой | query-параметры | `{ objects: Place[] }` |
| `POST /api/v1/story` | рассказ об объекте по профилю + карта «Куда дальше» | `{ objectId, profile, seen }` | `Story` |
| `POST /api/v1/routes` | маршрут по интересам и времени | `{ origin: {lat, lon}, profile, seen }` | `Route` |

`POST /api/v1/story?stream=true` — тот же `Story` частями (NDJSON: `object` → блоки по одному → `map` → `done`), чтобы первый текст был виден через несколько секунд.

`status` распознавания: `recognized` (уверенно один), `ambiguous` (выбрать из `candidates`), `not_found`.

## 3. Профиль — один объект для всего

| Поле | Значения | По умолчанию | На что влияет |
|---|---|---|---|
| `interests` | 1–2 из: `architecture` · `historyPeople` · `legends` · `iconsFrescoes` · `viewsPhoto` | `[]` | блоки рассказа, точки карты и маршрута, причина «почему вам» |
| `style` | `basic` · `guide` · `kids` · `art` · `chronicle` | `guide` | манера текста (docs/aiguide/STYLES.md) |
| `depth` | `short` · `medium` · `detailed` | `medium` | сколько блоков и насколько подробно |
| `withChild` | `true` / `false` | `false` | блок «Найди на фасаде», простые слова |
| `transport` | `walk` · `bike` · `car` | `walk` | какие места войдут в маршрут |
| `timeBudgetMinutes` | 15–600 (кнопки 30/60/120/240) | `60` | сколько остановок в маршруте |
| `language` | `ru` · `en` | `ru` | язык всего ответа |

`seen` — что уже видел, чтобы не повторяться: `{ "objectIds": [], "factIds": [] }`.

## 4. Общие типы

### Place — место (в поиске, распознавании, на карте, в маршруте)
```json
{
  "id": "osm:way/27799141",
  "name": "Музей изобразительных искусств",
  "kind": "museum",
  "lat": 58.5218, "lon": 31.2698,
  "address": "Мерецкова-Волосова улица, 2",
  "photo": "https://…jpg",
  "website": null,
  "hours": { /* Hours или null */ }
}
```
`kind`: `temple` · `museum` · `monument` · `building` · `archaeology` · `viewpoint` · `place` (подпись по-русски/английски — на фронтенде).

### Hours — режим работы
```json
{
  "week": {
    "mon": null,
    "tue": [{ "open": "10:00", "close": "18:00" }],
    "wed": [{ "open": "10:00", "close": "18:00" }],
    "thu": [{ "open": "13:00", "close": "21:00" }],
    "fri": [{ "open": "10:00", "close": "18:00" }],
    "sat": [{ "open": "10:00", "close": "18:00" }],
    "sun": [{ "open": "10:00", "close": "18:00" }]
  },
  "exceptions": ["последняя среда месяца — выходной"],
  "text": "вт–ср, пт–вс 10:00–18:00; чт 13:00–21:00; последн. ср месяца выходной",
  "source": "openstreetmap",
  "url": "https://www.openstreetmap.org/way/27799141",
  "checkedAt": "2025-04-20"
}
```
- День: список промежутков; `[]` — выходной; `null` — про этот день данных нет. Обед — два промежутка. Круглосуточно — `00:00–24:00`.
- `week` = `null`, если строку не удалось разобрать надёжно, — тогда есть только `text` (как в источнике).
- `source`: `openstreetmap` (каталог) или `web` (найдено на сайте `url`, показывать «уточняйте»).
- «Открыто сейчас» считает фронтенд по `week` и времени телефона.

### Photo
```json
{ "url": "https://…jpg", "page": "https://commons.wikimedia.org/wiki/File:…", "caption": "…",
  "author": "Wikimedia Commons", "license": "CC BY-SA 4.0", "year": null, "verified": true }
```
`verified: true` — принадлежность фото объекту проверена; `false` — вероятно (старые снимки PastVu по координатам). Чужие фото не отдаются.

## 5. Story — ответ `POST /story`

```json
{
  "object": {
    "id": "wd:Q4113390", "name": "Грановитая палата",
    "type": "музей / гражданская постройка", "built": "1433 год",
    "status": "объект культурного наследия федерального значения",
    "address": null, "website": null, "lat": 58.5228, "lon": 31.2764
  },
  "essence": "Одна строка — суть объекта.",
  "cover": { /* Photo */ },

  "blocks": [
    {
      "id": "history",
      "title": "История",
      "forYou": "архитектура",
      "form": "timeline",
      "text": "Вступление блока… [1]",
      "look": ["фасад", "своды"],
      "items": [
        { "title": "", "text": "Заложение палаты… [1]", "date": "1433 год", "value": null,
          "answer": null, "mark": "fact", "photo": { /* Photo или null */ } }
      ],
      "extras": [
        { "type": "then_now", "caption": "1972 и сейчас", "then": { /* Photo */ }, "now": { /* Photo */ } }
      ],
      "photos": [ { /* Photo */ } ]
    }
  ],

  "timeline": [ { "date": "1433 год", "text": "…", "mark": "fact", "sources": [1] } ],
  "facts":    [ { "id": "f4", "text": "…", "mark": "fact", "sources": [5] } ],
  "gallery":  [ { /* Photo */ } ],

  "map": {
    "title": "Куда дальше",
    "points": [
      {
        "place": { /* Place */ },
        "level": 3,
        "reason": "по вашему интересу (архитектура) и одно из главных мест рядом",
        "see": "Почему вам и что там — 1–2 фразы.",
        "onRoute": true,
        "order": 1,
        "source": "https://ru.wikipedia.org/…"
      }
    ]
  },

  "sources":  [ { "n": 1, "title": "Владычная палата — Википедия", "url": "https://…" } ],
  "warnings": [ "Режим работы найден у 3 из 5 точек." ]
}
```

- **Блок**: `forYou` — под какой интерес блок (`null` — основной блок: История, Архитектура). `look` — «что посмотреть» на месте.
- **`form`** — как показывать `items`: `text` · `cards` (с фото) · `timeline` (даты) · `glossary` (термины) · `numbers` (цифры, `value`) · `quote` (цитаты) · `tasks` (найди на фасаде, `answer`).
- **`extras`** — вставки в блок: `quote` (`text`, `who`) · `number` (`value`, `caption`) · `compare` (`left`, `right` + заголовки) · `riddle` (`text`, `answer`) · `then_now` (`then`, `now`, `caption`).
- **`mark`**: `fact` · `tradition` (предание) · `hypothesis` (версия).
- **`[1]`** в тексте и `sources: [1]` — номер из `sources`.
- **Карта**: `level` 3/2/1 = ★★★ обязательно / ★★ стоит зайти / ★ если будет время. Точки с `onRoute: true` в порядке `order` — предлагаемый маршрут; линию и время пешком строит карта на фронтенде.

## 6. Route — ответ `POST /routes`

```json
{
  "stops": [
    {
      "order": 1,
      "name": "Юрьев монастырь и ещё 3",
      "visitMinutes": 15,
      "points": [
        { "place": { /* Place */ }, "level": 3, "reason": "По вашему интересу (история и люди) и одно из главных мест рядом." }
      ]
    }
  ],
  "message": null,
  "warnings": []
}
```
- Сервер выбирает места и порядок так, чтобы дорога + осмотр уложились в `timeBudgetMinutes` (сам считает время по OSRM), но наружу отдаёт только порядок.
- Остановка — одно место или комплекс рядом (на машине — одна парковка).
- `message` — честное пояснение, если что-то не вошло («центр города не вошёл…»).

## 7. Что убрано из нынешних ответов и почему

| Убрано | Почему |
|---|---|
| `meters`, `distanceMeters`, `distanceFromPreviousMeters`, `walkMinutes`, `walkFromPrevMinutes`, `durationFromPreviousSeconds`, `totalMinutes`, `estimatedTotalMinutes`, `totalDistanceMeters`, `line`, `geometry`, `blurb`, `transition`, `legHint` | расстояния, время в пути и линию считает карта на фронтенде |
| `raw`, `timings`, `queries`, `llmCalls`, `tavilyCredits`, `model`, `words`, `sourcesFromCache`, `knowledgeFromCache` | отладка стенда |
| `blockPlan`, `issues`, `repairs`, `status` шага, `gist`, `anchors`, `topics`, `focus`, `photoHint`, `instruction` | внутренняя кухня генерации и проверки |
| `nearby` | дубль точек карты |
| `profile`, `profileName`, `variant`, `objectName` | приложение и так знает, что отправило |
| `fragments[].text`, `extract`, `street`, `catalogId`, `subject`, `match` | нужны только для внутренней проверки; вместо `match` — `verified` |
| `routes[]` (массив карт) | карта одна — `map` |
| `stepFree`, `childAge`, `knowledge`, `legends`, `wish`, ~25 тонких настроек (`topicWeights`, `dateDensity`, `popularity`…) | лишнее для v1; сервер выводит нужное из 7 полей профиля |

## 8. Переход со старого API

| Сейчас | В v1 |
|---|---|
| `/health/live`, `/health/ready` | `/health` |
| `/preferences/schema` | `/profile/schema` |
| `/objects/search`, `/objects/nearby` | `GET /objects` |
| `/objects/recognize` | без изменений по смыслу (`candidates` — `Place[]`) |
| `/objects/research`, `/objects/card`, `/card/fast`, `/card/fast/stream`, `/objects/timeline`, `/timeline/image` | один `POST /story` |
| `/routes/generate` | `POST /routes` |
| `/quizzes/generate` | вне v1 |

## 9. Что нужно сделать в первой сборке (кроме переноса)

- Рассказ по блокам, 5 стилей, карта «Куда дальше», часы работы — сейчас только в стенде StoryLab; перенести в сервер.
- `language: en` — сейчас рассказ пишется только по-русски; нужен английский текст (те же источники, ответ модели на английском).
- `Hours.week` — разбор строки OSM `opening_hours` и найденного в сети текста в дни недели; что не разобрано надёжно — только `text`.
