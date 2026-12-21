using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;

namespace GuildBot;

public sealed class RankModule(DiscordSocketClient client, IDbContextFactory<BotDatabase> factory, BotSettings settings) : IDiscordModule
{
    public IReadOnlyList<SlashCommandProperties> Commands => !settings.RankApplicationsEnabled ? [] :
    [
        new SlashCommandBuilder().WithName("повышение-панель").WithDescription("Опубликовать форму заявления на повышение")
            .WithDefaultMemberPermissions(GuildPermission.Administrator).Build(),
        new SlashCommandBuilder().WithName("повышение-статус").WithDescription("Узнать статус своего заявления на повышение").Build()
    ];

    private SocketTextChannel Channel(ulong id) => client.GetChannel(id) as SocketTextChannel
        ?? throw new InvalidOperationException("Канал заявлений не настроен.");

    private bool IsMember(SocketInteraction interaction) => interaction.User is SocketGuildUser member &&
        (member.GuildPermissions.Administrator || settings.HasGuildRole(member.Roles.Select(role => role.Id)));

    private bool IsReviewer(SocketInteraction interaction) => interaction.User is SocketGuildUser member &&
        (member.GuildPermissions.Administrator || member.Roles.Any(role => settings.RankReviewerRoleIds.Contains(role.Id)));

    private SocketTextChannel ReviewChannel()
    {
        var channel = Channel(settings.RankReviewChannelId);
        DiscordSupport.Require(channel.Guild.Id == settings.GuildId &&
            channel.GetPermissionOverwrite(channel.Guild.EveryoneRole)?.ViewChannel == PermValue.Deny &&
            channel.PermissionOverwrites.Where(p => p.Permissions.ViewChannel == PermValue.Allow).All(p =>
                p.TargetType == PermissionTarget.Role
                    ? settings.RankReviewerRoleIds.Contains(p.TargetId) || channel.Guild.GetRole(p.TargetId)?.Permissions.Administrator == true
                    : p.TargetId == client.CurrentUser.Id || p.TargetId == channel.Guild.OwnerId),
            "Канал рассмотрения заявлений должен быть закрыт от обычных участников.");
        return channel;
    }

