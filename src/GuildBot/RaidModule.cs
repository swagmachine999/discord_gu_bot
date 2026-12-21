using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;

namespace GuildBot;

public sealed class RaidModule(DiscordSocketClient client, IDbContextFactory<BotDatabase> factory, BotSettings settings) : IDiscordModule
{
    public IReadOnlyList<SlashCommandProperties> Commands => !settings.RaidsEnabled ? [] :
    [
        new SlashCommandBuilder().WithName("рейд-создать").WithDescription("Открыть запись на рейд")
            .AddOption(RaidChoice()).AddOption("время", ApplicationCommandOptionType.String, "Дата, время и часовой пояс", isRequired:true, maxLength:100)
            .AddOption("условия", ApplicationCommandOptionType.String, "Требования и условия добычи", maxLength:500).Build(),
        new SlashCommandBuilder().WithName("рейд-заявка").WithDescription("Подать заявку на рейд")
            .AddOption(new SlashCommandOptionBuilder().WithName("номер").WithDescription("Выберите открытый рейд").WithType(ApplicationCommandOptionType.Integer).WithAutocomplete(true).WithRequired(true))
            .AddOption("ник", ApplicationCommandOptionType.String, "Игровой ник", isRequired:true, maxLength:60)
            .AddOption("уровень", ApplicationCommandOptionType.Integer, "Подтвердите 60 уровень", isRequired:true, minValue:60, maxValue:60).AddOption(DiscordSupport.ClassOption()).AddOption("специализация", ApplicationCommandOptionType.String, "Специализация", isRequired:true, maxLength:60)
            .AddOption(DiscordSupport.LocalizedRoleOption()).AddOption(KnowledgeChoice()).AddOption(GearChoice()).Build(),
        new SlashCommandBuilder().WithName("рейд-закрыть").WithDescription("Закрыть запись на рейд")
            .AddOption("номер", ApplicationCommandOptionType.Integer, "Номер сбора", isRequired:true, minValue:1).Build()
    ];

    private static SlashCommandOptionBuilder RaidChoice()
    {
        var option = new SlashCommandOptionBuilder().WithName("рейд").WithDescription("Выберите рейд").WithType(ApplicationCommandOptionType.Integer).WithRequired(true);
        foreach (var raid in RaidCatalog.Raids) option.AddChoice(raid.Name, raid.Id);
        return option;
    }

    private static SlashCommandOptionBuilder KnowledgeChoice()
    {
        var option = new SlashCommandOptionBuilder().WithName("тактики").WithDescription("Знание тактик").WithType(ApplicationCommandOptionType.String).WithRequired(true);
        foreach (var value in Enum.GetValues<RaidKnowledge>()) option.AddChoice(RaidCatalog.Knowledge(value), value.ToString());
        return option;
    }

    private static SlashCommandOptionBuilder GearChoice()
    {
        var option = new SlashCommandOptionBuilder().WithName("экипировка").WithDescription("Текущая экипировка").WithType(ApplicationCommandOptionType.String).WithRequired(true);
        foreach (var value in Enum.GetValues<RaidGear>()) option.AddChoice(RaidCatalog.Gear(value), value.ToString());
        return option;
    }

    private SocketTextChannel Channel(ulong id) => client.GetChannel(id) as SocketTextChannel
        ?? throw new InvalidOperationException("Канал рейдов не настроен.");

    private async Task<bool> IsLeaderAsync(ulong userId)
    {
        var guild = client.GetGuild(settings.GuildId);
        if (guild == null) return false;
        var member = guild.GetUser(userId) ?? await client.Rest.GetGuildUserAsync(guild.Id, userId) as IGuildUser;
        return member != null && (member.GuildPermissions.Administrator || member.RoleIds.Contains(settings.RaidLeaderRoleId));
    }

    private bool PrivateReviewChannel()
    {
        var channel = Channel(settings.RaidReviewChannelId);
        return channel.GetPermissionOverwrite(channel.Guild.EveryoneRole)?.ViewChannel == PermValue.Deny &&
            channel.PermissionOverwrites.Where(p => p.Permissions.ViewChannel == PermValue.Allow).All(p =>
                p.TargetType == PermissionTarget.Role
                    ? p.TargetId == settings.RaidLeaderRoleId || channel.Guild.GetRole(p.TargetId)?.Permissions.Administrator == true
                    : p.TargetId == client.CurrentUser.Id || p.TargetId == channel.Guild.OwnerId);
    }

