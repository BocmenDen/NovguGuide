# Стандарт API ИИ-гида, v1 (черновик 3)

> Черновик 3 (28.11.2026) — правки по решениям владельца (WEB-APP-PLAN §7): события `progress` в потоке `/story`; метрики и линия маршрута
> отдаёт сервер (правка §7); маршрут в 2 шага (`/routes/suggest` → `/routes {include}`); 6-й интерес `museums`; транспорт `walk` · `car`;
> `forYou` — подпись интереса; `seen.objectIds` учитывается на карте рассказа. Черновик 2 одобрен владельцем.

Простой контракт между приложением и сервером. Сервер отдаёт **контент** (что рассказать, что показать, куда пойти и почему)
и для маршрута — время, расстояния и линию по дорогам. Расстояние «от меня» до мест на карте, «открыто сейчас» и подписи `kind` считает фронтенд.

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
| `GET /api/v1/objects?query=&lat=&lon=&radius=&limit=&lang=` | поиск по названию и/или рядом с точкой | query-параметры | `{ objects: Place[] }` |
| `GET /api/v1/objects?bbox=s,w,n,e&limit=&lang=` | значимые места видимой области карты | query-параметры | `{ objects: Place[] }` |
| `POST /api/v1/story` | рассказ об объекте по профилю + карта «Куда дальше» | `{ objectId, profile, seen }` | `Story` |
| `POST /api/v1/routes/suggest` | маршрут, шаг 1: интересные места на выбор | `{ origin: {lat, lon}, profile, seen, mustInclude? }` | `RouteSuggest` (§6.1) |
| `POST /api/v1/routes/starts` | откуда начать: 1–3 района с самым большим числом ценных мест | `{ origin: {lat, lon}, profile, seen }` | `{ starts: Start[] }` (§6.2) |
| `POST /api/v1/routes` | маршрут, шаг 2 (или сразу): порядок, время, линия | `{ origin: {lat, lon}, profile, seen, include? }` | `Route` (§6) |

`POST /api/v1/story?stream=true` — тот же `Story` частями (NDJSON, §10): ход генерации (`progress`), объект, блоки по мере готовности, карта, итог.

`status` распознавания: `recognized` (уверенно один), `ambiguous` (выбрать из `candidates`), `not_found`.

## 3. Профиль — один объект для всего

| Поле | Значения | По умолчанию | На что влияет |
|---|---|---|---|
| `interests` | 1–2 из: `architecture` · `historyPeople` · `legends` · `iconsFrescoes` · `viewsPhoto` · `museums` | `[]` | блоки рассказа, точки карты и маршрута, причина «почему вам» |
| `style` | `basic` · `guide` · `kids` · `art` · `chronicle` | `guide` | манера текста (docs/aiguide/STYLES.md) |
| `depth` | `short` · `medium` · `detailed` | `medium` | сколько блоков и насколько подробно |
| `withChild` | `true` / `false` | `false` | блок «Найди на фасаде», простые слова |
| `transport` | `walk` · `car` | `walk` | какие места войдут в маршрут, время в пути |
| `timeBudgetMinutes` | 15–600 (кнопки 30/60/120/240) | `60` | сколько остановок в маршруте |
| `language` | `ru` · `en` | `ru` | язык всего ответа |

`seen` — что уже видел, чтобы не повторяться: `{ "objectIds": [], "factIds": [] }`. `objectIds` убирает места из маршрута, предложений
и карты «Куда дальше» (на карте — если без них она не пустеет); `factIds` — факты из рассказа.

Подписи интересов (`/profile/schema`): Архитектура · История и люди · Легенды · Иконы и фрески · Виды и фото · Музеи
(en: Architecture · History and people · Legends · Icons and frescoes · Views and photos · Museums); транспорт: Пешком · Авто (On foot · Car).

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
`kind`: `temple` · `museum` · `monument` · `building` · `archaeology` · `viewpoint` · `fortress` (кремль, крепость) · `monastery` · `place`
(подпись по-русски/английски — на фронтенде). Башни, стены и соборы внутри кремля или монастыря — `building`/`temple`, не сам ансамбль;
башня, звонница, ворота — `building`, даже если внутри музей или часовня (по тегам OSM и общим словам названия); `museum` — только сам музей.
`photo` — миниатюра ~480 px (Wikidata P18, главное фото статьи Википедии или `wikimedia_commons` из OSM), иначе `null`. Заполняется
везде, где есть Place: `/objects`, `/routes/suggest`, `/routes`, карта «Куда дальше» (ждём сеть ≤ 3 с, остальное — к следующему запросу).

