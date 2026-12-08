# AsuVPApi

API получения договоров SLP и обмена телеметрией на ASP.NET Core 10 LTS с SQL Server, PostgreSQL и авторизацией Keycloak, а также типизированная клиентская библиотека для межсистемного обмена.

Чтение финансовых операций договоров из ASUVP_RAT: [метод, параметры и права подключения](docs/contract-transactions.md).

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

## Договоры SLP и прикладные права

| Метод | Назначение | Доступ |
|---|---|---|
| `GET /api/v1/agreements?type=client` | Организации перевозок (`AGREEMENT-TEO`) | JWT + `contracts.client.view` |
| `GET /api/v1/agreements?type=partner` | С экспедиторами (`AGREEMENT-CARRIER`) | JWT + `contracts.partner.view` |
| `GET /api/v1/access/me` | Прикладные права текущего пользователя | JWT с subject |
| `GET /api/v1/admin/access/` | Матрица прав и настроенные пользователи | Настроенный администратор |
| `POST /api/v1/admin/access/{userId}` | Сохранение прав с проверкой версии | Настроенный администратор |

`GET contracts` возвращает массив с прежними полями карточки, включая `dateBeg`, `dateEnd`, `dateStop`.
Недопустимый тип — 400; отсутствующий/неверный JWT — 401; недостаточно прав — 403;
недоступная SLP — 503. В ответ не включаются SQL-ошибки и параметры подключения.
API проверяет права самостоятельно, в том числе при прямом вызове без ASUVPApp.
Все ответы договоров и прав имеют `Cache-Control: no-store`.

Подключение SQL Server: `ConnectionStrings:SLP` через переменные окружения или
исключённый из Git и публикации `samples/AsuVPApi.Sample/appsettings.Local.json`.
Для локального IIS: `Server=(local);Database=SLP;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;Application Name=AsuVPApi`.
Для промышленного сервера настройте доверенный SQL-сертификат и `TrustServerCertificate=False`.
Учётной записи пула API нужны только SELECT на пять таблиц:
`dbo.Document`, `dbo.Agreement`, `dbo.Template`, `NSI.Reference`, `dbo.Company`.
`/health/ready` включает `SLP_DB` и проверяет подключение и права чтения этих таблиц.

`AccessControl:Users` (Id/Name/Username) и `AccessControl:AdministratorUserIds` перенесены из ASUVPApp
в конфигурацию API. Администраторы сопоставляются по проверенному JWT subject.
Назначения пока хранятся в памяти API и сбрасываются при его перезапуске.
POST прав принимает `{ "version": 0, "permissions": { ... } }`; состав ресурсов должен быть полным.
ASUVPApp проверяет CSRF перед передачей POST в API; API использует только Bearer-аутентификацию.

Финансовые показатели карточек остаются временными значениями интерфейса, API их не рассчитывает.
Для SQL-интеграционных тестов задайте `SLP_TEST_CONNECTION` перед `dotnet test`.

## Контрагенты договоров

GET /api/v1/counterparties возвращает уникальные dbo.Company с обеих сторон всех договоров
AGREEMENT-TEO и AGREEMENT-CARRIER. Ограничения по датам действия отсутствуют.
Для источника действуют те же IsDeleted-фильтры документов, договоров, шаблонов и типов,
что в GET contracts; архивные компании, участвующие в таких договорах, сохраняются в выборке.
Уникальность определяется Company.Id. COUNT(DISTINCT DocumentId) исключает двойной подсчёт
договора, если организация находится с обеих его сторон; отдельно возвращаются количества по ролям.

Поля ответа: id, shortName, fullName, inn, kpp, okpo, ogrn, isDeleted,
contractCount, customerContractCount, performerContractCount. Финансовых данных нет.
Требуется действующий JWT и самостоятельное прикладное разрешение counterparties.view;
разрешение на просмотр договоров само по себе не предоставляет доступ к этому методу.
401 — нет JWT, 403 — нет права, 503 — SLP недоступна. Ответ имеет no-store и Server-Timing.
SQL-доступ использует уже настроенные SELECT на те же пять таблиц; новые права не требуются.

Карточка контрагента дополнительно получает entityType (dbo.Template.Name по Company.TemplateId), countryName/countryCode (NSI.Country по CountryId), address (Company.PrintAdress), activeContractCount и activeClientContractCount/activePartnerContractCount. Действие рассчитывается на текущую дату так же, как в договорах; каждая организация и каждый договор учитываются однократно, в том числе при участии с обеих сторон. Для чтения страны пулу API дополнительно требуется SELECT на NSI.Country; readiness проверяет и этот справочник.
