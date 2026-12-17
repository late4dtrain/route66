using System;
using System.Globalization;

namespace Late4dTrain.Route66.Sagas;

/// <summary>A single key convention for every lifecycle mapping of a saga. Changing it requires migrating existing keys.</summary>
public sealed class SagaKeyFormat
{
    private readonly Func<object, string> _format;

    private SagaKeyFormat(Func<object, string> format) => _format = format;

    /// <summary>Original invariant text format. The default date formats omit fractions of a second.</summary>
    public static SagaKeyFormat Legacy { get; } = new(value => value switch
    {
        string text => text,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    });

    /// <summary>Only UTC DateTime keys. Preserves all seven fractional digits without using the host time zone.</summary>
    public static SagaKeyFormat UtcDateTime { get; } = new(value =>
        value is DateTime { Kind: DateTimeKind.Utc } utc
            ? "utc1:" + utc.ToString("O", CultureInfo.InvariantCulture)
            : throw new InvalidOperationException("The saga key must be a UTC DateTime."));

    /// <summary>Only DateTimeOffset keys. Two offsets representing the same instant identify the same saga.</summary>
    public static SagaKeyFormat DateTimeOffsetInstant { get; } = new(value =>
        value is DateTimeOffset instant
            ? "instant1:" + instant.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
            : throw new InvalidOperationException("The saga key must be a DateTimeOffset."));

    /// <summary>Compute the exact text used by the store, including when preparing an offline key migration.</summary>
    public string Format(object value) => _format(value ?? throw new ArgumentNullException(nameof(value)));
}
