// Блок рассказа: заголовок, текст, items по form (7 форм), extras (5 видов), «что посмотреть», фото.
import { useState } from 'preact/hooks';
import type { Block, BlockItem, Extra } from '../api/types';
import { Bubble, Ottis } from '../ui/Ottis';
import { label, MarkTag, PhotoView, Rich } from './bits';
import { t } from '../i18n';

export function BlockView({ block }: { block: Block }) {
  return (
    <article class="block" id={`block-${block.id}`}>
      <header class="block-head">
        <h2 class="h2">{label(block.title)}</h2>
        {block.forYou && <span class="foryou">{t('story.forYou', { x: block.forYou })}</span>}
      </header>
      <Rich text={block.text} />
      {block.items.length > 0 && <Items form={block.form} items={block.items.map((i) => ({ ...i, title: label(i.title) ?? '' }))} />}
      {block.extras.map((e, i) => <ExtraView key={i} e={e} />)}
      {block.look.length > 0 && (
        <div class="look">
          <b>{t('story.look')}</b>
          <div class="chips">{block.look.map((l) => <span key={l} class="chip static">{l}</span>)}</div>
        </div>
      )}
      {block.photos.length > 0 && (
        <div class={`block-photos n${Math.min(block.photos.length, 3)}`}>
          {block.photos.map((p) => <PhotoView key={p.url} photo={p} />)}
        </div>
      )}
    </article>
  );
}

function Items({ form, items }: { form: Block['form']; items: BlockItem[] }) {
  switch (form) {
    case 'timeline':
      return (
        <ol class="f-timeline">
          {items.map((i, k) => (
            <li key={k}><time>{i.date ?? i.title}</time><div>{i.title && i.date && <b>{i.title}</b>}<Rich text={i.text} /><MarkTag mark={i.mark} /></div></li>
          ))}
        </ol>
      );
    case 'cards':
      return (
        <div class="f-cards">
          {items.map((i, k) => (
            <div key={k} class="f-card card">
              {i.photo && <PhotoView photo={i.photo} caption={false} />}
              <div class="f-card-body">{i.title && <b class="h3">{i.title}</b>}<Rich text={i.text} /><MarkTag mark={i.mark} /></div>
            </div>
          ))}
        </div>
      );
    case 'glossary':
      return (
        <dl class="f-glossary">
          {items.map((i, k) => <div key={k}><dt>{i.title}</dt><dd><Rich text={i.text} /><MarkTag mark={i.mark} /></dd></div>)}
        </dl>
      );
    case 'numbers':
      return (
        <div class="f-numbers">
          {items.map((i, k) => <div key={k} class="f-number"><b>{i.value ?? i.title}</b><Rich text={i.text} /><MarkTag mark={i.mark} /></div>)}
        </div>
      );
    case 'quote':
      return (
        <>{items.map((i, k) => <blockquote key={k} class="f-quote"><Rich text={i.text} />{i.title && <cite>— {i.title}</cite>}<MarkTag mark={i.mark} /></blockquote>)}</>
      );
    case 'tasks':
      return (
        <ol class="f-tasks">
          {items.map((i, k) => (
            <li key={k}>
              {i.title && <b>{i.title}</b>}<Rich text={i.text} />
              {i.answer && <details><summary>{t('story.answer')}</summary><p>{i.answer}</p></details>}
            </li>
          ))}
        </ol>
      );
    default: // text
      return <div class="f-text">{items.map((i, k) => <div key={k}>{i.title && <b>{i.title}</b>}<Rich text={i.text} /><MarkTag mark={i.mark} />{i.photo && <PhotoView photo={i.photo} />}</div>)}</div>;
  }
}

function ExtraView({ e }: { e: Extra }) {
  switch (e.type) {
    case 'quote':
      return <blockquote class="x-quote"><Rich text={e.text} />{label(e.who) && <cite>— {label(e.who)}</cite>}</blockquote>;
    case 'number':
      return <div class="x-number"><b>{e.value}</b>{label(e.caption) && <span>{label(e.caption)}</span>}</div>;
    case 'compare':
      return (
        <div class="x-compare">
          <div><b>{label(e.leftTitle) ?? t('story.one')}</b><Rich text={e.left} /></div>
          <div><b>{label(e.rightTitle) ?? t('story.other')}</b><Rich text={e.right} /></div>
        </div>
      );
    case 'riddle':
      return <div class="x-riddle"><b>{t('story.riddle')}</b><Rich text={e.text} /><details><summary>{t('story.answer')}</summary><Rich text={e.answer} /></details></div>;
    case 'then_now':
      return <ThenNow e={e} />;
    default:
      return null;
  }
}

function ThenNow({ e }: { e: Extract<Extra, { type: 'then_now' }> }) {
  const [open, setOpen] = useState(false);
  const [now, setNow] = useState(false);
  if (!open) {
    return (
      <button type="button" class="x-thennow-ask" onClick={() => setOpen(true)}>
        <Ottis mode="bob" width={58} />
        <Bubble tail="left" delay={0}>{t('story.thenNowAsk')}</Bubble>
      </button>
    );
  }
  const shown = now ? e.now : e.then;
  return (
    <div class="x-thennow">
      <div class="seg" role="tablist">
        <button type="button" role="tab" aria-selected={!now} onClick={() => setNow(false)}>{t('story.then')}{e.then.year ? ` · ${e.then.year}` : ''}</button>
        <button type="button" role="tab" aria-selected={now} onClick={() => setNow(true)}>{t('story.now')}</button>
      </div>
      <PhotoView key={shown.url} photo={shown} />
      {e.caption && <p class="ink-2 small">{e.caption}</p>}
    </div>
  );
}
