using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;

namespace GuildBot;

public sealed class DungeonModule(DiscordSocketClient client, IDbContextFactory<BotDatabase> factory, BotSettings settings) : IDiscordModule
{
    public IReadOnlyList<SlashCommandProperties> Commands =>
    [
        new SlashCommandBuilder().WithName("группа").WithDescription("Создать сбор в подземелье")
            .AddOption(new SlashCommandOptionBuilder().WithName("подземелье").WithDescription("Выберите подземелье").WithType(ApplicationCommandOptionType.Integer).WithRequired(true).WithAutocomplete(true))
            .AddOption("ник", ApplicationCommandOptionType.String, "Игровой ник лидера", isRequired:true, maxLength:60)
            .AddOption("уровень", ApplicationCommandOptionType.Integer, "Уровень персонажа", isRequired:true, minValue:1, maxValue:60)
            .AddOption(DiscordSupport.ClassOption()).AddOption("специализация", ApplicationCommandOptionType.String, "Специализация", isRequired:true, maxLength:60)
            .AddOption(DiscordSupport.LocalizedRoleOption())
            .AddOption(new SlashCommandOptionBuilder().WithName("гильдия").WithDescription("Принадлежность к гильдии").WithType(ApplicationCommandOptionType.String).WithRequired(true)
                .AddChoice(GuildAffiliation.Ministry, "ministry").AddChoice("Другая гильдия", "other").AddChoice(GuildAffiliation.NoGuild, "none"))
            .AddOption("название-гильдии", ApplicationCommandOptionType.String, "Название другой гильдии", maxLength:60)
            .AddOption("танк", ApplicationCommandOptionType.User, "Уже есть танк")
            .AddOption("хил", ApplicationCommandOptionType.User, "Уже есть хил")
            .AddOption("дд1", ApplicationCommandOptionType.User, "Уже есть ДД")
            .AddOption("дд2", ApplicationCommandOptionType.User, "Уже есть второй ДД")
            .AddOption("дд3", ApplicationCommandOptionType.User, "Уже есть третий ДД").Build(),
        new SlashCommandBuilder().WithName("подземелья-панель").WithDescription("Опубликовать меню поиска групп").WithDefaultMemberPermissions(GuildPermission.Administrator).Build(),
        new SlashCommandBuilder().WithName("группа-управление").WithDescription("Открыть управление своими активными группами")
            .AddOption("номер", ApplicationCommandOptionType.Integer, "Номер группы (необязательно)", minValue:1).Build(),
        new SlashCommandBuilder().WithName("группа-исключить").WithDescription("Исключить участника из своей группы")
            .AddOption("номер", ApplicationCommandOptionType.Integer, "Номер группы", isRequired:true)
            .AddOption("участник", ApplicationCommandOptionType.User, "Участник", isRequired:true).Build(),
        new SlashCommandBuilder().WithName("группа-передать").WithDescription("Передать лидерство участнику своей группы")
            .AddOption("номер", ApplicationCommandOptionType.Integer, "Номер группы", isRequired:true)
            .AddOption("участник", ApplicationCommandOptionType.User, "Новый лидер", isRequired:true)
            .AddOption("ник", ApplicationCommandOptionType.String, "Игровой ник нового лидера", isRequired:true, maxLength:60).Build(),
        new SlashCommandBuilder().WithName("группа-добавить").WithDescription("Указать игрока, который уже в вашей игровой группе")
            .AddOption("номер", ApplicationCommandOptionType.Integer, "Номер группы", isRequired:true)
            .AddOption("участник", ApplicationCommandOptionType.User, "Участник", isRequired:true)
            .AddOption(DiscordSupport.LocalizedRoleOption()).Build()
    ];
    private SocketTextChannel Channel => client.GetChannel(settings.DungeonChannelId) as SocketTextChannel ?? throw new InvalidOperationException("Канал подземелий не настроен.");
    private SocketTextChannel EntryChannel => client.GetChannel(settings.DungeonEntryChannel) as SocketTextChannel ?? throw new InvalidOperationException("Канал создания групп не настроен.");
    private static async Task<DungeonGroup> FindAsync(BotDatabase db, int id) => await db.Groups.Include(g => g.Members).Include(g => g.Applications).SingleOrDefaultAsync(g => g.Id == id) ?? throw new InvalidOperationException("Группа не найдена.");

