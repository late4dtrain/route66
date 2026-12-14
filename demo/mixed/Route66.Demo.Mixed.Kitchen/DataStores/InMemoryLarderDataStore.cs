using Route66.Demo.Mixed.Contracts;

namespace Route66.Demo.Mixed.Kitchen.DataStores;

// The dishes on offer, and the portions of each left tonight. In memory, for the demo.
public sealed class InMemoryLarderDataStore : ILarderDataStore
{
    private readonly Dictionary<string, int> _portionsLeft = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Risotto"] = 10,
        ["Lasagne"] = 8,
        ["Ramen"] = 12
    };

    public void Use(string dish)
    {
        lock (_portionsLeft)
        {
            if (_portionsLeft.TryGetValue(dish, out var portions) && portions > 0)
            {
                _portionsLeft[dish] = portions - 1;
            }
        }
    }

    public IReadOnlyList<Dish> Dishes()
    {
        lock (_portionsLeft)
        {
            return _portionsLeft.Select(dish => new Dish(dish.Key, dish.Value)).ToList();
        }
    }
}