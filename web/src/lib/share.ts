// «Поделиться»: Web Share API, иначе — копировать ссылку. Ссылки — на hash-маршруты (#/place/<id>, #/route/built?…).
import { toast } from '../ui/Toast';
import { t } from '../i18n';

export const appUrl = (hash: string) => `${location.origin}${location.pathname}${hash}`;

export async function share(title: string, hash: string, text?: string): Promise<void> {
  const url = appUrl(hash);
  if (navigator.share) {
    try { await navigator.share({ title, text, url }); return; } catch (e) { if ((e as Error).name === 'AbortError') return; }
  }
  try { await navigator.clipboard.writeText(url); toast(t('common.linkCopied')); }
  catch { window.prompt(t('common.copyLink'), url); }
}
