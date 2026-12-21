using Discord;
using Discord.WebSocket;
using GuildBot;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;

var builder = Host.CreateApplicationBuilder(args);
var settings = builder.Configuration.GetSection("Bot").Get<BotSettings>() ?? throw new InvalidOperationException("Настройте секцию Bot.");
settings.Validate();
Directory.CreateDirectory(settings.DataDirectory);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton<OperationGate>();
builder.Services.AddSingleton(new DiscordSocketClient(new DiscordSocketConfig { GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildVoiceStates }));
builder.Services.AddDbContextFactory<BotDatabase>(options => options.UseSqlite(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = Path.Combine(settings.DataDirectory, "guild-bot.db") }.ToString()));
builder.Services.AddHttpClient("evidence").ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<EvidenceStore>();
builder.Services.AddSingleton<ComplaintModule>();
builder.Services.AddSingleton<DungeonModule>();
builder.Services.AddSingleton<IDiscordModule>(p => p.GetRequiredService<ComplaintModule>());
builder.Services.AddSingleton<IDiscordModule>(p => p.GetRequiredService<DungeonModule>());
builder.Services.AddSingleton<IDiscordModule, RaidModule>();
builder.Services.AddHostedService<BotHost>();
builder.Services.AddHostedService<RetentionService>();
using var host = builder.Build();
await using (var db = await host.Services.GetRequiredService<IDbContextFactory<BotDatabase>>().CreateDbContextAsync())
    await db.InitializeAsync();
await host.RunAsync();
