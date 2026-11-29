// Клиент API v1: база /api/v1 (в dev Vite проксирует на бэкенд), ошибки по code, 429 → Retry-After,
// NDJSON через fetch + ReadableStream, таймаут 10 мин. В мок-режиме те же функции отвечают из web/mocks.
import { MAX_INCLUDE } from './types';
import type {
  ApiErrorBody, ErrorCode, Health, LatLon, ObjectsResult, ProfileSchema, Language, RecognizeResult,
  Route, RouteRequest, StartArea, StartsRequest, Story, StoryEvent, StoryRequest, SuggestRequest, SuggestResult,
} from './types';
import { isMock, mock } from './mock';
import { readNdjson } from './ndjson';
import { lang, t } from '../i18n';

export const API_BASE = (import.meta.env.VITE_API_BASE as string | undefined) ?? '/api/v1';
export const TIMEOUT_MS = 10 * 60 * 1000;
/** Сам повторяем запрос после 429, если сервер просит подождать не дольше этого. */
const AUTO_RETRY_MAX_SEC = 15;

export class ApiError extends Error {
  constructor(
    public code: ErrorCode,
    message: string,
    public status = 0,
    public traceId = '',
    /** для rate_limited — сколько секунд ждать (из Retry-After) */
    public retryAfterSec: number | null = null,
  ) { super(message); this.name = 'ApiError'; }
}

/** Человеческий текст для экрана состояния. */
export function errorText(e: unknown): string {
  if (!(e instanceof ApiError)) return t('err.generic');
  switch (e.code) {
    case 'rate_limited': return e.retryAfterSec ? t('err.rateWait', { n: e.retryAfterSec }) : t('err.rate');
    case 'provider_not_configured': return t('err.notConfigured');
    case 'provider_unavailable': return t('err.unavailable');
    case 'photo_too_large': case 'payload_too_large': return t('err.tooLarge');
    case 'internal_error': return t('err.internal');
    case 'object_not_found': return t('err.notFound');
    case 'timeout': return t('err.timeout');
    case 'network': return t('err.network');
    case 'aborted': return t('err.aborted');
    default: return e.message || t('err.short');
  }
}

const CODES: ErrorCode[] = ['bad_request', 'object_not_found', 'rate_limited', 'provider_not_configured', 'provider_unavailable', 'timeout', 'photo_too_large', 'payload_too_large', 'internal_error'];
const byStatus = (s: number): ErrorCode =>
  s === 400 ? 'bad_request' : s === 404 ? 'object_not_found' : s === 429 ? 'rate_limited' : s === 502 || s === 503 ? 'provider_unavailable' : s === 504 ? 'timeout' : s === 413 ? 'payload_too_large' : s >= 500 ? 'internal_error' : s >= 400 ? 'bad_request' : 'unknown';

function retryAfter(res: Response): number | null {
  const v = res.headers.get('Retry-After');
  if (!v) return null;
  const n = Number(v);
  if (Number.isFinite(n)) return Math.max(0, Math.ceil(n));
  const t = Date.parse(v);
  return Number.isNaN(t) ? null : Math.max(0, Math.ceil((t - Date.now()) / 1000));
}

async function toError(res: Response): Promise<ApiError> {
  let body: Partial<ApiErrorBody> = {};
  let isJson = true;
  try { body = await res.json(); } catch { isJson = false; }
  // API v1 всегда отвечает ошибкой в JSON; 5xx не-JSON — это прокси/шлюз без сервера за ним
  const code = body.code && (CODES as string[]).includes(body.code) ? body.code
    : !isJson && res.status >= 500 && res.status !== 503 && res.status !== 504 ? 'network' : byStatus(res.status);
  return new ApiError(code, body.message ?? res.statusText, res.status, body.traceId ?? '', res.status === 429 ? retryAfter(res) : null);
}

