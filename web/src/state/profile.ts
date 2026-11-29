// Единый профиль (поля v1) + seen. Живёт в localStorage, уходит в каждом запросе.
// Подписи и варианты — из GET /profile/schema (кэшируется), ничего не хардкодим, кроме значений по умолчанию стандарта.
import { signal } from '@preact/signals';
import type { Profile, ProfileSchema, Seen } from '../api/types';
import { api } from '../api/client';
import { store } from '../lib/storage';

const K_PROFILE = 'ottisk.profile.v1';
const K_SEEN = 'ottisk.seen.v1';
const K_SCHEMA = 'ottisk.profileSchema.v1';
const MAX_SEEN = 500;

export const DEFAULT_PROFILE: Profile = {
  interests: [], style: 'guide', depth: 'medium', withChild: false, transport: 'walk', timeBudgetMinutes: 60, language: 'ru',
};

function sanitize(p: Partial<Profile> | null): Profile {
  const v = { ...DEFAULT_PROFILE, ...(p ?? {}) };
  v.interests = (v.interests ?? []).slice(0, 2);
  v.timeBudgetMinutes = Math.min(600, Math.max(15, Math.round(v.timeBudgetMinutes)));
  if ((v.transport as string) === 'bike') v.transport = 'walk'; // черновик 3: велосипеда нет
  return v;
}

/** Первое открытие (профиль ещё не сохранён): язык браузера — en* → en, иначе ru. */
const firstLanguage = (): Profile['language'] => ((navigator.language || '').toLowerCase().startsWith('en') ? 'en' : 'ru');
export const profile = signal<Profile>(sanitize(store.get<Profile>(K_PROFILE) ?? { language: firstLanguage() }));

/** Смена языка: подписи схемы перезапрашиваются, экраны с данными (рядом, подбор маршрута) сбрасывают их. */
export const LANG_EVENT = 'ottisk:language';
export const seen = signal<Seen>(store.get<Seen>(K_SEEN) ?? { objectIds: [], factIds: [] });
// кэш схемы — свой на каждый язык, чтобы после смены языка не мигали подписи на старом
const schemaKey = (l: string) => (l === 'ru' ? K_SCHEMA : `${K_SCHEMA}.${l}`);
export const schema = signal<ProfileSchema | null>(store.get<ProfileSchema>(schemaKey(profile.value.language)));

export function saveProfile(patch: Partial<Profile>): void {
  const before = profile.value.language;
  profile.value = sanitize({ ...profile.value, ...patch });
  store.set(K_PROFILE, profile.value);
  if (profile.value.language !== before) {
    schema.value = store.get<ProfileSchema>(schemaKey(profile.value.language));
    loadSchema();
    window.dispatchEvent(new Event(LANG_EVENT));
  }
}

/** Разовая правка («шторка Под тебя»): профиль для одного запроса, сохранённый не меняется. */
export const withOverride = (patch: Partial<Profile>): Profile => sanitize({ ...profile.value, ...patch });

const push = (list: string[], ids: string[]) => [...list.filter((x) => !ids.includes(x)), ...ids].slice(-MAX_SEEN);

export function markSeen(objectIds: string[] = [], factIds: string[] = []): void {
  seen.value = { objectIds: push(seen.value.objectIds, objectIds), factIds: push(seen.value.factIds, factIds) };
  store.set(K_SEEN, seen.value);
}

export async function loadSchema(): Promise<ProfileSchema | null> {
  const lang = profile.value.language;
  try {
    const s = await api.profileSchema(lang);
    if (profile.value.language !== lang) return schema.value; // язык успели сменить — ответ устарел
    schema.value = s;
    store.set(schemaKey(lang), s);
  } catch { /* остаёмся на кэше */ }
  return schema.value;
}

export function labelOf(field: keyof Profile, value: string): string {
  const f = schema.value?.fields.find((x) => x.name === field);
  return (f && 'options' in f ? f.options.find((o) => o.value === value)?.label : undefined) ?? value;
}

/** Сброс профиля и seen к начальным (вместе с resetLibrary — «Сбросить все данные»). */
export function resetProfile(): void {
  profile.value = { ...DEFAULT_PROFILE };
  seen.value = { objectIds: [], factIds: [] };
  store.remove(K_PROFILE);
  store.remove(K_SEEN);
}
