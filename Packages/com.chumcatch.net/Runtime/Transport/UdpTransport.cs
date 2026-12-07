using System;
using System.Net;
using System.Net.Sockets;

namespace ChumCatch.Net
{
    /// <summary>A non-blocking UDP socket, polled from the game loop (client) or the server loop.</summary>
    public sealed class UdpTransport : IDatagramTransport
    {
        readonly Socket _socket;
        readonly byte[] _receive = new byte[2048];
        EndPoint _any = new IPEndPoint(IPAddress.Any, 0);

        /// <summary>Bound to <paramref name="port"/> (0 = any free port, as a client).</summary>
        public UdpTransport(int port = 0)
        {
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { Blocking = false };
            // Windows reports an ICMP "port unreachable" as an error on the next receive; a game socket must ignore it.
            try
            {
                const int SioUdpConnreset = -1744830452;
                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                    _socket.IOControl(SioUdpConnreset, new byte[] { 0 }, null);
            }
            catch (Exception)
            {
                // Not supported on this platform: nothing to switch off.
            }
            _socket.ReceiveBufferSize = 1 << 20;
            _socket.Bind(new IPEndPoint(IPAddress.Any, port));
        }

        public int LocalPort => ((IPEndPoint)_socket.LocalEndPoint).Port;

        public void Send(byte[] data, int length, IPEndPoint to)
        {
            try
            {
                _socket.SendTo(data, 0, length, SocketFlags.None, to);
            }
            catch (SocketException)
            {
                // No route, buffer full: for an unreliable game packet that is the same as a lost one.
            }
        }

        public bool TryReceive(out byte[] data, out int length, out IPEndPoint from)
        {
            data = _receive;
            from = null;
            length = 0;
            while (true)
            {
                try
                {
                    if (_socket.Available <= 0) return false;
                    length = _socket.ReceiveFrom(_receive, 0, _receive.Length, SocketFlags.None, ref _any);
                    from = (IPEndPoint)_any;
                    _any = new IPEndPoint(IPAddress.Any, 0);
                    return true;
                }
                catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset || e.SocketErrorCode == SocketError.MessageSize)
                {
                    // An ICMP error or an oversized datagram: skip it and look at the next one.
                }
                catch (SocketException)
                {
                    return false;
                }
            }
        }

        public void Dispose() => _socket.Dispose();
    }
}
