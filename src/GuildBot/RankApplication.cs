namespace GuildBot;

public enum RankApplicationStatus { Pending, InProgress, Approved, Rejected }

public sealed class RankApplication
{
    public int Id { get; set; }
    public ulong UserId { get; set; }
    public string Nickname { get; set; } = "";
    public string CurrentRank { get; set; } = "";
    public string RequestedRank { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public RankApplicationStatus Status { get; private set; }
    public ulong? ReviewerId { get; private set; }
    public string Decision { get; private set; } = "";
    public DateTime? ClosedAt { get; private set; }
    public ulong MessageId { get; set; }
    public bool CardDirty { get; set; } = true;

    public static readonly string[] Ranks = ["Гражданин", "Соратник", "Ветеран", "Советник", "Министр"];

    public static void CheckEligibility(RankApplication? previous, DateTime now)
    {
        if (previous == null) return;
        DiscordSupport.Require(previous.ClosedAt.HasValue, "У вас уже есть активное заявление.");
        DiscordSupport.Require(now >= previous.ClosedAt!.Value.AddDays(7),
            $"Повторная подача доступна <t:{new DateTimeOffset(DateTime.SpecifyKind(previous.ClosedAt.Value.AddDays(7), DateTimeKind.Utc)).ToUnixTimeSeconds()}:R>.");
    }

    public void Validate()
    {
        DiscordSupport.Require(!string.IsNullOrWhiteSpace(Nickname) && Nickname.Length <= 60 &&
            !string.IsNullOrWhiteSpace(Reason) && Reason.Length <= 1000, "Укажите игровой ник и обоснование.");
        DiscordSupport.Require(Ranks.Contains(CurrentRank) && Ranks.Contains(RequestedRank), "Укажите действующий гильдейский ранг.");
        DiscordSupport.Require(Array.IndexOf(Ranks, RequestedRank) >= Array.IndexOf(Ranks, CurrentRank), "Выберите текущий или более высокий ранг.");
    }

    public void Take(ulong reviewer)
    {
        DiscordSupport.Require(reviewer != UserId && Status == RankApplicationStatus.Pending, "Заявление уже рассматривается или закрыто.");
        ReviewerId = reviewer;
        Status = RankApplicationStatus.InProgress;
        CardDirty = true;
    }

    public void Resolve(ulong reviewer, bool approved, string decision, DateTime now)
    {
        DiscordSupport.Require(reviewer != UserId && Status == RankApplicationStatus.InProgress && ReviewerId == reviewer,
            "Действие доступно ответственному сотруднику.");
        DiscordSupport.Require(!string.IsNullOrWhiteSpace(decision) && decision.Length <= 1000, "Укажите обоснование решения.");
        Decision = decision.Trim();
        Status = approved ? RankApplicationStatus.Approved : RankApplicationStatus.Rejected;
        ClosedAt = now;
        CardDirty = true;
    }
}
