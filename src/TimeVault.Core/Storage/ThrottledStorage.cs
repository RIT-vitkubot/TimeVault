using System.Diagnostics;

namespace TimeVault.Core.Storage;

/// <summary>Limits upload speed of a storage (KB/s). Reads are not limited.</summary>
public sealed class ThrottledStorage(IBackupStorage inner, int kbPerSecond) : IBackupStorage
{
    private readonly RateLimiter _limiter = new(kbPerSecond * 1024L);

    public string Location => inner.Location;
    public bool SupportsModifiedTime => inner.SupportsModifiedTime;
    public bool Exists(string path) => inner.Exists(path);
    public Stream OpenRead(string path) => inner.OpenRead(path);
    public void Write(string path, Stream data, CancellationToken ct = default) => inner.Write(path, new ThrottledReadStream(data, _limiter, ct), ct);
    public void Delete(string path) => inner.Delete(path);
    public IEnumerable<StorageItem> List(string prefix, bool recursive) => inner.List(prefix, recursive);
    public void Move(string from, string to) => inner.Move(from, to);
    public void SetModified(string path, DateTime utc) => inner.SetModified(path, utc);
    public StorageSpace? GetSpace() => inner.GetSpace();
    public IDisposable Lock(string path) => inner.Lock(path);
    public void Dispose() => inner.Dispose();

    public sealed class RateLimiter(long bytesPerSecond)
    {
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private long _bytes;
        private readonly object _gate = new();

        public void Consume(int count, CancellationToken ct)
        {
            if (bytesPerSecond <= 0) return;
            TimeSpan wait;
            lock (_gate)
            {
                _bytes += count;
                var expected = TimeSpan.FromSeconds(_bytes / (double)bytesPerSecond);
                wait = expected - _sw.Elapsed;
                if (_sw.Elapsed > TimeSpan.FromSeconds(30)) { _sw.Restart(); _bytes = 0; } // keep the window short
            }
            if (wait > TimeSpan.Zero) ct.WaitHandle.WaitOne(wait);
            ct.ThrowIfCancellationRequested();
        }
    }

    private sealed class ThrottledReadStream(Stream inner, RateLimiter limiter, CancellationToken ct) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = inner.Read(buffer, offset, Math.Min(count, 64 * 1024));
            if (n > 0) limiter.Consume(n, ct);
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
