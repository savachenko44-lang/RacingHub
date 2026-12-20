using System.IO;
using RacingHub.App.Settings;

namespace RacingHub.App;

/// <summary>One registered game as seen by the process watcher (E18.1):
/// stable id, normalized EXE path and whether a preset is currently bound.
/// Immutable snapshot supplied by the owner (App rebuilt it on every games
/// commit); the watcher never reads the UI directly. <see cref="PresetId"/>
/// (E18.3) is captured at edge time so the auto-apply entry can re-validate
/// the binding and reject stale edges after a rebind.</summary>
internal sealed record WatchedGame(Guid Id, string NormalizedPath, bool HasBinding, Guid? PresetId = null);

/// <summary>Rising edge of one bound game episode (instance count 0 → ≥1).
/// E18.1 only tracks/raises it; consumption starts in E18.3. When two or more
/// bound games rise in the same poll tick the order is ambiguous and every
/// edge of that tick carries <see cref="AmbiguousSimultaneous"/> = true.</summary>
internal sealed record GameLaunchEdge(Guid GameId, bool AmbiguousSimultaneous, Guid? PresetId = null);

/// <summary>Outcome of one watcher tick. <see cref="Applied"/> is false when
/// the tick was discarded as stale (configuration epoch changed mid-poll),
/// the watcher is disabled, or it is disposed.</summary>
internal sealed record GamePollResult(
    bool Applied,
    bool WasSeed,
    IReadOnlyList<Guid> RunningGameIds,
    IReadOnlyList<GameLaunchEdge> Edges)
{
    public static readonly GamePollResult NotApplied = new(false, false, [], []);
}

/// <summary>
/// E18.1 game process watcher: filtered polling (1 s loop in production,
/// synchronous <see cref="PollOnce"/> for tests) over an injected snapshot
/// source. The source returns the resolved full paths of candidate
/// processes (one entry per process instance); this watcher normalizes,
/// matches them against the registered games, tracks launch episodes and
/// raises the running-games set plus launch edges. It never touches the
/// device and never applies presets (that is E18.3).
///
/// Lifecycle rules (docs/E18_PLAN.md §3/§8):
/// - Runs only while enabled (persisted AutoApplyProfiles) — the owner
///   gates it; a disabled watcher reports nothing and holds no state.
/// - The first tick after enabling or after a configuration change is a
///   seed: baselines are recorded without edges, so games already running
///   get an indicator but no launch signal.
/// - Every configuration change bumps an internal epoch; a tick whose
///   snapshot was taken under an older epoch is discarded wholesale, so
///   stale poll results can neither repaint indicators nor fire edges.
/// Events are raised outside the internal lock, RunningGamesChanged first,
/// then launch edges; subscribers marshal to the UI thread themselves.
/// </summary>
internal sealed class GameProcessWatcher : IDisposable
{
    private readonly Func<IReadOnlyCollection<string>, IReadOnlyList<string>> _snapshotSource;
    private readonly Func<IReadOnlyList<WatchedGame>> _watchedProvider;
    private readonly object _gate = new();

    private bool _enabled;
    private bool _disposed;
    private bool _needsSeed = true;
    private long _epoch;
    private readonly Dictionary<Guid, int> _instancesByGame = [];
    private readonly HashSet<Guid> _runningIds = [];

    public GameProcessWatcher(
        Func<IReadOnlyCollection<string>, IReadOnlyList<string>> snapshotSource,
        Func<IReadOnlyList<WatchedGame>> watchedProvider)
    {
        _snapshotSource = snapshotSource;
        _watchedProvider = watchedProvider;
    }

    /// <summary>Raised (outside the lock) whenever the running-games set changes.</summary>
    public event Action<IReadOnlyList<Guid>>? RunningGamesChanged;

    /// <summary>Raised (outside the lock, after RunningGamesChanged) per bound-game rising edge.</summary>
    public event Action<GameLaunchEdge>? LaunchEdgeDetected;

    public bool Enabled
    {
        get { lock (_gate) { return _enabled; } }
    }

    /// <summary>Enables or stops the watcher. Disabling clears all episode
    /// state (indicators go dark); enabling re-seeds on the next tick.</summary>
    public void SetEnabled(bool enabled)
    {
        IReadOnlyList<Guid>? notifyEmpty = null;
        lock (_gate)
        {
            if (_disposed || _enabled == enabled)
            {
                return;
            }

            _enabled = enabled;
            _epoch++;
            _needsSeed = true;
            _instancesByGame.Clear();
            if (!enabled && _runningIds.Count > 0)
            {
                _runningIds.Clear();
                notifyEmpty = [];
            }
        }

        if (notifyEmpty is not null)
        {
            RunningGamesChanged?.Invoke(notifyEmpty);
        }
    }

