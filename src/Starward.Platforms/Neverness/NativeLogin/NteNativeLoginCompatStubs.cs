using System.Text.Json;

namespace Nte.Login;

internal enum NteHostRegion
{
    CN,
    Bilibili,
    Global,
    Taiwan,
}

// Minimal stubs for unused overseas/Global code paths referenced by shared CN SDK files.
internal sealed class NteGlobalIdentity { }

internal sealed class NteGlobalSdkQuery
{
    internal static bool TryCreate(uint command, nint data, out NteGlobalSdkQuery query)
    {
        query = null!;
        return false;
    }
}

internal static class NteGlobalLoginPacket
{
    internal static byte[][] EncodeSequence(NteGlobalIdentity identity, int processId)
        => throw new NotSupportedException("Global login packet encoding is not enabled.");
}

internal static class NteGlobalPacket
{
    internal static byte[] EncodeQuery(NteGlobalSdkQuery request, JsonElement response, int processId)
        => throw new NotSupportedException("Global query packet encoding is not enabled.");
}
