namespace GuildBot;

public static class DungeonRoomNumbering
{
    public static long Next(IEnumerable<string> roomNames)
    {
        long highest = 0;
        foreach (var name in roomNames)
        {
            if (!name.StartsWith("🏰 ", StringComparison.Ordinal)) continue;
            var separator = name.LastIndexOf(" · ", StringComparison.Ordinal);
            if (separator >= 0 && long.TryParse(name.AsSpan(separator + 3), out var number))
                highest = Math.Max(highest, number);
        }
        return highest + 1;
    }
}