    public async Task<bool> HandleAsync(SocketInteraction interaction)
    {
        if (interaction is SocketAutocompleteInteraction autocomplete && autocomplete.Data.CommandName == "группа")
        {
            var search = autocomplete.Data.Current.Value?.ToString() ?? "";
            var suggestions = Catalog.Dungeons.Where(d => d.Label.Contains(search, StringComparison.OrdinalIgnoreCase)).Take(25)
                .Select(d => new AutocompleteResult(d.Label, d.Id));
            await autocomplete.RespondAsync(suggestions);
            return true;
        }
        if (interaction is SocketSlashCommand command && command.CommandName is "группа" or "подземелья-панель" or "группа-управление" or "группа-исключить" or "группа-передать" or "группа-добавить")
        {
            await command.EnsureDeferredAsync();
            if (command.CommandName == "подземелья-панель")
            {
                DiscordSupport.Require(DiscordSupport.IsAdmin(command), "Требуются права администратора.");
                await EntryChannel.SendMessageAsync(embed:new EmbedBuilder().WithTitle("🏰 Собрать группу")
                    .WithDescription($"Нажмите «Собрать группу», чтобы открыть анкету. Активные сборы: <#{settings.DungeonChannelId}>. Управление своими группами: `/группа-управление`.").WithColor(new Color(0xD4AF37)).Build(),
                    components:new ComponentBuilder().WithButton("Собрать группу", "dungeon:entry", ButtonStyle.Primary).Build());
                await command.ReplyAsync("Панель опубликована.");
                return true;
            }
            await using var db = await factory.CreateDbContextAsync();
            if (command.CommandName == "группа") await CreateAsync(command, db);
            else if (command.CommandName == "группа-управление") await ManageGroupsAsync(command, db);
            else
            {
                var existing = await FindAsync(db, command.Number("номер"));
                var member = (IUser)command.Option("участник")!;
                if (command.CommandName == "группа-исключить") existing.RemoveMember(command.User.Id, member.Id);
                else if (command.CommandName == "группа-передать") existing.Transfer(command.User.Id, member.Id, command.Text("ник"));
                else
                {
                    if (member is not SocketGuildUser guildMember || guildMember.IsBot) throw new InvalidOperationException("Укажите участника сервера.");
                    existing.AddExisting(command.User.Id, ExistingMember(guildMember, Enum.Parse<CombatRole>(command.Text("роль"))));
                }
                await db.SaveChangesAsync();
                if (existing.Full && existing.EndedAt == null && !existing.Started) await StartAsync(db, existing);
                await UpdateRoomAccessAsync(existing);
                await PublishAsync(db, existing);
                await command.ReplyAsync("Состав группы обновлён.");
            }
            return true;
        }
        if (interaction is SocketModal createModal && createModal.Data.CustomId.StartsWith("dungeon:create-form:"))
        {
            await createModal.EnsureDeferredAsync();
            var parts = createModal.Data.CustomId.Split(':');
            DiscordSupport.Require(Registered(createModal) && createModal.ChannelId == settings.DungeonEntryChannel, $"Создавайте группы в <#{settings.DungeonEntryChannel}> после регистрации.");
            if (!int.TryParse(createModal.ModalText("level"), out var level)) throw new ArgumentException("Уровень должен быть числом.");
            var characterClass = Catalog.Classes[int.Parse(parts[3])];
            var specialization = createModal.ModalText("specialization").Trim();
            Catalog.ValidateCharacter(level, characterClass, specialization);
            await using var db = await factory.CreateDbContextAsync();
            var group = await NewGroupAsync(db, createModal.User.Id, int.Parse(parts[2]), createModal.ModalText("nick"), level, characterClass, specialization, Enum.Parse<CombatRole>(parts[4]), GuildAffiliation.Resolve(parts.ElementAtOrDefault(5) ?? "", createModal.ModalText("guild-name")));
            await PersistNewGroupAsync(db, group);
            await createModal.ReplyAsync(GroupCreatedText(group, settings));
            return true;
        }
        if (interaction is SocketModal modal && modal.Data.CustomId.StartsWith("dungeon:form:"))
        {
            await modal.EnsureDeferredAsync();
            await using var db = await factory.CreateDbContextAsync();
            var parts = modal.Data.CustomId.Split(':');
            var group = await FindAsync(db, int.Parse(parts[2]));
            var characterClass = Catalog.Classes[int.Parse(parts[3])];
            var role = Enum.Parse<CombatRole>(parts[4]);
            if (!int.TryParse(modal.ModalText("level"), out var level)) throw new ArgumentException("Уровень должен быть числом.");
            var specialization = modal.ModalText("specialization").Trim();
            Catalog.ValidateCharacter(level, characterClass, specialization);
            if (!Registered(modal)) throw new InvalidOperationException("Сначала пройдите регистрацию.");
            var application = new GroupApplication { UserId = modal.User.Id, Level = level, Class = characterClass, Specialization = specialization, Role = role, GuildName = GuildAffiliation.Resolve(parts.ElementAtOrDefault(5) ?? "", modal.ModalText("guild-name")) };
            group.Apply(application);
            await db.SaveChangesAsync();
            await DiscordSupport.NotifyAsync(client, group.LeaderId, $"{Catalog.Dungeons.Single(d => d.Id == group.DungeonId).Name}\n{ApplicationText(application)}", ApplicationButtons(group.Id, application.Id));
            await PublishAsync(db, group);
            await modal.ReplyAsync("Заявка отправлена. Дождитесь решения лидера.");
            return true;
        }
        if (interaction is not SocketMessageComponent component || !component.Data.CustomId.StartsWith("dungeon:")) return false;
        var segments = component.Data.CustomId.Split(':');
        var action = segments[1];
        if (action == "entry")
        {
            DiscordSupport.Require(Registered(component), "Сначала пройдите регистрацию.");
            DiscordSupport.Require(component.ChannelId == settings.DungeonEntryChannel, $"Панель создания групп находится в <#{settings.DungeonEntryChannel}>.");
            var early = new SelectMenuBuilder().WithCustomId("dungeon:create-dungeon:0").WithPlaceholder("Подземелья 13–38 уровня");
            var late = new SelectMenuBuilder().WithCustomId("dungeon:create-dungeon:1").WithPlaceholder("Подземелья 39–60 уровня");
            foreach (var dungeon in Catalog.Dungeons)
                (dungeon.Min < 39 ? early : late).AddOption(dungeon.Label, dungeon.Id.ToString());
            await component.RespondAsync("Выберите подземелье.", components:new ComponentBuilder().WithSelectMenu(early, row:0).WithSelectMenu(late, row:1).Build(), ephemeral:true);
            return true;
        }
        var id = int.Parse(segments[2]);
        if (action == "create-dungeon")
        {
            var dungeonId = int.Parse(component.Data.Values.Single());
            var select = new SelectMenuBuilder().WithCustomId($"dungeon:create-class:{dungeonId}").WithPlaceholder("Выберите класс лидера");
            for (var i = 0; i < Catalog.Classes.Length; i++) select.AddOption(Catalog.ClassLabel(Catalog.Classes[i]), i.ToString());
            await component.UpdateAsync(m => { m.Content = "Выберите класс персонажа."; m.Components = new ComponentBuilder().WithSelectMenu(select).Build(); });
            return true;
        }
        if (action == "create-class")
        {
            var select = new SelectMenuBuilder().WithCustomId($"dungeon:create-role:{id}:{component.Data.Values.Single()}").WithPlaceholder("Выберите роль лидера");
            foreach (var role in Enum.GetValues<CombatRole>()) select.AddOption(Catalog.RoleName(role), role.ToString());
            await component.UpdateAsync(m => { m.Content = "Выберите роль."; m.Components = new ComponentBuilder().WithSelectMenu(select).Build(); });
            return true;
        }
        if (action is "create-role" or "role")
        {
            var select = new SelectMenuBuilder().WithCustomId($"dungeon:{(action == "create-role" ? "create-guild" : "guild")}:{id}:{segments[3]}:{component.Data.Values.Single()}")
                .WithPlaceholder("Выберите принадлежность к гильдии")
                .AddOption(GuildAffiliation.Ministry, "ministry").AddOption("Другая гильдия", "other").AddOption(GuildAffiliation.NoGuild, "none");
            await component.UpdateAsync(m => { m.Content = "В какой гильдии состоит персонаж?"; m.Components = new ComponentBuilder().WithSelectMenu(select).Build(); });
            return true;
        }
        if (action is "create-guild" or "guild")
        {
            var creating = action == "create-guild";
            var choice = component.Data.Values.Single();
            var modalForm = new ModalBuilder().WithTitle(creating ? "Создание группы" : "Заявка в группу")
                .WithCustomId($"dungeon:{(creating ? "create-form" : "form")}:{id}:{segments[3]}:{segments[4]}:{choice}");
            if (creating) modalForm.AddTextInput("Игровой ник лидера", "nick", maxLength:60, required:true);
            modalForm.AddTextInput("Уровень", "level", maxLength:2, required:true)
                .AddTextInput("Специализация", "specialization", maxLength:60, required:true);
            if (choice == "other") modalForm.AddTextInput("Название гильдии", "guild-name", maxLength:60, required:true);
            await component.RespondWithModalAsync(modalForm.Build());
            return true;
        }
        await using var context = await factory.CreateDbContextAsync();
        if (action == "apply")
        {
            DiscordSupport.Require(Registered(component), "Сначала пройдите регистрацию.");
            var select = new SelectMenuBuilder().WithCustomId($"dungeon:class:{id}").WithPlaceholder("Выберите класс");
            for (var i = 0; i < Catalog.Classes.Length; i++) select.AddOption(Catalog.ClassLabel(Catalog.Classes[i]), i.ToString());
            await component.RespondAsync("Выберите класс персонажа.", components:new ComponentBuilder().WithSelectMenu(select).Build(), ephemeral:true);
            return true;
        }
        if (action == "class")
        {
            var classIndex = int.Parse(component.Data.Values.Single());
            var select = new SelectMenuBuilder().WithCustomId($"dungeon:role:{id}:{classIndex}").WithPlaceholder("Выберите роль");
            foreach (var role in Enum.GetValues<CombatRole>()) select.AddOption(Catalog.RoleName(role), role.ToString());
            await component.UpdateAsync(m => { m.Content = "Выберите роль в группе."; m.Components = new ComponentBuilder().WithSelectMenu(select).Build(); });
            return true;
        }
        await component.EnsureDeferredAsync();
        var current = await FindAsync(context, id);
        switch (action)
        {
            case "manage":
                current.RequireLeader(component.User.Id);
                var pending = current.Applications.Where(a => a.Status == ApplicationStatus.Pending).OrderBy(a => a.Id).ToList();
                if (pending.Count == 0) await component.ReplyAsync("Нет новых заявок.");
                foreach (var app in pending.Take(20))
                    await component.FollowupAsync(ApplicationText(app), components:ApplicationButtons(current.Id, app.Id), ephemeral:true, allowedMentions:AllowedMentions.None);
                break;
            case "accept":
            case "reject":
                var applicationId = int.Parse(segments[3]);
                current.RequireLeader(component.User.Id);
                var applicant = current.Applications.SingleOrDefault(a => a.Id == applicationId)
                    ?? throw new InvalidOperationException("Заявка не найдена.");
                if (applicant.Status != ApplicationStatus.Pending || current.EndedAt != null || current.Started)
                {
                    await UpdateDecisionCardAsync(component, applicant.Status);
                    break;
                }
                current.Decide(applicationId, component.User.Id, action == "accept");
                await context.SaveChangesAsync();
                await UpdateDecisionCardAsync(component, applicant.Status);
                if (current.Full) await StartAsync(context, current);
                else await UpdateRoomAccessAsync(current);
                await DiscordSupport.NotifyAsync(client, applicant.UserId, action == "accept"
                    ? $"Ваша заявка принята. Игровой ник лидера: **{current.LeaderNick}**. Голосовая комната: <#{current.VoiceChannelId}>. Управление группой: `/группа-управление` (№{current.Id})."
                    : "Заявка отклонена лидером группы.");
                await PublishAsync(context, current);
                break;
            case "withdraw":
                var own = current.Applications.SingleOrDefault(a => a.UserId == component.User.Id && a.Status == ApplicationStatus.Pending);
                if (own is null) throw new InvalidOperationException("Нет активной заявки.");
                own.Status = ApplicationStatus.Withdrawn;
                await context.SaveChangesAsync();
                await PublishAsync(context, current);
                await component.ReplyAsync("Заявка отозвана.");
                break;
            case "status":
                var member = current.Members.Any(m => m.UserId == component.User.Id);
                var lastApplication = current.Applications.Where(a => a.UserId == component.User.Id).OrderByDescending(a => a.Id).FirstOrDefault();
                await component.ReplyAsync(member ? $"Вы в составе. Игровой ник лидера: **{current.LeaderNick}**." : lastApplication?.Status switch
                {
                    ApplicationStatus.Pending => "Заявка ожидает рассмотрения.",
                    ApplicationStatus.Rejected => "Заявка отклонена или набор завершён.",
                    ApplicationStatus.Withdrawn => "Заявка отозвана.",
                    ApplicationStatus.Accepted => "Вы больше не состоите в этой группе.",
                    _ => "Вы не подавали заявку."
                });
                break;
            case "leave":
                current.Leave(component.User.Id);
                await context.SaveChangesAsync();
                await UpdateRoomAccessAsync(current);
                await PublishAsync(context, current);
                await component.ReplyAsync("Вы покинули группу.");
                break;
            case "start":
                current.RequireLeader(component.User.Id);
                DiscordSupport.Require(current.EndedAt == null, "Сбор завершён.");
                if (!current.Started)
                {
                    current.CheckOpen();
                    await StartAsync(context, current);
                }
                await PublishAsync(context, current);
                await component.ReplyAsync("Голосовая комната готова.");
                break;
            case "end":
                current.RequireLeader(component.User.Id);
                var closedApplications = current.End(DateTime.UtcNow);
                await context.SaveChangesAsync();
                await PublishAsync(context, current);
                await NotifyRejectedAsync(closedApplications);
                await component.ReplyAsync("Сбор завершён.");
                break;
            case "join":
                DiscordSupport.Require(current.Members.Any(m => m.UserId == component.User.Id), "Вы не участник группы.");
                DiscordSupport.Require(current.VoiceChannelId != 0, "Комната пока не создана.");
                await component.ReplyAsync($"Ваша комната: <#{current.VoiceChannelId}>. Нажмите на канал, чтобы подключиться.");
                break;
            default: return false;
        }
        return true;
    }