    /// <summary>Marks the watched configuration as changed: the next tick
    /// re-seeds and any in-flight tick from the old epoch is discarded.</summary>
    public void NotifyConfigurationChanged()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _epoch++;
            _needsSeed = true;
        }
    }

    /// <summary>One deterministic poll tick. Source/provider exceptions
    /// propagate to the caller (the production loop catches and skips the
    /// tick, fail-closed); tests drive this directly with a fake source.</summary>
    public GamePollResult PollOnce()
    {
        long epochAtStart;
        IReadOnlyList<WatchedGame> watched;
        lock (_gate)
        {
            if (_disposed || !_enabled)
            {
                return GamePollResult.NotApplied;
            }

            epochAtStart = _epoch;
            watched = _watchedProvider();
        }

        if (watched.Count == 0)
        {
            return ApplyTick(epochAtStart, watched, []);
        }

        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (WatchedGame game in watched)
        {
            string fileName = Path.GetFileNameWithoutExtension(game.NormalizedPath);
            if (fileName.Length > 0)
            {
                candidates.Add(fileName);
            }
        }

        // Outside the lock: enumeration may be slow, and a configuration
        // change meanwhile must be able to bump the epoch (stale discard).
        IReadOnlyList<string> resolvedPaths = candidates.Count == 0
            ? []
            : _snapshotSource(candidates);

        return ApplyTick(epochAtStart, watched, resolvedPaths);
    }

    private GamePollResult ApplyTick(
        long epochAtStart,
        IReadOnlyList<WatchedGame> watched,
        IReadOnlyList<string> resolvedPaths)
    {
        // Instance counts per normalized path (duplicates = instances).
        var countsByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in resolvedPaths)
        {
            if (GameBindingRules.TryNormalizeExePath(path, out string normalized))
            {
                countsByPath[normalized] = countsByPath.TryGetValue(normalized, out int n) ? n + 1 : 1;
            }
        }

        GamePollResult result;
        IReadOnlyList<Guid>? runningNotify = null;
        IReadOnlyList<GameLaunchEdge>? edgeNotify = null;
        lock (_gate)
        {
            if (_disposed || !_enabled || _epoch != epochAtStart)
            {
                return GamePollResult.NotApplied;
            }

            var current = new Dictionary<Guid, int>(watched.Count);
            var runningNow = new HashSet<Guid>();
            foreach (WatchedGame game in watched)
            {
                int instances = countsByPath.TryGetValue(game.NormalizedPath, out int n) ? n : 0;
                current[game.Id] = instances;
                if (instances > 0)
                {
                    runningNow.Add(game.Id);
                }
            }

            bool wasSeed = _needsSeed;
            var edges = new List<GameLaunchEdge>();
            if (!wasSeed)
            {
                // E18.5 (owner clarification): ambiguity is judged by the
                // rising edges of ALL registered games, bound or not — an
                // unbound game launching in the same poll tick makes the
                // order of two launches ambiguous, so no preset is applied.
                var allRising = new HashSet<Guid>();
                var boundRising = new List<WatchedGame>();
                foreach (WatchedGame game in watched)
                {
                    int before = _instancesByGame.TryGetValue(game.Id, out int b) ? b : 0;
                    if (before == 0 && current[game.Id] > 0)
                    {
                        allRising.Add(game.Id);
                        if (game.HasBinding)
                        {
                            boundRising.Add(game);
                        }
                    }
                }

                bool ambiguous = allRising.Count >= 2;
                foreach (WatchedGame game in boundRising)
                {
                    // D-25: capture the binding snapshot at edge time; readers
                    // must not re-read the live games list after the tick.
                    edges.Add(new GameLaunchEdge(game.Id, ambiguous, game.PresetId));
                }
            }

            _needsSeed = false;
            _instancesByGame.Clear();
            foreach ((Guid id, int instances) in current)
            {
                _instancesByGame[id] = instances;
            }

            if (!_runningIds.SetEquals(runningNow))
            {
                _runningIds.Clear();
                _runningIds.UnionWith(runningNow);
                runningNotify = [.. runningNow];
            }

            result = new GamePollResult(true, wasSeed, [.. runningNow], edges);
            edgeNotify = edges;
        }

        // E18.2: re-check the epoch before notifying — a toggle-off or
        // configuration change that landed after the state was computed
        // (but before subscribers run) must not let this tick repaint
        // indicators or fire launch edges. SetEnabled(false) raises its
        // own empty-set notification and bumps the epoch, so a suppressed
        // tick can never resurrect running state after a disable.
        if (runningNotify is not null && IsCurrentEpoch(epochAtStart))
        {
            RunningGamesChanged?.Invoke(runningNotify);
        }

        if (edgeNotify is not null)
        {
            foreach (GameLaunchEdge edge in edgeNotify)
            {
                if (IsCurrentEpoch(epochAtStart))
                {
                    LaunchEdgeDetected?.Invoke(edge);
                }
            }
        }

        return result;
    }

    private bool IsCurrentEpoch(long epoch)
    {
        lock (_gate)
        {
            return !_disposed && _epoch == epoch;
        }
    }

    /// <summary>Production loop: immediate seed tick, then one tick per
    /// second. A failing tick is skipped (fail-closed, state untouched);
    /// cancellation stops the loop promptly.</summary>
    public async Task RunLoopAsync(CancellationToken token)
    {
        try
        {
            PollOnceSafe();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (!token.IsCancellationRequested)
            {
                if (!await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    break;
                }

                PollOnceSafe();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown path.
        }
    }

    private void PollOnceSafe()
    {
        try
        {
            PollOnce();
        }
        catch (Exception)
        {
            // Fail-closed: a broken snapshot never changes indicator or
            // episode state and never reaches the device (device writes
            // start in E18.3 behind their own prechecks).
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _enabled = false;
            _needsSeed = true;
            _instancesByGame.Clear();
            _runningIds.Clear();
        }
    }
}
