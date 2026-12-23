namespace XASlave.Data;

public sealed class CrafterJobLevels
{
    public string BattleClass { get; set; } = "";
    public int? BattleLevel { get; set; }
    public string CraftingClass { get; set; } = "";
    public int? CraftingLevel { get; set; }
    public int? BlacksmithLevel { get; set; }

    internal void Observe(uint id, string name, int level, bool craft)
    {
        if (level < 0) return;
        if (id == LazyCrafterProfile.BlacksmithJobId) BlacksmithLevel = level;
        if (craft && level > (CraftingLevel ?? -1))
        {
            CraftingClass = name;
            CraftingLevel = level;
        }
        if (!craft && level > (BattleLevel ?? -1))
        {
            BattleClass = name;
            BattleLevel = level;
        }
    }
}
