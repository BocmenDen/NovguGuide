import { render } from 'preact';
import { registerSW } from 'virtual:pwa-register';
import './styles/tokens.css';
import './styles/base.css';
import './styles/components.css';
import './styles/screens.css';
import './styles/story.css';
import './styles/route.css';
import './styles/library.css';
import { App } from './app';
import { loadSchema } from './state/profile';
import './state/pwa';
import { initI18n } from './i18n';

initI18n();
render(<App />, document.getElementById('app')!);
loadSchema();
if (import.meta.env.PROD) registerSW({ immediate: true });
