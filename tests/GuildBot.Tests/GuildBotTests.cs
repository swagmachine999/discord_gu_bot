using Discord;
using Discord.WebSocket;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GuildBot.Tests;

public sealed class StateTests
{
    [Fact]
    public void DungeonRoomsUseCurrentChannelNumbers()
    {
        Assert.Equal(1L, DungeonRoomNumbering.Next([]));
        Assert.Equal(3L, DungeonRoomNumbering.Next(["🏰 Огненная Пропасть · 1", "🏰 Гномреган · 2"]));
        Assert.Equal(5L, DungeonRoomNumbering.Next(["🏰 Даларан · 4", "🏰 Огненная Пропасть · 1"]));
        Assert.Equal(14L, DungeonRoomNumbering.Next(["🏰 Огненная Пропасть · 13"]));
        Assert.Equal(1L, DungeonRoomNumbering.Next(["Общение · 100", "🏰 Чертоги танов", "🏰 Гномреган · 0"]));
    }

    [Fact]
    public void ComplaintFormAllowsOptionalImageAndVideoAttachments()
    {
        var form = ComplaintForm.Build();
        Assert.Equal(5, form.Component.Components.Count);
        var fields = form.Component.Components.OfType<LabelComponent>().Select(label => label.Component).ToList();
        var upload = Assert.Single(fields.OfType<FileUploadComponent>());
        Assert.Equal("evidence", upload.CustomId);
        Assert.False(upload.IsRequired);
        Assert.Equal(0, upload.MinValues);
        Assert.Equal(5, upload.MaxValues);
        Assert.Equal(new[] { "image", "video" }, upload.FileTypes);
        Assert.Equal(4, fields.OfType<TextInputComponent>().Count());
    }

    [Fact]
    public void ComplaintFormPreservesOptionalRuleAndDiscordId()
    {
        Assert.Equal(("", (ulong?)null), ComplaintForm.ParseDetails(""));
        Assert.Equal(("1.2", (ulong?)null), ComplaintForm.ParseDetails("1.2"));
        Assert.Equal(("", (ulong?)123456789012345678), ComplaintForm.ParseDetails("123456789012345678"));
        Assert.Equal(("1.2", (ulong?)123456789012345678), ComplaintForm.ParseDetails("1.2 / <@123456789012345678>"));
        Assert.Throws<ArgumentException>(() => ComplaintForm.ParseDetails("1.2 / неизвестно"));
    }

    [Fact]
    public void ComplaintRequiresAssignedReviewer()
    {
        var complaint = new Complaint { ReporterId = 1 };
        complaint.Take(2);
        Assert.Equal(ComplaintStatus.InProgress, complaint.Status);
        Assert.Equal(2UL, complaint.ReviewerId);
        Assert.Throws<InvalidOperationException>(() => complaint.Take(3));
        Assert.Throws<InvalidOperationException>(() => complaint.Resolve(3, ComplaintStatus.Closed, "решение"));
        complaint.Resolve(2, ComplaintStatus.Waiting, "нужны сведения");
        Assert.Null(complaint.ClosedAt);
        complaint.Resolve(2, ComplaintStatus.Closed, "решение");
        Assert.True(complaint.IsClosed);
        Assert.NotNull(complaint.ClosedAt);
        Assert.Equal(3, complaint.History.Count);
        Assert.Throws<InvalidOperationException>(() => complaint.Take(2));
        complaint.Reopen(9);
        Assert.Equal(ComplaintStatus.New, complaint.Status);
        Assert.Null(complaint.ReviewerId);
        Assert.Null(complaint.ClosedAt);
    }

    [Fact]
    public void ReassignmentAndRejectionPreserveHistory()
    {
        var complaint = new Complaint();
        complaint.Take(2);
        complaint.Reassign(9, 3);
        Assert.Throws<InvalidOperationException>(() => complaint.Resolve(2, ComplaintStatus.Rejected, "нет оснований"));
        complaint.Resolve(3, ComplaintStatus.Rejected, "нет оснований");
        Assert.Equal(ComplaintStatus.Rejected, complaint.Status);
        Assert.Equal(9UL, complaint.History[1].ActorId);
        Assert.Equal("нет оснований", complaint.Decision);
    }

