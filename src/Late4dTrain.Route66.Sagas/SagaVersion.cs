using System;
using System.Security.Cryptography;

namespace Late4dTrain.Route66.Sagas;

internal static class SagaVersion
{
    // Start each new saga at an independent point in the existing signed 64-bit column. Use 62 random bits,
    // leaving room below for legacy counters that started at 1 and above for subsequent increments.
    internal static long NewCounter()
    {
        const long range = 1L << 62;
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        RandomNumberGenerator.Fill(bytes);
        return (BitConverter.ToInt64(bytes) & (range - 1)) + range / 2;
    }
}
