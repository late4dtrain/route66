using Route66.Demo.InProcess.Messages;

namespace Route66.Demo.InProcess.DataStores;

public interface IDinnerDataStore
{
    DinnerView? Find(Guid dinnerId);
    void Ordered(Guid dinnerId, string dish, int guests);
    void Change(Guid dinnerId, Func<DinnerView, DinnerView> change);
}