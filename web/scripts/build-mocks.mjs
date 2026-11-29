// Генерирует web/mocks/*.json из реальных примеров deliverables/api-v1/examples (старый формат StoryLab → схема v1).
// Запуск: npm run mocks. Результат коммитится — сайту исходники примеров не нужны.
import { readFileSync, writeFileSync, mkdirSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const ex = join(here, '..', '..', 'deliverables', 'api-v1', 'examples');
const out = join(here, '..', 'mocks');
mkdirSync(out, { recursive: true });
const read = (f) => JSON.parse(readFileSync(join(ex, f), 'utf8'));
const write = (f, v) => writeFileSync(join(out, f), JSON.stringify(v, null, 2) + '\n');

const old = read('example-story.json');
const r1 = read('r1.json');

// ---------- общие преобразования ----------
const KIND = { 'храм': 'temple', 'музей': 'museum', 'здание': 'building', 'памятник': 'monument', 'монумент': 'monument',
  temple: 'temple', museum: 'museum', monument: 'monument', archaeology: 'archaeology', viewpoint: 'viewpoint' };
const kindOf = (k) => (Array.isArray(k) ? k.map((x) => KIND[x]).find(Boolean) : KIND[k]) ?? 'place';
// этап 1: kind пополнился fortress и monastery
const kindByName = (name, k) => /кремл|детинец/i.test(name) ? 'fortress' : /монастыр/i.test(name) ? 'monastery' : k;

function photo(p) {
  if (!p || !p.url) return null;
  const author = p.source?.startsWith('PastVu') ? p.source : 'Wikimedia Commons';
  return { url: p.url, page: p.pageUrl ?? null, caption: p.caption ?? null, author, license: p.license ?? null,
    year: p.year ?? (/\((\d{4})\)/.exec(p.caption ?? '')?.[1] ? Number(/\((\d{4})\)/.exec(p.caption)[1]) : null),
    verified: p.match === 'verified' };
}

function hoursFromText(text, source = 'web', url = null, checkedAt = null) {
  if (!text) return null;
  return { week: null, exceptions: [], text, source, url, checkedAt };
}

// Музей изобразительных искусств — пример разобранной недели из стандарта (§4 Hours)
const museumHours = {
  week: {
    mon: [], tue: [{ open: '10:00', close: '18:00' }], wed: [{ open: '10:00', close: '18:00' }],
    thu: [{ open: '13:00', close: '21:00' }], fri: [{ open: '10:00', close: '18:00' }],
    sat: [{ open: '10:00', close: '18:00' }], sun: [{ open: '10:00', close: '18:00' }],
  },
  exceptions: ['последняя среда месяца — выходной'],
  text: 'вт–ср, пт–вс 10:00–18:00; чт 13:00–21:00; последн. ср месяца выходной',
  source: 'openstreetmap', url: 'https://www.openstreetmap.org/way/27799141', checkedAt: '2025-04-20',
};

function mapPlace(p) {
  return {
    id: p.catalogId ?? `mock:${p.name}`, name: p.name, kind: kindByName(p.name, kindOf(p.kind)), lat: p.lat, lon: p.lon,
    address: p.street ?? null, photo: p.photo ?? null, website: p.website ?? null,
    hours: p.catalogId === 'osm:way/27799141' ? museumHours : hoursFromText(p.hours, p.hoursSource === 'openstreetmap' ? 'openstreetmap' : 'web', p.hoursUrl, p.hoursChecked),
  };
}

// ---------- Story ----------
const formOf = (st) => (st.extras ?? []).some((e) => e.type === 'timeline') ? 'timeline' : 'text';
const INTEREST_LABEL = { architecture: 'Архитектура' }; // черновик 3: forYou = подпись интереса или null

const blocks = old.steps.map((st) => {
  const tl = (st.extras ?? []).find((e) => e.type === 'timeline');
  return {
    id: st.id, title: st.title,
    forYou: st.focus === 'basics' || st.title === 'История' ? null : INTEREST_LABEL[st.focus] ?? null,
    form: formOf(st), text: st.text, look: st.look ?? [],
    items: tl ? tl.items.map((i) => ({ title: '', text: i.text, date: i.date, value: null, answer: null, mark: 'fact', photo: null })) : [],
    extras: (st.extras ?? []).filter((e) => e.type !== 'timeline').map((e) => {
      if (e.type === 'then_now') return { type: 'then_now', caption: e.caption, then: photo(e.then), now: photo(e.now) };
      if (e.type === 'number') return { type: 'number', value: e.value, caption: e.caption };
      if (e.type === 'compare') return { type: 'compare', leftTitle: e.leftTitle, left: e.left, rightTitle: e.rightTitle, right: e.right };
      return { type: e.type, text: e.text ?? null };
    }),
    photos: (st.media ?? []).map(photo).filter(Boolean),
  };
});

const h = old.header;
const story = {
  object: { id: old.objectId, name: h.title, type: h.type, built: h.date, status: h.status,
    address: h.address || null, website: h.website || null, lat: h.lat, lon: h.lon },
  essence: old.essence,
  cover: photo(old.cover),
  blocks,
  timeline: old.timeline.map((t) => ({ date: t.date, text: t.text, mark: t.certainty ?? 'fact', sources: t.sourceIds ?? [] })),
  facts: old.extraFacts.map((f) => ({ id: f.id, text: f.text, mark: f.certainty ?? 'fact', sources: f.sourceIds ?? [] })),
  gallery: old.gallery.map(photo).filter(Boolean),
  map: {
    title: old.routes[0].title,
    points: old.routes[0].points.map((p) => ({
      place: mapPlace(p), level: p.interest, reason: p.reason, see: p.see,
      onRoute: !!p.onRoute, order: p.onRoute ? p.order : null, source: p.sourceUrl ?? null,
    })),
  },
  sources: old.fragments.map((f) => ({ n: f.n, title: f.title, url: f.url })),
  warnings: old.warnings,
};
write('story.json', story);

// ---------- Stream /story?stream=true (черновик 3, как StoryEngine) ----------
// progress… → object → (progress|block)… → map → done. percent только растёт; write — пульс +3 % до 60 %.
// Блоки сначала приходят без фото, после этапа photos — ПОВТОРНО с тем же id и фото (клиент заменяет по id).
const P = (stage, percent, text, delayMs) => ({ delayMs, line: { type: 'progress', stage, percent, text } });
const B = (b, delayMs) => ({ delayMs, line: { type: 'block', block: b } });
const noPhotos = (b) => ({ ...b, photos: [], items: b.items.map((i) => ({ ...i, photo: null })),
  extras: b.extras.filter((e) => e.type !== 'then_now') });
const stream = [
  P('search', 2, 'Ищу источники', 300),
  P('search', 5, 'Ищу источники', 500),
  // этап 1: essence и cover приходят уже в событии object (поля события, рядом с object)
  { delayMs: 400, line: { type: 'object', object: { ...story.object, built: null, status: null }, essence: story.essence, cover: story.cover } },
  P('read', 20, 'Читаю источники', 900),
  P('write', 30, 'Пишу рассказ', 900),
];
let pct = 30;
blocks.forEach((b, i) => {
  if (pct < 60) { pct = Math.min(60, pct + 3); stream.push(P('write', pct, 'Пишу рассказ', 600)); }
  stream.push(B(noPhotos(b), i === 0 ? 900 : 700));
});
stream.push(P('check', 65, 'Проверяю факты', 600));
stream.push(P('photos', 75, 'Подбираю фото', 700));
blocks.filter((b) => b.photos.length || b.extras.some((e) => e.type === 'then_now')).forEach((b) => stream.push(B(b, 350)));
stream.push(P('map', 88, 'Ищу, куда пойти дальше', 600));
stream.push({ delayMs: 700, line: { type: 'map', map: story.map } });
stream.push({ delayMs: 300, line: { type: 'done', story } });
write('story-stream.json', stream);

// ---------- Объекты рядом: точки карты рассказа + маршрута r1 + места беты ----------
const legacy = [
  ['Новгородский кремль', 'fortress', 58.5213, 31.2755], ['Софийский собор', 'temple', 58.5225, 31.2741],
  ['Памятник «Тысячелетие России»', 'monument', 58.5209, 31.2756], ['Ярославово дворище', 'building', 58.5183, 31.2848],
  ['Церковь Спаса Преображения на Ильине', 'temple', 58.5177, 31.2893], ['Церковь Спаса на Нередице', 'temple', 58.4945, 31.3035],
  ['Юрьев монастырь', 'monastery', 58.4869, 31.2843], ['Музей «Витославлицы»', 'museum', 58.4913, 31.2766],
  ['Антониев монастырь', 'monastery', 58.5401, 31.2882],
];
const objects = new Map();
const add = (p) => { if (![...objects.values()].some((o) => o.name === p.name)) objects.set(p.id, p); };
add({ id: story.object.id, name: story.object.name, kind: 'museum', lat: story.object.lat, lon: story.object.lon,
  address: null, photo: story.cover?.url ?? null, website: null, hours: null });
story.map.points.forEach((p) => add(p.place));
r1.points.forEach((p) => add({
  id: p.object.id, name: p.object.name, kind: kindOf(p.object.categories), lat: p.object.location.latitude, lon: p.object.location.longitude,
  address: p.object.address ?? null, photo: p.object.thumbnail ?? null, website: null,
  hours: p.object.id === 'osm:way/27799141' ? museumHours : hoursFromText(p.object.openingHoursText, 'openstreetmap', null, p.object.openingHoursChecked),
}));
legacy.forEach(([name, kind, lat, lon], i) => add({ id: `mock:legacy/${i + 1}`, name, kind, lat, lon, address: null, photo: null, website: null, hours: null }));
write('objects.json', { objects: [...objects.values()] });

// ---------- Профиль: как в бэкенде (V1Endpoints.ProfileSchema) + черновик 3 (museums, транспорт walk·car) ----------
const opt = (pairs) => pairs.map(([value, label]) => ({ value, label }));
write('profile-schema.ru.json', {
  fields: [
    { name: 'interests', label: 'Что интереснее', type: 'multiSelect', min: 0, max: 2, default: [], options: opt([
      ['architecture', 'Архитектура'], ['historyPeople', 'История и люди'], ['legends', 'Легенды'],
      ['iconsFrescoes', 'Иконы и фрески'], ['viewsPhoto', 'Виды и фото'], ['museums', 'Музеи']]) },
    { name: 'style', label: 'Подача', type: 'select', default: 'guide', options: opt([
      ['basic', 'Базовый'], ['guide', 'Экскурсовод'], ['kids', 'Для ребёнка'], ['art', 'Ценитель искусства'], ['chronicle', 'Летописец']]) },
    { name: 'depth', label: 'Подробность', type: 'select', default: 'medium', options: opt([['short', 'Коротко'], ['medium', 'Средне'], ['detailed', 'Подробно']]) },
    { name: 'withChild', label: 'Я с ребёнком', type: 'boolean', default: false },
    { name: 'transport', label: 'Как передвигаетесь', type: 'select', default: 'walk', options: opt([['walk', 'Пешком'], ['car', 'Машина']]) },
    { name: 'timeBudgetMinutes', label: 'Сколько времени', type: 'integer', min: 15, max: 600, default: 60, presets: [30, 60, 120, 240] },
    { name: 'language', label: 'Язык', type: 'select', default: 'ru', options: opt([['ru', 'Русский'], ['en', 'English']]) },
  ],
  seen: { objectIds: 'ID уже виденных объектов', factIds: 'ID уже показанных фактов' },
});

// ---------- /routes/suggest (черновик 3) ----------
const byName = (n) => [...objects.values()].find((o) => o.name === n);
const suggestPoints = [
  ...story.map.points.map((p) => ({ place: p.place, level: p.level, reason: p.reason, see: p.see })),
  ...r1.points.map((p) => ({ place: objects.get(p.object.id), level: p.interestLevel, reason: p.reason, see: p.transition ?? '' })),
  { place: byName('Софийский собор'), level: 3, reason: 'Главный храм Новгорода, по вашему интересу (архитектура).', see: 'Древнейший сохранившийся храм России, построен в 1045–1050 годах.' },
  { place: byName('Ярославово дворище'), level: 3, reason: 'Одно из главных мест рядом.', see: 'Торговая сторона: вечевая площадь и семь храмов XII–XVII веков.' },
].filter((p, i, a) => p.place && a.findIndex((x) => x.place.id === p.place.id) === i)
  .map((p, i) => ({ ...p, visitMinutes: p.place.kind === 'museum' ? 30 : p.level === 3 ? 15 : 10, preselected: p.level === 3 && i < 6 }))
  // черновик 3: до 15 точек; preselected идут первыми и уже в порядке обхода (здесь — жадно ближайший от старта)
  .sort((a, b) => Number(b.preselected) - Number(a.preselected));
{
  const pre = suggestPoints.filter((p) => p.preselected);
  const d = (a, b) => Math.hypot(a.lat - b.lat, (a.lon - b.lon) * Math.cos((a.lat * Math.PI) / 180));
  let cur = { lat: 58.5196, lon: 31.2775 };
  const ordered = [];
  while (pre.length) { pre.sort((a, b) => d(cur, a.place) - d(cur, b.place)); const n = pre.shift(); ordered.push(n); cur = n.place; }
  suggestPoints.splice(0, ordered.length, ...ordered);
  suggestPoints.splice(15);
}
write('routes-suggest.json', { points: suggestPoints, message: null, warnings: [] });

// ---------- /routes (Route + черновик 3: totalMinutes, totalMeters, geometry, legMinutes, legMeters) ----------
const route = {
  stops: r1.stops.map((s) => {
    const pts = r1.points.filter((p) => s.pointIds.includes(p.object.id));
    return {
      order: s.order, name: s.name, visitMinutes: s.visitMinutes,
      legMinutes: Math.round(pts.reduce((a, p) => a + p.durationFromPreviousSeconds, 0) / 60),
      legMeters: pts.reduce((a, p) => a + p.distanceFromPreviousMeters, 0),
      points: pts.map((p) => ({ place: objects.get(p.object.id), level: p.interestLevel, reason: p.reason })),
    };
  }),
  totalMinutes: r1.estimatedTotalMinutes,
  totalMeters: r1.totalDistanceMeters,
  geometry: r1.geometry.coordinates.map(([lon, lat]) => [lat, lon]),
  message: r1.message,
  warnings: r1.warnings,
};
write('route.json', route);

console.log('mocks:', ['story.json', 'story-stream.json', 'objects.json', 'profile-schema.ru.json', 'routes-suggest.json', 'route.json'].join(', '),
  `| objects ${objects.size}, blocks ${blocks.length}, stream lines ${stream.length}, suggest ${suggestPoints.length}`);
