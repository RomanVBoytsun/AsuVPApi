# AsuVPApi — изменения для более безопасного интеграционного обмена

## Изменения

- В типизированном клиенте **автоматические повторы отключены для POST/PUT/PATCH/DELETE**; безопасные методы продолжают использовать resilience policy. Код, вызывающий `SendAsync`, должен сам управлять повторами и идемпотентностью.
- Обработчик Bearer не переотправляет запрос автоматически при 401, даже если он содержит тело: сбрасывает кеш, возвращает 401. Последующий запрос получит новый токен.
- `/api/v1/telemetry` принимает обязательный стабильный `Id` (UUID сообщения) от отправителя. **Новый** запрос -> HTTP 201; идентичный повтор -> HTTP 200; повтор с тем же `Id`, но другими данными -> HTTP 409. Гонка повторов защищена первичным ключом PostgreSQL. Идентификатор должен сохраняться между попытками передачи, включая рестарты отправителя.
- Для POST телеметрии требуется роль Keycloak `asu_telemetry_writer`, для GET `/api/v1/system-check` — `asu_system_client`; чтение телеметрии продолжает требовать `asu_telemetry_reader`.
- Удален небезопасный endpoint Password Grant `/api/v1/auth/login`. Вход операторов: напрямую в Keycloak через Authorization Code + PKCE.
- HTTPS metadata обязательно вне `Development`. Swagger отображается только в `Development` при `Swagger:Enabled=true`.
- Для локального Keycloak по HTTP явно установите `Keycloak:RequireHttpsMetadata=false` (переменная окружения `Keycloak__RequireHttpsMetadata=false`). По умолчанию требуется HTTPS; HTTPS сайта IIS настраивается независимо.
- Конфигурация больше не содержит примеры паролей и client secret. Внедрен раздельный health: `/health/live` и `/health/ready`.
- Удалена отправка текста внутренних исключений клиенту. Добавлены ограничение диагностического HTTP-тела ошибки и индекс для телеметрии.

## Обязательные настройки перед запуском

Все значения ниже — примеры имен переменных окружения; установите реальные значения через секрет-хранилище/среду развертывания:

```text
ASPNETCORE_ENVIRONMENT=Production
Keycloak__Authority=https://<trusted-keycloak>/realms/<realm>
Keycloak__Audience=asu-upper-api
Asu__Upper__BaseAddress=https://<trusted-upper-asu>
Asu__Upper__Keycloak__BaseUrl=https://<trusted-keycloak>
Asu__Upper__Keycloak__Realm=<realm>
Asu__Upper__Keycloak__ClientId=<machine-client-id>
Asu__Upper__Keycloak__ClientSecret=<secret-from-vault>
ConnectionStrings__Postgres=Host=<db>;Database=<db>;Username=<user>;Password=<secret>;SSL Mode=VerifyFull;Root Certificate=<ca-file>
```

Назначьте разрешенным сервисным учетным записям роли `asu_telemetry_writer` и/или `asu_system_client`; добавьте их в claim `realm_access.roles`. Убедитесь, что у JWT верны `issuer` и `audience`. В кластере все реплики должны использовать общую PostgreSQL.

Примените миграции EF Core (`dotnet ef database update --project samples/AsuVPApi.Sample`), сделайте резервную копию БД перед применением миграции на продуктиве.

## Пример передачи телеметрии

```json
{
  "id": "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee",
  "meterId": "meter-001",
  "timestamp": "2026-11-12T12:00:00Z",
  "value": 12.5
}
```

Стабильный `id` выдается отправителем один раз на новое измерение и сохраняется для повторов. Если неизвестно, была ли операция выполнена, отправитель повторяет **тот же** payload с **тем же** `id` после возобновления связи. Не формируйте новый UUID при каждой попытке доставки.

## Ограничения промышленного применения

Этот патч **не реализует** долговременную очередь исходящих сообщений (Outbox), гарантированную доставку, телеметрический мониторинг и механизм разрешения конфликтов при разных источниках данных. Их необходимо обеспечить на уровне интеграционной системы и проверить нагрузочными и отказными испытаниями перед вводом в промышленную эксплуатацию. HTTP без отдельной инженерной оценки нельзя использовать как контур противоаварийной защиты или управления, требующий функциональной безопасности.

**Проверка:** `dotnet test AsuVPApi.sln` проверяет текущие маршруты, роли JWT, отклонение недействительных токенов, liveness и readiness при доступности и отказах зависимостей. Тесты используют отдельный ключ подписи JWT и подставные проверки зависимостей: локальные Keycloak/PostgreSQL и реальные секреты для них не требуются. Подключение к настоящим зависимостям проверяется отдельно через `/health/ready`.

## Локальный IIS и readiness

Сайт `AsuVPApi` использует HTTPS на `https://localhost:8443`. Локальная PostgreSQL для API размещена в отдельном контейнере `postgres-asuvp` (образ `postgres:18.7`) на `127.0.0.1:5601`, база `asuvpapi`, постоянный том `postgres-asuvp-api-18-data`, подключённый к `/var/lib/postgresql`. Контейнер имеет политику перезапуска `unless-stopped`. Контейнер `keycloak-postgres` принадлежит Keycloak и для телеметрии не используется.

Если Docker был остановлен, запустите Docker и проверьте `docker start postgres-asuvp`. Настройки подключения находятся в конфигурации IIS, секреты не копируются в репозиторий. Для новой пустой БД задайте `ConnectionStrings__Postgres` в окружении и выполните `dotnet ef database update --project samples/AsuVPApi.Sample`.

`GET /health/ready` возвращает JSON с полями `status` и `checks` (`Postgres_DB`, `Keycloak_Availability`), без исключений и секретов. При отказе зависимости ответ остаётся `503`, при исправных зависимостях — `200`. `GET /health/live` не зависит от БД и Keycloak.
