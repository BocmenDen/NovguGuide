// #/place/<id> — справка об объекте: шторка «Под тебя» → стрим /story?stream=true → вкладки.
// Блоки появляются по ходу (замена по id), Оттис показывает настоящие этапы из progress.
import { useEffect, useMemo, useRef, useState } from 'preact/hooks';
import type { MapPoint, Photo, Profile, ProgressStage, Story } from '../api/types';
import { errorText } from '../api/client';
import { applyStoryEvent, emptyDraft, type StoryDraft } from '../api/story';
import { share } from '../lib/share';
import { addDiscovery, addPlaceVisit, cachedStory, fmtWhen, isSaved, knownPlace, placeFromObject, type CachedStory } from '../state/library';
import { storyJob, watchStory } from '../state/stories';
import { SaveButton } from '../ui/Actions';
import { go, href, route, back } from '../lib/router';
import { distanceM } from '../lib/geo';
import { nearby } from '../state/nearby';
import { placeById, rememberPlaces } from '../state/places';
import { markSeen, profile } from '../state/profile';
import { walk } from '../state/walk';
import { Icon } from '../ui/Icons';
import { Bubble, Ottis } from '../ui/Ottis';
import { TuneSheet } from '../ui/TuneSheet';
import { BlockView } from '../story/BlockView';
import { HoursView, MarkTag, PhotoView, Rich } from '../story/bits';
import { NextMap, ProgressHero, ProgressInline, StoryHeader } from '../story/parts';
import { lang, t } from '../i18n';

const TUNE_FIELDS: (keyof Profile)[] = ['style', 'depth', 'withChild', 'interests'];

interface Run { draft: StoryDraft; essence: string | null; cover: Photo | null; texts: Partial<Record<ProgressStage, string>> }
const emptyRun = (): Run => ({ draft: emptyDraft(), essence: null, cover: null, texts: {} });

/** Готовая справка из кэша → состояние экрана (как будто стрим уже дошёл до done). */
const runOf = (c: CachedStory): Run => ({
  draft: { object: c.story.object, blocks: c.story.blocks, map: c.story.map, story: c.story, progress: null, done: true },
  essence: c.essence, cover: c.cover, texts: {},
});

export function StoryScreen() {
  const id = route.value.parts[1] ?? '';
  return <StoryFor key={id} id={id} />;
}