    private bool Registered(SocketInteraction interaction) => interaction.User is SocketGuildUser member &&
        (member.GuildPermissions.Administrator || settings.HasRegisteredRole(member.Roles.Select(r => r.Id)));

    private async Task ManageGroupsAsync(SocketSlashCommand command, BotDatabase db)
    {
        var groups = db.Groups.Include(g => g.Members).Include(g => g.Applications)
            .Where(g => g.EndedAt == null && g.Members.Any(m => m.UserId == command.User.Id));
        if (command.Option("номер") != null)
        {
            var number = command.Number("номер");
            groups = groups.Where(g => g.Id == number);
        }
        var active = await groups.OrderByDescending(g => g.Id).Take(20).ToListAsync();
        if (active.Count == 0)
        {
            await command.ReplyAsync("У вас нет активных групп.");
            return;
        }
        foreach (var group in active)
        {
            var dungeon = Catalog.Dungeons.Single(d => d.Id == group.DungeonId);
            await command.FollowupAsync($"🏰 {dungeon.Name} · сбор №{group.Id} · {group.Members.Count}/5\nИгровой ник лидера: **{group.LeaderNick}**",
                components:ManagementButtons(group, command.User.Id), ephemeral:true, allowedMentions:AllowedMentions.None);
        }
    }

