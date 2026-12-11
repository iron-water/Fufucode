using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Streaming;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Integration;

/// <summary>
/// 客户端订阅句柄与时间线序号缓存（H3）：会话事实唯一归 <c>FumoHost</c>，
/// 每个窗口持有独立的 <see cref="RemoteAppSession"/> 订阅（唯一 <c>ClientId</c>），
/// 本池仅负责为各订阅维护单调事件序号与 <see cref="MessageRebuilder"/> 快照，不再拥有会话进程或轮询磁盘。
/// </summary>
internal static class LiveSessionPool
{
    private sealed class Entry(string dataRoot, RemoteAppSession session)
    {
        internal string DataRoot { get; } = dataRoot;
        internal RemoteAppSession Session { get; } = session;
        internal object Sync { get; } = new();
        internal MessageRebuilder Timeline { get; set; } = new();
        internal long Sequence { get; set; }
        internal EventHandler<SessionEvent>? Changed { get; set; }
        internal Action<HostSnapshot>? Resynced { get; set; }
    }

    internal sealed record TranscriptSnapshot(IReadOnlyList<ChatMessage> Messages, long Sequence);
    private sealed record Marker(long Sequence);
    private static readonly ConditionalWeakTable<SessionEvent, Marker> Sequences = new();
    private static long _sequence;
    private static readonly ConcurrentDictionary<RemoteAppSession, Entry> Entries = new(ReferenceEqualityComparer.Instance);
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    internal static long SequenceOf(SessionEvent value) => Sequences.TryGetValue(value, out var marker) ? marker.Sequence : 0;

    internal static RemoteAppSession Register(PersistentSessionManager manager, RemoteAppSession session)
    {
        var entry = new Entry(manager.Layout.Root, session);
        SeedTimeline(entry, session.Remote.Snapshot);
        entry.Changed = (_, value) =>
        {
            lock (entry.Sync)
            {
                entry.Sequence = Interlocked.Increment(ref _sequence);
                Sequences.GetValue(value, _ => new Marker(entry.Sequence));
                entry.Timeline.Apply(value);
            }
            if (value is SessionEvent.ActivityChanged or SessionEvent.TurnSettled or SessionEvent.ConnectionChanged)
                SessionChangeBus.Publish(null);
        };
        entry.Resynced = snapshot =>
        {
            lock (entry.Sync)
            {
                SeedTimeline(entry, snapshot);
                entry.Sequence = Interlocked.Increment(ref _sequence);
            }
            SessionChangeBus.Publish(null);
        };
        if (Entries.TryAdd(session, entry))
        {
            session.Chat.Event += entry.Changed;
            session.Chat.Resynced += entry.Resynced;
        }
        return session;
    }

    private static void SeedTimeline(Entry entry, HostSnapshot snapshot)
    {
        var rebuilder = new MessageRebuilder();
        if (snapshot.Timeline.Count > 0)
        {
            foreach (var item in snapshot.Timeline)
                if (item.Message is { } message)
                    rebuilder.RestoreMessage(message);
        }
        else
        {
            var history = HostHistoryHelper.ToSessionHistory(snapshot.History);
            foreach (var message in MessageBlockMapper.MapTranscript(history.CurrentBranchMessages, snapshot.State.Model))
                rebuilder.RestoreMessage(message);
        }
        rebuilder.Flush();
        entry.Timeline = rebuilder;
    }

    /// <summary>返回任一当前订阅该会话的远端句柄，供侧栏/概览展示实时运行状态。</summary>
    internal static RemoteAppSession? Find(PersistentSessionManager manager, string id)
    {
        var root = manager.Layout.Root;
        foreach (var entry in Entries.Values)
        {
            if (PathComparer.Equals(entry.DataRoot, root) &&
                string.Equals(entry.Session.Session.Id, id, StringComparison.Ordinal))
                return entry.Session;
        }
        return null;
    }

    internal static TranscriptSnapshot Snapshot(PersistentSessionManager manager, RemoteAppSession session)
    {
        _ = manager;
        if (!Entries.TryGetValue(session, out var entry))
            return new(MessageBlockMapper.MapTranscript(session.History.CurrentBranchMessages, session.Chat.CurrentModel), 0);
        lock (entry.Sync)
        {
            entry.Timeline.Flush();
            return new(entry.Timeline.Timeline.Where(item => item.Message is not null)
                .Select(item => item.Message!).ToArray(), entry.Sequence);
        }
    }

    internal static async Task ReleaseAsync(PersistentSessionManager manager, RemoteAppSession session)
    {
        _ = manager;
        if (Entries.TryRemove(session, out var entry))
        {
            session.Chat.Event -= entry.Changed;
            session.Chat.Resynced -= entry.Resynced;
        }
        await session.DisposeAsync().ConfigureAwait(false);
    }
}
