// SPDX-License-Identifier: MPL-2.0
#nullable enable
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;

namespace PCLLF.WorldPreview.Core.Worker;

/// <summary>One offline JVM per dimension. A single receiver drains complete frames even when a pan cancels a batch.</summary>
internal sealed class WorldGenSession : IAsyncDisposable
{
    const int Magic = 0x50434c57, Protocol = 1;
    internal readonly record struct ChunkReply(ChunkKey Key, byte[] Compressed);
    sealed class Batch(int id)
    {
        internal readonly int Id = id;
        internal readonly Channel<ChunkReply> Replies = Channel.CreateUnbounded<ChunkReply>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false, AllowSynchronousContinuations = false });
    }
    readonly Process process;
    readonly IDisposable job;
    readonly DirectoryInfo scratch;
    readonly Stream input, output;
    readonly Lock writer = new();
    readonly Task receiver;
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    volatile Batch? current;
    int nextBatch, closing;
    public WorldDimension Dimension { get; }
    public int Pid => process.Id;
    public bool Exited => Volatile.Read(ref closing) != 0 || receiver.IsCompleted || process.HasExited;

    public WorldGenSession(WorldGenRuntime runtime, WorldDimension dimension, Func<Process, IDisposable> attach, CancellationToken ct)
    {
        Dimension = dimension;
        scratch = Directory.CreateTempSubdirectory("PCLLF-world-");
        process = new Process();
        IDisposable? bound = null;
        bool started = false;
        try
        {
            runtime.StagePacks(scratch.FullName, ct);
            process.StartInfo = runtime.StartInfo(scratch.FullName);
            ct.ThrowIfCancellationRequested();
            started = process.Start();
            if (!started) throw new IOException("无法启动地图生成进程。");
            // The worker blocks on INIT until it belongs to the kill-on-close job.
            bound = job = attach(process);
            input = process.StandardInput.BaseStream;
            output = process.StandardOutput.BaseStream;
            _ = DrainAsync(process.StandardError.BaseStream);
            byte[] label = Encoding.ASCII.GetBytes(runtime.VersionId);
            byte[] init = new byte[23 + label.Length];
            Write(init, 0, Magic); Write(init, 4, Protocol); init[8] = 1;
            BinaryPrimitives.WriteInt64BigEndian(init.AsSpan(9), runtime.Seed);
            Write(init, 17, (int)dimension);
            BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(21), (ushort)label.Length);
            label.CopyTo(init, 23);
            Send(init);
            receiver = Task.Run(Receive);
        }
        catch
        {
            bound?.Dispose();
            if (started) TryKill();
            process.Dispose();
            Clean();
            throw;
        }
    }
    static void Write(Span<byte> data, int offset, int value) => BinaryPrimitives.WriteInt32BigEndian(data[offset..], value);
    static int Read(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32BigEndian(data[offset..]);
    static async Task DrainAsync(Stream stream)
    {
        try { await stream.CopyToAsync(Stream.Null).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }
    void Send(ReadOnlySpan<byte> data)
    {
        lock (writer)
        {
            input.Write(data);
            input.Flush();
        }
    }
    async Task Receive()
    {
        var buffer = new byte[18];
        try
        {
            await output.ReadExactlyAsync(buffer).ConfigureAwait(false);
            if (Read(buffer, 0) != Magic || Read(buffer, 4) != Protocol || buffer[8] != 17 || buffer[17] != 2 ||
                Read(buffer, 9) > Read(buffer, 13)) throw new InvalidDataException();
            ready.TrySetResult();
            while (true)
            {
                await output.ReadExactlyAsync(buffer.AsMemory(0, 5)).ConfigureAwait(false);
                int id = Read(buffer, 1);
                var batch = current;
                if (buffer[0] == 19)
                {
                    if (batch?.Id == id) batch.Replies.Writer.TryComplete();
                    continue;
                }
                if (buffer[0] != 18) throw new InvalidDataException();
                await output.ReadExactlyAsync(buffer.AsMemory(0, 13)).ConfigureAwait(false);
                var key = new ChunkKey(Dimension, Read(buffer, 0), Read(buffer, 4));
                int size = Read(buffer, 9);
                if (size < 0 || size > AnvilRegionReader.Limit || buffer[8] > 1 || (size == 0) != (buffer[8] == 0)) throw new InvalidDataException();
                var payload = new byte[size];
                await output.ReadExactlyAsync(payload).ConfigureAwait(false);
                if (batch?.Id == id) batch.Replies.Writer.TryWrite(new(key, payload));
            }
        }
        catch (Exception ex)
        {
            var failure = new IOException("生成进程已退出，此版本将使用估算地形。", ex);
            ready.TrySetException(failure);
            current?.Replies.Writer.TryComplete(failure);
        }
    }

    public async IAsyncEnumerable<ChunkReply> Generate(IReadOnlyList<ChunkKey> keys,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(95), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var batch = new Batch(Interlocked.Increment(ref nextBatch));
        var request = new byte[9 + keys.Count * 8];
        request[0] = 2;
        Write(request, 1, batch.Id); Write(request, 5, keys.Count);
        for (int i = 0; i < keys.Count; i++)
        {
            Write(request, 9 + i * 8, keys[i].ChunkX);
            Write(request, 13 + i * 8, keys[i].ChunkZ);
        }
        current = batch;
        bool done = false;
        try
        {
            Send(request);
            while (await batch.Replies.Reader.WaitToReadAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false))
            {
                while (batch.Replies.Reader.TryRead(out var reply))
                {
                    ct.ThrowIfCancellationRequested();
                    yield return reply;
                }
            }
            done = true;
        }
        finally
        {
            current = null;
            if (!done && Volatile.Read(ref closing) == 0)
            {
                byte[] cancel = [3, 0, 0, 0, 0];
                Write(cancel, 1, batch.Id);
                try { Send(cancel); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            }
        }
    }

    void TryKill()
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
    bool Clean()
    {
        try
        {
            scratch.Refresh();
            if (scratch.Exists && scratch.Parent != null && !scratch.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                Path.TrimEndingDirectorySeparator(scratch.Parent.FullName).Equals(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) &&
                scratch.Name.StartsWith("PCLLF-world-", StringComparison.Ordinal)) scratch.Delete(true);
            return !Directory.Exists(scratch.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closing, 1) != 0) return;
        try
        {
            if (!process.HasExited)
            {
                try { Send([4]); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(550)).ConfigureAwait(false);
            }
        }
        catch (TimeoutException) { }
        finally
        {
            job.Dispose();
            TryKill();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); }
            catch (TimeoutException) { }
            process.Dispose();
            for (int attempt = 0; !Clean() && attempt < 5; attempt++)
                await Task.Delay(45 << attempt).ConfigureAwait(false);
        }
    }
}
