using System;
using System.Text.RegularExpressions;
using Azure.Core;

namespace Late4dTrain.Route66.Sagas.AzureTableStorage;

public class AzureTableSagaStoreOptions
{
    public bool EnsureCreated { get; set; }
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>HTTPS Table service endpoint for authentication with an application credential.</summary>
    public Uri? Endpoint { get; set; }

    /// <summary>Application-owned data credential. Supply it in code only, together with Endpoint.</summary>
    public TokenCredential? Credential { get; set; }

    // Letters and digits only, starting with a letter, 3 to 63 characters: Azure Table Storage's rules.
    public string TableName { get; set; } = "Route66Sagas";

    internal AzureTableSagaStoreOptions Snapshot(string path)
    {
        if (Endpoint is not null || Credential is not null)
        {
            if (!string.IsNullOrEmpty(ConnectionString))
                throw new InvalidOperationException($"{path}:ConnectionString cannot be combined with Endpoint or Credential.");
            if (Endpoint is null || !Endpoint.IsAbsoluteUri || Endpoint.Scheme != Uri.UriSchemeHttps ||
                Endpoint.HostNameType != UriHostNameType.Dns || !string.IsNullOrEmpty(Endpoint.UserInfo) ||
                Endpoint.AbsolutePath != "/" || Endpoint.Query.Length != 0 || Endpoint.Fragment.Length != 0)
                throw new InvalidOperationException($"{path}:Endpoint must be an HTTPS Table service URI without credentials, path, query or fragment.");
            if (Credential is null)
                throw new InvalidOperationException($"{path}:Credential is required for Endpoint.");
        }
        else if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            throw new InvalidOperationException($"{path}:ConnectionString is required.");
        }

        if (TableName is null || !Regex.IsMatch(TableName, @"\A[A-Za-z][A-Za-z0-9]{2,62}\z"))
        {
            throw new InvalidOperationException($"{path}:TableName requires 3 to 63 letters or digits, starting with a letter.");
        }

        return (AzureTableSagaStoreOptions)MemberwiseClone();
    }
}
