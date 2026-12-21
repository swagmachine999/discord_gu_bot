using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;

namespace GuildBot;

public sealed class ComplaintModule(DiscordSocketClient client, IDbContextFactory<BotDatabase> factory, BotSettings settings, EvidenceStore evidenceStore) : IDiscordModule
{
    public IReadOnlyList<SlashCommandProperties> Commands =>
    [
        new SlashCommandBuilder().WithName("жалоба").WithDescription("Подать обращение администрации")
            .AddOption("ник", ApplicationCommandOptionType.String, "Игровой ник нарушителя", isRequired:true, maxLength:100)
            .AddOption("описание", ApplicationCommandOptionType.String, "Что произошло", isRequired:true, maxLength:1500)
            .AddOption("время", ApplicationCommandOptionType.String, "Дата и примерное время", isRequired:true, maxLength:100)
            .AddOption("участник", ApplicationCommandOptionType.User, "Discord нарушителя (если известен)")
            .AddOption("пункт", ApplicationCommandOptionType.String, "Пункт Устава", maxLength:100)
            .AddOption("доказательство", ApplicationCommandOptionType.Attachment, "Скриншот или видео").Build(),
        new SlashCommandBuilder().WithName("жалобы").WithDescription("История жалоб по Discord-аккаунту")
            .AddOption("участник", ApplicationCommandOptionType.User, "Участник", isRequired:true).Build(),
        new SlashCommandBuilder().WithName("доказательство").WithDescription("Добавить файл к обращению")
            .AddOption("номер", ApplicationCommandOptionType.Integer, "Номер жалобы", isRequired:true)
            .AddOption("файл", ApplicationCommandOptionType.Attachment, "Скриншот или видео", isRequired:true).Build(),
        new SlashCommandBuilder().WithName("материалы").WithDescription("Просмотреть доказательства по жалобе")
            .AddOption("номер", ApplicationCommandOptionType.Integer, "Номер жалобы", isRequired:true).Build(),
        new SlashCommandBuilder().WithName("жалоба-история").WithDescription("Просмотреть решения и действия по жалобе")
            .AddOption("номер", ApplicationCommandOptionType.Integer, "Номер жалобы", isRequired:true).Build(),
        new SlashCommandBuilder().WithName("жалоба-участник").WithDescription("Связать игровой ник с Discord-аккаунтом")
            .AddOption("номер", ApplicationCommandOptionType.Integer, "Номер жалобы", isRequired:true)
            .AddOption("участник", ApplicationCommandOptionType.User, "Discord-аккаунт игрока", isRequired:true).Build(),
        new SlashCommandBuilder().WithName("назначить").WithDescription("Назначить ответственного за жалобу")
            .AddOption("номер", ApplicationCommandOptionType.Integer, "Номер жалобы", isRequired:true)
            .AddOption("сотрудник", ApplicationCommandOptionType.User, "Ответственный сотрудник", isRequired:true).Build(),
        new SlashCommandBuilder().WithName("жалобы-панель").WithDescription("Опубликовать кнопку подачи жалоб").WithDefaultMemberPermissions(GuildPermission.Administrator).Build()
    ];

