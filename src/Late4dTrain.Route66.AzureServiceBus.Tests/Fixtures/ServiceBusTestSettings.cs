using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using Late4dTrain.Route66.DependencyInjection;
using Late4dTrain.Route66.Testing;

namespace Late4dTrain.Route66.AzureServiceBus.Tests.Fixtures;

// A live namespace belongs to exactly one run. Its setup and delivery processes share the entity names,
// but each receives exactly one data-plane credential. The emulator continues to use random names.
internal sealed class ServiceBusTestSettings
{
    private const string Prefix = "ROUTE66_LIVE_BUS";
    private const string SetupPrefix = Prefix + "_ADMIN";
    private readonly string? _local;
    private readonly string? _namespace;
    private readonly LiveAzureCredential? _credential;

    public bool IsLocal => _local is not null;
    public bool IsSetup { get; }

    public static bool Configured(Func<string, string?> read) =>
        !string.IsNullOrWhiteSpace(read(ServiceBusNamespaceTheoryAttribute.ConnectionStringVariable)) ||
        HasProfile(Prefix, read) || HasProfile(SetupPrefix, read);

    private static bool HasProfile(string prefix, Func<string, string?> read) =>
        read(prefix + "_NAMESPACE") is not null || LiveAccessToken.Configured(prefix, read);

    public ServiceBusTestSettings(Func<string, string?>? read = null)
    {
        read ??= Environment.GetEnvironmentVariable;
        _local = read(ServiceBusNamespaceTheoryAttribute.ConnectionStringVariable);
        IsSetup = HasProfile(SetupPrefix, read);
        var runtime = HasProfile(Prefix, read);
        if (!IsSetup && !runtime && !string.IsNullOrWhiteSpace(_local)) return;
        var prefix = IsSetup ? SetupPrefix : Prefix;
        _namespace = read(prefix + "_NAMESPACE");
        if (_local is not null || IsSetup == runtime || _namespace is null ||
            !LiveTestHost.Matches(_namespace, "route66-sb-", ".servicebus.windows.net"))
            throw new InvalidOperationException("A single live namespace and a single purpose-specific identity are required.");

        _credential = new LiveAzureCredential(LiveAccessToken.Read(prefix, read),
            "https://servicebus.azure.net/.default");
    }

    public string Entity(string purpose) => IsLocal ? $"route66-tests-{Guid.NewGuid():N}" : "route66-" + purpose;

    public void Register(Route66Builder routes, Action<Route66AzureServiceBusOptions> configure, bool create = false)
    {
        if (IsLocal)
        {
            var registration = routes.UseAzureServiceBus(_local!, configure);
            if (create) registration.EnsureCreated();
        }
        else if (IsSetup)
        {
            if (!create) throw new InvalidOperationException("No delivery registration in the entity setup process.");
            routes.UseAzureServiceBus(_namespace!, _ => throw new InvalidOperationException("No delivery credential in setup."),
                configure).EnsureCreated(_credential!);
        }
        else
        {
            routes.UseAzureServiceBus(_namespace!, _credential!, configure);
        }
    }

    public ServiceBusClient Client() => IsLocal
        ? new ServiceBusClient(_local)
        : IsSetup ? throw new InvalidOperationException("No delivery credential in setup.")
        : new ServiceBusClient(_namespace, _credential);

    public ServiceBusAdministrationClient Administration() => IsLocal
        ? new ServiceBusAdministrationClient(_local)
        : IsSetup ? new ServiceBusAdministrationClient(_namespace, _credential)
        : throw new InvalidOperationException("No entity management credential in delivery.");

    public async Task<ServiceBusAdministrationClient> ReadySetupClientAsync()
    {
        if (!IsSetup) throw new InvalidOperationException("Expected the live entity setup identity.");
        var admin = Administration();
        await WaitForNamespaceAsync(_credential!, admin);
        return admin;
    }

    // A new namespace can have no queues. Check the namespace before creating the first one.
    internal static Task WaitForNamespaceAsync(LiveAzureCredential credential, ServiceBusAdministrationClient admin) =>
        credential.WaitForReadAccessAsync(ct => admin.GetNamespacePropertiesAsync(ct));

    public async Task VerifyAdministrationDeniedAsync(Guid id)
    {
        if (IsLocal || IsSetup) throw new InvalidOperationException("Expected a delivery-only managed identity.");
        var client = new ServiceBusAdministrationClient(_namespace, _credential);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.CreateQueueAsync($"denied-{id:N}"));
    }
}
