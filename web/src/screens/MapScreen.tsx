import { useEffect, useMemo, useRef, useState } from 'preact/hooks';
import { Icon } from '../ui/Icons';
import { Bubble, Ottis } from '../ui/Ottis';
import { PlaceMap } from '../ui/PlaceMap';
import { kindIcon, kindLabel } from '../ui/kinds';
import { back, go, href, route } from '../lib/router';
import { fmtDist } from '../lib/geo';
import { loadNearby, nearby } from '../state/nearby';
import { SaveButton } from '../ui/Actions';
import { t } from '../i18n';

const SHOWN = 6;

/** Карточка ленты или повторное нажатие на выбранный маркер → справка (шторка «Под тебя» откроется там). */
const openStory = (id: string) => go(`/place/${encodeURIComponent(id)}`);

export function MapScreen() {
  useEffect(() => { loadNearby(); }, []);
  const s = nearby.value;
  const [plain, setPlain] = useState(false);
  const [sel, setSel] = useState<string | null>(null);
  const strip = useRef<HTMLDivElement>(null);

  // в ленте — ближайшие; выбранный с карты, если его там нет, — первым
  const shown = useMemo(() => {
    const top = s.places.slice(0, SHOWN);
    const picked = sel && !top.some((p) => p.id === sel) ? s.places.find((p) => p.id === sel) : null;
    return picked ? [picked, ...top.slice(0, SHOWN - 1)] : top;
  }, [s.places, sel]);

  // ?p=<id> — пришли из поиска
  const want = route.value.query.get('p');
  useEffect(() => { if (s.status === 'ready') setSel(want && s.places.some((p) => p.id === want) ? want : s.places[0]?.id ?? null); }, [s.status, want]);

  // прокрутка ленты к выбранной карточке
  useEffect(() => {
    const k = shown.findIndex((p) => p.id === sel);
    const el = strip.current?.children[k] as HTMLElement | undefined;
    if (el && strip.current && Math.abs(strip.current.scrollLeft - (el.offsetLeft - 16)) > 4) strip.current.scrollTo({ left: el.offsetLeft - 16, behavior: 'smooth' });
  }, [sel, shown]);

  // свайп ленты → выбор на карте
  const onScroll = useRef<number>(0);
  const handleScroll = () => {
    clearTimeout(onScroll.current);
    onScroll.current = window.setTimeout(() => {
      const st = strip.current; if (!st?.firstElementChild) return;
      const k = Math.round(st.scrollLeft / ((st.firstElementChild as HTMLElement).offsetWidth + 10));
      if (shown[k] && shown[k].id !== sel) setSel(shown[k].id);
    }, 120);
  };

  return (
    <main class="screen fill mapscreen">
      <header class="bar">
        <button class="ib" aria-label={t('common.back')} onClick={back}><Icon name="back" /></button>
        <h1>{t('map.title')}</h1>
        <button class="ib" aria-label={t('map.style')} aria-pressed={plain} onClick={() => setPlain(!plain)}><Icon name="layers" /></button>
      </header>

      <div class="mapwrap">
        <PlaceMap class="map-full" big interactive places={s.places} me={s.located?.at ?? null} selectedId={sel}
          onSelect={(id) => (id === sel ? openStory(id) : setSel(id))}
          plain={plain} fitNearest={6} fitPadding={{ tl: [30, 30], br: [120, 60] }} />
        <div class="map-ottis">
          <Bubble tail="right" delay={0.5}>
            {s.status === 'error' ? s.error
              : s.status !== 'ready' ? t('map.searching')
              : s.places.length === 0 ? t('map.empty')
              : !s.located?.real ? t('map.center')
              : t('map.ready')}
          </Bubble>
          <Ottis mode={s.status === 'ready' || s.status === 'error' ? 'bob' : 'busy'} width={74} />
        </div>
      </div>

      <section class="sheet">
        <h2 class="h3 sheet-title">{t('map.nearest')}</h2>
        {s.status === 'error' ? (
          <button class="btn ghost" onClick={() => loadNearby(true)}><span>{t('common.retry')}</span></button>
        ) : (
          <>
            <div class="near" ref={strip} onScroll={handleScroll}>
              {shown.length === 0 ? <div class="place skeleton" aria-busy="true" /> : shown.map((p) => (
                <div key={p.id} role="button" tabIndex={0} class={`place${p.id === sel ? ' sel' : ''}`} onClick={() => openStory(p.id)}
                  onKeyDown={(e) => { if (e.key === 'Enter') openStory(p.id); }} aria-label={t('common.placeStory', { name: p.name })}>
                  <span class="thumb">{p.photo ? <img src={p.photo} alt="" loading="lazy" /> : <Icon name={kindIcon(p.kind)} />}</span>
                  <span class="place-txt">
                    <b>{p.name}</b>
                    <small>{kindLabel(p.kind)} · ≈ {fmtDist(p.meters)} · {p.minutes} {t('common.min')}</small>
                  </span>
                  <SaveButton place={p} />
                </div>
              ))}
            </div>
            <div class="dots" aria-hidden="true">{shown.map((p) => <i key={p.id} class={p.id === sel ? 'on' : ''} />)}</div>
          </>
        )}
        <a class="btn" href={href('/route')}><span>{t('home.route')}</span><Icon name="arrow" /></a>
      </section>
    </main>
  );
}