    private bool Reviewer(SocketInteraction interaction) => interaction.User is SocketGuildUser user &&
        (user.GuildPermissions.Administrator || settings.HasReviewerRole(user.Roles.Select(r => r.Id)));
    private void RequireReviewer(SocketInteraction interaction) => DiscordSupport.Require(Reviewer(interaction), "Недостаточно прав для просмотра жалоб.");
    private static string Status(ComplaintStatus status) => status switch
    {
        ComplaintStatus.New => "🟡 Новая", ComplaintStatus.InProgress => "🔵 В работе",
        ComplaintStatus.Waiting => "🟠 Ожидает информации", ComplaintStatus.Closed => "🟢 Закрыта", _ => "🔴 Отклонена"
    };
    public async Task<bool> HandleAsync(SocketInteraction interaction)
    {
        if (interaction is SocketSlashCommand command && command.CommandName is "жалоба" or "жалобы" or "доказательство" or "материалы" or "назначить" or "жалобы-панель" or "жалоба-история" or "жалоба-участник")
        {
            await command.EnsureDeferredAsync();
            await using var db = await factory.CreateDbContextAsync();
            switch (command.CommandName)
            {
                case "жалоба": await CreateAsync(command, db); break;
                case "жалобы": await SearchAsync(command, db); break;
                case "доказательство": await AddEvidenceAsync(command, db); break;
                case "материалы": await MaterialsAsync(command, db, command.Number("номер")); break;
                case "жалоба-история":
                    RequireReviewer(command);
                    var item = await FindAsync(db, command.Number("номер"));
                    var history = item.History.OrderByDescending(e => e.Id).Select(e => $"{e.CreatedAt:dd.MM.yyyy HH:mm} · <@{e.ActorId}> · {Status(e.Status)}\n{e.Note}");
                    await command.ReplyAsync(DiscordSupport.Cut($"Жалоба №{item.Id}\n{item.Description}\n\n{string.Join("\n\n", history)}", 1900));
                    break;
                case "жалоба-участник":
                    RequireReviewer(command);
                    var linked = await FindAsync(db, command.Number("номер"));
                    linked.AccusedId = ((IUser)command.Option("участник")!).Id;
                    await db.SaveChangesAsync();
                    await PublishAsync(db, linked);
                    await command.ReplyAsync("Discord-аккаунт связан с жалобой.");
                    break;
                case "назначить": await AssignAsync(command, db); break;
                case "жалобы-панель":
                    DiscordSupport.Require(DiscordSupport.IsAdmin(command), "Требуются права администратора.");
                    await Channel(settings.ComplaintsEntryChannelId).SendMessageAsync(embed:new EmbedBuilder().WithTitle("⚖️ Приёмная Министерства").WithDescription("Составьте обращение, опишите ситуацию и приложите доказательства. Обращение увидит только администрация.").WithColor(new Color(0xD4AF37)).Build(), components:new ComponentBuilder().WithButton("Подать жалобу","complaint:entry",ButtonStyle.Primary).Build());
                    await command.ReplyAsync("Панель опубликована."); break;
            }
            return true;
        }
        if (interaction is SocketMessageComponent component && component.Data.CustomId.StartsWith("complaint:"))
        {
            var parts = component.Data.CustomId.Split(':');
            if (parts[1] == "entry")
            {
                DiscordSupport.Require(component.ChannelId == settings.ComplaintsEntryChannelId, "Подайте жалобу в приёмной.");
                await component.RespondWithModalAsync(ComplaintForm.Build());
                return true;
            }
            RequireReviewer(component);
            var id = int.Parse(parts[2]);
            if (parts[1] is "close" or "reject" or "wait")
            {
                var modal = new ModalBuilder().WithTitle("Решение по жалобе").WithCustomId($"complaint:{parts[1]}:{id}")
                    .AddTextInput("Обоснование", "reason", TextInputStyle.Paragraph, maxLength:1000, required:true).Build();
                await component.RespondWithModalAsync(modal);
                return true;
            }
            await component.EnsureDeferredAsync();
            await using var db = await factory.CreateDbContextAsync();
            var complaint = await FindAsync(db, id);
            if (parts[1] == "materials") { await MaterialsAsync(component, db, id); return true; }
            if (parts[1] == "take") complaint.Take(component.User.Id);
            else if (parts[1] == "reopen")
            {
                DiscordSupport.Require(DiscordSupport.IsAdmin(component), "Только администратор может открыть жалобу повторно.");
                complaint.Reopen(component.User.Id);
            }
            else return false;
            await db.SaveChangesAsync();
            await PublishAsync(db, complaint);
            await DiscordSupport.NotifyAsync(client, complaint.ReporterId, $"Жалоба №{id}: {Status(complaint.Status)}.");
            await component.ReplyAsync("Статус обновлён.");
            return true;
        }
        if (interaction is SocketModal modalSubmission && modalSubmission.Data.CustomId.StartsWith("complaint:"))
        {
            await modalSubmission.EnsureDeferredAsync();
            var parts = modalSubmission.Data.CustomId.Split(':');
            await using var db = await factory.CreateDbContextAsync();
            if (parts[1] == "form")
            {
                DiscordSupport.Require(modalSubmission.ChannelId == settings.ComplaintsEntryChannelId, "Подайте жалобу в приёмной.");
                var (rule, accusedId) = parts[2] == "1"
                    ? ComplaintForm.ParseDetails(modalSubmission.ModalText("details"))
                    : (modalSubmission.ModalText("rule"), ComplaintForm.ParseAccusedId(modalSubmission.ModalText("accused")));
                var entry = new Complaint
                {
                    ReporterId = modalSubmission.User.Id, AccusedId = accusedId, Player = modalSubmission.ModalText("player"),
                    Incident = modalSubmission.ModalText("incident"), Rule = rule,
                    Description = modalSubmission.ModalText("description"), CreatedAt = DateTime.UtcNow
                };
                await SaveNewAsync(db, entry, modalSubmission.Data.Attachments ?? Array.Empty<IAttachment>());
                await modalSubmission.ReplyAsync($"Жалоба №{entry.Id} принята. Прикреплено файлов: {entry.Evidence.Count}. Дополнительные доказательства можно добавить командой /доказательство.");
                return true;
            }
            RequireReviewer(modalSubmission);
            var complaint = await FindAsync(db, int.Parse(parts[2]));
            var status = parts[1] switch { "wait" => ComplaintStatus.Waiting, "close" => ComplaintStatus.Closed, "reject" => ComplaintStatus.Rejected, _ => throw new InvalidOperationException() };
            complaint.Resolve(modalSubmission.User.Id, status, modalSubmission.ModalText("reason"));
            await db.SaveChangesAsync();
            await PublishAsync(db, complaint);
            await DiscordSupport.NotifyAsync(client, complaint.ReporterId, $"Жалоба №{complaint.Id}: {Status(status)}. {complaint.Decision}");
            await modalSubmission.ReplyAsync("Решение сохранено.");
            return true;
        }
        return false;
    }

