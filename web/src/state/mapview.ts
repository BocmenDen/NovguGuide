// Объекты по видимой области карты: подгрузка после сдвига/масштаба (debounce — на стороне экрана), кэш по клеткам,
// общий пул мест. Экран «Карта» берёт из пула то, что попадает в кадр.
import { signal } from '@preact/signals';
import type { Place } from '../api/types';
import { api, ApiError, errorText } from '../api/client';
import { distanceM } from '../lib/geo';
import type { MapView } from '../ui/PlaceMap';
import { rememberPlaces } from './places';
import { LANG_EVENT } from './profile';

const CELL_LAT = 0.01, CELL_LON = 0.018; // ≈ 1,1 × 1,1 км
/** Дальше этого масштаба объекты не грузим: слишком большая область (карта «слишком далеко»). */
export const MIN_ZOOM = 12;
/** Контракт: диагональ области > 12 км — 400, такие области не запрашиваем. */
const MAX_DIAGONAL = 12_000;
const MAX_RADIUS = 5000;
const LIMIT = 50;

export type PlaceXY = Place & { lat: number; lon: number };
export interface MapData { status: 'idle' | 'loading' | 'ready' | 'error'; tooFar: boolean; error: string | null; n: number }

export const mapData = signal<MapData>({ status: 'idle', tooFar: false, error: null, n: 0 });
/** Пул изменился — экран пересчитывает видимое. */
export const poolVersion = signal(0);

const pool = new Map<string, PlaceXY>();
let cells = new Set<string>();
let ctl: AbortController | null = null;

const cellKey = (i: number, j: number) => `${i}:${j}`;

export const poolPlaces = (): PlaceXY[] => [...pool.values()];

export function inView(v: Pick<MapView, 's' | 'w' | 'n' | 'e'>, p: PlaceXY): boolean {
  return p.lat >= v.s && p.lat <= v.n && p.lon >= v.w && p.lon <= v.e;
}

/** Грузит то, чего ещё нет: клетки вида, не покрытые прошлыми запросами. */
export async function loadView(v: MapView): Promise<void> {
  if (v.zoom < MIN_ZOOM || distanceM({ lat: v.s, lon: v.w }, { lat: v.n, lon: v.e }) > MAX_DIAGONAL) { mapData.value = { ...mapData.value, tooFar: true, status: 'ready' }; return; }
  const i0 = Math.floor(v.s / CELL_LAT), i1 = Math.floor(v.n / CELL_LAT);
  const j0 = Math.floor(v.w / CELL_LON), j1 = Math.floor(v.e / CELL_LON);
  const need: [number, number][] = [];
  for (let i = i0; i <= i1; i++) for (let j = j0; j <= j1; j++) if (!cells.has(cellKey(i, j))) need.push([i, j]);
  if (!need.length) { mapData.value = { ...mapData.value, tooFar: false, status: 'ready' }; return; }

  const c = { lat: v.lat, lon: v.lon };
  const half = distanceM(c, { lat: v.n, lon: v.e });
  const radius = Math.min(MAX_RADIUS, Math.max(300, Math.round(half)));
  ctl?.abort();
  const mine = (ctl = new AbortController());
  mapData.value = { ...mapData.value, status: 'loading', tooFar: false, error: null };
  try {
    const { objects } = await api.objects({ at: c, radius, limit: LIMIT, bbox: [v.s, v.w, v.n, v.e] }, mine.signal);
    if (mine.signal.aborted) return;
    rememberPlaces(objects);
    for (const o of objects) if (o.lat != null && o.lon != null) pool.set(o.id, o as PlaceXY);
    // клетки, целиком попавшие в радиус запроса, считаем загруженными (кроме случая «ответ обрезан лимитом» — тогда только ближние)
    const full = objects.length < LIMIT;
    for (const [i, j] of need) {
      const mid = { lat: (i + 0.5) * CELL_LAT, lon: (j + 0.5) * CELL_LON };
      if (distanceM(c, mid) <= radius * (full ? 0.95 : 0.5)) cells.add(cellKey(i, j));
    }
    poolVersion.value++;
    mapData.value = { status: 'ready', tooFar: false, error: null, n: pool.size };
  } catch (e) {
    if (mine.signal.aborted || (e instanceof ApiError && e.code === 'aborted')) return;
    mapData.value = { ...mapData.value, status: 'error', error: errorText(e) };
  }
}

/** Смена языка: названия приходят на языке запроса — пул и кэш клеток сбрасываем. */
export function resetMapData(): void {
  ctl?.abort(); pool.clear(); cells = new Set();
  mapData.value = { status: 'idle', tooFar: false, error: null, n: 0 };
  poolVersion.value++;
}
window.addEventListener(LANG_EVENT, resetMapData);
