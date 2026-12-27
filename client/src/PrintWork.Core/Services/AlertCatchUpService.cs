using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.Services
{
    public sealed class AlertCatchUpException : Exception
    {
        public AlertCatchUpException()
            : base("alert_cursor_stalled")
        {
        }
    }

    public sealed class AlertCatchUpResult
    {
        // Alerts not seen before in this scope (live or catch-up), in server order.
        public List<OrderAlertEventRecord> NewAlerts { get; } = new();
        // True on the first stream_ready of a scope: the mark was set, nothing was fetched.
        public bool Initialized { get; set; }
    }

    // Shared Office/Workshop alert catch-up. Marks and dedupe keys are kept per deployment, username and session.
    // Unlike the old view-model loops, the mark only moves after every page arrived; a stalled cursor keeps it and throws.
    public sealed class AlertCatchUpService
    {
        private readonly ApiClient _api;
        private readonly object _lock = new();
        private readonly Dictionary<string, long> _marks = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> _seen = new(StringComparer.Ordinal);

        public AlertCatchUpService(ApiClient api)
        {
            _api = api ?? throw new ArgumentNullException(nameof(api));
        }

        public long? GetMark(string username)
        {
            string? scope = Scope(username);
            lock (_lock)
            {
                return scope is not null && _marks.TryGetValue(scope, out long mark) ? mark : null;
            }
        }

        // Records a live alert; returns false when this event was already delivered in this scope.
        public bool TryAcceptLive(string username, long eventId, string? alertKind)
        {
            string? scope = Scope(username);
            return scope is not null && MarkSeen(scope, eventId, alertKind);
        }

        public async Task<AlertCatchUpResult> OnStreamReadyAsync(string username, long? throughEventId, CancellationToken ct = default)
        {
            var result = new AlertCatchUpResult();
            string? scope = Scope(username);
            if (scope is null || throughEventId is not long through)
            {
                return result;
            }
            long after;
            lock (_lock)
            {
                if (!_marks.TryGetValue(scope, out after))
                {
                    _marks[scope] = through;
                    result.Initialized = true;
                    return result;
                }
            }
            if (through <= after)
            {
                return result;
            }

            var fetched = new List<OrderAlertEventRecord>();
            long cursor = after;
            while (true)
            {
                OrderListResponse page = await _api.ListOrdersAsync(new OrderListQuery
                {
                    Limit = 1,
                    AlertAfterEventId = cursor,
                    AlertThroughEventId = through,
                }, ct).ConfigureAwait(false);
                if (page.AlertEvents is not null)
                {
                    fetched.AddRange(page.AlertEvents);
                }
                if (page.AlertHasMore != true)
                {
                    break;
                }
                if (page.AlertCursor is not long next || next <= cursor)
                {
                    throw new AlertCatchUpException();
                }
                cursor = next;
            }

            if (Scope(username) != scope)
            {
                return result;
            }
            foreach (OrderAlertEventRecord ev in fetched)
            {
                if (MarkSeen(scope, ev.EventId, ev.AlertKind))
                {
                    result.NewAlerts.Add(ev);
                }
            }
            lock (_lock)
            {
                if (!_marks.TryGetValue(scope, out long mark) || mark < through)
                {
                    _marks[scope] = through;
                }
            }
            return result;
        }

        private bool MarkSeen(string scope, long eventId, string? alertKind)
        {
            lock (_lock)
            {
                if (!_seen.TryGetValue(scope, out HashSet<string>? keys))
                {
                    keys = new HashSet<string>(StringComparer.Ordinal);
                    _seen[scope] = keys;
                }
                return keys.Add($"{eventId}:{alertKind ?? string.Empty}");
            }
        }

        private string? Scope(string username)
            => _api.SessionDeploymentId is Guid deployment && _api.SessionId is long session && !string.IsNullOrWhiteSpace(username)
                ? $"{deployment:N}|{username.Trim().ToLowerInvariant()}|{session}"
                : null;
    }
}
