using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Magpie.Models.Data;

namespace Magpie.Core.Releases;

internal sealed class DownloadClientBalancer
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, int> _pending = [];
    private readonly Dictionary<Guid, long> _lastSelected = [];
    private long _sequence;

    public Reservation Reserve(IReadOnlyList<DownloadClient> clients, IReadOnlyDictionary<Guid, int>? loads)
    {
        lock (_gate)
        {
            var client = clients.MinBy(c => (
                (loads?.GetValueOrDefault(c.Id) ?? 0) + _pending.GetValueOrDefault(c.Id),
                _lastSelected.GetValueOrDefault(c.Id)))!;
            _pending[client.Id] = _pending.GetValueOrDefault(client.Id) + 1;
            _lastSelected[client.Id] = ++_sequence;
            return new Reservation(this, client);
        }
    }

    internal sealed class Reservation(DownloadClientBalancer owner, DownloadClient client) : IDisposable
    {
        private bool _disposed;

        public DownloadClient Client { get; } = client;

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (!_disposed)
                {
                    owner._pending[Client.Id]--;
                    _disposed = true;
                }
            }
        }
    }
}
