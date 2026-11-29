// «Построить маршрут»: настройки рекомендаций (разовая правка профиля) → POST /routes/suggest → точки списком и на карте,
// отметки и оценка времени на фронте → POST /routes {include} → экран «Маршрут» (#/route/built).
// «Рядом с тобой» и Карта рекомендаций не дают — только здесь учитываются интересы.
import { signal } from '@preact/signals';
import { useEffect, useMemo, useRef, useState } from 'preact/hooks';
import type { LatLon, Place, Profile, Route, SchemaField, StartArea, SuggestPoint, SuggestResult } from '../api/types';
import { MAX_INCLUDE } from '../api/types';
import { api, errorText } from '../api/client';
import { distanceM, fmtDist, NOVGOROD } from '../lib/geo';
import { go, href, route } from '../lib/router';
import { share } from '../lib/share';
import { addRouteVisit, isRouteSaved, removeRoute, routeKey, routeTitle, saveRoute, savedRoutes } from '../state/library';
import { startWalk } from '../state/walk';
import { removeFromRouteSet, routeSet } from '../state/routeset';
import { ProfileField } from '../ui/ProfileField';
import { SaveButton } from '../ui/Actions';
import { toast } from '../ui/Toast';
import { loadNearby, nearby } from '../state/nearby';
import { LANG_EVENT, loadSchema, profile, saveProfile, schema, seen, withOverride } from '../state/profile';
import { rememberPlaces } from '../state/places';
import { Icon, type IconName } from '../ui/Icons';
import { Bubble, Ottis } from '../ui/Ottis';
import { PlaceMap, type MapPlace } from '../ui/PlaceMap';
import { fmtMin } from '../ui/ProfileField';
import { TopBar } from '../ui/TopBar';
import { kindIcon, kindLabel } from '../ui/kinds';
import { t } from '../i18n';

const FIELDS: (keyof Profile)[] = ['transport', 'interests', 'withChild', 'timeBudgetMinutes'];
/** Старт маршрута: моё место / точка на карте / найденное место / «предложи сам». */
interface Start { kind: 'me' | 'pin' | 'place' | 'auto'; at?: LatLon; label?: string }
// «назад» с готового маршрута возвращает к предложениям; любой другой вход начинается с настроек
let keepPlan = false;
/** Грубая скорость для оценки на фронте, м/мин (точное время даст /routes). Пешком — как на карте; авто — город с парковкой. */
const SPEED = { walk: 80, car: 300 } as const;
const DETOUR = 1.25;

interface Plan { prof: Profile; origin: LatLon; real: boolean; result: SuggestResult; picked: string[]; start?: Start }
export interface Built { route: Route; origin: LatLon; prof: Profile }
// состояние живёт между экранами подбора и маршрута (назад с маршрута — к тем же отметкам)
const plan = signal<Plan | null>(null);
const built = signal<Built | null>(null);
// подбор сделан на старом языке (причины, сообщение) — после смены языка начинаем заново
window.addEventListener(LANG_EVENT, () => { plan.value = null; });

const coords = (p: SuggestPoint) => (p.place.lat != null && p.place.lon != null ? { lat: p.place.lat, lon: p.place.lon } : null);

/** Порядок обхода ближайшим соседом и оценка: осмотр + дорога × 1,25 по скорости транспорта. */
function estimate(origin: LatLon, pts: SuggestPoint[], prof: Profile) {
  let cur = origin, road = 0;
  const left = pts.filter((p) => coords(p));
  const order: SuggestPoint[] = [];
  while (left.length) {
    left.sort((a, b) => distanceM(cur, coords(a)!) - distanceM(cur, coords(b)!));
    const p = left.shift()!;
    road += distanceM(cur, coords(p)!) * DETOUR;
    cur = coords(p)!;
    order.push(p);
  }
  const minutes = Math.round(road / SPEED[prof.transport] + pts.reduce((a, p) => a + p.visitMinutes, 0));
  return { order, minutes, meters: Math.round(road) };
}

// ---------------- Подбор ----------------

