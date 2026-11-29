// Мелкие части справки: текст (сноски [n] вырезаются), пометка mark, фото с подписью, часы работы.
import { useState } from 'preact/hooks';
import type { Hours, Mark, Photo, TimeRange, Weekday } from '../api/types';
import { t } from '../i18n';

/** Убирает сноски [n], [1, 3], [2–4] вместе с пробелом перед ними (источники в справке не показываем). */
export const stripCites = (t: string) => t.replace(/\s*\[\d+(?:\s*[,;–-]\s*\d+)*\]/g, '');

/** Текст с абзацами; сноски вырезаны (данные sources остаются в ответе и кэше, но не рендерятся). */
export function Rich({ text, class: cls }: { text: string | null | undefined; class?: string }) {
  if (!text) return null;
  const paras = stripCites(text).split(/\n{2,}/).map((p) => p.trim()).filter(Boolean);
  return <>{paras.map((p, i) => <p key={i} class={cls}>{p}</p>)}</>;
}

/** Подпись для показа: служебный латинский ключ («style», «then_now», «leftTitle») заголовком не показываем. */
export function label(t: string | null | undefined): string | null {
  const v = t?.trim();
  return !v || /^[a-z][A-Za-z0-9]*(?:_[A-Za-z0-9]+)*$/.test(v) ? null : v;
}

export function MarkTag({ mark }: { mark: Mark | null | undefined }) {
  if (mark === 'tradition') return <span class="mark tradition">{t('story.tradition')}</span>;
  if (mark === 'hypothesis') return <span class="mark hypothesis">{t('story.hypothesis')}</span>;
  return null;
}

export function credit(p: Photo): string {
  return [p.year ? String(p.year) : null, p.author, p.license].filter(Boolean).join(' · ');
}

export function PhotoView({ photo, class: cls = '', caption = true }: { photo: Photo; class?: string; caption?: boolean }) {
  const [broken, setBroken] = useState(false);
  if (broken) return null;
  const c = credit(photo);
  return (
    <figure class={`photo-fig ${cls}`}>
      <img src={photo.url} alt={photo.caption ?? ''} loading="lazy" onError={() => setBroken(true)} />
      {caption && (photo.caption || c) && (
        <figcaption>
          {photo.caption}
          {!photo.verified && <span class="mark hypothesis">{t('story.probably')}</span>}
          {c && <small> {photo.page ? <a href={photo.page} target="_blank" rel="noopener">{c}</a> : c}</small>}
        </figcaption>
      )}
    </figure>
  );
}

// ---------------- Часы работы ----------------

const DAYS: Weekday[] = ['sun', 'mon', 'tue', 'wed', 'thu', 'fri', 'sat'];
const ORDER: Weekday[] = ['mon', 'tue', 'wed', 'thu', 'fri', 'sat', 'sun'];
const mins = (t: string) => { const [h, m] = t.split(':').map(Number); return h * 60 + (m || 0); };

export interface OpenNow { state: 'open' | 'closed' | 'unknown'; text: string }

/** «Открыто сейчас» по week и времени телефона. */
export function openNow(h: Hours | null | undefined, now = new Date()): OpenNow {
  if (!h?.week) return { state: 'unknown', text: '' };
  const day = DAYS[now.getDay()];
  const prev = DAYS[(now.getDay() + 6) % 7];
  const tm = now.getHours() * 60 + now.getMinutes();
  // промежуток через полночь со вчера
  for (const r of h.week[prev] ?? []) if (mins(r.close) < mins(r.open) && tm < mins(r.close)) return { state: 'open', text: t('hours.open', { t: r.close }) };
  const today = h.week[day];
  if (today === null) return { state: 'unknown', text: t('hours.noData') };
  if (today.length === 0) return { state: 'closed', text: t('hours.dayOff') };
  for (const r of today) {
    const o = mins(r.open), c = mins(r.close);
    const open = c > o ? tm >= o && tm < c : tm >= o; // через полночь
    if (open) return { state: 'open', text: r.open === '00:00' && r.close === '24:00' ? t('hours.allDay') : t('hours.open', { t: r.close }) };
  }
  const next = today.find((r) => mins(r.open) > tm);
  return { state: 'closed', text: next ? t('hours.opensAt', { t: next.open }) : t('hours.closed') };
}

const fmtRanges = (r: TimeRange[] | null) => (r === null ? '—' : r.length === 0 ? t('hours.off') : r.map((x) => `${x.open}–${x.close}`).join(', '));

export function HoursView({ hours }: { hours: Hours }) {
  const now = openNow(hours);
  const today = DAYS[new Date().getDay()];
  return (
    <section class="hours">
      <h3 class="h3">{t('hours.title')}</h3>
      {now.state !== 'unknown' && <p class={`open-now ${now.state}`}>{now.text}</p>}
      {hours.week ? (
        <dl class="week">
          {ORDER.map((d) => (
            <div key={d} class={d === today ? 'today' : ''}><dt>{t(`day.${d}`)}</dt><dd>{fmtRanges(hours.week![d])}</dd></div>
          ))}
        </dl>
      ) : <p>{hours.text}</p>}
      {hours.exceptions.length > 0 && <p class="ink-2 small">{hours.exceptions.join('; ')}</p>}
      <p class="muted small">
        {hours.source === 'web' ? t('hours.web') : t('hours.osm')}
        {hours.checkedAt && t('hours.checked', { d: hours.checkedAt })}
        {hours.url && <> · <a href={hours.url} target="_blank" rel="noopener">{t('hours.source')}</a></>}
      </p>
    </section>
  );
}

export const stars = (level: number) => '★'.repeat(Math.max(1, Math.min(3, level)));
