using System.Buffers.Binary;

namespace AutoTrainer.Api.Workers;

// The producer (cv2.imwrite) writes straight to the final file name, so the file's existence says nothing about
// whether it is finished. Its structure does: a PNG is a signature followed by length-prefixed chunks and always
// ends with IEND, which is written last. The file is complete exactly when the chunk lengths walk from the
// signature to an IEND ending at end of file. Only chunk headers are read, never the image data.
internal static class PngCompleteness
{
    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    // Length 0, type "IEND", and its CRC, which never varies because it covers only the type.
    private static ReadOnlySpan<byte> EndChunk => [0, 0, 0, 0, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82];

    private const int ChunkOverhead = 12;

    public static bool IsComplete(string path)
    {
        try
        {
            // Unbuffered: every read is a short hop between chunk headers, and a buffer would read data to discard.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);

            // One length for the whole walk. Anything within it is already written, because the producer only
            // appends, so a file still growing can only fail the walk, never pass it early.
            var length = stream.Length;
            if (length < Signature.Length + EndChunk.Length) { return false; }

            Span<byte> buffer = stackalloc byte[ChunkOverhead];
            stream.ReadExactly(buffer[..Signature.Length]);
            if (!buffer[..Signature.Length].SequenceEqual(Signature)) { return false; }

            long position = Signature.Length;
            while (true)
            {
                if (position + ChunkOverhead > length) { return false; }

                stream.Position = position;
                stream.ReadExactly(buffer[..8]);

                if (buffer[4..8].SequenceEqual(EndChunk[4..8]))
                {
                    if (position + ChunkOverhead != length) { return false; }

                    stream.ReadExactly(buffer[8..]);
                    return buffer.SequenceEqual(EndChunk);
                }

                // The spec caps a chunk at 2^31-1 bytes; anything larger is corrupt, not in progress.
                var dataLength = BinaryPrimitives.ReadUInt32BigEndian(buffer);
                if (dataLength > int.MaxValue) { return false; }

                position += ChunkOverhead + dataLength;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Deleted by the daily cleanup, or briefly unreadable: not complete as far as anyone here can tell.
            return false;
        }
    }
}
