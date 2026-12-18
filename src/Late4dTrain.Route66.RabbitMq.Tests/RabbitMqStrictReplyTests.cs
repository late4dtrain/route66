using AutoFixture.Xunit2;
using Late4dTrain.Route66.RabbitMq.Tests.Fixtures;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Querying;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Late4dTrain.Route66.RabbitMq.Tests;

public class RabbitMqStrictReplyTests
{
    [Theory]
    [InlineData("StrictReplies", "true")]
    [InlineData("StrictReplies:DenyAll", "false")]
    [InlineData("StrictReplies:DenyAll", "unknown")]
    [InlineData("StrictReplies:Queues", "not-a-list")]
    [InlineData("StrictReplies:Queues:0", " ")]
    [InlineData("StrictReplies:Queues:1", "sparse")]
    [InlineData("StrictReplies:Queues:0:Item", "nested")]
    [InlineData("StrictReplies:Queues:0", "amq.rabbitmq.reply-to.token")]
    [InlineData("StrictReplies:Unrecognised", "true")]
    public void InvalidConfigurationFailsAtRegistration(string key, string value)
    {
        var section = Settings((key, value));
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddRoute66(routes => routes.UseRabbitMq(section)));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("other-policy")]
    [InlineData("deny-with-list")]
    [InlineData("duplicate")]
    [InlineData("overlong")]
    [InlineData("invalid-text")]
    [InlineData("control")]
    [InlineData("padded")]
    public void ContradictoryOrInvalidFluentPoliciesFailAtRegistration(string mode)
    {
        var queues = mode switch
        {
            "empty" => Array.Empty<string>(),
            "duplicate" => ["queue", "queue"],
            "overlong" => [new string('é', 128)],
            "invalid-text" => ["private\ud800"],
            "padded" => [" private "],
            "control" => ["private\n"],
            _ => ["private"]
        };
        var failure = Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddRoute66(routes => routes.UseRabbitMq(RabbitMqReceiveFixture.ReceiverSettings, options =>
            {
                if (mode == "other-policy") options.Replies = new QueryReplyPolicy((_, _) => true);
                options.StrictReplies = new() { Queues = queues, DenyAll = mode == "deny-with-list" };
            })));
        failure.Message.ShouldNotContain("private");
    }

    [Theory]
    [InlineAutoData(true)]
    [InlineAutoData(false)]
    public void ConfigurationProducesAnImmutablePolicy(bool deny, Guid id)
    {
        var section = deny ? Settings(("StrictReplies:DenyAll", "true"))
            : Settings(("StrictReplies:Queues:0", "answers"), ("StrictReplies:DirectReplyTo", "true"));
        Route66RabbitMqOptions registration = null!;
        new ServiceCollection().AddRoute66(routes => routes.UseRabbitMq(section, options => registration = options));
        var policy = registration.Snapshot().Replies.ShouldNotBeNull();
        var session = (string?)null;
        registration.StrictReplies!.Queues = ["other"];
        policy.Allows("answers", session).ShouldBe(!deny);
        policy.Allows("Answers", session).ShouldBeFalse();
        policy.Allows("other", session).ShouldBeFalse();
        policy.Allows("amq.rabbitmq.reply-to." + id, session).ShouldBe(!deny);
        policy.Allows("amq.rabbitmq.reply-to.", session).ShouldBeFalse();
        policy.Allows("amq.rabbitmq.reply-to." + new string('x', 240), session).ShouldBeFalse();
    }

    [Theory]
    [AutoData]
    public void ACallbackCannotSilentlyDisableTheConfiguredPolicy(Guid id)
    {
        var section = Settings(("StrictReplies:Queues:0", id.ToString()));
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddRoute66(routes =>
            routes.UseRabbitMq(section, options => options.StrictReplies = null)));
    }

    [Theory]
    [InlineData("deny-all")]
    [InlineData("replace")]
    [InlineData("edit-in-place")]
    [InlineData("direct")]
    public void ACallbackCannotWidenConfiguredReplyPermissions(string mode)
    {
        var section = mode == "deny-all" ? Settings(("StrictReplies:DenyAll", "true"))
            : Settings(("StrictReplies:Queues:0", "answers"));
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddRoute66(routes =>
            routes.UseRabbitMq(section, options =>
            {
                if (mode == "edit-in-place") options.StrictReplies!.Queues[0] = "private";
                else if (mode == "direct") options.StrictReplies!.DirectReplyTo = true;
                else options.StrictReplies = new() { Queues = ["private"] };
            })));
        error.Message.ShouldNotContain("private");
    }

    [Theory]
    [InlineAutoData(false)]
    [InlineAutoData(true)]
    public void ACallbackCanNarrowConfiguredReplyPermissions(bool deny, Guid id)
    {
        var section = Settings(("StrictReplies:Queues:0", "answers"), ("StrictReplies:Queues:1", id.ToString()));
        new ServiceCollection().AddRoute66(routes => routes.UseRabbitMq(section, options =>
        {
            options.StrictReplies = deny ? new() { DenyAll = true } : new()
            {
                Queues = ["answers"],
                MapFailure = _ => new QueryFailure("public", "Unavailable.")
            };
        }));
    }

    [Theory]
    [AutoData]
    public void AConfigurationAllowlistCannotAlsoDenyAll(Guid id)
    {
        var section = Settings(("StrictReplies:DenyAll", "true"), ("StrictReplies:Queues:0", id.ToString()));
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddRoute66(routes => routes.UseRabbitMq(section)));
    }

    private static IConfiguration Settings(params (string Key, string Value)[] entries)
    {
        var values = new Dictionary<string, string?> { ["ConnectionString"] = RabbitMqReceiveFixture.ReceiverSettings };
        foreach (var entry in entries) values.Add(entry.Key, entry.Value);
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
