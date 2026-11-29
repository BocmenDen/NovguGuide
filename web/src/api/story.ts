// Сборка рассказа из событий стрима /story (черновик 3). Экран справки держит StoryDraft и применяет каждое событие.
// Главное правило: блок с уже известным id приходит повторно (обычно с фото) — заменяем на месте, порядок сохраняем.
import type { Block, ProgressStage, Story, StoryEvent, StoryMap, StoryObject } from './types';

export interface StoryDraft {
  object: StoryObject | null;
  blocks: Block[];
  map: StoryMap | null;
  /** итог из done — в нём essence, cover, timeline, facts, gallery, sources, warnings и уточнённая шапка */
  story: Story | null;
  progress: { stage: ProgressStage; percent: number; text: string } | null;
  done: boolean;
}

export const emptyDraft = (): StoryDraft => ({ object: null, blocks: [], map: null, story: null, progress: null, done: false });

export function upsertBlock(blocks: Block[], b: Block): Block[] {
  const i = blocks.findIndex((x) => x.id === b.id);
  if (i < 0) return [...blocks, b];
  const next = blocks.slice();
  next[i] = b;
  return next;
}

/** Чистая функция: новый черновик после события. error сюда не приходит — его бросает api.storyStream. */
export function applyStoryEvent(d: StoryDraft, e: StoryEvent): StoryDraft {
  switch (e.type) {
    case 'progress':
      // percent только растёт; на всякий случай не даём полоске откатиться
      return { ...d, progress: { stage: e.stage, text: e.text, percent: Math.max(e.percent, d.progress?.percent ?? 0) } };
    case 'object': return { ...d, object: e.object };
    case 'block': return { ...d, blocks: upsertBlock(d.blocks, e.block) };
    case 'map': return { ...d, map: e.map };
    case 'done': return { ...d, story: e.story, object: e.story.object, blocks: e.story.blocks, map: e.story.map, done: true, progress: d.progress && { ...d.progress, percent: 100 } };
    default: return d;
  }
}