    [Theory]
    [InlineData(ComplaintStatus.Rejected)]
    [InlineData(ComplaintStatus.Closed)]
    [InlineData(ComplaintStatus.Waiting)]
    public void ReviewerCanResolveNewUnassignedComplaintDirectly(ComplaintStatus status)
    {
        var complaint = new Complaint { ReporterId = 1 };
        Assert.Throws<ArgumentException>(() => complaint.Resolve(2, status, " "));
        Assert.Null(complaint.ReviewerId);
        Assert.Empty(complaint.History);

        complaint.Resolve(2, status, "обоснование");
        Assert.Equal(2UL, complaint.ReviewerId);
        Assert.Equal(status, complaint.Status);
        Assert.Equal("обоснование", complaint.Decision);
        Assert.Equal(status != ComplaintStatus.Waiting, complaint.ClosedAt != null);
        Assert.Collection(complaint.History,
            item => Assert.Equal(ComplaintStatus.InProgress, item.Status),
            item => Assert.Equal(status, item.Status));
        Assert.All(complaint.History, item => Assert.Equal(2UL, item.ActorId));
    }

    [Fact]
    public void OnlyLeaderApprovesApplicationsAndCapacityCannotBeExceeded()
    {
        var group = Group();
        group.Apply(Application(2, CombatRole.Healer, 10));
        group.Apply(Application(3, CombatRole.Healer, 11));
        Assert.Throws<InvalidOperationException>(() => group.Decide(10, 4, true));
        Assert.Throws<InvalidOperationException>(() => group.Apply(Application(2, CombatRole.Damage, 12)));
        group.Decide(10, 1, true);
        Assert.Throws<InvalidOperationException>(() => group.Decide(11, 1, true));
        group.Decide(11, 1, false);
        Assert.Equal(0, group.Available(CombatRole.Healer));
        Assert.Equal(2, group.Members.Count);
        Assert.Throws<InvalidOperationException>(() => group.Decide(10, 1, true));
        group.Leave(2);
        Assert.Equal(1, group.Available(CombatRole.Healer));
    }

    [Fact]
    public void FiveDifferentPlayersFitAndGroupCanBeTransferred()
    {
        var group = Group();
        foreach (var id in Enumerable.Range(2, 4))
        {
            group.Apply(Application((ulong)id, id == 2 ? CombatRole.Healer : CombatRole.Damage, id));
            group.Decide(id, 1, true);
        }
        Assert.True(group.Full);
        Assert.Throws<InvalidOperationException>(() => group.Apply(Application(6, CombatRole.Damage, 6)));
        group.Transfer(1, 2, "Новыйлидер");
        Assert.Equal(2UL, group.LeaderId);
        Assert.Equal("Новыйлидер", group.LeaderNick);
        Assert.Throws<InvalidOperationException>(() => group.RemoveMember(1, 3));
        group.RemoveMember(2, 3);
        Assert.False(group.Full);
    }

    [Fact]
    public void SearchShowsOnlyRecruitingGroupsAndReopensWhenAMemberLeaves()
    {
        var group = Group();
        Assert.True(group.IsRecruiting);
        foreach (var id in Enumerable.Range(2, 4))
        {
            group.Apply(Application((ulong)id, id == 2 ? CombatRole.Healer : CombatRole.Damage, id));
            group.Decide(id, 1, true);
        }
        Assert.False(group.IsRecruiting);
        group.Started = true;
        Assert.False(group.IsRecruiting);
        group.Leave(2);
        Assert.True(group.IsRecruiting);
        group.Apply(Application(6, CombatRole.Healer, 6));
        var closed = group.End(DateTime.UtcNow);
        Assert.False(group.IsRecruiting);
        Assert.Single(closed);
        Assert.Equal(ApplicationStatus.Rejected, closed[0].Status);
        Assert.Empty(group.End(DateTime.UtcNow));
    }

