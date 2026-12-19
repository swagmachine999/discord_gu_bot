namespace GuildBot;

public sealed record Dungeon(int Id, string Name, int Min, int Max)
{
    public string Label => $"{Name} ({Min}–{Max})";
}
public static class Catalog
{
    public static readonly string[] Classes = ["Воин", "Паладин", "Охотник", "Разбойник", "Жрец", "Шаман", "Маг", "Чернокнижник", "Друид"];
    public static readonly Dungeon[] Dungeons =
    [
        new(1,"Огненная Пропасть",13,18), new(2,"Чертоги танов",13,20), new(3,"Руины Лордерона",15,22),
        new(4,"Пещеры Стенаний",15,24), new(5,"Мертвые копи",17,26), new(6,"Крепость Темного Клыка",20,30),
        new(7,"Непроглядная Пучина",24,32), new(8,"Раскопки: Болотина",26,33), new(9,"Даларан",28,35),
        new(10,"Лабиринты Иглошкурых",29,38), new(11,"Гномреган",29,38), new(12,"Кладбище Алого ордена",30,38),
        new(13,"Библиотека Алого ордена",33,41), new(14,"Затонувший город",35,42), new(15,"Оружейная Алого ордена",36,44),
        new(16,"Курганы Иглошкурых",37,46), new(17,"Собор Алого ордена",38,46), new(18,"Крепость Крол'док",40,47),
        new(19,"Ульдаман",41,51), new(20,"Зул'Фаррак",44,54), new(21,"Мародон",46,55),
        new(22,"Тюрьма Алькац",48,55), new(23,"Затонувший храм",50,60), new(24,"Глубины Черной горы",52,60),
        new(25,"Забытый город (восток)",54,60), new(26,"Нижняя часть пика Черной горы",55,60), new(27,"Крепость Черноревов",55,60),
        new(28,"Забытый город (север)",56,60), new(29,"Забытый город (запад)",56,60), new(30,"Терраса Создателя",58,60),
        new(31,"Стратхольм (главные врата)",58,60), new(32,"Стратхольм (боковые врата)",58,60), new(33,"Некроситет",58,60),
        new(34,"Верхняя часть пика Черной горы",59,60)
    ];
    public static string RoleName(CombatRole role) => role switch { CombatRole.Tank => "🛡️ Танк", CombatRole.Healer => "💚 Хил", _ => "⚔️ ДД" };

    public static string ClassLabel(string characterClass) => characterClass switch
    {
        "Воин" => "🪓 Воин",
        "Паладин" => "🔨 Паладин",
        "Охотник" => "🏹 Охотник",
        "Разбойник" => "🗡️ Разбойник",
        "Жрец" => "✨ Жрец",
        "Шаман" => "⚡ Шаман",
        "Маг" => "🔮 Маг",
        "Чернокнижник" => "💀 Чернокнижник",
        "Друид" => "🐾 Друид",
        _ => characterClass
    };

    public static string? ClassFromRole(string roleName) => Classes.FirstOrDefault(c => roleName == c || roleName == ClassLabel(c));

    public static void ValidateDungeonLevel(int dungeonId, int level)
    {
        var dungeon = Dungeons.SingleOrDefault(d => d.Id == dungeonId)
            ?? throw new ArgumentException("Выберите подземелье из списка.");
        if (level < dungeon.Min || level > 60)
            throw new ArgumentException($"Для подземелья «{dungeon.Name}» требуется уровень от {dungeon.Min} до 60. Указан уровень {level}.");
    }

    public static void ValidateCharacter(int level, string characterClass, string specialization)
    {
        if (level is < 1 or > 60 || !Classes.Contains(characterClass) || string.IsNullOrWhiteSpace(specialization) || specialization.Length > 60)
            throw new ArgumentException("Укажите уровень 1–60, класс и специализацию (до 60 символов).");
    }
}
