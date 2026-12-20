using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Discord;
using Discord.WebSocket;

namespace GuildBot;

public sealed class BotDatabase(DbContextOptions<BotDatabase> options) : DbContext(options)
{
    public DbSet<Complaint> Complaints => Set<Complaint>();
    public DbSet<Evidence> Evidence => Set<Evidence>();
    public DbSet<DungeonGroup> Groups => Set<DungeonGroup>();
    public DbSet<GroupApplication> Applications => Set<GroupApplication>();
    public async Task InitializeAsync()
    {
        await Database.EnsureCreatedAsync();
        await Database.OpenConnectionAsync();
        try
        {
            await using var transaction = await Database.BeginTransactionAsync();
            foreach (var type in new[] { typeof(GroupMember), typeof(GroupApplication) })
            {
                var table = Model.FindEntityType(type)!.GetTableName()!;
                await using var command = Database.GetDbConnection().CreateCommand();
                command.Transaction = transaction.GetDbTransaction();
                command.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = 'GuildName'";
                if (Convert.ToInt64(await command.ExecuteScalarAsync()) == 0)
                {
                    command.CommandText = $"ALTER TABLE \"{table}\" ADD COLUMN GuildName TEXT NOT NULL DEFAULT ''";
                    await command.ExecuteNonQueryAsync();
                }
            }
            await transaction.CommitAsync();
        }
        finally { await Database.CloseConnectionAsync(); }
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.Entity<Complaint>().HasIndex(c => c.ReporterId);
        builder.Entity<Complaint>().HasIndex(c => c.AccusedId);
        builder.Entity<DungeonGroup>().HasMany(g => g.Members).WithOne().HasForeignKey(m => m.DungeonGroupId);
        builder.Entity<DungeonGroup>().HasMany(g => g.Applications).WithOne().HasForeignKey(a => a.DungeonGroupId);
        builder.Entity<GroupMember>().HasIndex(m => new { m.DungeonGroupId, m.UserId }).IsUnique();
    }
}
public sealed class BotSettings
{
    public ulong GuildId { get; init; }
    public ulong ComplaintsEntryChannelId { get; init; }
    public ulong ComplaintsInboxChannelId { get; init; }
    public ulong ComplaintsWorkChannelId { get; init; }
    public ulong ComplaintsArchiveChannelId { get; init; }
    public ulong ReviewerRoleId { get; init; }
    public ulong DungeonEntryChannelId { get; init; }
    public ulong DungeonChannelId { get; init; }
    public ulong VoiceCategoryId { get; init; }
    public ulong[] RegisteredRoleIds { get; init; } = [];
    public string DataDirectory { get; init; } = "data";
    public ulong DungeonEntryChannel => DungeonEntryChannelId == 0 ? DungeonChannelId : DungeonEntryChannelId;

    public bool HasRegisteredRole(IEnumerable<ulong> roleIds) => roleIds.Any(RegisteredRoleIds.Contains);

    public void Validate()
    {
        var channelIds = new[] { ComplaintsEntryChannelId, ComplaintsInboxChannelId, ComplaintsWorkChannelId, ComplaintsArchiveChannelId, DungeonChannelId, VoiceCategoryId };
        if (GuildId == 0 || ReviewerRoleId == 0 || RegisteredRoleIds.Length == 0 || RegisteredRoleIds.Any(id => id == 0) || channelIds.Any(id => id == 0))
            throw new InvalidOperationException("Укажите идентификаторы сервера, каналов и ролей.");
        if (channelIds.Distinct().Count() != channelIds.Length || ReviewerRoleId == GuildId || RegisteredRoleIds.Contains(GuildId) || RegisteredRoleIds.Contains(ReviewerRoleId) || RegisteredRoleIds.Distinct().Count() != RegisteredRoleIds.Length)
            throw new InvalidOperationException("Каналы должны быть разными, а регистрация и рассмотрение жалоб — отдельными ролями.");
        if (DungeonEntryChannelId != 0 && channelIds.Contains(DungeonEntryChannelId))
            throw new InvalidOperationException("Для создания групп укажите отдельный канал.");
    }
}
public sealed class RetentionService(IDbContextFactory<BotDatabase> factory, BotSettings settings, DiscordSocketClient client, EvidenceStore evidenceStore, OperationGate gate, ILogger<RetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try { await RunOnceAsync(DateTime.UtcNow, stoppingToken); }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { logger.LogError(ex, "Ошибка обслуживания базы"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
    public Task RunOnceAsync(DateTime now, CancellationToken ct = default) => gate.RunAsync(() => MaintainAsync(now, ct), ct);

    private async Task MaintainAsync(DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var expiredEvidence = await db.Evidence.Where(e => db.Complaints.Any(c => c.Id == e.ComplaintId && c.ClosedAt < now.AddDays(-90))).ToListAsync(ct);
        foreach (var evidence in expiredEvidence)
        {
            evidenceStore.Delete(evidence);
            db.Evidence.Remove(evidence);
        }
        var oldComplaints = await db.Complaints.Where(c => c.ClosedAt < now.AddDays(-180)).ToListAsync(ct);
        foreach (var complaint in oldComplaints)
        {
            if (!await RemoveCardAsync(complaint.ChannelId, complaint.MessageId)) continue;
            db.Complaints.Remove(complaint);
        }
        var oldGroups = await db.Groups.Where(g => g.EndedAt < now.AddDays(-14) && g.VoiceChannelId == 0).ToListAsync(ct);
        foreach (var group in oldGroups)
        {
            if (!await RemoveCardAsync(settings.DungeonChannelId, group.MessageId)) continue;
            db.Groups.Remove(group);
        }
        await db.SaveChangesAsync(ct);
        var activeNames = (await db.Evidence.Select(e => e.StorageName).ToListAsync(ct)).ToHashSet();
        evidenceStore.DeleteOrphans(activeNames, now.AddHours(-2));
        var directory = Path.Combine(settings.DataDirectory, "backups");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{now:yyyy-MM-dd}.db");
        if (!File.Exists(path))
        {
            var pending = path + ".tmp";
            if (File.Exists(pending)) File.Delete(pending);
            await db.Database.OpenConnectionAsync(ct);
            await using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = pending, Pooling = false }.ToString()))
            {
                await destination.OpenAsync(ct);
                ((SqliteConnection)db.Database.GetDbConnection()).BackupDatabase(destination);
            }
            File.Move(pending, path);
        }
        foreach (var old in Directory.EnumerateFiles(directory, "*.db").OrderDescending().Skip(7))
            File.Delete(old);
    }

    private async Task<bool> RemoveCardAsync(ulong channelId, ulong messageId)
    {
        if (messageId == 0) return true;
        if (client.ConnectionState != ConnectionState.Connected) return false;
        if (client.GetChannel(channelId) is not IMessageChannel channel) return false;
        try
        {
            var message = await channel.GetMessageAsync(messageId);
            if (message == null) return true;
            if (message.Author.Id != client.CurrentUser.Id) return false;
            await message.DeleteAsync();
            return true;
        }
        catch (Discord.Net.HttpException exception) when (exception.HttpCode == System.Net.HttpStatusCode.NotFound) { return true; }
    }
}