export function RoutePlan() {
  useEffect(() => { loadSchema(); loadNearby(); }, []);
  // всегда открываемся с настроек: прошлое предложение живёт только внутри одного захода (назад с готового маршрута)
  useState(() => { if (!keepPlan) plan.value = null; keepPlan = false; });
  const p = plan.value;
  const loc = nearby.value.located;
  const [patch, setPatch] = useState<Partial<Profile>>(() => (p ? diff(p.prof) : {}));
  const [remember, setRemember] = useState(false);
  const [open, setOpen] = useState(!p);
  const [busy, setBusy] = useState<'suggest' | 'route' | 'starts' | null>(null);
  const [err, setErr] = useState<{ text: string; retry: () => void } | null>(null);
  const [focus, setFocus] = useState<string | null>(null);
  const [start, setStart] = useState<Start>(() => p?.start ?? { kind: 'me' });
  const [starts, setStarts] = useState<StartArea[]>(p?.result.starts ?? []);
  const [chooser, setChooser] = useState(false);
  const listRef = useRef<HTMLOListElement>(null);
  const ctl = useRef<AbortController | null>(null);
  useEffect(() => () => ctl.current?.abort(), []);
  void routeSet.value;

  const cur = { ...profile.value, ...patch };
  const changed = Object.keys(patch).some((k) => JSON.stringify(patch[k as keyof Profile]) !== JSON.stringify(profile.value[k as keyof Profile]));
  const fields = (schema.value?.fields ?? []).filter((f) => FIELDS.includes(f.name)).sort((a, b) => FIELDS.indexOf(a.name) - FIELDS.indexOf(b.name));
  const field = (name: keyof Profile) => fields.find((f) => f.name === name);

  /** Откуда: явный выбор, иначе «моё место» (если геопозиции нет — центр Новгорода, и это названо). */
  const origin = (s: Start): LatLon => s.at ?? (loc?.real ? loc.at : NOVGOROD);
  const startLabel = (s: Start) => s.kind === 'me' ? (loc?.real ? t('route.fromMe') : t('route.fromCenter'))
    : s.kind === 'auto' ? t('route.fromAuto') : s.label ?? t('route.fromPin');

  const suggest = async (st: Start = start) => {
    if (remember && changed) saveProfile(patch);
    const prof = withOverride(patch);
    ctl.current?.abort();
    const c = (ctl.current = new AbortController());
    setErr(null); setStarts([]);
    try {
      if (!loc) await loadNearby();
      const at = origin(st);
      const must = routeSet.value;
      if (st.kind === 'auto') {
        setBusy('starts');
        const list = await api.routesStarts({ origin: at, profile: prof, seen: seen.value }, c.signal);
        if (c.signal.aborted) return;
        setStarts(list); setOpen(true);
        if (!list.length) setErr({ text: t('route.noStarts'), retry: () => suggest(st) });
        return;
      }
      setBusy('suggest');
      const result = await api.routesSuggest({ origin: at, profile: prof, seen: seen.value, mustInclude: must.map((x) => x.id) }, c.signal);
      // точки с карты — всегда в предложении и отмечены (бэкенд Б2 делает это сам; здесь — страховка)
      const have = new Set(result.points.map((x) => x.place.id));
      const extra: SuggestPoint[] = must.filter((x) => !have.has(x.id) && x.lat != null).map((x) => ({ place: x, level: 2, reason: '', see: '', visitMinutes: 10, preselected: true, required: true }));
      const merged: SuggestResult = { ...result, points: [...extra, ...result.points] };
      rememberPlaces(merged.points.map((x) => x.place));
      plan.value = { prof, origin: at, real: !!loc?.real, result: merged, start: st,
        picked: merged.points.filter((x) => x.preselected || must.some((m) => m.id === x.place.id)).map((x) => x.place.id).slice(0, MAX_INCLUDE) };
      // пусто рядом — районы, откуда начать: из ответа или отдельным запросом
      if (!merged.points.length) {
        let list = result.starts ?? [];
        if (!list.length) { try { list = await api.routesStarts({ origin: at, profile: prof, seen: seen.value }, c.signal); } catch { /* необязательно */ } }
        if (!c.signal.aborted) setStarts(list);
      }
      setOpen(false); setFocus(null);
    } catch (e) {
      if (!c.signal.aborted) setErr({ text: errorText(e), retry: () => suggest(st) });
    } finally { if (!c.signal.aborted) setBusy(null); }
  };
  const chooseStart = (st: Start) => { setStart(st); setChooser(false); if (st.kind === 'auto') suggest(st); };
  const startFrom = (a: StartArea) => { const st: Start = { kind: 'place', at: a.center, label: a.title }; setStart(st); suggest(st); };

  const picked = useMemo(() => (p ? p.result.points.filter((x) => p.picked.includes(x.place.id)) : []), [p]);
  const est = useMemo(() => {
    if (!p) return null;
    const e = estimate(p.origin, picked, p.prof);
    // набор не менялся — берём итог сервера (счётчик до пересчёта на клиенте)
    const srvE = p.result.estimate;
    const same = srvE && picked.length === p.result.points.filter((x) => x.preselected).length && picked.every((x) => x.preselected);
    return same ? { ...e, minutes: srvE!.totalMinutes } : e;
  }, [p, picked]);

  const toggle = (id: string) => {
    if (!p) return;
    const on = p.picked.includes(id);
    if (!on && p.picked.length >= MAX_INCLUDE) return;
    if (on && p.result.points.find((x) => x.place.id === id)?.required) removeFromRouteSet(id); // точку пользователя молча не снимаем
    plan.value = { ...p, picked: on ? p.picked.filter((x) => x !== id) : [...p.picked, id] };
  };

  const build = async () => {
    if (!p || !est || !picked.length) return;
    const c = (ctl.current = new AbortController());
    setBusy('route'); setErr(null);
    try {
      const r = await api.routes({ origin: p.origin, profile: p.prof, seen: seen.value, include: est.order.map((x) => x.place.id) }, c.signal);
      built.value = { route: r, origin: p.origin, prof: p.prof };
      addRouteVisit(built.value);
      keepPlan = true; // «назад» с маршрута вернёт к этим предложениям
      go('/route/built');
    } catch (e) {
      if (!c.signal.aborted) setErr({ text: errorText(e), retry: build });
    } finally { if (!c.signal.aborted) setBusy(null); }
  };

  // карта: отмеченные — номер в порядке обхода, остальные — просто булавка
  const mapPlaces: MapPlace[] = useMemo(() => {
    if (!p) return [];
    return p.result.points.filter((x) => coords(x)).map((x) => {
      const k = est?.order.findIndex((o) => o.place.id === x.place.id) ?? -1;
      return { id: x.place.id, kind: x.place.kind, lat: x.place.lat!, lon: x.place.lon!, name: x.place.name, badge: k >= 0 ? String(k + 1) : null };
    });
  }, [p, est]);
  const line = useMemo(() => (p && est && est.order.length ? [[p.origin.lat, p.origin.lon], ...est.order.map((o) => [o.place.lat!, o.place.lon!])] as [number, number][] : null), [p, est]);

  const onMarker = (id: string) => {
    setFocus(id);
    listRef.current?.querySelector(`[data-id="${CSS.escape(id)}"]`)?.scrollIntoView({ behavior: 'smooth', block: 'center' });
  };

  const opts = (name: keyof Profile) => { const f = field(name); return f && 'options' in f ? f.options : []; };
  // реплика Оттиса — не длиннее двух строк; длинное сообщение сервера идёт обычным текстом
  const srv = p?.result.message ?? null;
  const longMsg = !!srv && (srv.length > 70 || srv.includes(','));
  const say = busy === 'starts' ? t('route.sayStarts') : busy ? t('route.building')
    : err ? t('route.sayErr')
    : !p ? (starts.length ? t('route.sayEmpty') : cur.interests.length ? t('route.sayPicked') : t('route.sayAsk'))
    : p.result.points.length === 0 ? t('route.sayEmpty')
    : srv && !longMsg ? srv : t('route.sayResult');

  const step2 = !!p && !open && p.result.points.length > 0;

  return (
    <main class="screen route">
      <TopBar title={t('route.buildTitle')} flat />
      <p class="step-label">{step2 ? t('route.step2') : t('route.step1')}</p>

      <div class="route-ottis">
        <Ottis mode={busy ? 'busy' : 'bob'} width={64} />
        <Bubble tail="side" class="route-bubble clamp2">{say}</Bubble>
      </div>
      {longMsg && p && <p class="ink-2 small route-msg">{srv}</p>}
      {busy && busy !== 'starts' && <p class="wait-note" role="status"><i class="map-spin inline" />{busy === 'suggest' ? t('route.waitSuggest') : t('route.waitBuild')}</p>}

      {(!p || open || p.result.points.length === 0) ? (
        <section class="plan">
          {!schema.value ? <p class="muted">{t('common.loadingSettings')}</p> : (
            <>
              <button type="button" class="from-row" onClick={() => setChooser(true)} aria-haspopup="dialog">
                <Icon name="loc" /><span><small>{t('route.from')}</small><b>{startLabel(start)}</b></span><Icon name="chev" class="chev" />
              </button>
              <MustList />
              <Seg label={t('route.transport')} options={opts('transport')} value={cur.transport}
                icon={(v) => (v === 'car' ? 'car' : 'walk')} onChange={(v) => setPatch((x) => ({ ...x, transport: v as Profile['transport'] }))} />
              {(['interests', 'withChild'] as const).map((n) => {
                const f = field(n);
                return f ? <ProfileField key={n} f={f} value={cur[n]} onChange={(v) => setPatch((x) => ({ ...x, [n]: v }))} /> : null;
              })}
              <TimeField f={field('timeBudgetMinutes')} value={cur.timeBudgetMinutes}
                onChange={(v) => setPatch((x) => ({ ...x, timeBudgetMinutes: v }))} />
              {err && !busy && <p class="plan-err">{err.text}</p>}
              <label class={`tune-remember quiet${changed ? '' : ' off'}`}>
                <input type="checkbox" checked={remember} disabled={!changed} onChange={(e) => setRemember(e.currentTarget.checked)} />
                {t('common.rememberAll')}
              </label>
              <button class="btn" disabled={!!busy} onClick={() => (err && !busy ? err.retry() : suggest())}>
                <span>{busy ? t('route.building') : p ? t('route.again') : t('route.suggest')}</span><Icon name="arrow" />
              </button>
              {starts.length > 0 && (
                <section class="starts" aria-label={t('route.startsTitle')}>
                  <h2 class="h3">{t('route.startsTitle')}</h2>
                  {starts.map((a) => (
                    <article key={a.title} class="start-card">
                      <div>
                        <b>{a.title}</b>
                        <small>{t('route.startInfo', { n: a.count, walk: a.walkMinutes != null ? fmtMin(a.walkMinutes) : '—', car: a.carMinutes != null ? fmtMin(a.carMinutes) : '—' })}</small>
                        {a.examples.length > 0 && <small class="muted">{a.examples.slice(0, 3).map((x) => x.name).join(', ')}</small>}
                      </div>
                      <button class="btn sm" disabled={!!busy} onClick={() => startFrom(a)}><span>{t('route.startHere')}</span></button>
                    </article>
                  ))}
                </section>
              )}
            </>
          )}
        </section>
      ) : (
        <button class="route-sum" onClick={() => setOpen(true)} aria-expanded="false">
          <Icon name="sliders" />
          <span>{summary(fields, p.prof, startLabel(p.start ?? start))}</span>
          <small>{t('route.change')}</small>
        </button>
      )}
      {step2 && err && !busy && <button class="btn ghost" onClick={err.retry}><span>{t('common.retry')}</span></button>}

      {busy === 'suggest' && !p && <div class="route-skel" aria-busy="true"><i /><i /><i /></div>}

      {step2 && p && (
        <>
          <PlaceMap class="route-map" interactive places={mapPlaces} me={null} fitTo={[[p.origin.lat, p.origin.lon], ...mapPlaces.map((m) => [m.lat, m.lon] as [number, number])]}
            line={line} lineDashed selectedId={focus} onSelect={onMarker} />
          <ol class="pick-list" ref={listRef}>
            {p.result.points.map((x) => {
              const on = p.picked.includes(x.place.id);
              return (
                <li key={x.place.id} data-id={x.place.id} class={`pick${on ? ' on' : ''}${focus === x.place.id ? ' focus' : ''}`}>
                  <button class="pick-main" onClick={() => toggle(x.place.id)} aria-pressed={on} disabled={!on && p.picked.length >= MAX_INCLUDE}>
                    <span class="thumb">{x.place.photo ? <img src={x.place.photo} alt="" loading="lazy" /> : <Icon name={kindIcon(x.place.kind)} />}</span>
                    <span class="pick-txt">
                      <b>{x.place.name}</b>
                      <small class="pick-meta"><span class={`tier t${x.level}`}>{t(`route.tier${x.level}`)}</span> · {t('route.visit', { t: fmtMin(x.visitMinutes) })}</small>
                      {x.reason && <small class="pick-why">{x.reason}</small>}
                    </span>
                    <span class="pick-box" aria-hidden="true">{on && <Icon name="check" />}</span>
                  </button>
                  <div class="pick-foot">
                    <a class="pick-more" href={href(`/place/${encodeURIComponent(x.place.id)}`)} aria-label={t('common.placeStory', { name: x.place.name })}>{t('route.more', { kind: kindLabel(x.place.kind) })}</a>
                    <SaveButton place={x.place} />
                  </div>
                </li>
              );
            })}
          </ol>
          {p.result.warnings.length > 0 && <p class="muted small">{p.result.warnings.join(' ')}</p>}

          <footer class="route-foot">
            <p>
              <b>≈ {est ? fmtMin(est.minutes) : '—'} · {t('common.points', { n: picked.length })}</b>
              {est && est.minutes > p.prof.timeBudgetMinutes * 1.15 && <small class="warn">{t('route.longer', { t: fmtMin(p.prof.timeBudgetMinutes) })}</small>}
              {p.picked.length >= MAX_INCLUDE && <small class="warn">{t('route.maxPoints', { n: MAX_INCLUDE })}</small>}
            </p>
            <button class="btn" disabled={!picked.length || !!busy} onClick={build}><span>{t('route.build')}</span><Icon name="arrow" /></button>
          </footer>
        </>
      )}

      {chooser && <StartSheet me={loc?.real ? loc.at : null} cur={start} onPick={chooseStart} onClose={() => setChooser(false)} />}
    </main>
  );
}