    public async Task<bool> HandleAsync(SocketInteraction interaction)
    {
        if (!settings.RaidsEnabled) return false;
        if (interaction is SocketAutocompleteInteraction autocomplete && autocomplete.Data.CommandName == "рейд-заявка")
        {
            await using var searchDb = await factory.CreateDbContextAsync();
            var raids = await searchDb.Raids.Where(r => r.ClosedAt == null).OrderByDescending(r => r.Id).Take(100).ToListAsync();
            var search = autocomplete.Data.Current.Value?.ToString() ?? "";
            var choices = raids.Select(r => new AutocompleteResult(DiscordSupport.Cut($"{r.Definition.Name} · №{r.Id} · {r.Schedule}", 100), r.Id))
                .Where(r => r.Name.Contains(search, StringComparison.OrdinalIgnoreCase)).Take(25);
            await autocomplete.RespondAsync(choices);
            return true;
        }
        if (interaction is SocketSlashCommand command && command.CommandName is "рейд-создать" or "рейд-заявка" or "рейд-закрыть")
        {
            await using var db = await factory.CreateDbContextAsync();
            if (command.CommandName == "рейд-создать")
            {
                DiscordSupport.Require(await IsLeaderAsync(command.User.Id), "Действие доступно рейд-лидеру.");
                DiscordSupport.Require(command.ChannelId == settings.RaidScheduleChannelId, "Откройте расписание рейдов.");
                var raid = new RaidRecruitment
                {
                    RaidId = command.Number("рейд"), LeaderId = command.User.Id, Schedule = command.Text("время").Trim(),
                    Description = command.Text("условия"), CreatedAt = DateTime.UtcNow
                };
                DiscordSupport.Require(!string.IsNullOrWhiteSpace(raid.Schedule), "Укажите время рейда.");
                _ = raid.Definition;
                db.Raids.Add(raid);
                await db.SaveChangesAsync();
                await PublishScheduleAsync(db, raid);
                await command.ReplyAsync($"Запись №{raid.Id} открыта.");
                return true;
            }
            var recruitment = await db.Raids.Include(r => r.Applications).SingleOrDefaultAsync(r => r.Id == command.Number("номер"))
                ?? throw new InvalidOperationException("Рейд не найден.");
            if (command.CommandName == "рейд-закрыть")
            {
                DiscordSupport.Require(await IsLeaderAsync(command.User.Id) && recruitment.LeaderId == command.User.Id, "Действие доступно лидеру этого рейда.");
                recruitment.ClosedAt ??= DateTime.UtcNow;
                await db.SaveChangesAsync();
                await PublishScheduleAsync(db, recruitment);
                foreach (var application in recruitment.Applications) await UpdateCardsAsync(db, recruitment, application);
                await command.ReplyAsync("Запись закрыта.");
                return true;
            }
            DiscordSupport.Require(command.ChannelId == settings.RaidEntryChannelId, "Подайте заявку в канале записи на рейды.");
            DiscordSupport.Require(command.User is SocketGuildUser member && (member.GuildPermissions.Administrator || settings.HasRegisteredRole(member.Roles.Select(r => r.Id))), "Сначала пройдите регистрацию.");
            DiscordSupport.Require(PrivateReviewChannel(), "Канал управления рейдами должен быть закрыт.");
            DiscordSupport.Require(command.Number("уровень") == 60, "Для рейда требуется 60 уровень.");
            var candidate = new RaidApplication
            {
                UserId = command.User.Id, Nickname = command.Text("ник").Trim(), Class = command.Text("класс"),
                Specialization = command.Text("специализация").Trim(), Role = Enum.Parse<CombatRole>(command.Text("роль")),
                Knowledge = Enum.Parse<RaidKnowledge>(command.Text("тактики")), Gear = Enum.Parse<RaidGear>(command.Text("экипировка"))
            };
            recruitment.Apply(candidate);
            await db.SaveChangesAsync();
            await UpdateCardsAsync(db, recruitment, candidate);
            await command.ReplyAsync("Заявка отправлена рейд-лидеру.");
            return true;
        }
        if (interaction is not SocketMessageComponent component || !component.Data.CustomId.StartsWith("raid:")) return false;
        var parts = component.Data.CustomId.Split(':');
        await using var context = await factory.CreateDbContextAsync();
        var raidId = int.Parse(parts[1]);
        var current = await context.Raids.Include(r => r.Applications).SingleOrDefaultAsync(r => r.Id == raidId)
            ?? throw new InvalidOperationException("Рейд не найден.");
        DiscordSupport.Require(await IsLeaderAsync(component.User.Id) && current.LeaderId == component.User.Id, "Действие доступно лидеру этого рейда.");
        var selected = current.Applications.SingleOrDefault(a => a.Id == int.Parse(parts[2])) ?? throw new InvalidOperationException("Заявка не найдена.");
        var status = Enum.Parse<RaidApplicationStatus>(parts[3]);
        if (selected.Status != status)
        {
            current.Decide(selected, status);
            await context.SaveChangesAsync();
            await DiscordSupport.NotifyAsync(client, selected.UserId, $"Рейд {current.Definition.Name} №{current.Id}: {Status(status)}.");
        }
        await UpdateCardsAsync(context, current, selected);
        await PublishScheduleAsync(context, current);
        await component.ReplyAsync("Решение сохранено.");
        return true;
    }