    public async Task<bool> HandleAsync(SocketInteraction interaction)
    {
        if (!settings.RankApplicationsEnabled) return false;
        if (interaction is SocketSlashCommand command && command.CommandName is "повышение-панель" or "повышение-статус")
        {
            if (command.CommandName == "повышение-панель")
            {
                DiscordSupport.Require(DiscordSupport.IsAdmin(command), "Требуются права администратора.");
                await PublishPanelAsync();
                await command.ReplyAsync("Панель опубликована.");
            }
            else await ShowStatusAsync(command);
            return true;
        }

        if (interaction is SocketMessageComponent component && component.Data.CustomId.StartsWith("rank:"))
        {
            var parts = component.Data.CustomId.Split(':');
            if (parts[1] == "entry")
            {
                DiscordSupport.Require(component.ChannelId == settings.RankEntryChannelId && IsMember(component), "Подать заявление могут согильдейцы.");
                await component.RespondWithModalAsync(new ModalBuilder().WithTitle("Заявление на повышение").WithCustomId("rank:form")
                    .AddTextInput("Игровой ник", "nickname", maxLength: 60, required: true)
                    .AddTextInput("Текущий ранг в игре", "current", placeholder: "Гражданин, Соратник, Ветеран, Советник, Министр", maxLength: 30, required: true)
                    .AddTextInput("Запрашиваемый ранг", "requested", placeholder: "Укажите тот же ранг для сверки с игрой", maxLength: 30, required: true)
                    .AddTextInput("Обоснование", "reason", TextInputStyle.Paragraph, maxLength: 1000, required: true).Build());
                return true;
            }
            if (parts[1] == "status") { await ShowStatusAsync(component); return true; }
            RequireReviewer(component);
            var id = int.Parse(parts[2]);
            if (parts[1] is "approve" or "reject")
            {
                await component.RespondWithModalAsync(new ModalBuilder().WithTitle("Решение по заявлению").WithCustomId($"rank:{parts[1]}:{id}")
                    .AddTextInput("Обоснование решения", "decision", TextInputStyle.Paragraph, maxLength: 1000, required: true).Build());
                return true;
            }
            if (parts[1] != "take") return false;
            await using var db = await factory.CreateDbContextAsync();
            var application = await FindAsync(db, id);
            application.Take(component.User.Id);
            await db.SaveChangesAsync();
            await PublishAsync(db, application);
            await DiscordSupport.NotifyAsync(client, application.UserId, $"Заявление №{id} взято в работу.");
            await component.ReplyAsync("Заявление взято в работу.");
            return true;
        }

        if (interaction is not SocketModal modal || !modal.Data.CustomId.StartsWith("rank:")) return false;
        await using var context = await factory.CreateDbContextAsync();
        var action = modal.Data.CustomId.Split(':');
        if (action[1] == "form")
        {
            DiscordSupport.Require(modal.ChannelId == settings.RankEntryChannelId && IsMember(modal), "Подать заявление могут согильдейцы.");
            _ = ReviewChannel();
            var now = DateTime.UtcNow;
            RankApplication.CheckEligibility(await LatestAsync(context, modal.User.Id), now);
            var application = new RankApplication
            {
                UserId = modal.User.Id, Nickname = modal.ModalText("nickname").Trim(),
                CurrentRank = NormalizeRank(modal.ModalText("current")), RequestedRank = NormalizeRank(modal.ModalText("requested")),
                Reason = modal.ModalText("reason").Trim(), CreatedAt = now
            };
            application.Validate();
            context.RankApplications.Add(application);
            await context.SaveChangesAsync();
            await PublishAsync(context, application);
            await modal.ReplyAsync($"Заявление №{application.Id} принято. Результат поступит в личные сообщения; статус можно проверить кнопкой «Моё заявление».");
            return true;
        }
        RequireReviewer(modal);
        DiscordSupport.Require(action[1] is "approve" or "reject", "Неизвестное действие.");
        var selected = await FindAsync(context, int.Parse(action[2]));
        selected.Resolve(modal.User.Id, action[1] == "approve", modal.ModalText("decision"), DateTime.UtcNow);
        await context.SaveChangesAsync();
        await PublishAsync(context, selected);
        await DiscordSupport.NotifyAsync(client, selected.UserId, Result(selected));
        await modal.ReplyAsync(selected.Status == RankApplicationStatus.Approved
            ? "Заявление одобрено. После проверки игрового ранга назначьте согласованную роль участнику вручную."
            : "Заявление отклонено.");
        return true;
    }

    private void RequireReviewer(SocketInteraction interaction)
    {
        DiscordSupport.Require(interaction.ChannelId == settings.RankReviewChannelId && IsReviewer(interaction), "Действие доступно руководству.");
        _ = ReviewChannel();
    }

