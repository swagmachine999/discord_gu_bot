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
            .AddOption("уровень", ApplicationCommandOptionType.Integer, "Подтвердите 60 уровень", isRequired:true, minValue:60, maxValue:60).AddOption(DiscordSupport.ClassOption()).AddOption("специализация", ApplicationCommandOptionType.String, "Специализация", isRequired:true, maxLength:60)
            .AddOption(DiscordSupport.LocalizedRoleOption()).AddOption(KnowledgeChoice()).AddOption(GearChoice()).AddOption("ник", ApplicationCommandOptionType.String, "Другой персонаж", maxLength:60).Build(),
        new SlashCommandBuilder().WithName("рейд-закрыть").WithDescription("Закрыть запись на рейд")
            .AddOption("номер", ApplicationCommandOptionType.Integer, "Номер сбора", isRequired:true, minValue:1).Build(),
        new SlashCommandBuilder().WithName("рейд-панели").WithDescription("Опубликовать панели рейдов")
            .WithDefaultMemberPermissions(GuildPermission.Administrator).Build()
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
        if (interaction is SocketSlashCommand panel && panel.CommandName == "рейд-панели")
        {
            DiscordSupport.Require(DiscordSupport.IsAdmin(panel), "Требуются права администратора.");
            await PublishPanelsAsync();
            await panel.ReplyAsync("Панели рейдов опубликованы.");
            return true;
        }
        if (interaction is SocketModal modal && modal.Data.CustomId.StartsWith("raid:"))
        {
            await HandleFormAsync(modal);
            return true;
        }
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
                DiscordSupport.Require(command.ChannelId == settings.RaidCreateChannel || command.ChannelId == settings.RaidScheduleChannelId, "Откройте канал создания рейдов.");
                await CreateAsync(command, db, command.Number("рейд"), command.Text("время"), command.Text("условия"));
                return true;
            }
            var recruitment = await db.Raids.Include(r => r.Applications).SingleOrDefaultAsync(r => r.Id == command.Number("номер"))
                ?? throw new InvalidOperationException("Рейд не найден.");
            if (command.CommandName == "рейд-закрыть")
            {
                await CloseAsync(command, db, recruitment);
                return true;
            }
            DiscordSupport.Require(command.ChannelId == settings.RaidEntryChannelId, "Подайте заявку в канале записи на рейды.");
            DiscordSupport.Require(command.User is SocketGuildUser member && (member.GuildPermissions.Administrator || settings.HasRegisteredRole(member.Roles.Select(r => r.Id))), "Сначала пройдите регистрацию.");
            DiscordSupport.Require(PrivateReviewChannel(), "Канал управления рейдами должен быть закрыт.");
            DiscordSupport.Require(command.Number("уровень") == 60, "Для рейда требуется 60 уровень.");
            await CharacterNames.RequireMemberNameAsync(db, settings, command);
            var candidate = new RaidApplication
            {
                UserId = command.User.Id, Nickname = await CharacterNames.ResolveAsync(db, command.User.Id, command.Text("ник")), Class = command.Text("класс"),
                Specialization = command.Text("специализация").Trim(), Role = Enum.Parse<CombatRole>(command.Text("роль")),
                Knowledge = Enum.Parse<RaidKnowledge>(command.Text("тактики")), Gear = Enum.Parse<RaidGear>(command.Text("экипировка"))
            };
            await SubmitAsync(command, db, recruitment, candidate);
            return true;
        }
        if (interaction is not SocketMessageComponent component || !component.Data.CustomId.StartsWith("raid:")) return false;
        var parts = component.Data.CustomId.Split(':');
        if (await HandlePanelAsync(component, parts)) return true;
        await using var context = await factory.CreateDbContextAsync();
        if (parts[1] == "close")
        {
            await CloseAsync(component, context, await FindAsync(context, int.Parse(parts[2])));
            return true;
        }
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

    private bool Registered(SocketInteraction interaction) => interaction.User is SocketGuildUser member &&
        (member.GuildPermissions.Administrator || settings.HasRegisteredRole(member.Roles.Select(role => role.Id)));

    private bool ApplicationChannel(SocketInteraction interaction) => interaction.ChannelId == settings.RaidEntryChannelId ||
        interaction.ChannelId == settings.RaidScheduleChannelId;

    private static async Task<RaidRecruitment> FindAsync(BotDatabase db, int id) =>
        await db.Raids.Include(r => r.Applications).SingleOrDefaultAsync(r => r.Id == id) ?? throw new InvalidOperationException("Рейд не найден.");

    private static SelectMenuBuilder Select(string customId, string placeholder) => new SelectMenuBuilder()
        .WithCustomId(customId).WithPlaceholder(placeholder).WithMinValues(1).WithMaxValues(1);

    private async Task<bool> HandlePanelAsync(SocketMessageComponent component, string[] parts)
    {
        var action = parts[1];
        if (action == "create")
        {
            DiscordSupport.Require(component.ChannelId == settings.RaidCreateChannel && await IsLeaderAsync(component.User.Id), "Действие доступно рейд-лидеру.");
            await component.RespondWithModalAsync(RaidForms.Create());
            return true;
        }
        if (action is not ("entry" or "select" or "apply" or "class" or "role")) return false;
        DiscordSupport.Require(ApplicationChannel(component) && Registered(component), "Сначала пройдите регистрацию.");
        if (action == "entry")
        {
            await using var db = await factory.CreateDbContextAsync();
            var active = await db.Raids.Where(r => r.ClosedAt == null).OrderByDescending(r => r.Id).Take(25).ToListAsync();
            if (active.Count == 0) { await component.ReplyAsync("Пока нет открытых рейдов."); return true; }
            var select = Select("raid:select", "Выберите рейд");
            foreach (var raid in active) select.AddOption(DiscordSupport.Cut($"{raid.Definition.Name} · №{raid.Id} · {raid.Schedule}", 100), raid.Id.ToString());
            await component.RespondAsync("Выберите открытый рейд.", components: new ComponentBuilder().WithSelectMenu(select).Build(), ephemeral:true);
            return true;
        }
        var id = action == "select" ? int.Parse(component.Data.Values.Single()) : int.Parse(parts[2]);
        if (action is "select" or "apply")
        {
            var select = Select($"raid:class:{id}", "Выберите класс");
            for (var index = 0; index < Catalog.Classes.Length; index++) select.AddOption(Catalog.ClassLabel(Catalog.Classes[index]), index.ToString());
            var menu = new ComponentBuilder().WithSelectMenu(select).Build();
            if (action == "select") await component.UpdateAsync(message => { message.Content = "Выберите класс персонажа."; message.Components = menu; });
            else await component.RespondAsync("Выберите класс персонажа.", components:menu, ephemeral:true);
            return true;
        }
        if (action == "class")
        {
            var select = Select($"raid:role:{id}:{component.Data.Values.Single()}", "Выберите роль");
            foreach (var role in Enum.GetValues<CombatRole>()) select.AddOption(Catalog.RoleName(role), role.ToString());
            await component.UpdateAsync(message => { message.Content = "Выберите роль в рейде."; message.Components = new ComponentBuilder().WithSelectMenu(select).Build(); });
            return true;
        }
        await component.RespondWithModalAsync(RaidForms.Apply(id, int.Parse(parts[3]), Enum.Parse<CombatRole>(component.Data.Values.Single()), await CharacterNames.FindAsync(factory, component.User.Id)));
        return true;
    }

    private async Task HandleFormAsync(SocketModal modal)
    {
        var parts = modal.Data.CustomId.Split(':');
        await using var db = await factory.CreateDbContextAsync();
        if (parts[1] == "create-form")
        {
            DiscordSupport.Require(modal.ChannelId == settings.RaidCreateChannel && await IsLeaderAsync(modal.User.Id), "Действие доступно рейд-лидеру.");
            await CreateAsync(modal, db, int.Parse(Selected(modal, "raid-type")), modal.ModalText("schedule"), modal.ModalText("conditions"));
            return;
        }
        DiscordSupport.Require(ApplicationChannel(modal) && Registered(modal), "Сначала пройдите регистрацию.");
        DiscordSupport.Require(modal.ModalText("level").Trim() == "60", "Для рейда требуется 60 уровень.");
        var raid = await FindAsync(db, int.Parse(parts[2]));
        var index = int.Parse(parts[3]);
        DiscordSupport.Require(index >= 0 && index < Catalog.Classes.Length, "Выберите класс.");
        await CharacterNames.RequireMemberNameAsync(db, settings, modal);
        var candidate = new RaidApplication
        {
            UserId = modal.User.Id, Nickname = modal.ModalText("nickname").Trim(), Class = Catalog.Classes[index],
            Specialization = modal.ModalText("specialization").Trim(), Role = Enum.Parse<CombatRole>(parts[4]),
            Knowledge = Enum.Parse<RaidKnowledge>(Selected(modal, "knowledge")), Gear = Enum.Parse<RaidGear>(Selected(modal, "gear"))
        };
        await SubmitAsync(modal, db, raid, candidate);
    }

    private static string Selected(SocketModal modal, string id) => modal.Data.Components.Single(c => c.CustomId == id).Values.Single();

    private async Task CreateAsync(SocketInteraction interaction, BotDatabase db, int raidId, string schedule, string conditions)
    {
        DiscordSupport.Require(!string.IsNullOrWhiteSpace(schedule), "Укажите время рейда.");
        var raid = new RaidRecruitment { RaidId = raidId, LeaderId = interaction.User.Id, Schedule = schedule.Trim(), Description = conditions.Trim(), CreatedAt = DateTime.UtcNow };
        _ = raid.Definition;
        db.Raids.Add(raid);
        await db.SaveChangesAsync();
        await PublishScheduleAsync(db, raid);
        await interaction.ReplyAsync($"Запись на рейд №{raid.Id} открыта. [Карточка рейда](https://discord.com/channels/{settings.GuildId}/{settings.RaidScheduleChannelId}/{raid.MessageId}).");
    }

    private async Task SubmitAsync(SocketInteraction interaction, BotDatabase db, RaidRecruitment raid, RaidApplication application)
    {
        DiscordSupport.Require(PrivateReviewChannel(), "Канал управления рейдами должен быть закрыт.");
        raid.Apply(application);
        await db.SaveChangesAsync();
        await UpdateCardsAsync(db, raid, application);
        await interaction.ReplyAsync("Заявка отправлена рейд-лидеру.");
    }

    private async Task CloseAsync(SocketInteraction interaction, BotDatabase db, RaidRecruitment raid)
    {
        DiscordSupport.Require(await IsLeaderAsync(interaction.User.Id) && raid.LeaderId == interaction.User.Id, "Действие доступно лидеру этого рейда.");
        raid.ClosedAt ??= DateTime.UtcNow;
        await db.SaveChangesAsync();
        await PublishScheduleAsync(db, raid);
        foreach (var application in raid.Applications) await UpdateCardsAsync(db, raid, application);
        await interaction.ReplyAsync("Запись закрыта.");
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

    public async Task PublishPanelsAsync()
    {
        await PublishPanelAsync(settings.RaidCreateChannel, "🐲 Собрать рейд", "Рейд-лидеры выбирают рейд, указывают дату, время и условия. Карточка появится в расписании.", "Собрать рейд", "raid:create");
        await PublishPanelAsync(settings.RaidEntryChannelId, "📋 Запись на рейд", "Выберите открытый рейд и заполните анкету персонажа 60 уровня. Заявку рассмотрит рейд-лидер.", "Подать заявку", "raid:entry");
        await using var db = await factory.CreateDbContextAsync();
        foreach (var raid in await db.Raids.Include(r => r.Applications).Where(r => r.ClosedAt == null).ToListAsync())
            await PublishScheduleAsync(db, raid);
    }

    private async Task PublishPanelAsync(ulong channelId, string title, string description, string label, string customId)
    {
        var channel = Channel(channelId);
        var embed = new EmbedBuilder().WithTitle(title).WithDescription(description).WithColor(new Color(0x3B5998)).Build();
        var components = new ComponentBuilder().WithButton(label, customId, ButtonStyle.Primary).Build();
        var messages = await channel.GetMessagesAsync(50).FlattenAsync();
        var panel = messages.OfType<IUserMessage>().FirstOrDefault(message => message.Author.Id == client.CurrentUser.Id &&
            message.Components.OfType<ActionRowComponent>().SelectMany(row => row.Components).OfType<ButtonComponent>().Any(button => button.CustomId == customId));
        if (panel != null) await panel.ModifyAsync(message => { message.Embed = embed; message.Components = components; });
        else await channel.SendMessageAsync(embed:embed, components:components, allowedMentions:AllowedMentions.None);
    }

    private async Task PublishScheduleAsync(BotDatabase db, RaidRecruitment raid)
    {
        var channel = Channel(settings.RaidScheduleChannelId);
        var accepted = raid.Applications.Where(a => a.Status == RaidApplicationStatus.Accepted).ToList();
        var description = $"Лидер: <@{raid.LeaderId}>\nВремя: {raid.Schedule}\n{raid.Description}\n" +
            $"Состав: {accepted.Count}/{raid.Definition.Capacity}\n" +
            string.Join("\n", accepted.Select(a => $"{Catalog.RoleName(a.Role)} · {DiscordSupport.Cut(a.Nickname, 35)} · {a.Class}")) +
            (raid.ClosedAt == null ? $"\nЗапись: <#{settings.RaidEntryChannelId}>" : "\nЗапись закрыта.");
        var embed = new EmbedBuilder().WithTitle($"🐲 {raid.Definition.Name} · №{raid.Id}").WithDescription(description)
            .WithColor(new Color(0x3B5998)).Build();
        var buttons = new ComponentBuilder();
        if (raid.ClosedAt == null)
        {
            buttons.WithButton("Подать заявку", $"raid:apply:{raid.Id}", ButtonStyle.Primary);
            buttons.WithButton("Закрыть запись", $"raid:close:{raid.Id}", ButtonStyle.Danger);
        }
        if (raid.MessageId != 0 && await channel.GetMessageAsync(raid.MessageId) is IUserMessage message)
            await message.ModifyAsync(m => { m.Embed = embed; m.Components = buttons.Build(); });
        else
        {
            raid.MessageId = (await channel.SendMessageAsync(embed:embed, components:buttons.Build(), allowedMentions:AllowedMentions.None)).Id;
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
