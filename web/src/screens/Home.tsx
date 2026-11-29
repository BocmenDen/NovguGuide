import { useEffect, useState } from 'preact/hooks';
import { Icon } from '../ui/Icons';
import { Bubble, Ottis, Typewriter } from '../ui/Ottis';
import { PlaceMap } from '../ui/PlaceMap';
import { go, href } from '../lib/router';
import { walk } from '../state/walk';
import { loadNearby, nearby } from '../state/nearby';
import { lang, t } from '../i18n';
import { saveProfile } from '../state/profile';


export function Home() {
  useEffect(() => { loadNearby(); }, []);
  const s = nearby.value;

  return (
    <main class="screen home">
      <header class="head">
        <a class="logo" href={href('/')}><b>{t('app.logo')}</b><small>{t('app.tagline')}</small></a>
        <LangSwitch />
        <a class="ava" href={href('/profile')} aria-label={t('home.profile')}><Icon name="user" /></a>
      </header>

      <section class="hello">
        <Ottis mode="stamp" width={100} class="hello-ottis" />
        <Bubble tail="side" class="hello-bubble"><Typewriter phrases={[t('home.say1'), t('home.say2'), t('home.say3')]} /></Bubble>
      </section>

      <NameSearch />
      <WalkBanner />

      <a class="photo" href={href('/scan')}>
        <Icon name="cam" />
        {t('home.photo')}
        <Icon name="arrow" class="ar" />
      </a>

      <a class="card mapcard" href={href('/map')}>
        <header>
          <div>
            <h2 class="h2">{t('home.map')}</h2>
            <p>{s.status === 'ready' ? (s.located?.real ? t('home.mapNear') : t('home.mapCenter'))
              : s.status === 'error' ? s.error : t('home.locating')}</p>
          </div>
          <span class="loc" aria-hidden="true"><Icon name="arrow" /></span>
        </header>
        <PlaceMap class="mapcard-map" interactive={false} places={s.places} me={s.located?.at ?? null} fitNearest={3} />
      </a>

      <a class="btn ghost route-btn" href={href("/route")}><Icon name="route" /><span>{t('home.route')}</span><Icon name="arrow" /></a>

      <nav class="tiles" aria-label={t('home.more')}>
        <a class="card tile" href={href('/history')}><Icon name="history" /><b>{t('home.history')}</b></a>
        <a class="card tile" href={href('/saved')}><Icon name="bookmark" /><b>{t('home.saved')}</b></a>
      </nav>
    </main>
  );
}

/** Поле поиска на главной: ввод и Enter → экран результатов (#/search?q=). */
function NameSearch() {
  const [q, setQ] = useState('');
  return (
    <form class="search" onSubmit={(e) => { e.preventDefault(); go('/search', q.trim() ? { q: q.trim() } : undefined); }}>
      <Icon name="search" />
      <input type="search" enterKeyHint="search" placeholder={t('home.searchPh')} autocomplete="off" value={q}
        onInput={(e) => { const v = e.currentTarget.value; setQ(v); if (v.trim().length >= 2) go('/search', { q: v.trim() }); }} aria-label={t('home.searchPh')} />
    </form>
  );
}

function WalkBanner() {
  const w = walk.value;
  if (!w) return null;
  const left = w.status.filter((x) => x === 'todo').length;
  return (
    <a class="card tile walk-banner" href={href('/walk')}>
      <Icon name="flag" />
      <b>{w.finished ? t('home.walkDone') : t('home.walkGo', { n: left })}</b>
      <Icon name="arrow" class="ar" />
    </a>
  );
}

/** Быстрый переключатель RU/EN в шапке: язык сохраняется в профиле, интерфейс меняется сразу. */
function LangSwitch() {
  return (
    <div class="lang-switch" role="radiogroup" aria-label="Language / Язык">
      {(['ru', 'en'] as const).map((l) => (
        <button key={l} type="button" role="radio" aria-checked={lang.value === l} lang={l} onClick={() => saveProfile({ language: l })}>{l.toUpperCase()}</button>
      ))}
    </div>
  );
}
