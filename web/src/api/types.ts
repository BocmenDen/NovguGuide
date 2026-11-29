// Типы API v1 — docs/aiguide/API_STANDARD.md (черновик 2) + изменения черновика 3.
// Описаны один раз; экраны берут типы только отсюда.

// ---------- Профиль ----------
export type Interest = 'architecture' | 'historyPeople' | 'legends' | 'iconsFrescoes' | 'viewsPhoto' | 'museums';
export type Style = 'basic' | 'guide' | 'kids' | 'art' | 'chronicle';
export type Depth = 'short' | 'medium' | 'detailed';
export type Transport = 'walk' | 'car'; // черновик 3: bike убран
export type Language = 'ru' | 'en';

export interface Profile {
  interests: Interest[]; // 0–2
  style: Style;
  depth: Depth;
  withChild: boolean;
  transport: Transport;
  timeBudgetMinutes: number; // 15–600
  language: Language;
}

export interface Seen {
  objectIds: string[];
  factIds: string[];
}

// GET /profile/schema?lang= — форма ответа как в V1Endpoints.ProfileSchema
export interface SchemaOption { value: string; label: string }
interface SchemaFieldBase { name: keyof Profile; label: string }
export type SchemaField =
  | (SchemaFieldBase & { type: 'multiSelect'; min: number; max: number; default: string[]; options: SchemaOption[] })
  | (SchemaFieldBase & { type: 'select'; default: string; options: SchemaOption[] })
  | (SchemaFieldBase & { type: 'boolean'; default: boolean })
  | (SchemaFieldBase & { type: 'integer'; min: number; max: number; default: number; presets?: number[] });
export interface ProfileSchema {
  fields: SchemaField[];
  seen?: Record<string, string>;
}

// ---------- Общие типы ----------
export interface LatLon { lat: number; lon: number }

export type PlaceKind = 'temple' | 'monastery' | 'fortress' | 'museum' | 'monument' | 'building' | 'archaeology' | 'viewpoint' | 'place';

export interface TimeRange { open: string; close: string }
export type Weekday = 'mon' | 'tue' | 'wed' | 'thu' | 'fri' | 'sat' | 'sun';
export interface Hours {
  /** день: [] — выходной, null — нет данных; week = null — строку не разобрали, есть только text */
  week: Record<Weekday, TimeRange[] | null> | null;
  exceptions: string[];
  text: string;
  source: 'openstreetmap' | 'web';
  url: string | null;
  checkedAt: string | null;
}

export interface Place {
  id: string;
  name: string;
  kind: PlaceKind;
  lat: number | null;
  lon: number | null;
  address: string | null;
  photo: string | null;
  website: string | null;
  hours: Hours | null;
}

export interface Photo {
  url: string;
  page: string | null;
  caption: string | null;
  author: string | null;
  license: string | null;
  year: number | null;
  verified: boolean;
}

// ---------- Эндпоинты: объекты ----------
export interface ObjectsResult { objects: Place[] }
export interface RecognizeResult {
  status: 'recognized' | 'ambiguous' | 'not_found';
  candidates: Place[];
}

// ---------- Story ----------
export type Mark = 'fact' | 'tradition' | 'hypothesis';
export type BlockForm = 'text' | 'cards' | 'timeline' | 'glossary' | 'numbers' | 'quote' | 'tasks';

export interface StoryObject {
  id: string;
  name: string;
  type: string | null;
  built: string | null;
  status: string | null;
  address: string | null;
  website: string | null;
  lat: number | null;
  lon: number | null;
}

export interface BlockItem {
  title: string;
  text: string;
  date: string | null;
  value: string | null;
  answer: string | null;
  mark: Mark;
  photo: Photo | null;
}

export type Extra =
  | { type: 'quote'; text: string; who?: string | null }
  | { type: 'number'; value: string; caption?: string | null }
  | { type: 'compare'; leftTitle?: string | null; left: string; rightTitle?: string | null; right: string }
  | { type: 'riddle'; text: string; answer: string }
  | { type: 'then_now'; caption?: string | null; then: Photo; now: Photo };

export interface Block {
  id: string;
  title: string;
  /** подпись интереса на языке профиля («Архитектура»), под который блок; null — основной блок */
  forYou: string | null;
  form: BlockForm;
  text: string;
  look: string[];
  items: BlockItem[];
  extras: Extra[];
  photos: Photo[];
}

export interface TimelineItem { date: string; text: string; mark: Mark; sources: number[] }
export interface Fact { id: string; text: string; mark: Mark; sources: number[] }
export interface Source { n: number; title: string; url: string }

export type Level = 1 | 2 | 3;
export interface MapPoint {
  place: Place;
  level: Level;
  reason: string;
  see: string;
  onRoute: boolean;
  order: number | null;
  source: string | null;
}
export interface StoryMap { title: string; points: MapPoint[] }