    [Fact]
    public void ClassRolesWorkWithOrWithoutEmoji()
    {
        foreach (var characterClass in Catalog.Classes)
        {
            Assert.NotEqual(characterClass, Catalog.ClassLabel(characterClass));
            Assert.Equal(characterClass, Catalog.ClassFromRole(characterClass));
            Assert.Equal(characterClass, Catalog.ClassFromRole(Catalog.ClassLabel(characterClass)));
        }
        Assert.Null(Catalog.ClassFromRole("Гражданин"));
    }

    [Fact]
    public void CatalogContainsExactlyTheThirtyFourDungeons()
    {
        Assert.Equal(34, Catalog.Dungeons.Length);
        Assert.Equal(34, Catalog.Dungeons.Select(d => d.Id).Distinct().Count());
        Assert.Equal(34, Catalog.Dungeons.Select(d => d.Name).Distinct().Count());
        Assert.All(Catalog.Dungeons, d => Assert.InRange(d.Min, 13, d.Max));
        Assert.Equal(59, Catalog.Dungeons.Single(d => d.Id == 34).Min);
        Assert.Throws<ArgumentException>(() => Catalog.ValidateCharacter(61, "Воин", "Оружие"));
        Assert.Throws<ArgumentException>(() => Catalog.ValidateCharacter(40, "Неизвестный", "Оружие"));
    }

    [Fact]
    public void DungeonLevelsRequireMinimumLevelAndAllowHigherLevels()
    {
        foreach (var dungeon in Catalog.Dungeons)
        {
            Catalog.ValidateDungeonLevel(dungeon.Id, dungeon.Min);
            Catalog.ValidateDungeonLevel(dungeon.Id, dungeon.Max);
            Catalog.ValidateDungeonLevel(dungeon.Id, 60);
            Assert.Throws<ArgumentException>(() => Catalog.ValidateDungeonLevel(dungeon.Id, dungeon.Min - 1));
            Assert.Throws<ArgumentException>(() => Catalog.ValidateDungeonLevel(dungeon.Id, 61));
        }

        var error = Assert.Throws<ArgumentException>(() => Catalog.ValidateDungeonLevel(1, 8));
        Assert.Contains("от 13 до 60", error.Message);
        Assert.Contains("8", error.Message);
        Catalog.ValidateDungeonLevel(1, 19);
    }

    [Fact]
    public void ApplicationsBelowDungeonMinimumCannotBeAddedOrAccepted()
    {
        var group = Group();
        group.DungeonId = 1;
        var application = Application(2, CombatRole.Healer, 10);
        application.Level = 8;
        Assert.Throws<ArgumentException>(() => group.Apply(application));
        Assert.Empty(group.Applications);

        group.Applications.Add(application);
        Assert.Throws<ArgumentException>(() => group.Decide(10, 1, true));
        Assert.Equal(ApplicationStatus.Pending, application.Status);
        Assert.Single(group.Members);
        group.Decide(10, 1, false);
        Assert.Equal(ApplicationStatus.Rejected, application.Status);

        var higherLevelApplication = Application(3, CombatRole.Healer, 11);
        higherLevelApplication.Level = 19;
        group.Apply(higherLevelApplication);
        group.Decide(11, 1, true);
        Assert.Equal(ApplicationStatus.Accepted, higherLevelApplication.Status);
        Assert.Contains(group.Members, m => m.UserId == 3 && m.Level == 19);
    }

    [Fact]
    public void GuildSelectionValidatesNamesAndSurvivesAcceptance()
    {
        Assert.Equal(GuildAffiliation.Ministry, GuildAffiliation.Resolve("ministry", ""));
        Assert.Equal(GuildAffiliation.NoGuild, GuildAffiliation.Resolve("none", ""));
        Assert.Equal("Другая Орда", GuildAffiliation.Resolve("other", " Другая Орда "));
        Assert.Throws<ArgumentException>(() => GuildAffiliation.Resolve("other", " "));
        Assert.Throws<ArgumentException>(() => GuildAffiliation.Resolve("none", "Название"));
        Assert.Throws<ArgumentException>(() => GuildAffiliation.Resolve("unknown", ""));
        var group = Group();
        var application = Application(2, CombatRole.Healer, 10);
        application.GuildName = GuildAffiliation.Resolve("other", "Другая Орда");
        group.Apply(application);
        group.Decide(10, 1, true);
        Assert.Equal(application.GuildName, group.Members.Single(m => m.UserId == 2).GuildName);
    }

