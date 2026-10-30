using System.Threading;
using System.Threading.Tasks;

namespace Late4dTrain.Route66.Sagas;

// A saga store that can create what it needs, such as its table, collection or indexes, when they don't exist yet. Safe to
// call every time the application starts: what already exists is left alone. EnsureCreated() calls it at startup.
public interface ISagaStoreSchema
{
    Task EnsureCreatedAsync(CancellationToken cancellationToken = default);
}
