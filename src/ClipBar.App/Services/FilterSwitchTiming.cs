using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ClipBar.Core.Models;

namespace ClipBar.App.Services;

internal enum FilterSwitchTimingStage
{
    CaptureStarted,
    CaptureStopped,
    NativeEnter,
    NativeExit,
    PreviewDown,
    PreviewUp,
    Click,
    CommandEnter,
    CommandExit,
    SameFilterNoOp,
    RefreshEntered,
    Requested,
    CacheHit,
    QueryGateEntered,
    QueryGateAcquired,
    QueryStarted,
    QueryCompleted,
    SourcesCompleted,
    MetadataCompleted,
    ProjectionPrepared,
    BuildStarted,
    BuildCompleted,
    CommitStarted,
    CommitCompleted,
    PublishEntered,
    PublishExited,
    Published,
    Cancelled,
    Failed,
    YieldPosted,
    YieldResumed,
    ProjectionStarted,
    ProjectionBuilt,
    ProjectionPublished,
    Measure,
    Arrange,
    NaturalLayoutReady,
    DispatcherPosted,
    DispatcherStarted,
    DispatcherCompleted,
    DispatcherAborted,
    RawInputEnter,
    RawInputExit,
    PublicationLinked,
    InputProducer,
    ObserverOverhead,
}

// Closed, value-only metadata. Operation is a session-local scheduling ordinal, never an
// object identity. No native handles, content, source, text, exception or wall clock belongs here.
internal readonly record struct FilterSwitchTimingRecord
{
    public long ElapsedTicks { get; init; }
    public FilterSwitchTimingStage Stage { get; init; }
    public ClipFilter Filter { get; init; }
    public int Generation { get; init; }
    public long Publication { get; init; }
    public long Input { get; init; }
    public int Message { get; init; }
    public long DurationTicks { get; init; }
    public int Count { get; init; }
    public long Operation { get; init; }
    public int DetailCount { get; init; }
}

/// <summary>A detached frozen payload; its only reference contains immutable numeric records.</summary>
internal sealed class FilterSwitchTimingSnapshot
{
    internal FilterSwitchTimingSnapshot(long timestampFrequency, int capacity, long durationLimitTicks,
        long elapsedTicks, long droppedCount, long overflowCount, bool timeLimitReached,
        FilterSwitchTimingRecord[] records)
    {
        TimestampFrequency = timestampFrequency;
        Capacity = capacity;
        DurationLimitTicks = durationLimitTicks;
        ElapsedTicks = elapsedTicks;
        DroppedCount = droppedCount;
        OverflowCount = overflowCount;
        TimeLimitReached = timeLimitReached;
        Records = Array.AsReadOnly(records);
    }

    public int SchemaVersion => 1;
    public long TimestampFrequency { get; }
    public int Capacity { get; }
    public long DurationLimitTicks { get; }
    public long ElapsedTicks { get; }
    public long DroppedCount { get; }
    public long OverflowCount { get; }
    public bool TimeLimitReached { get; }
    public IReadOnlyList<FilterSwitchTimingRecord> Records { get; }
}

/// <summary>
/// One explicit, process-wide capture, off until Start. VM callers must use For(owner);
/// native/raw observers may use Current. Starting does not replace another owner's capture.
/// </summary>
internal static class FilterSwitchTiming
{
    // The default-off path must not even initialize a lifecycle monitor. Only explicit
    // Start, or Stop of an existing capture, touches the nested holder.
    private static class Lifecycle
    {
        internal static readonly object Gate = new();
        static Lifecycle() { } // Prevent beforefieldinit from allocating on an empty Stop.
    }

    private static FilterSwitchTimingSession? _current;

    internal static FilterSwitchTimingSession? Current
    {
        get
        {
            var session = Volatile.Read(ref _current);
            return session is not null && session.IsRecording ? session : null;
        }
    }

    internal static FilterSwitchTimingSession? For(object owner)
    {
        var session = Current;
        return session is not null && session.IsFor(owner) ? session : null;
    }

