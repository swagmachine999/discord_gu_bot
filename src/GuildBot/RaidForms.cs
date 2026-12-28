using Discord;

namespace GuildBot;

public static class RaidForms
{
    public static Modal Create()
    {
        var raids = new SelectMenuBuilder().WithCustomId("raid-type").WithPlaceholder("Выберите рейд").WithMinValues(1).WithMaxValues(1);
        foreach (var raid in RaidCatalog.Raids) raids.AddOption(raid.Name, raid.Id.ToString());
        return new ModalBuilder().WithTitle("Собрать рейд").WithCustomId("raid:create-form")
            .AddSelectMenu("Рейд", raids)
            .AddTextInput("Дата, время и часовой пояс", "schedule", maxLength:100, required:true)
            .AddTextInput("Требования и условия добычи", "conditions", TextInputStyle.Paragraph, maxLength:500, required:false).Build();
    }

    public static Modal Apply(int raidId, int classIndex, CombatRole role, string? nickname = null)
    {
        var knowledge = new SelectMenuBuilder().WithCustomId("knowledge").WithPlaceholder("Выберите знание тактик").WithMinValues(1).WithMaxValues(1);
        foreach (var value in Enum.GetValues<RaidKnowledge>()) knowledge.AddOption(RaidCatalog.Knowledge(value), value.ToString());
        var gear = new SelectMenuBuilder().WithCustomId("gear").WithPlaceholder("Выберите экипировку").WithMinValues(1).WithMaxValues(1);
        foreach (var value in Enum.GetValues<RaidGear>()) gear.AddOption(RaidCatalog.Gear(value), value.ToString());
        return new ModalBuilder().WithTitle("Заявка на рейд").WithCustomId($"raid:form:{raidId}:{classIndex}:{role}")
            .AddTextInput("Игровой ник", "nickname", value:nickname, maxLength:60, required:true)
            .AddTextInput("Уровень (60)", "level", maxLength:2, required:true)
            .AddTextInput("Специализация", "specialization", maxLength:60, required:true)
            .AddSelectMenu("Знание тактик", knowledge).AddSelectMenu("Экипировка", gear).Build();
    }
}
