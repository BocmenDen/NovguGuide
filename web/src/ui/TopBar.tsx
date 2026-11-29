// Шапка экрана со стрелкой «назад» (история браузера, с прямой ссылки — на главную).
import type { ComponentChildren } from 'preact';
import { back } from '../lib/router';
import { Icon } from './Icons';
import { t } from '../i18n';

export function TopBar({ title, flat, right }: { title: string; flat?: boolean; right?: ComponentChildren }) {
  return (
    <header class={`bar${flat ? ' flat' : ''}`}>
      <button class="ib" aria-label={t('common.back')} onClick={back}><Icon name="back" /></button>
      <h1>{title}</h1>
      {right ?? <span class="ib" />}
    </header>
  );
}
