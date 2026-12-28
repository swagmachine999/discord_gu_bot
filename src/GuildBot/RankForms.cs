using Discord;

namespace GuildBot;

public static class RankForms
{
    private const string Nickname = "Имя персонажа";
    private const string Current = "Какая у тебя сейчас роль в гильдии?";
    private const string Requested = "Какую роль хочешь получить?";
    private const string PromotionReason = "Почему просишь повышения?";
    private const string DiscordReason = "Почему хочешь занять эту роль?";

    public static Modal Build(RequestKind kind)
    {
        DiscordSupport.Require(kind is RequestKind.Game or RequestKind.DiscordRole, "Выберите направление заявки.");
        var game = kind == RequestKind.Game;
        var form = new ModalBuilder()
            .WithTitle(game ? "Повышение в игре" : "Получение роли в Discord")
            .WithCustomId(game ? "rank:form:game" : "rank:form:discord")
            .AddTextInput(Nickname, "nickname", maxLength: 60, required: true);
        if (game)
            form.AddTextInput(Current, "current", placeholder: string.Join(", ", RankApplication.Ranks), maxLength: 30, required: true);
        return form.AddTextInput(Requested, "requested", placeholder: game ? "Например, Ветеран" : "Например, Рейд-лидер или Автор контента", maxLength: 60, required: true)
            .AddTextInput(game ? PromotionReason : DiscordReason, "reason", TextInputStyle.Paragraph, maxLength: 1000, required: true)
            .Build();
    }

    public static string Title(RequestKind kind) => kind switch
    {
        RequestKind.Game => "🎮 Повышение в игре",
        RequestKind.DiscordRole => "💬 Получение роли в Discord",
        _ => "📈 Заявление по прежней форме"
    };

    public static string Answers(RankApplication application)
    {
        var discord = application.Kind == RequestKind.DiscordRole;
        var lines = new List<string>
        {
            $"**{(discord ? "Имя в Discord" : "Заявитель")}** — <@{application.UserId}>",
            $"**{Nickname}** — {Inline(application.Nickname)}"
        };
        if (!discord) lines.Add($"**{Current}** — {Inline(application.CurrentRank)}");
        lines.Add($"**{Requested}** — {Inline(application.RequestedRank)}");
        lines.Add($"**{(discord ? DiscordReason : PromotionReason)}** — {Inline(application.Reason)}");
        return string.Join("\n", lines);
    }

    private static string Inline(string text) => text.ReplaceLineEndings(" ").Replace("@", "@\u200B").Replace("<", "‹").Replace("*", "∗");
}
