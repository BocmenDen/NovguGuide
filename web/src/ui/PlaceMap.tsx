// Leaflet-карта в стиле бумаги: тайлы с сепией, маркеры-булавки по kind, «я», необязательная линия маршрута.
import { useEffect, useRef } from 'preact/hooks';
import L from 'leaflet';
import 'leaflet/dist/leaflet.css';
import type { LatLon } from '../api/types';
import { kindIcon } from './kinds';

export interface MapPlace { id: string; kind: string; lat: number; lon: number; name: string; badge?: string | null }

const PIN = '<svg viewBox="0 0 34 42"><path d="M17 40S3 26 3 16a14 14 0 0 1 28 0c0 10-14 24-14 24z" fill="#fbf6ee" stroke="#3a2a20" stroke-width="1.8"/></svg>';
const TILES = 'https://tile.openstreetmap.org/{z}/{x}/{y}.png'; // только для беты; к показу — свой источник
const esc = (s: string) => s.replace(/[&<>"]/g, (c) => `&#${c.charCodeAt(0)};`);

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
  const meMarker = useRef<L.Marker | null>(null);
  const lineLayer = useRef<L.Polyline | null>(null);
  const onSelect = useRef(p.onSelect);
  onSelect.current = p.onSelect;
  const interactive = p.interactive !== false;

  // создание карты
  useEffect(() => {
    const m = L.map(el.current!, {
      zoomControl: false, attributionControl: true,
      dragging: interactive, touchZoom: interactive, scrollWheelZoom: interactive, doubleClickZoom: interactive,
      boxZoom: interactive, keyboard: interactive,
    }).setView([58.5196, 31.2775], 14);
    L.tileLayer(TILES, { maxZoom: 19, attribution: '© OpenStreetMap' }).addTo(m);
    map.current = m;
    const ro = new ResizeObserver(() => { if (map.current) m.invalidateSize({ animate: false }); });
    ro.observe(el.current!);
    return () => { ro.disconnect(); map.current = null; markers.current.clear(); meMarker.current = null; lineLayer.current = null; destroy(m); };
  }, []);

  // маркеры мест
  useEffect(() => {
    const m = map.current; if (!m) return;
    const size: [number, number] = p.big ? [42, 52] : [34, 42];
    for (const mk of markers.current.values()) mk.remove();
    markers.current.clear();
    for (const x of p.places) {
      const icon = L.divIcon({
        className: '',
        html: `<div class="mk${p.big ? ' big' : ''}" data-id="${esc(x.id)}">${PIN}<i><svg><use href="#i-${kindIcon(x.kind)}"/></svg></i>${x.badge ? `<b class="mk-badge">${esc(x.badge)}</b>` : ''}</div>`,
        iconSize: size, iconAnchor: [size[0] / 2, size[1] - 2],
      });
      const mk = L.marker([x.lat, x.lon], { icon, interactive, title: x.name, alt: x.name, zIndexOffset: x.badge ? 500 : 0 }).addTo(m); // с номером — поверх
      if (interactive) mk.on('click', () => onSelect.current?.(x.id));
      markers.current.set(x.id, mk);
    }
    for (const [id, mk] of markers.current) mk.getElement()?.querySelector('.mk')?.classList.toggle('sel', id === p.selectedId);
  }, [p.places, p.big]);

  // линия маршрута
  useEffect(() => {
    const m = map.current; if (!m) return;
    lineLayer.current?.remove();
    lineLayer.current = p.line && p.line.length > 1
      ? L.polyline(p.line, { color: '#b8643f', weight: 3.5, opacity: 0.85, dashArray: p.lineDashed ? '2 8' : undefined, lineCap: 'round', interactive: false }).addTo(m)
      : null;
  }, [p.line, p.lineDashed]);

  // «я» и кадр
  useEffect(() => {
    const m = map.current; if (!m) return;
    const pts = p.places.map((x) => [x.lat, x.lon] as L.LatLngTuple);
    const pad = p.fitPadding ?? { tl: [36, 36], br: [36, 36] };
    const fit = (b: L.LatLngTuple[]) => { if (b.length) m.fitBounds(L.latLngBounds(b), { paddingTopLeft: pad.tl, paddingBottomRight: pad.br, maxZoom: p.big ? 15 : 16, animate: false }); };
    if (!p.me) { fit(p.fitTo && p.fitTo.length > 1 ? p.fitTo : pts); return; }
    const ll: L.LatLngTuple = [p.me.lat, p.me.lon];
    if (meMarker.current) meMarker.current.setLatLng(ll);
    else meMarker.current = L.marker(ll, {
      icon: L.divIcon({ className: '', html: `<div class="${p.big ? 'me-ring' : 'me-dot'}"></div>`, iconSize: [18, 18], iconAnchor: [9, 9] }),
      zIndexOffset: 1000, interactive: false, keyboard: false,
    }).addTo(m);
    fit([ll, ...pts.slice(0, p.fitNearest ?? 3)]);
  }, [p.me?.lat, p.me?.lon, p.places.map((x) => x.id).join('|')]); // кадр — только при смене набора мест, не при смене значков

  // выбранный маркер
  useEffect(() => {
    const m = map.current; if (!m) return;
    for (const [id, mk] of markers.current) mk.getElement()?.querySelector('.mk')?.classList.toggle('sel', id === p.selectedId);
    const sel = p.selectedId ? markers.current.get(p.selectedId) : null;
    if (sel && interactive) m.flyTo(sel.getLatLng(), Math.max(m.getZoom(), 15), { duration: 0.5 });
  }, [p.selectedId]);

  return <div ref={el} class={`${p.class ?? ''}${p.plain ? ' plain' : ''}`} />;
}
