// Всё «моё» хранится только в браузере (localStorage), сервер о пользователе ничего не знает:
// история поиска, сохранённые места и маршруты, кэш готовых справок, «Мои открытия», пройденные маршруты.
import { signal } from '@preact/signals';
import type { LatLon, Photo, Place, Profile, Route, Story, StoryObject } from '../api/types';
import { store } from '../lib/storage';
import { isMock } from '../api/mock';
import { lang, locale, t } from '../i18n';

/** В мок-режиме — отдельное пространство ключей, чтобы мок-справки не попадали в настоящие данные. */
export const NS = isMock() ? 'ottisk.mock.' : 'ottisk.';
const K = {
  history: `${NS}history.v1`,
  places: `${NS}savedPlaces.v1`,
  routes: `${NS}savedRoutes.v1`,
  walks: `${NS}walks.v1`,
  finds: `${NS}discoveries.v1`,
  storyIdx: `${NS}storyIndex.v1`,
  story: (id: string) => `${NS}story.v1.${id}`,
};
const MAX_HISTORY = 100;
const MAX_FINDS = 300;
/** Несохранённые справки держим ограниченно (квота localStorage ≈ 5 МБ); сохранённые — всегда. */
const MAX_LOOSE_STORIES = 15;

const now = () => new Date().toISOString();
const uid = () => Math.random().toString(36).slice(2, 10);

// ---------------- История поиска ----------------

export type HistoryItem =
  | { id: string; at: string; type: 'query'; query: string }
  | { id: string; at: string; type: 'place'; place: Place }
  | { id: string; at: string; type: 'route'; title: string; route: Route; origin: LatLon; prof: Profile };

export const history = signal<HistoryItem[]>(store.get<HistoryItem[]>(K.history) ?? []);
const saveHistory = (list: HistoryItem[]) => { history.value = list.slice(0, MAX_HISTORY); store.set(K.history, history.value); };

export function addQuery(query: string): void {
  const q = query.trim();
  if (q.length < 2) return;
  saveHistory([{ id: uid(), at: now(), type: 'query', query: q }, ...history.value.filter((h) => !(h.type === 'query' && h.query.toLowerCase() === q.toLowerCase()))]);
}
export function addPlaceVisit(place: Place): void {
  saveHistory([{ id: uid(), at: now(), type: 'place', place }, ...history.value.filter((h) => !(h.type === 'place' && h.place.id === place.id))]);
}
/** Построенный маршрут сам попадает в историю (повторный — поднимается наверх). */
export function addRouteVisit(b: { route: Route; origin: LatLon; prof: Profile }): void {
  const key = routeKey(b.route);
  saveHistory([{ id: uid(), at: now(), type: 'route', title: routeTitle(b.route), ...b }, ...history.value.filter((h) => !(h.type === 'route' && routeKey(h.route) === key))]);
}
export const removeHistory = (id: string) => saveHistory(history.value.filter((h) => h.id !== id));
export const clearHistory = () => saveHistory([]);

// ---------------- Сохранённые места ----------------

export interface SavedPlace { place: Place; at: string }
export const savedPlaces = signal<SavedPlace[]>(store.get<SavedPlace[]>(K.places) ?? []);

export const isSaved = (id: string) => savedPlaces.value.some((s) => s.place.id === id);
export function toggleSaved(place: Place): boolean {
  const on = isSaved(place.id);
  savedPlaces.value = on ? savedPlaces.value.filter((s) => s.place.id !== place.id) : [{ place, at: now() }, ...savedPlaces.value];
  store.set(K.places, savedPlaces.value);
  if (!on) pinStory(place.id); else trimStories();
  return !on;
}

// ---------------- Маршруты ----------------

export interface RouteRecord {
  id: string;
  at: string;
  title: string;
  prof: Profile;
  origin: LatLon;
  route: Route;
}
export const savedRoutes = signal<RouteRecord[]>(store.get<RouteRecord[]>(K.routes) ?? []);
/** Пройденные (режим прогулки дошёл до конца): visited/skipped — сколько точек отмечено. */
export interface WalkRecord extends RouteRecord { visited: number; skipped: number; finishedAt: string }
export const walks = signal<WalkRecord[]>(store.get<WalkRecord[]>(K.walks) ?? []);

export const routeTitle = (r: Route) => {
  const n = r.stops.map((s) => s.name);
  return n.length <= 2 ? n.join(' → ') : `${n[0]} → … → ${n[n.length - 1]}`;
};
export const routeKey = (r: Route) => r.stops.map((s) => s.points[0]?.place.id ?? s.name).join('|');

