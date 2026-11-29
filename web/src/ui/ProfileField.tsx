// Одно поле профиля по описанию из /profile/schema: чипы (select / multiSelect / boolean) или пресеты + ползунок (integer).
import type { Profile, SchemaField } from '../api/types';
import { fmtMin } from '../i18n';
import { t } from '../i18n';

type Value = Profile[keyof Profile];

export function ProfileField({ f, value, onChange }: { f: SchemaField; value: Value; onChange: (v: Value) => void }) {
  return (
    <fieldset class="field">
      <legend class="h3">{f.label}{f.type === 'multiSelect' && <small class="muted">{t('common.upTo', { n: f.max })}</small>}</legend>
      {f.type === 'multiSelect' && (
        <div class="chips">
          {f.options.map((o) => {
            const cur = (value as string[]) ?? [];
            const on = cur.includes(o.value);
            const toggle = () => onChange((on ? cur.filter((x) => x !== o.value) : [...cur, o.value].slice(-f.max)) as Value);
            return <button key={o.value} type="button" class="chip" aria-pressed={on} onClick={toggle}>{o.label}</button>;
          })}
        </div>
      )}
      {f.type === 'select' && f.name === 'language' && (
        <div class="seg lang-seg" role="radiogroup" aria-label={f.label}>
          {f.options.map((o) => (
            <button key={o.value} type="button" role="radio" aria-checked={value === o.value} onClick={() => onChange(o.value as Value)}>{o.value === 'en' ? 'English' : 'Русский'}</button>
          ))}
        </div>
      )}
      {f.type === 'select' && f.name !== 'language' && (
        <div class="chips">
          {f.options.map((o) => (
            <button key={o.value} type="button" class="chip" aria-pressed={value === o.value} onClick={() => onChange(o.value as Value)}>{o.label}</button>
          ))}
        </div>
      )}
      {f.type === 'boolean' && (
        <div class="chips">
          <button type="button" class="chip" aria-pressed={value === false} onClick={() => onChange(false)}>{t('common.no')}</button>
          <button type="button" class="chip" aria-pressed={value === true} onClick={() => onChange(true)}>{t('common.yes')}</button>
        </div>
      )}
      {f.type === 'integer' && (
        <>
          <div class="chips">
            {(f.presets ?? []).map((n) => (
              <button key={n} type="button" class="chip" aria-pressed={value === n} onClick={() => onChange(n)}>{fmtMin(n)}</button>
            ))}
          </div>
          <input class="range" type="range" min={f.min} max={f.max} step={15} value={value as number} aria-label={f.label}
            onInput={(e) => onChange(Number(e.currentTarget.value))} />
          <p class="ink-2 small">{fmtMin(value as number)}</p>
        </>
      )}
    </fieldset>
  );
}

export { fmtMin } from '../i18n';