/** Точки, добавленные с карты («В маршрут»): обязательные, со счётчиком и возможностью убрать. */
function MustList() {
  const list = routeSet.value;
  if (!list.length) return null;
  return (
    <fieldset class="field must">
      <legend class="h3">{t('route.mustTitle', { n: list.length })}</legend>
      <div class="chips">
        {list.map((x) => (
          <button key={x.id} type="button" class="chip on" onClick={() => removeFromRouteSet(x.id)} aria-label={t('route.mustRemove', { name: x.name })}>
            {x.name}<Icon name="close" />
          </button>
        ))}
      </div>
    </fieldset>
  );
}

/** Выбор старта: моё место / точка на карте / поиск места / «предложи сам». */
function StartSheet({ me, cur, onPick, onClose }: { me: LatLon | null; cur: Start; onPick: (s: Start) => void; onClose: () => void }) {
  const [mode, setMode] = useState<'list' | 'pin' | 'search'>('list');
  const [pin, setPin] = useState<LatLon | null>(cur.kind === 'pin' ? cur.at ?? null : null);
  const [q, setQ] = useState('');
  const [found, setFound] = useState<Place[]>([]);
  const [busy, setBusy] = useState(false);
  useEffect(() => {
    if (mode !== 'search' || q.trim().length < 2) { setFound([]); return; }
    const c = new AbortController();
    const h = setTimeout(async () => {
      setBusy(true);
      try { setFound((await api.objects({ query: q.trim(), limit: 8 }, c.signal)).objects.filter((x) => x.lat != null)); } catch { /* тихо */ }
      if (!c.signal.aborted) setBusy(false);
    }, 300);
    return () => { c.abort(); clearTimeout(h); };
  }, [q, mode]);
  const pickCls = (k: Start['kind']) => `from-opt${cur.kind === k ? ' on' : ''}`;
  return (
    <div class="tune-backdrop" onClick={(e) => { if (e.target === e.currentTarget) onClose(); }}>
      <section class="tune" role="dialog" aria-modal="true" aria-label={t('route.from')}>
        <span class="tune-grip" aria-hidden="true" />
        <header class="tune-head">
          <h2 class="h2"><Icon name="loc" /> {t('route.from')}</h2>
          <button class="ib" aria-label={t('common.close')} onClick={onClose}><Icon name="close" /></button>
        </header>
        {mode === 'list' && (
          <div class="from-list">
            <button class={pickCls('me')} onClick={() => onPick({ kind: 'me' })}>
              <Icon name="loc" /><span><b>{me ? t('route.fromMe') : t('route.fromCenter')}</b>{!me && <small>{t('route.noGeoHint')}</small>}</span>
            </button>
            <button class={pickCls('pin')} onClick={() => setMode('pin')}><Icon name="flag" /><span><b>{t('route.fromPin')}</b></span></button>
            <button class={pickCls('place')} onClick={() => setMode('search')}><Icon name="search" /><span><b>{t('route.fromSearch')}</b></span></button>
            <button class={pickCls('auto')} onClick={() => onPick({ kind: 'auto' })}><Icon name="route" /><span><b>{t('route.fromAuto')}</b><small>{t('route.fromAutoHint')}</small></span></button>
          </div>
        )}
        {mode === 'pin' && (
          <>
            <p class="ink-2 small">{t('route.pinHint')}</p>
            <PlaceMap class="pin-map" interactive autoFit={false} initial={{ ...(pin ?? me ?? NOVGOROD), zoom: 14 }} places={[]} me={me} pin={pin} onMapClick={setPin} />
            <div class="from-acts">
              <button class="btn ghost" onClick={() => setMode('list')}><span>{t('common.back')}</span></button>
              <button class="btn" disabled={!pin} onClick={() => pin && onPick({ kind: 'pin', at: pin, label: t('route.fromPin') })}><span>{t('route.use')}</span></button>
            </div>
          </>
        )}
        {mode === 'search' && (
          <>
            <form class="search" onSubmit={(e) => e.preventDefault()}>
              <Icon name="search" />
              <input type="search" autofocus placeholder={t('route.fromSearchPh')} value={q} onInput={(e) => setQ(e.currentTarget.value)} aria-label={t('route.fromSearch')} />
            </form>
            <ul class="result-list">
              {found.map((x) => (
                <li key={x.id}><button class="from-opt" onClick={() => onPick({ kind: 'place', at: { lat: x.lat!, lon: x.lon! }, label: x.name })}>
                  <Icon name={kindIcon(x.kind)} /><span><b>{x.name}</b><small>{kindLabel(x.kind)}</small></span>
                </button></li>
              ))}
            </ul>
            {busy && <p class="muted small">{t('common.loadingSettings')}</p>}
            <button class="btn ghost" onClick={() => setMode('list')}><span>{t('common.back')}</span></button>
          </>
        )}
      </section>
    </div>
  );
}

