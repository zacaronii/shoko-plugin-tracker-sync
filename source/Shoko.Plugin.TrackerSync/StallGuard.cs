// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Shoko.Plugin.TrackerSync;

/// <summary>
/// Reads a download's body with a limit on how long nothing may come: the
/// HTTP client's own timeout ends once the headers are in, so a connection
/// that dies after them would be waited for without end.
/// </summary>
internal static class StallGuard
{
    /// <summary>How long a download may send nothing before it is given up.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(1);

    /// <summary>Reads once, giving up after <paramref name="limit"/>.</summary>
    /// <exception cref="IOException">Nothing came in time.</exception>
    public static async Task<int> ReadAsync(Stream source, Memory<byte> buffer, TimeSpan limit, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try
        {
            return await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"The download stalled: nothing came for {limit.TotalSeconds:0} seconds.", ex);
        }
    }
}
