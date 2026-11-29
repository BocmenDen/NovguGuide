// #/search?q= — поиск по названию: GET /objects?query (+ lat/lon, если есть) → карточки → справка.
// Запрос попадает в историю, когда человек открыл результат или задержался на нём.
import { useEffect, useRef, useState } from 'preact/hooks';
import type { Place } from '../api/types';
import { api, errorText } from '../api/client';
import { distanceM, fmtDist, walkMinutes } from '../lib/geo';
import { go, route } from '../lib/router';
import { nearby, loadNearby } from '../state/nearby';
import { rememberPlaces } from '../state/places';
import { addQuery } from '../state/library';
import { Icon } from '../ui/Icons';
import { Bubble, Ottis } from '../ui/Ottis';
import { TopBar } from '../ui/TopBar';
import { PlaceCard } from '../ui/PlaceCard';
import { t } from '../i18n';

type State = { status: 'idle' | 'loading' | 'ready' | 'error'; list: Place[]; error?: string };

export function SearchScreen() {
  const [q, setQ] = useState(route.value.query.get('q') ?? '');
  const [s, setS] = useState<State>({ status: 'idle', list: [] });
  const [attempt, setAttempt] = useState(0);
  const input = useRef<HTMLInputElement>(null);
  useEffect(() => { loadNearby(); const el = input.current; if (el) { el.focus(); el.setSelectionRange(el.value.length, el.value.length); } }, []);
  const at = nearby.value.located?.at;

  useEffect(() => {
    const v = q.trim();
    go('/search', v ? { q: v } : undefined, true);
    if (v.length < 2) { setS({ status: 'idle', list: [] }); return; }
    const c = new AbortController();
    const timer = setTimeout(async () => {
      setS((x) => ({ ...x, status: 'loading' }));
      try {
        const { objects } = await api.objects({ query: v, at, limit: 20 }, c.signal);
        rememberPlaces(objects);
        if (!c.signal.aborted) setS({ status: 'ready', list: objects });
      } catch (e) { if (!c.signal.aborted) setS({ status: 'error', list: [], error: errorText(e) }); }
    }, 300);
    // задержался на результатах — запоминаем запрос
    const keep = setTimeout(() => { if (!c.signal.aborted) addQuery(v); }, 2000);
    return () => { c.abort(); clearTimeout(timer); clearTimeout(keep); };
  }, [q, attempt, at?.lat]);

  const open = (p: Place) => { addQuery(q); go(`/place/${encodeURIComponent(p.id)}`); };
  const dist = (p: Place) => (at && p.lat != null && p.lon != null ? distanceM(at, { lat: p.lat, lon: p.lon }) : null);

  return (
    <main class="screen search-screen">
      <TopBar title={t('search.title')} flat />
      <form class="search" onSubmit={(e) => { e.preventDefault(); input.current?.blur(); addQuery(q); }}>
        <Icon name="search" />
        <input ref={input} type="search" enterKeyHint="search" placeholder={t('home.searchPh')} autocomplete="off" value={q}
          onInput={(e) => setQ(e.currentTarget.value)} aria-label={t('home.searchPh')} />
      </form>

      {s.status === 'idle' && <Hint text={t('search.hint')} />}
      {s.status === 'loading' && s.list.length === 0 && <div class="route-skel" aria-busy="true"><i /><i /><i /></div>}
      {s.status === 'error' && (
        <>
          <Hint text={s.error ?? t('search.fail')} mode="still" />
          <button class="btn ghost" onClick={() => setAttempt((n) => n + 1)}><span>{t('common.retry')}</span></button>
        </>
      )}
      {s.status === 'ready' && s.list.length === 0 && <Hint text={t('search.none', { q: q.trim() })} mode="still" />}
      {s.list.length > 0 && (
        <ul class="result-list" aria-busy={s.status === 'loading'}>
          {s.list.map((p) => {
            const m = dist(p);
            return <li key={p.id}><PlaceCard place={p} meta={m != null ? `≈ ${fmtDist(m)} · ${walkMinutes(m)} ${t('common.min')}` : null} onOpen={() => open(p)} /></li>;
          })}
        </ul>
      )}
    </main>
  );
}

function Hint({ text, mode = 'bob' }: { text: string; mode?: 'bob' | 'still' }) {
  return (
    <div class="state">
      <Bubble delay={0}>{text}</Bubble>
      <Ottis mode={mode} width={84} />
    </div>
  );
}