/** Длительность: «До 1 ч | 1–3 ч | 3+ ч» → 60/120/240; «Точнее» — ссылка, открывает ползунок. */
function TimeField({ f, value, onChange }: { f: SchemaField | undefined; value: number; onChange: (v: number) => void }) {
  const PRE = [{ v: 60, t: t('route.d1') }, { v: 120, t: t('route.d2') }, { v: 240, t: t('route.d3') }];
  const [exact, setExact] = useState(!PRE.some((x) => x.v === value));
  const min = f?.type === 'integer' ? f.min : 15, max = f?.type === 'integer' ? f.max : 600;
  return (
    <fieldset class="field">
      <legend class="h3">{t('route.duration')}</legend>
      <div class="seg3" role="radiogroup">
        {PRE.map((x) => <button key={x.v} type="button" role="radio" aria-checked={!exact && value === x.v} onClick={() => { setExact(false); onChange(x.v); }}>{x.t}</button>)}
      </div>
      <button type="button" class="link-sm" onClick={() => setExact(!exact)}>{exact ? t('route.exactV', { t: fmtMin(value) }) : t('route.exact')}</button>
      {exact && <input class="range" type="range" min={min} max={max} step={15} value={value} aria-label={f?.label ?? t('route.time')} onInput={(e) => onChange(Number(e.currentTarget.value))} />}
    </fieldset>
  );
}

