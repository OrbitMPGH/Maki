namespace Maki.Sources.Madokami;

/// <summary>
/// Lets only as many requests be open at once as <paramref name="slots"/> has, across every client given
/// the same one. A request keeps its slot until its body has been read to the end or its response is
/// disposed, so a streamed archive counts for as long as it downloads. Add it before the rate limiter: a
/// request then waits here without spending a time limit, and never holds up the limiter's queue.
/// </summary>
public sealed class OpenRequestLimitHandler(SemaphoreSlim slots) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await slots.WaitAsync(cancellationToken);
        var slot = new Slot(slots);
        HttpResponseMessage? response = null;
        try
        {
            response = await base.SendAsync(request, cancellationToken);
            var body = response.Content;
            var content = new StreamContent(new SlotStream(await body.ReadAsStreamAsync(cancellationToken), body, slot));
            foreach (var (name, values) in body.Headers.NonValidated)
            {
                content.Headers.TryAddWithoutValidation(name, values);
            }

            // A length the body only computes is not among its headers.
            content.Headers.ContentLength = body.Headers.ContentLength;
            response.Content = content;
            return response;
        }
        catch
        {
            response?.Dispose();
            slot.Release();
            throw;
        }
    }

    /// <summary>One place in the semaphore, given back once however often it is released.</summary>
    private sealed class Slot(SemaphoreSlim slots)
    {
        private int _released;

        public void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                slots.Release();
            }
        }
    }

    private sealed class SlotStream(Stream inner, HttpContent body, Slot slot) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Ended(inner.Read(buffer, offset, count), count);

        public override int Read(Span<byte> buffer) => Ended(inner.Read(buffer), buffer.Length);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Ended(await inner.ReadAsync(buffer, cancellationToken), buffer.Length);

        private int Ended(int read, int asked)
        {
            if (read == 0 && asked > 0)
            {
                slot.Release();
            }

            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try
                {
                    using (body)
                    {
                        inner.Dispose();
                    }
                }
                finally
                {
                    slot.Release();
                }
            }

            base.Dispose(disposing);
        }
    }
}