    [Fact]
    public void EmptyRecruitingRoomStaysAvailableUntilRecruitmentEnds()
    {
        var now = DateTime.UtcNow;
        var group = Group();
        group.RoomCreatedAt = now.AddHours(-2);
        Assert.False(group.ShouldCloseEmptyRoom(now));
        group.Started = true;
        Assert.True(group.ShouldCloseEmptyRoom(now));
        group.RoomCreatedAt = now;
        Assert.False(group.ShouldCloseEmptyRoom(now));
        group.End(now);
        Assert.True(group.ShouldCloseEmptyRoom(now));
    }

    [Fact]
    public void RecruitmentExpiresAfterFifteenMinutesAndRejectsLateApplications()
    {
        var group = Group();
        group.Apply(Application(2, CombatRole.Healer, 10));
        var deadline = group.CreatedAt.AddMinutes(15);
        Assert.Equal(deadline, group.RecruitmentExpiresAt);
        Assert.False(group.RecruitmentExpired(deadline.AddSeconds(-1)));
        Assert.True(group.RecruitmentExpired(deadline));

        group.CreatedAt = DateTime.UtcNow.AddMinutes(-16);
        Assert.Throws<InvalidOperationException>(() => group.Apply(Application(3, CombatRole.Damage, 11)));
        Assert.Throws<InvalidOperationException>(() => group.Decide(10, 1, true));
        Assert.Throws<InvalidOperationException>(() => group.AddExisting(1, new GroupMember { UserId = 4, Role = CombatRole.Healer }));
        var rejected = group.End(DateTime.UtcNow);
        Assert.Single(rejected);
        Assert.Equal(ApplicationStatus.Rejected, rejected[0].Status);
        Assert.False(group.RecruitmentExpired(DateTime.UtcNow));
    }

    [Fact]
    public void RegistrationAcceptsOnlyConfiguredMembershipRoles()
    {
        var settings = new BotSettings { RegisteredRoleIds = [10, 11, 12, 13, 14, 15], GuestRoleId = 15 };
        Assert.True(settings.HasGuildRole([10]));
        Assert.False(settings.HasGuildRole([15]));
        Assert.False(settings.HasGuildRole([10, 15]));
        Assert.All(settings.RegisteredRoleIds, id => Assert.True(settings.HasRegisteredRole([id, 100])));
        Assert.False(settings.HasRegisteredRole([100, 101]));
        Assert.False(settings.HasRegisteredRole([]));
    }

    private static DungeonGroup Group() => new()
    {
        LeaderId = 1, LeaderNick = "Лидер", DungeonId = 14, CreatedAt = DateTime.UtcNow, Members = [new GroupMember { UserId = 1, Role = CombatRole.Tank }]
    };
    private static GroupApplication Application(ulong player, CombatRole role, int id) => new()
    {
        Id = id, UserId = player, Role = role, Class = "Воин", Specialization = "Оружие", Level = 40
    };
}

