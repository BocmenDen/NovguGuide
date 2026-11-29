// Короткое сообщение внизу экрана («Сохранено», «Ссылка скопирована»).
import { signal } from '@preact/signals';

const msg = signal<{ text: string; n: number } | null>(null);
let timer = 0;

export function toast(text: string): void {
  clearTimeout(timer);
  msg.value = { text, n: (msg.value?.n ?? 0) + 1 };
  timer = window.setTimeout(() => { msg.value = null; }, 2200);
}

export function Toasts() {
  const m = msg.value;
  return m ? <div class="toast" key={m.n} role="status">{m.text}</div> : null;
}