    private async Task CreateAsync(SocketSlashCommand command, BotDatabase db)
    {
        DiscordSupport.Require(command.ChannelId == settings.ComplaintsEntryChannelId, "Подайте жалобу в приёмной.");
        var complaint = new Complaint
        {
            ReporterId = command.User.Id, AccusedId = (command.Option("участник") as IUser)?.Id,
            Player = command.Text("ник"), Incident = command.Text("время"), Rule = command.Text("пункт"),
            Description = command.Text("описание"), CreatedAt = DateTime.UtcNow
        };
        var attachments = command.Option("доказательство") is IAttachment attachment ? new[] { attachment } : Array.Empty<IAttachment>();
        await SaveNewAsync(db, complaint, attachments);
        await command.ReplyAsync($"Жалоба №{complaint.Id} принята. Дополнительные файлы можно добавить командой /доказательство.");
    }

    private async Task SaveNewAsync(BotDatabase db, Complaint complaint, IReadOnlyCollection<IAttachment> attachments)
    {
        DiscordSupport.Require(!string.IsNullOrWhiteSpace(complaint.Player) && !string.IsNullOrWhiteSpace(complaint.Description) && !string.IsNullOrWhiteSpace(complaint.Incident), "Заполните обязательные поля жалобы.");
        ValidatePrivateChannel(Channel(settings.ComplaintsInboxChannelId));
        ValidatePrivateChannel(Channel(settings.ComplaintsWorkChannelId));
        ValidatePrivateChannel(Channel(settings.ComplaintsArchiveChannelId));
        DiscordSupport.Require(attachments.Count <= 5, "Допускается до пяти файлов на жалобу.");
        complaint.History.Add(new ComplaintEvent { ActorId = complaint.ReporterId, Status = ComplaintStatus.New, CreatedAt = DateTime.UtcNow, Note = "Жалоба подана" });
        try
        {
            foreach (var attachment in attachments)
                complaint.Evidence.Add(await evidenceStore.DownloadAsync(attachment));
            db.Complaints.Add(complaint);
            await db.SaveChangesAsync();
        }
        catch
        {
            foreach (var evidence in complaint.Evidence) evidenceStore.Delete(evidence);
            throw;
        }
        await PublishAsync(db, complaint);
    }

