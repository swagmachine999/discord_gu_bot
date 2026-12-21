namespace GuildBot;

public enum RaidKnowledge { FirstTime, Studied, Experienced }
public enum RaidGear { Leveling, PartialPreRaid, PreBis, Raid }
public enum RaidApplicationStatus { Pending, Accepted, Reserve, Rejected, Withdrawn }

public sealed record RaidDefinition(int Id, string Name, int Capacity);

public static class RaidCatalog
{
    public static readonly RaidDefinition[] Raids =
    [
        new(1, "Курганные глубины", 10),
        new(2, "Вершина Хиджала", 20),
        new(3, "Логово Ониксии", 40)
    ];

    public static string Knowledge(RaidKnowledge value) => value switch
    {
        RaidKnowledge.FirstTime => "Иду впервые, тактики не знаю",
        RaidKnowledge.Studied => "Изучал тактики, практического опыта нет",
        RaidKnowledge.Experienced => "Знаю тактики, имею опыт прохождения",
        _ => throw new ArgumentException("Выберите знание тактик.")
    };

    public static string Gear(RaidGear value) => value switch
    {
        RaidGear.Leveling => "Экипировка с прокачки и заданий",
        RaidGear.PartialPreRaid => "Частично собрана предрейдовая экипировка (T0, T0.5, добыча из подземелий)",
        RaidGear.PreBis => "Собрана предрейдовая экипировка (Pre-BiS)",
        RaidGear.Raid => "Рейдовая экипировка (T1, добыча из рейдов)",
        _ => throw new ArgumentException("Выберите экипировку.")
    };
}

public sealed class RaidRecruitment
{
    public int Id { get; set; }
    public int RaidId { get; set; }
    public ulong LeaderId { get; set; }
    public string Schedule { get; set; } = "";
    public string Description { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? ClosedAt { get; set; }
    public ulong MessageId { get; set; }
    public List<RaidApplication> Applications { get; set; } = [];
    public RaidDefinition Definition => RaidCatalog.Raids.Single(r => r.Id == RaidId);

    public void Apply(RaidApplication application)
    {
        if (ClosedAt != null) throw new InvalidOperationException("Запись закрыта.");
        Catalog.ValidateCharacter(60, application.Class, application.Specialization);
        if (string.IsNullOrWhiteSpace(application.Nickname) || application.Nickname.Length > 60)
            throw new ArgumentException("Укажите игровой ник.");
        if (!Enum.IsDefined(application.Role) || !Enum.IsDefined(application.Knowledge) || !Enum.IsDefined(application.Gear))
            throw new ArgumentException("Выберите допустимые варианты.");
        if (Applications.Any(a => a.UserId == application.UserId && a.Status is not (RaidApplicationStatus.Rejected or RaidApplicationStatus.Withdrawn)))
            throw new InvalidOperationException("У вас уже есть заявка на этот рейд.");
        Applications.Add(application);
    }

    public void Decide(RaidApplication application, RaidApplicationStatus status)
    {
        if (ClosedAt != null || application.Status is RaidApplicationStatus.Rejected or RaidApplicationStatus.Withdrawn)
            throw new InvalidOperationException("Заявка уже закрыта.");
        if (status is not (RaidApplicationStatus.Accepted or RaidApplicationStatus.Reserve or RaidApplicationStatus.Rejected))
            throw new ArgumentException("Недопустимое решение.");
        if (status == RaidApplicationStatus.Accepted && application.Status != status &&
            Applications.Count(a => a.Status == RaidApplicationStatus.Accepted) >= Definition.Capacity)
            throw new InvalidOperationException("Рейд заполнен.");
        application.Status = status;
    }
}

public sealed class RaidApplication
{
    public int Id { get; set; }
    public int RaidRecruitmentId { get; set; }
    public ulong UserId { get; set; }
    public string Nickname { get; set; } = "";
    public string Class { get; set; } = "";
    public string Specialization { get; set; } = "";
    public CombatRole Role { get; set; }
    public RaidKnowledge Knowledge { get; set; }
    public RaidGear Gear { get; set; }
    public RaidApplicationStatus Status { get; set; }
    public ulong ReviewMessageId { get; set; }
    public ulong DirectChannelId { get; set; }
    public ulong DirectMessageId { get; set; }
}
