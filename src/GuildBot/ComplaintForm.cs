using Discord;

namespace GuildBot;

public static class ComplaintForm
{
    public static Modal Build() => new ModalBuilder().WithTitle("Подать жалобу").WithCustomId("complaint:form:1")
        .AddTextInput("Игровой ник нарушителя", "player", maxLength:100, required:true)
        .AddTextInput("Дата и примерное время", "incident", maxLength:100, required:true)
        .AddTextInput("Пункт Устава и Discord ID", "details", placeholder:"1.2 / 123456789012345678", maxLength:130, required:false,
            description:"Укажите известные данные через / или оставьте поле пустым.")
        .AddTextInput("Описание происшествия", "description", TextInputStyle.Paragraph, maxLength:1500, required:true)
        .AddFileUpload("Скриншоты и видео", new FileUploadComponentBuilder("evidence", minValues:0, maxValues:5, isRequired:false,
            fileTypes:["image", "video"]), description:"До 5 файлов, не более 10 МБ каждый.")
        .Build();

    public static (string Rule, ulong? AccusedId) ParseDetails(string value)
    {
        var parts = value.Split('/', 2, StringSplitOptions.TrimEntries);
        if (parts.Length == 2)
            return (parts[0], ParseAccusedId(parts[1]));

        var text = parts[0];
        if (text.StartsWith("<@", StringComparison.Ordinal) || (text.Length >= 17 && text.All(char.IsAsciiDigit)))
            return ("", ParseAccusedId(text));
        return (text, null);
    }

    public static ulong? ParseAccusedId(string value)
    {
        var account = value.Trim().TrimStart('<', '@', '!').TrimEnd('>');
        if (account.Length == 0) return null;
        if (!ulong.TryParse(account, out var id) || id == 0)
            throw new ArgumentException("Укажите числовой Discord ID или оставьте его пустым.");
        return id;
    }
}