/** Сегментированный переключатель на всю ширину с иконками (транспорт). */
function Seg({ label, options, value, icon, onChange }: { label: string; options: { value: string; label: string }[]; value: string; icon: (v: string) => IconName; onChange: (v: string) => void }) {
  return (
    <div class="seg-full" role="radiogroup" aria-label={label}>
      {options.map((o) => (
        <button key={o.value} type="button" role="radio" aria-checked={value === o.value} onClick={() => onChange(o.value)}><Icon name={icon(o.value)} />{o.label}</button>
      ))}
    </div>
  );
}

function diff(p: Profile): Partial<Profile> {
  const out: Partial<Profile> = {};
  for (const k of FIELDS) if (JSON.stringify(p[k]) !== JSON.stringify(profile.value[k])) (out as Record<string, unknown>)[k] = p[k];
  return out;
}

function summary(fields: SchemaField[], p: Profile, from: string): string {
  const lab = (name: keyof Profile, v: string) => {
    const f = fields.find((x) => x.name === name);
    return f && 'options' in f ? f.options.find((o) => o.value === v)?.label ?? v : v;
  };
  return [from, lab('transport', p.transport), p.interests.map((i) => lab('interests', i)).join(', ') || t('route.anything'), fmtMin(p.timeBudgetMinutes)].join(' · ');
}


