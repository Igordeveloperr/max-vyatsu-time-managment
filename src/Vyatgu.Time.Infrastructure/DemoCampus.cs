using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

public sealed record DemoLogin(string Login, string Password);
public sealed record FacultyPost(string Title, string Text, DateTimeOffset Published, string Source = "ФАВТ", string? Summary = null);

public sealed class DemoCampus(WorkspaceService service)
{
    public static FacultyPost[] Feed(DateTimeOffset now)
    {
        var day = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        return [
            new("Практикум по базам данных", "В четверг в 16:00 в аудитории 302 разберём запросы SQL. Возьмите ноутбук.", day.AddHours(-3)),
            new("Запись на хакатон ФАВТ", "Соберите команду из трёх человек. Заявки принимаются до пятницы в деканате.", day.AddDays(-1)),
            new("Консультация по курсовым", "Во вторник в 14:00 в аудитории 215 обсудим темы проектов и требования к отчётам.", day.AddDays(-2)),
            new("Приём заявок на стипендию", "Студенты могут подать документы на повышенную академическую стипендию. Заявление и портфолио принимают в корпусе 1, кабинет 105, до 17:00 пятницы.", day.AddHours(-5), "ВятГУ", "Подать портфолио до пятницы, 17:00 · каб. 105"),
            new("Отчёт по лабораторной", "Прикрепите PDF с результатами и ссылку на репозиторий в личном кабинете до 18:00 следующего понедельника.", day.AddHours(-2), "Почта ВятГУ", "Загрузить PDF и ссылку до понедельника, 18:00"),
            new("Изменение времени консультации", "Консультация по курсовой перенесена с 14:00 на 16:00. Встречаемся в аудитории 212 в среду.", day.AddDays(-1), "Почта ВятГУ", "Среда, 16:00 · ауд. 212")
        ];
    }


    public async Task<Preview> LoginAsync(long userId, DemoLogin credentials, CancellationToken ct)
    {
        var role = credentials.Login?.Trim().ToLowerInvariant() switch
        {
            "student" => UserRole.Student,
            "teacher" => UserRole.Teacher,
            _ => throw InvalidLogin()
        };
        if (credentials.Password != "demo") throw InvalidLogin();
        var state = await service.GetAsync(userId, ct);
        var preferences = state.Preferences with
        {
            Roles = [role],
            Group = role == UserRole.Student ? "ИВТ-21 (демо)" : null,
            Subgroup = null,
            TeacherId = role == UserRole.Teacher ? CampusTimetable.Teachers[0] : null
        };
        if (preferences.Availability.Length == 0)
            preferences = preferences with
            {
                Availability = Enumerable.Range(1, 5).Select(d =>
                    new WorkWindow((DayOfWeek)d, new(16, 0), new(21, 0))).ToArray()
            };
        return await service.PreviewAsync(userId, new("preferences.set", Preferences: preferences), ct);
    }

    private static DomainException InvalidLogin() => new("unauthorized", "Неверный логин или пароль демокабинета.");
}
