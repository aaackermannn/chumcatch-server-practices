using System;
using System.Net;

namespace ChumCatch.Net
{
    /// <summary>
    /// Sends and receives whole datagrams without blocking. The real one is <see cref="UdpTransport"/>; tests use
    /// <see cref="LoopbackNetwork"/>, and <see cref="NetEmulator"/> wraps either to add delay and loss.
    /// </summary>
    public interface IDatagramTransport : IDisposable
    {
        void Send(byte[] data, int length, IPEndPoint to);

        /// <summary>The next waiting datagram, if any. The buffer belongs to the caller until the next call.</summary>
        bool TryReceive(out byte[] data, out int length, out IPEndPoint from);
    }
}
