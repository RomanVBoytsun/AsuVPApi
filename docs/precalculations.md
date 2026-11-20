# Тарифный калькулятор

В Swagger для этого метода описаны все входные параметры, поля страницы/расчёта, ограничения,
пример запроса и ответа, заголовок Server-Timing и коды ошибок. Метаданные — `Contracts/PrecalculationSwagger.cs`.

`GET /api/v1/precalculations` — только чтение расчётов `SLP.dbo.Precalculation`, `IsDeleted = 0`.
Требует JWT и права `precalculations.view`. Новое право доступно в настройке прав, группа «Заказы».

Параметры: `page` (с 1), `pageSize` (1–100, по умолчанию 20), `search` (до 200 символов),
`sort` (`newest`, `oldest`, `amountAsc`, `amountDesc`), `from`, `to` (YYYY-MM-DD).
`stationFrom` и `stationTo` — независимые фильтры по названию станции отправления и назначения
(вхождение текста, до 200 символов каждый). Совместно заданные условия объединяются через AND.
`agreement` — наименование или номер родительского договора (вхождение текста, до 200 символов).
`agreementStatus` — `all` (по умолчанию), `with` (с договором), `without` (без договора).
Проверяется наличие того же неудалённого родительского договора, что возвращается в `agreements`.
Непустой `agreement` нельзя совместить с `without` (HTTP 400). Фильтры применяются до подсчёта totalCount и пагинации.
Период применяется к `CalcDate`, обе даты включены. Без периода возвращаются все неудалённые расчёты.
Поиск по станциям, грузу, типу вагона и примечанию. Символы LIKE в поиске экранируются.
Ответ: `{ items, totalCount, page, pageSize }`; время SQL в миллисекундах — `Server-Timing: db;dur=...`.

Поля: `Id`, `CalcDate`, `CreatedOn`, `CalcWeight`, `Distance`, `Summa`, `Note`, `CalcStatus`;
названия из `NSI.Station`, `NSI.Country`, `NSI.CarKind`, `NSI.FrCustom`, `NSI.Reference`;
номер матрицы из `dbo.Document` (`MatrixId`). Используются LEFT JOIN, поэтому отсутствие справочника не скрывает расчёт.
Поле `agreements` содержит связанные договоры (`agreementId`, `agreementNumber`, `agreementDate`, `agreementName`).
Связь — `dbo.Document2Document`: договор — родитель (`ParentId`, `ParentType=Agreement`),
расчёт — дочерний документ (`ChildId`, `ChildType=Precalculation`), `IsDeleted=0`.
Удалённые связи/документы/договоры/шаблоны/типы исключаются. Учитываются AGREEMENT-TEO и AGREEMENT-CARRIER.
Повторные связи одного договора объединяются. Договоры читаются только для текущей страницы;
число расчётов, страницы и суммы от числа связей не меняются. При отсутствии договора — `agreements: []`.
Статус показывается исходным кодом, без предположений о значении кодов.

Подключение Windows от имени пула API. Дополнительно к имеющимся разрешениям:

```sql
USE SLP;
GRANT SELECT ON OBJECT::dbo.Precalculation TO [IIS APPPOOL\AsuVPApi];
GRANT SELECT ON OBJECT::dbo.Document2Document TO [IIS APPPOOL\AsuVPApi];
GRANT SELECT ON OBJECT::NSI.Station TO [IIS APPPOOL\AsuVPApi];
GRANT SELECT ON OBJECT::NSI.RailWay TO [IIS APPPOOL\AsuVPApi];
GRANT SELECT ON OBJECT::NSI.FrETSNG TO [IIS APPPOOL\AsuVPApi];
GRANT SELECT ON OBJECT::NSI.FrGNG TO [IIS APPPOOL\AsuVPApi];
GRANT SELECT ON OBJECT::NSI.vReference TO [IIS APPPOOL\AsuVPApi];
GRANT SELECT ON OBJECT::NSI.CarKind TO [IIS APPPOOL\AsuVPApi];
GRANT SELECT ON OBJECT::NSI.FrCustom TO [IIS APPPOOL\AsuVPApi];
```

Приложение обращается к API через авторизованный `/bff/precalculations`; браузеру не передаются SQL-реквизиты или токен API.
Лукап станций обращается через `/bff/stations` к `/api/v1/stations` с правом просмотра расчётов.
Лукап грузов ЕТСНГ обращается через `/bff/etsng` к `/api/v1/etsng` с тем же правом.
Лукап грузов ГНГ обращается через `/bff/gng` к `/api/v1/gng` с тем же правом и передаёт `etsngPrefix` (первые три цифры кода ЕТСНГ).
Лукапы рода подвижного состава и вида отправки используют `/bff/car-kinds` и `/bff/shipment-types`. API выбирает `NSI.CarKind.Code1 = '95'` и записи `SendGroupType` из `NSI.vReference`.
Проверка SQL-доступа включена в `SLP_DB` health check. Схема и бизнес-данные не изменяются.
