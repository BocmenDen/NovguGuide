// Ближайшие места: геолокация (без разрешения — центр Новгорода) + GET /objects?lat&lon.
// Расстояние и ≈ мин пешком считает фронт. Состояние общее для Главной и Карты — без повторных запросов при переходе.
import { signal } from '@preact/signals';
import type { LatLon, Place } from '../api/types';
import { api, ApiError, errorText } from '../api/client';
import { distanceM, hasCoords, locate, walkMinutes, type Located } from '../lib/geo';
import { rememberPlaces } from './places';
import { LANG_EVENT } from './profile';

export type NearPlace = Place & { lat: number; lon: number; meters: number; minutes: number };

export interface NearbyState {
  status: 'idle' | 'locating' | 'loading' | 'ready' | 'error';
  located: Located | null;
  places: NearPlace[];
  error: string | null;
  errorCode: string | null;
}

export const nearby = signal<NearbyState>({ status: 'idle', located: null, places: [], error: null, errorCode: null });

const LIMIT = 12;
/** Радиус поиска рядом, м (A6: бэкенд принимает radius и отсеивает мелочь). */
export const RADIUS_M = 1500;
let inflight: Promise<void> | null = null;

export function withDistance(from: LatLon, list: Place[]): NearPlace[] {
  return list.filter(hasCoords).map((p) => {
    const meters = distanceM(from, { lat: p.lat, lon: p.lon });
    return { ...p, meters, minutes: walkMinutes(meters) };
  }).sort((a, b) => a.meters - b.meters);
}

export function loadNearby(force = false): Promise<void> {
  const s = nearby.value;
  if (!force && (s.status === 'ready' || inflight)) return inflight ?? Promise.resolve();
  inflight = (async () => {
    nearby.value = { ...nearby.value, status: 'locating', error: null, errorCode: null };
    const located = await locate();
    nearby.value = { ...nearby.value, status: 'loading', located };
    try {
      const { objects } = await api.objects({ at: located.at, radius: RADIUS_M, limit: LIMIT });
      rememberPlaces(objects);
      nearby.value = { status: 'ready', located, places: withDistance(located.at, objects), error: null, errorCode: null };
    } catch (e) {
      nearby.value = { ...nearby.value, status: 'error', error: errorText(e), errorCode: e instanceof ApiError ? e.code : null };
    } finally {
      inflight = null;
    }
  })();
  return inflight;
}

// смена языка: названия и подписи приходят с сервера на языке запроса — перезапрашиваем, если уже загружали
window.addEventListener(LANG_EVENT, () => {
  if (nearby.value.status === 'idle') return;
  nearby.value = { ...nearby.value, status: 'idle', places: [] };
  loadNearby(true);
});