    private async Task SearchAsync(SocketSlashCommand command, BotDatabase db)
    {
        RequireReviewer(command);
        var user = (IUser)command.Option("участник")!;
        var items = await db.Complaints.Where(c => c.ReporterId == user.Id || c.AccusedId == user.Id).OrderByDescending(c => c.Id).Take(20).ToListAsync();
        var rows = items.Select(c => $"№{c.Id} · {c.CreatedAt:dd.MM.yyyy} · {(c.ReporterId == user.Id ? "Подал" : "На участника")} · {Status(c.Status)} · {DiscordSupport.Cut(c.Decision, 70)} · сотрудник {(c.ReviewerId is ulong reviewer ? $"<@{reviewer}>" : "—")}");
        await command.ReplyAsync(items.Count == 0 ? "Жалоб нет." : DiscordSupport.Cut(string.Join("\n", rows), 1900));
    }
    private async Task AddEvidenceAsync(SocketSlashCommand command, BotDatabase db)
    {
        var complaint = await FindAsync(db, command.Number("номер"));
        DiscordSupport.Require(complaint.ReporterId == command.User.Id && !complaint.IsClosed, "Добавлять доказательства может заявитель открытой жалобы.");
        DiscordSupport.Require(complaint.Evidence.Count < 5, "Допускается до пяти файлов на жалобу.");
        complaint.Evidence.Add(await evidenceStore.DownloadAsync((IAttachment)command.Option("файл")!));
        await db.SaveChangesAsync();
        await PublishAsync(db, complaint);
        await command.ReplyAsync("Файл сохранён.");
    }
    private async Task MaterialsAsync(SocketInteraction command, BotDatabase db, int id)
    {
        RequireReviewer(command);
        var complaint = await FindAsync(db, id);
        if (complaint.Evidence.Count == 0) { await command.ReplyAsync("Сохранённых доказательств нет."); return; }
        foreach (var evidence in complaint.Evidence)
        {
            using var stream = evidenceStore.Open(evidence);
            await command.FollowupWithFileAsync(stream, evidence.FileName, ephemeral:true, text:$"Доказательство к жалобе №{complaint.Id}");
        }
    }
    private async Task AssignAsync(SocketSlashCommand command, BotDatabase db)
    {
        DiscordSupport.Require(DiscordSupport.IsAdmin(command), "Требуются права администратора.");
        var reviewer = command.Option("сотрудник") as SocketGuildUser;
        DiscordSupport.Require(reviewer != null && (reviewer.GuildPermissions.Administrator || settings.HasReviewerRole(reviewer.Roles.Select(r => r.Id))), "У участника нет прав рассмотрения жалоб.");
        var complaint = await FindAsync(db, command.Number("номер"));
        complaint.Reassign(command.User.Id, reviewer!.Id);
        await db.SaveChangesAsync();
        await PublishAsync(db, complaint);
        await command.ReplyAsync("Ответственный назначен.");
    }
    private SocketTextChannel Channel(ulong id) => client.GetChannel(id) as SocketTextChannel ?? throw new InvalidOperationException("Канал жалоб не настроен.");
    private static async Task<Complaint> FindAsync(BotDatabase db, int id) => await db.Complaints.Include(c => c.Evidence).Include(c => c.History).SingleOrDefaultAsync(c => c.Id == id) ?? throw new InvalidOperationException("Жалоба не найдена.");

    private async Task PublishAsync(BotDatabase db, Complaint complaint)
    {
        ulong channelId = complaint.Status == ComplaintStatus.New ? settings.ComplaintsInboxChannelId : complaint.IsClosed ? settings.ComplaintsArchiveChannelId : settings.ComplaintsWorkChannelId;
        var channel = Channel(channelId);
        ValidatePrivateChannel(channel);
        var embed = new EmbedBuilder().WithTitle($"⚖️ Жалоба №{complaint.Id} · {Status(complaint.Status)}")
            .WithColor(new Color(0xD4AF37)).AddField("Заявитель", $"<@{complaint.ReporterId}>", true)
            .AddField("Нарушитель", DiscordSupport.Cut($"{complaint.Player} {(complaint.AccusedId is ulong accused ? $"<@{accused}>" : "")}", 1000), true)
            .AddField("Дата", complaint.Incident, true).AddField("Пункт", string.IsNullOrWhiteSpace(complaint.Rule) ? "—" : complaint.Rule, true)
            .AddField("Ответственный", complaint.ReviewerId is ulong reviewer ? $"<@{reviewer}>" : "Не назначен", true)
            .WithDescription(complaint.Description).AddField("Файлы", $"{complaint.Evidence.Count} · /материалы номер:{complaint.Id}")
            .WithTimestamp(complaint.CreatedAt);
        if (!string.IsNullOrEmpty(complaint.Decision)) embed.AddField("Решение", complaint.Decision);
        var buttons = new ComponentBuilder().WithButton($"📎 Материалы ({complaint.Evidence.Count})", $"complaint:materials:{complaint.Id}", ButtonStyle.Secondary);
        if (complaint.IsClosed) buttons.WithButton("Открыть повторно", $"complaint:reopen:{complaint.Id}", ButtonStyle.Secondary);
        else buttons.WithButton("Взять в работу", $"complaint:take:{complaint.Id}", ButtonStyle.Primary)
            .WithButton("Нужна информация", $"complaint:wait:{complaint.Id}", ButtonStyle.Secondary)
            .WithButton("Закрыть", $"complaint:close:{complaint.Id}", ButtonStyle.Success)
            .WithButton("Отклонить", $"complaint:reject:{complaint.Id}", ButtonStyle.Danger);
        if (complaint.ChannelId == channelId && complaint.MessageId != 0 && await channel.GetMessageAsync(complaint.MessageId) is IUserMessage existing)
        {
            await existing.ModifyAsync(m => { m.Embed = embed.Build(); m.Components = buttons.Build(); });
            return;
        }
        var previousChannel = complaint.ChannelId;
        var previousMessage = complaint.MessageId;
        var message = await channel.SendMessageAsync(complaint.Status == ComplaintStatus.New ? string.Join(" ", settings.ReviewerRoleIds.Select(id => $"<@&{id}>")) : "", embed:embed.Build(), components:buttons.Build(),
            allowedMentions:complaint.Status == ComplaintStatus.New ? new AllowedMentions { RoleIds = settings.ReviewerRoleIds.ToList() } : AllowedMentions.None);
        complaint.ChannelId = channelId;
        complaint.MessageId = message.Id;
        await db.SaveChangesAsync();
        if (previousChannel != 0 && previousMessage != 0 && client.GetChannel(previousChannel) is IMessageChannel old)
            if (await old.GetMessageAsync(previousMessage) is IUserMessage oldMessage)
                await oldMessage.DeleteAsync();
    }

