namespace Route66.Demo.RabbitMq.Api.DataStores;

public interface IDinnerDataStore
{
    DinnerView? Find(Guid dinnerId);
    void Ordered(Guid dinnerId, string dish);
    bool Ready(Guid dinnerId, long version);
    bool Notify(Guid dinnerId);
}
