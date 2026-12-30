using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GuildBot;

public sealed class BotHost(DiscordSocketClient client, IEnumerable<IDiscordModule> modules, DungeonModule dungeon, ComplaintModule complaints, RaidModule raids, RankModule ranks, OwnerLogModule ownerLog, BotSettings settings, OperationGate gate, ILogger<BotHost> logger) : BackgroundService
{
    private bool _ready;
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var token = Environment.GetEnvironmentVariable("DISCORD_BOT_TOKEN");
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Установите DISCORD_BOT_TOKEN.");
        client.Log += LogDiscordAsync;
        client.Ready += ReadyAsync;
        client.MessageReceived += message =>
        {
            if (message is SocketUserMessage { Channel: SocketDMChannel, Source: MessageSource.User } direct)
                _ = HandleDirectLogAsync(direct);
            return Task.CompletedTask;
        };
        client.InteractionCreated += interaction => { _ = HandleAsync(interaction); return Task.CompletedTask; };
        client.UserVoiceStateUpdated += (user, before, after) =>
        {
            if (before.VoiceChannel != null && before.VoiceChannel.Id != after.VoiceChannel?.Id)
                _ = SerializeAsync(() => dungeon.HandleVoiceLeaveAsync(before.VoiceChannel.Id));
            return Task.CompletedTask;
        };
        await client.LoginAsync(TokenType.Bot, token);
        await client.StartAsync();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        var nextComplaintCheck = DateTime.UtcNow.AddMinutes(2);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                if (_ready && client.ConnectionState == ConnectionState.Connected)
                    await SerializeAsync(async () =>
                    {
                        await dungeon.ReconcileAsync(false);
                        if (DateTime.UtcNow >= nextComplaintCheck)
                        {
                            await complaints.ReconcileAsync();
                            await ranks.ReconcileAsync();
                            nextComplaintCheck = DateTime.UtcNow.AddMinutes(2);
                        }
                    });
        }
        finally
        {
            await client.StopAsync();
            await client.LogoutAsync();
        }
    }

    private Task LogDiscordAsync(LogMessage message)
    {
        var level = message.Severity switch
        {
            LogSeverity.Critical => LogLevel.Critical,
            LogSeverity.Error => LogLevel.Error,
            LogSeverity.Warning => LogLevel.Warning,
            LogSeverity.Info => LogLevel.Information,
            LogSeverity.Verbose => LogLevel.Debug,
            _ => LogLevel.Trace
        };
        logger.Log(level, message.Exception, "Discord {Source}: {Message}", message.Source,
            message.Message ?? message.Exception?.Message ?? "Без дополнительной информации.");
        return Task.CompletedTask;
    }

    private Task ReadyAsync()
    {
        _ = SerializeAsync(async () =>
        {
            var guild = client.GetGuild(settings.GuildId) ?? throw new InvalidOperationException("Настроенный сервер не найден.");
            complaints.ValidateConfiguration();
            dungeon.ValidateConfiguration();
            await guild.BulkOverwriteApplicationCommandAsync(modules.SelectMany(m => m.Commands).Cast<ApplicationCommandProperties>().ToArray());
            await complaints.ReconcileAsync(true);
            await dungeon.ReconcileAsync(true);
            if (settings.RaidsEnabled) await raids.PublishPanelsAsync();
            if (settings.RankApplicationsEnabled)
            {
                try
                {
                    await ranks.PublishPanelAsync();
                    await ranks.ReconcileAsync();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Проверьте каналы заявок на роли и повышение.");
                }
            }
            _ready = true;
            try
            {
                await ((IDiscordClient)client).CreateGlobalApplicationCommand(OwnerLogModule.DirectCommand());
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Не удалось зарегистрировать /лог в личных сообщениях.");
            }
            logger.LogInformation("Бот готов.");
        });
        return Task.CompletedTask;
    }
    private async Task SerializeAsync(Func<Task> action)
    {
        try { await gate.RunAsync(action); }
        catch (Exception ex) { logger.LogError(ex, "Ошибка обработки события"); }
    }
    private async Task HandleDirectLogAsync(SocketUserMessage message)
    {
        try { await ownerLog.HandleDirectAsync(message); }
        catch (Exception ex) { logger.LogError(ex, "Ошибка выдачи журнала в личных сообщениях"); }
    }

    private async Task HandleAsync(SocketInteraction interaction)
    {
        var directLog = interaction is SocketSlashCommand
        {
            GuildId: null, CommandName: OwnerLogModule.CommandName, ContextType: InteractionContextType.BotDm
        };
        var directButton = interaction is SocketMessageComponent component && interaction.GuildId == null &&
            (component.Data.CustomId.StartsWith("dungeon:") || component.Data.CustomId.StartsWith("raid:"));
        if (interaction.GuildId != settings.GuildId && !directButton && !directLog)
            return;
        try
        {
            if (IsImmediateInteraction(interaction))
            {
                await DispatchAsync(interaction);
                return;
            }
            await interaction.EnsureDeferredAsync();
            if (interaction is SocketSlashCommand { CommandName: OwnerLogModule.CommandName })
            {
                await DispatchAsync(interaction);
                return;
            }
            await SerializeAsync(() => DispatchAsync(interaction));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Ошибка подтверждения взаимодействия");
        }
    }

    private async Task DispatchAsync(SocketInteraction interaction)
    {
        try
        {
            foreach (var module in modules)
            {
                if (!await module.HandleAsync(interaction)) continue;
                if (interaction is SocketSlashCommand command)
                    logger.LogInformation("Обработана команда /{Command}", command.CommandName);
                return;
            }
        }
        catch (Exception ex)
        {
            if (ex is not (ArgumentException or InvalidOperationException))
                logger.LogError(ex, "Ошибка взаимодействия");
            if (interaction is SocketAutocompleteInteraction autocomplete)
            {
                await autocomplete.RespondAsync(Array.Empty<AutocompleteResult>());
                return;
            }
            await interaction.ReplyAsync(ex is ArgumentException or InvalidOperationException ? ex.Message : "Возникла ошибка. Попробуйте позже.");
        }
    }

    private static bool IsImmediateInteraction(SocketInteraction interaction)
    {
        if (interaction is SocketAutocompleteInteraction) return true;
        if (interaction is not SocketMessageComponent component) return false;
        var parts = component.Data.CustomId.Split(':');
        if (parts.Length < 2) return false;
        return (parts[0], parts[1]) switch
        {
            ("complaint", "entry" or "close" or "reject" or "wait") => true,
            ("rank", "game" or "discord" or "approve" or "reject") => true,
            ("raid", "create" or "apply" or "class" or "role" or "select" or "entry") => true,
            ("dungeon", "entry" or "apply" or "class" or "role" or "create-dungeon" or "create-class" or "create-role" or "create-guild" or "guild") => true,
            _ => false
        };
    }
}
