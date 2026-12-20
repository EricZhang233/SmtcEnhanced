// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.IO;
using System.Threading;
using Windows.Storage.Streams;

internal static class MediaArtwork
{
    internal static InMemoryRandomAccessStream Create(byte[] data)
    {
        var stream = new InMemoryRandomAccessStream();
        try {
            using (var writer = new DataWriter(stream)) {
                writer.WriteBytes(data);
                var operation = writer.StoreAsync();
                using (var ready = new ManualResetEvent(false)) {
                    operation.Completed = delegate { try { ready.Set(); } catch (ObjectDisposedException) { } };
                    if (!ready.WaitOne(2500)) {
                        operation.Cancel();
                        throw new IOException("Timed out preparing Windows artwork.");
                    }
                    operation.GetResults();
                }
                writer.DetachStream();
            }
            stream.Seek(0);
            return stream;
        } catch {
            stream.Dispose();
            throw;
        }
    }
}
