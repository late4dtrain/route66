using Route66.Demo.ServiceBus.Api;

namespace Route66.Demo.ServiceBus.Api.DataStores;

public interface IDinnerDataStore
{
    DinnerView? Find(Guid dinnerId);
    void Ordered(Guid dinnerId, string dish);
    void Ready(Guid dinnerId);
}