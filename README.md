# AsuVPApi

API обмена телеметрией на ASP.NET Core 8 с PostgreSQL и авторизацией Keycloak, а также типизированная клиентская библиотека для межсистемного обмена.

## Структура

- `src/AsuVPApi` — HTTP-клиент, получение и кеширование сервисного JWT, политики устойчивости.
- `samples/AsuVPApi.Sample` — API, модель телеметрии и миграции PostgreSQL.
- `tests/AsuVPApi.Tests` — автоматические тесты.

## Сборка и тесты

Требуется .NET SDK 8 или совместимый более новый SDK.

```powershell
dotnet restore AsuVPApi.sln
dotnet build AsuVPApi.sln -c Release --no-restore
dotnet test AsuVPApi.sln -c Release --no-build
```

Автоматические тесты JWT и readiness изолированы от локальных Keycloak и PostgreSQL. Реальные зависимости проверяются через `/health/ready`.

## Настройка и запуск

Задайте параметры Keycloak, верхнего API и строку подключения PostgreSQL через переменные окружения или локальную конфигурацию. Реальные секреты не добавляйте в Git. Список настроек и порядок применения миграций приведены в [README-PRODUCTION.md](README-PRODUCTION.md).

```powershell
dotnet run --project samples/AsuVPApi.Sample
```

Swagger доступен по `/swagger` только при `ASPNETCORE_ENVIRONMENT=Development` и `Swagger__Enabled=true`. HTTPS для метаданных Keycloak требуется по умолчанию; локальный HTTP включается явно через `Keycloak__RequireHttpsMetadata=false`.

## Методы

| Метод | Назначение | Realm-роль JWT |
|---|---|---|
| `GET /health/live` | Проверка запуска | Не требуется |
| `GET /health/ready` | Проверка PostgreSQL и Keycloak | Не требуется |
| `GET /api/v1/hello` | Проверка пользовательского доступа | `asu_telemetry_reader` |
| `GET /api/v1/system-check` | Проверка сервисного доступа | `asu_system_client` |
| `GET /api/v1/telemetry` | Последние 10 записей | `asu_telemetry_reader` |
| `POST /api/v1/telemetry` | Идемпотентная запись показания | `asu_telemetry_writer` |

JWT должен иметь аудиторию `asu-upper-api` (либо значение `Keycloak:Audience` из конфигурации). В Swagger вставляйте готовый `access_token` через Authorize без префикса Bearer.

Локальный realm — `asuvp`. Адрес выдачи токенов: `http://localhost:8080/realms/asuvp/protocol/openid-connect/token`.

`tests/test-realm.json` — пример тестового realm со статическим тестовым секретом, не конфигурация работающего IIS. Не импортируйте его поверх настроенного realm.
