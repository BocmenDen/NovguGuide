// Карточка места в списках (поиск, история, сохранённое, открытия): фото, название, вид, подпись, «Сохранить».
import type { ComponentChildren } from 'preact';
import type { Place } from '../api/types';
import { Icon } from './Icons';
import { kindIcon, kindLabel } from './kinds';
import { SaveButton } from './Actions';
import { t } from '../i18n';

export function PlaceCard({ place, meta, onOpen, side }: { place: Place; meta?: string | null; onOpen: () => void; side?: ComponentChildren }) {
  return (
    <div class="pcard">
      <button type="button" class="pcard-main" onClick={onOpen} aria-label={t('common.placeStory', { name: place.name })}>
        <span class="thumb sm">{place.photo ? <img src={place.photo} alt="" loading="lazy" /> : <Icon name={kindIcon(place.kind)} />}</span>
        <span class="pick-txt">
          <b>{place.name}</b>
          <small class="pick-meta">{[kindLabel(place.kind), meta].filter(Boolean).join(' · ')}</small>
        </span>
      </button>
      {side ?? <SaveButton place={place} />}
    </div>
  );
}
