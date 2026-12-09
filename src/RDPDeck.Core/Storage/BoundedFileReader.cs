using System.Text;

namespace RDPDeck.Core.Storage;

public sealed record BoundedReadResult(
    bool Success,
    byte[]? Bytes,
    bool ExceededLimit,
    bool FileNotFound,
    string? ErrorMessage)
{
    public static BoundedReadResult Ok(byte[] bytes) => new(true, bytes, false, false, null);
    public static BoundedReadResult NotFound(string error) => new(false, null, false, true, error);
    public static BoundedReadResult TooLarge(string error) => new(false, null, true, false, error);
    public static BoundedReadResult Failure(string error) => new(false, null, false, false, error);
}

/// <summary>
/// Reads files strictly from a single opened FileStream handle with a hard byte ceiling.
/// Eliminates FileInfo.Length-to-ReadAllBytes size TOCTOU races and prevents unbounded memory reads.
/// </summary>
public static class BoundedFileReader
{
    public static BoundedReadResult ReadAllBytes(string filePath, int maxBytes)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return BoundedReadResult.Failure("File path cannot be empty.");
        }

        if (maxBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        }

        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 8192,
                FileOptions.SequentialScan);

            if (stream.CanSeek && stream.Length > maxBytes)
            {
                return BoundedReadResult.TooLarge($"File exceeds maximum supported size ({FormatSize(maxBytes)}).");
            }

            using var memory = new MemoryStream(stream.CanSeek && stream.Length > 0 && stream.Length <= maxBytes
                ? (int)stream.Length
                : 4096);

            var buffer = new byte[8192];
            long totalRead = 0;

            while (true)
            {
                var remainingPlusOne = maxBytes - totalRead + 1;
                var toRead = (int)Math.Min(buffer.Length, remainingPlusOne);
                var read = stream.Read(buffer, 0, toRead);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > maxBytes)
                {
                    return BoundedReadResult.TooLarge($"File exceeds maximum supported size ({FormatSize(maxBytes)}).");
                }

                memory.Write(buffer, 0, read);
            }

            return BoundedReadResult.Ok(memory.ToArray());
        }
        catch (FileNotFoundException)
        {
            return BoundedReadResult.NotFound("The specified file does not exist.");
        }
        catch (DirectoryNotFoundException)
        {
            return BoundedReadResult.NotFound("The specified directory does not exist.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return BoundedReadResult.Failure($"Could not read file: {ex.Message}");
        }
    }

    public static (bool Success, string? Text, bool ExceededLimit, bool FileNotFound, string? ErrorMessage) ReadAllUtf8Text(
        string filePath,
        int maxBytes)
    {
        var read = ReadAllBytes(filePath, maxBytes);
        if (!read.Success || read.Bytes is null)
        {
            return (false, null, read.ExceededLimit, read.FileNotFound, read.ErrorMessage);
        }

        try
        {
            // Strip UTF-8 BOM if present, decode strictly
            var bytes = read.Bytes;
            var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes, offset, bytes.Length - offset);
            return (true, text, false, false, null);
        }
        catch (DecoderFallbackException)
        {
            return (false, null, false, false, "File contains invalid UTF-8 byte sequences.");
        }
    }

    private static string FormatSize(int bytes)
    {
        if (bytes >= 1024 * 1024 && bytes % (1024 * 1024) == 0)
        {
            return $"{bytes / (1024 * 1024)} MB";
        }

        if (bytes >= 1024 && bytes % 1024 == 0)
        {
            return $"{bytes / 1024} KB";
        }

        return $"{bytes} bytes";
    }
}
