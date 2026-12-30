using Discord;
using Discord.WebSocket;

namespace GuildBot;

public sealed class OwnerLogModule(DiscordSocketClient client, BotSettings settings, BotLog log) : IDiscordModule
{
    public const string CommandName = "лог";

    private static SlashCommandBuilder Builder() =>
        new SlashCommandBuilder().WithName(CommandName)
            .WithDescription("Скачать журнал бота. Только для владельца сервера")
            .AddOption("часть", ApplicationCommandOptionType.Integer, "1 — свежий файл, 2 — предыдущий и так далее",
                minValue: 1, maxValue: BotLog.FileLimit);

    public IReadOnlyList<SlashCommandProperties> Commands { get; } =
        [Builder().WithDefaultMemberPermissions(GuildPermission.Administrator).Build()];

    public static SlashCommandProperties DirectCommand() => Builder()
        .WithIntegrationTypes(ApplicationIntegrationType.GuildInstall)
        .WithContextTypes(InteractionContextType.BotDm)
        .Build();

    public static bool CanRead(ulong server, ulong? guild, InteractionContextType? context, ulong? owner, ulong user)
    {
        if (server == 0 || user == 0 || user != owner) return false;
        return guild.HasValue ? guild == server && context is null or InteractionContextType.Guild
            : context == InteractionContextType.BotDm;
    }

    public async Task<bool> HandleAsync(SocketInteraction interaction)
    {
        if (interaction is not SocketSlashCommand command || command.CommandName != CommandName) return false;
        var owner = client.GetGuild(settings.GuildId)?.OwnerId;
        if (!CanRead(settings.GuildId, command.GuildId, command.ContextType, owner, command.User.Id))
        {
            await command.ReplyAsync("Журнал доступен только владельцу сервера.");
            return true;
        }

        var part = command.Option("часть") == null ? 1 : command.Number("часть");
        try
        {
            var file = log.Read(part);
            if (file == null)
            {
                await command.ReplyAsync("Этой части журнала пока нет. Команда /лог открывает свежую часть.");
                return true;
            }

            var (content, name, count) = file.Value;
            using (content)
            {
                var more = part < count ? $" Предыдущий файл — `/лог часть:{part + 1}`." : "";
                await command.FollowupWithFileAsync(content, name, ephemeral: true, allowedMentions: AllowedMentions.None,
                    text: $"Журнал бота · часть {part} из {count} · время UTC.{more}");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            await command.ReplyAsync("Не удалось прочитать журнал. Проверьте доступ бота к папке logs.");
        }
        return true;
    }
}
