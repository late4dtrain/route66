using Route66.Demo.Mixed.Contracts;

namespace Route66.Demo.Mixed.Kitchen.DataStores;

public interface ILarderDataStore
{
    void Use(string dish);
    IReadOnlyList<Dish> Dishes();
}