    private async Task CreateAsync(SocketSlashCommand command, BotDatabase db)
    {
        DiscordSupport.Require(command.ChannelId == settings.DungeonEntryChannel && Registered(command), $"Создавайте группы в <#{settings.DungeonEntryChannel}> после регистрации.");
        var characterClass = command.Text("класс");
        var specialization = command.Text("специализация").Trim();
        var level = command.Number("уровень");
        Catalog.ValidateCharacter(level, characterClass, specialization);
        var group = await NewGroupAsync(db, command.User.Id, command.Number("подземелье"), command.Text("ник"), level, characterClass, specialization, Enum.Parse<CombatRole>(command.Text("роль")), GuildAffiliation.Resolve(command.Text("гильдия"), command.Text("название-гильдии")));
        foreach (var (option, role) in new[] { ("танк", CombatRole.Tank), ("хил", CombatRole.Healer), ("дд1", CombatRole.Damage), ("дд2", CombatRole.Damage), ("дд3", CombatRole.Damage) })
        {
            if (command.Option(option) is not SocketGuildUser user) continue;
            DiscordSupport.Require(!user.IsBot && group.Available(role) > 0 && !group.Members.Any(m => m.UserId == user.Id), "Повторяющийся участник или слишком много игроков одной роли.");
            group.Members.Add(ExistingMember(user, role));
        }
        await PersistNewGroupAsync(db, group);
        await command.ReplyAsync(GroupCreatedText(group, settings));
    }

