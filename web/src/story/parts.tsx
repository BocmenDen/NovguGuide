// Части экрана справки: ход генерации (Оттис + настоящие этапы), шапка объекта, «Куда дальше».
import type { MapPoint, Photo, Place, ProgressStage, StoryMap, StoryObject } from '../api/types';
import { Icon } from '../ui/Icons';
import { Bubble, Ottis } from '../ui/Ottis';
import { PlaceMap, type MapPlace } from '../ui/PlaceMap';
import { kindIcon, kindLabel } from '../ui/kinds';
import { HoursView, PhotoView, Rich, openNow, stars } from './bits';
import { fmtDist } from '../lib/geo';
import { t } from '../i18n';

const STAGES: ProgressStage[] = ['search', 'read', 'write', 'check', 'photos', 'map'];

export interface ProgressState { stage: ProgressStage; percent: number; text: string }

/** Большой экран «Оттис работает», пока не пришло ничего, кроме progress (в стиле «Распознавания»). */
export function ProgressHero({ p, name, texts }: { p: ProgressState | null; name: string | null; texts: Partial<Record<ProgressStage, string>> }) {
  const cur = p ? STAGES.indexOf(p.stage) : -1;
  return (
    <section class="gen" aria-live="polite">
      <div class="gen-row">
        <div class="gen-stage">
          <span class="gen-ring" aria-hidden="true" />
          <Ottis mode="busy" width={96} />
        </div>
        <Bubble tail="left" delay={0.2} class="gen-bubble">{p?.text ?? t('story.start')}</Bubble>
      </div>
      {name && <p class="gen-name">{name}</p>}
      <ProgressBar percent={p?.percent ?? 0} />
      <ol class="gen-steps">
        {STAGES.map((s, i) => (
          <li key={s} class={i < cur ? 'done' : i === cur ? 'now' : ''}>
            <span class="dot">{i < cur ? <Icon name="check" /> : null}</span>{texts[s] ?? t(`stage.${s}`)}
          </li>
        ))}
      </ol>
    </section>
  );
}

export function ProgressBar({ percent, label }: { percent: number; label?: string }) {
  return (
    <div class="pbar" role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={percent} aria-label={label ?? t('story.ready')}>
      <i style={{ width: `${percent}%` }} />
      <span>{percent}%</span>
    </div>
  );
}

/** Компактная полоска под шапкой, пока блоки ещё идут. */
export function ProgressInline({ p }: { p: ProgressState }) {
  return (
    <div class="gen-inline" aria-live="polite">
      <Ottis mode="busy" width={34} class="mini" />
      <div><b>{p.text}</b><ProgressBar percent={p.percent} /></div>
    </div>
  );
}

export function StoryHeader({ object, place, essence, cover, meters, compact = false }: {
  object: StoryObject | null; place: Place | null; essence: string | null; cover: Photo | null; meters: number | null;
  /** пока идёт генерация без блоков — ужатая шапка, чтобы Оттис с этапами был на первом экране */
  compact?: boolean;
}) {
  const name = object?.name ?? place?.name ?? '';
  const kind = place?.kind;
  const chips = [object?.built, object?.type ?? (kind ? kindLabel(kind) : null), meters != null ? `≈ ${fmtDist(meters)}` : null].filter(Boolean) as string[];
  const coverPhoto: Photo | null = cover ?? (place?.photo ? { url: place.photo, page: null, caption: null, author: null, license: null, year: null, verified: true } : null);
  const open = openNow(place?.hours);
  return (
    <header class={`story-head${compact ? ' compact' : ''}`}>
      <div class="story-cover">
        {coverPhoto ? <PhotoView photo={coverPhoto} caption={!!cover} /> : <div class="story-cover-empty"><Icon name={kindIcon(kind ?? 'place')} /></div>}
      </div>
      <h1 class="story-title">{name}</h1>
      {object?.status && <p class="ink-2 small">{object.status}</p>}
      {(chips.length > 0 || open.state !== 'unknown') && (
        <div class="chips">
          {chips.map((c) => <span key={c} class="chip static">{c}</span>)}
          {open.state !== 'unknown' && <span class={`chip static open-${open.state}`}>{open.text}</span>}
        </div>
      )}
      {essence && <div class="essence"><Rich text={essence} /></div>}
      {object?.address && <p class="ink-2 small">{object.address}</p>}
      {object?.website && <p class="small"><a href={object.website} target="_blank" rel="noopener">{t('story.site')}</a></p>}
    </header>
  );
}

export { HoursView };

/** «Куда дальше»: мини-карта со звёздами level и пунктиром по точкам onRoute, список с причинами. */
export function NextMap({ map, onOpen }: { map: StoryMap; onOpen: (p: MapPoint) => void }) {
  const pts = map.points.filter((x) => x.place.lat != null && x.place.lon != null);
  const places: MapPlace[] = pts.map((x) => ({
    id: x.place.id, kind: x.place.kind, lat: x.place.lat!, lon: x.place.lon!, name: x.place.name,
    badge: x.onRoute && x.order ? `${x.order} · ${stars(x.level)}` : stars(x.level),
  }));
  const line = pts.filter((x) => x.onRoute).sort((a, b) => (a.order ?? 0) - (b.order ?? 0)).map((x) => [x.place.lat!, x.place.lon!] as [number, number]);
  return (
    <section class="next">
      <h2 class="h2">{map.title || t('story.next')}</h2>
      {places.length > 0 && <PlaceMap class="next-map" places={places} me={null} interactive onSelect={(id) => { const p = pts.find((x) => x.place.id === id); if (p) onOpen(p); }} line={line} lineDashed fitTo={line.length > 1 ? line : null} fitPadding={{ tl: [34, 40], br: [34, 24] }} />}
      <p class="muted small">{t('story.legend')}{line.length > 1 ? t('story.legendLine') : ''}</p>
      <ul class="next-list">
        {map.points.map((x) => (
          <li key={x.place.id}>
            <button type="button" onClick={() => onOpen(x)}>
              <span class="thumb sm">{x.place.photo ? <img src={x.place.photo} alt="" loading="lazy" /> : <Icon name={kindIcon(x.place.kind)} />}</span>
              <span class="next-txt">
                <b>{x.onRoute && x.order ? `${x.order}. ` : ''}{x.place.name} <span class="stars" aria-label={t('story.level', { n: x.level })}>{stars(x.level)}</span></b>
                {x.see && <small>{x.see}</small>}
                {x.reason && <small class="muted">{x.reason}</small>}
              </span>
              <Icon name="chev" class="chev" />
            </button>
          </li>
        ))}
      </ul>
    </section>
  );
}
