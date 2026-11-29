// Режим прогулки: состояние переживает перезагрузку (localStorage). Точки по порядку: «Я на месте» → visited,
// «Пропустить» → skipped. Справку следующей точки генерируем заранее (одна в фоне).
import { signal } from '@preact/signals';
import type { LatLon, Place, Profile, Route, RouteStop } from '../api/types';
import { store } from '../lib/storage';
import { addWalk, hasCachedStory, NS } from './library';
import { prefetchStory } from './stories';

const K_WALK = `${NS}walk.v1`;
export type StopStatus = 'todo' | 'visited' | 'skipped';
export interface WalkState { route: Route; origin: LatLon; prof: Profile; status: StopStatus[]; startedAt: string; finished: boolean }

export const walk = signal<WalkState | null>(store.get<WalkState>(K_WALK));
const save = (w: WalkState | null) => { walk.value = w; if (w) store.set(K_WALK, w); else store.remove(K_WALK); };

/** Остановки, по которым можно идти (с координатами). */
export const walkStops = (w: WalkState): RouteStop[] => w.route.stops;
export const stopPlace = (s: RouteStop): Place | null => s.points[0]?.place ?? null;
export const nextIndex = (w: WalkState) => w.status.findIndex((x) => x === 'todo');

export function startWalk(b: { route: Route; origin: LatLon; prof: Profile }): void {
  const w = walk.value;
  // тот же маршрут уже идёт — продолжаем
  if (w && !w.finished && w.route.stops.map((s) => s.name).join('|') === b.route.stops.map((s) => s.name).join('|')) return;
  save({ ...b, status: b.route.stops.map(() => 'todo'), startedAt: new Date().toISOString(), finished: false });
  prefetchNext();
}

function mark(st: StopStatus): void {
  const w = walk.value; if (!w) return;
  const i = nextIndex(w); if (i < 0) return;
  const status = [...w.status]; status[i] = st;
  const finished = !status.includes('todo');
  save({ ...w, status, finished });
  if (finished) addWalk({ route: w.route, origin: w.origin, prof: w.prof, startedAt: w.startedAt,
    visited: status.filter((x) => x === 'visited').length, skipped: status.filter((x) => x === 'skipped').length });
  else prefetchNext();
}

/** «Я на месте»: точка пройдена; возвращает её место (открыть справку). */
export function arrive(): Place | null {
  const w = walk.value; if (!w) return null;
  const i = nextIndex(w);
  const p = i >= 0 ? stopPlace(w.route.stops[i]) : null;
  mark('visited');
  return p;
}
export const skip = () => mark('skipped');
export const endWalk = () => save(null);

/** Справку следующей ещё не открытой точки — заранее, пока человек идёт. */
export function prefetchNext(): void {
  const w = walk.value; if (!w || w.finished) return;
  const i = nextIndex(w); if (i < 0) return;
  const p = stopPlace(w.route.stops[i]);
  if (p && !hasCachedStory(p.id)) prefetchStory(p.id, w.prof);
}
