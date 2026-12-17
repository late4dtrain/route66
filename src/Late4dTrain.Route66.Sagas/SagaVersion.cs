using System;
using System.Security.Cryptography;

namespace Late4dTrain.Route66.Sagas;

/// <summary>Version generation for saga providers that use a signed 64-bit counter.</summary>
public static class SagaVersion
{
    // Use 62 random bits for each new instance and leave room for subsequent increments.
    /// <summary>Initial value for a new record, including when a previously deleted key is reused.</summary>
    public static long NewCounter()
    {
        const long range = 1L << 62;
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        RandomNumberGenerator.Fill(bytes);
        return (BitConverter.ToInt64(bytes) & (range - 1)) + 1;
    }
}
