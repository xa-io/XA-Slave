using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace XASlave.Data;

public sealed class LazyCrafterProfile
{
    internal const byte BlacksmithJobId = 9;
    public int Gil { get; set; }
    public Dictionary<uint, int> Supplies { get; set; } = new();
    public List<CrafterVendor> Vendors { get; set; } = new();

    internal static LazyCrafterProfile Blacksmith()
    {
        uint[] residents = [1001204, 1001202, 1001203, 1003254, 1000996, 1000999];
        return new LazyCrafterProfile
        {
            Gil = 85000,
            Supplies = new() { [2] = 600 },
            Vendors = LazyCrafterRoute.Stops.Take(residents.Length).Select((stop, i) => new CrafterVendor
            {
                ResidentId = residents[i], BuyStarterHammer = residents[i] == 1003254, PositionKey = stop.Name, Territory = stop.Territory,
                Positions = stop.Positions.ToArray(), Items = stop.Stock.ToDictionary(item => item.Id, item => item.Count)
            }).ToList()
        };
    }
}

public sealed class CrafterVendor
{
    public uint ResidentId { get; set; }
    public bool BuyStarterHammer { get; set; }
    public string PositionKey { get; set; } = string.Empty;
    public uint Territory { get; set; }
    public Vector3[] Positions { get; set; } = new Vector3[3];
    public string TravelDestination { get; set; } = string.Empty;
    public Dictionary<uint, int> Items { get; set; } = new();
}