**`GET /objects` рядом** (`lat`, `lon` без `query`): `radius` — метры, 100–5000, по умолчанию 1000 (вне диапазона — 400 с полем `radius`);
`limit` — 1–50, по умолчанию 10. Мелочь не попадает: скульптуры, памятные знаки и «просто места» без Википедии, Wikidata и охранного
статуса; таблички, кресты и безымянное отсеяны раньше. Порядок — значимость (Википедия/Wikidata, охрана) + вид (крепость, монастырь,
храм, музей выше) − удалённость. Фото сервер ждёт из сети не дольше 3 с; что не успело — догрузится к следующему запросу (кэш на диске).

**`GET /objects?bbox=s,w,n,e`** — карта по видимой области: `bbox` — юг, запад, север, восток (градусы, через запятую, точка в числах),
`limit` — 1–100, по умолчанию 50, `lang` — `ru`|`en`. С `query`, `lat`, `lon`, `radius` не сочетается. Диагональ области — не больше 12 км, иначе
400 `bad_request`; перепутанный порядок углов и не-числа — тоже 400. Мелочь отсеяна так же, как рядом; сначала значимые, при равенстве — ближе к центру
области. Ответ из каталога города в памяти, без ожидания сети: фото — те, что уже в кэше (остальные догрузятся к следующему запросу). Замер на
CT 313: 1–10 мс. Пустая область — `{ "objects": [] }`, не ошибка. Пример: `GET /api/v1/objects?bbox=58.515,31.265,58.530,31.290&limit=100&lang=en`.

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
      "forYou": "Архитектура",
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

- **Блок**: `forYou` — подпись интереса посетителя из `/profile/schema`, под который блок (`null` — основной блок, а также блоки по подаче или «вы уже бывали здесь»). `look` — «что посмотреть» на месте.
- **`form`** — как показывать `items`: `text` · `cards` (с фото) · `timeline` (даты) · `glossary` (термины) · `numbers` (цифры, `value`) · `quote` (цитаты) · `tasks` (найди на фасаде, `answer`).
- **`extras`** — вставки в блок: `quote` (`text`, `who`) · `number` (`value`, `caption`) · `compare` (`left`, `right` + заголовки) · `riddle` (`text`, `answer`) · `then_now` (`then`, `now`, `caption`).
- **`mark`**: `fact` · `tradition` (предание) · `hypothesis` (версия).
- **`[1]`** в тексте и `sources: [1]` — номер из `sources`.
- **Карта**: `level` 3/2/1 = ★★★ обязательно / ★★ стоит зайти / ★ если будет время. Точки с `onRoute: true` в порядке `order` — предлагаемая прогулка рядом; для полного маршрута с линией — `/routes/suggest` → `/routes`.

## 6. Route — ответ `POST /routes`

Вход: `{ origin, profile, seen, include? }`. Без `include` сервер сам выбирает места под интересы и `timeBudgetMinutes`.
С `include` (до 40 ID из `/routes/suggest`) — маршрут **ровно по этим точкам** в оптимальном порядке без «туда-сюда» и без кольца;
не уложились в бюджет — предупреждение в `warnings`; неизвестный ID — предупреждение, остальные точки строятся.

