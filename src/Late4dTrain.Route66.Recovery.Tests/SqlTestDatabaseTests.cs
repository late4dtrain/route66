using System.Globalization;
using Late4dTrain.Route66.Testing;
using Microsoft.Data.SqlClient;
using Shouldly;

namespace Late4dTrain.Route66.Recovery.Tests;

public class SqlTestDatabaseTests
{
    private const string Server = "route66-sql-manual-a687a097b387d0443141.database.windows.net";
    private const string Resource = "https://database.windows.net/";
    private DateTimeOffset _now = DateTimeOffset.FromUnixTimeSeconds(2_000_000_000);
    private readonly Dictionary<string, string> _values = new()
    {
        ["ROUTE66_LIVE_SQL_SERVER"] = Server,
        ["ROUTE66_LIVE_SQL_DATABASE"] = "route66_tests",
        ["ROUTE66_LIVE_SQL_PRINCIPAL"] = Guid.NewGuid().ToString(),
        ["ROUTE66_LIVE_SQL_TENANT_ID"] = Guid.NewGuid().ToString(),
        ["ROUTE66_LIVE_SQL_CLIENT_ID"] = Guid.NewGuid().ToString(),
        ["ROUTE66_LIVE_SQL_TOKEN"] = "simulation",
        ["ROUTE66_LIVE_SQL_EXPIRES"] = "2000003600"
    };

    private SqlTestDatabase Read() => SqlTestDatabase.Read(k => _values.GetValueOrDefault(k), () => _now)!;

    [Theory]
    [InlineData("route66-sql-v1-0-0-c29686dc4034663581c3.database.windows.net")]
    [InlineData("route66-sql-v0-0-1-pre-1-2387bd7c7a12d3a0aba7.database.windows.net")]
    [InlineData("route66-sql-v1-2-3-a-b-long-pr-4f9d2ad2339ea0bbd719.database.windows.net")]
    public void ReleaseScopedHostsAreUsedExactly(string host)
    {
        _values["ROUTE66_LIVE_SQL_SERVER"] = host;
        using var connection = Read().CreateConnection();
        connection.DataSource.ShouldBe($"tcp:{host},1433");
    }

    [Fact]
    public async Task APoolSharesTheCallbackAndCanReceiveANewTokenForTheSameIdentity()
    {
        var profile = Read();
        using var before = profile.CreateConnection();
        var settings = new SqlConnectionStringBuilder(before.ConnectionString);
        settings.DataSource.ShouldBe($"tcp:{Server},1433");
        settings.InitialCatalog.ShouldBe("route66_tests");
        settings.Encrypt.ShouldBe(SqlConnectionEncryptOption.Mandatory);
        settings.TrustServerCertificate.ShouldBeFalse();
        settings.IntegratedSecurity.ShouldBeFalse();
        settings.Password.ShouldBeEmpty();
        before.AccessToken.ShouldBeNull();
        before.AccessTokenCallback.ShouldNotBeNull();
        (await profile.AcquireAsync(Resource, default)).AccessToken.ShouldBe("simulation");

        _now = _now.AddHours(1);
        Assert.Throws<InvalidOperationException>(() => profile.CreateConnection());
        _values["ROUTE66_LIVE_SQL_TOKEN"] = "renewed";
        _values["ROUTE66_LIVE_SQL_EXPIRES"] = _now.AddMinutes(30).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        using var after = profile.CreateConnection();
        after.AccessTokenCallback.ShouldBeSameAs(before.AccessTokenCallback);
        var renewed = await profile.AcquireAsync(Resource, default);
        renewed.AccessToken.ShouldBe("renewed");
        renewed.ExpiresOn.ShouldBe(_now.AddMinutes(30));
        await Assert.ThrowsAsync<InvalidOperationException>(() => profile.AcquireAsync("https://storage.azure.com/", default));
        await Assert.ThrowsAsync<OperationCanceledException>(() => profile.AcquireAsync(Resource, new CancellationToken(true)));
    }

    [Theory]
    [InlineData("SERVER")]
    [InlineData("DATABASE")]
    [InlineData("TENANT_ID")]
    [InlineData("CLIENT_ID")]
    [InlineData("PRINCIPAL")]
    [InlineData("TOKEN")]
    [InlineData("EXPIRES")]
    public void AnyPartialLiveHandoffBlocksTheLocalTarget(string field)
    {
        var key = "ROUTE66_LIVE_SQL_" + field;
        var value = _values[key];
        _values.Clear();
        _values[SqlTestDatabase.Variable] = "local";
        _values[key] = value;
        Assert.Throws<InvalidOperationException>(() => Read());
    }

    [Theory]
    [InlineData("SERVER", "localhost")]
    [InlineData("SERVER", Server + ".invalid")]
    [InlineData("SERVER", "route66-sql-v1-2-3-a-b-long-pre-4f9d2ad2339ea0bbd719.database.windows.net")]
    [InlineData("SERVER", "route66-sql-v1-02-3-4f9d2ad2339ea0bbd719.database.windows.net")]
    [InlineData("SERVER", "route66-sql-v1-2-65535-4f9d2ad2339ea0bbd719.database.windows.net")]
    [InlineData("SERVER", "route66-sql-v1-2-3-RC-4f9d2ad2339ea0bbd719.database.windows.net")]
    [InlineData("DATABASE", "master")]
    [InlineData("DATABASE", "route66_tests;TrustServerCertificate=true")]
    [InlineData("EXPIRES", "2000000060")]
    [InlineData("PRINCIPAL", "")]
    [InlineData("TOKEN", "")]
    public void InvalidLiveSettingsCannotFallBackToLocal(string field, string invalid)
    {
        _values["ROUTE66_LIVE_SQL_" + field] = invalid;
        Assert.Throws<InvalidOperationException>(() => Read());
    }

    [Theory]
    [InlineData("SERVER")]
    [InlineData("TENANT_ID")]
    [InlineData("CLIENT_ID")]
    [InlineData("PRINCIPAL")]
    public async Task RenewalCannotChangeTheTargetOrIdentity(string field)
    {
        var profile = Read();
        _values["ROUTE66_LIVE_SQL_" + field] = field == "SERVER" ? Server.Replace('0', 'a') : Guid.NewGuid().ToString();
        await Assert.ThrowsAsync<InvalidOperationException>(() => profile.AcquireAsync(Resource, default));
    }

    [Fact]
    public void MixedTargetsAreRejectedAndAnAbsentTargetDoesNotEnableIntegrationTests()
    {
        _values[SqlTestDatabase.Variable] = "local";
        Assert.Throws<InvalidOperationException>(() => Read());
        _values.Clear();
        Read().ShouldBeNull();
    }
}
