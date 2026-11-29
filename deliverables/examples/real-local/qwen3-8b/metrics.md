# Реальный локальный прогон: qwen3:8b (Ollama)

> Настоящая модель на ноутбуке пользователя (`http://localhost:11434/v1`), источники — демо-тексты из fixtures (mock-каталог).
> Внешние сервисы, шлюз orbit-llm и платные API не вызывались.

Настройки: `MaxParallelCalls=1`, таймаут вызова 420 с, таймаут запроса 1800 с, `StructuredOutput=JsonSchema`, без запасных моделей, `includeTimeline=false`. Холодный — свежий процесс сервера; «кэш фактов» — повтор того же запроса.

| Профиль | Режим | Вызовы и время по этапам | Попыток | Повторы | Ошибки JSON | Прочие сбои | LlmCalls / LlmMs / TotalMs | Слов | Блоков | Удалено предложений | Итог |
|---|---|---|---|---|---|---|---|---|---|---|---|
| detailed-high | холодный | extract 5× 803 с; merge 1× 23 с; outline 1× 263 с; write 3× 223 с | 11 | 1 | 1 | — | 10 / 1313 с / 1313 с | 229 | 3 | 4 | полная |
| detailed-high | кэш фактов | outline 1× 73 с; write 3× 239 с; verify 1× 117 с | 5 | 0 | 0 | — | 5 / 429 с / 429 с | 290 | 3 | 2 | полная |
| short-none | холодный | extract 5× 660 с; merge 1× 24 с; outline 1× 106 с; write 1× 63 с; verify 1× 56 с | 9 | 0 | 0 | — | 9 / 909 с / 909 с | 94 | 2 | 0 | полная |
| short-none | кэш фактов | outline 1× 58 с; write 1× 59 с | 2 | 0 | 0 | — | 2 / 117 с / 117 с | 99 | 2 | 0 | полная |
| medium-medium | холодный | extract 5× 759 с; merge 1× 24 с; outline 1× 136 с; write 1× 125 с; verify 1× 294 с; rewrite 1× 269 с | 11 | 1 | 1 | — | 10 / 1608 с / 1608 с | 147 | 3 | 2 | полная |
| medium-medium | кэш фактов | outline 1× 103 с; write 1× 101 с | 2 | 0 | 0 | — | 2 / 204 с / 204 с | 198 | 3 | 1 | полная |

Факты на холодном исследовании (из лога сервера):

| Профиль | Выписано моделью | Отброшено проверкой цитат | Повторы из перекрытия | Осталось | После склейки |
|---|---|---|---|---|---|
| detailed-high | 48 | 0 | 0 | 48 | 35 |
| short-none | 48 | 0 | 0 | 48 | 35 |
| medium-medium | 49 | 0 | 0 | 49 | 36 |

`ollama ps` во время работы (уникальные строки по этой модели):

```
qwen3:8b    500a1f067a9f    6.0 GB    30%/70% CPU/GPU    4096       llamacpp    2 minutes from now
qwen3:8b    500a1f067a9f    6.0 GB    30%/70% CPU/GPU    4096       llamacpp    3 minutes from now
qwen3:8b    500a1f067a9f    6.0 GB    30%/70% CPU/GPU    4096       llamacpp    3 minutes from now23:04:48
qwen3:8b    500a1f067a9f    6.0 GB    30%/70% CPU/GPU    4096       llamacpp    39 seconds from now
qwen3:8b    500a1f067a9f    6.0 GB    30%/70% CPU/GPU    4096       llamacpp    4 minutes from now
qwen3:8b    500a1f067a9f    6.0 GB    30%/70% CPU/GPU    4096       llamacpp    About a minute from now
```
