using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Late4dTrain.Route66.Sagas;

public sealed class SagaDeadlinePage
{
    internal SagaDeadlinePage(IReadOnlyList<SagaDeadlineSummary> items, string? afterKey)
    {
        Items = items;
        AfterKey = afterKey;
    }

    public IReadOnlyList<SagaDeadlineSummary> Items { get; }
    public string? AfterKey { get; }
}

public sealed partial class SagaRecoveryOperations
{
    // The last row visited can belong to another application. Keep physical positions
    // private to this registration, including the continuation for an empty Tables page.
    private sealed class Cursor
    {
        internal string Name = string.Empty;
        internal SagaPageKind Kind;
        internal bool QuarantinedOnly;
        internal SagaPosition Position = new();
        internal long Created;
    }

    private readonly Dictionary<string, Cursor> _positions = new(StringComparer.Ordinal);
    private readonly Queue<string> _tokens = new();

    private SagaPosition ResumePage(string name, SagaPageKind kind, bool quarantinedOnly, string? cursor)
    {
        if (cursor is null) return new SagaPosition();
        lock (_positions)
        {
            if (cursor.Length != 32 || !_positions.TryGetValue(cursor, out var saved) || saved.Name != name ||
                saved.Kind != kind || saved.QuarantinedOnly != quarantinedOnly ||
                _settings.Clock.GetElapsedTime(saved.Created) >= TimeSpan.FromMinutes(10))
                throw new ArgumentException("Unknown or expired saga continuation.", nameof(cursor));
            return saved.Position.Copy();
        }
    }

    private string SavePage(string name, SagaPageKind kind, bool quarantinedOnly, SagaPosition position)
    {
        var cursor = Guid.NewGuid().ToString("N");
        lock (_positions)
        {
            if (_tokens.Count == 1024) _positions.Remove(_tokens.Dequeue());
            _positions.Add(cursor, new Cursor
            {
                Name = name,
                Kind = kind,
                QuarantinedOnly = quarantinedOnly,
                Position = position,
                Created = _settings.Clock.GetTimestamp()
            });
            _tokens.Enqueue(cursor);
        }
        return cursor;
    }

    /// <summary>Pass the previous page's opaque AfterKey until null, including after an empty page.</summary>
    public async Task<SagaRecoveryPage> ListAsync(string sagaName, string? afterKey = null,
        int pageSize = 50, CancellationToken token = default)
    {
        var items = new List<SagaPendingSend>();
        var next = await InspectAsync(sagaName, afterKey, pageSize, SagaPageKind.Pending, false,
            () => items.Count, (key, stored, history, _) =>
            {
                if (stored.UnsentMessages is { } pending)
                    items.Add(new SagaPendingSend(key, stored.Version, history, UnsentMessages.Read(pending)[0]));
                return null;
            }, token);
        return new SagaRecoveryPage(items, next);
    }

    /// <summary>Inspect timer metadata across keys, independently of pending sends and maintenance eligibility.</summary>
    public async Task<SagaDeadlinePage> ListDeadlinePageAsync(string sagaName, string? afterKey = null,
        int pageSize = 50, bool quarantinedOnly = false, CancellationToken token = default)
    {
        var items = new List<SagaDeadlineSummary>();
        var next = await InspectAsync(sagaName, afterKey, pageSize, SagaPageKind.Timers, quarantinedOnly,
            () => items.Count, (key, _, history, afterTimer) =>
            {
                if (history.Deadlines is null) return null;
                foreach (var timer in history.Deadlines.Where(d => string.CompareOrdinal(d.Name, afterTimer) > 0 &&
                             (!quarantinedOnly || d.QuarantineRevision is not null)).OrderBy(d => d.Name, StringComparer.Ordinal))
                {
                    if (items.Count == pageSize) return items[items.Count - 1].Name;
                    items.Add(new SagaDeadlineSummary(key, timer));
                }
                return null;
            }, token);
        return new SagaDeadlinePage(items, next);
    }

    private async Task<string?> InspectAsync(string name, string? after, int size, SagaPageKind kind, bool quarantinedOnly,
        Func<int> count, Func<string, StoredSagaState, SagaHistory, string?, string?> project, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (size is < 1 or > 100) throw new ArgumentOutOfRangeException("pageSize");
        if (!_settings.SagaNames.Contains(name) || (_store is not ISagaPageQuery && _store is not ISagaMaintenanceQuery))
            throw new InvalidOperationException("Listing requires a registered saga and a store with ISagaMaintenanceQuery.");
        if (kind == SagaPageKind.Timers && _store is not ISagaPageQuery)
            throw new NotSupportedException("Listing timers across keys requires ISagaPageQuery.");

        var reader = new SagaReader(_store, _settings);
        var position = ResumePage(name, kind, quarantinedOnly, after);
        // One saga can have more timers than the entire requested result page.
        if (position.AfterTimer is not null)
        {
            var key = position.AfterKey!;
            position.AfterTimer = await InspectAsync(key, null, position.AfterTimer);
        }
        while (reader.CanScan && count() < size)
        {
            var page = await reader.PageAsync(name, kind, DateTimeOffset.MaxValue, position, size - count(), token);
            foreach (var item in page.Items)
            {
                token.ThrowIfCancellationRequested();
                if (!reader.HasTime || count() == size) return SavePage(name, kind, quarantinedOnly, position);
                var nextTimer = await InspectAsync(item.Key, item, null);
                position.Advance(item.Key);
                position.AfterTimer = nextTimer;
                if (position.AfterTimer is not null) return SavePage(name, kind, quarantinedOnly, position);
            }
            if (!page.HasMore) return null;
        }
        return SavePage(name, kind, quarantinedOnly, position);

        async Task<string?> InspectAsync(string key, SagaCandidate? item, string? afterTimer)
        {
            try
            {
                var row = item is null ? await reader.ContinueTimersAsync(name, key, token)
                    : await reader.FindAsync(name, item, token);
                if (row is null) return null;
                var history = SagaHistory.Read(row);
                return history.BelongsTo(_settings, name) ? project(key, row, history, afterTimer) : null;
            }
            catch (Exception error) when (!token.IsCancellationRequested && SagaHistory.IsUnreadable(error))
            {
                SagaLog.MaintenanceFailed(_logger, error, name, key);
                return null;
            }
        }
    }
}
