// SVG-спрайт иконок (из беты) + компонент <Icon name>. Спрайт монтируется один раз в App.
const P = { fill: 'none', stroke: 'currentColor' } as const;

export function IconSprite() {
  return (
    <svg width="0" height="0" style={{ position: 'absolute' }} aria-hidden="true">
      <defs>
        <symbol id="i-user" viewBox="0 0 24 24"><g {...P} stroke-width="1.8"><circle cx="12" cy="8" r="4" /><path d="M4 21c0-4.4 3.6-7 8-7s8 2.6 8 7" /></g></symbol>
        <symbol id="i-search" viewBox="0 0 24 24"><g {...P} stroke-width="1.9" stroke-linecap="round"><circle cx="11" cy="11" r="6.5" /><path d="M16 16l4.5 4.5" /></g></symbol>
        <symbol id="i-cam" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linecap="round"><path d="M3 8V5a2 2 0 0 1 2-2h3M16 3h3a2 2 0 0 1 2 2v3M21 16v3a2 2 0 0 1-2 2h-3M8 21H5a2 2 0 0 1-2-2v-3" /><circle cx="12" cy="12" r="4" /></g></symbol>
        <symbol id="i-arrow" viewBox="0 0 24 24"><path d="M4 12h15m-6-6 6 6-6 6" {...P} stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" /></symbol>
        <symbol id="i-back" viewBox="0 0 24 24"><path d="M15 5l-7 7 7 7" {...P} stroke-width="2" stroke-linecap="round" stroke-linejoin="round" /></symbol>
        <symbol id="i-chev" viewBox="0 0 24 24"><path d="M9 5l7 7-7 7" {...P} stroke-width="2" stroke-linecap="round" stroke-linejoin="round" /></symbol>
        <symbol id="i-layers" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linejoin="round"><path d="M12 3l9 5-9 5-9-5z" /><path d="M3 12.5l9 5 9-5" /><path d="M3 16.5l9 5 9-5" /></g></symbol>
        <symbol id="i-route" viewBox="0 0 24 24"><g {...P} stroke-width="1.5" stroke-linecap="round"><circle cx="5" cy="18" r="2" /><path d="M7 18c4 0 3-6 7-6s3-4 4-5" stroke-dasharray="2 2.5" /><path d="M18 2.5a3 3 0 0 1 3 3c0 2.2-3 5-3 5s-3-2.8-3-5a3 3 0 0 1 3-3z" /></g></symbol>
        <symbol id="i-loc" viewBox="0 0 24 24"><g {...P} stroke-width="2" stroke-linecap="round"><circle cx="12" cy="12" r="6" /><circle cx="12" cy="12" r="1.5" fill="currentColor" /><path d="M12 2v3M12 19v3M2 12h3M19 12h3" /></g></symbol>
        <symbol id="i-home" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linejoin="round"><path d="M3 11l9-7 9 7" /><path d="M5 9.5V20h5v-5h4v5h5V9.5" /></g></symbol>
        <symbol id="i-map" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linejoin="round"><path d="M3 6l6-2 6 2 6-2v14l-6 2-6-2-6 2z" /><path d="M9 4v14M15 6v14" /></g></symbol>
        <symbol id="i-temple" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linejoin="round"><path d="M12 2v3M10.5 3.5h3M8.5 10c0-3 1.5-4.5 3.5-5 2 .5 3.5 2 3.5 5zM8 10h8v4H8zM5 21v-7h14v7zM10.5 21v-3a1.5 1.5 0 0 1 3 0v3" /></g></symbol>
        <symbol id="i-fortress" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linejoin="round"><path d="M3 21V8h3v2h2V8h3v2h2V8h3v2h2V8h3v13zM10 21v-4a2 2 0 0 1 4 0v4M6 13h1.5M16.5 13H18" /></g></symbol>
        <symbol id="i-monastery" viewBox="0 0 24 24"><g {...P} stroke-width="1.6" stroke-linejoin="round"><path d="M7 2.5v2M6 3.5h2M17 2.5v2M16 3.5h2M5 9c0-2 .9-3.3 2-3.8 1.1.5 2 1.8 2 3.8zM15 9c0-2 .9-3.3 2-3.8 1.1.5 2 1.8 2 3.8zM4.5 9h5v3h5V9h5v12h-15zM10.5 21v-3a1.5 1.5 0 0 1 3 0v3" /></g></symbol>
        <symbol id="i-building" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linejoin="round"><path d="M3 21V11h2V9h2v2h2V7l3-3 3 3v4h2V9h2v2h2v10zM10.5 21v-4a1.5 1.5 0 0 1 3 0v4" /></g></symbol>
        <symbol id="i-museum" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linejoin="round"><path d="M3 9l9-5 9 5zM5 9v9M9.5 9v9M14.5 9v9M19 9v9M3 20h18" /></g></symbol>
        <symbol id="i-monument" viewBox="0 0 24 24"><path d="M12 3l2.7 5.6 6.1.8-4.5 4.2 1.1 6.1L12 16.8l-5.4 2.9 1.1-6.1-4.5-4.2 6.1-.8z" {...P} stroke-width="1.7" stroke-linejoin="round" /></symbol>
        <symbol id="i-archaeology" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M4 20h16M6 20l2-6h8l2 6M9 14l1-4h4l1 4M12 10V4M9.5 6.5 12 4l2.5 2.5" /></g></symbol>
        <symbol id="i-viewpoint" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linejoin="round"><path d="M2 12s3.5-6 10-6 10 6 10 6-3.5 6-10 6S2 12 2 12z" /><circle cx="12" cy="12" r="3" /></g></symbol>
        <symbol id="i-place" viewBox="0 0 24 24"><g {...P} stroke-width="1.7"><path d="M12 21s-7-6.2-7-11.5a7 7 0 0 1 14 0C19 14.8 12 21 12 21z" /><circle cx="12" cy="9.5" r="2.5" /></g></symbol>
        <symbol id="i-bookmark" viewBox="0 0 24 24"><path d="M6 3h12v18l-6-4-6 4z" {...P} stroke-width="1.7" stroke-linejoin="round" /></symbol>
        <symbol id="i-book" viewBox="0 0 24 24"><path d="M12 6c-2-1.5-5-2-8-1.5V19c3-.5 6 0 8 1.5 2-1.5 5-2 8-1.5V4.5c-3-.5-6 0-8 1.5zm0 0v14.5" {...P} stroke-width="1.6" stroke-linejoin="round" /></symbol>
        <symbol id="i-clock" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linecap="round"><circle cx="12" cy="12" r="8.5" /><path d="M12 7.5V12l3 2" /></g></symbol>
        <symbol id="i-check" viewBox="0 0 24 24"><path d="M5 12.5l4.5 4.5L19 7.5" {...P} stroke-width="2" stroke-linecap="round" stroke-linejoin="round" /></symbol>
        <symbol id="i-close" viewBox="0 0 24 24"><path d="M6 6l12 12M18 6 6 18" {...P} stroke-width="2" stroke-linecap="round" /></symbol>
        <symbol id="i-sliders" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linecap="round"><path d="M4 7h9M17 7h3M4 17h3M11 17h9" /><circle cx="15" cy="7" r="2" /><circle cx="9" cy="17" r="2" /></g></symbol>
        <symbol id="i-car" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M4 16.5V12l2-5h12l2 5v4.5H4z" /><path d="M4 12h16" /><circle cx="7.5" cy="16.5" r="1.8" /><circle cx="16.5" cy="16.5" r="1.8" /></g></symbol>
        <symbol id="i-history" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M3.5 12a8.5 8.5 0 1 0 2.5-6" /><path d="M3.5 4v4h4" /><path d="M12 7.5V12l3 2" /></g></symbol>
        <symbol id="i-bookmarkOn" viewBox="0 0 24 24"><path d="M6 3h12v18l-6-4-6 4z" fill="currentColor" stroke="currentColor" stroke-width="1.7" stroke-linejoin="round" /></symbol>
        <symbol id="i-share" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><circle cx="18" cy="5" r="2.5" /><circle cx="6" cy="12" r="2.5" /><circle cx="18" cy="19" r="2.5" /><path d="M8.2 10.8l7.6-4.4M8.2 13.2l7.6 4.4" /></g></symbol>
        <symbol id="i-trash" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M4 7h16M9 7V4.5h6V7M6.5 7l1 13h9l1-13" /></g></symbol>
        <symbol id="i-flag" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M5 21V4M5 4h11l-2 4 2 4H5" /></g></symbol>
        <symbol id="i-download" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M12 4v11M7.5 10.5 12 15l4.5-4.5M5 19.5h14" /></g></symbol>
        <symbol id="i-refresh" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><path d="M19.5 12a7.5 7.5 0 1 1-2.2-5.3" /><path d="M19.5 4v4h-4" /></g></symbol>
        <symbol id="i-walk" viewBox="0 0 24 24"><g {...P} stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"><circle cx="13" cy="4.5" r="1.8" /><path d="M10 21l2-6-2.5-2.5L11 8l3 3 3 1M9.5 12.5 7 14M12 15l3 6" /></g></symbol>
      </defs>
    </svg>
  );
}

export type IconName =
  | 'user' | 'search' | 'cam' | 'arrow' | 'back' | 'chev' | 'layers' | 'route' | 'loc' | 'home' | 'map'
  | 'temple' | 'monastery' | 'fortress' | 'building' | 'museum' | 'monument' | 'archaeology' | 'viewpoint' | 'place' | 'bookmark' | 'book' | 'clock' | 'walk' | 'car' | 'history' | 'bookmarkOn' | 'share' | 'trash' | 'flag' | 'download' | 'refresh' | 'check' | 'close' | 'sliders';

export function Icon({ name, class: cls }: { name: IconName; class?: string }) {
  return <svg class={cls} aria-hidden="true"><use href={`#i-${name}`} /></svg>;
}
