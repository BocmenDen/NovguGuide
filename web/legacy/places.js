/* Общие данные и помощники карты для главной и страницы карты */
const PLACES=[
  {n:"Новгородский кремль",s:"XV век · крепость",ll:[58.5213,31.2755],i:"fort"},
  {n:"Софийский собор",s:"XI век · храм",ll:[58.5225,31.2741],i:"church"},
  {n:"Памятник «Тысячелетие России»",s:"1862 · монумент",ll:[58.5209,31.2756],i:"star"},
  {n:"Ярославово дворище",s:"XII–XVII вв. · ансамбль",ll:[58.5183,31.2848],i:"museum"},
  {n:"Церковь Спаса Преображения на Ильине",s:"1374 · фрески Феофана Грека",ll:[58.5177,31.2893],i:"church"},
  {n:"Церковь Спаса на Нередице",s:"1198 · храм",ll:[58.4945,31.3035],i:"church"},
  {n:"Юрьев монастырь",s:"XII век · монастырь",ll:[58.4869,31.2843],i:"church"},
  {n:"Музей «Витославлицы»",s:"деревянное зодчество",ll:[58.4913,31.2766],i:"museum"},
  {n:"Антониев монастырь",s:"XII век · монастырь",ll:[58.5401,31.2882],i:"church"}
];
const DEFAULT_LL=[58.5196,31.2775]; // центр Новгорода, если геолокация недоступна

const PIN_SVG='<svg viewBox="0 0 34 42"><path d="M17 40S3 26 3 16a14 14 0 0 1 28 0c0 10-14 24-14 24z" fill="#fbf6ee" stroke="#3a2a20" stroke-width="1.8"/></svg>';

function fmtDist(m){return m<1000?`${Math.round(m/10)*10} м`:`${(m/1000).toFixed(1).replace('.',',')} км`}

/* Создаёт карту с объектами. opts.interactive=false — статичное превью */
function createOttiskMap(el,opts={}){
  const interactive=opts.interactive!==false;
  const map=L.map(el,{
    zoomControl:false,attributionControl:true,
    dragging:interactive,touchZoom:interactive,scrollWheelZoom:interactive,
    doubleClickZoom:interactive,boxZoom:interactive,keyboard:interactive,tap:interactive
  }).setView(DEFAULT_LL,14);
  L.tileLayer('https://tile.openstreetmap.org/{z}/{x}/{y}.png',{maxZoom:19,attribution:'© OpenStreetMap'}).addTo(map);

  const places=PLACES.map(p=>({...p}));
  places.forEach(p=>{
    p.m=L.marker(p.ll,{interactive,icon:L.divIcon({className:'',html:`<div class="mk">${PIN_SVG}<i><svg><use href="#i-${p.i}"/></svg></i></div>`,iconSize:[34,42],iconAnchor:[17,40],popupAnchor:[0,-36]})}).addTo(map);
    if(interactive&&opts.onSelect)p.m.on('click',()=>opts.onSelect(p));
    else if(interactive)p.m.bindPopup(()=>`<b>${p.n}</b>${p.s}${p.d!=null?`<br><span class="pd">${fmtDist(p.d)} от тебя</span>`:''}`);
  });

  let me=null;
  const meIcon=L.divIcon({className:'',html:'<div class="me"></div>',iconSize:[18,18],iconAnchor:[9,9]});
  function setMe(ll,real){
    if(me)me.setLatLng(ll);else me=L.marker(ll,{icon:meIcon,zIndexOffset:1000,interactive:false}).addTo(map);
    const from=L.latLng(ll);
    places.forEach(p=>p.d=from.distanceTo(p.ll));
    const near=[...places].sort((a,b)=>a.d-b.d).slice(0,opts.fitNearest||3);
    map.fitBounds(L.latLngBounds([ll,...near.map(p=>p.ll)]),{padding:[36,36],maxZoom:16,...(opts.fitOptions||{})});
    opts.onLocate&&opts.onLocate(real,places);
  }
  function locate(){
    if(!navigator.geolocation){setMe(DEFAULT_LL,false);return}
    navigator.geolocation.getCurrentPosition(
      pos=>setMe([pos.coords.latitude,pos.coords.longitude],true),
      ()=>setMe(DEFAULT_LL,false),
      {enableHighAccuracy:true,timeout:7000,maximumAge:60000}
    );
  }
  locate();
  return {map,places,locate};
}
