using Late4dTrain.Route66.Sagas.SqlServer;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Late4dTrain.Route66.Sagas.Tests.Fixtures;

public enum SagaStoreOperation
{
    Find,
    Insert,
    Update,
    Delete
}

// A store whose server can't be reached: what the limits tests see is whether an operation was refused up front, or got as
// far as connecting. No database is needed.
public class SqlServerSagaStoreLimitFixture
{
    private const string SagaName = "Late4dTrain.Checkout";

    private readonly string _secretKey = "customer-" + new string('k', 300);
    private SqlServerSagaStateStore? _store;
    private Func<Task>? _operation;

    public void GivenAStoreWhoseServerCannotBeReached()
    {
        _store = new SqlServerSagaStateStore(new SqlServerSagaStoreOptions { ConnectionString = "Server=127.0.0.1,1;Connect Timeout=2;Encrypt=false" });
    }

    public void WhenUsingItWithAKeyOfLength(SagaStoreOperation operation, int length)
    {
        Use(operation, SagaName, new string('k', length));
    }

    public void WhenUsingItWithANameOfLength(SagaStoreOperation operation, int length)
    {
        Use(operation, new string('n', length), "key");
    }

    public void WhenUsingItWithAKeyOfTheWrongLengthToStore()
    {
        Use(SagaStoreOperation.Insert, SagaName, _secretKey);
    }

    public void ThenItShouldBeRefusedBecauseTheKeyIsTooLong(int limit)
    {
        var exception = Refused();

        exception.Message.ShouldContain("key", Case.Sensitive);
        exception.Message.ShouldContain($"at most {limit}", Case.Sensitive);
    }

    public void ThenItShouldBeRefusedBecauseTheNameIsTooLong(int limit)
    {
        var exception = Refused();

        exception.Message.ShouldContain("name", Case.Sensitive);
        exception.Message.ShouldContain($"at most {limit}", Case.Sensitive);
    }

    public void ThenTheMessageShouldNotRepeatTheKey()
    {
        Refused().Message.ShouldNotContain(_secretKey, Case.Sensitive);
    }

    // Past the length check, the only thing left to fail is the connection.
    public void ThenItShouldGoOnToTheServer()
    {
        _operation.ShouldNotBeNull();

        _operation!.ShouldThrowAsync<SqlException>().GetAwaiter().GetResult();
    }

    private InvalidOperationException Refused()
    {
        _operation.ShouldNotBeNull();

        return _operation!.ShouldThrowAsync<InvalidOperationException>().GetAwaiter().GetResult();
    }

    private void Use(SagaStoreOperation operation, string sagaName, string sagaKey)
    {
        var store = _store!;
        var record = new SagaRecord("""{"Step":1}""", null, null);

        _operation = operation switch
        {
            SagaStoreOperation.Find => () => store.FindAsync(sagaName, sagaKey),
            SagaStoreOperation.Insert => () => store.InsertAsync(sagaName, sagaKey, record),
            SagaStoreOperation.Update => () => store.UpdateAsync(sagaName, sagaKey, record, "1"),
            _ => () => store.DeleteAsync(sagaName, sagaKey, "1")
        };
    }
}
