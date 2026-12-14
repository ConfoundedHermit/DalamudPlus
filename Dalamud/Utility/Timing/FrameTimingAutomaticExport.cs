using System;
using System.IO;

using FilePath = System.IO.Path;

namespace Dalamud.Utility.Timing;

/// <summary>One timed capture's local export request and eventual result. Never part of the file header.</summary>
/// <param name="CaptureId">The recorder identity assigned when arming.</param>
/// <param name="Path">The absolute destination resolved before arming.</param>
/// <param name="Error">The failure message, if any.</param>
/// <param name="IsCompleted">Whether the request has succeeded or failed.</param>
internal sealed record FrameTimingAutomaticExport(long CaptureId, string Path, string? Error = null, bool IsCompleted = false)
{
    private const int MaximumPathLength = 4096;
    private const int MaximumErrorLength = 1024;

    /// <summary>Checks the destination on the start worker without creating or reserving the final file.</summary>
    /// <param name="destination">The path supplied by the operator.</param>
    /// <returns>The absolute path to bind to this run.</returns>
    internal static string ResolveDestination(string destination)
    {
        if (string.IsNullOrWhiteSpace(destination) || destination.Length > MaximumPathLength)
            throw new ArgumentException("Choose a file path of at most 4096 characters.");

        var path = FilePath.GetFullPath(destination);
        var name = FilePath.GetFileName(path);
        if (path.Length > MaximumPathLength || name.Length is 0 or > 255 || name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny(FilePath.GetInvalidFileNameChars()) >= 0 || IsDeviceName(name))
            throw new ArgumentException("Choose a valid capture file name.");

        if (FilePath.Exists(path))
            throw new IOException("The destination already exists. Choose a new file name.");

        var directory = FilePath.GetDirectoryName(path);
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException("Choose an existing directory for the capture.");

        // Exercise the writer's sibling-file permissions. The final move must still reject a later collision.
        var temporary = FilePath.Combine(directory, $".frametime-{Guid.NewGuid():N}.tmp");
        using var probe = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        return path;
    }

    /// <summary>Bounds the diagnostic retained for the monitor.</summary>
    /// <param name="exception">The setup or export failure.</param>
    /// <returns>A single bounded error for this run.</returns>
    internal static string DescribeFailure(Exception exception)
    {
        var message = $"Automatic capture export failed. {exception.Message}";
        return message.Length <= MaximumErrorLength ? message : message[..(MaximumErrorLength - 1)] + "…";
    }

    private static bool IsDeviceName(string name)
    {
        var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
               (stem.Length == 4 && stem[..3] is "COM" or "LPT" && stem[3] is >= '1' and <= '9' or '¹' or '²' or '³');
    }
}
