import { IconSprite } from './ui/Icons';
import { route } from './lib/router';
import { isMock } from './api/mock';
import { Home } from './screens/Home';
import { MapScreen } from './screens/MapScreen';
import { Profile } from './screens/Profile';
import { Stub } from './screens/Stub';
import { Lab } from './screens/Lab';
import { StoryScreen } from './screens/StoryScreen';
import { RouteBuilt, RoutePlan } from './screens/RouteScreen';
import { SearchScreen } from './screens/SearchScreen';
import { HistoryScreen, SavedScreen } from './screens/LibraryScreens';
import { WalkScreen } from './screens/WalkScreen';
import { Toasts } from './ui/Toast';
import { t } from './i18n';

function Screen() {
  switch (route.value.parts[0] ?? '') {
    case '': return <Home />;
    case 'map': return <MapScreen />;
    case 'profile': return <Profile />;
    case 'place': return <StoryScreen />;
    case 'history': return <HistoryScreen />;
    case 'search': return <SearchScreen />;
    case 'walk': return <WalkScreen />;
    case 'saved': return <SavedScreen />;
    case 'scan': return <Stub title={t('stub.scanTitle')} text={t('stub.scanText')} />;
    case 'route': return route.value.parts[1] === 'built' ? <RouteBuilt /> : <RoutePlan />;
    case 'lab': return <Lab />;
    default: return <Stub title={t('stub.404Title')} text={t('stub.404Text')} />;
  }
}

export function App() {
  return (
    <div class="shell">
      <IconSprite />
      {isMock() && <div class="mockbadge">{t('app.mock')}</div>}
      <Screen key={route.value.parts[0] ?? ''} />
      <Toasts />
    </div>
  );
}
