// Leaflet-карта в стиле бумаги: тайлы с сепией, маркеры-булавки по kind (с группировкой близких), «я», линия маршрута,
// необязательная булавка выбора точки. Экран «Карта» сам решает, что грузить: PlaceMap сообщает об области (onMove).
import { useEffect, useRef } from 'preact/hooks';
import L from 'leaflet';
import 'leaflet/dist/leaflet.css';
import type { LatLon } from '../api/types';
import { kindIcon } from './kinds';

export interface MapPlace { id: string; kind: string; lat: number; lon: number; name: string; badge?: string | null }
export interface MapView { s: number; w: number; n: number; e: number; lat: number; lon: number; zoom: number }

const PIN = '<svg viewBox="0 0 34 42"><path d="M17 40S3 26 3 16a14 14 0 0 1 28 0c0 10-14 24-14 24z" fill="#fbf6ee" stroke="#3a2a20" stroke-width="1.8"/></svg>';
const TILES = 'https://tile.openstreetmap.org/{z}/{x}/{y}.png'; // только для беты; к показу — свой источник
const esc = (s: string) => s.replace(/[&<>"]/g, (c) => `&#${c.charCodeAt(0)};`);
/** Размер ячейки группировки, px: булавки ближе друг к другу склеиваются в кружок с числом. */
const CLUSTER_PX = 46;

interface Props {
  places: MapPlace[];
  me: LatLon | null;
  interactive?: boolean;
  big?: boolean;               // крупные булавки и кольцо «я» (экран Карта)
  selectedId?: string | null;
  onSelect?: (id: string) => void;
  fitNearest?: number;          // в кадр: я + N ближайших; без «я» — все места
  fitPadding?: { tl: [number, number]; br: [number, number] };
  plain?: boolean;              // без сепии
  line?: [number, number][] | null; // линия маршрута [lat, lon]
  lineDashed?: boolean;         // пунктир (нет линии по дорогам)
  fitTo?: [number, number][] | null; // кадр по этим точкам (без «я»), иначе — по всем местам
  class?: string;
  /** группировать близкие маркеры */
  cluster?: boolean;
  /** false — карта сама не перекадрируется при смене мест (экран Карта: кадр задаёт человек) */
  autoFit?: boolean;
  /** начальный кадр, когда autoFit = false */
  initial?: { lat: number; lon: number; zoom: number };
  /** область изменилась (сдвиг, масштаб, первый показ) */
  onMove?: (v: MapView) => void;
  /** «лететь» в точку; n — счётчик, чтобы повторный вызов в ту же точку тоже сработал */
  flyTo?: { lat: number; lon: number; zoom?: number; n: number } | null;
  /** булавка выбора точки (экран «Откуда») и нажатие на пустое место карты */
  pin?: LatLon | null;
  onMapClick?: (at: LatLon) => void;
}

/**
 * Безопасное удаление: если уйти с экрана посреди анимации приближения/flyTo, Leaflet по transitionend/кадру
 * обращается к уже удалённым слоям (`_leaflet_pos` of undefined). Останавливаем анимации и глушим их обработчики.
 */
function destroy(m: L.Map) {
  const mm = m as unknown as Record<string, unknown>;
  try {
    m.stop();
    m.off();
    mm._onZoomTransitionEnd = () => {};
    mm._catchTransitionEnd = () => {};
    mm._animateZoom = () => {};
    mm._onPanTransitionEnd = () => {};
    clearTimeout(mm._transitionEndTimer as number);
    m.remove();
  } catch { /* карта уже разобрана */ }
}

export function PlaceMap(p: Props) {
  const el = useRef<HTMLDivElement>(null);
  const map = useRef<L.Map | null>(null);
  const markers = useRef(new Map<string, L.Marker>());
  const clusters = useRef<L.Marker[]>([]);
  const meMarker = useRef<L.Marker | null>(null);
  const pinMarker = useRef<L.Marker | null>(null);
  const lineLayer = useRef<L.Polyline | null>(null);
  const cb = useRef(p);
  cb.current = p;
  const interactive = p.interactive !== false;

  /** Рисует булавки и группы под текущий масштаб. */
  const draw = () => {
    const m = map.current; if (!m) return;
    const q = cb.current;
    const size: [number, number] = q.big ? [42, 52] : [34, 42];
    for (const mk of markers.current.values()) mk.remove();
    for (const c of clusters.current) c.remove();
    markers.current.clear(); clusters.current = [];
    // группировка: сетка в пикселях; выбранные и пронумерованные остаются отдельными булавками
    const groups = new Map<string, MapPlace[]>();
    const single: MapPlace[] = [];
    for (const x of q.places) {
      if (!q.cluster || x.badge || x.id === q.selectedId) { single.push(x); continue; }
      const pt = m.latLngToContainerPoint([x.lat, x.lon]);
      const k = `${Math.floor(pt.x / CLUSTER_PX)}:${Math.floor(pt.y / CLUSTER_PX)}`;
      (groups.get(k) ?? groups.set(k, []).get(k)!).push(x);
    }
    for (const g of groups.values()) {
      if (g.length === 1) { single.push(g[0]); continue; }
      const lat = g.reduce((a, x) => a + x.lat, 0) / g.length, lon = g.reduce((a, x) => a + x.lon, 0) / g.length;
      const icon = L.divIcon({ className: '', html: `<div class="mk-cluster"><b>${g.length}</b></div>`, iconSize: [40, 40], iconAnchor: [20, 20] });
      const cm = L.marker([lat, lon], { icon, interactive, keyboard: false, zIndexOffset: 200 }).addTo(m);
      if (interactive) cm.on('click', () => m.fitBounds(L.latLngBounds(g.map((x) => [x.lat, x.lon] as L.LatLngTuple)), { padding: [60, 60], maxZoom: 18 }));
      clusters.current.push(cm);
    }
    for (const x of single) {
      const icon = L.divIcon({
        className: '',
        html: `<div class="mk${q.big ? ' big' : ''}" data-id="${esc(x.id)}">${PIN}<i><svg><use href="#i-${kindIcon(x.kind)}"/></svg></i>${x.badge ? `<b class="mk-badge">${esc(x.badge)}</b>` : ''}</div>`,
        iconSize: size, iconAnchor: [size[0] / 2, size[1] - 2],
      });
      const mk = L.marker([x.lat, x.lon], { icon, interactive, title: x.name, alt: x.name, zIndexOffset: x.badge ? 500 : x.id === q.selectedId ? 400 : 0 }).addTo(m);
      if (interactive) mk.on('click', (e) => { L.DomEvent.stopPropagation(e); cb.current.onSelect?.(x.id); });
      markers.current.set(x.id, mk);
    }
    for (const [id, mk] of markers.current) mk.getElement()?.querySelector('.mk')?.classList.toggle('sel', id === q.selectedId);
  };

  const emitMove = () => {
    const m = map.current; if (!m) return;
    const b = m.getBounds(), c = m.getCenter();
    cb.current.onMove?.({ s: b.getSouth(), w: b.getWest(), n: b.getNorth(), e: b.getEast(), lat: c.lat, lon: c.lng, zoom: m.getZoom() });
  };

  // создание карты
  useEffect(() => {
    const ini = p.initial ?? { lat: 58.5196, lon: 31.2775, zoom: 14 };
    const m = L.map(el.current!, {
      zoomControl: false, attributionControl: true,
      dragging: interactive, touchZoom: interactive, scrollWheelZoom: interactive, doubleClickZoom: interactive,
      boxZoom: interactive, keyboard: interactive,
    }).setView([ini.lat, ini.lon], ini.zoom);
    L.tileLayer(TILES, { maxZoom: 19, attribution: '© OpenStreetMap' }).addTo(m);
    map.current = m;
    m.on('moveend', () => { if (cb.current.cluster) draw(); emitMove(); });
    m.on('click', (e: L.LeafletMouseEvent) => cb.current.onMapClick?.({ lat: e.latlng.lat, lon: e.latlng.lng }));
    const ro = new ResizeObserver(() => { if (map.current) m.invalidateSize({ animate: false }); });
    ro.observe(el.current!);
    emitMove();
    return () => { ro.disconnect(); map.current = null; markers.current.clear(); clusters.current = []; meMarker.current = null; pinMarker.current = null; lineLayer.current = null; destroy(m); };
  }, []);

  // маркеры мест
  useEffect(() => { draw(); }, [p.places, p.big, p.cluster, p.selectedId]);

  // линия маршрута
  useEffect(() => {
    const m = map.current; if (!m) return;
    lineLayer.current?.remove();
    lineLayer.current = p.line && p.line.length > 1
      ? L.polyline(p.line, { color: '#b8643f', weight: 3.5, opacity: 0.85, dashArray: p.lineDashed ? '2 8' : undefined, lineCap: 'round', interactive: false }).addTo(m)
      : null;
  }, [p.line, p.lineDashed]);

  // «я»: без геопозиции точки нет
  useEffect(() => {
    const m = map.current; if (!m) return;
    if (!p.me) { meMarker.current?.remove(); meMarker.current = null; return; }
    const ll: L.LatLngTuple = [p.me.lat, p.me.lon];
    if (meMarker.current) meMarker.current.setLatLng(ll);
    else meMarker.current = L.marker(ll, {
      icon: L.divIcon({ className: '', html: `<div class="${p.big ? 'me-ring' : 'me-dot'}"></div>`, iconSize: [18, 18], iconAnchor: [9, 9] }),
      zIndexOffset: 1000, interactive: false, keyboard: false,
    }).addTo(m);
  }, [p.me?.lat, p.me?.lon, p.big]);

  // булавка выбора точки
  useEffect(() => {
    const m = map.current; if (!m) return;
    if (!p.pin) { pinMarker.current?.remove(); pinMarker.current = null; return; }
    const ll: L.LatLngTuple = [p.pin.lat, p.pin.lon];
    if (pinMarker.current) pinMarker.current.setLatLng(ll);
    else pinMarker.current = L.marker(ll, {
      icon: L.divIcon({ className: '', html: '<div class="mk-pin"><svg viewBox="0 0 34 42"><path d="M17 40S3 26 3 16a14 14 0 0 1 28 0c0 10-14 24-14 24z" fill="#a14e30" stroke="#3a2a20" stroke-width="1.8"/><circle cx="17" cy="16" r="5" fill="#fff8f1"/></svg></div>', iconSize: [38, 46], iconAnchor: [19, 44] }),
      zIndexOffset: 900, interactive: false, keyboard: false,
    }).addTo(m);
  }, [p.pin?.lat, p.pin?.lon]);

  // кадр (если карта сама кадрирует)
  useEffect(() => {
    const m = map.current; if (!m || p.autoFit === false) return;
    const pts = p.places.map((x) => [x.lat, x.lon] as L.LatLngTuple);
    const pad = p.fitPadding ?? { tl: [36, 36], br: [36, 36] };
    const fit = (b: L.LatLngTuple[]) => { if (b.length) m.fitBounds(L.latLngBounds(b), { paddingTopLeft: pad.tl, paddingBottomRight: pad.br, maxZoom: p.big ? 15 : 16, animate: false }); };
    if (!p.me) { fit(p.fitTo && p.fitTo.length > 1 ? p.fitTo : pts); return; }
    fit([[p.me.lat, p.me.lon], ...pts.slice(0, p.fitNearest ?? 3)]);
  }, [p.me?.lat, p.me?.lon, p.places.map((x) => x.id).join('|')]); // кадр — только при смене набора мест, не при смене значков

  // «лететь в точку»
  useEffect(() => {
    const m = map.current; if (!m || !p.flyTo) return;
    m.flyTo([p.flyTo.lat, p.flyTo.lon], p.flyTo.zoom ?? Math.max(m.getZoom(), 15), { duration: 0.5 });
  }, [p.flyTo?.n]);

  // выбранный маркер
  useEffect(() => {
    const m = map.current; if (!m) return;
    for (const [id, mk] of markers.current) mk.getElement()?.querySelector('.mk')?.classList.toggle('sel', id === p.selectedId);
    const sel = p.selectedId ? markers.current.get(p.selectedId) : null;
    if (sel && interactive) m.flyTo(sel.getLatLng(), Math.max(m.getZoom(), 15), { duration: 0.5 });
  }, [p.selectedId]);

  return <div ref={el} class={`${p.class ?? ''}${p.plain ? ' plain' : ''}`} />;
}
