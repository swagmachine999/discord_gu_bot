namespace GuildBot;

public enum CombatRole { Tank, Healer, Damage }
public enum ComplaintStatus { New, InProgress, Waiting, Closed, Rejected }
public enum ApplicationStatus { Pending, Accepted, Rejected, Withdrawn }

public sealed class Complaint
{
    public int Id { get; set; }
    public ulong ReporterId { get; set; }
    public ulong? AccusedId { get; set; }
    public string Player { get; set; } = "";
    public string Incident { get; set; } = "";
    public string Rule { get; set; } = "";
    public string Description { get; set; } = "";
    public ComplaintStatus Status { get; set; }
    public ulong? ReviewerId { get; set; }
    public string Decision { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? ClosedAt { get; set; }
    public ulong MessageId { get; set; }
    public ulong ChannelId { get; set; }
    public List<Evidence> Evidence { get; set; } = [];
    public List<ComplaintEvent> History { get; set; } = [];
    public bool IsClosed => Status is ComplaintStatus.Closed or ComplaintStatus.Rejected;

    public void Take(ulong actor)
    {
        if (IsClosed || ReviewerId is not null && ReviewerId != actor)
            throw new InvalidOperationException("Жалоба уже закрыта или закреплена за другим сотрудником.");
        ReviewerId = actor;
        Change(ComplaintStatus.InProgress, actor, "Принята в работу");
    }

    public void Resolve(ulong actor, ComplaintStatus status, string reason)
    {
        if (IsClosed || ReviewerId != actor && !(Status == ComplaintStatus.New && ReviewerId is null))
            throw new InvalidOperationException("Действие доступно ответственному сотруднику.");
        if (status is not (ComplaintStatus.Waiting or ComplaintStatus.Closed or ComplaintStatus.Rejected))
            throw new ArgumentException("Недопустимый статус.");
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("Укажите обоснование.");
        if (ReviewerId is null) Take(actor);
        Decision = reason;
        ClosedAt = status is ComplaintStatus.Closed or ComplaintStatus.Rejected ? DateTime.UtcNow : null;
        Change(status, actor, reason);
    }

    public void Reassign(ulong actor, ulong reviewer)
    {
        if (IsClosed) throw new InvalidOperationException("Сначала откройте жалобу повторно.");
        ReviewerId = reviewer;
        Change(ComplaintStatus.InProgress, actor, $"Назначен сотрудник {reviewer}");
    }

    public void Reopen(ulong actor)
    {
        if (!IsClosed) throw new InvalidOperationException("Жалоба уже открыта.");
        ReviewerId = null;
        ClosedAt = null;
        Decision = "";
        Change(ComplaintStatus.New, actor, "Открыта повторно");
    }

    private void Change(ComplaintStatus status, ulong actor, string reason)
    {
        Status = status;
        History.Add(new ComplaintEvent { ActorId = actor, Status = status, Note = reason, CreatedAt = DateTime.UtcNow });
    }
}
public sealed class Evidence
{
    public int Id { get; set; }
    public int ComplaintId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public string StorageName { get; set; } = "";
    public long Size { get; set; }
}
public sealed class ComplaintEvent
{
    public int Id { get; set; }
    public int ComplaintId { get; set; }
    public ulong ActorId { get; set; }
    public ComplaintStatus Status { get; set; }
    public string Note { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}
public sealed class DungeonGroup
{
    public int Id { get; set; }
    public ulong LeaderId { get; set; }
    public string LeaderNick { get; set; } = "";
    public int DungeonId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public ulong MessageId { get; set; }
    public ulong VoiceChannelId { get; set; }
    public DateTime? RoomCreatedAt { get; set; }
    public bool Started { get; set; }
    public List<GroupMember> Members { get; set; } = [];
    public List<GroupApplication> Applications { get; set; } = [];
    public int Capacity(CombatRole role) => role == CombatRole.Damage ? 3 : 1;
    public int Available(CombatRole role) => Capacity(role) - Members.Count(m => m.Role == role);
    public bool Full => Members.Count == 5;
    public bool IsRecruiting => EndedAt == null && !Started && !Full;
    public DateTime RecruitmentExpiresAt => CreatedAt.AddMinutes(15);
    public bool RecruitmentExpired(DateTime now) => IsRecruiting && now >= RecruitmentExpiresAt;
    public bool ShouldCloseEmptyRoom(DateTime now) => EndedAt != null || Started && RoomCreatedAt < now.AddMinutes(-30);

