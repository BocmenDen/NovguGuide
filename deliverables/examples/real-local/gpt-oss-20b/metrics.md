# Реальный локальный прогон: gpt-oss:20b (Ollama)

> Настоящая модель на ноутбуке пользователя (`http://localhost:11434/v1`), источники — демо-тексты из fixtures (mock-каталог).
> Внешние сервисы, шлюз orbit-llm и платные API не вызывались.

Настройки: `MaxParallelCalls=1`, таймаут вызова 420 с, таймаут запроса 1800 с, `StructuredOutput=JsonSchema`, без запасных моделей, `includeTimeline=false`. Холодный — свежий процесс сервера; «кэш фактов» — повтор того же запроса.

| Профиль | Режим | Вызовы и время по этапам | Попыток | Повторы | Ошибки JSON | Прочие сбои | LlmCalls / LlmMs / TotalMs | Слов | Блоков | Удалено предложений | Итог |
|---|---|---|---|---|---|---|---|---|---|---|---|
| short-none | холодный | extract 5× 359 с; merge 1× 21 с; outline 1× 26 с; write 1× 14 с | 8 | 0 | 0 | — | 8 / 420 с / 420 с | 58 | 1 | 0 | частичная (warnings) |
| short-none | кэш фактов | outline 1× 41 с; write 1× 15 с | 2 | 0 | 0 | — | 2 / 56 с / 56 с | 64 | 1 | 0 | частичная (warnings) |
| detailed-high | холодный | extract 5× 432 с; outline 1× 24 с; write 3× 188 с; verify 1× 15 с | 14 | 4 | 7 | — | 10 / 658 с / 658 с | 0 | 0 | 0 | ошибка 502 provider_bad_response |
| detailed-high | кэш фактов | outline 1× 20 с; write 3× 56 с | 4 | 0 | 0 | — | 4 / 76 с / 76 с | 266 | 3 | 5 | частичная (warnings) |

Факты на холодном исследовании (из лога сервера):

| Профиль | Выписано моделью | Отброшено проверкой цитат | Повторы из перекрытия | Осталось | После склейки |
|---|---|---|---|---|---|
| short-none | 46 | 0 | 0 | 46 | 34 |
| detailed-high | 23 | 1 | 0 | 22 | 22 |

`ollama ps` во время работы (уникальные строки по этой модели):

```
gpt-oss:20b    17052f91a42e    14 GB    71%/29% CPU/GPU    4096       3 minutes from now
gpt-oss:20b    17052f91a42e    14 GB    71%/29% CPU/GPU    4096       4 minutes from now
gpt-oss:20b    f38aa0c53da5    14 GB    71%/29% CPU/GPU    4096       4 minutes from now
gpt-oss:20b    f38aa0c53da5    14 GB    71%/29% CPU/GPU    4096       4 minutes from now22:52:33
gpt-oss:20b    f38aa0c53da5    14 GB    71%/29% CPU/GPU    4096       llamacpp    3 minutes from now
gpt-oss:20b    f38aa0c53da5    14 GB    71%/29% CPU/GPU    4096       llamacpp    4 minutes from now
```
