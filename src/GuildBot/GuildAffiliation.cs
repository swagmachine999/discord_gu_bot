namespace GuildBot;

public static class GuildAffiliation
{
    public const string Ministry = "Министерство Орды";
    public const string NoGuild = "Без гильдии";

    public static string Resolve(string choice, string otherName)
    {
        var name = otherName.Trim();
        return choice switch
        {
            "ministry" when name.Length == 0 => Ministry,
            "none" when name.Length == 0 => NoGuild,
            "other" when name.Length is > 0 and <= 60 && !name.Any(char.IsControl) => name,
            _ => throw new ArgumentException("Выберите принадлежность к гильдии и укажите название только для другой гильдии (до 60 символов).")
        };
    }

    public static string Display(string name) => string.IsNullOrWhiteSpace(name) ? "Не указана" : name;
}
