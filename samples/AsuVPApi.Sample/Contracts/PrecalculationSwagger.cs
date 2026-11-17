using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace AsuVPApi.Sample.Contracts;

/// <summary>Документация публичного контракта тарифного калькулятора.</summary>
public sealed class PrecalculationOperationDescriptions : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (context.ApiDescription.RelativePath?.Split('?')[0] != "api/v1/precalculations" ||
            context.ApiDescription.HttpMethod != "GET") return;

        operation.Description = """
            Возвращает страницу расчётов тарифного калькулятора из SLP.dbo.Precalculation.
            Выбираются только неудалённые записи (IsDeleted = 0). Метод выполняет только чтение.

            **Доступ:** действующий JWT Keycloak и право просмотра `precalculations` (`View = true`).

            **Фильтрация:** все заданные условия объединяются через И. Станции отправления и назначения
            фильтруются независимо по вхождению текста в название. Общий поиск проверяет станции,
            груз, тип вагона и примечание. Пробелы по краям поисковых строк удаляются;
            символы `%`, `_`, `[` и `~` трактуются как обычный текст.
            Параметр agreement ищет по наименованию/номеру родительского договора;
            agreementStatus выбирает все расчёты, с договором или без договора.
            Поиск договора нельзя совместить с вариантом without.

            **Период:** применяется к дате расчёта CalcDate; даты «с» и «по» включаются целиком.
            Можно задать только одну границу. Без границ учитываются также записи без CalcDate;
            при заданной границе записи без CalcDate исключаются. Формат входных дат — YYYY-MM-DD.

            **Страницы:** по умолчанию page=1, pageSize=20. totalCount — число записей после всех фильтров,
            до ограничения страницей. При отсутствии совпадений или выходе за последнюю страницу items пуст.
            При равных значениях сортировки используется Id для устойчивого порядка страниц.

            **Ответ:** суммы передаются JSON-числами без форматирования и округления для интерфейса.
            Необязательные поля со значением null могут отсутствовать в JSON. Наименования берутся из
            справочников; отсутствие справочной записи не исключает сам расчёт.
            Заголовок Server-Timing содержит время чтения данных в миллисекундах (`db;dur=...`).

            Пример: `/api/v1/precalculations?page=1&pageSize=20&sort=newest&from=2026-11-01&to=2026-11-30&stationFrom=Орск&stationTo=Пермь`.
            """;
        foreach (var parameter in operation.Parameters)
        {
            parameter.Required = false;
            switch (parameter.Name)
            {
                case "page":
                    parameter.Description = "Номер страницы, начиная с 1. По умолчанию 1.";
                    parameter.Schema.Minimum = 1; parameter.Schema.Default = new OpenApiInteger(1);
                    parameter.Example = new OpenApiInteger(1); break;
                case "pageSize":
                    parameter.Description = "Количество расчётов на странице: от 1 до 100. По умолчанию 20.";
                    parameter.Schema.Minimum = 1; parameter.Schema.Maximum = 100;
                    parameter.Schema.Default = new OpenApiInteger(20); parameter.Example = new OpenApiInteger(20); break;
                case "search":
                    parameter.Description = "Общий поиск по части названия станции отправления/назначения, груза, типа вагона или примечания. До 200 символов после удаления пробелов по краям. Пустое значение отключает условие.";
                    parameter.Schema.MaxLength = 200; parameter.Example = new OpenApiString("зерно"); break;
                case "sort":
                    parameter.Description = "Сортировка: newest — дата расчёта по убыванию; oldest — по возрастанию; amountAsc — сумма по возрастанию; amountDesc — по убыванию. Даты null при newest идут последними, при oldest — первыми.";
                    parameter.Schema.Enum = new List<IOpenApiAny> { new OpenApiString("newest"), new OpenApiString("oldest"), new OpenApiString("amountAsc"), new OpenApiString("amountDesc") };
                    parameter.Schema.Default = new OpenApiString("newest"); break;
                case "from":
                    parameter.Description = "Начальная дата расчёта включительно, YYYY-MM-DD. Без параметра нижняя граница не ограничена. Не должна быть позже to.";
                    parameter.Schema.Type = "string"; parameter.Schema.Format = "date";
                    parameter.Example = new OpenApiString("2026-11-01"); break;
                case "to":
                    parameter.Description = "Конечная дата расчёта включительно до конца суток, YYYY-MM-DD. Без параметра верхняя граница не ограничена. Значение 9999-12-31 не допускается.";
                    parameter.Schema.Type = "string"; parameter.Schema.Format = "date";
                    parameter.Example = new OpenApiString("2026-11-30"); break;
                case "stationFrom":
                    parameter.Description = "Станция отправления: название или часть названия NSI.Station.Name, до 200 символов после удаления пробелов по краям. Условие применяется к StationFromId. Пустое значение отключает условие.";
                    parameter.Schema.MaxLength = 200; parameter.Example = new OpenApiString("Орск"); break;
                case "stationTo":
                    parameter.Description = "Станция назначения: название или часть названия NSI.Station.Name, до 200 символов после удаления пробелов по краям. Условие применяется к StationToId. Пустое значение отключает условие.";
                    parameter.Schema.MaxLength = 200; parameter.Example = new OpenApiString("Пермь"); break;
                case "agreement":
                    parameter.Description = "Поиск по наименованию или номеру родительского договора, до 200 символов после удаления пробелов по краям. По вхождению текста, символы LIKE экранируются. Нельзя совместить с agreementStatus=without.";
                    parameter.Schema.MaxLength = 200; parameter.Example = new OpenApiString("РАТ/Члб/18-ТУ-153"); break;
                case "companyId":
                    parameter.Description = "ID контрагента. Только запросы, связанные через Document2Document с его договорами организации перевозок (AGREEMENT-TEO), включая недействующие. Контрагент может быть любой стороной договора. Отбор до пагинации, без дубликатов. Дополнительно требуется право contracts.client.View.";
                    parameter.Schema.Type = "string"; parameter.Schema.Format = "uuid"; break;
                case "agreementStatus":
                    parameter.Description = "Наличие неудалённого родительского договора: all — все расчёты (по умолчанию), with — с договором, without — без договора. Учитываются те же договоры, что возвращаются в agreements. Все фильтры применяются до пагинации.";
                    parameter.Schema.Enum = new List<IOpenApiAny> { new OpenApiString("all"), new OpenApiString("with"), new OpenApiString("without") };
                    parameter.Schema.Default = new OpenApiString("all"); break;
            }
        }
        var success = operation.Responses["200"];
        success.Description = "Страница расчётов и общее количество совпадений. Пустая выборка — успешный ответ с items: [].";
        foreach (var content in success.Content.Values) content.Example = PrecalculationSchemaDescriptions.PageExample();
        success.Headers["Server-Timing"] = new OpenApiHeader {
            Description = "Время чтения данных, миллисекунды. Формат: db;dur=<число>.",
            Schema = new OpenApiSchema { Type = "string", Example = new OpenApiString("db;dur=125.50") }
        };
        operation.Responses["400"] = new OpenApiResponse {
            Description = "Неверный формат или диапазон параметров: page < 1, pageSize вне 1–100, строка длиннее 200 символов, неизвестная sort/agreementStatus, agreementStatus=without совместно с непустым agreement, from > to либо to = 9999-12-31. При ошибке разбора параметров тело может быть пустым.",
            Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() {
                Schema = new OpenApiSchema { Type = "object", Properties = new Dictionary<string, OpenApiSchema> {
                    ["message"] = new() { Type = "string", Description = "Сообщение об ошибке проверки параметров." }
                } },
                Example = new OpenApiObject { ["message"] = new OpenApiString("Проверьте параметры поиска, страницы и периода.") }
            } }
        };
        operation.Responses["401"] = new OpenApiResponse { Description = "JWT отсутствует, истёк или не прошёл проверку. Тело ответа может отсутствовать." };
        operation.Responses["403"] = new OpenApiResponse { Description = "У пользователя нет права просмотра precalculations. Тело ответа может отсутствовать." };
        operation.Responses["429"] = new OpenApiResponse { Description = "Превышен общий лимит API: 100 запросов в минуту с одного IP-адреса." };
        operation.Responses["503"].Description = "Ошибка чтения SQL Server/SLP, включая истечение времени ожидания SQL-команды. Тело — ProblemDetails с описанием ошибки.";
    }
}

