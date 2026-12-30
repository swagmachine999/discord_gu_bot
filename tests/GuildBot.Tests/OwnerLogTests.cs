using Discord;
using Discord.WebSocket;
using Microsoft.Extensions.Logging;
using System.Text;

namespace GuildBot.Tests;

public sealed class OwnerLogTests : IDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory().FullName;
    private readonly DateTimeOffset today = new(2026, 12, 30, 0, 0, 0, TimeSpan.Zero);

    public void Dispose() => Directory.Delete(directory, recursive: true);

    [Fact]
    public void OnlyConfiguredGuildOwnerCanDownload()
    {
        Assert.True(OwnerLogModule.CanRead(1, 1, InteractionContextType.Guild, 5, 5));
        Assert.True(OwnerLogModule.CanRead(1, 1, null, 5, 5));
        Assert.False(OwnerLogModule.CanRead(1, 1, InteractionContextType.Guild, 5, 7));
        Assert.False(OwnerLogModule.CanRead(1, 2, InteractionContextType.Guild, 5, 5));
        Assert.False(OwnerLogModule.CanRead(1, 1, InteractionContextType.Guild, null, 5));
        using var provider = new BotLog(directory, null);
        using var client = new DiscordSocketClient();
        var command = Assert.Single(new OwnerLogModule(client, new BotSettings(), provider).Commands);
        Assert.Equal("лог", command.Name.Value);
        Assert.Equal("часть", Assert.Single(command.Options.Value).Name);
    }

    [Fact]
    public void TextLogOnlyAcceptsExplicitCommands()
    {
        Assert.Equal(1, OwnerLogModule.DirectPart("/лог"));
        Assert.Equal(1, OwnerLogModule.DirectPart(" /log "));
        Assert.Equal(2, OwnerLogModule.DirectPart("/лог часть:2"));
        Assert.Equal(3, OwnerLogModule.DirectPart("/LOG 3"));
        Assert.Equal(BotLog.FileLimit, OwnerLogModule.DirectPart($"/лог {BotLog.FileLimit}"));
        foreach (var invalid in new[] { "", "лог", "бот /лог", "/логгер", "/лог 0", "/log -1", "/лог 2 3",
            "/лог ../../logs", "/лог часть:", "/лог 2147483648", $"/лог {BotLog.FileLimit + 1}" })
            Assert.Null(OwnerLogModule.DirectPart(invalid));
    }

    [Fact]
    public void DirectLogIsLimitedToBotDialogAndConfiguredOwner()
    {
        var dm = OwnerLogModule.DirectCommand();
        Assert.Equal("лог", dm.Name.Value);
        Assert.Equal("часть", Assert.Single(dm.Options.Value).Name);
        Assert.Equal(InteractionContextType.BotDm, Assert.Single(dm.ContextTypes.Value));
        Assert.Equal(ApplicationIntegrationType.GuildInstall, Assert.Single(dm.IntegrationTypes.Value));
        Assert.True(OwnerLogModule.CanRead(1, null, InteractionContextType.BotDm, 5, 5));
        Assert.False(OwnerLogModule.CanRead(1, null, InteractionContextType.BotDm, 5, 7));
        Assert.False(OwnerLogModule.CanRead(1, null, InteractionContextType.BotDm, null, 5));
        Assert.False(OwnerLogModule.CanRead(1, null, InteractionContextType.PrivateChannel, 5, 5));
        Assert.False(OwnerLogModule.CanRead(1, null, null, 5, 5));
        Assert.False(OwnerLogModule.CanRead(1, 1, InteractionContextType.BotDm, 5, 5));
    }

    [Fact]
    public void KeepsStackDetailsAndRedactsSecretsBeforeWriting()
    {
        using var provider = new BotLog(directory, "test-credential");
        var logger = provider.CreateLogger("GuildBot");
        logger.LogError(new IOException("Сбой базы test-credential"), "Ошибка при запуске");
        logger.LogWarning("Authorization: Bearer dummy\nhttps://host.test/secret-url\npassword=my-password\nCookie: session=private");
        var file = provider.Read(1)!.Value;
        using var content = file.Content;
        var text = Encoding.UTF8.GetString(content.ToArray());
        Assert.Contains("Ошибка при запуске", text);
        Assert.Contains("System.IO.IOException: Сбой базы", text);
        foreach (var secret in new[] { "dummy", "secret-url", "test-credential", "my-password", "session=private" })
            Assert.DoesNotContain(secret, text);
        Assert.Equal(text, File.ReadAllText(Path.Combine(directory, "logs", file.Name)));
    }

    [Fact]
    public void FilesSurviveRestartAndRotateByDayWithoutDeletingOtherData()
    {
        using var log = new BotLog(directory, null);
        Assert.Null(log.Read(1));
        log.Write(today, LogLevel.Information, "test", "начало");
        var unrelated = Path.Combine(directory, "logs", "guild-other.txt");
        File.WriteAllText(unrelated, "unrelated");
        for (var day = 1; day <= BotLog.FileLimit; day++)
            log.Write(today.AddDays(day), LogLevel.Warning, "test", $"День {day}");
        using var restarted = new BotLog(directory, null);
        Assert.Equal(BotLog.FileLimit + 1, Directory.GetFiles(Path.GetDirectoryName(unrelated)!).Length);
        Assert.True(File.Exists(unrelated));
        Assert.Null(restarted.Read(0));
        Assert.Null(restarted.Read(BotLog.FileLimit + 1));
        Assert.Contains("День 7", ReadText(restarted, 1));
        Assert.Contains("День 1", ReadText(restarted, BotLog.FileLimit));
    }

    [Fact]
    public void LargeMessagesAreSplitWithoutLosingUnicode()
    {
        using var log = new BotLog(directory, null, 100);
        var message = string.Concat(Enumerable.Repeat("🔥Ошибка ", 22));
        log.Write(today, LogLevel.Error, "test", message);
        var count = log.Read(1)!.Value.Count;
        Assert.InRange(count, 2, BotLog.FileLimit);
        var combined = string.Concat(Enumerable.Range(1, count).Reverse().Select(part => ReadText(log, part)));
        Assert.EndsWith(message + "\n", combined);
        Assert.All(Directory.GetFiles(Path.Combine(directory, "logs")), path => Assert.True(new FileInfo(path).Length <= 100));
    }

    [Fact]
    public void RestartAppendsToSamePartAndThenRotatesOnSize()
    {
        using (var first = new BotLog(directory, null, 132))
            first.Write(today, LogLevel.Information, "test", "one");
        using var next = new BotLog(directory, null, 132);
        next.Write(today.AddMinutes(1), LogLevel.Warning, "test", "two");
        var snapshot = ReadText(next, 1);
        Assert.Contains("one", snapshot);
        Assert.Contains("two", snapshot);
        next.Write(today.AddMinutes(2), LogLevel.Warning, "test", "three");
        Assert.Equal(snapshot, ReadText(next, 2));
        Assert.Contains("three", ReadText(next, 1));
    }

    private static string ReadText(BotLog log, int part)
    {
        using var stream = log.Read(part)!.Value.Content;
        return new UTF8Encoding(false, true).GetString(stream.ToArray());
    }
}
