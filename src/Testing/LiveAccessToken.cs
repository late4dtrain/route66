using System.Globalization;
using System.Text.RegularExpressions;

namespace Late4dTrain.Route66.Testing;

// The launcher checks the exact release and hash. Both linked clients also restrict the host
// before presenting a token. The readable label is at most 18 characters, including the version.
internal static class LiveTestHost
{
    public static bool Matches(string host, string prefix, string domain)
    {
        var length = host.Length - prefix.Length - domain.Length;
        if (length is < 27 or > 39 || !host.StartsWith(prefix, StringComparison.Ordinal) ||
            !host.EndsWith(domain, StringComparison.Ordinal))
            return false;

        var name = host.Substring(prefix.Length, length);
        if (!Regex.IsMatch(name, @"\A(?:manual|v[0-9]+-[0-9]+-[0-9]+(?:-[0-9a-z]+)*)-[0-9a-f]{20}\z"))
            return false;
        return name.StartsWith("manual-", StringComparison.Ordinal) || name[1..].Split('-').Take(3).All(part =>
            (part.Length == 1 || part[0] != '0') &&
            ushort.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n < ushort.MaxValue);
    }
}

// The trusted launcher binds each opaque data token to its recipient, audience, identities and expiry.
// No refresh credential or token issuer is available in the candidate process.
internal sealed class LiveAccessToken
{
    private readonly string _value;
    private readonly DateTimeOffset _expiresOn;
    private readonly Func<DateTimeOffset> _clock;

    public Guid Principal { get; }
    public Guid ClientId { get; }
    public Guid TenantId { get; }

    public string Value
    {
        get
        {
            RequireCurrent();
            return _value;
        }
    }

    public DateTimeOffset ExpiresOn
    {
        get
        {
            RequireCurrent();
            return _expiresOn;
        }
    }

    public static LiveAccessToken Read(string prefix, Func<string, string?>? read = null,
        Func<DateTimeOffset>? clock = null) =>
        new(prefix, read ?? Environment.GetEnvironmentVariable, clock ?? (() => DateTimeOffset.UtcNow));

    public static bool Configured(string prefix, Func<string, string?> read) =>
        read(prefix + "_TOKEN") is not null || read(prefix + "_PRINCIPAL") is not null ||
        read(prefix + "_CLIENT_ID") is not null || read(prefix + "_TENANT_ID") is not null ||
        read(prefix + "_EXPIRES") is not null;

    private LiveAccessToken(string prefix, Func<string, string?> read, Func<DateTimeOffset> clock)
    {
        static InvalidOperationException Invalid() => new("Invalid or incomplete live identity settings.");
        Guid Id(string suffix) => Guid.TryParseExact(read(prefix + suffix), "D", out var id) && id != Guid.Empty
            ? id : throw Invalid();

        Principal = Id("_PRINCIPAL");
        TenantId = Id("_TENANT_ID");
        ClientId = Id("_CLIENT_ID");
        _clock = clock;
        _value = read(prefix + "_TOKEN") ?? throw Invalid();
        if (_value.Length is 0 or > 32768 || _value.Any(c => c is < '!' or > '~') ||
            !long.TryParse(read(prefix + "_EXPIRES"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            throw Invalid();

        _expiresOn = DateTimeOffset.FromUnixTimeSeconds(seconds);
        RequireCurrent();
    }

    private void RequireCurrent()
    {
        if (_expiresOn - _clock() <= TimeSpan.FromMinutes(1))
            throw new InvalidOperationException("Live data token renewal required.");
    }
}