    private static string NormalizeRank(string input) => RankApplication.Ranks.FirstOrDefault(rank =>
        rank.Equals(input.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "";

    private static Task<RankApplication?> LatestAsync(BotDatabase db, ulong user) => db.RankApplications
        .Where(a => a.UserId == user).OrderByDescending(a => a.Id).FirstOrDefaultAsync();

    private static async Task<RankApplication> FindAsync(BotDatabase db, int id) =>
        await db.RankApplications.SingleOrDefaultAsync(a => a.Id == id) ?? throw new InvalidOperationException("Заявление не найдено.");

    private async Task ShowStatusAsync(SocketInteraction interaction)
    {
        await using var db = await factory.CreateDbContextAsync();
        var application = await LatestAsync(db, interaction.User.Id);
        await interaction.ReplyAsync(application == null ? "У вас нет заявлений." : Result(application));
    }

    private static string Status(RankApplicationStatus status) => status switch
    {
        RankApplicationStatus.Pending => "🟡 На рассмотрении",
        RankApplicationStatus.InProgress => "🔵 В работе",
        RankApplicationStatus.Approved => "🟢 Одобрена",
        _ => "🔴 Отклонена"
    };

    private static string Result(RankApplication application) => $"Заявление №{application.Id}: {Status(application.Status)}.\n" +
        $"Игровой ник: {application.Nickname}\nРанг: {application.RequestedRank}" +
        (application.ClosedAt.HasValue ? $"\nРешение: {application.Decision}" : "");

    public async Task PublishPanelAsync()
    {
        var channel = Channel(settings.RankEntryChannelId);
        var embed = new EmbedBuilder().WithTitle("📈 Заявление на повышение")
            .WithDescription("Укажите игровой ник, текущий ранг в WoW и желаемый ранг. Для сверки игрового и Discord-ранга укажите один и тот же ранг. Руководство рассмотрит заявление. Одновременно доступно одно заявление, повторная подача — через 7 дней после решения.")
            .WithColor(new Color(0xD4AF37)).Build();
        var components = new ComponentBuilder().WithButton("Подать заявление", "rank:entry", ButtonStyle.Primary)
            .WithButton("Моё заявление", "rank:status", ButtonStyle.Secondary).Build();
        var messages = await channel.GetMessagesAsync(50).FlattenAsync();
        var existing = messages.OfType<IUserMessage>().FirstOrDefault(message => message.Author.Id == client.CurrentUser.Id &&
            message.Components.OfType<ActionRowComponent>().SelectMany(row => row.Components).OfType<ButtonComponent>().Any(button => button.CustomId == "rank:entry"));
        if (existing != null) await existing.ModifyAsync(message => { message.Embed = embed; message.Components = components; });
        else await channel.SendMessageAsync(embed: embed, components: components, allowedMentions: AllowedMentions.None);
    }

    private async Task PublishAsync(BotDatabase db, RankApplication application)
    {
        var channel = ReviewChannel();
        var embed = new EmbedBuilder().WithTitle($"📈 Заявление №{application.Id} · {Status(application.Status)}")
            .WithColor(new Color(0xD4AF37)).AddField("Заявитель", $"<@{application.UserId}> · {application.Nickname}")
            .AddField("Ранг в игре", application.CurrentRank, true).AddField("Запрашиваемый ранг", application.RequestedRank, true)
            .AddField("Обоснование", application.Reason).WithTimestamp(application.CreatedAt);
        if (application.ReviewerId is ulong reviewer) embed.AddField("Ответственный", $"<@{reviewer}>");
        if (application.ClosedAt.HasValue) embed.AddField("Решение", application.Decision);
        var buttons = new ComponentBuilder();
        if (application.Status == RankApplicationStatus.Pending) buttons.WithButton("Взять в работу", $"rank:take:{application.Id}", ButtonStyle.Primary);
        if (application.Status == RankApplicationStatus.InProgress) buttons.WithButton("Одобрить", $"rank:approve:{application.Id}", ButtonStyle.Success)
            .WithButton("Отклонить", $"rank:reject:{application.Id}", ButtonStyle.Danger);
        if (application.MessageId != 0 && await channel.GetMessageAsync(application.MessageId) is IUserMessage existing)
            await existing.ModifyAsync(message => { message.Embed = embed.Build(); message.Components = buttons.Build(); });
        else
        {
            var mention = application.Status == RankApplicationStatus.Pending ? string.Join(" ", settings.RankReviewerRoleIds.Select(id => $"<@&{id}>")) : "";
            var message = await channel.SendMessageAsync(mention, embed: embed.Build(), components: buttons.Build(),
                allowedMentions: new AllowedMentions { RoleIds = settings.RankReviewerRoleIds.ToList() });
            application.MessageId = message.Id;
        }
        application.CardDirty = false;
        await db.SaveChangesAsync();
    }

    public async Task ReconcileAsync()
    {
        if (!settings.RankApplicationsEnabled) return;
        await using var db = await factory.CreateDbContextAsync();
        foreach (var application in await db.RankApplications.Where(a => a.CardDirty || a.MessageId == 0).ToListAsync())
            await PublishAsync(db, application);
    }
}