/** Сигнал, который срабатывает по внешней отмене или по таймауту. */
function withTimeout(signal: AbortSignal | undefined, ms: number): { signal: AbortSignal; done: () => void } {
  const ctl = new AbortController();
  const timer = setTimeout(() => ctl.abort(new ApiError('timeout', 'Таймаут запроса')), ms);
  const onAbort = () => ctl.abort(signal?.reason);
  if (signal) signal.aborted ? onAbort() : signal.addEventListener('abort', onAbort, { once: true });
  return { signal: ctl.signal, done: () => { clearTimeout(timer); signal?.removeEventListener('abort', onAbort); } };
}

const sleep = (ms: number, signal?: AbortSignal) => new Promise<void>((ok, fail) => {
  const t = setTimeout(ok, ms);
  signal?.addEventListener('abort', () => { clearTimeout(t); fail(new ApiError('aborted', 'Запрос отменён')); }, { once: true });
});

interface Opts { query?: Record<string, string | number | undefined>; body?: unknown; signal?: AbortSignal; timeoutMs?: number; accept?: string }

function url(path: string, query?: Opts['query']): string {
  const q = new URLSearchParams();
  for (const [k, v] of Object.entries(query ?? {})) if (v !== undefined && v !== '') q.set(k, String(v));
  const s = q.toString();
  return `${path.startsWith('/health') ? '' : API_BASE}${path}${s ? `?${s}` : ''}`;
}

/** Низкоуровневый запрос: вернёт Response с ok, иначе бросит ApiError. */
async function send(method: string, path: string, o: Opts = {}, attempt = 0): Promise<{ res: Response; done: () => void }> {
  const t = withTimeout(o.signal, o.timeoutMs ?? TIMEOUT_MS);
  let res: Response;
  try {
    res = await fetch(url(path, o.query), {
      method,
      signal: t.signal,
      headers: { Accept: o.accept ?? 'application/json', ...(o.body !== undefined ? { 'Content-Type': 'application/json' } : {}) },
      body: o.body !== undefined ? JSON.stringify(o.body) : undefined,
    });
  } catch (e) {
    t.done();
    if (t.signal.aborted) throw t.signal.reason instanceof ApiError ? t.signal.reason : new ApiError('aborted', 'Запрос отменён');
    throw new ApiError('network', (e as Error).message);
  }
  if (res.ok) return { res, done: t.done };
  t.done();
  const err = await toError(res);
  if (err.code === 'rate_limited' && attempt === 0 && err.retryAfterSec !== null && err.retryAfterSec <= AUTO_RETRY_MAX_SEC) {
    await sleep(err.retryAfterSec * 1000, o.signal);
    return send(method, path, o, 1);
  }
  throw err;
}

async function json<T>(method: string, path: string, o: Opts = {}): Promise<T> {
  const { res, done } = await send(method, path, o);
  try { return (await res.json()) as T; } finally { done(); }
}

// ---------------- Публичные вызовы ----------------