    private static string Status(RaidApplicationStatus status) => status switch
    {
        RaidApplicationStatus.Accepted => "🟢 Принят",
        RaidApplicationStatus.Reserve => "🟡 В резерве",
        RaidApplicationStatus.Rejected => "🔴 Отклонён",
        RaidApplicationStatus.Withdrawn => "Отозвана",
        _ => "Ожидает рассмотрения"
    };

    private static Embed Card(RaidRecruitment raid, RaidApplication candidate) => new EmbedBuilder()
        .WithTitle($"🐲 {raid.Definition.Name} · сбор №{raid.Id} · заявка №{candidate.Id}")
        .WithColor(new Color(0xD4AF37)).WithDescription(Status(candidate.Status))
        .AddField("Игрок", $"<@{candidate.UserId}> · {candidate.Nickname} · 60 ур.")
        .AddField("Класс и специализация", $"{candidate.Class} · {candidate.Specialization} · {Catalog.RoleName(candidate.Role)}")
        .AddField("Знание тактик", RaidCatalog.Knowledge(candidate.Knowledge))
        .AddField("Экипировка", RaidCatalog.Gear(candidate.Gear)).Build();

    private static MessageComponent Buttons(RaidRecruitment raid, RaidApplication application)
    {
        var buttons = new ComponentBuilder();
        if (raid.ClosedAt == null && application.Status is RaidApplicationStatus.Pending or RaidApplicationStatus.Reserve or RaidApplicationStatus.Accepted)
        {
            if (application.Status != RaidApplicationStatus.Accepted) buttons.WithButton("Принять", $"raid:{raid.Id}:{application.Id}:Accepted", ButtonStyle.Success);
            if (application.Status != RaidApplicationStatus.Reserve) buttons.WithButton("В резерв", $"raid:{raid.Id}:{application.Id}:Reserve", ButtonStyle.Secondary);
            buttons.WithButton("Отклонить", $"raid:{raid.Id}:{application.Id}:Rejected", ButtonStyle.Danger);
        }
        return buttons.Build();
    }

    private async Task PublishScheduleAsync(BotDatabase db, RaidRecruitment raid)
    {
        var channel = Channel(settings.RaidScheduleChannelId);
        var accepted = raid.Applications.Where(a => a.Status == RaidApplicationStatus.Accepted).ToList();
        var description = $"Лидер: <@{raid.LeaderId}>\nВремя: {raid.Schedule}\n{raid.Description}\n" +
            $"Состав: {accepted.Count}/{raid.Definition.Capacity}\n" +
            string.Join("\n", accepted.Select(a => $"{Catalog.RoleName(a.Role)} · {a.Nickname} · {a.Class}")) +
            (raid.ClosedAt == null ? $"\nЗапись: <#{settings.RaidEntryChannelId}> · команда /рейд-заявка номер:{raid.Id}" : "\nЗапись закрыта.");
        var embed = new EmbedBuilder().WithTitle($"🐲 {raid.Definition.Name} · №{raid.Id}").WithDescription(description)
            .WithColor(new Color(0x3B5998)).Build();
        if (raid.MessageId != 0 && await channel.GetMessageAsync(raid.MessageId) is IUserMessage message)
            await message.ModifyAsync(m => m.Embed = embed);
        else
        {
            raid.MessageId = (await channel.SendMessageAsync(embed:embed, allowedMentions:AllowedMentions.None)).Id;
            await db.SaveChangesAsync();
        }
    }

    private async Task UpdateCardsAsync(BotDatabase db, RaidRecruitment raid, RaidApplication application)
    {
        DiscordSupport.Require(PrivateReviewChannel(), "Канал управления рейдами должен быть закрыт.");
        var channel = Channel(settings.RaidReviewChannelId);
        var embed = Card(raid, application);
        var buttons = Buttons(raid, application);
        if (application.ReviewMessageId != 0 && await channel.GetMessageAsync(application.ReviewMessageId) is IUserMessage review)
            await review.ModifyAsync(m => { m.Embed = embed; m.Components = buttons; });
        else
        {
            application.ReviewMessageId = (await channel.SendMessageAsync(embed:embed, components:buttons, allowedMentions:AllowedMentions.None)).Id;
            await db.SaveChangesAsync();
        }
        try
        {
            if (!await IsLeaderAsync(raid.LeaderId)) return;
            var user = await client.Rest.GetUserAsync(raid.LeaderId);
            if (user == null) return;
            var dm = await user.CreateDMChannelAsync();
            if (application.DirectMessageId != 0 && await dm.GetMessageAsync(application.DirectMessageId) is IUserMessage direct)
                await direct.ModifyAsync(m => { m.Embed = embed; m.Components = buttons; });
            else
            {
                var sent = await dm.SendMessageAsync(embed:embed, components:buttons, allowedMentions:AllowedMentions.None);
                application.DirectChannelId = dm.Id;
                application.DirectMessageId = sent.Id;
                await db.SaveChangesAsync();
            }
        }
        catch (Discord.Net.HttpException) { }
    }
}
