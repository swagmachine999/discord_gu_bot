using Discord;
using Discord.WebSocket;

namespace GuildBot;

public interface IDiscordModule
{
    IReadOnlyList<SlashCommandProperties> Commands { get; }
    Task<bool> HandleAsync(SocketInteraction interaction);
}
public static class DiscordSupport
{
    public static object? Option(this SocketSlashCommand command, string name) =>
        command.Data.Options.FirstOrDefault(o => o.Name == name)?.Value;
    public static string Text(this SocketSlashCommand command, string name) => command.Option(name)?.ToString() ?? "";
    public static int Number(this SocketSlashCommand command, string name) => Convert.ToInt32(command.Option(name));
    public static string ModalText(this SocketModal modal, string name) => modal.Data.Components.SingleOrDefault(c => c.CustomId == name)?.Value ?? "";
    public static SlashCommandOptionBuilder StringChoice(string name, string description, IEnumerable<string> values)
    {
        var option = new SlashCommandOptionBuilder().WithName(name).WithDescription(description).WithType(ApplicationCommandOptionType.String).WithRequired(true);
        foreach (var value in values) option.AddChoice(value, value);
        return option;
    }
    public static SlashCommandOptionBuilder ClassOption() => StringChoice("класс", "Класс персонажа", Catalog.Classes);
    public static SlashCommandOptionBuilder LocalizedRoleOption()
    {
        var option = new SlashCommandOptionBuilder().WithName("роль").WithDescription("Роль в группе").WithType(ApplicationCommandOptionType.String).WithRequired(true);
        foreach (var role in Enum.GetValues<CombatRole>()) option.AddChoice(Catalog.RoleName(role), role.ToString());
        return option;
    }
    public static string Cut(string value, int max) => value.Length <= max ? value : value[..(max - 1)] + "…";
    public static async Task ReplyAsync(this SocketInteraction interaction, string text)
    {
        if (interaction.HasResponded) await interaction.FollowupAsync(text, ephemeral: true, allowedMentions: AllowedMentions.None);
        else await interaction.RespondAsync(text, ephemeral: true, allowedMentions: AllowedMentions.None);
    }
    public static async Task EnsureDeferredAsync(this SocketInteraction interaction)
    {
        if (!interaction.HasResponded) await interaction.DeferAsync(ephemeral: true);
    }
    public static async Task NotifyAsync(DiscordSocketClient client, ulong userId, string text, MessageComponent? components = null)
    {
        try
        {
            var user = await client.Rest.GetUserAsync(userId);
            if (user != null) await user.SendMessageAsync(text, components: components, allowedMentions: AllowedMentions.None);
        }
        catch (Discord.Net.HttpException) { }
    }
    public static bool IsAdmin(SocketInteraction interaction) => interaction.User is SocketGuildUser user && user.GuildPermissions.Administrator;
    public static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
