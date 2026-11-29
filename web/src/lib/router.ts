// Маленький hash-роутер: #/map, #/place/osm%3Away%2F1?x=1. Hash — чтобы статика работала на любом хостинге без правил сервера.
// Нижней панели нет: всё открывается с главной, на остальных экранах — «назад» (back()).
import { signal } from '@preact/signals';

export interface Route { path: string; parts: string[]; query: URLSearchParams }

function parse(): Route {
  const h = location.hash.replace(/^#/, '') || '/';
  const [p, q = ''] = h.split('?');
  const path = p.startsWith('/') ? p : `/${p}`;
  return { path, parts: path.split('/').filter(Boolean).map(decodeURIComponent), query: new URLSearchParams(q) };
}

// Глубина записи в истории приложения: history.state.d. Пришли по прямой ссылке не на главную — подкладываем главную
// под текущий экран, чтобы и стрелка, и системная «назад» Android вели на главную, а не вон из приложения.
const depth = () => (history.state as { d?: number } | null)?.d ?? 0;
if (history.state?.d == null) {
  const here = location.hash;
  if (parse().path !== '/') {
    history.replaceState({ d: 0 }, '', '#/');
    history.pushState({ d: 1 }, '', here);
  } else history.replaceState({ d: 0 }, '', here || '#/');
}
let last = depth();

export const route = signal<Route>(parse());
window.addEventListener('hashchange', () => {
  if ((history.state as { d?: number } | null)?.d == null) history.replaceState({ d: last + 1 }, '', location.hash); // переход по ссылке
  last = depth();
  route.value = parse();
});

export const href = (path: string, query?: Record<string, string>) =>
  `#${path}${query && Object.keys(query).length ? `?${new URLSearchParams(query)}` : ''}`;

export function go(path: string, query?: Record<string, string>, replace = false): void {
  const h = href(path, query);
  if (replace) { history.replaceState({ d: depth() }, '', h); route.value = parse(); } else location.hash = h;
}

/** «Назад»: по истории приложения, а если вернуться некуда — на главную. */
export function back(): void {
  if (depth() > 0) history.back(); else go('/', undefined, true);
}
