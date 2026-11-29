// Профиль: статистика, персонализация (7 полей, подписи из /profile/schema), «Мои открытия», «Мои маршруты»,
// установка PWA, сброс данных. Всё хранится только в этом браузере.
import { useEffect } from 'preact/hooks';
import type { Profile as P } from '../api/types';
import { isMock } from '../api/mock';
import { go, href, route } from '../lib/router';
import { loadSchema, profile, resetProfile, saveProfile, schema, seen } from '../state/profile';
import { discoveries, fmtWhen, resetLibrary, savedPlaces, savedRoutes, walks } from '../state/library';
import { endWalk } from '../state/walk';
import { install, installEvent, installed } from '../state/pwa';
import { ConfirmButton } from '../ui/Actions';
import { Icon } from '../ui/Icons';
import { Ottis } from '../ui/Ottis';
import { PlaceCard } from '../ui/PlaceCard';
import { ProfileField } from '../ui/ProfileField';
import { TopBar } from '../ui/TopBar';
import { NovgorodSketch } from '../ui/Sketch';
import { toast } from '../ui/Toast';
import { Empty, openPlace, RouteCard } from './LibraryScreens';
import { t } from '../i18n';

type Tab = 'settings' | 'finds' | 'routes';

export function Profile() {
  useEffect(() => { loadSchema(); }, []);
  const sc = schema.value;
  const q = route.value.query.get('tab');
  const tab: Tab = q === 'finds' || q === 'routes' ? q : 'settings';
  const setTab = (t: Tab) => go('/profile', t === 'settings' ? undefined : { tab: t }, true);
  const nSaved = savedPlaces.value.length + savedRoutes.value.length;

  return (
    <main class="screen profile">
      <TopBar title={t('profile.title')} flat />
      <section class="card profile-head">
        <Ottis mode="bob" width={64} />
        <div>
          <b class="h3">{t('profile.guest')}</b>
          <p class="ink-2 small">{t('profile.local')}</p>
        </div>
      </section>

      <div class="stats">
        <button class="stat" onClick={() => setTab('finds')}><b>{seen.value.objectIds.length}</b><small>{t('profile.seen')}</small></button>
        <button class="stat" onClick={() => setTab('routes')}><b>{walks.value.length}</b><small>{t('profile.walked')}</small></button>
        <a class="stat" href={href('/saved')}><b>{nSaved}</b><small>{t('profile.savedN')}</small></a>
      </div>

      <div class="seg" role="tablist">
        <button role="tab" aria-selected={tab === 'settings'} onClick={() => setTab('settings')}>{t('profile.tabSettings')}</button>
        <button role="tab" aria-selected={tab === 'finds'} onClick={() => setTab('finds')}>{t('profile.tabFinds')}</button>
        <button role="tab" aria-selected={tab === 'routes'} onClick={() => setTab('routes')}>{t('profile.tabRoutes')}</button>
      </div>

      {tab === 'settings' && (
        <>
          <p class="ink-2 small">{t('profile.settingsNote')}</p>
          {!sc ? <p class="muted">{t('common.loadingSettings')}</p> : sc.fields.map((f) => (
            <ProfileField key={f.name} f={f} value={profile.value[f.name]} onChange={(v) => saveProfile({ [f.name]: v } as Partial<P>)} />
          ))}
        </>
      )}

      {tab === 'finds' && (discoveries.value.length === 0
        ? <Empty text={t('profile.findsEmpty')} />
        : <ul class="lib-list">{discoveries.value.map((d) => <li key={d.place.id}><PlaceCard place={d.place} meta={fmtWhen(d.at)} onOpen={() => openPlace(d.place)} /></li>)}</ul>)}

      {tab === 'routes' && (
        <>
          {walks.value.length === 0
            ? <Empty text={t('profile.walksEmpty')} />
            : <ul class="lib-list">{walks.value.map((w) => (
                <li key={w.id}><RouteCard r={w} meta={t('profile.walkMeta', { when: fmtWhen(w.finishedAt), v: w.visited, n: w.route.stops.length })} /></li>
              ))}</ul>}
          {savedRoutes.value.length > 0 && <a class="more-link" href={href('/saved', { tab: 'routes' })}>{t('profile.savedRoutes', { n: savedRoutes.value.length })}</a>}
        </>
      )}

      <h2 class="h2">{t('profile.app')}</h2>
      {installed.value
        ? <p class="ink-2 small">{t('profile.installed')}</p>
        : installEvent.value
          ? <button class="btn" onClick={async () => { if (await install()) toast(t('profile.installDone')); }}><Icon name="download" /><span>{t('profile.install')}</span></button>
          : <p class="ink-2 small">{t('profile.installHint')}</p>}
      <ConfirmButton label={t('profile.reset')} ask={t('profile.resetAsk')}
        onConfirm={() => { resetLibrary(); resetProfile(); endWalk(); toast(t('profile.resetDone')); }} />
      <NovgorodSketch class="corner-sketch" />
      {isMock() && <p class="muted small">{t('profile.mock')} <a href="?mock=0">?mock=0</a></p>}
    </main>
  );
}
