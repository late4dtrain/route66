using Route66.Demo.Mixed.Contracts;

namespace Route66.Demo.Mixed.Bar.DataStores;

public interface IBarDataStore
{
    void Poured(string drink);
    IReadOnlyList<Drink> Drinks();
}