```json
{
  "stops": [
    {
      "order": 1,
      "name": "Новгородский кремль",
      "legMinutes": 6,
      "legMeters": 449,
      "walkMinutes": 3,
      "walkMeters": 190,
      "visitMinutes": 25,
      "totalMinutes": 34,
      "places": [
        { "place": { /* Place */ }, "level": 3, "reason": "…", "walkMinutes": 0, "walkMeters": 0, "visitMinutes": 20 },
        { "place": { /* Place */ }, "level": 2, "reason": "…", "walkMinutes": 3, "walkMeters": 190, "visitMinutes": 5 }
      ],
      "points": [ /* то же, что places — устаревший алиас, будет убран */ ]
    },
    { "order": 2, "name": "Ярославово дворище", "legMinutes": 11, "legMeters": 835, "walkMinutes": 0, "walkMeters": 0, "visitMinutes": 10, "totalMinutes": 21, "places": [ /* … */ ], "points": [ /* … */ ] }
  ],
  "returnMinutes": 0,
  "returnMeters": 0,
  "walkMinutes": 20,
  "visitMinutes": 35,
  "totalMinutes": 55,
  "totalMeters": 1474,
  "geometry": [[58.52, 31.28], [58.52251, 31.2765], [58.51866, 31.28475]],
  "message": null,
  "warnings": []
}
```
- Сервер выбирает места и порядок так, чтобы дорога + осмотр уложились в `timeBudgetMinutes` (время по OSRM).
- **Цифры сходятся — итоги это ровно сумма видимых слагаемых** (каждое округлено один раз, тест `RouteMetricsTests`):
  - `stops[].legMinutes`/`legMeters` — дорога к остановке от предыдущей (у первой — от `origin`) выбранным транспортом;
  - `places[].walkMinutes`/`walkMeters` — пеший переход от предыдущего места **этой же остановки** (у первого места 0 — его дорога в `leg*`);
    `places[].visitMinutes` — осмотр места по его виду (музей 40–60, собор 15–20, малый храм 10, памятник 5, крепость 30–45; у короткой
    прогулки ≤ ¼ бюджета, иначе ≤ ¾), одинаков в `/routes/suggest` и `/routes`;
  - остановка: `walkMinutes`/`walkMeters` = Σ по местам, `visitMinutes` = Σ осмотр, `totalMinutes` = `legMinutes` + `walkMinutes` + `visitMinutes`;
  - маршрут: `returnMinutes`/`returnMeters` — нога назад к старту у кольца (пешком ≤ 45 мин), иначе 0; `walkMinutes` («в пути», для машины — езда)
    = Σ `legMinutes` + Σ `stops.walkMinutes` + `returnMinutes`; `visitMinutes` = Σ `stops.visitMinutes`; `totalMinutes` = `walkMinutes` + `visitMinutes`;
    `totalMeters` = Σ (`legMeters` + `walkMeters`) + `returnMeters`.
  - Нет линии геосервиса → `legMinutes`, `walk*`, итоги = `null` (осмотр остаётся).
  - Подпись «N остановок · M мест · ≈ T мин (дорога X + осмотр Y)»: `stops.length`, Σ `places.length`, `totalMinutes`, `walkMinutes`, `visitMinutes`.
- `geometry` — линия по дорогам OSRM, массив `[lat, lon]` (5 знаков). `null` — геосервис не ответил: рисовать отрезками между точками;
  тогда метрики — оценка по прямой (в `warnings` об этом сказано) или `null`, если оценки нет.
- Остановка — одно место или комплекс рядом (на машине — одна парковка).
- `message` — честное пояснение, если что-то не вошло («центр города не вошёл…»). `message`, `warnings` и `reason` — на языке профиля (ru | en).

### 6.1. RouteSuggest — ответ `POST /routes/suggest` (маршрут в 2 шага, шаг 1)

```json
{
  "points": [
    {
      "place": { /* Place */ },
      "level": 3,
      "reason": "По вашему интересу (архитектура) и одно из главных мест рядом.",
      "see": "Одна-две фразы о месте из Википедии (или описание Wikidata).",
      "visitMinutes": 10,
      "preselected": true,
      "required": false
    }
  ],
  "estimate": { "stops": 5, "places": 8, "walkMinutes": 27, "visitMinutes": 93, "totalMinutes": 120, "totalMeters": 2025 },
  "starts": [ /* Start[] (§6.2) — поле есть только когда рядом мало */ ],
  "message": null,
  "warnings": []
}
```
- 8–15 мест по интересам (меньше, если рядом мало подходящих). Сначала `preselected: true` в порядке обхода — это тот маршрут,
  который `/routes` построил бы под `timeBudgetMinutes`; потом остальные по убыванию интереса. Предвыбранные приходят **все** (в прогулке на
  полдня и больше их больше 15), добор — до 15.
- **Радиус кандидатов пешком растёт с бюджетом**: 2,5 км (до часа) → ≈ 4 км (2 ч) → ≈ 17 км (495 мин), потолок 25 км. Старт на окраине и
  большой бюджет дают центр в маршруте. Мелочь не по интересам (скульптура, «просто место») не предвыбирается.
- **`mustInclude: [id…]`** в запросе (до 40, например места, отмеченные на карте «В маршрут»): всегда в `points`, `preselected: true`,
  `required: true` — даже сверх бюджета; тогда `message` одной фразой: «С выбранными местами выходит ≈ N мин — больше времени, чем вы указали.»
  Неизвестный ID — предупреждение в `warnings`, остальное строится.
