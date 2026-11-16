# Поля ответа agreements

`GET /api/v1/agreements?type=client|partner` возвращает договоры.
Переименованы JSON-поля (также применяются к ответу `/bff/agreements`):

| Ранее | Текущее имя | Значение |
|---|---|---|
| number | agreementNumber | Номер договора |
| date | agreementDate | Дата договора, ISO 8601 |
| name | agreementName | Наименование договора |
| customer | customerName | Наименование заказчика |
| performer | performerName | Наименование исполнителя |

Остальные поля и значения сохранены. Поля с null могут отсутствовать в JSON.
Swagger показывает текущие имена. Интерфейс приложения преобразует ответ API в модель карточки
в одном модуле `agreements-api.ts`; поиск, сортировка, просмотр и выбор договора используют эту модель.
