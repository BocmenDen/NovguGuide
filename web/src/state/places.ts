// Кэш мест, которые фронт уже видел (лента, поиск, «Куда дальше»): экран справки сразу показывает шапку
// и часы работы, пока идёт стрим (в Story.object часов нет).
import type { Place } from '../api/types';

const cache = new Map<string, Place>();

export const rememberPlaces = (list: Place[]) => { for (const p of list) cache.set(p.id, { ...cache.get(p.id), ...p }); };
export const placeById = (id: string): Place | null => cache.get(id) ?? null;
