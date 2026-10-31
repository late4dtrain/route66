using Route66.Demo.Mixed.Api;

namespace Route66.Demo.Mixed.Api.DataStores;

public interface IOrderDataStore
{
    OrderView? Find(Guid orderId);
    void Taken(OrderTaken order);
    void Change(Guid orderId, Func<OrderView, OrderView> change);
}