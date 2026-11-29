// Генерации справок как «задания»: экран справки подписывается на задание (события переигрываются с начала),
// режим прогулки запускает одно задание в фоне заранее. Готовая справка кладётся в кэш (state/library) —
// следующее открытие мгновенное и работает офлайн.
import type { Profile, StoryEvent } from '../api/types';
import { api, ApiError } from '../api/client';
import { cacheStory } from './library';
import { rememberPlaces } from './places';
import { seen } from './profile';

type Listener = (e: StoryEvent) => void;
export interface Job {
  id: string;
  prof: Profile;
  background: boolean;
  events: StoryEvent[];
  listeners: Set<Listener>;
  ends: Set<(err: ApiError | null) => void>;
  finished: boolean;
  error: ApiError | null;
  ctl: AbortController;
}

const jobs = new Map<string, Job>();
const same = (a: Profile, b: Profile) => JSON.stringify(a) === JSON.stringify(b);

function start(id: string, prof: Profile, background: boolean): Job {
  const job: Job = { id, prof, background, events: [], listeners: new Set(), ends: new Set(), finished: false, error: null, ctl: new AbortController() };
  jobs.set(id, job);
  let essence: string | null = null, cover = null as import('../api/types').Photo | null;
  api.storyStream({ objectId: id, profile: prof, seen: seen.value }, (e) => {
    if (e.type === 'object') { essence = e.essence ?? e.object.essence ?? null; cover = e.cover ?? e.object.cover ?? null; }
    job.events.push(e);
    job.listeners.forEach((l) => l(e));
  }, job.ctl.signal).then((story) => {
    cacheStory({ id, prof, story, essence: story.essence ?? essence, cover: story.cover ?? cover });
    rememberPlaces(story.map?.points.map((p) => p.place) ?? []);
    end(job, null);
  }).catch((e) => end(job, e instanceof ApiError ? e : new ApiError('network', String(e))));
  return job;
}

function end(job: Job, err: ApiError | null) {
  job.finished = true; job.error = err;
  job.ends.forEach((f) => f(err));
  if (jobs.get(job.id) === job) jobs.delete(job.id);
}

/** Подписаться на генерацию (идущую или новую). Возвращает отписку; без подписчиков видимое задание отменяется. */
export function watchStory(id: string, prof: Profile, onEvent: Listener, onEnd: (err: ApiError | null) => void, fresh = false): () => void {
  let job = jobs.get(id);
  if (job && (fresh || !same(job.prof, prof))) { job.ctl.abort(); jobs.delete(id); job = undefined; }
  if (!job) job = start(id, prof, false);
  const j = job;
  j.events.forEach(onEvent);
  if (j.finished) { onEnd(j.error); return () => {}; }
  j.listeners.add(onEvent); j.ends.add(onEnd);
  return () => {
    j.listeners.delete(onEvent); j.ends.delete(onEnd);
    if (!j.finished && !j.background && j.listeners.size === 0) { j.ctl.abort(); if (jobs.get(id) === j) jobs.delete(id); }
  };
}

/** Фоновая генерация (одна за раз): справка следующей точки, пока человек идёт. */
export function prefetchStory(id: string, prof: Profile): void {
  if (jobs.has(id)) return;
  if ([...jobs.values()].some((j) => j.background && !j.finished)) return;
  start(id, prof, true);
}

export const storyJob = (id: string) => jobs.get(id) ?? null;
