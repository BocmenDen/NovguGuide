// #/walk — режим прогулки: карта с «я» (watchPosition) и линией, «Следующая точка», «Я на месте» → справка,
// «Пропустить», в конце — «Маршрут пройден». Состояние — в state/walk (переживает перезагрузку).
import { useEffect, useMemo, useState } from 'preact/hooks';
import type { LatLon } from '../api/types';
import { distanceM, fmtDist, WALK_M_PER_MIN } from '../lib/geo';
import { go, href } from '../lib/router';
import { hasCachedStory } from '../state/library';
import { rememberPlaces } from '../state/places';
import { storyJob } from '../state/stories';
import { arrive, endWalk, nextIndex, prefetchNext, skip, stopPlace, walk } from '../state/walk';
import { ConfirmButton } from '../ui/Actions';
import { Icon } from '../ui/Icons';
import { Bubble, Ottis } from '../ui/Ottis';
import { PlaceMap, type MapPlace } from '../ui/PlaceMap';
import { fmtMin } from '../ui/ProfileField';
import { TopBar } from '../ui/TopBar';
import { kindIcon } from '../ui/kinds';
import { num, t } from '../i18n';

function useWatchPosition(): LatLon | null {
  const [me, setMe] = useState<LatLon | null>(null);
  useEffect(() => {
    if (!('geolocation' in navigator)) return;
    const id = navigator.geolocation.watchPosition((p) => setMe({ lat: p.coords.latitude, lon: p.coords.longitude }), () => {}, { enableHighAccuracy: true, maximumAge: 10_000 });
    return () => navigator.geolocation.clearWatch(id);
  }, []);
  return me;
}

export function WalkScreen() {
  const w = walk.value;
  const me = useWatchPosition();
  const [, tick] = useState(0);
  useEffect(() => { if (!w) go('/', undefined, true); else prefetchNext(); }, []);
  // статус фоновой справки — раз в пару секунд
  useEffect(() => { const t = setInterval(() => tick((n) => n + 1), 2000); return () => clearInterval(t); }, []);

  const mapPlaces: MapPlace[] = useMemo(() => (w ? w.route.stops.flatMap((s, i) => {
    const p = stopPlace(s);
    return p && p.lat != null && p.lon != null ? [{ id: p.id, kind: p.kind, lat: p.lat, lon: p.lon, name: s.name, badge: w.status[i] === 'visited' ? '✓' : w.status[i] === 'skipped' ? '–' : String(s.order) }] : [];
  }) : []), [w]);
  if (!w) return null;
  if (w.finished) return <WalkDone />;

  const i = nextIndex(w);
  const stop = w.route.stops[i];
  const place = stopPlace(stop);
  const from = me ?? w.origin;
  const dist = place?.lat != null && place.lon != null ? distanceM(from, { lat: place.lat, lon: place.lon }) * 1.25 : null;
  const speed = w.prof.transport === 'car' ? 300 : WALK_M_PER_MIN;
  const mins = dist != null && me ? Math.max(1, Math.round(dist / speed)) : stop.legMinutes;
  const geo = w.route.geometry && w.route.geometry.length > 1 ? w.route.geometry : null;
  const line: [number, number][] = geo ?? [[w.origin.lat, w.origin.lon], ...mapPlaces.map((m) => [m.lat, m.lon] as [number, number])];
  const ready = place ? hasCachedStory(place.id) : false;
  const preparing = place ? !!storyJob(place.id) : false;

  const here = () => {
    const p = arrive();
    if (p) { rememberPlaces([p]); go(`/place/${encodeURIComponent(p.id)}`, { auto: '1' }); }
  };

  return (
    <main class="screen walk">
      <TopBar title={t('walk.title')} flat />
      <PlaceMap class="walk-map" big interactive places={mapPlaces} me={me} fitTo={line} line={line} lineDashed={!geo}
        selectedId={place?.id ?? null} fitNearest={mapPlaces.length}
        onSelect={(id) => { const s = w.route.stops.find((x) => stopPlace(x)?.id === id); const p = s && stopPlace(s); if (p) { rememberPlaces([p]); go(`/place/${encodeURIComponent(p.id)}`); } }} />
      <div class="walk-progress" aria-label={t('walk.progress', { a: w.status.filter((x) => x !== 'todo').length, b: w.status.length })}>
        {w.status.map((st, k) => <i key={k} class={k === i ? 'now' : st} />)}
      </div>
      <section class="card walk-next">
        <header>
          <span class="stop-n">{stop.order}</span>
          <span class="thumb sm">{place?.photo ? <img src={place.photo} alt="" /> : <Icon name={kindIcon(place?.kind ?? 'place')} />}</span>
          <div>
            <p>{t('walk.next')}</p>
            <h2>{stop.name}</h2>
            <p>{mins != null ? `≈ ${fmtMin(mins)} ${w.prof.transport === 'car' ? t('common.byCar') : t('common.walking')}` : t('walk.unknown')}
              {dist != null && me ? ` · ${fmtDist(dist)}` : ''} {t('walk.visit', { t: fmtMin(stop.visitMinutes) })}</p>
          </div>
        </header>
        <p class="walk-prefetch">{ready ? t('walk.ready') : preparing ? t('walk.preparing') : !me ? t('walk.noGeo') : ''}</p>
        <div class="walk-btns">
          <button class="btn" onClick={here}><span>{t('walk.here')}</span><Icon name="flag" /></button>
          <button class="btn ghost" onClick={skip}><span>{t('walk.skip')}</span></button>
        </div>
      </section>
      <ConfirmButton label={t('walk.end')} ask={t('walk.endAsk')} onConfirm={() => { endWalk(); go('/', undefined, true); }} class="btn ghost" />
    </main>
  );
}

function WalkDone() {
  const w = walk.value!;
  const visited = w.status.filter((x) => x === 'visited').length;
  const skipped = w.status.filter((x) => x === 'skipped').length;
  const mins = Math.max(1, Math.round((Date.now() - new Date(w.startedAt).getTime()) / 60000));
  return (
    <main class="screen walk">
      <TopBar title={t('walk.title')} flat />
      <div class="state walk-done">
        <Bubble delay={0.3}>{t('walk.done')}</Bubble>
        <Ottis mode="stamp" width={120} />
        <div class="stats">
          <div class="stat"><b>{visited}</b><small>{t('walk.visited')}</small></div>
          <div class="stat"><b>{skipped}</b><small>{t('walk.skipped')}</small></div>
          <div class="stat"><b>{mins < 60 ? mins : num(mins / 60, 1)}</b><small>{mins < 60 ? t('walk.minOnWay') : t('walk.hOnWay')}</small></div>
        </div>
      </div>
      <a class="btn" href={href('/profile', { tab: 'routes' })} onClick={() => endWalk()}><span>{t('walk.myRoutes')}</span><Icon name="arrow" /></a>
      <button class="btn ghost" onClick={() => { endWalk(); go('/', undefined, true); }}><span>{t('walk.home')}</span></button>
    </main>
  );
}
