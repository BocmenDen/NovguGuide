// Набор «В маршрут»: точки, добавленные с карты. Живёт в localStorage, переходит в «Построить маршрут» как обязательные (mustInclude).
import { signal } from '@preact/signals';
import type { Place } from '../api/types';
import { MAX_INCLUDE } from '../api/types';
import { isMock } from '../api/mock';
import { store } from '../lib/storage';

const KEY = `${isMock() ? 'ottisk.mock.' : 'ottisk.'}routeSet.v1`;
export const routeSet = signal<Place[]>(store.get<Place[]>(KEY) ?? []);
const save = () => store.set(KEY, routeSet.value);

export const inRouteSet = (id: string) => routeSet.value.some((p) => p.id === id);

/** Добавляет или убирает точку. false — набор полон (не больше MAX_INCLUDE). */
export function toggleRouteSet(place: Place): boolean {
  if (inRouteSet(place.id)) { routeSet.value = routeSet.value.filter((p) => p.id !== place.id); save(); return true; }
  if (routeSet.value.length >= MAX_INCLUDE) return false;
  routeSet.value = [...routeSet.value, place]; save();
  return true;
}
export const removeFromRouteSet = (id: string) => { routeSet.value = routeSet.value.filter((p) => p.id !== id); save(); };
export const clearRouteSet = () => { routeSet.value = []; save(); };
