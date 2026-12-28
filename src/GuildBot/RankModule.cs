using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;

namespace GuildBot;

public sealed class RankModule(DiscordSocketClient client, IDbContextFactory<BotDatabase> factory, BotSettings settings) : IDiscordModule
{
    public IReadOnlyList<SlashCommandProperties> Commands => !settings.RankApplicationsEnabled ? [] :
    [
        new SlashCommandBuilder().WithName("повышение-панель").WithDescription("Опубликовать панель заявок на роль и повышение")
            .WithDefaultMemberPermissions(GuildPermission.Administrator).Build(),
        new SlashCommandBuilder().WithName("повышение-статус").WithDescription("Проверить свои заявки на роль и повышение").Build()
    ];

    private SocketTextChannel Channel(ulong id) => client.GetChannel(id) as SocketTextChannel
        ?? throw new InvalidOperationException("Канал заявлений не настроен.");

    private void RequireApplicant(SocketInteraction interaction, RequestKind kind)
    {
        DiscordSupport.Require(interaction.ChannelId == settings.RankEntryChannelId &&
            interaction.User is SocketGuildUser member && (member.GuildPermissions.Administrator ||
                settings.CanApplyFor(kind, member.Roles.Select(role => role.Id))),
            kind == RequestKind.Game ? "Повышение в игре доступно согильдейцам в канале заявок." : "Подайте заявку в канале заявок после регистрации.");
    }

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
            if (parts[1] is "game" or "discord")
            {
                var kind = parts[1] == "game" ? RequestKind.Game : RequestKind.DiscordRole;
                RequireApplicant(component, kind);
                await component.RespondWithModalAsync(RankForms.Build(kind));
                return true;
            }
            if (parts[1] == "status")
            {
                await ShowStatusAsync(component);
                return true;
            }
            if (parts.Length != 3 || !int.TryParse(parts[2], out var id))
                throw new InvalidOperationException("Откройте актуальную карточку заявки.");
            if (parts[1] == "withdraw")
            {
                await using var withdrawalDb = await factory.CreateDbContextAsync();
                var request = await FindAsync(withdrawalDb, id);
                request.Withdraw(component.User.Id, DateTime.UtcNow);
                await withdrawalDb.SaveChangesAsync();
                await component.ReplyAsync($"Заявка №{request.Id} отозвана.");
                await PublishAsync(withdrawalDb, request);
                return true;
            }
            RequireReviewer(component);
            if (parts[1] is "approve" or "reject")
            {
                await component.RespondWithModalAsync(new ModalBuilder().WithTitle("Решение по заявлению").WithCustomId($"rank:{parts[1]}:{id}")
                    .AddTextInput("Обоснование решения", "decision", TextInputStyle.Paragraph, maxLength: 1000, required: true).Build());
                return true;
            }
            DiscordSupport.Require(parts[1] == "take", "Неизвестное действие.");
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
            var kind = modal.Data.CustomId switch
            {
                "rank:form:game" => RequestKind.Game,
                "rank:form:discord" => RequestKind.DiscordRole,
                _ => throw new InvalidOperationException("Форма обновилась. Выберите тип заявки на панели.")
            };
            RequireApplicant(modal, kind);
            _ = ReviewChannel();
            var now = DateTime.UtcNow;
            RankApplication.CheckEligibility(await LatestAsync(context, modal.User.Id, kind), now);
            var requested = modal.ModalText("requested").Trim();
            var application = new RankApplication
            {
                Kind = kind,
                UserId = modal.User.Id,
                Nickname = modal.ModalText("nickname").Trim(),
                CurrentRank = kind == RequestKind.Game ? NormalizeRank(modal.ModalText("current")) : "",
                RequestedRank = kind == RequestKind.Game ? NormalizeRank(requested) : requested,
                Reason = modal.ModalText("reason").Trim(), CreatedAt = now
            };
            application.Validate();
            context.RankApplications.Add(application);
            await context.SaveChangesAsync();
            await modal.ReplyAsync($"Заявка №{application.Id} принята. Решение придёт в личные сообщения. Проверить статус можно кнопкой «Мои заявки».");
            await PublishAsync(context, application);
            return true;
        }
        RequireReviewer(modal);
        if (action.Length != 3 || action[1] is not ("approve" or "reject") || !int.TryParse(action[2], out var selectedId))
            throw new InvalidOperationException("Откройте актуальную карточку заявки.");
        var selected = await FindAsync(context, selectedId);
        selected.Resolve(modal.User.Id, action[1] == "approve", modal.ModalText("decision"), DateTime.UtcNow);
        await context.SaveChangesAsync();
        await PublishAsync(context, selected);
        await DiscordSupport.NotifyAsync(client, selected.UserId, Result(selected));
        var response = selected.Status != RankApplicationStatus.Approved ? "Заявка отклонена." : selected.Kind switch
        {
            RequestKind.Game => "Заявка одобрена. Повысьте персонажа в игре вручную.",
            RequestKind.DiscordRole => "Заявка одобрена. Назначьте роль участнику в Discord вручную.",
            _ => "Заявка одобрена. Сверьте звание с игрой."
        };
        await modal.ReplyAsync(response);
        return true;
    }

    private void RequireReviewer(SocketInteraction interaction)
    {
        DiscordSupport.Require(interaction.ChannelId == settings.RankReviewChannelId && IsReviewer(interaction), "Действие доступно руководству.");
        _ = ReviewChannel();
    }

    private static string NormalizeRank(string input) => RankApplication.Ranks.FirstOrDefault(rank =>
        rank.Equals(input.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "";

    private static Task<RankApplication?> LatestAsync(BotDatabase db, ulong user, RequestKind kind) => db.RankApplications
        .Where(a => a.UserId == user && a.Kind == kind).OrderByDescending(a => a.Id).FirstOrDefaultAsync();

    private static async Task<RankApplication> FindAsync(BotDatabase db, int id) =>
        await db.RankApplications.SingleOrDefaultAsync(a => a.Id == id) ?? throw new InvalidOperationException("Заявление не найдено.");

    private async Task ShowStatusAsync(SocketInteraction interaction)
    {
        await using var db = await factory.CreateDbContextAsync();
        var results = new List<Embed>();
        var buttons = new ComponentBuilder();
        foreach (var kind in Enum.GetValues<RequestKind>())
        {
            var application = await LatestAsync(db, interaction.User.Id, kind);
            if (application == null) continue;
            results.Add(new EmbedBuilder().WithDescription(Result(application)).WithColor(new Color(0xD4AF37)).Build());
            if (application.Status == RankApplicationStatus.Pending)
                buttons.WithButton($"Отозвать №{application.Id}", $"rank:withdraw:{application.Id}", ButtonStyle.Danger);
        }
        if (results.Count == 0)
        {
            await interaction.ReplyAsync("У вас пока нет заявок.");
            return;
        }
        await interaction.FollowupAsync(embeds: results.ToArray(), components: buttons.Build(),
            ephemeral: true, allowedMentions: AllowedMentions.None);
    }

    private static string Status(RankApplicationStatus status) => status switch
    {
        RankApplicationStatus.Pending => "🟡 На рассмотрении",
        RankApplicationStatus.InProgress => "🔵 В работе",
        RankApplicationStatus.Withdrawn => "⚪ Отозвана",
        RankApplicationStatus.Approved => "🟢 Одобрена",
        _ => "🔴 Отклонена"
    };

    private static string Result(RankApplication application) =>
        $"{RankForms.Title(application.Kind)} №{application.Id} · {Status(application.Status)}\n" +
        $"{application.Nickname} — {application.RequestedRank}" +
        (application.ClosedAt.HasValue ? $"\nРешение — {application.Decision}" : "");

    public async Task PublishPanelAsync()
    {
        _ = ReviewChannel();
        var channel = Channel(settings.RankEntryChannelId);
        DiscordSupport.Require(channel.Guild.Id == settings.GuildId, "Проверьте канал подачи заявок.");
        var embed = new EmbedBuilder().WithTitle("📈 Подать заявку")
            .WithDescription("🎮 **В игре** — запросить повышение в гильдии.\n💬 **В Discord** — попросить роль на сервере.\n\nВыбери, куда подаёшь заявку. Ответы увидит руководство. В каждом разделе доступна одна активная заявка. Повторная подача по этому же направлению — через 7 дней после решения.")
            .WithColor(new Color(0xD4AF37)).Build();
        var components = new ComponentBuilder().WithButton("🎮 В игре", "rank:game", ButtonStyle.Primary)
            .WithButton("💬 В Discord", "rank:discord", ButtonStyle.Primary)
            .WithButton("Мои заявки", "rank:status", ButtonStyle.Secondary).Build();
        var messages = await channel.GetMessagesAsync(50).FlattenAsync();
        var existing = messages.OfType<IUserMessage>().FirstOrDefault(message => message.Author.Id == client.CurrentUser.Id &&
            message.Components.OfType<ActionRowComponent>().SelectMany(row => row.Components).OfType<ButtonComponent>().Any(button => button.CustomId is "rank:entry" or "character:entry" or "rank:game"));
        if (existing == null)
        {
            await channel.SendMessageAsync(embed: embed, components: components, allowedMentions: AllowedMentions.None);
            return;
        }
        await existing.ModifyAsync(message =>
        {
            message.Embed = embed;
            message.Components = components;
            message.AllowedMentions = AllowedMentions.None;
        });
    }

    private async Task PublishAsync(BotDatabase db, RankApplication application)
    {
        var channel = ReviewChannel();
        var embed = new EmbedBuilder().WithTitle($"{RankForms.Title(application.Kind)} · Заявка №{application.Id}")
            .WithColor(new Color(0xD4AF37)).WithTimestamp(application.CreatedAt)
            .WithDescription($"{Status(application.Status)}\n\n{RankForms.Answers(application)}");
        if (application.ReviewerId is ulong reviewer) embed.AddField("Ответственный", $"<@{reviewer}>");
        if (application.ClosedAt.HasValue) embed.AddField("Решение", application.Decision);
        var buttons = new ComponentBuilder();
        if (application.Status == RankApplicationStatus.Pending)
            buttons.WithButton("Взять в работу", $"rank:take:{application.Id}", ButtonStyle.Primary);
        if (application.Status == RankApplicationStatus.InProgress)
            buttons
                .WithButton("Одобрить", $"rank:approve:{application.Id}", ButtonStyle.Success)
                .WithButton("Отклонить", $"rank:reject:{application.Id}", ButtonStyle.Danger);
        if (application.MessageId != 0 && await channel.GetMessageAsync(application.MessageId) is IUserMessage existing)
        {
            DiscordSupport.Require(existing.Author.Id == client.CurrentUser.Id, "Проверьте автора карточки заявки.");
            await existing.ModifyAsync(message =>
            {
                message.Embed = embed.Build();
                message.Components = buttons.Build();
                message.AllowedMentions = AllowedMentions.None;
            });
        }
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
