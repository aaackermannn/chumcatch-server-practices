using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ChumCatch.Net.Sessions
{
    /// <summary>
    /// The client-side session lifecycle of practice 7 (the equivalent of the course's Online Session wrapper):
    /// Idle → Searching → ResultsReady → Joining → InGame, with Error from any failed step.
    /// Every request belongs to one operation number: leaving, a timeout or a new request makes older answers
    /// stale, so a late callback cannot move the state of a finished request. Repeated search/join presses while
    /// a request is running are ignored, and each request has its own timeout. The UI only reads the state and
    /// calls these methods; it does not keep its own session flags.
    /// </summary>
    public sealed class SessionBrowser : IDisposable
    {
        readonly ISessionDirectory _directory;
        readonly int _timeoutMs;
        int _operation;
        bool _disposed;
        CancellationTokenSource _operationCancel;

        public SessionBrowser(ISessionDirectory directory, int timeoutMs = 5000)
        {
            _directory = directory ?? throw new ArgumentNullException(nameof(directory));
            if (timeoutMs <= 0) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
            _timeoutMs = timeoutMs;
        }

        public SessionState State { get; private set; } = SessionState.Idle;
        public SessionError Error { get; private set; } = SessionError.None;
        public IReadOnlyList<SessionInfo> Sessions { get; private set; } = Array.Empty<SessionInfo>();
        public SessionInfo CurrentSession { get; private set; }
        public string ConnectHost { get; private set; }
        public int ConnectPort { get; private set; }
        public string ConnectString => string.IsNullOrEmpty(ConnectHost) || ConnectPort <= 0 ? null : $"{ConnectHost}:{ConnectPort}";
        public bool IsBusy => State == SessionState.Searching || State == SessionState.Joining;
        public bool CanSearch => !IsBusy && State != SessionState.InGame;

        /// <summary>Raised on the thread that completes the operation (the Unity main thread for HTTP adapters).</summary>
        public event Action Changed;

        /// <summary>Finds sessions. Ignored while another request is running or while in game.</summary>
        public Task SearchAsync(SessionFilter filter)
        {
            if (_disposed || IsBusy || State == SessionState.InGame) return Task.CompletedTask;
            return SearchCore(filter ?? new SessionFilter());
        }

        async Task SearchCore(SessionFilter filter)
        {
            int op = BeginOperation(out var external, out var timeout);
            Sessions = Array.Empty<SessionInfo>();
            SetState(SessionState.Searching, SessionError.None);

            Task<SessionInfo[]> request;
            try
            {
                request = _directory.FindSessionsAsync(filter, timeout.Token);
                if (request == null)
                {
                    FinishRequest(op, timeout, external, SessionError.StartFailed);
                    return;
                }
            }
            catch (Exception e)
            {
                FinishRequest(op, timeout, external, Reason(e, timeout, external));
                return;
            }

            var delay = Task.Delay(Timeout.InfiniteTimeSpan, timeout.Token);
            var completed = await Task.WhenAny(request, delay);
            if (completed != request)
            {
                Observe(request);
                FinishRequest(op, timeout, external, external.IsCancellationRequested ? SessionError.None : SessionError.Timeout);
                return;
            }

            SessionInfo[] list;
            try
            {
                list = await request;
            }
            catch (Exception e)
            {
                FinishRequest(op, timeout, external, Reason(e, timeout, external));
                return;
            }
            if (!IsCurrent(op, timeout, external)) return;
            Sessions = list ?? Array.Empty<SessionInfo>();
            SetState(SessionState.ResultsReady, SessionError.None);
            timeout.Dispose();
        }

        /// <summary>
        /// Picks a found session: asks the directory for its fresh state, checks that it still exists and is not
        /// full, and resolves the connect string. On true the browser stays in Joining until <see cref="Connected"/>
        /// or <see cref="FailConnect"/> is called by the transport layer.
        /// </summary>
        public async Task<bool> JoinAsync(SessionInfo chosen)
        {
            if (_disposed || IsBusy || State == SessionState.InGame) return false;
            if (chosen == null || string.IsNullOrEmpty(chosen.Id))
            {
                SetError(SessionError.NotFound);
                return false;
            }
            if (chosen.IsFull())
            {
                SetError(SessionError.Full);
                return false;
            }

            int op = BeginOperation(out var external, out var timeout);
            CurrentSession = chosen;
            ConnectHost = null;
            ConnectPort = 0;
            SetState(SessionState.Joining, SessionError.None);

            Task<SessionInfo> request;
            try
            {
                request = _directory.GetSessionAsync(chosen.Id, timeout.Token);
                if (request == null)
                {
                    FinishRequest(op, timeout, external, SessionError.StartFailed);
                    return false;
                }
            }
            catch (Exception e)
            {
                FinishRequest(op, timeout, external, Reason(e, timeout, external));
                return false;
            }

            var delay = Task.Delay(Timeout.InfiniteTimeSpan, timeout.Token);
            var completed = await Task.WhenAny(request, delay);
            if (completed != request)
            {
                Observe(request);
                FinishRequest(op, timeout, external, external.IsCancellationRequested ? SessionError.None : SessionError.Timeout);
                return false;
            }

            SessionInfo fresh;
            try
            {
                fresh = await request;
            }
            catch (Exception e)
            {
                FinishRequest(op, timeout, external, Reason(e, timeout, external));
                return false;
            }
            if (!IsCurrent(op, timeout, external)) return false;

            if (fresh == null || string.IsNullOrEmpty(fresh.Id) || fresh.Id != chosen.Id)
            {
                FinishRequest(op, timeout, external, SessionError.NotFound);
                return false;
            }
            if (fresh.IsFull())
            {
                CurrentSession = fresh;
                FinishRequest(op, timeout, external, SessionError.Full);
                return false;
            }
            if (!fresh.HasValidConnect())
            {
                CurrentSession = fresh;
                FinishRequest(op, timeout, external, SessionError.BadConnect);
                return false;
            }

            CurrentSession = fresh;
            ConnectHost = fresh.Host.Trim();
            ConnectPort = fresh.Port;
            Error = SessionError.None;
            State = SessionState.Joining;
            timeout.Dispose();
            RaiseChanged();
            return true;
        }

        /// <summary>The transport connected and the server accepted the catcher: Joining → InGame.</summary>
        public void Connected()
        {
            if (_disposed || State != SessionState.Joining) return;
            SetState(SessionState.InGame, SessionError.None);
        }

        /// <summary>The transport could not connect or was refused. Joining/InGame → Error.</summary>
        public void FailConnect(SessionError reason = SessionError.ConnectFailed)
        {
            if (_disposed || (State != SessionState.Joining && State != SessionState.InGame)) return;
            ConnectHost = null;
            ConnectPort = 0;
            SetState(SessionState.Error, reason == SessionError.None ? SessionError.ConnectFailed : reason);
        }

        /// <summary>An established game connection was lost: InGame → Error, and the player can search again.</summary>
        public void NotifyConnectionLost()
        {
            if (_disposed || State != SessionState.InGame) return;
            ConnectHost = null;
            ConnectPort = 0;
            SetState(SessionState.Error, SessionError.ConnectionLost);
        }

        /// <summary>Leaves local session state and cancels a running request; the game transport is the caller's job.</summary>
        public void Leave()
        {
            _operation++;
            _operationCancel?.Cancel();
            _operationCancel = null;
            if (_disposed) return;
            var changed = State != SessionState.Idle || Error != SessionError.None || CurrentSession != null ||
                          Sessions.Count > 0 || ConnectHost != null;
            CurrentSession = null;
            ConnectHost = null;
            ConnectPort = 0;
            Sessions = Array.Empty<SessionInfo>();
            State = SessionState.Idle;
            Error = SessionError.None;
            if (changed) RaiseChanged();
        }

        /// <summary>Fails before a request starts (for example the client could not open a socket).</summary>
        public void FailStart(SessionError reason = SessionError.StartFailed)
        {
            if (_disposed) return;
            SetError(reason == SessionError.None ? SessionError.StartFailed : reason);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _operation++;
            _operationCancel?.Cancel();
            _operationCancel = null;
            Changed = null;
        }

        int BeginOperation(out CancellationTokenSource external, out CancellationTokenSource timeout)
        {
            _operationCancel?.Cancel();
            external = new CancellationTokenSource();
            _operationCancel = external;
            timeout = CancellationTokenSource.CreateLinkedTokenSource(external.Token);
            timeout.CancelAfter(_timeoutMs);
            return ++_operation;
        }

        bool IsCurrent(int op, CancellationTokenSource timeout, CancellationTokenSource external)
        {
            return !_disposed && op == _operation && !timeout.IsCancellationRequested && !external.IsCancellationRequested;
        }

        SessionError Reason(Exception e, CancellationTokenSource timeout, CancellationTokenSource external)
        {
            if (external.IsCancellationRequested) return SessionError.None;
            if (timeout.IsCancellationRequested) return SessionError.Timeout;
            if (e is SessionException se) return se.Reason == SessionError.None ? SessionError.Unknown : se.Reason;
            if (e is OperationCanceledException) return SessionError.Timeout;
            if (e is ArgumentException) return SessionError.InvalidQuery;
            return SessionError.DirectoryUnavailable;
        }

        void FinishRequest(int op, CancellationTokenSource timeout, CancellationTokenSource external, SessionError error)
        {
            timeout.Dispose();
            if (_disposed || external.IsCancellationRequested || op != _operation) return;
            if (error == SessionError.None) return;
            // Invalidate this operation so an answer arriving after the timeout cannot touch the state either.
            _operation++;
            ConnectHost = null;
            ConnectPort = 0;
            SetState(SessionState.Error, error);
        }

        void SetError(SessionError error)
        {
            if (_disposed) return;
            _operation++;
            _operationCancel?.Cancel();
            _operationCancel = null;
            ConnectHost = null;
            ConnectPort = 0;
            SetState(SessionState.Error, error == SessionError.None ? SessionError.Unknown : error);
        }

        void SetState(SessionState state, SessionError error)
        {
            State = state;
            Error = error;
            RaiseChanged();
        }

        void RaiseChanged()
        {
            try { Changed?.Invoke(); }
            catch { /* the UI must not break the session state machine */ }
        }

        static void Observe(Task task)
        {
            task.ContinueWith(t =>
            {
                var ignored = t.Exception;
            }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }
}
