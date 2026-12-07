using System;
using System.Collections.Generic;
using System.Net;

namespace ChumCatch.Net
{
    /// <summary>
    /// An in-memory network for tests: every <see cref="Open"/> gets its own address, and datagrams are delivered
    /// instantly (wrap the endpoints in <see cref="NetEmulator"/> to delay or drop them).
    /// </summary>
    public sealed class LoopbackNetwork
    {
        readonly Dictionary<IPEndPoint, Endpoint> _endpoints = new Dictionary<IPEndPoint, Endpoint>();
        int _nextPort = 40000;

        public Endpoint Open(int port = 0)
        {
            var address = new IPEndPoint(IPAddress.Loopback, port != 0 ? port : _nextPort++);
            var e = new Endpoint(this, address);
            _endpoints[address] = e;
            return e;
        }

        public sealed class Endpoint : IDatagramTransport
        {
            readonly LoopbackNetwork _net;
            readonly Queue<(byte[] data, IPEndPoint from)> _inbox = new Queue<(byte[], IPEndPoint)>();

            public IPEndPoint Address { get; }

            internal Endpoint(LoopbackNetwork net, IPEndPoint address)
            {
                _net = net;
                Address = address;
            }

            public void Send(byte[] data, int length, IPEndPoint to)
            {
                if (!_net._endpoints.TryGetValue(to, out var target)) return;
                var copy = new byte[length];
                Array.Copy(data, copy, length);
                target._inbox.Enqueue((copy, Address));
            }

            public bool TryReceive(out byte[] data, out int length, out IPEndPoint from)
            {
                if (_inbox.Count == 0)
                {
                    data = null;
                    length = 0;
                    from = null;
                    return false;
                }
                var (d, f) = _inbox.Dequeue();
                data = d;
                length = d.Length;
                from = f;
                return true;
            }

            public void Dispose() => _net._endpoints.Remove(Address);
        }
    }
}
