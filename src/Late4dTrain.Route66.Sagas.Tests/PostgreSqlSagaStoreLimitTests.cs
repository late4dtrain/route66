using AutoFixture.Xunit2;
using Late4dTrain.Route66.Sagas.PostgreSql;
using Shouldly;
using TestStack.BDDfy;

namespace Late4dTrain.Route66.Sagas.Tests;

public class PostgreSqlSagaStoreLimitTests
{
    [Theory]
    [InlineAutoData(true, true)]
    [InlineAutoData(true, false)]
    [InlineAutoData(false, true)]
    [InlineAutoData(false, false)]
    public void InsertCountsCharactersAndRejectsAnExtraSpaceBeforeOpeningTheDatabase(bool name, bool extraSpace, Scenario fixture)
    {
        this.Given(_ => fixture.GivenAnIdentityEndingInASupplementaryCharacter(name, extraSpace))
            .When(_ => fixture.WhenInsertingTheRecord())
            .Then(_ => fixture.ThenOnlyTheExactLimitReachesTheConnectionFactory(extraSpace))
            .BDDfy();
    }

    public sealed class Scenario
    {
        private readonly IOException _opened = new("Connection factory reached");
        private string _name = "checkout";
        private string _key = "order";
        private Exception? _failure;

        public void GivenAnIdentityEndingInASupplementaryCharacter(bool name, bool extraSpace)
        {
            var value = new string('x', name ? 199 : 249) + "\U0001F682" + (extraSpace ? " " : "");
            if (name)
            {
                _name = value;
            }
            else
            {
                _key = value;
            }
        }

        public async Task WhenInsertingTheRecord()
        {
            var store = new PostgreSqlSagaStateStore(new PostgreSqlSagaStoreOptions(), () => throw _opened);
            _failure = await Record.ExceptionAsync(() => store.InsertAsync(_name, _key, new SagaRecord("{}", null, null)));
        }

        public void ThenOnlyTheExactLimitReachesTheConnectionFactory(bool extraSpace)
        {
            if (extraSpace)
            {
                _failure.ShouldBeOfType<InvalidOperationException>().Message.ShouldNotContain(_key);
            }
            else
            {
                _failure.ShouldBeSameAs(_opened);
            }
        }
    }
}
