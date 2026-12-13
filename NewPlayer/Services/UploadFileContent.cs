using System.Buffers;
using System.Net;

namespace NewPlayer.Services;

internal sealed class UploadFileContent(string path, long length, IProgress<(long Sent, long Total)> progress) : HttpContent
{
    protected override bool TryComputeLength(out long size)
    {
        size = length;
        return true;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length != length) throw new IOException("文件大小已改变，请重新上传。");
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long sent = 0, last = 0;
            int count;
            while ((count = await file.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
            {
                await stream.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                sent += count;
                if (sent == length || Environment.TickCount64 - last >= 125)
                {
                    last = Environment.TickCount64;
                    progress.Report((sent, length));
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