    internal static FilterSwitchTimingSession? Start(object owner, int capacity = 32768,
        TimeSpan? maxDuration = null, TimeProvider? clock = null)
    {
        lock (Lifecycle.Gate)
        {
            // An expired capture is still reserved for its owner to stop/export; another
            // window cannot silently discard it or make late callbacks join a new capture.
            if (_current is not null) return null;
            var session = new FilterSwitchTimingSession(owner, capacity, maxDuration, clock);
            Volatile.Write(ref _current, session);
            return session;
        }
    }

    internal static FilterSwitchTimingSnapshot? Stop(object owner)
    {
        var session = Volatile.Read(ref _current);
        if (session is null || !session.IsFor(owner)) return null;
        lock (Lifecycle.Gate)
        {
            if (!ReferenceEquals(_current, session)) return null;
            Volatile.Write(ref _current, null);
            return session.Stop();
        }
    }

    /// <summary>Pure serialization of an already-frozen payload; the caller owns all I/O.</summary>
    internal static string Serialize(FilterSwitchTimingSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        writer.WriteNumber("SchemaVersion", snapshot.SchemaVersion);
        writer.WriteNumber("TimestampFrequency", snapshot.TimestampFrequency);
        writer.WriteNumber("Capacity", snapshot.Capacity);
        writer.WriteNumber("DurationLimitTicks", snapshot.DurationLimitTicks);
        writer.WriteNumber("ElapsedTicks", snapshot.ElapsedTicks);
        writer.WriteNumber("DroppedCount", snapshot.DroppedCount);
        writer.WriteNumber("OverflowCount", snapshot.OverflowCount);
        writer.WriteBoolean("TimeLimitReached", snapshot.TimeLimitReached);
        writer.WriteStartArray("Records");
        foreach (var record in snapshot.Records)
        {
            writer.WriteStartObject();
            writer.WriteNumber("ElapsedTicks", record.ElapsedTicks);
            writer.WriteNumber("Stage", (int)record.Stage);
            writer.WriteNumber("Filter", (int)record.Filter);
            writer.WriteNumber("Generation", record.Generation);
            writer.WriteNumber("Publication", record.Publication);
            writer.WriteNumber("Input", record.Input);
            writer.WriteNumber("Message", record.Message);
            writer.WriteNumber("DurationTicks", record.DurationTicks);
            writer.WriteNumber("Count", record.Count);
            writer.WriteNumber("Operation", record.Operation);
            writer.WriteNumber("DetailCount", record.DetailCount);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}

/// <summary>
/// Thread-safe first-N buffer with a single lifetime budget. Record/NextInput never format,
/// allocate, queue work, publish events, invoke a sink, or perform I/O. The default timestamp
/// source is Stopwatch; TimeProvider is only a deterministic monotonic-clock seam for tests.
/// </summary>
internal sealed class FilterSwitchTimingSession
{
    internal const int MaximumCapacity = 32768;
    private static readonly TimeSpan MaximumDuration = TimeSpan.FromSeconds(15);
    private readonly object _gate = new();
    private readonly object _owner;
    private readonly FilterSwitchTimingRecord[] _records;
    private readonly TimeProvider? _clock;
    private readonly long _timestampFrequency;
    private readonly long _startedAt;
    private readonly long _durationLimitTicks;
    private int _recording = 1;
    private int _count;
    private long _input;
    private long _droppedCount;
    private long _overflowCount;
    private long _elapsedTicks;
    private bool _timeLimitReached;
    private FilterSwitchTimingSnapshot? _snapshot;

    internal FilterSwitchTimingSession(object owner, int capacity = 32768,
        TimeSpan? maxDuration = null, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (capacity is < 1 or > MaximumCapacity) throw new ArgumentOutOfRangeException(nameof(capacity));
        var duration = maxDuration ?? MaximumDuration;
        if (duration <= TimeSpan.Zero || duration > MaximumDuration)
            throw new ArgumentOutOfRangeException(nameof(maxDuration));
        // No virtual/delegate clock call in the production recording path.
        _clock = clock is null || ReferenceEquals(clock, TimeProvider.System) ? null : clock;
        _timestampFrequency = _clock?.TimestampFrequency ?? Stopwatch.Frequency;
        if (_timestampFrequency <= 0) throw new ArgumentOutOfRangeException(nameof(clock));
        var limit = decimal.Ceiling((decimal)duration.Ticks * _timestampFrequency / TimeSpan.TicksPerSecond);
        if (limit > long.MaxValue) throw new ArgumentOutOfRangeException(nameof(clock));
        _durationLimitTicks = Math.Max(1L, (long)limit);
        _owner = owner;
        _records = new FilterSwitchTimingRecord[capacity];
        _startedAt = Now();
    }

    internal bool IsFor(object owner) => ReferenceEquals(_owner, owner);
    internal long CurrentInput => Volatile.Read(ref _input);

    internal bool IsRecording
    {
        get
        {
            if (Volatile.Read(ref _recording) == 0) return false;
            if (ReadElapsedTicks() < _durationLimitTicks) return true;
            lock (_gate)
            {
                if (_recording != 0) CheckDeadlineUnderLock();
                return _recording != 0;
            }
        }
    }

    /// <summary>Absolute monotonic stamp for local duration math; never retained in a payload.</summary>
    internal long Now() => _clock is null ? Stopwatch.GetTimestamp() : _clock.GetTimestamp();

    internal long DurationSince(long startedAt) => Math.Max(0L, unchecked(Now() - startedAt));

    internal long NextInput()
    {
        if (Volatile.Read(ref _recording) == 0) return CurrentInput;
        lock (_gate)
        {
            if (_recording == 0 || !CheckDeadlineUnderLock()) return _input;
            return ++_input;
        }
    }

    internal void Record(FilterSwitchTimingStage stage, ClipFilter filter = ClipFilter.All,
        int generation = 0, long publication = 0, int message = 0, long durationTicks = 0,
        int count = 0, long operation = 0, int detailCount = 0)
    {
        if (Volatile.Read(ref _recording) == 0) return;
        lock (_gate)
        {
            if (_recording == 0 || !CheckDeadlineUnderLock()) return;
            if ((uint)stage > (uint)FilterSwitchTimingStage.ObserverOverhead || (uint)filter > (uint)ClipFilter.Files)
            {
                _droppedCount++;
                return;
            }
            if (_count == _records.Length)
            {
                _overflowCount++;
                _droppedCount++;
                return;
            }
            _records[_count++] = new FilterSwitchTimingRecord
            {
                ElapsedTicks = _elapsedTicks,
                Stage = stage,
                Filter = filter,
                Generation = generation,
                Publication = publication,
                Input = _input,
                Message = message,
                DurationTicks = Math.Max(0L, durationTicks),
                Count = count,
                Operation = operation,
                DetailCount = detailCount,
            };
        }
    }

    /// <summary>Closes all producers before copying. Repeated/concurrent callers get one snapshot.</summary>
    internal FilterSwitchTimingSnapshot Stop()
    {
        lock (_gate)
        {
            if (_snapshot is not null) return _snapshot;
            if (_recording != 0)
            {
                CheckDeadlineUnderLock();
                Volatile.Write(ref _recording, 0);
            }
            var records = new FilterSwitchTimingRecord[_count];
            Array.Copy(_records, records, _count);
            _snapshot = new FilterSwitchTimingSnapshot(_timestampFrequency, _records.Length,
                _durationLimitTicks, _elapsedTicks, _droppedCount, _overflowCount, _timeLimitReached, records);
            return _snapshot;
        }
    }

    private long ReadElapsedTicks() => Math.Max(0L, unchecked(Now() - _startedAt));

    // All record publication, counters, expiry and freeze linearize on the same monitor.
    private bool CheckDeadlineUnderLock()
    {
        _elapsedTicks = Math.Max(_elapsedTicks, ReadElapsedTicks());
        if (_elapsedTicks < _durationLimitTicks) return true;
        _elapsedTicks = _durationLimitTicks;
        _timeLimitReached = true;
        Volatile.Write(ref _recording, 0);
        return false;
    }
}
