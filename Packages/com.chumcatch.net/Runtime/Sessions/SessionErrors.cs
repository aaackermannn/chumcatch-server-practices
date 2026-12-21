using System;

namespace ChumCatch.Net.Sessions
{
    public enum SessionState
    {
        Idle,
        Searching,
        ResultsReady,
        Joining,
        InGame,
        Error,
    }

    public enum SessionError
    {
        None,
        DirectoryUnavailable,
        InvalidQuery,
        Timeout,
        StartFailed,
        NotFound,
        Full,
        BadConnect,
        ConnectFailed,
        ConnectionLost,
        Unknown,
    }

    public sealed class SessionException : Exception
    {
        public SessionError Reason { get; }

        public SessionException(SessionError reason, string message = null) : base(message ?? reason.ToString())
        {
            Reason = reason;
        }
    }

    /// <summary>
    /// The transport of the session directory, small enough to fake in tests and implement over HTTP on a client.
    /// Implementations throw <see cref="SessionException"/> for protocol errors and OperationCanceledException
    /// when the token is cancelled.
    /// </summary>
    public interface ISessionDirectory
    {
        System.Threading.Tasks.Task<SessionInfo[]> FindSessionsAsync(SessionFilter filter, System.Threading.CancellationToken cancellationToken);
        /// <summary>The session by id, or null when it is gone.</summary>
        System.Threading.Tasks.Task<SessionInfo> GetSessionAsync(string id, System.Threading.CancellationToken cancellationToken);
    }
}
