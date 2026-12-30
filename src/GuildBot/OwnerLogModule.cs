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
        await SendPartAsync(part, text => command.ReplyAsync(text),
            (stream, fileName, caption) => command.FollowupWithFileAsync(stream, fileName,
                ephemeral: true, allowedMentions: AllowedMentions.None, text: caption));
        return true;
    }

    public static int? DirectPart(string text)
    {
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 1 or > 2) return null;
        if (!parts[0].Equals("/" + CommandName, StringComparison.OrdinalIgnoreCase) &&
            !parts[0].Equals("/log", StringComparison.OrdinalIgnoreCase)) return null;
        if (parts.Length == 1) return 1;
        var number = parts[1];
        const string prefix = "часть:";
        if (number.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) number = number[prefix.Length..];
        return int.TryParse(number, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
            out var part) && part is >= 1 and <= BotLog.FileLimit ? part : null;
    }

    public async Task HandleDirectAsync(SocketUserMessage message)
    {
        if (message.Channel is not SocketDMChannel dm || message.Source != MessageSource.User ||
            message.Author.IsBot || message.Type != MessageType.Default) return;
        var part = DirectPart(message.Content);
        if (part == null) return;
        var owner = client.GetGuild(settings.GuildId)?.OwnerId;
        if (!CanRead(settings.GuildId, null, InteractionContextType.BotDm, owner, message.Author.Id))
        {
            await dm.SendMessageAsync("Журнал доступен только владельцу сервера.", allowedMentions: AllowedMentions.None);
            return;
        }

        await SendPartAsync(part.Value, text => dm.SendMessageAsync(text, allowedMentions: AllowedMentions.None),
            (stream, fileName, caption) => dm.SendFileAsync(stream, fileName, text: caption, allowedMentions: AllowedMentions.None));
    }

    private async Task SendPartAsync(int part, Func<string, Task> reply, Func<Stream, string, string, Task> sendFile)
    {
        try
        {
            var file = log.Read(part);
            if (file == null)
            {
                await reply("Этой части журнала пока нет. Команда /лог открывает свежую часть.");
                return;
            }

            var (content, name, count) = file.Value;
            using (content)
            {
                var more = part < count ? $" Предыдущий файл — `/лог часть:{part + 1}`." : "";
                await sendFile(content, name, $"Журнал бота · часть {part} из {count} · время UTC.{more}");
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            await reply("Не удалось прочитать журнал. Проверьте доступ бота к папке logs.");
        }
    }
}
