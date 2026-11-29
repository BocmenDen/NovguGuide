# ИИ-гид по Великому Новгороду — прототип

Фото + GPS → распознавание объекта (Яндекс поиск по изображению) → сбор открытых источников →
LLM пишет карточку объекта с рассказом, врезками и историческими фото PastVu.

## Состав

| Проект | Что это |
|---|---|
| `src/NovguGuide.App` | Android-приложение (.NET MAUI, `net11.0-android`) |
| `src/NovguGuide.Core` | логика приложения: распознавание, источники, LLM-конвейер |
| `src/NovguGuide.Cli` | консольный прогон Core по фото |
| `src/NovguGuide.Sdk` | отдельная библиотека (`net9.0`, без MAUI): клиент Yandex Search API, OpenAI-совместимый LLM-клиент |
| `src/NovguGuide.Sdk.Example` | консольный пример конвейера контента на SDK |
| `src/NovguGuide.Guide` | ядро AI Guide API (`net10.0`): контракты, роли ИИ, сервисы, провайдеры, mock-данные |
| `src/NovguGuide.Guide.Onnx` | необязательный офлайн-провайдер распознавания (DINOv2-small INT8, 6 объектов) |
| `src/NovguGuide.Server` | HTTP API для студентов (ASP.NET Core, OpenAPI) — см. [src/NovguGuide.Server/README.md](src/NovguGuide.Server/README.md) |
| `tests/NovguGuide.Guide.Tests` | тесты API по SPEC §8 (без сети и ключей) |

Как устроен конвейер — в [HOW-IT-WORKS.md](HOW-IT-WORKS.md).

## Сборка

Нужно: .NET SDK 11 (с ним собираются и `net9.0`-проекты) и workload `maui-android` + Android SDK — только для приложения.

```powershell
dotnet build src/NovguGuide.Sdk.Example
dotnet build src/NovguGuide.App -f net11.0-android -c Release
```
Подписанный APK: `src/NovguGuide.App/bin/Release/net11.0-android/ru.novsu.novguguide-Signed.apk`
(подпись отладочным ключом; для публикации — своим keystore через `AndroidSigningKeyStore`).

## Ключи

В коде и в репозитории ключей нет.

- **Приложение:** при первом запуске откройте «Настройки» и введите:
  - адрес LLM-шлюза, ключ и модель (`gpt-oss-120b`), запасные модели через запятую;
  - ключ и folderId Yandex Search API;
  - ключ Tavily (необязательно).

  Ключи хранятся в защищённом хранилище устройства (SecureStorage).
- **Для демо-сборки** можно положить `src/NovguGuide.App/Resources/Raw/secrets.json` — он подхватится при
  первом запуске. Файл в `.gitignore`, в публичные сборки его не класть.
- **Консоль (Cli, Sdk.Example):** скопируйте `secrets.example.json` → `secrets.json` в корень и заполните.
  Файл в `.gitignore`.

| Поле | Откуда |
|---|---|
| `yandex_api_key`, `yandex_folder_id` | Yandex Cloud: сервисный аккаунт с ролью `search-api.executor`, API-ключ с областью `yc.search-api.execute` |
| `llm_base_url`, `llm_api_key`, `llm_model`, `llm_fallback_models` | любой OpenAI-совместимый `/chat/completions` с поддержкой tools |
| `tavily_api_key` | tavily.com, бесплатный тариф (необязательно) |
