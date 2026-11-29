// Линейная зарисовка Новгорода «как гравюра»: кремлёвская стена с башнями, храмы с главками. Для пустых мест экранов.
export function NovgorodSketch({ class: cls = '' }: { class?: string }) {
  return (
    <svg class={`sketch ${cls}`} viewBox="0 0 220 90" aria-hidden="true">
      <g fill="none" stroke="currentColor" stroke-width="1.1" stroke-linecap="round" stroke-linejoin="round">
        {/* земля */}
        <path d="M2 86 H218" />
        <path d="M10 89 H70 M90 89 H150 M170 89 H210" stroke-dasharray="2 4" />
        {/* стена с зубцами */}
        <path d="M4 86 V66 H70 V86" />
        <path d="M4 66 v-3 h4 v3 h4 v-3 h4 v3 h4 v-3 h4 v3 h4 v-3 h4 v3 h4 v-3 h4 v3 h4 v-3 h4 v3 h4 v-3 h4 v3 h4 v-3 h4 v3 h2" />
        <path d="M30 86 v-8 a5 5 0 0 1 10 0 v8" />
        {/* башни */}
        <path d="M0 86 V54 H14 V86 M0 54 L7 40 L14 54 M7 40 V34" />
        <path d="M4 62 h2 M8 62 h2 M5 72 v4" />
        <path d="M60 86 V50 H76 V86 M60 50 L68 32 L76 50 M68 32 V26" />
        <path d="M66 60 h4 v6 h-4 z" />
        {/* собор с пятью главами */}
        <path d="M96 86 V56 H150 V86" />
        <path d="M96 56 q6 -8 13.5 0 q6.75 -8 13.5 0 q6.75 -8 13.5 0 q6.75 -8 13.5 0" />
        <path d="M110 86 v-14 a4 4 0 0 1 8 0 v14 M128 86 v-14 a4 4 0 0 1 8 0 v14" />
        <path d="M118 48 V40 M112 40 h12 M113 40 q5 -14 10 0 M118 26 v-4 M116 24 h4" />
        <path d="M102 50 V45 h8 v5 M103 45 q3 -9 6 0 M106 36 v-3" />
        <path d="M136 50 V45 h8 v5 M137 45 q3 -9 6 0 M140 36 v-3" />
        <path d="M118 26 q-6 -2 -5 -8" opacity=".0" />
        {/* маленький храм */}
        <path d="M172 86 V64 H200 V86" />
        <path d="M172 64 q14 -10 28 0" />
        <path d="M182 60 V54 h8 v6 M183 54 q3 -10 6 0 M186 44 v-4 M184 42 h4" />
        <path d="M183 86 v-10 a3 3 0 0 1 6 0 v10" />
        {/* деревья */}
        <path d="M84 86 v-8 M84 78 c-6 -2 -5 -12 0 -14 c5 2 6 12 0 14" />
        <path d="M160 86 v-6 M160 80 c-4 -1 -4 -9 0 -10 c4 1 4 9 0 10" />
        <path d="M210 86 v-7 M210 79 c-5 -1 -4 -10 0 -12 c4 2 5 11 0 12" />
        {/* птицы */}
        <path d="M150 20 q3 -3 6 0 q3 -3 6 0 M170 12 q2 -2 4 0 q2 -2 4 0" />
      </g>
    </svg>
  );
}
