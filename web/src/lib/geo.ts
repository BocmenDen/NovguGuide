// Геометрия и геолокация на фронте: расстояние и время пешком считаем сами (стандарт v1 их не отдаёт для /objects).
import type { LatLon, Place } from '../api/types';

/** Центр Великого Новгорода — если геолокации нет или не разрешена. */
export const NOVGOROD: LatLon = { lat: 58.5196, lon: 31.2775 };
/** Скорость пешехода с учётом светофоров и осмотра по сторонам: ≈ 80 м/мин (4,8 км/ч). */
export const WALK_M_PER_MIN = 80;

export function distanceM(a: LatLon, b: LatLon): number {
  const R = 6371e3, r = Math.PI / 180;
  const dLat = (b.lat - a.lat) * r, dLon = (b.lon - a.lon) * r;
  const h = Math.sin(dLat / 2) ** 2 + Math.cos(a.lat * r) * Math.cos(b.lat * r) * Math.sin(dLon / 2) ** 2;
  return 2 * R * Math.asin(Math.sqrt(h));
}

/** По прямой × 1,25 — поправка на улицы. */
export const walkMinutes = (straightM: number) => Math.max(1, Math.round((straightM * 1.25) / WALK_M_PER_MIN));

/** Расстояние по языку интерфейса (см. i18n). */
export { fmtDist } from '../i18n';

export const hasCoords = (p: Place): p is Place & { lat: number; lon: number } => p.lat != null && p.lon != null;

export interface Located { at: LatLon; real: boolean }

/** Одна попытка определить место; без разрешения — центр Новгорода (real=false). */
export function locate(timeoutMs = 7000): Promise<Located> {
  return new Promise((done) => {
    if (!('geolocation' in navigator)) return done({ at: NOVGOROD, real: false });
    navigator.geolocation.getCurrentPosition(
      (p) => done({ at: { lat: p.coords.latitude, lon: p.coords.longitude }, real: true }),
      () => done({ at: NOVGOROD, real: false }),
      { enableHighAccuracy: true, timeout: timeoutMs, maximumAge: 60_000 },
    );
  });
}
