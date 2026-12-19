using Discord;

namespace GuildBot;

public sealed class EvidenceStore(BotSettings settings, IHttpClientFactory http)
{
    private const int MaximumSize = 10 * 1024 * 1024;
    private string DirectoryPath => Path.Combine(settings.DataDirectory, "evidence");

    public async Task<Evidence> DownloadAsync(IAttachment attachment)
    {
        DiscordSupport.Require(attachment.Size > 0 && attachment.Size <= MaximumSize, "Размер файла должен быть от 1 байта до 10 МБ.");
        DiscordSupport.Require(attachment.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true ||
            attachment.ContentType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true, "Приложите изображение или видеозапись.");
        var uri = new Uri(attachment.Url);
        DiscordSupport.Require(uri.Scheme == "https" && uri.Host is "cdn.discordapp.com" or "media.discordapp.net", "Недопустимый источник файла.");
        Directory.CreateDirectory(DirectoryPath);
        var name = Guid.NewGuid().ToString("N");
        var path = GetPath(name);
        try
        {
            using var response = await http.CreateClient("evidence").GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync();
            await using var output = File.Create(path);
            var buffer = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(buffer)) > 0)
            {
                if (output.Length + read > MaximumSize) throw new InvalidOperationException("Файл превышает 10 МБ.");
                await output.WriteAsync(buffer.AsMemory(0, read));
            }
            return new Evidence
            {
                FileName = Path.GetFileName(attachment.Filename), ContentType = attachment.ContentType ?? "",
                StorageName = name, Size = output.Length
            };
        }
        catch
        {
            if (File.Exists(path)) File.Delete(path);
            throw;
        }
    }

    public Stream Open(Evidence evidence) => File.OpenRead(GetPath(evidence.StorageName));
    public void Delete(Evidence evidence)
    {
        var path = GetPath(evidence.StorageName);
        if (File.Exists(path)) File.Delete(path);
    }

    public void DeleteOrphans(IReadOnlySet<string> active, DateTime cutoff)
    {
        if (!Directory.Exists(DirectoryPath)) return;
        foreach (var path in Directory.EnumerateFiles(DirectoryPath))
        {
            var name = Path.GetFileName(path);
            if (Guid.TryParseExact(name, "N", out _) && !active.Contains(name) && File.GetLastWriteTimeUtc(path) < cutoff)
                File.Delete(path);
        }
    }

    private string GetPath(string name)
    {
        if (!Guid.TryParseExact(name, "N", out _)) throw new InvalidOperationException("Недопустимое имя файла.");
        return Path.Combine(DirectoryPath, name);
    }
}