    private static GroupMember ExistingMember(SocketGuildUser user, CombatRole role) => new()
    {
        UserId = user.Id, Role = role, Class = user.Roles.Select(r => Catalog.ClassFromRole(r.Name)).FirstOrDefault(c => c != null) ?? "Не указан", Specialization = "Не указана"
    };

    private static async Task<DungeonGroup> NewGroupAsync(BotDatabase db, ulong leader, int dungeonId, string nickname, int level, string characterClass, string specialization, CombatRole role, string guildName)
    {
        DiscordSupport.Require(!await db.Groups.AnyAsync(g => g.LeaderId == leader && g.EndedAt == null), "У вас уже есть активный сбор.");
        Catalog.ValidateDungeonLevel(dungeonId, level);
        DiscordSupport.Require(!string.IsNullOrWhiteSpace(nickname), "Укажите игровой ник.");
        var group = new DungeonGroup { LeaderId = leader, LeaderNick = nickname.Trim(), DungeonId = dungeonId, CreatedAt = DateTime.UtcNow };
        group.Members.Add(new GroupMember { UserId = leader, Class = characterClass, Specialization = specialization, Level = level, Role = role, GuildName = guildName });
        return group;
    }

    private async Task PersistNewGroupAsync(BotDatabase db, DungeonGroup group)
    {
        db.Groups.Add(group);
        await db.SaveChangesAsync();
        if (group.Full) await StartAsync(db, group);
        else await EnsureRoomAsync(db, group);
        await PublishAsync(db, group);
    }