export function saveRoute(rec: Omit<RouteRecord, 'id' | 'at' | 'title'>): RouteRecord {
  const key = routeKey(rec.route);
  const old = savedRoutes.value.find((x) => routeKey(x.route) === key);
  const r: RouteRecord = { ...rec, id: old?.id ?? uid(), at: now(), title: routeTitle(rec.route) };
  savedRoutes.value = [r, ...savedRoutes.value.filter((x) => x.id !== r.id)];
  store.set(K.routes, savedRoutes.value);
  return r;
}
export const isRouteSaved = (r: Route) => savedRoutes.value.some((x) => routeKey(x.route) === routeKey(r));
export function removeRoute(id: string): void {
  savedRoutes.value = savedRoutes.value.filter((x) => x.id !== id);
  store.set(K.routes, savedRoutes.value);
}
export function addWalk(rec: Omit<RouteRecord, 'id' | 'at' | 'title'> & { visited: number; skipped: number; startedAt: string }): void {
  const w: WalkRecord = { ...rec, id: uid(), at: rec.startedAt, title: routeTitle(rec.route), finishedAt: now() };
  walks.value = [w, ...walks.value].slice(0, 50);
  store.set(K.walks, walks.value);
}

// ---------------- Мои открытия ----------------

export interface Discovery { place: Place; at: string }
export const discoveries = signal<Discovery[]>(store.get<Discovery[]>(K.finds) ?? []);
export function addDiscovery(place: Place): void {
  discoveries.value = [{ place, at: now() }, ...discoveries.value.filter((d) => d.place.id !== place.id)].slice(0, MAX_FINDS);
  store.set(K.finds, discoveries.value);
}

/** Place из шапки справки, если полного Place нет (прямая ссылка). */
export const placeFromObject = (o: StoryObject, extra: Partial<Place> = {}): Place => ({
  id: o.id, name: o.name, kind: 'place', lat: o.lat, lon: o.lon, address: o.address, photo: null, website: o.website, hours: null, ...extra,
});

// ---------------- Кэш справок ----------------

export interface CachedStory { id: string; at: string; prof: Profile; story: Story; essence: string | null; cover: Photo | null }
interface StoryIndexItem { id: string; at: string; pinned: boolean }
let index: StoryIndexItem[] = store.get<StoryIndexItem[]>(K.storyIdx) ?? [];
const saveIndex = () => store.set(K.storyIdx, index);

// ключ кэша включает язык: русская справка не показывается в en и наоборот (ru — без префикса, как раньше)
const ck = (id: string, l: string = lang.value) => (l === 'ru' ? id : `${l}:${id}`);
const placeOf = (key: string) => key.replace(/^[a-z]{2}:/, '');

export const cachedStory = (id: string): CachedStory | null => (index.some((x) => x.id === ck(id)) ? store.get<CachedStory>(K.story(ck(id))) : null);
export const hasCachedStory = (id: string) => index.some((x) => x.id === ck(id));

export function cacheStory(c: Omit<CachedStory, 'at'>): void {
  const key = ck(c.id, c.prof.language);
  const item: StoryIndexItem = { id: key, at: now(), pinned: isSaved(c.id) };
  store.set(K.story(key), { ...c, at: item.at });
  index = [item, ...index.filter((x) => x.id !== key)];
  trimStories();
}
function pinStory(id: string) { index = index.map((x) => (placeOf(x.id) === id ? { ...x, pinned: true } : x)); saveIndex(); }
function trimStories() {
  index = index.map((x) => ({ ...x, pinned: isSaved(placeOf(x.id)) }));
  let loose = 0;
  index = index.filter((x) => {
    if (x.pinned || ++loose <= MAX_LOOSE_STORIES) return true;
    store.remove(K.story(x.id));
    return false;
  });
  saveIndex();
}

// ---------------- Сброс ----------------

/** Стирает всё «моё»: историю, сохранённое, кэш справок, открытия, маршруты; профиль и seen сбрасывает вызывающий. */
export function resetLibrary(): void {
  for (const x of index) store.remove(K.story(x.id));
  index = []; saveIndex();
  for (const k of [K.history, K.places, K.routes, K.walks, K.finds]) store.remove(k);
  history.value = []; savedPlaces.value = []; savedRoutes.value = []; walks.value = []; discoveries.value = [];
}

export function fmtWhen(iso: string): string {
  const d = new Date(iso), today = new Date();
  const day = (x: Date) => new Date(x.getFullYear(), x.getMonth(), x.getDate()).getTime();
  const diff = Math.round((day(today) - day(d)) / 86400000);
  const hm = d.toLocaleTimeString(locale(), { hour: '2-digit', minute: '2-digit' });
  if (diff === 0) return t('common.today', { t: hm });
  if (diff === 1) return t('common.yesterday', { t: hm });
  return d.toLocaleDateString(locale(), { day: 'numeric', month: 'short', year: d.getFullYear() === today.getFullYear() ? undefined : 'numeric' });
}

/** Place по id из того, что хранится локально (после перезагрузки кэш мест в памяти пуст). */
export function knownPlace(id: string): Place | null {
  return savedPlaces.value.find((s) => s.place.id === id)?.place
    ?? discoveries.value.find((d) => d.place.id === id)?.place
    ?? (history.value.find((h) => h.type === 'place' && h.place.id === id) as { place: Place } | undefined)?.place
    ?? null;
}
