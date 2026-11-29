// Лёгкий i18n без библиотеки: язык = profile.language (signal), t(key, params) читает его при рендере — смена языка
// перерисовывает всё, что подписано на профиль. Числа, расстояния, время, даты — через Intl по языку.
import { effect } from '@preact/signals';
import type { Language } from '../api/types';
import { ru, type Dict, type Entry, type Key } from './ru';
import { en } from './en';
import { lang, locale } from './plural';

export { lang, locale, plural } from './plural';
export type { Key } from './ru';

// функция, а не константа: модули справочников могут ещё грузиться в цикле импорта
const dicts = (): Record<Language, Dict> => ({ ru, en });

type Params = Record<string, string | number>;

export function t(key: Key, p: Params = {}): string {
  const e: Entry = dicts()[lang.value][key] ?? ru[key];
  const s = typeof e === 'function' ? e(p) : e;
  return s.replace(/\{(\w+)\}/g, (m, k) => (k in p ? String(p[k]) : m));
}

export const num = (n: number, digits = 0) => new Intl.NumberFormat(locale(), { maximumFractionDigits: digits, minimumFractionDigits: digits }).format(n);

/** 450 м / 1,2 км; 450 m / 1.2 km. */
export function fmtDist(m: number): string {
  const en = lang.value === 'en';
  return m < 1000 ? `${Math.max(10, Math.round(m / 10) * 10)} ${en ? 'm' : 'м'}` : `${num(m / 1000, 1)} ${en ? 'km' : 'км'}`;
}

/** 45 мин / 1 ч 30 мин; 45 min / 1 h 30 min. */
export function fmtMin(n: number): string {
  const [h, mi] = lang.value === 'en' ? ['h', 'min'] : ['ч', 'мин'];
  return n < 60 ? `${n} ${mi}` : n % 60 ? `${Math.floor(n / 60)} ${h} ${n % 60} ${mi}` : `${n / 60} ${h}`;
}

export const fmtDate = (ts: number, o: Intl.DateTimeFormatOptions) => new Intl.DateTimeFormat(locale(), o).format(ts);

/** Первое открытие: язык браузера (en* → en), если профиль ещё не сохранён. */
export function initialLanguage(): Language {
  return (navigator.language || '').toLowerCase().startsWith('en') ? 'en' : 'ru';
}

/** Вызывается из main после загрузки модулей (не на верхнем уровне — иначе цикл импорта с state/profile). */
export function initI18n(): void {
  effect(() => {
    document.documentElement.lang = lang.value;
    document.title = t('app.title');
  });
}
