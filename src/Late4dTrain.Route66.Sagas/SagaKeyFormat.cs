using System;
using System.Globalization;

namespace Late4dTrain.Route66.Sagas;

/// <summary>A single key convention for every lifecycle mapping of a saga.</summary>
public sealed class SagaKeyFormat
{
    private readonly Func<object, string> _format;

    private SagaKeyFormat(Func<object, string> format) => _format = format;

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

    /// <summary>Use precise timestamp keys, preserve strings and format other business identifiers invariantly.</summary>
    public static SagaKeyFormat Default { get; } = new(value => value switch
    {
        DateTime => UtcDateTime.Format(value),
        DateTimeOffset => DateTimeOffsetInstant.Format(value),
        string text => text,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    });

    /// <summary>Compute the exact text used by the store for this key.</summary>
    public string Format(object value) => _format(value ?? throw new ArgumentNullException(nameof(value)));
}