    internal static string GroupCreatedText(DungeonGroup group, BotSettings settings)
    {
        var dungeon = Catalog.Dungeons.Single(d => d.Id == group.DungeonId);
        var card = group.MessageId != 0
            ? $"[Открыть карточку сбора №{group.Id}](https://discord.com/channels/{settings.GuildId}/{settings.DungeonChannelId}/{group.MessageId})"
            : $"Состав группы №{group.Id} полностью собран.";
        return $"✅ Вы создали группу на прохождение подземелья **{dungeon.Name}**.\n\n📋 {card}\n🔊 Ваш временный голосовой канал: <#{group.VoiceChannelId}>";
    }

    private static string ApplicationText(GroupApplication application) =>
        $"👤 <@{application.UserId}>\nУровень: {application.Level}\nКласс: {Catalog.ClassLabel(application.Class)}\nСпециализация: {application.Specialization}\nРоль: {Catalog.RoleName(application.Role)}\nГильдия: {GuildAffiliation.Display(application.GuildName)}";

    private static async Task UpdateDecisionCardAsync(SocketMessageComponent component, ApplicationStatus status)
    {
        var result = status switch
        {
            ApplicationStatus.Accepted => "✅ Заявка принята",
            ApplicationStatus.Rejected => "❌ Заявка отклонена",
            ApplicationStatus.Withdrawn => "↩️ Заявка отозвана",
            _ => "⚫ Сбор закрыт"
        };
        try
        {
            await component.ModifyOriginalResponseAsync(message =>
            {
                message.Content = $"{component.Message.Content}\n\n**{result}**";
                message.Components = new ComponentBuilder().Build();
                message.AllowedMentions = AllowedMentions.None;
            });
        }
        catch (Discord.Net.HttpException)
        {
            await component.ReplyAsync(result);
        }
    }

    private static MessageComponent ApplicationButtons(int groupId, int applicationId) => new ComponentBuilder()
        .WithButton("Принять", $"dungeon:accept:{groupId}:{applicationId}", ButtonStyle.Success)
        .WithButton("Отклонить", $"dungeon:reject:{groupId}:{applicationId}", ButtonStyle.Danger).Build();

    private static MessageComponent ManagementButtons(DungeonGroup group, ulong userId)
    {
        var buttons = new ComponentBuilder();
        if (group.VoiceChannelId != 0)
            buttons.WithButton("Перейти в комнату", $"dungeon:join:{group.Id}", ButtonStyle.Primary);
        if (userId == group.LeaderId)
        {
            if (!group.Started)
            {
                buttons.WithButton("Управление заявками", $"dungeon:manage:{group.Id}", ButtonStyle.Secondary);
                buttons.WithButton("Готовы идти", $"dungeon:start:{group.Id}", ButtonStyle.Success);
            }
            buttons.WithButton("Завершить сбор", $"dungeon:end:{group.Id}", ButtonStyle.Danger);
        }
        else buttons.WithButton("Покинуть группу", $"dungeon:leave:{group.Id}", ButtonStyle.Secondary);
        return buttons.Build();
    }

