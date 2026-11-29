// Заглушка для разделов следующих этапов (Поиск, Сохранённое, справка, маршрут, поиск по фото).
import { Bubble, Ottis } from '../ui/Ottis';
import { TopBar } from '../ui/TopBar';

export function Stub({ title, text }: { title: string; text: string }) {
  return (
    <main class="screen">
      <TopBar title={title} flat />
      <div class="state">
        <Bubble delay={0.4}>{text}</Bubble>
        <Ottis mode="stamp" width={96} />
      </div>
    </main>
  );
}