- **`estimate`** — итог по предвыбранным местам по тем же правилам, что у `/routes` (§6): подпись «5 остановок · 8 мест · ≈ 120 мин» без второго запроса.
  `null`, если геосервис не ответил.
- **`starts`** — только когда рядом мало: заполнено меньше 60 % бюджета, или одно место и бюджет не добран, или больше половины времени уходит
  на дорогу. Районы ближе 600 м к старту не предлагаются. Форма — §6.2. В остальных случаях поля нет.
- **`message`** — одна короткая фраза, без перечня названий («За 1 час пешком успеете 1 музей (45 мин); для двух — от 2 ч.»; «Пешком за 1 час
  рядом нет подходящих мест. На машине за то же время — 4 места.»).
- `level` — как на карте (★★★/★★/★), по месту среди предложенных. `visitMinutes` — осмотр по виду места (тот же, что в `/routes`).
- `see` — пустая строка, если описания нет. Время дороги по выбору — `POST /routes { include: [id…] }`.

### 6.2. Start — «Откуда начать» (`POST /routes/starts` и `starts` в `/routes/suggest`)

Вход: `{ origin: {lat, lon}, profile, seen }`. Сервер ищет 1–3 района, где в ~800 м больше всего ценных мест (значимость × интерес, без мелочи,
без уже виденного из `seen`); районы разнесены не менее чем на 1,2 км, второй и третий — только если в них не меньше двух мест.

```json
{
  "starts": [
    {
      "center": { "lat": 58.52213, "lon": 31.27541 },
      "title": "Софийский собор",
      "count": 36,
      "examples": [ { "id": "osm:way/27275126", "name": "Софийский собор", "kind": "temple" } ],
      "walkMinutes": 66,
      "carMinutes": 10
    }
  ]
}
```
- `title` — самое ценное место района (на `en` — по правилам английских названий §9). `count` — ценных мест в ~800 м от `center`. `examples` — до 3
  самых ценных. `walkMinutes`/`carMinutes` — приблизительно, от `origin` до `center` по прямой × 1,3 («≈ 66 мин пешком»); точное время даст маршрут.
- Всё рядом с `origin` — вернётся то, что есть (район у старта первым). Пусто — `"starts": []`.
- Дальше: `POST /routes/suggest` с `origin` = `center` выбранного района.

## 7. Что убрано из нынешних ответов и почему

| Убрано | Почему |
|---|---|
| `meters`, `distanceMeters`, `distanceFromPreviousMeters`, `walkMinutes`, `walkFromPrevMinutes`, `durationFromPreviousSeconds`, `estimatedTotalMinutes`, `totalDistanceMeters`, `line`, `blurb`, `transition`, `legHint` | у маршрута вместо них — `totalMinutes`, `totalMeters`, `geometry` и `legMinutes`/`legMeters` остановки (черновик 3, §6); у карты рассказа — только точки |
| `raw`, `timings`, `queries`, `llmCalls`, `tavilyCredits`, `model`, `words`, `sourcesFromCache`, `knowledgeFromCache` | отладка стенда |
| `blockPlan`, `issues`, `repairs`, `status` шага, `gist`, `anchors`, `topics`, `focus`, `photoHint`, `instruction` | внутренняя кухня генерации и проверки |
| `nearby` | дубль точек карты |
| `profile`, `profileName`, `variant`, `objectName` | приложение и так знает, что отправило |
| `fragments[].text`, `extract`, `street`, `catalogId`, `subject`, `match` | нужны только для внутренней проверки; вместо `match` — `verified` |
| `routes[]` (массив карт) | карта одна — `map` |
| `stepFree`, `childAge`, `knowledge`, `legends`, `wish`, ~25 тонких настроек (`topicWeights`, `dateDensity`, `popularity`…) | лишнее для v1; сервер выводит нужное из 7 полей профиля |
| `transport: bike` | решение владельца: пешком или на машине |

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
- `language: en` (сделано): рассказ из тех же источников, текст блоков, essence, хроника и progress — на английском (перевод готового рассказа быстрой моделью). Имена мест — OSM `name:en`, иначе подпись Wikidata (en), иначе транслитерация BGN/PCGN; адреса — транслитерация; подписи фото — имя места и год; авторство и заголовки источников — по-английски («Wikipedia (Russian): …» — оригинал латиницей). Ошибки (`message`) — на языке профиля или `?lang=en`. `GET /objects?lang=en`. В текстовых полях en-ответа кириллицы нет (тест EnglishTests).
- `Hours.week` — разбор строки OSM `opening_hours` и найденного в сети текста в дни недели; что не разобрано надёжно — только `text`.

