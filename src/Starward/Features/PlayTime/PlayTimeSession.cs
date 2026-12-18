using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace Starward.Features.PlayTime;

internal static class PlayTimeSession
{
    internal const string MappingVariable = "STARWARD_PLAYTIME_MAPPING";

    public static MemoryMappedFile? OpenInherited()
    {
        string? name = Environment.GetEnvironmentVariable(MappingVariable);
        if (string.IsNullOrEmpty(name)) return null;
        Environment.SetEnvironmentVariable(MappingVariable, null);
        MemoryMappedFile? mapping = null;
        try
        {
            mapping = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
            if (EventWaitHandle.TryOpenExisting(name + ".ready", out var ready))
            {
                using (ready) ready.Set();
            }
            return mapping;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or WaitHandleCannotBeOpenedException)
        {
            // A short-lived game can exit before the recorder finishes starting.
            mapping?.Dispose();
            return null;
        }
    }
}