    private void ValidatePrivateChannel(SocketTextChannel channel)
    {
        DiscordSupport.Require(channel.GetPermissionOverwrite(channel.Guild.EveryoneRole)?.ViewChannel == PermValue.Deny,
            "Канал жалоб должен быть скрыт от всех участников.");
        foreach (var overwrite in channel.PermissionOverwrites.Where(p => p.Permissions.ViewChannel == PermValue.Allow))
        {
            var allowed = overwrite.TargetType == PermissionTarget.Role
                ? settings.ReviewerRoleIds.Contains(overwrite.TargetId) || channel.Guild.GetRole(overwrite.TargetId)?.Permissions.Administrator == true
                : overwrite.TargetId == channel.Guild.CurrentUser.Id || channel.Guild.GetUser(overwrite.TargetId)?.GuildPermissions.Administrator == true;
            DiscordSupport.Require(allowed, "Канал жалоб открыт посторонней роли или участнику. Исправьте доступ.");
        }
    }

    public void ValidateConfiguration()
    {
        var guild = client.GetGuild(settings.GuildId) ?? throw new InvalidOperationException("Сервер не найден.");
        DiscordSupport.Require(settings.ReviewerRoleIds.All(id => guild.GetRole(id) != null), "Роль рассмотрения жалоб не найдена.");
        DiscordSupport.Require(Channel(settings.ComplaintsEntryChannelId).Guild.Id == guild.Id, "Приёмная должна быть на настроенном сервере.");
        foreach (var channelId in new[] { settings.ComplaintsInboxChannelId, settings.ComplaintsWorkChannelId, settings.ComplaintsArchiveChannelId })
        {
            var channel = Channel(channelId);
            DiscordSupport.Require(channel.Guild.Id == guild.Id, "Каналы жалоб должны быть на настроенном сервере.");
            ValidatePrivateChannel(channel);
        }
    }

    public async Task ReconcileAsync(bool refreshAll = false)
    {
        await using var db = await factory.CreateDbContextAsync();
        var missing = await db.Complaints.Include(c => c.Evidence).Where(c => refreshAll || c.MessageId == 0 ||
            c.Status == ComplaintStatus.New && c.ChannelId != settings.ComplaintsInboxChannelId ||
            (c.Status == ComplaintStatus.Closed || c.Status == ComplaintStatus.Rejected) && c.ChannelId != settings.ComplaintsArchiveChannelId ||
            (c.Status == ComplaintStatus.InProgress || c.Status == ComplaintStatus.Waiting) && c.ChannelId != settings.ComplaintsWorkChannelId).ToListAsync();
        foreach (var item in missing) await PublishAsync(db, item);
    }
}
