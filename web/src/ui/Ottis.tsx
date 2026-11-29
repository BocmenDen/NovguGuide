// Маскот Оттис: «впечатывание» при появлении, покачивание, режим «работаю» (busy) для генерации + облачко с репликой.
import type { ComponentChildren } from 'preact';
import { useEffect, useRef, useState } from 'preact/hooks';

type Mode = 'stamp' | 'bob' | 'busy' | 'still';

/** Чернильные «линии движения» вокруг Оттиса (3 слева, 3 справа), вспыхивают по очереди. */
const RAYS = [
  'M18 30 L8 18', 'M12 50 L0 46', 'M13 68 L2 72',
  'M122 30 L132 18', 'M128 50 L140 46', 'M127 68 L138 72',
];

/** Маскот — исходная картинка владельца (public/ottis.webp), наклон ≈ −9°, штрихи-вспышки, покачивание. */
export function Ottis({ mode = 'stamp', width = 112, class: cls = '' }: { mode?: Mode; width?: number; class?: string }) {
  return (
    <div class={`ottis ${mode} ${cls}`} style={{ width: `${width}px` }} aria-hidden="true">
      <svg class="ottis-rays" viewBox="0 0 140 100" preserveAspectRatio="none">
        {RAYS.map((d, i) => <path key={i} d={d} class={`ray r${i % 3}`} />)}
      </svg>
      <span class="shadow" />
      <span class="ottis-tilt"><img src="/ottis.webp" alt="" width={240} height={171} /></span>
    </div>
  );
}

export function Bubble({ children, tail = 'left', class: cls = '', delay }: { children: ComponentChildren; tail?: 'left' | 'right' | 'side'; class?: string; delay?: number }) {
  return (
    <div class={`bubble tail-${tail} ${cls}`} style={delay !== undefined ? { '--pop-delay': `${delay}s` } : undefined} role="status">
      {children}
    </div>
  );
}

const wait = (ms: number) => new Promise((r) => setTimeout(r, ms));

/** Печатает фразы по очереди, как в бете. */
export function Typewriter({ phrases, startDelay = 1100 }: { phrases: string[]; startDelay?: number }) {
  const [text, setText] = useState('');
  const first = useRef(true);
  useEffect(() => {
    let alive = true;
    // смена фраз (например, языка) — старый текст стираем сразу и печатаем новый без долгой паузы
    const delay = first.current ? startDelay : 150;
    first.current = false;
    setText('');
    if (matchMedia('(prefers-reduced-motion: reduce)').matches) { setText(phrases[0]); return; }
    (async () => {
      await wait(delay);
      for (let i = 0; alive; i = (i + 1) % phrases.length) {
        const t = phrases[i];
        for (let k = 1; k <= t.length && alive; k++) { setText(t.slice(0, k)); await wait(32); }
        await wait(4200);
        for (let k = t.length; k >= 0 && alive; k -= 3) { setText(t.slice(0, k)); await wait(12); }
        await wait(250);
      }
    })();
    return () => { alive = false; };
  }, [phrases.join('|')]);
  return <p><span>{text}</span><i class="caret" /></p>;
}