    private async Task PublishAsync(BotDatabase db, DungeonGroup group)
    {
        if (!group.IsRecruiting || group.RecruitmentExpired(DateTime.UtcNow))
        {
            if (group.MessageId == 0) return;
            try
            {
                if (await Channel.GetMessageAsync(group.MessageId) is IUserMessage oldCard)
                {
                    DiscordSupport.Require(oldCard.Author.Id == client.CurrentUser.Id, "Сообщение сбора принадлежит другому пользователю.");
                    await oldCard.DeleteAsync();
                }
            }
            catch (Discord.Net.HttpException exception) when (exception.HttpCode == System.Net.HttpStatusCode.NotFound) { }
            group.MessageId = 0;
            await db.SaveChangesAsync();
            return;
        }
        var dungeon = Catalog.Dungeons.Single(d => d.Id == group.DungeonId);
        var embed = new EmbedBuilder().WithTitle($"🏰 {dungeon.Label} · {group.Members.Count}/5 · №{group.Id}")
            .WithColor(new Color(0xD4AF37)).WithDescription($"Лидер: <@{group.LeaderId}>\nИгровой ник: **{group.LeaderNick}**\n🟡 Набор\n⏳ Закрытие набора: <t:{new DateTimeOffset(DateTime.SpecifyKind(group.RecruitmentExpiresAt, DateTimeKind.Utc)).ToUnixTimeSeconds()}:R>");
        foreach (var role in Enum.GetValues<CombatRole>())
        {
            var members = group.Members.Where(m => m.Role == role).Select(m => $"<@{m.UserId}> · {Catalog.ClassLabel(m.Class)} · {m.Specialization}{(m.Level > 0 ? $" · {m.Level} ур." : "")}\nГильдия: {GuildAffiliation.Display(m.GuildName)}").ToList();
            while (members.Count < group.Capacity(role)) members.Add("— Свободно");
            embed.AddField(Catalog.RoleName(role), string.Join("\n", members));
        }
        if (group.VoiceChannelId != 0) embed.AddField("Голосовая комната", $"<#{group.VoiceChannelId}>");
        var buttons = new ComponentBuilder().WithButton("Подать заявку", $"dungeon:apply:{group.Id}", ButtonStyle.Primary)
            .WithButton("Отозвать заявку", $"dungeon:withdraw:{group.Id}", ButtonStyle.Secondary)
            .WithButton($"Управление заявками ({group.Applications.Count(a => a.Status == ApplicationStatus.Pending)})", $"dungeon:manage:{group.Id}", ButtonStyle.Secondary)
            .WithButton("Покинуть группу", $"dungeon:leave:{group.Id}", ButtonStyle.Secondary)
            .WithButton("Готовы идти", $"dungeon:start:{group.Id}", ButtonStyle.Success)
            .WithButton("Завершить сбор", $"dungeon:end:{group.Id}", ButtonStyle.Danger, row:1);
        if (group.VoiceChannelId != 0) buttons.WithButton("Перейти в комнату", $"dungeon:join:{group.Id}", ButtonStyle.Primary,row:1);
        buttons.WithButton("Моя заявка", $"dungeon:status:{group.Id}", ButtonStyle.Secondary, row:1);
        if (group.MessageId != 0 && await Channel.GetMessageAsync(group.MessageId) is IUserMessage message)
        {
            await message.ModifyAsync(m => { m.Embed = embed.Build(); m.Components = buttons.Build(); });
            return;
        }
        var sent = await Channel.SendMessageAsync(embed:embed.Build(), components:buttons.Build(), allowedMentions:AllowedMentions.None);
        group.MessageId = sent.Id;
        await db.SaveChangesAsync();
    }
    private async Task StartAsync(BotDatabase db, DungeonGroup group)
    {
        var outstanding = group.Applications.Where(a => a.Status == ApplicationStatus.Pending).ToList();
        await EnsureRoomAsync(db, group);
        await UpdateRoomAccessAsync(group);
        group.Started = true;
        group.RoomCreatedAt = DateTime.UtcNow;
        foreach (var application in outstanding) application.Status = ApplicationStatus.Rejected;
        await db.SaveChangesAsync();
        await NotifyGroupReadyAsync(group);
        await NotifyRejectedAsync(outstanding);
    }