/// <summary>Описание всех полей страницы и строки расчёта в схемах Swagger.</summary>
public sealed class PrecalculationSchemaDescriptions : ISchemaFilter
{
    public void Apply(OpenApiSchema schema, SchemaFilterContext context)
    {
        Dictionary<string, string> descriptions;
        if (context.Type == typeof(PrecalculationPage))
        {
            schema.Description = "Страница расчётов тарифного калькулятора с серверной фильтрацией и сортировкой.";
            descriptions = new() {
                ["items"] = "Расчёты текущей страницы в выбранном порядке. Массив может быть пустым.",
                ["totalCount"] = "Общее количество неудалённых расчётов после всех фильтров, до применения page/pageSize. Не равно числу элементов страницы при нескольких страницах.",
                ["page"] = "Номер запрошенной страницы, начиная с 1.",
                ["pageSize"] = "Запрошенный размер страницы. Фактическое число items может быть меньше."
            };
            schema.Example = PageExample();
        }
        else if (context.Type == typeof(PrecalculationRow))
        {
            schema.Description = "Расчёт из SLP.dbo.Precalculation. Необязательные null-поля могут отсутствовать в JSON.";
            descriptions = new() {
                ["id"] = "Уникальный идентификатор расчёта: Precalculation.Id, UUID.",
                ["date"] = "Дата и время расчёта: CalcDate. ISO 8601, исходная дата SQL без преобразования часового пояса. Может отсутствовать.",
                ["createdOn"] = "Дата и время создания: CreatedOn. ISO 8601, исходная дата SQL без преобразования часового пояса.",
                ["stationFrom"] = "Название станции отправления: NSI.Station.Name по StationFromId. Может отсутствовать.",
                ["stationTo"] = "Название станции назначения: NSI.Station.Name по StationToId. Может отсутствовать.",
                ["countryFrom"] = "Название страны отправления: NSI.Country.Name по CountryFromId. Может отсутствовать.",
                ["countryTo"] = "Название страны назначения: NSI.Country.Name по CountryToId. Может отсутствовать.",
                ["carKind"] = "Название типа вагона: NSI.CarKind.Name по CarKindId. Может отсутствовать.",
                ["freight"] = "Наименование груза: NSI.FrCustom.FreightName по FrCustomId. Может отсутствовать.",
                ["groupType"] = "Тип отправки: NSI.Reference.Name по GroupTypeId. Может отсутствовать.",
                ["transferType"] = "Вид сообщения: NSI.Reference.Name по TransferTypeId. Может отсутствовать.",
                ["weight"] = "Расчётный вес: CalcWeight, тонны. JSON-число, исходная точность БД.",
                ["distance"] = "Расстояние: Distance, километры. Возвращается исходное целое значение БД.",
                ["amount"] = "Сумма расчёта: Summa. В интерфейсе отображается в рублях; отдельного поля валюты в этой выборке нет. JSON-число без форматирования, без дополнительного округления.",
                ["note"] = "Примечание к расчёту: Note. Может быть пустым или отсутствовать.",
                ["status"] = "Исходный числовой код статуса: CalcStatus. Возвращается без интерпретации; это не признак активности договора. Может отсутствовать.",
                ["matrixNumber"] = "Номер документа тарифной матрицы: dbo.Document.DocNumber по MatrixId. Может отсутствовать.",
                ["agreements"] = "Неудалённые родительские договоры через dbo.Document2Document: ParentId — документ договора, ChildId — расчёт; ParentType=Agreement, ChildType=Precalculation. Только типы AGREEMENT-TEO/AGREEMENT-CARRIER. Связи не дублируются; без договора возвращается пустой массив."
            };
        }
        else if (context.Type == typeof(PrecalculationAgreement))
        {
            schema.Description = "Договор, связанный с расчётом тарифного калькулятора.";
            descriptions = new() {
                ["agreementId"] = "Идентификатор документа договора: dbo.Document.Id, UUID.",
                ["agreementNumber"] = "Номер договора: dbo.Document.DocNumber. Может отсутствовать.",
                ["agreementDate"] = "Дата договора: dbo.Document.DocDate, ISO 8601. Может отсутствовать.",
                ["agreementName"] = "Наименование договора, как в методе agreements: CustomerName для AGREEMENT-TEO, PerformerName для AGREEMENT-CARRIER. Может отсутствовать."
            };
        }
        else return;
        foreach (var (name, description) in descriptions)
            if (schema.Properties.TryGetValue(name, out var property)) property.Description = description;
    }

