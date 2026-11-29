// Витрина форм блоков для #/lab: в реальном примере есть только text и timeline, а рендер нужно проверить на всех 7 формах
// и 5 видах extras. Тексты — явные заглушки «пример формы», в справку не попадают.
import type { Block, BlockItem, Photo } from '../api/types';

const photo: Photo = {
  url: 'https://upload.wikimedia.org/wikipedia/commons/thumb/f/f3/%D0%92%D0%BD%D0%B5%D1%88%D0%BD%D0%B8%D0%B9_%D0%B2%D0%B8%D0%B4_%D0%93%D1%80%D0%B0%D0%BD%D0%BE%D0%B2%D0%B8%D1%82%D0%BE%D0%B9_%D0%BF%D0%B0%D0%BB%D0%B0%D1%82%D1%8B.jpg/640px-%D0%92%D0%BD%D0%B5%D1%88%D0%BD%D0%B8%D0%B9_%D0%B2%D0%B8%D0%B4_%D0%93%D1%80%D0%B0%D0%BD%D0%BE%D0%B2%D0%B8%D1%82%D0%BE%D0%B9_%D0%BF%D0%B0%D0%BB%D0%B0%D1%82%D1%8B.jpg',
  page: null, caption: 'Пример фото', author: 'Wikimedia Commons', license: 'Public domain', year: null, verified: true,
};
const item = (p: Partial<BlockItem>): BlockItem => ({ title: '', text: '', date: null, value: null, answer: null, mark: 'fact', photo: null, ...p });
const block = (id: string, form: Block['form'], items: BlockItem[], extra: Partial<Block> = {}): Block => ({
  id, title: `Форма «${form}»`, forYou: null, form, text: 'Пример формы: вступление блока со сноской [1].', look: [], items, extras: [], photos: [], ...extra,
});

export const DEMO_BLOCKS: Block[] = [
  block('d-text', 'text', [item({ title: 'Подзаголовок', text: 'Обычный абзац [2].' }), item({ text: 'Предание о постройке.', mark: 'tradition' })]),
  block('d-cards', 'cards', [item({ title: 'Карточка 1', text: 'С фото.', photo }), item({ title: 'Карточка 2', text: 'Версия.', mark: 'hypothesis', photo })]),
  block('d-timeline', 'timeline', [item({ date: '1433', text: 'Событие [1].' }), item({ date: 'XVII век', text: 'Ещё событие.', mark: 'hypothesis' })]),
  block('d-glossary', 'glossary', [item({ title: 'Нервюра', text: 'Ребро свода.' }), item({ title: 'Руст', text: 'Обработка камня.' })]),
  block('d-numbers', 'numbers', [item({ value: '1433', text: 'год закладки' }), item({ value: '3', text: 'этажа' })]),
  block('d-quote', 'quote', [item({ title: 'Летописец', text: 'Пример цитаты из источника.' })]),
  block('d-tasks', 'tasks', [item({ title: 'Найди на фасаде', text: 'Сколько стрельчатых окон?', answer: 'Пример ответа' })]),
  block('d-extras', 'text', [], {
    title: 'Вставки extras', forYou: 'Архитектура', look: ['фасад', 'своды'], photos: [photo],
    extras: [
      { type: 'quote', text: 'Пример цитаты-вставки.', who: 'Автор' },
      { type: 'number', value: '1433 год', caption: 'Пример числа' },
      { type: 'compare', leftTitle: 'Слева', left: 'Одна версия.', rightTitle: 'Справа', right: 'Другая версия.' },
      { type: 'riddle', text: 'Пример загадки?', answer: 'Отгадка' },
      { type: 'then_now', caption: 'Пример «тогда и сейчас»', then: { ...photo, year: 1972, verified: false }, now: photo },
    ],
  }),
];