    private async Task EnsureRoomAsync(BotDatabase db, DungeonGroup group)
    {
        if (group.VoiceChannelId != 0) return;
        var guild = client.GetGuild(settings.GuildId) ?? throw new InvalidOperationException("Сервер не найден.");
        var dungeon = Catalog.Dungeons.Single(d => d.Id == group.DungeonId);
        var room = await guild.CreateVoiceChannelAsync($"🏰 {dungeon.Name} · {group.Id}", properties =>
        {
            properties.CategoryId = settings.VoiceCategoryId;
            properties.UserLimit = 5;
            properties.PermissionOverwrites = new Optional<IEnumerable<Overwrite>>(RoomPermissions(guild, group));
        });
        group.VoiceChannelId = room.Id;
        group.RoomCreatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    private async Task NotifyGroupReadyAsync(DungeonGroup group)
    {
        foreach (var member in group.Members)
            await DiscordSupport.NotifyAsync(client, member.UserId, $"Группа №{group.Id} готова! Лидер в игре: **{group.LeaderNick}**. Голосовая комната: <#{group.VoiceChannelId}>.", ManagementButtons(group, member.UserId));
    }

    private async Task NotifyRejectedAsync(IEnumerable<GroupApplication> applications)
    {
        foreach (var application in applications)
            await DiscordSupport.NotifyAsync(client, application.UserId, "Сбор завершён. Ваша заявка больше не активна.");
    }
    private static IEnumerable<Overwrite> RoomPermissions(SocketGuild guild, DungeonGroup group)
    {
        yield return new Overwrite(guild.EveryoneRole.Id, PermissionTarget.Role, new OverwritePermissions(viewChannel:PermValue.Deny, connect:PermValue.Deny));
        yield return new Overwrite(guild.CurrentUser.Id, PermissionTarget.User, new OverwritePermissions(viewChannel:PermValue.Allow, connect:PermValue.Allow, manageChannel:PermValue.Allow));
        foreach (var member in group.Members)
            yield return new Overwrite(member.UserId, PermissionTarget.User, new OverwritePermissions(viewChannel:PermValue.Allow, connect:PermValue.Allow, speak:PermValue.Allow,
                manageChannel:member.UserId == group.LeaderId ? PermValue.Allow : PermValue.Inherit,
                moveMembers:member.UserId == group.LeaderId ? PermValue.Allow : PermValue.Inherit, muteMembers:member.UserId == group.LeaderId ? PermValue.Allow : PermValue.Inherit));
    }
    private async Task UpdateRoomAccessAsync(DungeonGroup group)
    {
        if (client.GetChannel(group.VoiceChannelId) is not SocketVoiceChannel room) return;
        var allowed = group.Members.Select(m => m.UserId).Append(room.Guild.CurrentUser.Id).ToHashSet();
        foreach (var overwrite in room.PermissionOverwrites.Where(o => o.TargetType == PermissionTarget.User && !allowed.Contains(o.TargetId)))
            if (room.Guild.GetUser(overwrite.TargetId) is SocketGuildUser removed) await room.RemovePermissionOverwriteAsync(removed);
        foreach (var overwrite in RoomPermissions(room.Guild, group).Where(o => o.TargetType == PermissionTarget.User && o.TargetId != room.Guild.CurrentUser.Id))
            if (room.Guild.GetUser(overwrite.TargetId) is SocketGuildUser user)
                await room.AddPermissionOverwriteAsync(user, overwrite.Permissions);
    }

    public async Task ReconcileAsync(bool startup)
    {
        await using var db = await factory.CreateDbContextAsync();
        var groups = await db.Groups.Include(g => g.Members).Include(g => g.Applications).Where(g => g.EndedAt == null || g.VoiceChannelId != 0 || g.MessageId != 0).ToListAsync();
        foreach (var group in groups)
        {
            var changed = false;
            var now = DateTime.UtcNow;
            if (group.RecruitmentExpired(now) ||
                group.EndedAt == null && group.Started && group.VoiceChannelId == 0)
            {
                var outstanding = group.End(now);
                await db.SaveChangesAsync();
                await NotifyRejectedAsync(outstanding);
                changed = true;
            }
            if (group.VoiceChannelId != 0)
            {
                var room = client.GetChannel(group.VoiceChannelId) as SocketVoiceChannel;
                if (room is null || room.ConnectedUsers.Count == 0 && group.ShouldCloseEmptyRoom(now))
                {
                    if (room != null) await room.DeleteAsync();
                    group.VoiceChannelId = 0;
                    if (group.Started || group.EndedAt != null)
                    {
                        var outstanding = group.End(now);
                        await db.SaveChangesAsync();
                        await NotifyRejectedAsync(outstanding);
                    }
                    else await db.SaveChangesAsync();
                    changed = true;
                }
            }
            if (group.EndedAt == null && group.VoiceChannelId == 0)
            {
                await EnsureRoomAsync(db, group);
                changed = true;
            }
            if (group.EndedAt == null && group.Full && !group.Started)
            {
                await StartAsync(db, group);
                changed = true;
            }
            if (!group.IsRecruiting || startup || changed || group.MessageId == 0)
                await PublishAsync(db, group);
        }
    }

    public void ValidateConfiguration()
    {
        var guild = client.GetGuild(settings.GuildId) ?? throw new InvalidOperationException("Сервер не найден.");
        DiscordSupport.Require(Channel.Guild.Id == guild.Id, "Канал подземелий должен быть на настроенном сервере.");
        DiscordSupport.Require(EntryChannel.Guild.Id == guild.Id, "Канал создания групп должен быть на настроенном сервере.");
        DiscordSupport.Require(guild.GetCategoryChannel(settings.VoiceCategoryId) != null, "Категория голосовых комнат не найдена.");
        DiscordSupport.Require(settings.RegisteredRoleIds.All(id => guild.GetRole(id) != null), "Одна из ролей зарегистрированных участников не найдена.");
    }

    public async Task HandleVoiceLeaveAsync(ulong channelId)
    {
        if (client.GetChannel(channelId) is not SocketVoiceChannel room || room.ConnectedUsers.Count > 0) return;
        await using var db = await factory.CreateDbContextAsync();
        var group = await db.Groups.Include(g => g.Members).Include(g => g.Applications).SingleOrDefaultAsync(g => g.VoiceChannelId == channelId);
        if (group == null || group.IsRecruiting) return;
        await room.DeleteAsync();
        group.VoiceChannelId = 0;
        var outstanding = group.End(DateTime.UtcNow);
        await db.SaveChangesAsync();
        await PublishAsync(db, group);
        await NotifyRejectedAsync(outstanding);
    }
}