// ---------------- Готовый маршрут ----------------

/** Открыть готовый маршрут без нового запроса (из «Сохранённого» и «Моих маршрутов»). */
export function openBuilt(b: Built): void { built.value = b; go('/route/built'); }

/** Ссылка «Поделиться»: #/route/built?o=lat,lon&t=walk&ids=a,b,c — получатель строит маршрут по тем же точкам. */
export const routeShareHash = (b: Built) => href('/route/built', {
  o: `${b.origin.lat.toFixed(5)},${b.origin.lon.toFixed(5)}`, t: b.prof.transport,
  ids: b.route.stops.map((s) => s.points[0]?.place.id).filter(Boolean).join(','),
});

const idsOf = (q: URLSearchParams) => (q.get('ids') ?? '').split(',').filter(Boolean).slice(0, MAX_INCLUDE);

export function RouteBuilt() {
  const b = built.value;
  const q = route.value.query;
  const ids = idsOf(q);
  const want = ids.join('|');
  const [err, setErr] = useState<string | null>(null);
  const [attempt, setAttempt] = useState(0);
  void savedRoutes.value;

  // открыли по ссылке: строим по тем же точкам (если такой маршрут уже есть — показываем его)
  useEffect(() => {
    if (!want) { if (!b) go('/route', undefined, true); return; }
    if (b && routeKey(b.route) === want) return;
    const [lat, lon] = (q.get('o') ?? '').split(',').map(Number);
    const origin = Number.isFinite(lat) && Number.isFinite(lon) ? { lat, lon } : NOVGOROD;
    const prof = withOverride({ transport: q.get('t') === 'car' ? 'car' : 'walk' });
    const c = new AbortController();
    setErr(null);
    api.routes({ origin, profile: prof, seen: seen.value, include: ids }, c.signal)
      .then((r) => { rememberPlaces(r.stops.flatMap((s) => s.points.map((x) => x.place))); built.value = { route: r, origin, prof }; addRouteVisit(built.value); })
      .catch((e) => { if (!c.signal.aborted) setErr(errorText(e)); });
    return () => c.abort();
  }, [want, attempt]);

  if (!b && !want) return null;
  if (!b || (want && routeKey(b.route) !== want)) {
    return (
      <main class="screen route">
        <TopBar title={t('route.title')} flat />
        <div class="state">
          <Bubble delay={0}>{err ?? t('route.byLink')}</Bubble>
          <Ottis mode={err ? 'still' : 'busy'} width={84} />
          {err && <button class="btn ghost" onClick={() => setAttempt((n) => n + 1)}><span>{t('common.retry')}</span></button>}
        </div>
      </main>
    );
  }

  const r = b.route;
  const stops = r.stops.filter((s) => s.points[0]?.place.lat != null && s.points[0]?.place.lon != null);
  const mapPlaces: MapPlace[] = stops.map((s) => {
    const pl = s.points[0].place;
    return { id: pl.id, kind: pl.kind, lat: pl.lat!, lon: pl.lon!, name: s.name, badge: String(s.order) };
  });
  const dashed = !r.geometry || r.geometry.length < 2;
  const line: [number, number][] = dashed ? [[b.origin.lat, b.origin.lon], ...mapPlaces.map((m) => [m.lat, m.lon] as [number, number])] : r.geometry!;
  const stopPlaces = (s: Route['stops'][number]) => s.places ?? s.points;
  const nObjects = r.stops.reduce((a, s) => a + Math.max(1, stopPlaces(s).length), 0);
  // итоги берём у сервера (дорога = Σ ноги + Σ внутри остановок + возврат; всего = дорога + осмотр); без них — по ногам
  const legsKnown = r.stops.every((s) => s.legMinutes != null);
  const roadMin = r.walkMinutes ?? (legsKnown ? r.stops.reduce((a, s) => a + (s.legMinutes ?? 0), 0) : null);
  const visitMin = r.visitMinutes ?? r.stops.reduce((a, s) => a + s.visitMinutes, 0);
  const totalMin = r.totalMinutes ?? (roadMin != null ? roadMin + visitMin : null);
  const totalLine = roadMin != null && totalMin != null ? t('route.total', { t: fmtMin(totalMin), road: fmtMin(roadMin), visit: fmtMin(visitMin) })
    : totalMin != null ? `≈ ${fmtMin(totalMin)}` : '?';
  const how = b.prof.transport === 'car' ? t('common.byCar') : t('common.walking');
  const open = (id: string) => go(`/place/${encodeURIComponent(id)}`);
  const saved = isRouteSaved(r);
  const doSave = () => {
    if (saved) {
      const rec = savedRoutes.value.find((x) => routeKey(x.route) === routeKey(r));
      if (rec) removeRoute(rec.id);
      toast(t('common.unsaved'));
    } else { saveRoute({ route: r, origin: b.origin, prof: b.prof }); toast(t('route.savedToast')); }
  };

  return (
    <main class="screen route">
      <TopBar title={t('route.title')} flat right={
        <span class="bar-actions">
          <button class="ib" aria-label={t('common.share')} onClick={() => share(t('route.shareTitle', { t: routeTitle(r) }), routeShareHash(b))}><Icon name="share" /></button>
          <button class={`ib save${saved ? ' on' : ''}`} aria-pressed={saved} aria-label={saved ? t('common.unsave') : t('route.saveRoute')} onClick={doSave}><Icon name={saved ? 'bookmarkOn' : 'bookmark'} /></button>
        </span>
      } />
      <PlaceMap class="route-map big" interactive places={mapPlaces} me={b.origin} fitTo={line} line={line} lineDashed={dashed}
        onSelect={open} fitNearest={mapPlaces.length} />
      <h2 class="route-title">{distanceM(b.origin, NOVGOROD) < 2500 ? t('route.center') : t('route.yours')}</h2>
      <div class="route-metrics">
        <span><Icon name="building" />{t('common.stops', { n: r.stops.length })} · {t('common.places', { n: nObjects })}</span>
        <span><Icon name="clock" />{totalLine}</span>
        {r.totalMeters != null && <span><Icon name="loc" />{fmtDist(r.totalMeters)}</span>}
        <span><Icon name={b.prof.transport === 'car' ? 'car' : 'walk'} />{b.prof.transport === 'car' ? t('common.car') : t('common.walking')}</span>
      </div>
      {dashed && <p class="muted small">{t('route.dashed')}</p>}

      <ol class="rlist">
        {r.stops.map((s) => {
          const pl = s.points[0]?.place;
          return (
            <li key={s.order}>
              <button class="rrow" onClick={() => pl && open(pl.id)} disabled={!pl}>
                <span class="stop-n">{s.order}</span>
                <span class="pick-txt">
                  <b>{s.name}</b>
                  <small class="pick-meta">
                    {s.legMinutes != null ? `≈ ${fmtMin(s.legMinutes)} ${how}` : t('route.noRoad')}{s.legMeters != null ? ` · ${fmtDist(s.legMeters)}` : ''}
                    {t('route.visitRow', { t: fmtMin(s.visitMinutes) })}
                  </small>
                  {stopPlaces(s).length > 1 && <ul class="stop-places" aria-label={t('route.inStop')}>{stopPlaces(s).map((x, k) => <li key={x.place.id}>{x.place.name}{k > 0 && x.walkMinutes != null ? <small> · {fmtMin(x.walkMinutes)}{x.walkMeters != null ? `, ${fmtDist(x.walkMeters)}` : ''}</small> : null}</li>)}</ul>}
                </span>
                <span class="rthumb">{pl?.photo ? <img src={pl.photo} alt="" loading="lazy" /> : <Icon name={kindIcon(pl?.kind ?? 'place')} />}</span>
              </button>
            </li>
          );
        })}
      </ol>
      {r.message && <p class="ink-2 small">{r.message}</p>}
      {r.warnings.length > 0 && <p class="muted small">{r.warnings.join(' ')}</p>}

      <footer class="route-foot">
        <button class="btn play" disabled={!stops.length} onClick={() => { startWalk(b); go('/walk'); }}><svg viewBox="0 0 24 24" aria-hidden="true"><path d="M7 4.5v15l12-7.5z" fill="currentColor" /></svg><span>{t('route.start')}</span></button>
      </footer>
    </main>
  );
}
