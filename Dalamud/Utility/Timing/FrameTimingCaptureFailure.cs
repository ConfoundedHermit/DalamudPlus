using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Dalamud.Utility.Timing;

/// <summary>Reports capture file errors without retaining paths, input values or exception text.</summary>
internal static class FrameTimingCaptureFailure
{
    /// <summary>Windows ERROR_FILE_EXISTS, also used when preflight detects an existing destination.</summary>
    internal const int FileExists = unchecked((int)0x80070050);

    private const int AlreadyExists = unchecked((int)0x800700B7);

    /// <summary>Returns a bounded reason and corrective action suitable for the monitor and log.</summary>
    /// <param name="exception">The failure to classify by type or numeric code only.</param>
    /// <returns>A fixed description with no details from the input or exception chain.</returns>
    internal static string Describe(Exception exception) => exception switch
    {
        FrameTimingSourceChangedException => "The capture has changed. Inspect it again before exporting.",
        FileNotFoundException => "File not found. Check the selected file and try again.",
        DirectoryNotFoundException => "Folder not found. Choose an existing folder.",
        UnauthorizedAccessException => "Access denied. Check file and folder permissions.",
        IOException { HResult: FileExists or AlreadyExists } => "The destination already exists. Choose a new file name.",
        InvalidDataException or EndOfStreamException or DecoderFallbackException or JsonException or FormatException or OverflowException
            => "Invalid or unsupported capture data. Check the file format and size or record again.",
        ArgumentException or PathTooLongException or NotSupportedException => "Invalid path. Choose a valid file name and folder.",
        IOException => "File access failed. Check available space and whether the file is in use.",
        OperationCanceledException => "Operation canceled. Try again when ready.",
        OutOfMemoryException => "Insufficient memory. Try a shorter capture.",
        _ => "Check the capture and try again.",
    };
}

/// <summary>The selected capture no longer matches the bytes validated by Inspect.</summary>
internal sealed class FrameTimingSourceChangedException : IOException
{
}