export interface Story {
  object: StoryObject;
  essence: string | null;
  cover: Photo | null;
  blocks: Block[];
  timeline: TimelineItem[];
  facts: Fact[];
  gallery: Photo[];
  map: StoryMap | null;
  sources: Source[];
  warnings: string[];
}

export interface StoryRequest { objectId: string; profile: Profile; seen: Seen }

// NDJSON /story?stream=true (черновик 3):
// progress… → object → (progress|block)… → map → done; ошибка — строка error (последняя).
// percent только растёт (write пульсирует ≈ раз в 6 с до 60 %); text — на языке профиля.
// Блок с тем же id может прийти повторно (уже с фото) — ЗАМЕНЯТЬ по id, не добавлять (см. api/story.ts).
export type ProgressStage = 'search' | 'read' | 'write' | 'check' | 'photos' | 'map';
export type StoryEvent =
  | { type: 'progress'; stage: ProgressStage; percent: number; text: string }
  /** этап 1: бэкенд переносит essence и cover в событие object; до этого они есть только в done */
  | { type: 'object'; object: StoryObject & { essence?: string | null; cover?: Photo | null }; essence?: string | null; cover?: Photo | null }
  | { type: 'block'; block: Block }
  | { type: 'map'; map: StoryMap }
  | { type: 'done'; story: Story }
  | { type: 'error'; code: ErrorCode; message: string; traceId: string };

// ---------- Маршрут ----------
export interface RoutePoint { place: Place; level: Level; reason: string; /** переход от предыдущего места этой остановки */ walkMinutes?: number | null; walkMeters?: number | null; visitMinutes?: number }
export interface RouteStop {
  order: number;
  name: string;
  visitMinutes: number;
  /** черновик 3: путь от предыдущей остановки (у первой — от origin); null — геосервис не ответил */
  legMinutes: number | null;
  legMeters: number | null;
  points: RoutePoint[];
  /** контракт этапа 1: места остановки (points — устаревший алиас) и итоги по остановке */
  places?: RoutePoint[];
  walkMinutes?: number | null; walkMeters?: number | null; totalMinutes?: number | null;
}
export interface Route {
  stops: RouteStop[];
  /** черновик 3: дорога + осмотр, мин; null — оценки нет */
  totalMinutes: number | null;
  /** вся дорога, м */
  totalMeters: number | null;
  /** итоги сервера (дорога = Σ ноги + Σ внутри остановок + возврат; всего = дорога + осмотр) */
  walkMinutes?: number | null; visitMinutes?: number | null; returnMinutes?: number | null; returnMeters?: number | null;
  /** черновик 3: линия по дорогам [[lat, lon], …]; null — рисовать пунктир по точкам */
  geometry: [number, number][] | null;
  message: string | null;
  warnings: string[];
}

export interface SuggestPoint {
  place: Place;
  level: Level;
  reason: string;
  see: string;
  visitMinutes: number;
  preselected: boolean;
  /** точка пользователя («В маршрут»): молча снять нельзя — снятие убирает её из набора */
  required?: boolean;
}
/** До 15 точек; preselected идут первыми и уже в порядке обхода. */
export interface SuggestEstimate { stops: number; places: number; walkMinutes: number; visitMinutes: number; totalMinutes: number; totalMeters: number }
export interface SuggestResult { points: SuggestPoint[]; message: string | null; warnings: string[]; /** итог по предвыбранным */ estimate?: SuggestEstimate | null; /** Б3: когда рядом пусто — 1–3 района, откуда лучше начать */ starts?: StartArea[] }

/** Район, откуда стоит начать: центр, название, сколько подходящих мест рядом (~800 м), минуты пешком и на машине. */
export interface StartArea { title: string; center: LatLon; count: number; examples: { id: string; name: string; kind: string }[]; walkMinutes: number | null; carMinutes: number | null }
export interface StartsRequest { origin: LatLon; profile: Profile; seen: Seen }

/** mustInclude (Б2) — точки, добавленные с карты: всегда в предложении, предвыбраны, считаются в бюджете. */
export interface SuggestRequest { origin: LatLon; profile: Profile; seen: Seen; mustInclude?: string[] }
/** include — не больше MAX_INCLUDE id; с include сервер строит ровно по этим точкам, оптимальный порядок, без возврата в начало. */
export interface RouteRequest { origin: LatLon; profile: Profile; seen: Seen; include?: string[] }
export const MAX_INCLUDE = 40;

// ---------- Ошибки ----------
export type ErrorCode =
  | 'bad_request' | 'object_not_found' | 'rate_limited' | 'provider_not_configured' | 'provider_unavailable' | 'timeout'
  | 'photo_too_large' | 'payload_too_large' | 'internal_error'
  | 'network' | 'aborted' | 'unknown'; // последние три — только фронт
export interface ApiErrorBody { code: ErrorCode; message: string; traceId: string }

// ---------- /health ----------
export interface Health {
  status: 'ok' | 'degraded';
  checks: { name: string; status: 'ok' | 'unavailable'; detail: string }[];
}
