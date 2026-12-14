using Route66.Demo.Mixed.Contracts;

namespace Route66.Demo.Mixed.Bar.DataStores;

// The drinks on offer, and how many of each the bar has poured. In memory, for the demo.
public sealed class InMemoryBarDataStore : IBarDataStore
{
    private readonly Dictionary<string, int> _poured = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Negroni"] = 0,
        ["Spritz"] = 0,
        ["Lemonade"] = 0
    };

    public void Poured(string drink)
    {
        lock (_poured)
        {
            _poured[drink] = _poured.GetValueOrDefault(drink) + 1;
        }
    }

    public IReadOnlyList<Drink> Drinks()
    {
        lock (_poured)
        {
            return _poured.Select(drink => new Drink(drink.Key, drink.Value)).ToList();
        }
    }
}