export const api = {
  health(signal?: AbortSignal): Promise<Health> {
    return isMock() ? mock.health() : json('GET', '/health', { signal, timeoutMs: 15_000 });
  },

  profileSchema(lang: Language = 'ru', signal?: AbortSignal): Promise<ProfileSchema> {
    return isMock() ? mock.profileSchema() : json('GET', '/profile/schema', { query: { lang }, signal, timeoutMs: 15_000 });
  },

  /** Поиск по названию и/или рядом с точкой. */
  /**
   * bbox = [south, west, north, east], диагональ ≤ 12 км, без lat/lon/radius.
   */
  objects(p: { query?: string; at?: LatLon; radius?: number; limit?: number; lang?: Language; bbox?: [number, number, number, number] }, signal?: AbortSignal): Promise<ObjectsResult> {
    if (isMock()) return mock.objects(p);
    const common = { query: p.query, limit: p.limit, lang: p.lang ?? lang.value };
    const near = { lat: p.at?.lat, lon: p.at?.lon, radius: p.radius == null ? undefined : Math.min(5000, Math.max(100, Math.round(p.radius))) };
    if (!p.bbox) return json('GET', '/objects', { query: { ...common, ...near }, signal, timeoutMs: 30_000 });
    // контракт: bbox не совмещается с lat/lon/radius. Старый сервер bbox не знает и ответит 400 — тогда берём центр + radius.
    return json<ObjectsResult>('GET', '/objects', { query: { ...common, bbox: p.bbox.map((v) => v.toFixed(5)).join(',') }, signal, timeoutMs: 30_000 })
      .catch((e) => { if (e instanceof ApiError && e.code === 'bad_request' && p.at) return json<ObjectsResult>('GET', '/objects', { query: { ...common, ...near }, signal, timeoutMs: 30_000 }); throw e; });
  },

  async recognize(photo: Blob, at: LatLon | null, signal?: AbortSignal): Promise<RecognizeResult> {
    if (isMock()) throw new ApiError('provider_not_configured', 'Распознавание пока недоступно', 503);
    const fd = new FormData();
    fd.set('photo', photo, 'photo.jpg');
    if (at) { fd.set('lat', String(at.lat)); fd.set('lon', String(at.lon)); }
    const t = withTimeout(signal, 60_000);
    try {
      const res = await fetch(url('/objects/recognize'), { method: 'POST', body: fd, signal: t.signal });
      if (!res.ok) throw await toError(res);
      return await res.json();
    } finally { t.done(); }
  },

  story(req: StoryRequest, signal?: AbortSignal): Promise<Story> {
    return isMock() ? mock.story() : json('POST', '/story', { body: req, signal });
  },

  /**
   * Рассказ стримом: onEvent получает каждую строку NDJSON по мере прихода.
   * Резолвится итоговым Story (из события done); строка error → ApiError.
   */
  async storyStream(req: StoryRequest, onEvent: (e: StoryEvent) => void, signal?: AbortSignal): Promise<Story> {
    const { res, done } = isMock()
      ? { res: await mock.storyStreamResponse(signal), done: () => {} }
      : await send('POST', '/story', { query: { stream: 'true' }, body: req, signal, accept: 'application/x-ndjson' });
    try {
      for await (const e of readNdjson<StoryEvent>(res)) {
        if (e.type === 'error') throw new ApiError(e.code, e.message, 200, e.traceId);
        onEvent(e);
        if (e.type === 'done') return e.story;
      }
    } catch (e) {
      if (e instanceof ApiError) throw e;
      if (signal?.aborted) throw new ApiError('aborted', 'Запрос отменён');
      throw new ApiError('network', (e as Error).message);
    } finally { done(); }
    throw new ApiError('unknown', 'Поток оборвался без done');
  },

  routesSuggest(req: SuggestRequest, signal?: AbortSignal): Promise<SuggestResult> {
    return isMock() ? mock.routesSuggest() : json('POST', '/routes/suggest', { body: req, signal });
  },

  /** Б3: откуда начать, когда рядом пусто. Пока эндпойнта нет — пустой список (экран просто не покажет карточки). */
  async routesStarts(req: StartsRequest, signal?: AbortSignal): Promise<StartArea[]> {
    if (isMock()) return mock.routesStarts();
    try { return (await json<{ starts: StartArea[] }>('POST', '/routes/starts', { body: req, signal })).starts ?? []; }
    catch (e) { if (e instanceof ApiError && (e.status === 404 || e.status === 405)) return []; throw e; }
  },

  routes(req: RouteRequest, signal?: AbortSignal): Promise<Route> {
    if ((req.include?.length ?? 0) > MAX_INCLUDE) return Promise.reject(new ApiError('bad_request', t('err.maxPoints', { n: MAX_INCLUDE }), 400));
    return isMock() ? mock.routes(req) : json('POST', '/routes', { body: req, signal });
  },
};