function StoryFor({ id }: { id: string }) {
  const place = placeById(id) ?? knownPlace(id);
  // сохранённая/кэшированная справка открывается сразу; идущая в фоне (прогулка) — подхватывается
  const [init] = useState(() => ({ cached: cachedStory(id), job: storyJob(id), auto: route.value.query.get('auto') === '1' ? walk.value?.prof ?? profile.value : null }));
  const [prof, setProf] = useState<Profile | null>(init.cached?.prof ?? init.job?.prof ?? init.auto ?? null);
  const [tuning, setTuning] = useState(!init.cached && !init.job && !init.auto);
  const [useCache, setUseCache] = useState(!!init.cached);
  const [cacheAt, setCacheAt] = useState<string | null>(null);
  const [run, setRun] = useState<Run>(emptyRun);
  const [err, setErr] = useState<{ code: string; text: string } | null>(null);
  const [attempt, setAttempt] = useState(0);
  const [tab, setTab] = useState('overview');
  const fresh = useRef(false);

  useEffect(() => { if (place) addPlaceVisit(place); }, []);

  const finished = (story: Story, cover: Photo | null) => {
    markSeen([story.object.id], story.facts.map((f) => f.id));
    addDiscovery(place ?? placeFromObject({ ...story.object, id }, { photo: cover?.url ?? null }));
  };

  // кэш или стрим (через общее «задание» генерации — см. state/stories)
  useEffect(() => {
    if (!prof) return;
    if (useCache) {
      const c = cachedStory(id);
      if (c) { setRun(runOf(c)); setCacheAt(c.at); setErr(null); finished(c.story, c.cover); return; }
    }
    setCacheAt(null);
    let cur = emptyRun();
    setRun(cur); setErr(null);
    const off = watchStory(id, prof, (e) => {
      const next: Run = { ...cur, draft: applyStoryEvent(cur.draft, e) };
      if (e.type === 'progress') next.texts = { ...cur.texts, [e.stage]: e.text };
      if (e.type === 'object') {
        next.essence = e.essence ?? e.object.essence ?? cur.essence;
        next.cover = e.cover ?? e.object.cover ?? cur.cover;
        markSeen([e.object.id]);
        if (!place) addPlaceVisit(placeFromObject({ ...e.object, id }, { photo: next.cover?.url ?? null }));
      }
      if (e.type === 'done') {
        next.essence = e.story.essence ?? next.essence;
        next.cover = e.story.cover ?? next.cover;
        rememberPlaces(e.story.map?.points.map((p) => p.place) ?? []);
        finished(e.story, next.cover);
      }
      cur = next;
      setRun(next);
    }, (e) => {
      if (e && e.code !== 'aborted') setErr({ code: e.code, text: errorText(e) });
    }, fresh.current);
    fresh.current = false;
    return off;
  }, [prof, attempt, useCache]);

  const d = run.draft;
  const story: Story | null = d.story;
  const at = nearby.value.located?.at;
  const lat = d.object?.lat ?? place?.lat, lon = d.object?.lon ?? place?.lon;
  const meters = at && lat != null && lon != null ? distanceM(at, { lat, lon }) : null;
  const started = d.object !== null || d.blocks.length > 0;
  const generating = !!prof && !d.done && !err;

  // вкладки из ответа
  const tabs = useMemo(() => {
    const list = [{ id: 'overview', label: t('story.overview') }];
    const interests = [...new Set(d.blocks.map((b) => b.forYou).filter(Boolean) as string[])];
    interests.forEach((l) => list.push({ id: `fy:${l}`, label: l }));
    if (story?.timeline.length) list.push({ id: 'timeline', label: t('story.timeline') });
    if (story?.gallery.length) list.push({ id: 'photos', label: t('story.photos') });
    return list;
  }, [d.blocks, story, lang.value]);
  const blocks = tab.startsWith('fy:') ? d.blocks.filter((b) => b.forYou === tab.slice(3)) : d.blocks;

  const pageRef = useRef<HTMLElement>(null);
  const savePlace = place ?? (d.object ? placeFromObject({ ...d.object, id }, { photo: run.cover?.url ?? null }) : null);
  const openNext = (p: MapPoint) => { rememberPlaces([p.place]); go(`/place/${encodeURIComponent(p.place.id)}`); };

  return (
    <>
      <main class="screen story" ref={pageRef}>
        <header class="bar flat">
          <button class="ib" aria-label={t('common.back')} onClick={() => back()}><Icon name="back" /></button>
          <h1>{t('story.title')}</h1>
          <span class="bar-actions">
            <button class="ib" aria-label={t('common.share')} onClick={() => share(`${savePlace?.name ?? t('story.title')} — ${t('app.title').split(' — ')[0]}`, href(`/place/${encodeURIComponent(id)}`))}><Icon name="share" /></button>
            <SaveButton place={savePlace} />
            <button class="ib" aria-label={t('story.tune')} onClick={() => setTuning(true)} disabled={tuning}><Icon name="sliders" /></button>
          </span>
        </header>

        {cacheAt && !generating && (
          <p class="cache-note">
            <span>{savePlace && isSaved(savePlace.id) ? t('story.savedStory') : t('story.readyStory')} · {fmtWhen(cacheAt)}</span>
            <button type="button" onClick={() => { fresh.current = true; setUseCache(false); setAttempt((n) => n + 1); }}><Icon name="refresh" />{t('story.refresh')}</button>
          </p>
        )}

        {(!prof || started) && (
          <StoryHeader object={d.object} place={place} essence={run.essence} cover={run.cover} meters={meters} compact={generating && d.blocks.length === 0} />
        )}

        {/* до первого блока — большой Оттис с этапами (шапка из object уже над ним); дальше — компактная полоска */}
        {generating && d.blocks.length === 0 && <ProgressHero p={d.progress} name={started ? null : place?.name ?? null} texts={run.texts} />}
        {generating && d.blocks.length > 0 && d.progress && <ProgressInline p={d.progress} />}

        {err && (
          <div class="state story-error">
            <Bubble delay={0}>{started ? t('story.partial', { err: err.text }) : err.text}</Bubble>
            <Ottis mode="still" width={84} />
            {err.code !== 'provider_not_configured' && <button class="btn" onClick={() => setAttempt((n) => n + 1)}><span>{t('common.retry')}</span><Icon name="arrow" /></button>}
          </div>
        )}

        {started && (
          <>
            {tabs.length > 1 && (
              <nav class="tabs" role="tablist">
                {tabs.map((x) => <button key={x.id} role="tab" aria-selected={tab === x.id} onClick={() => setTab(x.id)}>{x.label}</button>)}
              </nav>
            )}

            {(tab === 'overview' || tab.startsWith('fy:')) && (
              <>
                {blocks.map((b) => <BlockView key={b.id} block={b} />)}
                {generating && d.blocks.length > 0 && <div class="block skeleton" aria-busy="true"><i /><i /><i /></div>}
                {tab === 'overview' && story && story.facts.length > 0 && (
                  <section class="facts">
                    <h2 class="h2">{t('story.facts')}</h2>
                    <ul>{story.facts.map((f) => <li key={f.id}><Rich text={f.text} /><MarkTag mark={f.mark} /></li>)}</ul>
                  </section>
                )}
              </>
            )}

            {tab === 'timeline' && story && (
              <ol class="f-timeline big">
                {story.timeline.map((x, k) => (
                  <li key={k}><time>{x.date}</time><div><Rich text={x.text} /><MarkTag mark={x.mark} /></div></li>
                ))}
              </ol>
            )}

            {tab === 'photos' && story && (
              <div class="gallery">{story.gallery.map((p) => <PhotoView key={p.url} photo={p} />)}</div>
            )}

            {place?.hours && <HoursView hours={place.hours} />}
            {d.map && d.map.points.length > 0 && <NextMap map={d.map} onOpen={openNext} />}

            {story && story.warnings.length > 0 && <p class="muted small">{story.warnings.join(' ')}</p>}
          </>
        )}

        {tuning && (
          <TuneSheet fields={TUNE_FIELDS} title={t('story.tuneTitle')} action={t('story.tell')}
            onGo={(p) => { setTuning(false); if (JSON.stringify(p) !== JSON.stringify(prof)) { setUseCache(false); setProf(p); setTab('overview'); } }}
            onClose={() => (prof ? setTuning(false) : back())} />
        )}
        {!place && !prof && <p class="muted small">{t('story.object', { id })} · <a href={href('/map')}>{t('story.toMap')}</a></p>}
      </main>
    </>
  );
}
