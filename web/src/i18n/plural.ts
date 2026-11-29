// Текущий язык (из профиля) и множественное число по Intl.PluralRules.
import { computed } from '@preact/signals';
import type { Language } from '../api/types';
import { profile } from '../state/profile';

export const lang = computed<Language>(() => (profile.value.language === 'en' ? 'en' : 'ru'));
export const locale = () => (lang.value === 'en' ? 'en-GB' : 'ru-RU');

/** Множественное число: ru — [одна, две, пять], en — [one, other]. */
export function plural(n: number, forms: string[]): string {
  const r = new Intl.PluralRules(locale()).select(n);
  if (forms.length === 2) return r === 'one' ? forms[0] : forms[1];
  return r === 'one' ? forms[0] : r === 'few' ? forms[1] : forms[2];
}
