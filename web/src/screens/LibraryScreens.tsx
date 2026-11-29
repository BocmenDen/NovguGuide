// #/history — история поиска; #/saved — сохранённые места и маршруты. Всё — из localStorage (state/library).
import type { ComponentChildren } from 'preact';
import type { Place } from '../api/types';
import { fmtDist } from '../lib/geo';
import { go, href, route } from '../lib/router';
import { rememberPlaces } from '../state/places';
import {
  clearHistory, fmtWhen, hasCachedStory, history, removeHistory, removeRoute, savedPlaces, savedRoutes, walks,
  type HistoryItem, type RouteRecord,
} from '../state/library';
import { ConfirmButton } from '../ui/Actions';
import { Icon } from '../ui/Icons';
import { Bubble, Ottis } from '../ui/Ottis';
import { PlaceCard } from '../ui/PlaceCard';
import { TopBar } from '../ui/TopBar';
import { NovgorodSketch } from '../ui/Sketch';
import { fmtMin } from '../ui/ProfileField';
import { kindIcon, kindLabel } from '../ui/kinds';
import { openBuilt } from './RouteScreen';
import { t } from '../i18n';

export const openPlace = (p: Place) => { rememberPlaces([p]); go(`/place/${encodeURIComponent(p.id)}`); };

export function Empty({ text, children }: { text: string; children?: ComponentChildren }) {
  return (
    <div class="state">
      <Bubble delay={0}>{text}</Bubble>
      <Ottis mode="bob" width={84} />
      {children}
      <NovgorodSketch class="empty-sketch" />
    </div>
  );
}

// ---------------- История ----------------

export function HistoryScreen() {
  const list = history.value;
  const open = (h: HistoryItem) => (h.type === 'query' ? go('/search', { q: h.query }) : h.type === 'route' ? openBuilt({ route: h.route, origin: h.origin, prof: h.prof }) : openPlace(h.place));
  return (
    <main class="screen">
      <TopBar title={t('home.history')} flat />
      {list.length === 0 ? (
        <Empty text={t('lib.historyEmpty')}>
          <a class="btn ghost" href={href('/search')}><span>{t('lib.findPlace')}</span></a>
        </Empty>
      ) : (
        <>
          <ul class="lib-list">
            {list.map((h) => (
              <li key={h.id} class="hist-row">
                <button type="button" class="hist-main" onClick={() => open(h)}>
                  <span class="hist-ico">
                    {h.type === 'query' ? <Icon name="search" /> : h.type === 'route' ? <Icon name="route" /> : h.place.photo ? <img src={h.place.photo} alt="" loading="lazy" /> : <Icon name={kindIcon(h.place.kind)} />}
                  </span>
                  <span class="pick-txt">
                    <b>{h.type === 'query' ? `«${h.query}»` : h.type === 'route' ? h.title : h.place.name}</b>
                    <small class="pick-meta">{h.type === 'query' ? t('lib.query') : h.type === 'route' ? t('lib.routeMeta', { s: t('common.stops', { n: h.route.stops.length }) }) : kindLabel(h.place.kind)} · {fmtWhen(h.at)}</small>
                  </span>
                </button>
                <button type="button" class="ib" aria-label={t('lib.removeHistory')} onClick={() => removeHistory(h.id)}><Icon name="close" /></button>
              </li>
            ))}
          </ul>
          <ConfirmButton label={t('lib.clearAll')} ask={t('lib.clearAsk')} onConfirm={clearHistory} />
        </>
      )}
    </main>
  );
}

// ---------------- Сохранённое ----------------

export function RouteCard({ r, meta, onDelete }: { r: RouteRecord; meta?: string; onDelete?: () => void }) {
  const rt = r.route;
  return (
    <div class="rcard-row">
      <button type="button" class="rcard" onClick={() => openBuilt({ route: rt, origin: r.origin, prof: r.prof })}>
        <b>{r.title}</b>
        <small>
          {[rt.totalMinutes != null ? `≈ ${fmtMin(rt.totalMinutes)}` : null, t('lib.stops', { n: rt.stops.length }), rt.totalMeters != null ? fmtDist(rt.totalMeters) : null,
            r.prof.transport === 'car' ? t('common.byCar') : t('common.walking')].filter(Boolean).join(' · ')}
        </small>
        <small class="muted">{meta ?? fmtWhen(r.at)}</small>
      </button>
      {onDelete && <button type="button" class="ib" aria-label={t('lib.removeRoute')} onClick={onDelete}><Icon name="trash" /></button>}
    </div>
  );
}

export function SavedScreen() {
  const tab = route.value.query.get('tab') === 'routes' ? 'routes' : 'places';
  const places = savedPlaces.value, routes = savedRoutes.value;
  void walks.value;
  return (
    <main class="screen">
      <TopBar title={t('home.saved')} flat />
      <div class="seg" role="tablist">
        <button role="tab" aria-selected={tab === 'places'} onClick={() => go('/saved', undefined, true)}>{t('lib.places', { n: places.length })}</button>
        <button role="tab" aria-selected={tab === 'routes'} onClick={() => go('/saved', { tab: 'routes' }, true)}>{t('lib.routes', { n: routes.length })}</button>
      </div>
      {tab === 'places' && (places.length === 0
        ? <Empty text={t('lib.placesEmpty')} />
        : (
          <ul class="lib-list">
            {places.map((s) => (
              <li key={s.place.id}>
                <PlaceCard place={s.place} meta={`${fmtWhen(s.at)}${hasCachedStory(s.place.id) ? t('lib.storySaved') : ''}`} onOpen={() => openPlace(s.place)} />
              </li>
            ))}
          </ul>
        ))}
      {tab === 'routes' && (routes.length === 0
        ? <Empty text={t('lib.routesEmpty')}>
            <a class="btn ghost" href={href('/route')}><span>{t('home.route')}</span></a>
          </Empty>
        : <ul class="lib-list">{routes.map((r) => <li key={r.id}><RouteCard r={r} onDelete={() => removeRoute(r.id)} /></li>)}</ul>)}
    </main>
  );
}
