using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;

namespace GuildBot;

public sealed class CharacterProfile
{
    [System.ComponentModel.DataAnnotations.Key]
    public ulong UserId { get; set; }
    public string Name { get; set; } = "";
    public DateTime ChangedAt { get; set; }

    public void SetName(string input, DateTime now)
    {
        var name = input.Trim();
        DiscordSupport.Require(name.Length is >= 2 and <= 32 && name.All(char.IsLetter),
            "Введите от 2 до 32 букв без пробелов, цифр и спецсимволов.");
        DiscordSupport.Require(Name == name || now >= ChangedAt.AddDays(1),
            "Менять имя можно раз в сутки. Для другого персонажа исправьте ник прямо в заявке.");
        if (Name == name) return;
        Name = name;
        ChangedAt = now;
    }
}

public static class CharacterNames
{
    public static async Task RequireMemberNameAsync(BotDatabase db, BotSettings settings, SocketInteraction interaction)
    {
        if (settings.NamePanelChannel == 0 || interaction.User is not SocketGuildUser member ||
            !settings.HasGuildRole(member.Roles.Select(role => role.Id))) return;
        DiscordSupport.Require(await db.CharacterProfiles.AnyAsync(profile => profile.UserId == member.Id),
            $"Завершите регистрацию через /ник или в <#{settings.NamePanelChannel}>. Затем повторите действие.");
    }

    public static async Task<string?> FindAsync(IDbContextFactory<BotDatabase> factory, ulong userId)
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.CharacterProfiles.Where(p => p.UserId == userId).Select(p => p.Name).SingleOrDefaultAsync();
    }

    public static async Task<string> ResolveAsync(BotDatabase db, ulong userId, string supplied)
    {
        if (!string.IsNullOrWhiteSpace(supplied)) return supplied.Trim();
        return (await db.CharacterProfiles.FindAsync(userId))?.Name
            ?? throw new InvalidOperationException("Укажите ник в команде или сохраните его через /ник.");
    }
}

public sealed class CharacterModule(DiscordSocketClient client, IDbContextFactory<BotDatabase> factory, BotSettings settings) : IDiscordModule
{
    public IReadOnlyList<SlashCommandProperties> Commands =>
    [
        new SlashCommandBuilder().WithName("ник").WithDescription("Указать или изменить имя персонажа на сервере").Build(),
        new SlashCommandBuilder().WithName("ник-панель").WithDescription("Обновить панель игровых имён")
            .WithDefaultMemberPermissions(GuildPermission.Administrator).Build()
    ];

    public async Task<bool> HandleAsync(SocketInteraction interaction)
    {
        if (interaction is SocketSlashCommand { CommandName: "ник-панель" } admin)
        {
            DiscordSupport.Require(DiscordSupport.IsAdmin(admin), "Требуются права администратора.");
            await PublishPanelAsync();
            await admin.ReplyAsync("Панель обновлена.");
            return true;
        }

        if (interaction is SocketSlashCommand { CommandName: "ник" } ||
            interaction is SocketMessageComponent { Data.CustomId: "character:entry" or "rank:entry" })
        {
            var name = await CharacterNames.FindAsync(factory, interaction.User.Id);
            var form = new ModalBuilder().WithTitle("Имя персонажа").WithCustomId("character:save")
                .AddTextInput("Ник основного персонажа", "name", minLength: 2, maxLength: 32, required: true, value: name);
            await interaction.RespondWithModalAsync(form.Build());
            return true;
        }

        if (interaction is SocketModal { Data.CustomId: "character:save" } modal)
        {
            var member = modal.User as SocketGuildUser ?? throw new InvalidOperationException("Откройте форму на сервере.");
            DiscordSupport.Require(settings.HasRegisteredRole(member.Roles.Select(r => r.Id)) || member.GuildPermissions.Administrator,
                "Сначала пройдите регистрацию на сервере.");
            await using var db = await factory.CreateDbContextAsync();
            var profile = await db.CharacterProfiles.FindAsync(member.Id);
            if (profile == null)
            {
                profile = new CharacterProfile { UserId = member.Id };
                db.CharacterProfiles.Add(profile);
            }
            profile.SetName(modal.ModalText("name"), DateTime.UtcNow);
            await db.SaveChangesAsync();
            var result = $"Игровой ник **{profile.Name}** сохранён для сборов и рейдов.";
            if (member.Nickname != profile.Name)
            {
                try
                {
                    await member.ModifyAsync(m => m.Nickname = profile.Name);
                }
                catch (Exception error) when (error is Discord.Net.HttpException or TimeoutException or OperationCanceledException)
                {
                    result += " Discord не подтвердил смену имени. Проверьте права и положение роли бота с руководством. Повторите с тем же ником через /ник.";
                }
            }
            await modal.ReplyAsync(result);
            return true;
        }

        if ((interaction is SocketMessageComponent old && old.Data.CustomId.StartsWith("rank:")) ||
            (interaction is SocketModal legacy && legacy.Data.CustomId.StartsWith("rank:")))
        {
            await interaction.ReplyAsync("Заявления на повышение закрыты. По игровому рангу обратитесь к советнику. Для смены имени используйте /ник.");
            return true;
        }
        return false;
    }

    public async Task PublishPanelAsync()
    {
        var channel = client.GetChannel(settings.NamePanelChannel) as SocketTextChannel;
        DiscordSupport.Require(channel != null && channel.Guild.Id == settings.GuildId, "Проверьте канал игровых имён.");

        var embed = new EmbedBuilder().WithTitle("📝 Как зовут твоего персонажа?")
            .WithDescription("Согильдейцы, укажите имя основного персонажа после регистрации. Гости могут пропустить этот шаг.\n\nБот обновит ник на этом сервере и подставит его в сбор группы и заявку на рейд. Для похода другим персонажем исправьте имя в форме.\n\nМенять основной ник можно раз в сутки кнопкой ниже или командой **/ник**.")
            .WithColor(new Color(0xD4AF37)).Build();
        var components = new ComponentBuilder().WithButton("Указать или изменить ник", "character:entry", ButtonStyle.Primary).Build();
        var messages = await channel!.GetMessagesAsync(50).FlattenAsync();
        var existing = messages.OfType<IUserMessage>().FirstOrDefault(message => message.Author.Id == client.CurrentUser.Id &&
            message.Components.OfType<ActionRowComponent>().SelectMany(row => row.Components).OfType<ButtonComponent>().Any(button => button.CustomId is "rank:entry" or "character:entry"));
        if (existing != null) await existing.ModifyAsync(message => { message.Embed = embed; message.Components = components; });
        else await channel.SendMessageAsync(embed: embed, components: components, allowedMentions: AllowedMentions.None);
    }
}
