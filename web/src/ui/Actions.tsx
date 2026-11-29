// Мелкие кнопки действий: «Сохранить» (закладка), «Поделиться», кнопка с подтверждением.
import { useEffect, useState } from 'preact/hooks';
import type { Place } from '../api/types';
import { isSaved, savedPlaces, toggleSaved } from '../state/library';
import { Icon } from './Icons';
import { toast } from './Toast';
import { t } from '../i18n';

export function SaveButton({ place, class: cls = 'ib' }: { place: Place | null; class?: string }) {
  void savedPlaces.value; // подписка на изменения
  const on = !!place && isSaved(place.id);
  return (
    <button type="button" class={`${cls} save${on ? ' on' : ''}`} disabled={!place} aria-pressed={on} aria-label={on ? t('common.unsave') : t('common.save')}
      onClick={(e) => { e.stopPropagation(); e.preventDefault(); if (place) toast(toggleSaved(place) ? t('common.saved') : t('common.unsaved')); }}>
      <Icon name={on ? 'bookmarkOn' : 'bookmark'} />
    </button>
  );
}

/** Первое нажатие — «Точно?», второе — действие; сам сбрасывается через 4 с. */
export function ConfirmButton({ label, ask, onConfirm, class: cls = 'btn ghost' }: { label: string; ask: string; onConfirm: () => void; class?: string }) {
  const [armed, setArmed] = useState(false);
  useEffect(() => { if (!armed) return; const t = setTimeout(() => setArmed(false), 4000); return () => clearTimeout(t); }, [armed]);
  return armed ? (
    <div class="confirm">
      <span>{ask}</span>
      <button type="button" class="chip danger" onClick={() => { setArmed(false); onConfirm(); }}>{t('common.yes')}</button>
      <button type="button" class="chip" onClick={() => setArmed(false)}>{t('common.no')}</button>
    </div>
  ) : <button type="button" class={cls} onClick={() => setArmed(true)}><span>{label}</span></button>;
}
