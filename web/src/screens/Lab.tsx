// #/lab — служебный экран для проверки слоя API (не в навигации): стрим /story, /routes/suggest → /routes.
import { useRef, useState } from 'preact/hooks';
import type { StoryEvent } from '../api/types';
import { api, errorText } from '../api/client';
import { isMock } from '../api/mock';
import { NOVGOROD } from '../lib/geo';
import { profile, seen } from '../state/profile';
import { applyStoryEvent, emptyDraft, type StoryDraft } from '../api/story';
import { Ottis } from '../ui/Ottis';
import { BlockView } from '../story/BlockView';
import { DEMO_BLOCKS } from '../story/demo';

export function Lab() {
  const [log, setLog] = useState<string[]>([]);
  const [progress, setProgress] = useState<{ percent: number; text: string } | null>(null);
  const [busy, setBusy] = useState(false);
  const [forms, setForms] = useState(false);
  const ctl = useRef<AbortController | null>(null);
  const add = (s: string) => setLog((l) => [...l, s]);

  const story = async () => {
    setLog([]); setBusy(true);
    const c = (ctl.current = new AbortController());
    const t0 = performance.now();
    const at = () => `${((performance.now() - t0) / 1000).toFixed(1)}s`;
    let draft: StoryDraft = emptyDraft();
    let replaced = 0;
    try {
      const s = await api.storyStream({ objectId: 'wd:Q4113390', profile: profile.value, seen: seen.value }, (e: StoryEvent) => {
        if (e.type === 'block' && draft.blocks.some((b) => b.id === e.block.id)) replaced++;
        draft = applyStoryEvent(draft, e);
        if (e.type === 'progress') setProgress({ percent: draft.progress!.percent, text: e.text });
        add(`${at()} ${e.type}${e.type === 'progress' ? ` ${e.stage} ${e.percent}% ${e.text}` : e.type === 'block' ? ` «${e.block.title}» фото ${e.block.photos.length} → блоков ${draft.blocks.length}` : e.type === 'object' ? ` ${e.object.name}` : e.type === 'map' ? ` ${e.map.points.length} точек` : ''}`);
      }, c.signal);
      add(`итог: ${s.blocks.length} блоков (заменено по id: ${replaced}), ${s.sources.length} источников, черновик done=${draft.done}`);
    } catch (e) { add(`ошибка: ${errorText(e)}`); } finally { setBusy(false); setProgress(null); }
  };

  const routes = async () => {
    setLog([]); setBusy(true);
    try {
      const sg = await api.routesSuggest({ origin: NOVGOROD, profile: profile.value, seen: seen.value });
      const include = sg.points.filter((p) => p.preselected).map((p) => p.place.id);
      add(`suggest: ${sg.points.length} точек, отмечено ${include.length}`);
      for (const inc of [undefined, include]) {
        const r = await api.routes({ origin: NOVGOROD, profile: profile.value, seen: seen.value, include: inc });
        add(`route${inc ? ` include=${inc.length}` : ''}: ${r.stops.length} остановок · ${r.totalMinutes ?? '?'} мин · ${r.totalMeters ?? '?'} м · ${r.geometry ? `линия ${r.geometry.length} точек` : 'линии нет → пунктир'}`);
        r.stops.forEach((s) => add(`  ${s.order}. ${s.name} — путь ${s.legMinutes ?? '?'} мин/${s.legMeters ?? '?'} м, осмотр ${s.visitMinutes} мин`));
      }
    } catch (e) { add(`ошибка: ${errorText(e)}`); } finally { setBusy(false); }
  };

  return (
    <main class="screen">
      <h1 class="h1">API-лаборатория {isMock() ? '(мок)' : '(сервер)'}</h1>
      <div class="chips">
        <button class="chip" disabled={busy} onClick={story}>Стрим /story</button>
        <button class="chip" disabled={busy} onClick={routes}>/routes/suggest → /routes</button>
        <button class="chip" disabled={!busy} onClick={() => ctl.current?.abort()}>Отмена</button>
        <button class="chip" aria-pressed={forms} onClick={() => setForms(!forms)}>Формы блоков</button>
      </div>
      {progress && (
        <div class="lab-progress">
          <Ottis mode="busy" width={64} />
          <div><b>{progress.text}</b><div class="bar-line"><i style={{ width: `${progress.percent}%` }} /></div></div>
        </div>
      )}
      <pre class="lab-log">{log.join('\n')}</pre>
      {forms && DEMO_BLOCKS.map((b) => <BlockView key={b.id} block={b} />)}
    </main>
  );
}
