// «Установить приложение»: событие beforeinstallprompt держим до нажатия кнопки в профиле.
import { signal } from '@preact/signals';

interface InstallEvent extends Event { prompt(): Promise<void>; userChoice: Promise<{ outcome: 'accepted' | 'dismissed' }> }

export const installEvent = signal<InstallEvent | null>(null);
export const installed = signal<boolean>(matchMedia('(display-mode: standalone)').matches || (navigator as { standalone?: boolean }).standalone === true);

window.addEventListener('beforeinstallprompt', (e) => { e.preventDefault(); installEvent.value = e as InstallEvent; });
window.addEventListener('appinstalled', () => { installed.value = true; installEvent.value = null; });

export async function install(): Promise<boolean> {
  const e = installEvent.value; if (!e) return false;
  await e.prompt();
  const { outcome } = await e.userChoice;
  installEvent.value = null;
  if (outcome === 'accepted') installed.value = true;
  return outcome === 'accepted';
}