## 10. Поток `POST /story?stream=true` (NDJSON)

Ответ `application/x-ndjson`, по строке JSON на событие. Порядок: `progress…` → `object` → (`progress` | `block`)… → `map` → `done`.
Ошибка до начала потока — обычный ответ с кодом (§1); после начала — последней строкой `error`.

```
{"type":"progress","stage":"search","percent":2,"text":"Ищу источники"}
{"type":"object","object":{ /* object из Story */ },"essence":"Новгородский детинец — кремль Великого Новгорода…","cover":{ /* Photo или null */ }}
{"type":"progress","stage":"read","percent":20,"text":"Читаю источники"}
{"type":"progress","stage":"write","percent":30,"text":"Пишу рассказ"}
{"type":"progress","stage":"write","percent":33,"text":"Пишу рассказ"}
{"type":"progress","stage":"check","percent":65,"text":"Проверяю факты"}
{"type":"block","block":{ /* блок, текст окончательный, фото ещё может не быть */ }}
{"type":"progress","stage":"photos","percent":75,"text":"Подбираю фото"}
{"type":"block","block":{ /* тот же id — уже с фото */ }}
{"type":"progress","stage":"map","percent":88,"text":"Ищу, куда пойти дальше"}
{"type":"map","map":{ /* map из Story */ }}
{"type":"done","story":{ /* весь Story */ }}
{"type":"error","code":"provider_unavailable","message":"Модель рассказа сейчас недоступна.","traceId":"00-…"}
```
- `progress`: `stage` — `search` (ищу источники) · `read` (читаю) · `write` (пишу; пока пишет модель, `percent` растёт сам примерно каждые 6 с, до 60) ·
  `check` (проверяю факты) · `photos` (подбираю фото) · `map` (куда дальше). `percent` 0…100, только растёт. `text` — на языке профиля
  (en: Searching for sources · Reading the sources · Writing the story · Checking the facts · Picking photos · Finding where to go next).
  Пока этап идёт, `percent` растёт сам (пульс) до потолка этапа: search 17, read 28, write 60, check 73, photos 86.
  Этап может не наступить (нет источников — сразу `done` с предупреждением).
- `object` — сразу, до модели: `essence` (первая фраза вводного абзаца Википедии или описание Wikidata, без LLM) и `cover` (`Photo`:
  P18 Wikidata или фото статьи) — для мгновенной справки; ключи есть всегда, значения могут быть `null`. В `done.story` они же, если модель
  своих не дала.
- Этап `photos` ограничен по времени (поиск ≤ 25 с, проверка ≤ 20 с) и отдаёт то, что успел; ответы Wikimedia кэшируются на диске (14 дней).
- `block` уходит, как только готов: первый раз — после проверки фактов (текст окончательный), второй раз с **тем же `id`** — если добавились фото.
  Клиент заменяет блок по `id`. Порядок блоков — как в `done.story.blocks`.
- `done.story` — полный ответ, как без `stream`; он главный.
- Прокси не должен буферизовать поток (`X-Accel-Buffering: no`; в NPMplus — `proxy_buffering off`), таймаут чтения — 600 с.

## 11. Размещение: один домен

- Сервер раздаёт веб-приложение из каталога `Server:WebRoot` (на сервере `/opt/aiguide/web`) на корне сайта; любой путь без расширения,
  кроме `/api`, `/health`, `/openapi`, отдаёт `index.html` (SPA). Файлы `/assets/*` — `Cache-Control: immutable`, остальные — `no-cache`.
  Неизвестный путь `/api/v1/…` — ошибка 404 вида §1, не страница.
- Адрес клиента (лимит 60 запросов в минуту) берётся из `X-Forwarded-For`/`X-Forwarded-Proto` только от доверенного прокси
  (`Server:TrustedProxies`, по умолчанию NPMplus `10.10.10.3`); от остальных заголовки игнорируются.
- CORS не нужен (один домен); в окружении Development разрешён `http://localhost:5173` (Vite).