    public static OpenApiObject PageExample() => new() {
        ["items"] = new OpenApiArray { new OpenApiObject {
            ["id"] = new OpenApiString("11111111-1111-4111-8111-111111111111"),
            ["date"] = new OpenApiString("2026-11-16T12:00:00"),
            ["createdOn"] = new OpenApiString("2026-11-16T11:50:00"),
            ["stationFrom"] = new OpenApiString("Орск"), ["stationTo"] = new OpenApiString("Пермь 2"),
            ["countryFrom"] = new OpenApiString("Россия"), ["countryTo"] = new OpenApiString("Россия"),
            ["carKind"] = new OpenApiString("Крытый вагон"), ["freight"] = new OpenApiString("Зерно"),
            ["groupType"] = new OpenApiString("Повагонная"), ["transferType"] = new OpenApiString("Внутреннее сообщение"),
            ["weight"] = new OpenApiDouble(68), ["distance"] = new OpenApiInteger(1266),
            ["amount"] = new OpenApiDouble(125000.25), ["note"] = new OpenApiString("Пример расчёта"),
            ["status"] = new OpenApiInteger(1), ["matrixNumber"] = new OpenApiString("М-10"),
            ["agreements"] = new OpenApiArray { new OpenApiObject {
                ["agreementId"] = new OpenApiString("22222222-2222-4222-8222-222222222222"),
                ["agreementNumber"] = new OpenApiString("Д-123"),
                ["agreementDate"] = new OpenApiString("2026-01-01T00:00:00"),
                ["agreementName"] = new OpenApiString("Договор организации перевозок № Д-123")
            } }
        } },
        ["totalCount"] = new OpenApiLong(1), ["page"] = new OpenApiInteger(1), ["pageSize"] = new OpenApiInteger(20)
    };
}