    public void AddExisting(ulong actor, GroupMember member)
    {
        RequireLeader(actor);
        CheckOpen();
        if (member.UserId == 0 || Members.Any(m => m.UserId == member.UserId) || Available(member.Role) <= 0)
            throw new InvalidOperationException("Участник уже в группе или нет свободного места.");
        Members.Add(member);
        foreach (var application in Applications.Where(a => a.UserId == member.UserId && a.Status == ApplicationStatus.Pending))
            application.Status = ApplicationStatus.Accepted;
    }

    public void Apply(GroupApplication application)
    {
        CheckOpen();
        Catalog.ValidateDungeonLevel(DungeonId, application.Level);
        if (Members.Any(m => m.UserId == application.UserId) || Applications.Any(a => a.UserId == application.UserId && a.Status == ApplicationStatus.Pending))
            throw new InvalidOperationException("Вы уже в группе или подавали заявку.");
        if (Available(application.Role) <= 0) throw new InvalidOperationException("Нет свободного места для этой роли.");
        Applications.Add(application);
    }
    public void Decide(int id, ulong actor, bool accept)
    {
        RequireLeader(actor);
        CheckOpen();
        var application = Applications.SingleOrDefault(a => a.Id == id && a.Status == ApplicationStatus.Pending)
            ?? throw new InvalidOperationException("Заявка уже рассмотрена.");
        if (accept)
        {
            Catalog.ValidateDungeonLevel(DungeonId, application.Level);
            if (Available(application.Role) <= 0) throw new InvalidOperationException("Место уже занято.");
            Members.Add(new GroupMember { UserId = application.UserId, Level = application.Level, Class = application.Class, Specialization = application.Specialization, GuildName = application.GuildName, Role = application.Role });
        }
        application.Status = accept ? ApplicationStatus.Accepted : ApplicationStatus.Rejected;
    }
    public void Leave(ulong actor)
    {
        if (EndedAt != null) throw new InvalidOperationException("Сбор завершён.");
        if (actor == LeaderId) throw new InvalidOperationException("Лидер может передать группу или завершить сбор.");
        var member = Members.SingleOrDefault(m => m.UserId == actor) ?? throw new InvalidOperationException("Вы не в группе.");
        Members.Remove(member);
        Started = false;
    }
    public void RemoveMember(ulong actor, ulong memberId)
    {
        RequireLeader(actor);
        Leave(memberId);
    }

    public void Transfer(ulong actor, ulong memberId, string nickname)
    {
        RequireLeader(actor);
        if (EndedAt != null || !Members.Any(m => m.UserId == memberId) || string.IsNullOrWhiteSpace(nickname) || nickname.Length > 60)
            throw new InvalidOperationException("Выберите участника активной группы и укажите его игровой ник.");
        LeaderId = memberId;
        LeaderNick = nickname.Trim();
    }

    public GroupApplication[] End(DateTime now)
    {
        EndedAt ??= now;
        var outstanding = Applications.Where(a => a.Status == ApplicationStatus.Pending).ToArray();
        foreach (var application in outstanding) application.Status = ApplicationStatus.Rejected;
        return outstanding;
    }

    public void RequireLeader(ulong actor)
    {
        if (LeaderId != actor) throw new InvalidOperationException("Действие доступно лидеру группы.");
    }
    public void CheckOpen()
    {
        if (EndedAt != null || Started) throw new InvalidOperationException("Сбор закрыт.");
        if (DateTime.UtcNow >= RecruitmentExpiresAt) throw new InvalidOperationException("Время набора истекло.");
    }
}
public sealed class GroupMember
{
    public int Id { get; set; }
    public int DungeonGroupId { get; set; }
    public ulong UserId { get; set; }
    public int Level { get; set; }
    public string Class { get; set; } = "";
    public string Specialization { get; set; } = "";
    public string GuildName { get; set; } = "";
    public CombatRole Role { get; set; }
}
public sealed class GroupApplication
{
    public int Id { get; set; }
    public int DungeonGroupId { get; set; }
    public ulong UserId { get; set; }
    public int Level { get; set; }
    public string Class { get; set; } = "";
    public string Specialization { get; set; } = "";
    public string GuildName { get; set; } = "";
    public CombatRole Role { get; set; }
    public ApplicationStatus Status { get; set; }
}