public sealed class StorageTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "guild-bot-tests", Guid.NewGuid().ToString("N"));
    private DbContextOptions<BotDatabase> Options => new DbContextOptionsBuilder<BotDatabase>().UseSqlite($"Data Source={Path.Combine(_directory, "test.db")};Pooling=False").Options;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        await using var db = new BotDatabase(Options);
        await db.Database.EnsureCreatedAsync();
    }

    [Fact]
    public async Task UpgradeKeepsExistingRequestsWithoutRequiringProfiles()
    {
        await using var db = new BotDatabase(Options);
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE CharacterProfiles (UserId INTEGER PRIMARY KEY, Name TEXT NOT NULL, ChangedAt TEXT NOT NULL)");
        await db.Database.ExecuteSqlRawAsync("INSERT INTO CharacterProfiles VALUES (42, 'Thrall', CURRENT_TIMESTAMP)");
        db.RankApplications.Add(new RankApplication { UserId = 42, Nickname = "Архив" });
        await db.SaveChangesAsync();

        await db.InitializeAsync();
        await db.InitializeAsync();

        Assert.Equal("Архив", (await db.RankApplications.SingleAsync()).Nickname);
        Assert.DoesNotContain(db.Model.GetEntityTypes(), entity => entity.GetTableName() == "CharacterProfiles");
    }

    [Fact]
    public void RankFormsMatchTheReviewerCard()
    {
        foreach (var kind in new[] { RequestKind.Game, RequestKind.DiscordRole })
        {
            var game = kind == RequestKind.Game;
            var form = RankForms.Build(kind);
            var labels = form.Component.Components.Cast<LabelComponent>().ToArray();
            var fields = labels.Select(label => Assert.IsType<TextInputComponent>(label.Component)).ToArray();
            Assert.Equal(game ? "rank:form:game" : "rank:form:discord", form.CustomId);
            Assert.Equal(game ? new[] { "nickname", "current", "requested", "reason" } : new[] { "nickname", "requested", "reason" },
                fields.Select(input => input.CustomId));
            var request = new RankApplication
            {
                UserId = 42, Kind = kind, Nickname = "Орк", CurrentRank = game ? RankApplication.Ranks[0] : "",
                RequestedRank = game ? RankApplication.Ranks[1] : "Автор контента", Reason = "Помогаю гильдии"
            };
            request.Validate();
            var answers = RankForms.Answers(request).Split('\n');
            Assert.Equal(game ? "**Заявитель** — <@42>" : "**Имя в Discord** — <@42>", answers[0]);
            var values = game ? new[] { request.Nickname, request.CurrentRank, request.RequestedRank, request.Reason }
                : new[] { request.Nickname, request.RequestedRank, request.Reason };
            Assert.Equal(fields.Length + 1, answers.Length);
            for (var i = 0; i < fields.Length; i++)
                Assert.Equal($"**{labels[i].Label}** — {values[i]}", answers[i + 1]);
        }
    }

    [Fact]
    public void RankRulesSeparateServerRolesAndPromotions()
    {
        var settings = new BotSettings { RegisteredRoleIds = [10, 11], GuestRoleId = 10 };
        Assert.True(settings.CanApplyFor(RequestKind.DiscordRole, [10]));
        Assert.False(settings.CanApplyFor(RequestKind.Game, [10]));
        Assert.False(settings.CanApplyFor(RequestKind.DiscordRole, []));
        Assert.True(settings.CanApplyFor(RequestKind.Game, [11]));
        var request = new RankApplication
        {
            Kind = RequestKind.Game, UserId = 42, Nickname = "Орк", CurrentRank = RankApplication.Ranks[1],
            RequestedRank = RankApplication.Ranks[1], Reason = "Помогаю"
        };
        Assert.Throws<InvalidOperationException>(request.Validate);
        request.RequestedRank = RankApplication.Ranks[0];
        Assert.Throws<InvalidOperationException>(request.Validate);
        request.RequestedRank = "Модератор";
        Assert.Throws<InvalidOperationException>(request.Validate);
        request.RequestedRank = RankApplication.Ranks[2];
        request.Validate();
        Assert.Throws<InvalidOperationException>(() => request.Withdraw(43, DateTime.UtcNow));
        request.Withdraw(42, DateTime.UtcNow);
        Assert.Equal(RankApplicationStatus.Withdrawn, request.Status);
        Assert.Throws<InvalidOperationException>(() => request.Take(44));
        RankApplication.CheckEligibility(request, DateTime.UtcNow);
    }

    [Fact]
    public async Task LegacyRequestsAndBothTypesCoexistAfterUpgrade()
    {
        await using var db = new BotDatabase(Options);
        await db.Database.ExecuteSqlRawAsync("DROP INDEX IX_RankApplications_ActiveByKind");
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE RankApplications DROP COLUMN Kind");
        await db.Database.ExecuteSqlRawAsync("CREATE UNIQUE INDEX IX_RankApplications_Active ON RankApplications (UserId) WHERE ClosedAt IS NULL");
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO RankApplications (UserId, Nickname, CurrentRank, RequestedRank, Reason, CreatedAt, Status, Decision, MessageId, CardDirty)
            VALUES (42, 'Орк', 'Гражданин', 'Гражданин', 'Архив', CURRENT_TIMESTAMP, 0, '', 77, 0)
            """);
        await db.InitializeAsync();
        var legacy = await db.RankApplications.SingleAsync();
        Assert.Equal(RequestKind.Legacy, legacy.Kind);
        Assert.Equal(77UL, legacy.MessageId);
        Assert.Null(legacy.ClosedAt);
        db.RankApplications.Add(new RankApplication { UserId = 42, Kind = RequestKind.Game });
        db.RankApplications.Add(new RankApplication { UserId = 42, Kind = RequestKind.DiscordRole });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.InitializeAsync();
        Assert.Equal(3, await db.RankApplications.CountAsync());
        db.RankApplications.Add(new RankApplication { UserId = 42, Kind = RequestKind.DiscordRole });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task RankApplicationsPersistAndPreventDuplicateActiveRequests()
    {
        var now = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        await using var db = new BotDatabase(Options);
        await db.Database.ExecuteSqlRawAsync("DROP TABLE RankApplications");
        await db.InitializeAsync();
        await db.InitializeAsync();
        var request = new RankApplication { UserId = 42, Nickname = "Орк", CurrentRank = "Гражданин", RequestedRank = "Ветеран", Reason = "Сверка ранга", CreatedAt = now };
        request.Validate();
        db.RankApplications.Add(request);
        await db.SaveChangesAsync();
        Assert.Throws<InvalidOperationException>(() => RankApplication.CheckEligibility(request, now));
        Assert.Throws<InvalidOperationException>(() => request.Take(42));
        request.Take(44);
        Assert.Throws<InvalidOperationException>(() => request.Resolve(45, true, "Проверено", now));
        request.Resolve(44, true, "Проверено", now);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var loaded = await db.RankApplications.SingleAsync();
        Assert.Equal(RankApplicationStatus.Approved, loaded.Status);
        Assert.Equal(44UL, loaded.ReviewerId);
        Assert.Equal("Проверено", loaded.Decision);
        Assert.Throws<InvalidOperationException>(() => RankApplication.CheckEligibility(loaded, now.AddDays(6)));
        RankApplication.CheckEligibility(loaded, now.AddDays(7));
        db.RankApplications.Add(new RankApplication { UserId = 42, CreatedAt = now.AddDays(7) });
        await db.SaveChangesAsync();
        db.RankApplications.Add(new RankApplication { UserId = 42, CreatedAt = now.AddDays(7) });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task LegacyDatabaseIsUpgradedWithoutLosingExistingGroups()
    {
        await using var db = new BotDatabase(Options);
        db.Groups.Add(new DungeonGroup
        {
            LeaderId = 42, DungeonId = 1, CreatedAt = DateTime.UtcNow, Members = [new GroupMember { UserId = 42, Role = CombatRole.Tank }],
            Applications = [new GroupApplication { UserId = 45, Role = CombatRole.Healer, Level = 13 }]
        });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE GroupMember DROP COLUMN GuildName");
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE Applications DROP COLUMN GuildName");
        await db.InitializeAsync();
        await db.InitializeAsync();
        db.ChangeTracker.Clear();
        var group = await db.Groups.Include(g => g.Members).Include(g => g.Applications).SingleAsync();
        Assert.Equal("", group.Members.Single().GuildName);
        Assert.Equal("", group.Applications.Single().GuildName);
        group.Applications.Single().GuildName = GuildAffiliation.Ministry;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(GuildAffiliation.Ministry, (await db.Applications.SingleAsync()).GuildName);
    }

    [Fact]
    public async Task SqlitePersistsComplaintAndGroupRelations()
    {
        await using (var db = new BotDatabase(Options))
        {
            var complaint = new Complaint { ReporterId = 42, AccusedId = 43, Description = "Описание" };
            complaint.Take(44);
            complaint.Evidence.Add(new Evidence { FileName = "test.png", StorageName = Guid.NewGuid().ToString("N") });
            db.Complaints.Add(complaint);
            db.Groups.Add(new DungeonGroup
            {
                LeaderId = 42, DungeonId = 1, CreatedAt = DateTime.UtcNow, Members = [new GroupMember { UserId = 42, Role = CombatRole.Tank }],
                Applications = [new GroupApplication { UserId = 45, Role = CombatRole.Healer, Level = 13 }]
            });
            await db.SaveChangesAsync();
        }
        await using var loaded = new BotDatabase(Options);
        var complaintReloaded = await loaded.Complaints.Include(c => c.History).Include(c => c.Evidence).SingleAsync();
        Assert.Equal(44UL, complaintReloaded.ReviewerId);
        Assert.Single(complaintReloaded.History);
        Assert.Single(complaintReloaded.Evidence);
        var group = await loaded.Groups.Include(g => g.Members).Include(g => g.Applications).SingleAsync();
        Assert.Single(group.Members);
        Assert.Single(group.Applications);
        group.Decide(group.Applications[0].Id, 42, true);
        await loaded.SaveChangesAsync();
        Assert.Equal(2, group.Members.Count);
    }

    [Fact]
    public async Task RetentionRemovesOnlyExpiredDataAndKeepsSevenValidBackups()
    {
        var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var settings = new BotSettings { DataDirectory = _directory };
        var storage = new EvidenceStore(settings, new NoHttp());
        var evidenceDirectory = Path.Combine(_directory, "evidence");
        Directory.CreateDirectory(evidenceDirectory);
        var expiredName = Guid.NewGuid().ToString("N");
        var activeName = Guid.NewGuid().ToString("N");
        await File.WriteAllBytesAsync(Path.Combine(evidenceDirectory, expiredName), [1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(evidenceDirectory, activeName), [4, 5, 6]);
        await using (var db = new BotDatabase(Options))
        {
            db.Complaints.AddRange(
                new Complaint { ReporterId = 1, Status = ComplaintStatus.Closed, ClosedAt = now.AddDays(-92), Evidence = [new Evidence { StorageName = expiredName }] },
                new Complaint { ReporterId = 2, Status = ComplaintStatus.Rejected, ClosedAt = now.AddDays(-182) },
                new Complaint { ReporterId = 3, Status = ComplaintStatus.InProgress, Evidence = [new Evidence { StorageName = activeName }] });
            db.Groups.AddRange(new DungeonGroup { LeaderId = 1, EndedAt = now.AddDays(-16) },
                new DungeonGroup { LeaderId = 2, EndedAt = now.AddDays(-2) }, new DungeonGroup { LeaderId = 3 });
            await db.SaveChangesAsync();
        }
        using var discord = new DiscordSocketClient();
        using var service = new RetentionService(new Factory(Options), settings, discord, storage, new OperationGate(), NullLogger<RetentionService>.Instance);
        await service.RunOnceAsync(now);
        await using (var db = new BotDatabase(Options))
        {
            Assert.Equal(2, await db.Complaints.CountAsync());
            Assert.Equal(2, await db.Groups.CountAsync());
            Assert.Equal(1, await db.Evidence.CountAsync());
        }
        Assert.False(File.Exists(Path.Combine(evidenceDirectory, expiredName)));
        Assert.True(File.Exists(Path.Combine(evidenceDirectory, activeName)));
        await service.RunOnceAsync(now);
        Assert.Single(Directory.GetFiles(Path.Combine(_directory, "backups"), "*.db"));
        for (var day = 1; day <= 8; day++) await service.RunOnceAsync(now.AddDays(day));
        var backups = Directory.GetFiles(Path.Combine(_directory, "backups"), "*.db");
        Assert.Equal(7, backups.Length);
        var restoredOptions = new DbContextOptionsBuilder<BotDatabase>().UseSqlite($"Data Source={backups.Order().Last()};Pooling=False").Options;
        await using var restored = new BotDatabase(restoredOptions);
        Assert.Equal(2, await restored.Complaints.CountAsync());
    }

    [Fact]
    public void DiscordCommandDefinitionsAreValid()
    {
        using var discord = new DiscordSocketClient();
        var settings = new BotSettings { DataDirectory = _directory };
        var factory = new Factory(Options);
        var modules = new IDiscordModule[] { new ComplaintModule(discord, factory, settings, new EvidenceStore(settings, new NoHttp())), new DungeonModule(discord, factory, settings) };
        var commands = modules.SelectMany(m => m.Commands).ToList();
        Assert.Equal(14, commands.Count);
        Assert.DoesNotContain(commands, command => command.Name.Value is "ник" or "ник-панель");
        var group = Assert.Single(commands, command => command.Name.Value == "группа");
        Assert.True(Assert.Single(group.Options.Value, option => option.Name == "ник").IsRequired);
        Assert.Empty(new RankModule(discord, factory, settings).Commands);
        var rankModule = new RankModule(discord, factory, new BotSettings
        {
            RankEntryChannelId = 10, RankReviewChannelId = 11, RankReviewerRoleIds = [12]
        });
        Assert.Equal(new[] { "повышение-панель", "повышение-статус" }, rankModule.Commands.Select(c => c.Name.Value));
        commands.AddRange(rankModule.Commands);
        Assert.Equal(commands.Count, commands.Select(c => c.Name.Value).Distinct().Count());
    }

    [Fact]
    public async Task RaidApplicationsPersistAndRespectCapacity()
    {
        await using var db = new BotDatabase(Options);
        await db.InitializeAsync();
        var raid = new RaidRecruitment { RaidId = 1, LeaderId = 42, Schedule = "20:00 МСК", CreatedAt = DateTime.UtcNow };
        for (ulong id = 1; id <= 11; id++)
        {
            var candidate = new RaidApplication { UserId = id, Nickname = $"Игрок{id}", Class = "Воин", Specialization = "Оружие", Role = CombatRole.Damage, Knowledge = RaidKnowledge.Studied, Gear = RaidGear.PartialPreRaid };
            raid.Apply(candidate);
            if (id <= 10) raid.Decide(candidate, RaidApplicationStatus.Accepted);
        }
        Assert.Throws<InvalidOperationException>(() => raid.Decide(raid.Applications.Last(), RaidApplicationStatus.Accepted));
        raid.Decide(raid.Applications.Last(), RaidApplicationStatus.Reserve);
        db.Raids.Add(raid);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var stored = await db.Raids.Include(r => r.Applications).SingleAsync();
        Assert.Equal(10, stored.Applications.Count(a => a.Status == RaidApplicationStatus.Accepted));
        Assert.Single(stored.Applications, a => a.Status == RaidApplicationStatus.Reserve);
        Assert.All(stored.Applications, a => Assert.Equal(RaidGear.PartialPreRaid, a.Gear));
    }

    [Fact]
    public void RaidCommandsAreValid()
    {
        using var discord = new DiscordSocketClient();
        var module = new RaidModule(discord, new Factory(Options), new BotSettings { RaidLeaderRoleId = 1, RaidScheduleChannelId = 2, RaidEntryChannelId = 3, RaidReviewChannelId = 4 });
        Assert.Equal(4, module.Commands.Count);
        var apply = Assert.Single(module.Commands, command => command.Name.Value == "рейд-заявка");
        Assert.True(Assert.Single(apply.Options.Value, option => option.Name == "ник").IsRequired);
        Assert.Equal("raid:create-form", RaidForms.Create().CustomId);
        Assert.Equal("raid:form:15:0:Tank", RaidForms.Apply(15, 0, CombatRole.Tank).CustomId);
    }

    public Task DisposeAsync()
    {
        Directory.Delete(_directory, true);
        return Task.CompletedTask;
    }

    private sealed class Factory(DbContextOptions<BotDatabase> options) : IDbContextFactory<BotDatabase>
    {
        public BotDatabase CreateDbContext() => new(options);
    }
    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException();
    }
}
