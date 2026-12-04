using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Cntryl.Pants.Cloud.Internal;
using Cntryl.Pants.Storage;
using Cntryl.Pants.Storage.Internal.IO;
using Cntryl.Pants.Storage.Internal.Wal;

namespace Cntryl.Pants.Runtime.Internal;

sealed class Actor : IAsyncDisposable
{
    static readonly TimeSpan ProviderStartupCleanupTimeout = TimeSpan.FromSeconds(1);
    static readonly TimeSpan InitialCloudWalSealRetryDelay = TimeSpan.FromMilliseconds(25);
    static readonly TimeSpan MaximumCloudWalSealRetryDelay = TimeSpan.FromSeconds(1);
    readonly Lock _cloudWalSealDeadlineGate = new();
    readonly Action<long>? _commitAdmittedObserver;
    readonly CloudDurabilityWaitState _cloudDurabilityWaits;
    readonly HashSet<Task> _cloudWalSealDeadlineTasks = [];
    readonly Lock _directReadAdmissionGate = new();
    readonly CancellationTokenSource _loopCancellation = new();

    readonly ConcurrentDictionary<ColumnFamilyIdentity, byte> _writeStallHints =
        new(ColumnFamilyIdentityComparer.Instance);

    /// <summary>
    ///     Column-family ids whose published level-0 debt is high enough that the hard admission
    ///     ceiling could be reached, republished with every read snapshot.
    /// </summary>
    /// <remarks>
    ///     The soft memtable stall is gated on a hint left by the family's previous commit, which is
    ///     fine for pressure a caller is already generating. L0 debt is different: it accrues because
    ///     compaction fell behind, so a family's first write after reopening onto a deep L0 would
    ///     otherwise skip admission entirely. This set is read lock-free on the commit path so the
    ///     ceiling is consulted without a coordinator round-trip per commit; the coordinator still
    ///     makes the authoritative decision.
    /// </remarks>
    volatile ImmutableHashSet<uint> _l0AdmissionWatchlist = [];

    int _activeCompactionRequests;
    bool _backgroundCompactionEnabled;
    bool _backgroundCompactionPending;
    Task<CompactionResult>? _backgroundCompactionCompletion;
    readonly CloudCompactionOutputPublisher? _cloudCompactionOutputPublisher;
    uint? _lastScheduledCompactionColumnFamilyId;
    readonly CloudDdlCoordinator? _cloudDdlCoordinator;
    readonly CloudFlushRetryScheduler _cloudFlushRetries;
    readonly CloudLeaseCoordinator? _cloudLease;
    readonly CancellationTokenSource? _cloudLeaseCancellation;
    readonly Task? _cloudLeaseHeartbeat;
    CloudWorkScheduler _cloudMaintenanceScheduler = null!;
    CloudMemtableSegmentTracker? _cloudMemtableSegments;
    readonly bool _cloudMode;
    readonly ICloudPersistence? _cloudPersistence;
    CloudWorkScheduler _cloudWalDrainScheduler = null!;
    CloudWorkScheduler _cloudWalRetirementScheduler = null!;
    RuntimeWorker _cloudWalRetirementWorker = null!;
    CloudWalSealController? _cloudWalSealController;
    CancellationTokenSource? _cloudWalSealDeadlineCancellation;
    bool _cloudWalSealPending;
    readonly CloudWalUploadTracker _cloudWalUploads;
    RuntimeWorker _cloudWorker = null!;
    Channel<IRuntimeCommand> _commands = null!;
    long _commandsEnqueued;
    CompactionRuntimeService _compactionRuntime = null!;
    DatabaseVersion _currentVersion = null!;
    int _deferredCompactionScheduled;
    Task? _deferredCompactionTask;
    readonly LocalDiskStore? _diskStore;
    readonly WalRetirementDiagnostics _walRetirementDiagnostics;
    int _disposed;
    readonly IFailpointHandler _failpoints;
    FlushRuntimeService _flushRuntime = null!;
    bool _garbageCollectionPending;
    object? _publicationGarbageCollectionQueued;
    long _publicationGarbageCollectionRequestVersion;
    RuntimeWorker _garbageCollectionWorker = null!;
    readonly HybridCacheManager? _hybridCache;
    readonly SpillRunRetirement _spillRetirement = new(new FileSystemSpillFileRemover());
    ImmutableFlushPipeline _immutableFlushPipeline = null!;
    Task _loopTask = null!;
    readonly TaskCompletionSource _ownedRuntimeResourcesReleased = new(
        TaskCreationOptions.RunContinuationsAsynchronously);
    RuntimeWorker _manifestWorker = null!;
    long _nextRuntimeRequestId;
    long _nextVerificationBarrierToken;
    readonly RuntimePlan _options;
    Exception? _commitApplyFailure;
    int _persistenceAnomaly;
    PantsRuntimeMetrics _publishedRuntimeMetrics = new();
    int _queuedCommands;
    bool _readAmplificationCompactionPending;
    bool _recoveredMemtableFlushPending;
    RuntimeMetricsSnapshotFactory _runtimeMetricsSnapshotFactory = null!;
    readonly RuntimeResponseRegistry _runtimeResponses;
    readonly TimeProvider _runtimeTimeProvider;
    readonly ResourceBudget _readMetadataBudget;
    readonly CompactionMemory _compactionMemory;
    bool _shutdownPreparationCompleted;
    bool _shutdownRequested;
    int _snapshotReleaseCollectionRequired;

    readonly RuntimeState _state;
    readonly StorageVerificationDelegate _storageVerifier;
    readonly bool _usesRemoteSstVerification;
    readonly RuntimeTelemetry _telemetry;
    OnlineVerificationBarrier? _verificationBarrier;
    readonly VerificationBarrierResponseDelegate _verificationBarrierResponse;
    TaskCompletionSource? _verificationMaintenanceCompletion;
    ulong _walCloudDurableSequence;
    readonly WalMetricsRecorder _walMetrics;
    WalRuntimeService _walRuntime = null!;
    bool _workersStarted;

    /// <summary>
    ///     Assigns every dependency resolved synchronously or asynchronously by
    ///     <see cref="OpenAsync" /> before any storage backend I/O begins. The remaining fields are
    ///     populated by <see cref="FinishStartupAsync" />, which runs recovery and worker startup as
    ///     genuine instance methods (for example <see cref="EnsureCloudWriteAuthorityValid" /> and
    ///     <see cref="DrainCloudWalBacklogAsync(CancellationToken)" />) against this already-constructed
    ///     instance.
    /// </summary>
    Actor(
        RuntimePlan options,
        bool backgroundCompactionEnabled,
        RuntimeTelemetry telemetry,
        WalMetricsRecorder walMetrics,
        CloudWalUploadTracker cloudWalUploads,
        CloudFlushRetryScheduler cloudFlushRetries,
        StorageVerificationDelegate storageVerifier,
        bool usesRemoteSstVerification,
        VerificationBarrierResponseDelegate verificationBarrierResponse,
        IFailpointHandler failpoints,
        TimeProvider runtimeTimeProvider,
        RuntimeResponseRegistry runtimeResponses,
        ResourceBudget readMetadataBudget,
        CompactionMemory compactionMemory,
        RuntimeState state,
        bool cloudMode,
        LocalDiskStore? diskStore,
        ICloudPersistence? cloudPersistence,
        CloudCompactionOutputPublisher? cloudCompactionOutputPublisher,
        CloudDdlCoordinator? cloudDdlCoordinator,
        CloudLeaseCoordinator? cloudLease,
        CancellationTokenSource? cloudLeaseCancellation,
        Task? cloudLeaseHeartbeat,
        ulong walCloudDurableSequence,
        HybridCacheManager? hybridCache,
        WalRetirementDiagnostics walRetirementDiagnostics,
        Action<long>? commitAdmittedObserver
    )
    {
        _options = options;
        _backgroundCompactionEnabled = backgroundCompactionEnabled;
        _telemetry = telemetry;
        _walMetrics = walMetrics;
        _cloudWalUploads = cloudWalUploads;
        _cloudFlushRetries = cloudFlushRetries;
        _storageVerifier = storageVerifier;
        _usesRemoteSstVerification = usesRemoteSstVerification;
        _verificationBarrierResponse = verificationBarrierResponse;
        _failpoints = failpoints;
        _runtimeTimeProvider = runtimeTimeProvider;
        _walRetirementDiagnostics = walRetirementDiagnostics;
        _runtimeResponses = runtimeResponses;
        _readMetadataBudget = readMetadataBudget;
        _compactionMemory = compactionMemory;
        _state = state;
        _cloudMode = cloudMode;
        _diskStore = diskStore;
        state.WriteAdmission = new WriteAdmission(options.WriteBackpressure, runtimeTimeProvider, failpoints);
        diskStore?.SetBackgroundWriteLimiter(state.WriteAdmission.Limiter);

        if (cloudMode)
        {
            diskStore?.DisableLocalWalPruning();
        }


        _cloudPersistence = cloudPersistence;
        _cloudCompactionOutputPublisher = cloudCompactionOutputPublisher;
        _cloudDdlCoordinator = cloudDdlCoordinator;
        _cloudLease = cloudLease;
        _cloudLeaseCancellation = cloudLeaseCancellation;
        _cloudLeaseHeartbeat = cloudLeaseHeartbeat;
        _walCloudDurableSequence = walCloudDurableSequence;
        _hybridCache = hybridCache;
        _commitAdmittedObserver = commitAdmittedObserver;
        _cloudDurabilityWaits = new CloudDurabilityWaitState(runtimeTimeProvider, options.RuntimeResponseTimeout,
            () => Volatile.Read(ref _walCloudDurableSequence),
            EnsureReadAuthority, RequestCloudDurabilityAsync);

        if (hybridCache is not null)
        {
            diskStore?.SetMaximumMoveSstSizeBytes(Math.Max(1, hybridCache.CompactionStagingWindowBytes / 4));
        }

    }

    public bool IsPrimaryLeaseHealthy =>
        (_diskStore?.IsLeaseHealthy ?? true) && (_cloudLease?.IsHealthy ?? true);

    public ulong GetCloudDurableSequence()
    {
        RequireCloudDurability();
        return Volatile.Read(ref _walCloudDurableSequence);
    }

    public ValueTask<bool> WaitForCloudDurableAsync(ulong sequence, TimeSpan timeout, CancellationToken cancellationToken)
    {
        RequireCloudDurability();
        return _cloudDurabilityWaits.WaitAsync(sequence, timeout, cancellationToken);
    }

    void RequireCloudDurability()
    {
        if (!_cloudMode)
        {
            throw PantsException.InvalidArgument("Cloud durability requires cloud-backed storage.");
        }
    }

    async ValueTask RequestCloudDurabilityAsync(
        ulong sequence,
        OperationDeadline deadline,
        Action<Exception?> admitted,
        CancellationToken cancellationToken
    )
    {
        _ = await SendWithinDeadlineAsync(async (state, _) =>
        {
            try
            {
                EnsureReadAuthority();

                if (Volatile.Read(ref _walCloudDurableSequence) >= sequence)
                {
                    admitted(null);
                    return true;
                }


                if (deadline.IsExpired)
                {
                    throw new PantsTimeoutException("The cloud confirmation deadline expired before WAL seal admission.");
                }

                EnsureCloudWriteAuthorityValid();
                ThrowIfShuttingDown(state);
                ThrowIfVerificationInProgress();
                var seal = await SealWalForCloudAsync().ConfigureAwait(false);

                if (seal.Segment is not null)
                {
                    _cloudWalSealController?.RecordSeal();
                    CancelCloudWalSealDeadline();
                }

                var openFirstSequence = _diskStore?.CaptureWalSequenceBoundary().FirstSequence ?? 0;
                var failure = seal.PostRotationFailure;

                if (failure is null && !_cloudWalUploads.Covers(sequence, openFirstSequence) &&
                    Volatile.Read(ref _walCloudDurableSequence) < sequence)
                {
                    failure = new PantsInternalException($"No cloud WAL publication covers sequence {sequence}.");
                }
                // Register the response obligation before publication can acknowledge or fail.
                // Even a failed seal keeps its admitted physical publication separately owned.

                admitted(failure);
                ScheduleCloudWalBacklogDrain();

                if (failure is not null)
                {
                    ExceptionDispatchInfo.Capture(failure).Throw();
                }

                return true;
            }
            catch (Exception failure)
            {
                admitted(failure);
                throw;
            }
        }, cancellationToken, enforceRuntimeResponseTimeout: false,
            awaitAdmissionIndefinitely: true,
            suppliedDeadline: deadline).ConfigureAwait(false);
    }

    internal bool HasPreparedStartupAuthority =>
        (_diskStore?.HasKnownValidLease ?? true) && (_cloudLease?.HasKnownValidLease ?? true);

    internal Task OwnedRuntimeResourcesReleased => _ownedRuntimeResourcesReleased.Task;

    internal long CommandsEnqueued => Volatile.Read(ref _commandsEnqueued);

    internal bool IsDiskStoreDisposed => _diskStore?.IsDisposed ?? true;

    internal bool AreOwnedRuntimeResourcesDisposed =>
        _cloudFlushRetries.IsDisposed &&
        _cloudWalDrainScheduler.IsDisposed &&
        _cloudMaintenanceScheduler.IsDisposed &&
        _cloudWalRetirementScheduler.IsDisposed &&
        _cloudWorker.IsDisposed &&
        _cloudWalRetirementWorker.IsDisposed &&
        _walRuntime.IsDisposed &&
        _flushRuntime.IsDisposed &&
        _compactionRuntime.IsDisposed &&
        _manifestWorker.IsDisposed &&
        _garbageCollectionWorker.IsDisposed &&
        IsDiskStoreDisposed;

    bool UsesBackgroundImmutableFlushes =>
        _diskStore is not null && _options.Storage is PantsStorageConfiguration.Local;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            await _ownedRuntimeResourcesReleased.Task.ConfigureAwait(false);
            return;
        }

        _cloudDurabilityWaits.StopForShutdown();
        _state.WriteAdmission?.Limiter?.BeginDrain();
        Exception? cleanupFailure = null;
        Exception? loopFailure = null;
        PantsTimeoutException? workerDisposalFailure = null;

        async ValueTask CaptureCleanupAsync(Func<ValueTask> cleanup)
        {
            try
            {
                await cleanup().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                cleanupFailure ??= exception;
            }
        }

        void CaptureCleanup(Action cleanup)
        {
            try
            {
                cleanup();
            }
            catch (Exception exception)
            {
                cleanupFailure ??= exception;
            }
        }

        var cloudWalSealDeadlineTasks = CancelCloudWalSealDeadlinesForDisposal();

        if (cloudWalSealDeadlineTasks.Length != 0)
        {
            try
            {
                await Task.WhenAll(cloudWalSealDeadlineTasks).ConfigureAwait(false);
            }
            catch (Exception)
            {
                Volatile.Write(ref _persistenceAnomaly, 1);
            }
        }


        await CaptureCleanupAsync(_cloudFlushRetries.DisposeAsync).ConfigureAwait(false);
        _compactionRuntime.CancelOperations();
        _commands.Writer.TryComplete();

        try
        {
            await _loopTask.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            loopFailure = exception;
        }


        await CaptureCleanupAsync(_cloudWalDrainScheduler.DisposeAsync).ConfigureAwait(false);
        await CaptureCleanupAsync(_cloudMaintenanceScheduler.DisposeAsync).ConfigureAwait(false);
        await CaptureCleanupAsync(_cloudWalRetirementScheduler.DisposeAsync).ConfigureAwait(false);
        var stuckWorkers = new List<Task>();
        await DisposeWorkerAsync(_cloudWorker).ConfigureAwait(false);
        await DisposeWorkerAsync(_cloudWalRetirementWorker).ConfigureAwait(false);

        await CaptureCleanupAsync(_walRuntime.DisposeAsync).ConfigureAwait(false);
        await CaptureCleanupAsync(_flushRuntime.DisposeAsync).ConfigureAwait(false);
        await CaptureCleanupAsync(_compactionRuntime.DisposeAsync).ConfigureAwait(false);
        await DisposeWorkerAsync(_manifestWorker).ConfigureAwait(false);
        await DisposeWorkerAsync(_garbageCollectionWorker).ConfigureAwait(false);

        if (stuckWorkers.Count != 0)
        {
            // A worker loop that outlived its disposal deadline may still be mid-operation. The
            // lease, the LOCK and the store stay held until it has actually exited, so a
            // successor cannot take over while it runs.
            _ = ReleaseOwnedResourcesAfterWorkersExitAsync(stuckWorkers);
        }
        else
        {
            await ReleaseOwnedResourcesAsync().ConfigureAwait(false);
        }


        async Task DisposeWorkerAsync(RuntimeWorker worker)
        {
            try
            {
                await worker.DisposeAsync().ConfigureAwait(false);
            }
            catch (PantsTimeoutException exception)
            {
                stuckWorkers.Add(worker.Completion);
                workerDisposalFailure ??= exception;
                cleanupFailure ??= exception;
            }
            catch (Exception exception)
            {
                if (!worker.Completion.IsCompleted)
                {
                    stuckWorkers.Add(worker.Completion);
                    workerDisposalFailure ??= new PantsTimeoutException(
                        "Runtime worker disposal failed while its worker loop was still active.",
                        exception);
                }

                cleanupFailure ??= exception;
            }
        }

        async Task ReleaseOwnedResourcesAsync()
        {
            try
            {
                if (_cloudLeaseCancellation is not null)
                {
                    await CaptureCleanupAsync(() => new ValueTask(_cloudLeaseCancellation.CancelAsync()))
                        .ConfigureAwait(false);
                }

                if (_cloudLeaseHeartbeat is not null)
                {
                    await CaptureCleanupAsync(() => new ValueTask(_cloudLeaseHeartbeat))
                        .ConfigureAwait(false);
                }

                if (_cloudLease is not null)
                {
                    try
                    {
                        await _cloudLease.ReleaseAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (PantsException)
                    {
                        // A failed release leaves the bounded lease to expire naturally.
                    }
                }

                CaptureCleanup(() => _cloudLeaseCancellation?.Dispose());
                CaptureCleanup(() => _cloudLease?.Dispose());

                if (_cloudPersistence is not null)
                {
                    await CaptureCleanupAsync(_cloudPersistence.DisposeAsync).ConfigureAwait(false);
                }


                CaptureCleanup(() => _hybridCache?.Dispose());
                CaptureCleanup(() => _diskStore?.Dispose());
                CaptureCleanup(_loopCancellation.Dispose);
            }
            finally
            {
                // A worker may finish after the loop closes and never install its timestamp
                // receipt. Remaining attempted generations cannot represent complete evidence.
                if (_state.ImmutableMemtableFlushes.Values.Any(static flush => flush.Attempts > 0))
                {
                    _state.MetadataAccounting.Invalidate();
                }

                _state.MetadataAccounting.SealPublications();
                _ownedRuntimeResourcesReleased.TrySetResult();
            }
        }

        async Task ReleaseOwnedResourcesAfterWorkersExitAsync(IReadOnlyCollection<Task> workers)
        {
            try
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A failed worker is still stopped; ownership can be released after its loop exits.
            }

            await ReleaseOwnedResourcesAsync().ConfigureAwait(false);
        }

        var failure = workerDisposalFailure ?? loopFailure ?? cleanupFailure;

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    public static ValueTask<Actor> OpenAsync(
        RuntimePlan options,
        IPantsClock ttlClock,
        RuntimeTelemetry telemetry,
        RuntimeDependencies dependencies,
        CancellationToken cancellationToken = default
    ) =>
        OpenAsync(options, ttlClock, telemetry, dependencies, null, cancellationToken);

    internal static async ValueTask<Actor> OpenAsync(
        RuntimePlan options,
        IPantsClock ttlClock,
        RuntimeTelemetry telemetry,
        RuntimeDependencies dependencies,
        StartupScope? startupScope,
        CancellationToken cancellationToken
    )
    {
        startupScope?.Check();
        cancellationToken.ThrowIfCancellationRequested();
        var runtimeTimeProvider = dependencies.RuntimeTimeProvider;
        using var recoveryWork = new RecoveryWorkSink(dependencies.RecoveryWorkCompleted, runtimeTimeProvider);
        var startupDeadline = new StartupOperations(startupScope);
        var backgroundCompactionEnabled = options.BackgroundCompaction;
        var walMetrics = new WalMetricsRecorder(telemetry);
        var cloudWalUploads = new CloudWalUploadTracker(telemetry);
        var cloudFlushRetries = new CloudFlushRetryScheduler(telemetry);
        var storageVerifier = dependencies.StorageVerifier;
        var verificationBarrierResponse = dependencies.VerificationBarrierResponse;
        var failpoints = dependencies.Failpoints;
        var runtimeResponses = new RuntimeResponseRegistry(telemetry, runtimeTimeProvider);
        var readMetadataBudget = new ResourceBudget(options.ScanMemoryPoolBytes);
        // Compaction merges and SST publication draw from one maintenance pool, taking turns
        // through one first-in, first-out gate.
        var maintenanceMemoryBudget = new ResourceBudget(options.CompactionMemoryPoolBytes);
        var maintenanceMemoryGate = new MaintenanceMemoryGate();
        var walRetirementSettings = new WalRetirementSettings(
            maintenanceMemoryBudget,
            maintenanceMemoryGate,
            WalRetirementSettings.DefaultPageBytes,
            dependencies.CloudWalRetirementQuantum ?? WalRetirementSettings.DefaultQuantum,
            runtimeTimeProvider);
        var catalogReadAdmission = new ProviderWalCatalogReadAdmission(
            maintenanceMemoryBudget,
            maintenanceMemoryGate);
        var catalogWriteAdmission = new CloudMetadataWriteAdmission(maintenanceMemoryBudget);
        var leaseClock = new NonDecreasingPantsClock(dependencies.LeaseClock);
        var leaseHeartbeatInterval = dependencies.LeaseHeartbeatInterval ??
                                     options.LeaseHeartbeatInterval;
        var state = new RuntimeState(ttlClock, telemetry,
            new MetadataAccountingOwner(runtimeTimeProvider),
            options.Storage is PantsStorageConfiguration.InMemory
                ? MetadataMedium.MemoryOnly
                : MetadataMedium.Persistent,
            options.Storage is PantsStorageConfiguration.Local
                ? MetadataOrigin.OrdinaryLocalFlush
                : MetadataOrigin.CloudFlush)
        {
            Sequence = dependencies.InitialMemorySequence ?? 0
        };
        var startupPhases = dependencies.StartupPhases;

        var cloudMode = false;
        LocalDiskStore? diskStore = null;
        ICloudPersistence? cloudPersistence = null;
        CloudCompactionOutputPublisher? cloudCompactionOutputPublisher = null;
        long? compactionOutputPartitionTargetBytes = null;
        CloudDdlCoordinator? cloudDdlCoordinator = null;
        CloudLeaseCoordinator? cloudLease = null;
        CancellationTokenSource? cloudLeaseCancellation = null;
        Task? cloudLeaseHeartbeat = null;
        HybridCacheManager? hybridCache = null;
        var walCloudDurableSequence = 0UL;
        var walRetirementDiagnostics = new WalRetirementDiagnostics();
        using var cachePathLock = options.Storage switch
        {
            PantsStorageConfiguration.Cloud providerCloud => DatabasePathLock.Acquire(providerCloud.LocalCachePath),
            PantsStorageConfiguration.SimulatedCloud simulatedCloud => DatabasePathLock.Acquire(simulatedCloud.LocalCachePath),
            _ => null
        };

        switch (options.Storage)
        {
            case PantsStorageConfiguration.InMemory:
                cloudMode = false;
                break;
            case PantsStorageConfiguration.Local local:
                diskStore = await OpenDiskStoreAsync(
                    startupDeadline,
                    token => LocalDiskStore.Open(
                        local.Path,
                        state,
                        options.MinimumEpoch,
                        options.RecoveryPolicy,
                        options.PerformanceGoal,
                        options.LeaseClockSkewTolerance,
                        options.LeaseLossCallback,
                        dependencies.Failpoints,
                        options.Compaction,
                        options.TargetSstSizeBytes,
                        options.BlockCachePolicy,
                        options.ReadResourceBudgetBytes,
                        leaseHeartbeatInterval,
                        startupPhases: startupPhases,
                        leaseClock: leaseClock,
                        leaseTimeToLive: options.LeaseTimeToLive,
                        leaseTimeProvider: runtimeTimeProvider,
                        recoveryCheckpointBytes: options.MemtableSizeLimitBytes,
                        walRetirementDiagnostics: walRetirementDiagnostics,
                        flushWorkingMemoryLimitBytes: options.FlushWorkingMemoryLimitBytes,
                        recoveryWork: recoveryWork,
                        startupScope: startupScope,
                        recoveryCancellationToken: token),
                    cancellationToken).ConfigureAwait(false);
                cloudMode = false;
                break;
            case PantsStorageConfiguration.SimulatedCloud simulated:
                var simulatedRoot = StoragePathGuard.CanonicalizeRoot(simulated.LocalCachePath);
                StoragePathGuard.EnsureTreeHasNoLinks(simulatedRoot);
                cloudLease = new CloudLeaseCoordinator(
                    new CloudObjectLeaseStore(new SimulatedCloudObjectStore(Path.Combine(simulatedRoot, "cloud_store")),
                        PantsCloudObjectLayout.LeaseObjectKey), leaseClock,
                    $"pants-{Environment.ProcessId}-{Guid.NewGuid():N}", options.LeaseTimeToLive,
                    options.LeaseClockSkewTolerance, options.LeaseLossCallback, runtimeTimeProvider, options.StorageTimeout);
                try
                {
                    ulong simulatedEpoch;
                    using (startupPhases.Measure(StartupPhase.Lease))
                    {
                        var floor = Math.Max(options.MinimumEpoch, Math.Max(
                            SimulatedCloudPersistence.ReadStartupFencingEpoch(simulatedRoot),
                            LocalDiskStore.ReadStartupEpochFloor(simulatedRoot)));
                        simulatedEpoch = await startupDeadline.RunMutationAsync(
                            token => cloudLease.AcquireAsync(floor, startupScope, token), cancellationToken)
                            .ConfigureAwait(false);
                    }
                    cloudLeaseCancellation = new CancellationTokenSource();
                    cloudLeaseHeartbeat = RunCloudLeaseHeartbeatAsync(cloudLease, leaseHeartbeatInterval,
                        runtimeTimeProvider, cloudLeaseCancellation.Token);
                    SimulatedCloudHydrationResult simulatedHydration;
                    using (startupPhases.Measure(StartupPhase.CloudControlHydration))
                    {
                        simulatedHydration = await startupDeadline.RunAsync(token =>
                        {
                            token.ThrowIfCancellationRequested();
                            cloudLease.EnsureValid();
                            cachePathLock!.EnsureValid(simulatedRoot);
                            return ValueTask.FromResult(SimulatedCloudPersistence.PrepareLocalCache(
                                simulatedRoot, options.RecoveryPolicy));
                        }, cancellationToken).ConfigureAwait(false);
                    }

                    if (simulatedHydration.RequiresSalvage)
                    {
                        state.MarkSalvageMode();
                    }

                    walCloudDurableSequence = simulatedHydration.CloudDurableSequence;
                    hybridCache = new HybridCacheManager(
                        simulated.LocalStorageBudgetBytes ??
                        HybridStorageBudgetPolicy.DefaultMaximumLocalBytes,
                        dependencies.Failpoints);
                    diskStore = await OpenDiskStoreAsync(
                        startupDeadline,
                        token => LocalDiskStore.Open(
                            simulatedRoot,
                            state,
                            Math.Max(simulatedHydration.MinimumWriterEpoch, simulatedEpoch - 1),
                            options.RecoveryPolicy,
                            options.PerformanceGoal,
                            options.LeaseClockSkewTolerance,
                            options.LeaseLossCallback,
                            dependencies.Failpoints,
                            options.Compaction,
                            options.TargetSstSizeBytes,
                            options.BlockCachePolicy,
                            options.ReadResourceBudgetBytes,
                            leaseHeartbeatInterval,
                            new SimulatedCloudSstSourceFactory(simulatedRoot),
                            startupPhases,
                            leaseClock,
                            options.LeaseTimeToLive,
                            remoteNextWalSegmentId: simulatedHydration.NextWalSegmentId,
                            remoteWalHead: simulatedHydration.WalHead,
                            remoteSequenceFloor: simulatedHydration.SequenceFloor,
                            remoteWalSegments: simulatedHydration.RemoteWalSegments,
                            recoveryCheckpointBytes: options.MemtableSizeLimitBytes,
                            hybridCache: hybridCache,
                            maximumReplayableTransactionBytes: options.MaximumReplayableTransactionBytes,
                            deferWalReplay: true,
                            walRetirementDiagnostics: walRetirementDiagnostics,
                            validateLocalWalHistoryContinuity: true,
                            localWalHistoryValidationStartSegmentId: simulatedHydration.NextWalSegmentId,
                            flushWorkingMemoryLimitBytes: options.FlushWorkingMemoryLimitBytes,
                            recoveryWork: recoveryWork,
                            startupLock: cachePathLock,
                            startupScope: startupScope,
                            recoveryCancellationToken: token),
                        cancellationToken).ConfigureAwait(false);
                    var simulatedPersistence = new SimulatedCloudPersistence(
                        simulatedRoot,
                        diskStore.WriterEpoch,
                        dependencies.Failpoints,
                        SstPublicationAdmission.DeferredWhenBusy(
                            maintenanceMemoryBudget,
                            maintenanceMemoryGate),
                        cloudLease);
                    simulatedPersistence.BindSstDeletionAuthority(
                        diskStore.GetCloudSstDeletionCandidates,
                        diskStore.AcknowledgeCloudSstDeletion);
                    cloudPersistence = simulatedPersistence;
                    var simulatedCompactionPublicationAdmission =
                        SstPublicationAdmission.WithinCompactionRound(maintenanceMemoryBudget);
                    compactionOutputPartitionTargetBytes =
                        simulatedCompactionPublicationAdmission.PartitionTargetBytes;
                    cloudCompactionOutputPublisher = new SimulatedCloudCompactionPublisher(
                        simulatedRoot,
                        dependencies.Failpoints,
                        simulatedCompactionPublicationAdmission).PublishAsync;
                    cloudDdlCoordinator = new CloudDdlCoordinator(
                        simulatedRoot,
                        simulatedPersistence,
                        diskStore,
                        dependencies.Failpoints);
                    cloudMode = true;
                }
                catch
                {
                    if (startupScope is not null)
                    {
                        await startupScope.WaitForCancellationCallbacksAsync().ConfigureAwait(false);
                    }

                    await CleanupFailedProviderStartupAsync(cloudLease, diskStore,
                        cloudLeaseCancellation, cloudLeaseHeartbeat).ConfigureAwait(false);

                    if (cloudPersistence is not null)
                    {
                        try { await cloudPersistence.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception) { }
                    }

                    hybridCache?.Dispose();
                    throw;
                }

                break;
            case PantsStorageConfiguration.Cloud cloud:
                var objectStores = await startupDeadline.RunAsync(
                    token => ProviderObjectStoreSet.OpenAsync(
                        cloud.Topology,
                        options.StorageTimeout,
                        dependencies.CloudHttpClient,
                        dependencies.RuntimeTimeProvider,
                        token),
                    cancellationToken).ConfigureAwait(false);
                ProviderCloudPersistence? providerPersistence = null;
                try
                {
                    cloudLease = new CloudLeaseCoordinator(
                        new CloudObjectLeaseStore(
                            objectStores.Control,
                            PantsCloudObjectLayout.LeaseObjectKey),
                        leaseClock,
                        $"pants-{Environment.ProcessId}-{Guid.NewGuid():N}",
                        options.LeaseTimeToLive,
                        options.LeaseClockSkewTolerance,
                        options.LeaseLossCallback,
                        dependencies.RuntimeTimeProvider,
                        options.StorageTimeout);
                    ulong cloudEpoch;
                    using (startupPhases.Measure(StartupPhase.Lease))
                    {
                        // The floor covers the catalog's fencing epoch and any caller-supplied
                        // minimum, so a deleted lease object cannot regress below recovered state.
                        var catalogFloor = await startupDeadline.RunAsync(
                                token => new ProviderWalCatalogStore(
                                        objectStores.Wal,
                                        static bytes => ProviderCloudPersistence.DecodeCatalogForFloor(bytes.Span),
                                        static () => { },
                                        static _ => ValueTask.CompletedTask,
                                        catalogReadAdmission,
                                        catalogWriteAdmission)
                                    .ReadFencingEpochAsync(token),
                                cancellationToken)
                            .ConfigureAwait(false);
                        var leaseFloor = Math.Max(options.MinimumEpoch, catalogFloor);
                        cloudEpoch = await startupDeadline.RunMutationAsync(
                                token => cloudLease.AcquireAsync(leaseFloor, startupScope, token),
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    cloudLeaseCancellation = new CancellationTokenSource();
                    cloudLeaseHeartbeat = RunCloudLeaseHeartbeatAsync(
                        cloudLease,
                        leaseHeartbeatInterval,
                        dependencies.RuntimeTimeProvider,
                        cloudLeaseCancellation.Token);

                    await startupDeadline.RunMutationAsync(
                        async token =>
                        {
                            using var authority = new CloudMetadataAuthority(objectStores.Control, cloudLease, maintenanceMemoryBudget);
                            await authority.ClaimAsync(token).ConfigureAwait(false);
                            return true;
                        },
                        cancellationToken).ConfigureAwait(false);

                    ProviderCloudHydrationResult hydration;
                    using (startupPhases.Measure(StartupPhase.CloudControlHydration))
                    {
                        async ValueTask ValidateProviderStartupAuthorityAsync(CancellationToken token)
                        {
                            await cloudLease.ValidateRemoteAsync(token).ConfigureAwait(false);
                            cachePathLock!.EnsureValid(cloud.LocalCachePath);
                        }
                        ValueTask<ProviderCloudHydrationResult> HydrateProviderAsync(CancellationToken token) =>
                            ProviderCloudPersistence.HydrateLocalCacheAsync(
                                cloud.LocalCachePath, objectStores.Wal, objectStores.Sst, objectStores.Control,
                                options.RecoveryPolicy, ValidateProviderStartupAuthorityAsync, token,
                                catalogReadAdmission: catalogReadAdmission, catalogWriteAdmission: catalogWriteAdmission,
                                controlMetadataMemoryBudget: maintenanceMemoryBudget,
                                recoveryWork: recoveryWork);
                        hydration = await startupDeadline.RunAsync(
                                HydrateProviderAsync,
                                cancellationToken)
                            .ConfigureAwait(false);

                        if (hydration.RequiresBootstrap)
                        {
                            hydration = await startupDeadline.RunMutationAsync(
                                token => ProviderCloudMetadataBootstrap.PublishAndHydrateAsync(
                                    cloud.LocalCachePath, objectStores.Wal, objectStores.Sst, objectStores.Control,
                                    cloudLease, maintenanceMemoryBudget, catalogReadAdmission, catalogWriteAdmission,
                                    cachePathLock!, HydrateProviderAsync, token),
                                cancellationToken).ConfigureAwait(false);

                            if (hydration.RequiresBootstrap)
                            {
                                throw new PantsRecoveryFailedException("The first cloud metadata generation was not confirmed.");
                            }
                        }
                    }

                    if (hydration.RequiresSalvage)
                    {
                        state.MarkSalvageMode();
                    }

                    hybridCache = new HybridCacheManager(
                        dependencies.HybridLocalStorageBudgetBytes ??
                        cloud.LocalStorageBudgetBytes ??
                        HybridStorageBudgetPolicy.DefaultMaximumLocalBytes,
                        dependencies.Failpoints);
                    var mirrorPublicationAdmission = SstPublicationAdmission.DeferredWhenBusy(
                        maintenanceMemoryBudget,
                        maintenanceMemoryGate);
                    var localWalCacheId = LocalDiskStore.GetOrCreateWalCacheIdentity(
                        cloud.LocalCachePath);
                    var sstIdentityRegistry = new ProviderSstIdentityRegistry();
                    providerPersistence = new ProviderCloudPersistence(
                        cloud.LocalCachePath,
                        objectStores.Wal,
                        objectStores.Sst,
                        objectStores.Control,
                        cloudLease,
                        dependencies.Failpoints,
                        mirrorPublicationAdmission,
                        walRetirementSettings,
                        catalogWriteAdmission,
                        localWalCacheId,
                        walRetirementDiagnostics,
                        walPublicationAdmission: new WalPublicationAdmission(maintenanceMemoryBudget),
                        identityRegistry: sstIdentityRegistry);
                    cloudPersistence = providerPersistence;
                    var allowLocalWalTailRecovery = await startupDeadline.RunMutationAsync(
                            providerPersistence.FenceWalCatalogAsync,
                            cancellationToken)
                        .ConfigureAwait(false);
                    diskStore = await OpenDiskStoreAsync(
                        startupDeadline,
                        token => LocalDiskStore.Open(
                            cloud.LocalCachePath,
                            state,
                            cloudEpoch - 1,
                            options.RecoveryPolicy,
                            options.PerformanceGoal,
                            options.LeaseClockSkewTolerance,
                            options.LeaseLossCallback,
                            dependencies.Failpoints,
                            options.Compaction,
                            options.TargetSstSizeBytes,
                            options.BlockCachePolicy,
                            options.ReadResourceBudgetBytes,
                            leaseHeartbeatInterval,
                            new ProviderCloudSstSourceFactory(
                                objectStores.Sst,
                                telemetry,
                                sstIdentityRegistry),
                            startupPhases,
                            leaseClock,
                            options.LeaseTimeToLive,
                            remoteWalSegments: hydration.RemoteWalSegments,
                            remoteNextWalSegmentId: hydration.NextWalSegmentId,
                            remoteWalHead: hydration.WalHead,
                            remoteSequenceFloor: hydration.SequenceFloor,
                            authorizedWalSegmentIds: hydration.PublishedWalSegments.Keys.ToHashSet(),
                            allowLocalWalTailRecovery: allowLocalWalTailRecovery,
                            recoveryCheckpointBytes: options.MemtableSizeLimitBytes,
                            hybridCache: hybridCache,
                            maximumReplayableTransactionBytes: options.MaximumReplayableTransactionBytes,
                            deferWalReplay: true,
                            walRetirementDiagnostics: walRetirementDiagnostics,
                            validateLocalWalHistoryContinuity: allowLocalWalTailRecovery,
                            localWalHistoryValidationStartSegmentId: allowLocalWalTailRecovery
                                ? hydration.NextWalSegmentId
                                : null,
                            flushWorkingMemoryLimitBytes: options.FlushWorkingMemoryLimitBytes,
                            recoveryWork: recoveryWork,
                            startupLock: cachePathLock,
                            startupScope: startupScope,
                            recoveryCancellationToken: token),
                        cancellationToken).ConfigureAwait(false);
                    providerPersistence.BindSstDeletionAuthority(
                        diskStore.GetCloudSstDeletionCandidates,
                        diskStore.AcknowledgeCloudSstDeletion);
                    cloudCompactionOutputPublisher = new ProviderCloudCompactionPublisher(
                        cloud.LocalCachePath,
                        objectStores.Sst,
                        objectStores.Control,
                        cloudLease,
                        dependencies.Failpoints,
                        SstPublicationAdmission.WithinCompactionRound(maintenanceMemoryBudget),
                        sstIdentityRegistry)
                        .PublishAsync;
                    compactionOutputPartitionTargetBytes = mirrorPublicationAdmission.PartitionTargetBytes;
                    cloudDdlCoordinator = new CloudDdlCoordinator(
                        cloud.LocalCachePath,
                        providerPersistence,
                        diskStore,
                        dependencies.Failpoints);
                    walCloudDurableSequence = hydration.CloudDurableSequence;
                    cloudMode = true;
                    await CheckStartupDeadlineAsync(startupDeadline, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    if (startupScope is not null)
                    {
                        await startupScope.WaitForCancellationCallbacksAsync().ConfigureAwait(false);
                    }

                    if (cloudLease is not null)
                    {
                        await CleanupFailedProviderStartupAsync(
                            cloudLease,
                            diskStore,
                            cloudLeaseCancellation,
                            cloudLeaseHeartbeat).ConfigureAwait(false);
                    }

                    await DisposeFailedCloudStartupResourcesAsync(
                        providerPersistence,
                        objectStores).ConfigureAwait(false);
                    hybridCache?.Dispose();

                    throw;
                }

                break;
            default:
                throw PantsException.Create(PantsErrorCode.NotSupported, "Unknown storage backend.");
        }


        var usesRemoteSstVerification = dependencies.UsesDefaultStorageVerifier &&
                                        diskStore?.RemoteSstSourceFactory is not null;

        if (usesRemoteSstVerification)
        {
            var remoteSstSourceFactory = diskStore!.RemoteSstSourceFactory!;
            storageVerifier = (path, token) =>
                Storage.Internal.StorageVerifier.VerifyPathAsync(path, remoteSstSourceFactory, token);
        }


        readMetadataBudget = diskStore?.ReadResources.MetadataBudget ?? readMetadataBudget;
        var actor = new Actor(
            options,
            backgroundCompactionEnabled,
            telemetry,
            walMetrics,
            cloudWalUploads,
            cloudFlushRetries,
            storageVerifier,
            usesRemoteSstVerification,
            verificationBarrierResponse,
            failpoints,
            runtimeTimeProvider,
            runtimeResponses,
            readMetadataBudget,
            new CompactionMemory(
                maintenanceMemoryBudget,
                maintenanceMemoryGate,
                compactionOutputPartitionTargetBytes),
            state,
            cloudMode,
            diskStore,
            cloudPersistence,
            cloudCompactionOutputPublisher,
            cloudDdlCoordinator,
            cloudLease,
            cloudLeaseCancellation,
            cloudLeaseHeartbeat,
            walCloudDurableSequence,
            hybridCache,
            walRetirementDiagnostics,
            dependencies.CommitAdmittedObserver);
        await actor.FinishStartupAsync(
                options,
                telemetry,
                dependencies,
                startupPhases,
                startupDeadline,
                startupScope,
                cancellationToken)
            .ConfigureAwait(false);
        return actor;
    }

    /// <summary>
    ///     Completes startup on the already-constructed <see cref="Actor" />: runs cloud-WAL recovery
    ///     and starts the background workers. This must run as an instance method (rather than folding
    ///     into the static <see cref="OpenAsync" /> factory) because recovery calls genuine instance
    ///     members such as <see cref="EnsureCloudWriteAuthorityValid" /> and
    ///     <see cref="DrainCloudWalBacklogAsync(CancellationToken)" /> that are also used throughout the
    ///     actor's normal operating lifetime.
    /// </summary>
    static ValueTask CheckStartupDeadlineAsync(
        StartupOperations startupDeadline,
        CancellationToken cancellationToken
    ) =>
        startupDeadline.RunAsync(
            static _ => ValueTask.CompletedTask,
            cancellationToken);

    static ValueTask<LocalDiskStore> OpenDiskStoreAsync(
        StartupOperations startupDeadline,
        Func<CancellationToken, LocalDiskStore> open,
        CancellationToken cancellationToken
    ) =>
        startupDeadline.RunAsync(
            token => ValueTask.FromResult(open(token)),
            cancellationToken);

    async ValueTask FinishStartupAsync(
        RuntimePlan options,
        RuntimeTelemetry telemetry,
        RuntimeDependencies dependencies,
        StartupPhaseRecorder startupPhases,
        StartupOperations startupDeadline,
        StartupScope? startupScope,
        CancellationToken cancellationToken
    )
    {
        try
        {
            if (_cloudMode && _diskStore is not null && _cloudPersistence is not null)
            {
                await CheckStartupDeadlineAsync(startupDeadline, cancellationToken).ConfigureAwait(false);
                await startupDeadline.RunAsync(
                    token =>
                    {
                        _diskStore.ReplayDeferredWal(
                            _state,
                            startupPhases,
                            checkpointSsts =>
                            {
                                Func<CancellationToken, ValueTask> publication =
                                    _cloudPersistence is ProviderCloudPersistence provider
                                        ? publicationToken => provider.PublishRecoveryCheckpointAsync(
                                            checkpointSsts,
                                            publicationToken)
                                        : _cloudPersistence.MirrorMetadataAndSstsAsync;
                                startupDeadline.RunMutationAsync(publication, token)
                                    .AsTask().GetAwaiter().GetResult();
                                _failpoints.Hit(
                                    Failpoint.AfterRecoveryCheckpointPublishedBeforeLocalEviction);

                                foreach (var name in checkpointSsts)
                                {
                                    _diskStore.EvictLocalSst(name);
                                }
                            },
                            token);
                        return ValueTask.CompletedTask;
                    },
                    cancellationToken).ConfigureAwait(false);
                await CheckStartupDeadlineAsync(startupDeadline, cancellationToken).ConfigureAwait(false);

                if (_cloudDdlCoordinator is not null)
                {
                    using (startupPhases.Measure(StartupPhase.IntentReconciliation))
                    {
                        await startupDeadline.RunMutationAsync(
                                token => _cloudDdlCoordinator.ReconcileStartupAsync(_state, token),
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                }

                await CheckStartupDeadlineAsync(startupDeadline, cancellationToken).ConfigureAwait(false);

                SealedWalSegment? recoveredSegment;

                try
                {
                    recoveredSegment = _diskStore.SealActiveWalForCloud(
                        _walMetrics,
                        EnsureCloudWriteAuthorityValid);
                }
                catch (WalCloudSealCompletedException completed)
                {
                    recoveredSegment = completed.Segment;
                }

                await CheckStartupDeadlineAsync(startupDeadline, cancellationToken).ConfigureAwait(false);


                if (recoveredSegment is not null)
                {
                    _cloudWalUploads.Admit(recoveredSegment);
                    _diskStore.CompleteCloudWalSeal(recoveredSegment);
                }

                await CheckStartupDeadlineAsync(startupDeadline, cancellationToken).ConfigureAwait(false);

                await startupDeadline.RunMutationAsync(
                        DrainCloudWalBacklogAsync,
                        cancellationToken)
                    .ConfigureAwait(false);
                // Inspect the remote OutputDurable intent before mirroring the recovered local
                // log: partial output sets are rollback garbage, while complete sets remain
                // available for a successor to adopt.
                await startupDeadline.RunMutationAsync(
                        _cloudPersistence.CollectObsoleteSstsAsync,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!_cloudPersistence.HasPersistenceAnomaly)
                {
                    await startupDeadline.RunMutationAsync(
                            _cloudPersistence.ReconcileRecoveredMetadataAsync,
                            cancellationToken)
                        .ConfigureAwait(false);
                }


                await CheckStartupDeadlineAsync(startupDeadline, cancellationToken).ConfigureAwait(false);
                ApplyPendingPersistenceAnomaly(_state);
            }

            if (_cloudMode && _diskStore is not null)
            {
                AdvanceCloudDurableSequence(Volatile.Read(ref _walCloudDurableSequence));
                _cloudWalSealController = new CloudWalSealController(
                    options.CloudWritePolicy,
                    _runtimeTimeProvider);
                _cloudMemtableSegments = new CloudMemtableSegmentTracker();
                _cloudMemtableSegments.Reinitialize(
                    _state.ActiveMemtableBytes
                        .Where(static entry => entry.Value > 0)
                        .Select(static entry => entry.Key),
                    _diskStore.CurrentWalSegmentId);
                await CheckStartupDeadlineAsync(startupDeadline, cancellationToken).ConfigureAwait(false);
            }

            using (startupPhases.Measure(StartupPhase.ServiceStartup))
            {
                _walRuntime = new WalRuntimeService(
                    options.CoordinatorQueueCapacity,
                    _diskStore,
                    _failpoints,
                    _walMetrics,
                    EnsureCloudWriteAuthorityValid,
                    _cloudLease is null ? null : ValidateCloudWalAppendAuthorityAsync);
                _flushRuntime = new FlushRuntimeService(
                    options.CoordinatorQueueCapacity,
                    _diskStore,
                    _telemetry,
                    _runtimeTimeProvider);
                _immutableFlushPipeline = new ImmutableFlushPipeline(
                    telemetry,
                    ScheduleFrozenFlushWithReservationAsync,
                    CompleteImmutableFlushAttemptAsync,
                    RetryImmutableFlushAttemptAsync,
                    () => Volatile.Read(ref _disposed) != 0,
                    dependencies.RuntimeTimeProvider);
                _compactionRuntime = new CompactionRuntimeService(
                    options.CoordinatorQueueCapacity,
                    _diskStore,
                    telemetry,
                    _compactionMemory);
                _manifestWorker = new RuntimeWorker(
                    options.CoordinatorQueueCapacity,
                    dependencies.WorkerDisposalTimeout);
                _garbageCollectionWorker = new RuntimeWorker(
                    options.CoordinatorQueueCapacity,
                    dependencies.WorkerDisposalTimeout);
                _cloudWorker = new RuntimeWorker(
                    options.CoordinatorQueueCapacity,
                    dependencies.WorkerDisposalTimeout);
                _cloudWalDrainScheduler = new CloudWorkScheduler(
                    _cloudWorker,
                    DrainCloudWalBacklogWithFailureTrackingAsync,
                    _runtimeTimeProvider);
                _cloudMaintenanceScheduler = new CloudWorkScheduler(
                    _cloudWorker,
                    MirrorCloudStorageWithFailureTrackingAsync,
                    _runtimeTimeProvider);
                // WAL retirement is background maintenance on its own lane: a slow proof never queues
                // ahead of a commit's WAL upload, authority check or mirror on the cloud worker.
                _cloudWalRetirementWorker = new RuntimeWorker(
                    options.CoordinatorQueueCapacity,
                    dependencies.WorkerDisposalTimeout);
                _cloudWalRetirementScheduler = new CloudWorkScheduler(
                    _cloudWalRetirementWorker,
                    RetireCoveredCloudWalAsync,
                    _runtimeTimeProvider);
                _runtimeMetricsSnapshotFactory = new RuntimeMetricsSnapshotFactory(
                    options,
                    telemetry,
                    _diskStore,
                    _compactionRuntime,
                    _cloudWalSealController,
                    _cloudMemtableSegments,
                    _hybridCache,
                    _readMetadataBudget,
                    _runtimeResponses,
                    _walRetirementDiagnostics);
                _commands = Channel.CreateBounded<IRuntimeCommand>(new BoundedChannelOptions(
                    options.CoordinatorQueueCapacity)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    SingleReader = true,
                    SingleWriter = false,
                    AllowSynchronousContinuations = false
                });
                using (startupPhases.Measure(StartupPhase.VersionConstruction))
                {
                    var visibleFiles = VisibleFilesSnapshot();
                    _state.SetPublishedL0FileCounts(visibleFiles);
                    _state.WriteAdmission?.Publish(_options, _state, visibleFiles,
                        _state.WriteAdmission.TracksPending ? _diskStore?.GetSstReadView() : null);
                    _l0AdmissionWatchlist = BuildL0AdmissionWatchlist(_state);
                    _currentVersion = _state.CreateVersion(visibleFiles);
                }
                _publishedRuntimeMetrics = _runtimeMetricsSnapshotFactory.Create(
                    _state,
                    Volatile.Read(ref _walCloudDurableSequence));

                _loopTask = Task.Run(() => RunPreparedLoopAsync(startupScope), CancellationToken.None);
                _workersStarted = true;

            }

            await CheckStartupDeadlineAsync(startupDeadline, cancellationToken).ConfigureAwait(false);
            _diskStore?.ValidateStartupAuthority();

            if (_cloudLease is not null)
            {
                await startupDeadline.RunAsync(_cloudLease.ValidateRemoteAsync, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            startupScope?.Reject();

            if (startupScope is not null)
            {
                await startupScope.WaitForCancellationCallbacksAsync().ConfigureAwait(false);
            }

            if (_workersStarted)
            {
                try
                {
                    await DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Startup cleanup must not replace the original failure.
                }

                await _ownedRuntimeResourcesReleased.Task.ConfigureAwait(false);
            }
            else
            {
                if (_cloudLease is not null)
                {
                    await CleanupFailedProviderStartupAsync(
                        (CloudLeaseCoordinator)_cloudLease,
                        _diskStore,
                        _cloudLeaseCancellation,
                        _cloudLeaseHeartbeat).ConfigureAwait(false);
                }
                else
                {
                    CleanupFailedDiskStartup(_diskStore);
                }

                if (_cloudPersistence is not null)
                {
                    try
                    {
                        await _cloudPersistence.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // Startup cleanup must not replace the original failure.
                    }
                }
            }

            throw;
        }
    }

    internal static async ValueTask DisposeFailedCloudStartupResourcesAsync(
        ProviderCloudPersistence? providerPersistence,
        ProviderObjectStoreSet objectStores
    )
    {
        try
        {
            if (providerPersistence is not null)
            {
                await providerPersistence.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                await objectStores.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Startup cleanup must not replace the original failure.
        }
    }

    async Task RunPreparedLoopAsync(StartupScope? startupScope)
    {
        if (startupScope is not null && !await startupScope.Decision.ConfigureAwait(false))
        {
            return;
        }


        if (_cloudPersistence is not null)
        {
            _cloudWalRetirementScheduler.Signal();
        }

        if (UsesBackgroundImmutableFlushes)
        {
            _ = ScheduleRecoveredMemtableFlushesAsync();
        }

        if (!_backgroundCompactionEnabled && _diskStore is not null)
        {
            _ = ScheduleStartupL0RecoveryAsync();
        }

        await RunLoopAsync().ConfigureAwait(false);
    }

    static void CleanupFailedDiskStartup(LocalDiskStore? diskStore)
    {
        try
        {
            diskStore?.Dispose();
        }
        catch (Exception)
        {
            // Startup cleanup must not replace the original failure.
        }
    }

    static async ValueTask CleanupFailedProviderStartupAsync(
        CloudLeaseCoordinator cloudLease,
        LocalDiskStore? diskStore,
        CancellationTokenSource? heartbeatCancellation,
        Task? heartbeat
    )
    {
        try
        {
            heartbeatCancellation?.Cancel();

            if (heartbeat is not null)
            {
                // The caller has its own bounded waiter. This owner must retain the local
                // store and shared lease until an accepted renewal has actually stopped.
                await heartbeat.ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Startup cleanup must not replace the original failure.
        }
        finally
        {
            heartbeatCancellation?.Dispose();
        }

        CleanupFailedDiskStartup(diskStore);

        try
        {
            using var cancellation = new CancellationTokenSource(
                ProviderStartupCleanupTimeout);
            await cloudLease.ReleaseAsync(cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A failed bounded release leaves the lease to expire naturally.
        }

        try
        {
            cloudLease.Dispose();
        }
        catch (Exception)
        {
            // Startup cleanup must not replace the original failure.
        }
    }

    public bool IsSupported(PantsDurability durability) => _cloudMode
        ? durability is PantsDurability.BestEffort or PantsDurability.CloudAsync or PantsDurability.CloudStrict
        : durability is PantsDurability.Sync or PantsDurability.Buffered or PantsDurability.BestEffort;

    public ValueTask<ColumnFamilyIdentity> CreateColumnFamilyAsync(
        string name,
        CancellationToken cancellationToken
    ) =>
        SendWithinDeadlineAsync(
            async (state, deadline) =>
            {
                ThrowIfShuttingDown(state);
                ThrowIfVerificationInProgress();
                EnsureCloudLeaseValid();
                ThrowIfCommitApplicationFailed();
                _diskStore?.EnsureLocalDdlAuthorityValid();

                if (state.ActiveFamilyVersions.TryGetValue(name, out var activeGeneration))
                {
                    return state.FamilyData.Keys.Single(identity =>
                        identity.Name == name && identity.Generation == activeGeneration);
                }


                var generation = state.FamilyGeneration.TryGetValue(name, out var currentGeneration)
                    ? checked(currentGeneration + 1)
                    : 0;

                if (state.NextColumnFamilyId > uint.MaxValue)
                {
                    throw PantsException.ResourceLimit("Column family id space is exhausted.");
                }


                var id = (uint)state.NextColumnFamilyId;
                var created = new ColumnFamilyIdentity(id, name, generation);

                if (_diskStore is not null && _cloudDdlCoordinator is not null)
                {
                    var edit = LocalDiskStore.CreateColumnFamilyEdit(created);
                    await ExecuteCloudWithinDeadlineAsync(
                            deadline,
                            workerCancellationToken => _cloudDdlCoordinator.ExecuteAsync(
                                state,
                                edit,
                                workerCancellationToken),
                            true)
                        .ConfigureAwait(false);
                }
                else
                {
                    if (_diskStore is not null)
                    {
                        await _manifestWorker
                            .ExecuteAsync(() => _diskStore.CreateColumnFamily(created))
                            .ConfigureAwait(false);
                    }

                    state.NextColumnFamilyId = (ulong)id + 1;
                    state.FamilyGeneration[name] = generation;
                    state.ActiveFamilyVersions[name] = generation;
                    state.FamilyData[created] = RuntimeState.EmptyFamily;
                    state.RangeTombstones[created] = [];
                    state.ActiveMemtableBytes[created] = 0;
                }


                if (_cloudPersistence is not null)
                {
                    try
                    {
                        await ExecuteCloudWithinDeadlineAsync(
                                deadline,
                                _cloudPersistence.MirrorMetadataAndSstsAsync,
                                true)
                            .ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        MarkPersistenceAnomaly(state);
                    }
                }

                PublishSnapshot(state);
                return created;
            },
            cancellationToken,
            outcomeMayCommit: true);

    public async ValueTask DropColumnFamilyAsync(
        ColumnFamilyIdentity identity,
        bool discardUnflushed,
        CancellationToken cancellationToken
    )
    {
        if (UsesBackgroundImmutableFlushes)
        {
            // Keep the pre-admission observation off the caller's synchronous stack.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            _failpoints.Hit(Failpoint.BeforeDropAdmission);
        }

        _ = await SendWithinDeadlineAsync(
            async (state, deadline) =>
            {
                ThrowIfShuttingDown(state);
                ThrowIfVerificationInProgress();
                EnsureCloudLeaseValid();
                ThrowIfCommitApplicationFailed();
                _diskStore?.EnsureLocalDdlAuthorityValid();
                ValidateActiveFamily(state, identity);
                var unflushedBytes = state.ActiveMemtableBytes.GetValueOrDefault(identity);

                if (!discardUnflushed && unflushedBytes > 0)
                {
                    throw new PantsUnflushedDataPresentException(identity.Id, unflushedBytes);
                }


                if (UsesBackgroundImmutableFlushes &&
                    state.ImmutableMemtableFlushes.Values.Any(flush =>
                        flush.Frozen.ColumnFamily == identity))
                {
                    throw new PantsBusyException(
                        $"Column family '{identity.Name}' still has flush publication work in flight.");
                }

                if (_cloudDdlCoordinator is not null)
                {
                    await ExecuteCloudWithinDeadlineAsync(
                            deadline,
                            workerCancellationToken => _cloudDdlCoordinator.ReconcilePendingAsync(
                                state,
                                workerCancellationToken),
                            true)
                        .ConfigureAwait(false);

                    if (!IsActiveFamily(state, identity))
                    {
                        PublishSnapshot(state);
                        return true;
                    }
                }

                if (_diskStore is not null && _cloudDdlCoordinator is not null)
                {
                    var edit = _diskStore.CreateDropColumnFamilyEdit(state, identity);
                    await ExecuteCloudWithinDeadlineAsync(
                            deadline,
                            workerCancellationToken => _cloudDdlCoordinator.ExecuteAsync(
                                state,
                                edit,
                                workerCancellationToken),
                            true)
                        .ConfigureAwait(false);
                }
                else
                {
                    if (_diskStore is not null)
                    {
                        await _manifestWorker
                            .ExecuteAsync(() => _diskStore.DropColumnFamily(state, identity))
                            .ConfigureAwait(false);
                    }

                    state.ActiveFamilyVersions.Remove(identity.Name);
                    state.FamilyData.Remove(identity);
                    state.RangeTombstones.Remove(identity);
                    state.ActiveMemtableBytes.Remove(identity);
                    state.ActiveMemtableWalStartBytes.Remove(identity);
                    state.UnflushedFamilies.Remove(identity);
                    state.SignalWritePressureChanged();
                }

                _cloudMemtableSegments?.RecordFlush(identity);

                if (_cloudPersistence is not null)
                {
                    // The DDL cut is authoritative now; auxiliary mirroring must not retain old read
                    // admission or compaction debt while its provider work is held.
                    PublishSnapshot(state);

                    try
                    {
                        await ExecuteCloudWithinDeadlineAsync(
                                deadline,
                                workerCancellationToken =>
                                {
                                    _failpoints.HitCancellable(Failpoint.BeforeDroppedFamilyAuxiliaryMirror, workerCancellationToken);
                                    return _cloudPersistence.MirrorMetadataAndSstsAsync(workerCancellationToken);
                                },
                                true)
                            .ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        MarkPersistenceAnomaly(state);
                    }
                }


                PublishSnapshot(state);

                if (_diskStore is not null)
                {
                    // Publish the dropped family under the direct-read admission gate before
                    // reclamation can observe zero pins. Older admitted versions keep their
                    // dependencies; later readers cannot acquire the dropped family.
                    SchedulePublicationGarbageCollection();
                }

                return true;
            },
            cancellationToken,
            outcomeMayCommit: true).ConfigureAwait(false);
        _writeStallHints.TryRemove(identity, out _);
    }

    public ValueTask<ColumnFamilyIdentity?> GetActiveColumnFamilyIdentityAsync(
        string name,
        CancellationToken cancellationToken
    ) =>
        SendAsync(
            state =>
            {
                var matches = state.FamilyData.Keys
                    .Where(candidate =>
                        candidate.Name == name &&
                        state.ActiveFamilyVersions.TryGetValue(name, out var generation) &&
                        candidate.Generation == generation)
                    .ToArray();
                return ValueTask.FromResult<ColumnFamilyIdentity?>(matches.Length switch
                {
                    0 => null,
                    1 => matches[0],
                    _ => throw PantsException.Create(
                        PantsErrorCode.Internal,
                        $"Multiple active identities exist for column family '{name}'.")
                });
            },
            cancellationToken);

    public ValueTask<IReadOnlyList<ColumnFamilyIdentity>> ListColumnFamiliesAsync(
        CancellationToken cancellationToken) =>
        SendAsync<IReadOnlyList<ColumnFamilyIdentity>>(
            state => ValueTask.FromResult<IReadOnlyList<ColumnFamilyIdentity>>(
                state.FamilyData.Keys.ToArray()),
            cancellationToken);

    public ValueTask<long> RegisterScanSnapshotAsync(
        DatabaseVersion snapshot,
        CancellationToken cancellationToken
    ) =>
        SendAsync(
            state =>
            {
                ThrowIfShuttingDown(state);
                EnsureReadAuthority();
                var snapshotId = checked(++state.TransactionCounter);
                var startedAtUtc = state.Clock.UtcNow;
                state.ActiveScanSnapshots[snapshotId] = new ScanSnapshotPin(
                    snapshotId,
                    snapshot.Sequence,
                    startedAtUtc,
                    snapshot);
                _telemetry.RecordSnapshotRegister(snapshotId, startedAtUtc, snapshot);
                return ValueTask.FromResult(snapshotId);
            },
            cancellationToken,
            snapshotId => _ = ReleaseAbandonedScanSnapshotAsync(snapshotId));

    public async ValueTask ReleaseScanSnapshotAsync(
        long snapshotId,
        CancellationToken cancellationToken
    )
    {
        await SendWithinDeadlineAsync(
            async (state, deadline) =>
            {
                if (state.ActiveScanSnapshots.Remove(snapshotId))
                {
                    _telemetry.RecordSnapshotUnregister(snapshotId);
                    await CollectObsoleteFilesAfterSnapshotReleaseAsync(state)
                        .ConfigureAwait(false);
                }

                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<IPantsTransaction> BeginTransactionAsync(
        DatabaseInstance database,
        ColumnFamilyHandle columnFamily,
        PantsTransactionMode mode,
        CancellationToken cancellationToken
    ) =>
        SendAsync(
            state =>
            {
                ThrowIfShuttingDown(state);
                EnsureReadAuthority();
                var identity = columnFamily.Identity;
                ValidateActiveFamily(state, identity);
                var transactionId = checked(++state.TransactionCounter);
                var snapshot = Volatile.Read(ref _currentVersion);
                var startedAtUtc = state.Clock.UtcNow;
                var transaction = new TransactionInstance(
                    database,
                    transactionId,
                    columnFamily,
                    mode,
                    snapshot,
                    startedAtUtc,
                    _diskStore?.RootPath,
                    _hybridCache?.Ledger,
                    spillRetirement: _spillRetirement);
                state.ActiveTransactions[transactionId] = new TransactionInfo(
                    transactionId,
                    mode,
                    snapshot.Sequence,
                    startedAtUtc,
                    snapshot);
                _telemetry.RecordTransactionBegin(transactionId, startedAtUtc, mode, snapshot);
                return ValueTask.FromResult<IPantsTransaction>(transaction);
            },
            cancellationToken,
            transaction => _ = DisposeAbandonedTransactionAsync(transaction));

    public IPantsTransaction BeginReadOnlyTransaction(
        DatabaseInstance database,
        ColumnFamilyHandle columnFamily,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        lock (_directReadAdmissionGate)
        {
            EnsureReadAuthority();

            if (Volatile.Read(ref _shutdownRequested))
            {
                throw new PantsBusyException("The runtime is shutting down.");
            }


            var version = Volatile.Read(ref _currentVersion);
            var identity = columnFamily.Identity;

            if (!version.ActiveColumnFamilyVersions.TryGetValue(identity.Name, out var generation) ||
                generation != identity.Generation ||
                !version.Families.ContainsKey(identity))
            {
                throw PantsException.Create(
                    PantsErrorCode.InvalidArgument,
                    $"Column-family handle '{identity.Name}#{identity.Id}' is stale.");
            }


            var transactionId = Interlocked.Decrement(ref _state.DirectReadOnlyTransactionCounter);
            var startedAt = _state.Clock.UtcNow;
            var transaction = new TransactionInstance(
                database,
                transactionId,
                columnFamily,
                PantsTransactionMode.ReadOnly,
                version,
                startedAt,
                null,
                null,
                false);

            if (!_state.DirectReadOnlyTransactions.TryAdd(
                    transactionId,
                    new TransactionInfo(
                        transactionId,
                        PantsTransactionMode.ReadOnly,
                        version.Sequence,
                        startedAt,
                        version)))
            {
                throw new PantsInternalException("A direct read-only transaction identifier collided.");
            }


            _telemetry.RecordTransactionBegin(
                transactionId,
                startedAt,
                PantsTransactionMode.ReadOnly,
                version);
            return transaction;
        }
    }

    public ValueTask RecordReadOnlyTransactionCommitAsync(long transactionId) =>
        CompleteReadOnlyTransactionAsync(transactionId, true);

    public ValueTask RecordReadOnlyTransactionRollbackAsync(long transactionId) =>
        CompleteReadOnlyTransactionAsync(transactionId, false);

    ValueTask CompleteReadOnlyTransactionAsync(long transactionId, bool committed)
    {
        if (!_state.DirectReadOnlyTransactions.TryRemove(transactionId, out _))
        {
            return ValueTask.CompletedTask;
        }

        _telemetry.RecordSnapshotUnregister(transactionId);

        if (committed)
        {
            _telemetry.RecordTransactionCommit();
        }
        else
        {
            _telemetry.RecordTransactionRollback();
        }


        if (Volatile.Read(ref _snapshotReleaseCollectionRequired) == 0 ||
            _state.ActiveSnapshotCount != 0)
        {
            return ValueTask.CompletedTask;
        }

        SchedulePublicationGarbageCollection();
        return ValueTask.CompletedTask;
    }

    public async ValueTask<ulong> CommitAsync(
        PantsWriteOptions writeOptions,
        CommitPayload payload,
        CancellationToken cancellationToken
    )
    {
        var delegated = false;
        var deadline = OperationDeadline.FromBudget(_options.RuntimeResponseTimeout, _runtimeTimeProvider);

        try
        {
            if (payload.Mode != PantsTransactionMode.ReadOnly &&
                !IsSupported(writeOptions.Durability))
            {
                throw PantsException.Create(
                    PantsErrorCode.InvalidArgument,
                    $"Durability '{writeOptions.Durability}' is not valid for this storage backend.");
            }


            if (payload.Operations.Count != 0)
            {
                ThrowIfCommitApplicationFailed();
                EnsureCloudWriteAuthorityValid();
            }

            if (_state.WriteAdmission?.Enabled == true)
            {
                await SlowWriteAdmissionAsync(GetOperationFamilies(payload), deadline, cancellationToken).ConfigureAwait(false);
            }

            if (RequiresWriteAdmission(payload))
            {
                var families = GetCommitFamilies(payload);
                var watchlist = _l0AdmissionWatchlist;

                if (Volatile.Read(ref _publishedRuntimeMetrics).WriteStalled ||
                    families.Any(_writeStallHints.ContainsKey) ||
                    families.Any(family => watchlist.Contains(family.Id)))
                {
                    await deadline.RunAsync(
                        token => EnsureWriteAdmissionAsync(families, token), cancellationToken).ConfigureAwait(false);
                }
            }


            delegated = true;
            return await SendCommitAsync(
                writeOptions,
                payload,
                deadline,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!delegated)
            {
                payload.Dispose();
            }
        }
    }

    async ValueTask SlowWriteAdmissionAsync(
        ColumnFamilyIdentity[] families,
        OperationDeadline deadline,
        CancellationToken cancellationToken
    )
    {
        var admission = _state.WriteAdmission;

        if (admission?.Enabled != true || families.Length == 0)
        {
            return;
        }

        var queueSoft = _commands.Reader.CanCount &&
                        _commands.Reader.Count >= (long)_options.CoordinatorQueueCapacity * 3 / 4;
        var delay = admission.Delay(families, queueSoft);

        if (delay == TimeSpan.Zero)
        {
            return;
        }

        var started = _runtimeTimeProvider.GetTimestamp();
        var window = OperationDeadline.FromStart(started, delay, _runtimeTimeProvider);

        try
        {
            while (!window.IsExpired && !deadline.IsExpired)
            {
                EnsureWriteAdmissionCallerOpen(cancellationToken);
                var remaining = window.Remaining < deadline.Remaining ? window.Remaining : deadline.Remaining;
                await Task.Delay(remaining < TimeSpan.FromMilliseconds(1) ? remaining : TimeSpan.FromMilliseconds(1),
                    _runtimeTimeProvider, cancellationToken).ConfigureAwait(false);
            }

            EnsureWriteAdmissionCallerOpen(cancellationToken);

            if (deadline.IsExpired)
            {
                throw new PantsTimeoutException("Write deadline expired during caller slowdown; no mutation was submitted.");
            }
        }
        finally
        {
            admission.RecordDelay(_runtimeTimeProvider.GetElapsedTime(started));
        }
    }

    void EnsureWriteAdmissionCallerOpen(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new PantsAbortedException("The runtime is disposed.");
        }


        if (Volatile.Read(ref _shutdownRequested))
        {
            throw new PantsBusyException("The runtime is shutting down.");
        }

        ThrowIfCommitApplicationFailed();
        EnsureReadAuthority();
    }

    public async ValueTask RollbackAsync(long transactionId, CancellationToken cancellationToken)
    {
        await SendAsync(
            state =>
            {
                if (state.ActiveTransactions.Remove(transactionId))
                {
                    _telemetry.RecordSnapshotUnregister(transactionId);
                    _telemetry.RecordTransactionRollback();
                    SchedulePublicationGarbageCollection();
                }

                return ValueTask.FromResult(true);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask FlushAsync(
        ColumnFamilyIdentity identity,
        CancellationToken cancellationToken
    )
    {
        var compactionAtStart = Volatile.Read(ref _backgroundCompactionCompletion);
        var deferredAtStart = Volatile.Read(ref _deferredCompactionTask);
        Task<CompactionResult>? compaction;

        if (UsesBackgroundImmutableFlushes)
        {
            await FlushImmutableMemtableAsync(identity, cancellationToken).ConfigureAwait(false);
            _failpoints.Hit(Failpoint.BeforeFlushCompactionAdmission);
            compaction = await SendAsync(
                async state =>
                {
                    var scheduled = await RunBackgroundCompactionAsync(state).ConfigureAwait(false);
                    PublishSnapshot(state);
                    return scheduled;
                },
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            compaction = await SendWithinDeadlineAsync(
                async (state, deadline) =>
                {
                    ThrowIfShuttingDown(state);
                    ThrowIfVerificationInProgress();
                    EnsureCloudWriteAuthorityValid();
                    ValidateActiveFamily(state, identity);

                    if (_diskStore is not null)
                    {
                        var started = Stopwatch.GetTimestamp();
                        await _flushRuntime
                            .FlushAsync(state, identity)
                            .ConfigureAwait(false);
                        _telemetry.RecordFlush(Stopwatch.GetElapsedTime(started));
                    }


                    try
                    {
                        await MirrorCloudStorageAsync(deadline).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (
                        _cloudPersistence is not null &&
                        exception is not OperationCanceledException)
                    {
                        _telemetry.RecordFlushFailure();
                        MarkPersistenceAnomaly(state);

                        if (exception is IOException or PantsIOException or PantsTimeoutException)
                        {
                            ScheduleCloudFlushRetry(identity);
                        }


                        throw;
                    }

                    CompleteCloudFlush(state, identity);
                    var scheduled = await RunBackgroundCompactionAsync(state).ConfigureAwait(false);
                    PublishSnapshot(state);
                    return scheduled;
                },
                cancellationToken).ConfigureAwait(false);
        }


        if (!ReferenceEquals(compaction, compactionAtStart))
        {
            await AwaitBackgroundCompactionAsync(compaction, cancellationToken).ConfigureAwait(false);
        }

        if (compactionAtStart?.IsCompleted != false && deferredAtStart?.IsCompleted != false)
        {
            await AwaitNewDeferredCompactionAsync(deferredAtStart, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    async ValueTask AwaitNewDeferredCompactionAsync(
        Task? previous,
        CancellationToken cancellationToken
    )
    {
        var deadline = OperationDeadline.FromBudget(
            _options.RuntimeResponseTimeout,
            _runtimeTimeProvider);

        while (true)
        {
            var current = Volatile.Read(ref _deferredCompactionTask);

            if (current is null || ReferenceEquals(current, previous))
            {
                return;
            }


            try
            {
                await deadline.RunAsync(
                        token => new ValueTask(current.WaitAsync(token)),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                throw RuntimeExceptionMapper.ToPublicException(exception, cancellationToken);
            }

            previous = current;
        }
    }

    async ValueTask AwaitBackgroundCompactionAsync(
        Task<CompactionResult>? completion,
        CancellationToken cancellationToken
    )
    {
        if (completion is null)
        {
            return;
        }

        var deadline = OperationDeadline.FromBudget(
            _options.RuntimeResponseTimeout,
            _runtimeTimeProvider);

        try
        {
            await deadline.RunAsync(
                    token => new ValueTask(completion.WaitAsync(token)),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throw RuntimeExceptionMapper.ToPublicException(exception, cancellationToken);
        }
    }

    public async ValueTask CompactAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var deadline = OperationDeadline.FromBudget(
            _options.RuntimeResponseTimeout,
            _runtimeTimeProvider);
        Interlocked.Increment(ref _activeCompactionRequests);

        try
        {
            await CompactCoreAsync(deadline, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            throw RuntimeExceptionMapper.ToPublicException(exception, cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _activeCompactionRequests);
        }
    }

    async ValueTask CompactCoreAsync(OperationDeadline deadline, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (UsesBackgroundImmutableFlushes)
            {
                await deadline.RunAsync(FlushActiveAndImmutableMemtablesAsync, cancellationToken)
                    .ConfigureAwait(false);
                _failpoints.Hit(Failpoint.BeforeCompactionAdmission);
            }

            await deadline.RunAsync(_compactionRuntime.WaitForIdleAsync, cancellationToken).ConfigureAwait(false);

            var compacted = await deadline.RunMutationAsync(
                async token =>
                {
                    var scheduled = await SendAsync(
                        async state =>
                        {
                            ThrowIfShuttingDown(state);
                            ThrowIfVerificationInProgress();
                            EnsureCloudWriteAuthorityValid();

                            if (_compactionRuntime.HasScheduledOperations)
                            {
                                return null;
                            }


                            if (UsesBackgroundImmutableFlushes)
                            {
                                foreach (var family in state.ActiveMemtableBytes
                                             .Where(static pair => pair.Value > 0)
                                             .Select(static pair => pair.Key)
                                             .ToArray())
                                {
                                    _ = await FreezeAndScheduleFlushAsync(state, family)
                                        .ConfigureAwait(false);
                                }

                                if (state.ImmutableMemtableFlushes.Count != 0 ||
                                    state.UnflushedFamilies.Count != 0)
                                {
                                    return null;
                                }
                            }
                            else
                            {
                                if (_diskStore is not null)
                                {
                                    await _flushRuntime.FlushAsync(state).ConfigureAwait(false);
                                    await MirrorCloudStorageAsync(deadline).ConfigureAwait(false);
                                    state.UnflushedFamilies.Clear();
                                    ClearMemtableAccounting(state);
                                    _cloudMemtableSegments?.Reinitialize(
                                        [],
                                        _diskStore.CurrentWalSegmentId);
                                    PublishSnapshot(state);
                                }
                            }

                            _backgroundCompactionPending = false;
                            _readAmplificationCompactionPending = false;

                            if (_diskStore is null)
                            {
                                return new ScheduledCompaction(
                                    Task.FromResult(new CompactionResult(0, 0, false)));
                            }


                            var snapshot = _diskStore.CaptureCompactionWorkSnapshot(
                                state,
                                true,
                                true,
                                criticalL0Families: GetCriticalL0Families(state),
                                lastScheduledColumnFamilyId: _lastScheduledCompactionColumnFamilyId);
                            var staging = await ReserveCompactionStagingAsync(
                                    _diskStore.GetCompactionRewriteInputNames(snapshot),
                                    token)
                                .ConfigureAwait(false);

                            try
                            {
                                var preferredWorkBytes = GetPreferredCompactionWorkBytes(staging?.Staging);
                                snapshot = _diskStore.CaptureCompactionWorkSnapshot(
                                    state,
                                    true,
                                    true,
                                    preferredWorkBytes,
                                    GetCriticalL0Families(state),
                                    _lastScheduledCompactionColumnFamilyId);
                                RecordScheduledCompactionFamily(snapshot);
                                var completion = await _compactionRuntime.ScheduleDrainDebtAsync(
                                        snapshot,
                                        (excluded, nextToken) => CaptureNextCompactionWorkSnapshotAsync(
                                            true,
                                            true,
                                            preferredWorkBytes,
                                            excluded,
                                            nextToken),
                                        PublishCompactionOnActorAsync,
                                        _cloudCompactionOutputPublisher,
                                        PrepareCompactionInputsAsync,
                                        staging?.Staging,
                                        token)
                                    .ConfigureAwait(false);
                                return new ScheduledCompaction(CompleteManualCompactionAsync(completion, staging));
                            }
                            catch
                            {
                                staging?.Dispose();
                                throw;
                            }
                        },
                        token,
                        enforceRuntimeResponseTimeout: false,
                        awaitAdmissionIndefinitely: true)
                        .ConfigureAwait(false);

                    if (scheduled is null)
                    {
                        return false;
                    }

                    var result = await scheduled.Completion.WaitAsync(token)
                        .ConfigureAwait(false);

                    if (!result.PlanStale)
                    {
                        await SendAsync(
                                async state =>
                                {
                                    if (!state.IsShuttingDown)
                                    {
                                        await MirrorCloudStorageAsync(deadline).ConfigureAwait(false);
                                    }

                                    return true;
                                },
                                token,
                                enforceRuntimeResponseTimeout: false,
                                awaitAdmissionIndefinitely: true)
                            .ConfigureAwait(false);
                    }


                    await _compactionRuntime.WaitForIdleAsync(token).ConfigureAwait(false);
                    return !result.PlanStale;
                },
                cancellationToken).ConfigureAwait(false);

            if (compacted)
            {
                return;
            }
        }
    }

    static async Task<CompactionResult> CompleteManualCompactionAsync(
        Task<CompactionResult> completion,
        CompactionStagingLease? staging
    )
    {
        try
        {
            return await completion.ConfigureAwait(false);
        }
        finally
        {
            staging?.Dispose();
        }
    }

    public async ValueTask SetBackgroundCompactionAsync(bool enabled, CancellationToken cancellationToken)
    {
        await SendAsync(
            state =>
            {
                ThrowIfShuttingDown(state);
                ThrowIfVerificationInProgress();
                _backgroundCompactionEnabled = enabled;
                return ValueTask.FromResult(true);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<bool> WaitForWriteStallClearAsync(
        ColumnFamilyIdentity identity,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        if (timeout < TimeSpan.Zero)
        {
            throw PantsException.InvalidArgument("Write-stall timeout must not be negative.");
        }

        var started = Stopwatch.GetTimestamp();

        while (true)
        {
            if (Volatile.Read(ref _shutdownRequested))
            {
                throw new PantsBusyException("The runtime is shutting down.");
            }

            var status = await SendAsync(
                state =>
                {
                    ThrowIfShuttingDown(state);
                    ValidateActiveFamily(state, identity);
                    return ValueTask.FromResult(new WritePressureWaitStatus(
                        MemtableWritePressure.IsStalled(_options, state, [identity]) ||
                        state.WriteAdmission?.HardPending == true,
                        state.WritePressureChanged));
                },
                cancellationToken).ConfigureAwait(false);

            if (!status.IsStalled)
            {
                return true;
            }


            var remaining = timeout - Stopwatch.GetElapsedTime(started);

            if (remaining <= TimeSpan.Zero)
            {
                return false;
            }


            try
            {
                await status.StateChanged.WaitAsync(remaining, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return false;
            }
        }
    }

    async ValueTask RelieveWritePressureAsync(
        RuntimeState state,
        CommitPayload payload,
        OperationDeadline deadline
    )
    {
        if (_diskStore is null)
        {
            return;
        }

        var operationBytes = GetOperationBytesByFamily(payload);
        var familiesOverLimit = operationBytes
            .Where(pair =>
                state.ActiveMemtableBytes.GetValueOrDefault(pair.Key) > 0 &&
                state.ActiveMemtableBytes.GetValueOrDefault(pair.Key) + pair.Value >
                _options.MemtableSizeLimitBytes)
            .Select(static pair => pair.Key)
            .ToArray();

        if (familiesOverLimit.Length == 0)
        {
            return;
        }


        if (UsesBackgroundImmutableFlushes)
        {
            foreach (var family in familiesOverLimit)
            {
                await FreezeAndScheduleFlushAsync(
                        state,
                        family,
                        false)
                    .ConfigureAwait(false);
            }

            return;
        }

        await _flushRuntime.FlushAsync(state).ConfigureAwait(false);
        await MirrorCloudStorageAsync(deadline).ConfigureAwait(false);
        state.UnflushedFamilies.Clear();
        ClearMemtableAccounting(state);
        await RunBackgroundCompactionAsync(state).ConfigureAwait(false);
    }

    public ValueTask<PantsRuntimeMetrics> GetRuntimeMetricsAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (HasLiveRuntimeMetrics())
        {
            return ValueTask.FromResult(_runtimeMetricsSnapshotFactory.RefreshLive(
                Volatile.Read(ref _publishedRuntimeMetrics),
                Volatile.Read(ref _activeCompactionRequests),
                Volatile.Read(ref _walCloudDurableSequence),
                _state.Clock.UtcNow,
                _state.WriteAdmission));
        }


        return SendAsync(
            state =>
            {
                _failpoints.Hit(Failpoint.BeforeRuntimeMetricsResponse);
                ApplyPendingPersistenceAnomaly(state);
                var metrics = _runtimeMetricsSnapshotFactory.Create(
                    state,
                    Volatile.Read(ref _walCloudDurableSequence));
                Volatile.Write(ref _publishedRuntimeMetrics, metrics);
                return ValueTask.FromResult(metrics);
            },
            cancellationToken);
    }

    public ValueTask<PantsReadAmplificationMetrics> GetReadAmplificationMetricsAsync(
        CancellationToken cancellationToken) =>
        SendAsync(
            _ => ValueTask.FromResult(_telemetry.GetReadAmplificationMetrics()),
            cancellationToken);

    public ValueTask<PantsReadPathDiagnostics> GetReadPathDiagnosticsAsync(
        CancellationToken cancellationToken) =>
        SendAsync(
            _ => ValueTask.FromResult(_telemetry.GetReadPathDiagnostics()),
            cancellationToken);

    /// <summary>
    ///     Resolves a key's newest visible SST entry from a local or remote SST source, or
    ///     <c>null</c> if none of <paramref name="candidatesNewestFirst" /> contain it. Called
    ///     directly off the caller's thread (not the actor mailbox) — safe because it only reads
    ///     the lock-free reader/block caches, mirroring <see cref="RecordPointReadAsync" />'s
    ///     existing non-mailbox fast path.
    /// </summary>
    public async ValueTask<SstEntry?> TryReadPointValueAsync(
        IReadOnlyList<FileMeta> candidatesNewestFirst,
        ReadOnlyMemory<byte> key,
        CancellationToken cancellationToken,
        PointReadObservation? observation = null
    )
    {
        if (_diskStore is null)
        {
            return null;
        }

        if (_hybridCache is null)
        {
            return _diskStore.TryReadPointValue(candidatesNewestFirst, key.Span, observation);
        }

        if (candidatesNewestFirst.Any(file => !_diskStore.IsSstLocalForReadView(file)))
        {
            // The failpoint historically guarded whole-file hydration. It now guards admission
            // to the equivalent remote ranged-read path.
            await Task.Yield();
            _failpoints.Hit(Failpoint.BeforeHybridSstHydration);
            cancellationToken.ThrowIfCancellationRequested();
        }

        return await _diskStore.TryReadPointValueAsync(
                candidatesNewestFirst,
                key,
                cancellationToken,
                observation)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Records the telemetry a point read gathered while resolving its value and starts
    ///     read-amplification compaction when the read exceeded the budget.
    /// </summary>
    public async ValueTask ReportPointReadAsync(
        PointReadObservation observation,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(observation);
        var exceedsBudget = _telemetry.RecordSstRead(observation.ToSample());

        if (!exceedsBudget || !_backgroundCompactionEnabled || _diskStore is null)
        {
            return;
        }


        _ = await SendAsync(
            async state =>
            {
                await RunReadAmplificationCompactionAsync(state).ConfigureAwait(false);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    ///     Opens manifest-selected local or remote SST sources for a scan's asynchronous k-way
    ///     merge. Remote files remain authoritative without being admitted to the local cache.
    /// </summary>
    public async ValueTask<IReadOnlyList<AsyncSstScanSource>> CreateScanSourcesAsync(
        IReadOnlyList<FileMeta> candidates,
        PantsScanDirection direction,
        byte[]? startInclusive,
        byte[]? endExclusive,
        PantsCacheFill cacheFill,
        CancellationToken cancellationToken
    )
    {
        if (_diskStore is null)
        {
            return [];
        }

        if (_hybridCache is not null && candidates.Any(file => !_diskStore.IsSstLocalForReadView(file)))
        {
            await Task.Yield();
            _failpoints.Hit(Failpoint.BeforeHybridSstHydration);
            cancellationToken.ThrowIfCancellationRequested();
        }

        return await _diskStore.CreateScanSourcesAsync(
                candidates,
                direction,
                startInclusive,
                endExclusive,
                _readMetadataBudget,
                cancellationToken,
                cacheFill)
            .ConfigureAwait(false);
    }

    internal MetadataAccountingHandle MetadataAccounting => _state.MetadataAccounting.Handle;

    public IScanReadValidator? CreateScanReadValidator(
        IReadOnlyList<AsyncSstScanSource> sources) =>
        sources.Count == 0 ? null : new AsyncSstScanReadValidator(_telemetry, sources);

    public ValueTask<PantsRecoveryMetrics> GetRecoveryMetricsAsync(
        CancellationToken cancellationToken) =>
        SendAsync(
            _ => ValueTask.FromResult(_telemetry.GetRecoveryMetrics()),
            cancellationToken);

    public ValueTask<PantsStorageLayout> GetStorageLayoutAsync(CancellationToken cancellationToken) =>
        SendAsync(
            state =>
            {
                var layout = _diskStore?.GetStorageLayout(state) ?? EmptyStorageLayout(state);
                return ValueTask.FromResult(layout with
                {
                    Health = EngineHealthClassifier.Classify(
                        layout.Health,
                        MemtableWritePressure.IsStalled(_options, state))
                });
            },
            cancellationToken);

    public async ValueTask<PantsStorageVerificationReport> VerifyStorageAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        if (timeout < TimeSpan.Zero)
        {
            throw PantsException.InvalidArgument("Verification timeout must not be negative.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (_diskStore is null)
        {
            throw PantsException.Create(
                PantsErrorCode.NotSupported,
                "In-memory storage has no persistent path to verify.");
        }

        // Matching Midge, a zero budget is an already-expired deadline, not a bad argument.

        if (timeout == TimeSpan.Zero)
        {
            throw CreateVerificationTimeoutException();
        }

        using var deadline = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadline.Token);
        using var acquisitionCancellation = new CancellationTokenSource();
        var acquisition = AcquireVerificationBarrierAsync(acquisitionCancellation.Token).AsTask();
        OnlineVerificationBarrier barrier;

        try
        {
            barrier = await acquisition.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            acquisitionCancellation.Cancel();
            _ = ReleaseAbandonedVerificationBarrierAsync(acquisition);
            throw CreateVerificationTimeoutException();
        }
        catch (OperationCanceledException)
        {
            acquisitionCancellation.Cancel();
            _ = ReleaseAbandonedVerificationBarrierAsync(acquisition);
            throw;
        }


        if (cancellationToken.IsCancellationRequested)
        {
            await ReleaseVerificationBarrierAsync(barrier).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (deadline.IsCancellationRequested)
        {
            await ReleaseVerificationBarrierAsync(barrier).ConfigureAwait(false);
            throw CreateVerificationTimeoutException();
        }

        var verification = Task.Factory.StartNew(
                () => RunStorageVerificationAsync(barrier, linked.Token),
                CancellationToken.None,
                TaskCreationOptions.DenyChildAttach | TaskCreationOptions.LongRunning,
                TaskScheduler.Default)
            .Unwrap();

        try
        {
            return await verification.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _ = ObserveStorageVerificationAsync(verification);
            throw CreateVerificationTimeoutException();
        }
        catch (OperationCanceledException)
        {
            _ = ObserveStorageVerificationAsync(verification);
            throw;
        }
        catch (Exception exception)
        {
            ExceptionDispatchInfo.Capture(
                RuntimeExceptionMapper.ToPublicException(exception, cancellationToken)).Throw();
            throw;
        }
    }

    public async ValueTask<PantsBackupManifest> BackupAsync(
        string destination,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        if (timeout < TimeSpan.Zero)
        {
            throw PantsException.InvalidArgument("Backup timeout must not be negative.");
        }

        if (timeout == TimeSpan.Zero)
        {
            throw new PantsTimeoutException("Backup could not acquire its capture barrier before the deadline.");
        }

        var storageKind = _options.Storage switch
        {
            PantsStorageConfiguration.Local => PantsBackupStorageKind.Local,
            PantsStorageConfiguration.SimulatedCloud => PantsBackupStorageKind.CloudSimulated,
            _ => throw new PantsNotSupportedException(
                "Backup supports only local and simulated-cloud storage.")
        };
        var diskStore = _diskStore ?? throw new PantsNotSupportedException(
            "In-memory storage has no persistent path to back up.");

        if (!IsPrimaryLeaseHealthy)
        {
            throw new PantsFencedException("Backup requires a healthy primary lease.");
        }


        cancellationToken.ThrowIfCancellationRequested();
        using var target = BackupArtifactStore.PrepareCapture(diskStore.RootPath, destination);
        using var deadline = new CancellationTokenSource(timeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            deadline.Token);
        using var acquisitionCancellation = new CancellationTokenSource();
        var acquisition = AcquireVerificationBarrierAsync(acquisitionCancellation.Token).AsTask();
        OnlineVerificationBarrier barrier;

        try
        {
            barrier = await acquisition.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (
            deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            acquisitionCancellation.Cancel();
            _ = ReleaseAbandonedVerificationBarrierAsync(acquisition);
            throw new PantsTimeoutException("Backup could not acquire its capture barrier before the deadline.");
        }
        catch (OperationCanceledException)
        {
            acquisitionCancellation.Cancel();
            _ = ReleaseAbandonedVerificationBarrierAsync(acquisition);
            throw;
        }


        BackupArtifactStore.PinnedBackupFiles? pinnedFiles = null;
        DateTimeOffset capturedAt;

        try
        {
            if (barrier.RuntimeHealth != PantsEngineHealth.Healthy || !IsPrimaryLeaseHealthy)
            {
                throw new PantsFencedException("Backup requires a healthy primary lease and runtime.");
            }

            pinnedFiles = await SendAsync(
                    async state =>
                    {
                        ThrowIfShuttingDown(state);
                        cancellationToken.ThrowIfCancellationRequested();

                        if (!diskStore.IsLeaseHealthy || !IsPrimaryLeaseHealthy)
                        {
                            throw new PantsFencedException(
                                "The primary lease became unhealthy during backup capture.");
                        }


                        diskStore.FlushDurabilityBoundary(_walMetrics);
                        var paths = diskStore.GetBackupFilePaths(
                            storageKind == PantsBackupStorageKind.CloudSimulated);
                        var files = await BackupArtifactStore.PinFilesAsync(
                                diskStore.RootPath,
                                paths,
                                target.ObjectsPath,
                                cancellationToken)
                            .ConfigureAwait(false);

                        if (!diskStore.IsLeaseHealthy || !IsPrimaryLeaseHealthy)
                        {
                            files.Dispose();
                            throw new PantsFencedException(
                                "The primary lease became unhealthy during backup capture.");
                        }


                        return files;
                    },
                    cancellationToken,
                    enforceRuntimeResponseTimeout: false,
                    awaitAdmissionIndefinitely: true)
                .ConfigureAwait(false);
            capturedAt = DateTimeOffset.UtcNow;
        }
        catch
        {
            await ReleaseVerificationBarrierAsync(barrier).ConfigureAwait(false);
            throw;
        }


        var capturedFiles = pinnedFiles ?? throw new PantsInternalException(
            "Backup capture completed without pinned source files.");

        try
        {
            await ReleaseVerificationBarrierAsync(barrier).ConfigureAwait(false);
        }
        catch
        {
            capturedFiles.Dispose();
            throw;
        }


        using var pinnedCapture = capturedFiles;
        return await BackupArtifactStore.CompleteCaptureAsync(
                target,
                pinnedCapture,
                checked((ulong)barrier.Sequence),
                storageKind,
                capturedAt,
                _failpoints,
                cancellationToken)
            .ConfigureAwait(false);
    }

    async ValueTask<OnlineVerificationBarrier> AcquireVerificationBarrierAsync(
        CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var admission = await SendAsync(
                async state =>
                {
                    ThrowIfShuttingDown(state);
                    cancellationToken.ThrowIfCancellationRequested();

                    if (_verificationBarrier is not null)
                    {
                        return (
                            Barrier: null,
                            RetryAfter: (Task?)_verificationBarrier.Released,
                            LayoutBusy: false);
                    }


                    if (_verificationMaintenanceCompletion is { } maintenanceCompletion)
                    {
                        return (
                            Barrier: null,
                            RetryAfter: (Task?)maintenanceCompletion.Task,
                            LayoutBusy: false);
                    }

                    if (HasLayoutMutationInFlight(state))
                    {
                        return (
                            Barrier: null,
                            RetryAfter: null,
                            LayoutBusy: true);
                    }

                    if (_hybridCache is not null && _diskStore is not null &&
                        !_usesRemoteSstVerification)
                    {
                        await EnsureHybridSstsLocalAsync(
                                _diskStore.GetManifestSstNames(),
                                cancellationToken)
                            .ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    var token = checked(++_nextVerificationBarrierToken);
                    var barrier = new OnlineVerificationBarrier(
                        token,
                        _diskStore?.RootPath,
                        state.Sequence,
                        CaptureRuntimeHealth(state));
                    _verificationBarrier = barrier;

                    try
                    {
                        _failpoints.Hit(Failpoint.BeforeVerificationBarrierResponse);
                        await _verificationBarrierResponse().ConfigureAwait(false);
                    }
                    catch
                    {
                        _verificationBarrier = null;
                        barrier.Release();
                        throw;
                    }


                    return (
                        Barrier: (OnlineVerificationBarrier?)barrier,
                        RetryAfter: (Task?)null,
                        LayoutBusy: false);
                },
                CancellationToken.None).ConfigureAwait(false);

            if (admission.Barrier is not null)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    await ReleaseVerificationBarrierAsync(admission.Barrier).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                return admission.Barrier;
            }


            if (admission.RetryAfter is not null)
            {
                await admission.RetryAfter.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (admission.LayoutBusy && UsesBackgroundImmutableFlushes)
            {
                await DrainImmutableFlushesAsync(cancellationToken).ConfigureAwait(false);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(1), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    async Task<PantsStorageVerificationReport> RunStorageVerificationAsync(
        OnlineVerificationBarrier barrier,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var report = await _storageVerifier(barrier.Path!, cancellationToken)
                .ConfigureAwait(false);
            return report with
            {
                Authoritative = !_cloudMode && report.Authoritative,
                Health = barrier.RuntimeHealth == PantsEngineHealth.Healthy
                    ? report.Health
                    : barrier.RuntimeHealth
            };
        }
        finally
        {
            await ReleaseVerificationBarrierAsync(barrier).ConfigureAwait(false);
        }
    }

    async Task ReleaseAbandonedVerificationBarrierAsync(
        Task<OnlineVerificationBarrier> acquisition)
    {
        try
        {
            var barrier = await acquisition.ConfigureAwait(false);
            await ReleaseVerificationBarrierAsync(barrier).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The caller no longer owns an acquisition response that arrives later.
        }
    }

    static async Task ObserveStorageVerificationAsync(
        Task<PantsStorageVerificationReport> verification)
    {
        try
        {
            _ = await verification.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The barrier-owning verifier outlived its caller and releases itself.
        }
    }

    static PantsTimeoutException CreateVerificationTimeoutException() =>
        new("Storage verification did not complete before its deadline.");

    bool HasLayoutMutationInFlight(RuntimeState state) =>
        state.ImmutableMemtableFlushes.Count != 0 ||
        _walRuntime.Outstanding != 0 ||
        _flushRuntime.Outstanding != 0 ||
        _compactionRuntime.Outstanding != 0 ||
        _manifestWorker.Outstanding != 0 ||
        _garbageCollectionWorker.Outstanding != 0 ||
        _cloudWorker.Outstanding != 0 ||
        _cloudWalDrainScheduler.Outstanding != 0 ||
        _cloudMaintenanceScheduler.Outstanding != 0;

    PantsEngineHealth CaptureRuntimeHealth(RuntimeState state)
    {
        var storageHealth = _diskStore?.GetHealth(state) ?? state.Health;
        var health = EngineHealthClassifier.Classify(
            storageHealth,
            MemtableWritePressure.IsStalled(_options, state));
        return health == PantsEngineHealth.Healthy && !IsPrimaryLeaseHealthy
            ? PantsEngineHealth.Degraded
            : health;
    }

    public async ValueTask ShutdownAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (Volatile.Read(ref _disposed) != 0)
        {
            await _ownedRuntimeResourcesReleased.Task.WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            return;
        }


        try
        {
            await ShutdownCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PantsAbortedException) when (Volatile.Read(ref _disposed) != 0)
        {
            // Disposal can race shutdown admission after a worker timed out. The Actor is no
            // longer accepting commands, but callers still wait for the ownership release that
            // follows the last worker's exit.
            await _ownedRuntimeResourcesReleased.Task.WaitAsync(cancellationToken)
                .ConfigureAwait(false);
        }
    }

    async ValueTask ShutdownCoreAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var admission = SendAsync<Task>(
            state =>
            {
                lock (_directReadAdmissionGate)
                {
                    if (!_shutdownRequested)
                    {
                        if (state.ActiveSnapshotCount != 0)
                        {
                            throw PantsException.Create(
                                PantsErrorCode.Busy,
                                "Database shutdown is blocked by active transactions or scans.");
                        }

                        Volatile.Write(ref _shutdownRequested, true);
                        state.IsShuttingDown = true;
                        _cloudDurabilityWaits.StopForShutdown();
                        state.WriteAdmission?.Limiter?.BeginDrain();
                        _compactionRuntime.CancelOperations();
                        state.ActiveTransactions.Clear();
                        state.DirectReadOnlyTransactions.Clear();
                        state.ActiveScanSnapshots.Clear();

                        foreach (var flush in state.ImmutableMemtableFlushes.Values)
                        {
                            flush.FailWaiterForShutdown();
                        }


                        state.SignalWritePressureChanged();
                    }
                }

                return ValueTask.FromResult(
                    _verificationBarrier?.Released ?? Task.CompletedTask);
            },
            CancellationToken.None,
            enforceRuntimeResponseTimeout: false).AsTask();

        try
        {
            var verificationReleased = await admission
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            await verificationReleased.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = ObserveShutdownPreparationAsync(admission);
            throw;
        }


        if (UsesBackgroundImmutableFlushes)
        {
            await WaitForImmutableFlushWorkersAsync(cancellationToken).ConfigureAwait(false);
        }

        var preparation = SendAsync(
            async state =>
            {
                if (_shutdownPreparationCompleted)
                {
                    return true;
                }

                // A fenced WAL can make nothing further durable, and restart recovery is the
                // authority for what it holds. Skipping the final boundary lets shutdown release
                // the lease and files that recovery needs instead of failing on the fence forever.
                if (IsPrimaryLeaseHealthy && Volatile.Read(ref _commitApplyFailure) is null &&
                    _diskStore is { IsWalFenced: false, IsLocalDdlAuthorityAmbiguous: false })
                {
                    var cloudWalDrained = false;
                    _ = await _walRuntime.FlushDurabilityBoundaryAsync(
                            Failpoint.BeforeShutdownWalDurabilityBoundary)
                        .ConfigureAwait(false);

                    if (_cloudPersistence is not null && (_cloudLease?.IsHealthy ?? true))
                    {
                        var seal = await SealWalForCloudAsync()
                            .ConfigureAwait(false);

                        if (seal.Segment is not null)
                        {
                            _cloudWalSealController?.RecordSeal();
                            CancelCloudWalSealDeadline();
                        }


                        cloudWalDrained = await TryDrainCloudWalBacklogOnShutdownAsync(state)
                            .ConfigureAwait(false);
                    }


                    if (_cloudPersistence is not null && cloudWalDrained)
                    {
                        await FlushActiveMemtablesForShutdownAsync(state).ConfigureAwait(false);
                    }
                }

                if (IsPrimaryLeaseHealthy && Volatile.Read(ref _commitApplyFailure) is null &&
                    (_cloudLease?.IsHealthy ?? true) && _diskStore is not { IsLocalDdlAuthorityAmbiguous: true })
                {
                    await TryMirrorCloudStorageOnShutdownAsync(state).ConfigureAwait(false);
                }

                _shutdownPreparationCompleted = true;
                return true;
            },
            CancellationToken.None,
            enforceRuntimeResponseTimeout: false).AsTask();

        try
        {
            await preparation.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _ = ObserveShutdownPreparationAsync(preparation);
            throw;
        }
        catch (Exception exception)
        {
            try
            {
                _ = await SendAsync(
                        state =>
                        {
                            Volatile.Write(ref _shutdownRequested, false);
                            state.IsShuttingDown = false;
                            state.SignalWritePressureChanged();
                            return ValueTask.FromResult(true);
                        },
                        CancellationToken.None,
                        enforceRuntimeResponseTimeout: false,
                        awaitAdmissionIndefinitely: true)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Preserve the preparation failure; disposal remains available as a fallback.
            }

            ExceptionDispatchInfo.Capture(exception).Throw();
        }


        if (UsesBackgroundImmutableFlushes)
        {
            await WaitForImmutableFlushWorkersAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    async ValueTask FlushActiveMemtablesForShutdownAsync(RuntimeState state)
    {
        if (_diskStore is null || !state.ActiveMemtableBytes.Values.Any(static bytes => bytes > 0))
        {
            return;
        }

        var started = Stopwatch.GetTimestamp();
        await _flushRuntime.FlushAsync(MetadataOrigin.Shutdown).ConfigureAwait(false);
        _telemetry.RecordFlush(Stopwatch.GetElapsedTime(started));
        state.UnflushedFamilies.Clear();
        ClearMemtableAccounting(state);
        _cloudMemtableSegments?.Reinitialize([], _diskStore.CurrentWalSegmentId);
        PublishSnapshot(state);
    }

    static async Task ObserveShutdownPreparationAsync(Task preparation)
    {
        try
        {
            await preparation.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A timed-out caller no longer owns this admitted durability work.
        }
    }

    static async Task RunCloudLeaseHeartbeatAsync(
        CloudLeaseCoordinator lease,
        TimeSpan interval,
        TimeProvider timeProvider,
        CancellationToken cancellationToken
    )
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await lease.WaitForRenewalAsync(interval, cancellationToken).ConfigureAwait(false);

                try
                {
                    await lease.RenewAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (PantsException error) when (
                    error is PantsIOException or PantsTimeoutException or PantsLeaseIndeterminateException && lease.IsHealthy)
                {
                    await Task.Delay(lease.RenewalRetryPause, timeProvider, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (PantsException)
        {
            // The coordinator marks the lease unhealthy and invokes the configured callback.
        }
    }

    ValueTask<T> SendAsync<T>(
        Func<RuntimeState, ValueTask<T>> operation,
        CancellationToken cancellationToken,
        Action<T>? abandonedResponse = null,
        bool enforceRuntimeResponseTimeout = true,
        bool awaitAdmissionIndefinitely = false,
        [CallerMemberName] string requestKind = "RuntimeCommand"
    ) =>
        SendWithinDeadlineAsync(
            (state, _) => operation(state),
            cancellationToken,
            abandonedResponse,
            enforceRuntimeResponseTimeout,
            requestKind,
            awaitAdmissionIndefinitely: awaitAdmissionIndefinitely);

    /// <param name="enforceRuntimeResponseTimeout">
    ///     Whether the response wait is bounded by the runtime deadline (and abandoned on expiry).
    /// </param>
    /// <param name="awaitAdmissionIndefinitely">
    ///     Whether the enqueue may wait for a queue slot past the runtime deadline. Only runtime-owned
    ///     continuations whose work is already in progress opt in; every caller-facing request is
    ///     bounded, and an expiry before admission is a definite timeout.
    /// </param>
    async ValueTask<T> SendWithinDeadlineAsync<T>(
        Func<RuntimeState, OperationDeadline, ValueTask<T>> operation,
        CancellationToken cancellationToken,
        Action<T>? abandonedResponse = null,
        bool enforceRuntimeResponseTimeout = true,
        [CallerMemberName] string requestKind = "RuntimeCommand",
        bool outcomeMayCommit = false,
        OperationDeadline? suppliedDeadline = null,
        bool awaitAdmissionIndefinitely = false
    )
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw PantsException.Create(PantsErrorCode.Aborted, "Pants database is disposed.");
        }

        var requestId = NextRuntimeRequestId();
        var started = Stopwatch.GetTimestamp();
        var deadline = suppliedDeadline ?? OperationDeadline.FromStart(
            _runtimeTimeProvider.GetTimestamp(),
            _options.RuntimeResponseTimeout,
            _runtimeTimeProvider);
        var command = new RuntimeCommand<T>(
            state => operation(state, deadline),
            _runtimeResponses,
            requestId,
            requestKind,
            abandonedResponse,
            cancellationToken);
        Interlocked.Increment(ref _commandsEnqueued);
        var response = command.Response;
        var admitted = false;
        Interlocked.Increment(ref _queuedCommands);

        try
        {
            if (awaitAdmissionIndefinitely)
            {
                // Runtime-owned continuations keep waiting for a slot; abandoning them here would
                // drop work already done.
                await _commands.Writer.WriteAsync(command, cancellationToken).ConfigureAwait(false);
            }
            else if (!await DeadlineBoundedAdmission.TryWriteAsync(
                         _commands.Writer, command, deadline, _runtimeTimeProvider, cancellationToken)
                     .ConfigureAwait(false))
            {
                _telemetry.RecordCommandRejected();
                throw CreateRuntimeAdmissionTimeout(requestKind, requestId, deadline.Budget);
            }

            admitted = true;

            try
            {
                if (!enforceRuntimeResponseTimeout)
                {
                    return await response.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                return await response.WaitAsync(
                        suppliedDeadline?.Remaining ?? _options.RuntimeResponseTimeout,
                        _runtimeTimeProvider,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                if (command.AbandonResponse(deadline.Budget))
                {
                    throw CreateRuntimeResponseTimeout(requestKind, requestId, outcomeMayCommit);
                }

                return await response.ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (
                cancellationToken.IsCancellationRequested &&
                command.AbandonResponse(deadline.Budget))
            {
                if (outcomeMayCommit)
                {
                    throw new PantsCommitOutcomeUnknownException(
                        "The caller canceled after the DDL operation was admitted. The operation remains " +
                        "runtime-owned; reconcile the column-family catalog before retrying.", exception);
                }

                throw;
            }
        }
        catch (OperationCanceledException)
        {
            if (!admitted)
            {
                _telemetry.RecordCommandRejected();
            }

            throw;
        }
        catch (PantsNoSpaceException)
        {
            _telemetry.RecordWriteStallNoSpace();
            throw;
        }
        catch (ChannelClosedException exception)
        {
            throw PantsException.Create(
                PantsErrorCode.Aborted,
                "The Pants runtime is closed.",
                exception);
        }
        finally
        {
            command.UnregisterResponse();
            Interlocked.Decrement(ref _queuedCommands);
            _telemetry.RecordCommandLatency(Stopwatch.GetElapsedTime(started));
        }
    }

    async ValueTask<ulong> SendCommitAsync(
        PantsWriteOptions writeOptions,
        CommitPayload payload,
        OperationDeadline operationDeadline,
        CancellationToken cancellationToken
    )
    {
        CommitRuntimeCommand? command = null;
        ColumnFamilyIdentity[] commitFamilies = [];
        var requestId = 0L;
        var admitted = false;
        var queued = false;
        var started = Stopwatch.GetTimestamp();

        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw PantsException.Create(PantsErrorCode.Aborted, "Pants database is disposed.");
            }

            if (RequiresWriteAdmission(payload))
            {
                ThrowIfRuntimeWorkerWriteStalled();
            }

            commitFamilies = GetCommitFamilies(payload);
            requestId = NextRuntimeRequestId();

            if (operationDeadline.IsExpired)
            {
                throw new PantsTimeoutException("Write deadline expired before submission; no mutation was admitted.");
            }

            _failpoints.Hit(Failpoint.BeforeCommitSubmission);
            command = new CommitRuntimeCommand(
                writeOptions,
                payload,
                state => ExecuteCommitAsync(state, writeOptions, payload, operationDeadline),
                _runtimeResponses,
                requestId,
                nameof(CommitAsync),
                operationDeadline);
            Interlocked.Increment(ref _queuedCommands);
            queued = true;
            await operationDeadline.RunAsync(
                token => _commands.Writer.WriteAsync(command, token), cancellationToken).ConfigureAwait(false);
            admitted = true;
            CommitCompletion completion;

            try
            {
                _commitAdmittedObserver?.Invoke(payload.TransactionId);
            }
            catch (Exception)
            {
                // A diagnostic observer cannot change an already accepted commit's outcome.
            }

            try
            {
                completion = await command.Task.WaitAsync(
                        operationDeadline.Remaining,
                        _runtimeTimeProvider,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                if (command.AbandonResponse(_options.RuntimeResponseTimeout))
                {
                    throw CreateRuntimeResponseTimeout(
                        nameof(CommitAsync),
                        requestId,
                        payload.Operations.Count != 0);
                }

                completion = await command.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested)
            {
                if (command.AbandonResponse(_options.RuntimeResponseTimeout))
                {
                    if (payload.Operations.Count == 0)
                    {
                        throw new OperationCanceledException(
                            "The caller canceled after an empty or assertion-only commit was admitted. " +
                            "No persisted mutation was submitted.",
                            exception,
                            cancellationToken);
                    }

                    throw new PantsCommitOutcomeUnknownException(
                        "The caller canceled after the commit was admitted. The operation remains " +
                        "runtime-owned, its outcome is unknown, and it is not automatically safe to retry.",
                        exception);
                }

                completion = await command.Task.ConfigureAwait(false);
            }


            if (completion.WriteStalled)
            {
                foreach (var family in commitFamilies)
                {
                    _writeStallHints.TryAdd(family, 0);
                }
            }

            return completion.Sequence;
        }
        catch (OperationCanceledException)
        {
            if (!admitted)
            {
                _telemetry.RecordCommandRejected();
            }

            throw;
        }
        catch (PantsNoSpaceException)
        {
            _telemetry.RecordWriteStallNoSpace();
            throw;
        }
        catch (ChannelClosedException exception)
        {
            throw PantsException.Create(
                PantsErrorCode.Aborted,
                "The Pants runtime is closed.",
                exception);
        }
        finally
        {
            command?.UnregisterResponse();

            if (queued)
            {
                Interlocked.Decrement(ref _queuedCommands);
            }


            if (!admitted)
            {
                if (command is null)
                {
                    payload.Dispose();
                }
                else
                {
                    command.DisposePayload();
                }
            }

            _telemetry.RecordCommandLatency(Stopwatch.GetElapsedTime(started));
        }
    }

    long NextRuntimeRequestId()
    {
        var requestId = Interlocked.Increment(ref _nextRuntimeRequestId);

        if (requestId <= 0)
        {
            throw new PantsInternalException("The runtime request ID space is exhausted.");
        }


        return requestId;
    }

    static PantsTimeoutException CreateRuntimeAdmissionTimeout(
        string requestKind,
        long requestId,
        TimeSpan budget
    ) =>
        new(
            $"Runtime request '{requestKind}' with request ID {requestId} could not be queued within " +
            $"its runtime deadline of {budget:c} because the runtime command queue stayed full; " +
            "the request was never admitted and nothing was applied.");

    PantsException CreateRuntimeResponseTimeout(
        string requestKind,
        long requestId,
        bool commitOutcomeUnknown
    )
    {
        var message =
            $"Runtime request '{requestKind}' with request ID {requestId} exceeded " +
            $"RuntimeResponseTimeout {_options.RuntimeResponseTimeout:c} after admission; " +
            "the operation may still complete, its outcome is unknown, and it is not automatically " +
            "safe to retry.";
        return commitOutcomeUnknown
            ? new PantsCommitOutcomeUnknownException(message)
            : new PantsTimeoutException(message);
    }

    static async Task DisposeAbandonedTransactionAsync(IPantsTransaction transaction)
    {
        try
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The runtime retains ownership of shutdown cleanup after response abandonment.
        }
    }

    async Task ReleaseAbandonedScanSnapshotAsync(long snapshotId)
    {
        try
        {
            await ReleaseScanSnapshotAsync(snapshotId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The runtime retains ownership of shutdown cleanup after response abandonment.
        }
    }

    void ThrowIfRuntimeWorkerWriteStalled()
    {
        ThrowIfCloudWalUploadWriteStalled();

        if (_hybridCache is not null &&
            _compactionRuntime.Outstanding >= _options.CoordinatorQueueCapacity)
        {
            _telemetry.RecordWriteStallCompaction();
            throw new PantsWriteStallException(
                "Writes are stalled while the bounded hybrid compaction queue is full.");
        }
    }

    void ThrowIfCloudWalUploadWriteStalled()
    {
        if (!_cloudMode || _cloudWalUploads.Count < _options.CoordinatorQueueCapacity)
        {
            return;
        }

        _telemetry.RecordWriteStallCloud();
        throw new PantsWriteStallException(
            "Writes are stalled while the bounded cloud upload queue is full.");
    }

    async Task RunLoopAsync()
    {
        var commitCoalescer = new CommitCoalescer(
            _diskStore is not null &&
            _options.FlushAfterWalRecords == 0,
            _options.MemtableSizeLimitBytes,
            _telemetry,
            (commits, state, durability, beforeSync, deadline) => _walRuntime.AppendCommitGroupAsync(
                commits,
                state,
                durability,
                beforeSync,
                deadline),
            () => _failpoints.Hit(Failpoint.AfterCoalescedCommitOperationApply));

        try
        {
            await foreach (var command in _commands.Reader
                               .ReadAllAsync(_loopCancellation.Token)
                               .ConfigureAwait(false))
            {
                ApplyPendingPersistenceAnomaly(_state);

                if (command is not CommitRuntimeCommand firstCommit)
                {
                    await command.ExecuteAsync(_state).ConfigureAwait(false);
                    _failpoints.Hit(Failpoint.AfterRuntimeCommandExecution);
                    continue;
                }


                var commits = new List<CommitRuntimeCommand> { firstCommit };
                await Task.Yield();

                while (commits.Count < 64 &&
                       _commands.Reader.TryPeek(out var next) &&
                       next is CommitRuntimeCommand &&
                       _commands.Reader.TryRead(out var admitted))
                {
                    commits.Add((CommitRuntimeCommand)admitted);
                }


                try
                {
                    if (commitCoalescer.CanAttempt(commits))
                    {
                        await ExecuteCoalescedCommitsAsync(_state, commits, commitCoalescer)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        foreach (var commit in commits)
                        {
                            await commit.ExecuteAsync(_state).ConfigureAwait(false);
                        }
                    }
                }
                finally
                {
                    foreach (var commit in commits)
                    {
                        commit.DisposePayload();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_loopCancellation.IsCancellationRequested)
        {
        }
    }

    async ValueTask ExecuteCoalescedCommitsAsync(
        RuntimeState state,
        List<CommitRuntimeCommand> commits,
        CommitCoalescer commitCoalescer
    )
    {
        var diskStore = _diskStore ??
                        throw new PantsInternalException("A coalesced commit requires persistent storage.");
        var preparedCommands = new List<CommitRuntimeCommand>(commits.Count);
        var stagedBytesByFamily = new Dictionary<ColumnFamilyIdentity, long>(
            ColumnFamilyIdentityComparer.Instance);
        PantsDurability? groupDurability = null;
        Exception? deferredError = null;
        var stopIndex = commits.Count;

        for (var index = 0; index < commits.Count; index++)
        {
            var command = commits[index];

            if (!commitCoalescer.TryStage(
                    state,
                    command,
                    groupDurability,
                    stagedBytesByFamily,
                    preparedCommands))
            {
                stopIndex = index;
                break;
            }


            groupDurability ??= command.WriteOptions.Durability;

            try
            {
                await PrepareCommitAsync(
                        state,
                        command.Payload,
                        command.WriteOptions.Durability,
                        command.Deadline)
                    .ConfigureAwait(false);
                preparedCommands.Add(command);
                _failpoints.Hit(Failpoint.AfterCoalescedCommitPreparation);
            }
            catch (Exception exception)
            {
                deferredError = exception;
                stopIndex = index;
                break;
            }
        }


        if (preparedCommands.Count == 0)
        {
            await ExecuteRemainingDrainedCommitsAsync(
                    state,
                    commits,
                    stopIndex,
                    deferredError)
                .ConfigureAwait(false);
            return;
        }

        var durability = groupDurability ??
                         throw new PantsInternalException("A coalesced commit group has no durability policy.");
        var writtenWalSegmentId = diskStore.CurrentWalSegmentId;
        var walBytesAtGroupStart = diskStore.WalBytesWrittenTotal;
        IReadOnlyList<PreparedCoalescedCommit> prepared;

        try
        {
            prepared = CommitCoalescer.CreatePreparedCommits(state, preparedCommands, diskStore.CommitSequenceFloor);
            await commitCoalescer.AppendAsync(
                    state,
                    prepared,
                    durability,
                    Failpoint.BeforeCoalescedWalDurabilityBoundary)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (diskStore.IsWalFenced)
            {
                Volatile.Write(ref _persistenceAnomaly, 1);
                MarkPersistenceAnomaly(state);
            }

            if (RuntimeExceptionMapper.IsNoSpace(exception))
            {
                state.RecordNoSpaceEvent();
            }

            foreach (var command in preparedCommands)
            {
                command.Fail(state, exception, false);
            }

            if (exception is WalCommitGroupRollbackException)
            {
                RecordPostDurabilityFailure(state, exception);
                FailRemainingDrainedCommits(
                    state,
                    commits,
                    stopIndex,
                    new PantsFencedException(
                        "The commit was not applied because an earlier WAL rollback failed and " +
                        "fenced this writer.",
                        exception));
                return;
            }

            await ExecuteRemainingDrainedCommitsAsync(
                    state,
                    commits,
                    stopIndex,
                    deferredError)
                .ConfigureAwait(false);
            return;
        }


        RecordLocalWalMemtableStarts(
            state,
            prepared.SelectMany(static commit => commit.Families),
            walBytesAtGroupStart);

        try
        {
            if (durability == PantsDurability.Sync)
            {
                _failpoints.Hit(Failpoint.AfterCoalescedWalDurabilityBoundary);
            }
        }
        catch (Exception exception)
        {
            RecordPostDurabilityFailure(state, exception);
        }

        try
        {
            _failpoints.Hit(Failpoint.BeforeCoalescedCommitApply);
            commitCoalescer.Apply(state, prepared);

            foreach (var commit in prepared)
            {
                if (_cloudPersistence is not null)
                {
                    TrackCloudMemtableWrites(commit.Families, writtenWalSegmentId);
                }

                _telemetry.RecordTransactionCommit();
            }


            PublishSnapshot(state);
        }
        catch (Exception exception)
        {
            RecordPostDurabilityFailure(state, exception);
            var commitFailure = new PantsCommitOutcomeUnknownException(
                "The commit group was accepted by the runtime but could not be applied to its live " +
                "state. Reopen and reconcile before retrying.",
                exception);
            Volatile.Write(ref _commitApplyFailure, commitFailure);

            foreach (var commit in prepared)
            {
                commit.Command.Fail(state, commitFailure, false);
            }


            FailRemainingDrainedCommits(
                state,
                commits,
                stopIndex,
                new PantsFencedException(
                    "The commit was not applied because an earlier accepted commit could not be " +
                    "applied to live state.",
                    commitFailure));
            return;
        }

        foreach (var commit in prepared)
        {
            commit.Command.Complete(new CommitCompletion(commit.Sequence, IsCommitWriteStalled(state, commit.Families)));
        }

        await RunCoalescedCommitMaintenanceAsync(state, diskStore, prepared)
            .ConfigureAwait(false);
        await ExecuteRemainingDrainedCommitsAsync(
                state,
                commits,
                stopIndex,
                deferredError)
            .ConfigureAwait(false);
    }

    void FailRemainingDrainedCommits(
        RuntimeState state,
        List<CommitRuntimeCommand> commits,
        int startIndex,
        Exception failure
    )
    {
        for (var index = startIndex; index < commits.Count; index++)
        {
            var command = commits[index];
            DiscardUnpreparedCommit(state, command.Payload);
            command.Fail(state, failure);
        }
    }

    static async ValueTask ExecuteRemainingDrainedCommitsAsync(
        RuntimeState state,
        List<CommitRuntimeCommand> commits,
        int stopIndex,
        Exception? deferredError
    )
    {
        var nextIndex = stopIndex;

        if (stopIndex < commits.Count)
        {
            var stopped = commits[stopIndex];

            if (deferredError is not null)
            {
                stopped.Fail(state, deferredError);
            }
            else
            {
                await stopped.ExecuteAsync(state).ConfigureAwait(false);
            }


            nextIndex++;
        }


        for (var index = nextIndex; index < commits.Count; index++)
        {
            await commits[index].ExecuteAsync(state).ConfigureAwait(false);
        }
    }

    async ValueTask RunCoalescedCommitMaintenanceAsync(
        RuntimeState state,
        LocalDiskStore diskStore,
        IReadOnlyList<PreparedCoalescedCommit> prepared
    )
    {
        try
        {
            foreach (var commit in prepared)
            {
                await FlushAtConfiguredThresholdAsync(state, commit.Families)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            RecordPostDurabilityFailure(state, exception);
        }

        try
        {
            await RotateLocalWalAtConfiguredThresholdAsync(state, diskStore).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RecordPostDurabilityFailure(state, exception);
        }

        if (_cloudPersistence is not null &&
            prepared[0].Command.WriteOptions.Durability == PantsDurability.CloudAsync)
        {
            foreach (var commit in prepared)
            {
                RecordCloudWalWrite(
                    _cloudWalSealController ??
                    throw new PantsInternalException("CloudAsync has no WAL seal controller."),
                    commit.Command.Payload);
            }

            ScheduleCloudAsyncWalMaintenance(diskStore);
        }
    }

    void ScheduleCloudAsyncWalMaintenance(LocalDiskStore diskStore)
    {
        var controller = _cloudWalSealController ??
                         throw new PantsInternalException("CloudAsync has no WAL seal controller.");

        if (controller.ShouldSeal(diskStore.ActiveWalBytes))
        {
            ScheduleCloudWalSealDeadline(TimeSpan.Zero);
            return;
        }


        ScheduleCloudWalSealDeadline();
        ScheduleCloudWalBacklogDrain();
    }

    void RecordPostDurabilityFailure(RuntimeState state, Exception exception)
    {
        if (RuntimeExceptionMapper.ToPublicException(exception) is PantsNoSpaceException)
        {
            state.RecordNoSpaceEvent();
            _telemetry.RecordWriteStallNoSpace();
        }

        Volatile.Write(ref _persistenceAnomaly, 1);
        MarkPersistenceAnomaly(state);
    }

    async ValueTask<CommitCompletion> ExecuteCommitAsync(
        RuntimeState state,
        PantsWriteOptions writeOptions,
        CommitPayload payload,
        OperationDeadline deadline
    )
    {
        if (!RequiresCommitEffects(state, payload, writeOptions.Durability))
        {
            ThrowIfShuttingDown(state);
            UnregisterCommittingTransaction(state, payload);
            _telemetry.RecordTransactionCommit();
            SchedulePublicationGarbageCollection();
            return new CommitCompletion(payload.StartSnapshot.Sequence, false);
        }

        EnsureCloudWriteAuthorityValid(payload.Operations.Count != 0);
        await PrepareCommitAsync(state, payload, writeOptions.Durability, deadline)
            .ConfigureAwait(false);
        var completionSequence = payload.Operations.Count != 0 || payload.Asserts.Values.Any(static values => values.Count != 0)
            ? state.Sequence : payload.StartSnapshot.Sequence;

        if (payload.Operations.Count != 0)
        {
            var operationFamilies = GetOperationFamilies(payload);
            ulong? writtenWalSegmentId = null;
            ulong commitSequence;

            if (_diskStore is null)
            {
                commitSequence = SequenceSpace.CommitSequenceAfter(state.Sequence, payload.Operations.Count);
            }
            else
            {
                writtenWalSegmentId = _diskStore.CurrentWalSegmentId;
                var walBytesAtCommitStart = _diskStore.WalBytesWrittenTotal;
                var persisted = await PersistCommitAsync(
                        state,
                        payload,
                        writeOptions.Durability,
                        deadline)
                    .ConfigureAwait(false);
                commitSequence = persisted.CommitSequence;

                if (!persisted.AutomaticallyFlushed)
                {
                    RecordLocalWalMemtableStarts(
                        state,
                        operationFamilies,
                        walBytesAtCommitStart);
                }


                ApplyCommittedOperations(state, payload, commitSequence);
                TrackCloudMemtableWrites(operationFamilies, writtenWalSegmentId.Value);

                if (persisted.AutomaticallyFlushed)
                {
                    state.UnflushedFamilies.Clear();
                    ClearMemtableAccounting(state);
                    _cloudMemtableSegments?.Reinitialize([], _diskStore.CurrentWalSegmentId);
                }
            }


            if (!writtenWalSegmentId.HasValue)
            {
                ApplyCommittedOperations(state, payload, commitSequence);
            }

            completionSequence = commitSequence;

            if (_cloudPersistence is not null &&
                writeOptions.Durability == PantsDurability.CloudStrict)
            {
                PublishSnapshot(state);

                try
                {
                    await CompleteCloudStrictCommitAsync(payload, deadline).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    RecordPostDurabilityFailure(state, exception);
                    PublishSnapshot(state);
                    throw CreateCloudStrictCommitOutcomeUnknown(exception);
                }
            }

            try
            {
                await FlushAtWalRecordThresholdAsync(state).ConfigureAwait(false);
                await FlushAtConfiguredThresholdAsync(state, operationFamilies).ConfigureAwait(false);
            }
            catch (Exception exception) when (
                HasAuthoritativeLocalWalWrite(writeOptions.Durability))
            {
                RecordPostDurabilityFailure(state, exception);
            }
        }
        else if (payload.Mode == PantsTransactionMode.ReadWrite &&
                 writeOptions.Durability == PantsDurability.Sync &&
                 _diskStore is not null)
        {
            _ = await _walRuntime.FlushDurabilityBoundaryAsync().ConfigureAwait(false);
        }
        else if (payload.Mode == PantsTransactionMode.ReadWrite &&
                 writeOptions.Durability == PantsDurability.CloudStrict &&
                 _cloudPersistence is not null &&
                 state.Sequence > Volatile.Read(ref _walCloudDurableSequence))
        {
            try
            {
                await CompleteCloudStrictCommitAsync(payload, deadline).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                RecordPostDurabilityFailure(state, exception);
                PublishSnapshot(state);
                throw CreateCloudStrictCommitOutcomeUnknown(exception);
            }
        }


        PublishSnapshot(state);
        _telemetry.RecordTransactionCommit();
        return new CommitCompletion(completionSequence, IsCommitWriteStalled(state, payload));
    }

    async ValueTask PrepareCommitAsync(
        RuntimeState state,
        CommitPayload payload,
        PantsDurability durability,
        OperationDeadline deadline
    )
    {
        if (payload.Operations.Count != 0)
        {
            ThrowIfCommitApplicationFailed();
            EnsureCloudWriteAuthorityValid();

            if (state.WriteAdmission?.HardPending == true)
            {
                ThrowWriteAdmissionStall(new WriteAdmissionStall(true,
                    $"Pending compaction debt reached its configured hard limit ({state.WriteAdmission.PendingBytes} bytes)."));
            }
        }

        ThrowIfShuttingDown(state);
        ThrowIfVerificationInProgress();

        if (RequiresWriteAdmission(payload))
        {
            ThrowIfCloudWalUploadWriteStalled();
            ThrowIfCriticalL0WriteAdmissionStalled(state, GetCommitFamilies(payload));
        }


        UnregisterCommittingTransaction(state, payload);

        if (_diskStore is not null)
        {
            DeferObsoleteFileCollectionUntilSnapshotsRelease(state);

            var storageChanged = false;
            await _garbageCollectionWorker
                .ExecuteAsync(() =>
                    storageChanged = _diskStore.CollectObsoleteFiles(state))
                .ConfigureAwait(false);
            var requiresCloudMaintenance = _cloudPersistence is not null &&
                                           (storageChanged ||
                                            _cloudPersistence.HasPersistenceAnomaly ||
                                            _hybridCache?.RequiresEviction(_diskStore) == true);

            if (durability == PantsDurability.CloudAsync)
            {
                if (requiresCloudMaintenance)
                {
                    _cloudMaintenanceScheduler.Signal();
                }
            }
            else if (requiresCloudMaintenance)
            {
                await MirrorCloudStorageAsync(deadline).ConfigureAwait(false);
            }
            else if (_cloudPersistence is not null && payload.Operations.Count != 0)
            {
                await ExecuteCloudWithinDeadlineAsync(
                        deadline,
                        _cloudPersistence.ValidateWriteAuthorityAsync,
                        false)
                    .ConfigureAwait(false);
            }
        }


        try
        {
            await CommitValidator.ValidateAsync(
                state,
                payload,
                _diskStore,
                _readMetadataBudget,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (PantsWriteConflictException exception)
        {
            _telemetry.RecordWriteConflict(exception.IsRangeConflict);
            throw;
        }

        if (payload.Operations.Count != 0)
        {
            WalReplayAdmission.Require(payload, durability, _options.MaximumReplayableTransactionBytes);
            await RelieveWritePressureAsync(state, payload, deadline).ConfigureAwait(false);

            if (_hybridCache is not null && _diskStore is not null)
            {
                await _hybridCache.EnsureWriteCapacityAsync(
                        _diskStore,
                        payload,
                        _options.PerformanceGoal,
                        durability,
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }

            payload.PrepareOperations(state.Clock.UtcNow);
        }
    }

    void UnregisterCommittingTransaction(RuntimeState state, CommitPayload payload)
    {
        if (!state.ActiveTransactions.Remove(payload.TransactionId))
        {
            throw PantsException.Create(
                PantsErrorCode.InvalidArgument,
                $"Transaction {payload.TransactionId} is not active.");
        }

        _telemetry.RecordSnapshotUnregister(payload.TransactionId);
    }

    bool RequiresCommitEffects(RuntimeState state, CommitPayload payload, PantsDurability durability)
    {
        if (payload.Mode == PantsTransactionMode.ReadOnly)
        {
            return false;
        }

        return payload.Operations.Count != 0 || payload.Asserts.Values.Any(static values => values.Count != 0) ||
               durability == PantsDurability.Sync && _diskStore is not null;
    }

    void ApplyCommittedOperations(RuntimeState state, CommitPayload payload, ulong sequence)
    {
        try
        {
            var staged = new StagedMemtableApply(state);
            _failpoints.Hit(Failpoint.BeforeCommitApply);
            payload.Operations.ForEach(operation => staged.Stage(operation, sequence));
            staged.Publish(sequence);
        }
        catch (Exception exception)
        {
            RecordPostDurabilityFailure(state, exception);
            var failure = new PantsCommitOutcomeUnknownException(
                "The runtime accepted the transaction but could not publish its complete memtable " +
                "effects. Reopen to recover the complete WAL unit before further changes.", exception);
            Volatile.Write(ref _commitApplyFailure, failure);
            throw failure;
        }
    }

    void DiscardUnpreparedCommit(RuntimeState state, CommitPayload payload)
    {
        if (state.ActiveTransactions.Remove(payload.TransactionId))
        {
            _telemetry.RecordSnapshotUnregister(payload.TransactionId);
        }
    }

    async ValueTask<(bool AutomaticallyFlushed, ulong CommitSequence)> PersistCommitAsync(
        RuntimeState state,
        CommitPayload payload,
        PantsDurability durability,
        OperationDeadline deadline
    )
    {
        var diskStore = _diskStore ??
                        throw new PantsInternalException("Persistent commit has no disk store.");
        WalCommitResult result;

        try
        {
            result = await _walRuntime.AppendCommitAsync(
                    payload,
                    state.Sequence,
                    durability is PantsDurability.CloudAsync or PantsDurability.CloudStrict
                        ? PantsDurability.Buffered
                        : durability,
                    deadline)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (diskStore.IsWalFenced)
            {
                RecordPostDurabilityFailure(state, exception);
            }

            throw;
        }


        try
        {
            if (result.PostDurabilityFailure is not null)
            {
                RecordPostDurabilityFailure(state, result.PostDurabilityFailure);
            }

            var automaticallyFlushed = false;

            if (!UsesBackgroundImmutableFlushes &&
                _options.FlushAfterWalRecords > 0 &&
                diskStore.WalRecords >= _options.FlushAfterWalRecords)
            {
                await _flushRuntime.FlushAsync(state).ConfigureAwait(false);
                await MirrorCloudStorageAsync(deadline).ConfigureAwait(false);
                await RunBackgroundCompactionAsync(state).ConfigureAwait(false);
                automaticallyFlushed = true;
            }


            try
            {
                await RotateLocalWalAtConfiguredThresholdAsync(state, diskStore).ConfigureAwait(false);
            }
            catch (Exception exception) when (HasAuthoritativeLocalWalWrite(durability))
            {
                RecordPostDurabilityFailure(state, exception);
            }

            if (_cloudPersistence is not null && durability == PantsDurability.CloudAsync)
            {
                var controller = _cloudWalSealController ??
                                 throw new PantsInternalException("CloudAsync has no WAL seal controller.");
                RecordCloudWalWrite(controller, payload);

                if (controller.ShouldSeal(diskStore.ActiveWalBytes))
                {
                    try
                    {
                        await SealCloudAsyncWalAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        RecordPostDurabilityFailure(state, exception);

                        if (IsRetryableCloudWalSealFailure(exception))
                        {
                            ScheduleCloudWalSealDeadline(TimeSpan.Zero);
                        }
                    }
                }
                else
                {
                    ScheduleCloudWalSealDeadline();
                    ScheduleCloudWalBacklogDrain();
                }
            }

            return (automaticallyFlushed, result.CommitSequence);
        }
        catch (Exception exception) when (durability == PantsDurability.CloudStrict)
        {
            RecordPostDurabilityFailure(state, exception);
            throw CreateCloudStrictCommitOutcomeUnknown(exception);
        }
    }

    static PantsCommitOutcomeUnknownException CreateCloudStrictCommitOutcomeUnknown(
        Exception exception) => exception as PantsCommitOutcomeUnknownException ??
        new PantsCommitOutcomeUnknownException(
            "CloudStrict commit outcome is indeterminate because cloud durability was not confirmed. " +
            "Reopen and reconcile before retrying.",
            exception);

    async ValueTask CompleteCloudStrictCommitAsync(
        CommitPayload payload,
        OperationDeadline deadline
    )
    {
        var controller = _cloudWalSealController ??
                         throw new PantsInternalException("CloudStrict has no WAL seal controller.");
        RecordCloudWalWrite(controller, payload);

        CloudWalSealResult seal;

        try
        {
            seal = await SealWalForCloudAsync().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (IsRetryableCloudWalSealFailure(exception))
            {
                ScheduleCloudWalSealDeadline(TimeSpan.Zero);
            }

            throw;
        }


        if (seal.Segment is not null)
        {
            controller.RecordSeal();
            CancelCloudWalSealDeadline();
        }

        if (seal.PostRotationFailure is not null)
        {
            ScheduleCloudWalBacklogDrain();
            ExceptionDispatchInfo.Capture(seal.PostRotationFailure).Throw();
        }

        try
        {
            await ExecuteCloudWithinDeadlineAsync(
                    deadline,
                    DrainCloudWalBacklogWithFailureTrackingAsync,
                    true)
                .ConfigureAwait(false);
        }
        catch (PantsException exception) when (IsRetryableCloudWalSealFailure(exception))
        {
            ScheduleCloudWalBacklogDrain();
            throw new PantsIOException(
                "Cloud-strict WAL publication outcome is indeterminate; local recovery " +
                "evidence is retained for retry.",
                exception);
        }
    }

    async ValueTask SealCloudAsyncWalAsync()
    {
        EnsureCloudWriteAuthorityValid();
        var seal = await SealWalForCloudAsync().ConfigureAwait(false);

        if (seal.Segment is null)
        {
            return;
        }


        _cloudWalSealController?.RecordSeal();
        CancelCloudWalSealDeadline();
        ScheduleCloudWalBacklogDrain();
    }

    async ValueTask<CloudWalSealResult> SealWalForCloudAsync()
    {
        var started = Stopwatch.GetTimestamp();
        SealedWalSegment? segment;
        Exception? postRotationFailure = null;

        try
        {
            segment = await _walRuntime.SealCloudWalAsync().ConfigureAwait(false);
        }
        catch (WalCloudSealCompletedException completed)
        {
            segment = completed.Segment;
            postRotationFailure = completed.InnerException ?? completed;
        }


        if (segment is not null)
        {
            _cloudWalUploads.Admit(segment);
            await _walRuntime.CompleteCloudWalSealAsync(segment).ConfigureAwait(false);
            _telemetry.RecordCloudAsyncWalSegmentSealed(
                segment.SegmentId,
                segment.Bytes.LongLength,
                Stopwatch.GetElapsedTime(started));
        }

        return new CloudWalSealResult(segment, postRotationFailure);
    }

    void ScheduleCloudWalBacklogDrain() => _cloudWalDrainScheduler.Signal();

    void ScheduleCloudWalSealDeadline(TimeSpan? requestedDelay = null)
    {
        var delay = requestedDelay ?? _cloudWalSealController?.RemainingDelay;

        if (!delay.HasValue || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }


        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            _loopCancellation.Token);
        Task deadlineTask;
        lock (_cloudWalSealDeadlineGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                cancellation.Dispose();
                return;
            }

            _cloudWalSealDeadlineCancellation?.Cancel();
            _cloudWalSealDeadlineCancellation = cancellation;
            deadlineTask = RunCloudWalSealDeadlineAsync(delay.Value, cancellation);
            _cloudWalSealDeadlineTasks.Add(deadlineTask);
        }

        _ = ObserveCloudWalSealDeadlineAsync(deadlineTask, cancellation);
    }

    async Task ObserveCloudWalSealDeadlineAsync(
        Task deadlineTask,
        CancellationTokenSource cancellation
    )
    {
        try
        {
            await deadlineTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
            Volatile.Write(ref _persistenceAnomaly, 1);
        }
        finally
        {
            lock (_cloudWalSealDeadlineGate)
            {
                if (ReferenceEquals(_cloudWalSealDeadlineCancellation, cancellation))
                {
                    _cloudWalSealDeadlineCancellation = null;
                }

                _cloudWalSealDeadlineTasks.Remove(deadlineTask);
            }

            cancellation.Dispose();
        }
    }

    async Task RunCloudWalSealDeadlineAsync(
        TimeSpan delay,
        CancellationTokenSource cancellation
    )
    {
        var retryDelay = InitialCloudWalSealRetryDelay;

        try
        {
            await Task.Delay(delay, _runtimeTimeProvider, cancellation.Token)
                .ConfigureAwait(false);

            while (true)
            {
                try
                {
                    _ = await SendAsync(
                        async state =>
                        {
                            if (state.IsShuttingDown)
                            {
                                return true;
                            }

                            if (_verificationBarrier is not null)
                            {
                                _cloudWalSealPending = true;
                                return true;
                            }

                            if (_diskStore is not null &&
                                _cloudWalSealController?.PendingWrites > 0)
                            {
                                await SealCloudAsyncWalAsync().ConfigureAwait(false);
                                await FlushCloudSegmentGapAsync(state).ConfigureAwait(false);
                                PublishSnapshot(state);
                            }

                            return true;
                        },
                        cancellation.Token).ConfigureAwait(false);
                    return;
                }
                catch (PantsException) when (
                    !cancellation.IsCancellationRequested &&
                    Volatile.Read(ref _disposed) == 0)
                {
                    await Task.Delay(
                            retryDelay,
                            _runtimeTimeProvider,
                            cancellation.Token)
                        .ConfigureAwait(false);
                    retryDelay = NextCloudWalSealRetryDelay(retryDelay);
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (PantsException)
        {
            // The locally durable WAL remains available for the next commit,
            // shutdown, or recovery retry.
        }
    }

    static void RecordCloudWalWrite(
        CloudWalSealController controller,
        CommitPayload payload
    )
    {
        if (payload.Operations.Count == 0)
        {
            return;
        }

        controller.RecordWrite(payload.IsSpilled
            ? checked((int)payload.Operations.Count + 2)
            : 1);
    }

    static bool IsRetryableCloudWalSealFailure(Exception exception) =>
        RuntimeExceptionMapper.ToPublicException(exception) is PantsIOException or
            PantsTimeoutException;

    static TimeSpan NextCloudWalSealRetryDelay(TimeSpan current) =>
        current >= MaximumCloudWalSealRetryDelay
            ? MaximumCloudWalSealRetryDelay
            : TimeSpan.FromTicks(Math.Min(
                current.Ticks * 2,
                MaximumCloudWalSealRetryDelay.Ticks));

    void CancelCloudWalSealDeadline()
    {
        lock (_cloudWalSealDeadlineGate)
        {
            _cloudWalSealDeadlineCancellation?.Cancel();
            _cloudWalSealDeadlineCancellation = null;
        }
    }

    Task[] CancelCloudWalSealDeadlinesForDisposal()
    {
        lock (_cloudWalSealDeadlineGate)
        {
            _cloudWalSealDeadlineCancellation?.Cancel();
            _cloudWalSealDeadlineCancellation = null;
            return [.. _cloudWalSealDeadlineTasks];
        }
    }

    async ValueTask PublishCloudWalBatchAsync(
        SealedWalSegment[] segments,
        CancellationToken cancellationToken
    )
    {
        if (segments.Length == 0)
        {
            return;
        }

        EnsureCloudWriteAuthorityValid();
        var persistence = _cloudPersistence ??
                          throw new PantsInternalException("Cloud WAL publication has no persistence backend.");
        var started = Stopwatch.GetTimestamp();

        foreach (var _ in segments)
        {
            _telemetry.RecordCloudAsyncWalUploadStarted();
        }


        try
        {
            _failpoints.Hit(Failpoint.BeforeCloudWalUpload);
            await persistence.PublishWalBatchAsync(segments, cancellationToken).ConfigureAwait(false);
            _failpoints.Hit(Failpoint.AfterCloudWalUpload);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            foreach (var _ in segments)
            {
                _telemetry.RecordCloudAsyncWalUploadFailed();
            }

            throw;
        }

        var elapsed = Stopwatch.GetElapsedTime(started);

        foreach (var segment in segments)
        {
            _telemetry.RecordCloudAsyncWalUploadCompleted(elapsed);
            EnsureCloudWriteAuthorityValid();
            AdvanceCloudDurableSequence(segment.MaximumSequence);

            if (_diskStore is not null)
            {
                if (_workersStarted)
                {
                    await _walRuntime.DeleteCloudDurableSegmentAsync(segment, cancellationToken)
                        .ConfigureAwait(false);
                }
                else
                {
                    _diskStore.DeleteCloudDurableWalSegment(segment);
                }
            }


            _telemetry.RecordCloudAsyncWalAcknowledged(segment.SegmentId);
            _cloudWalUploads.Complete(segment);
        }
    }

    void AdvanceCloudDurableSequence(ulong acknowledgedSequence)
    {
        var durable = Math.Max(Volatile.Read(ref _walCloudDurableSequence), acknowledgedSequence);

        if (_diskStore is { } store)
        {
            var boundary = store.CaptureWalSequenceBoundary();
            // Once the whole predecessor is confirmed, no record can occupy the reserved
            // holes below this actual open segment. Allocation/current sequence is not proof.
            if (durable >= boundary.PreviousLastSequence)
            {
                durable = Math.Max(durable, boundary.FirstSequence == 0 ? 0 : boundary.FirstSequence - 1);
            }
        }
        // Startup and the serialized cloud-publication lane are the only frontier writers.

        Volatile.Write(ref _walCloudDurableSequence, durable);
        _cloudDurabilityWaits.Notify();
    }

    async ValueTask DrainCloudWalBacklogAsync(CancellationToken cancellationToken)
    {
        EnsureCloudWriteAuthorityValid();

        if (_diskStore is null)
        {
            return;
        }


        ulong? throughSegmentId = null;

        while (true)
        {
            var backlog = _workersStarted
                ? await _walRuntime.GetCloudBacklogAsync(throughSegmentId, cancellationToken)
                    .ConfigureAwait(false)
                : _diskStore.GetSealedWalSegmentsForCloudPublication(throughSegmentId);
            throughSegmentId ??= backlog.ThroughSegmentId;
            var segments = backlog.Segments;

            if (segments.Count == 0)
            {
                return;
            }


            for (var start = 0; start < segments.Count;)
            {
                var writerEpoch = segments[start].WriterEpoch;
                var end = start + 1;

                while (end < segments.Count && segments[end].WriterEpoch == writerEpoch)
                {
                    end++;
                }


                var batch = segments.Skip(start).Take(end - start).ToArray();

                foreach (var segment in batch)
                {
                    _cloudWalUploads.Admit(segment);
                }


                EnsureCloudWriteAuthorityValid();
                await PublishCloudWalBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                start = end;
            }
        }
    }

    async ValueTask DrainCloudWalBacklogWithFailureTrackingAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            await DrainCloudWalBacklogAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _cloudDurabilityWaits.Notify(RuntimeExceptionMapper.ToPublicException(exception, cancellationToken));
            Volatile.Write(ref _persistenceAnomaly, 1);
            throw RuntimeExceptionMapper.ToPublicException(exception, cancellationToken);
        }
    }

    async ValueTask<bool> TryDrainCloudWalBacklogOnShutdownAsync(RuntimeState state)
    {
        try
        {
            await _cloudWorker.ExecuteAsync(DrainCloudWalBacklogWithFailureTrackingAsync)
                .ConfigureAwait(false);
            return true;
        }
        catch (PantsException)
        {
            // CloudAsync acknowledges at the local WAL boundary. A failed
            // shutdown upload must retain that WAL for startup recovery and must
            // not publish an SST checkpoint that depends on the unpublished WAL.
            MarkPersistenceAnomaly(state);
            return false;
        }
    }

    async ValueTask TryMirrorCloudStorageOnShutdownAsync(RuntimeState state)
    {
        try
        {
            await MirrorCloudStorageAsync().ConfigureAwait(false);
        }
        catch (PantsException)
        {
            // The local manifest and WAL remain authoritative enough for a
            // same-cache retry; remote recovery must ignore unpublished data.
            MarkPersistenceAnomaly(state);
        }
    }

    async ValueTask RotateLocalWalAtConfiguredThresholdAsync(
        RuntimeState state,
        LocalDiskStore diskStore
    )
    {
        if (_options.Storage is not PantsStorageConfiguration.Local ||
            (UsesBackgroundImmutableFlushes && state.ImmutableMemtableFlushes.Count != 0) ||
            diskStore.ActiveWalBytes < _options.WalBufferSizeBytes)
        {
            return;
        }

        _ = await _walRuntime.RotateLocalWalAsync().ConfigureAwait(false);
    }

    bool HasAuthoritativeLocalWalWrite(PantsDurability durability) =>
        _options.Storage is PantsStorageConfiguration.Local &&
        durability is PantsDurability.Sync or PantsDurability.Buffered;

    static void ValidateActiveFamily(RuntimeState state, ColumnFamilyIdentity identity)
    {
        if (!IsActiveFamily(state, identity))
        {
            throw PantsException.Create(
                PantsErrorCode.InvalidArgument,
                $"Column-family handle '{identity.Name}#{identity.Id}' is stale.");
        }
    }

    static bool IsActiveFamily(RuntimeState state, ColumnFamilyIdentity identity) =>
        state.ActiveFamilyVersions.TryGetValue(identity.Name, out var activeGeneration) &&
        activeGeneration == identity.Generation &&
        state.FamilyData.ContainsKey(identity);

    static ImmutableSortedDictionary<byte[], CellState> GetFamily(
        RuntimeState state,
        ColumnFamilyIdentity identity
    ) =>
        state.FamilyData.TryGetValue(identity, out var family)
            ? family
            : throw PantsException.Create(
                PantsErrorCode.InvalidArgument,
                $"Column family '{identity.Name}' is unavailable.");

    static bool IsInRange(byte[] key, byte[] start, byte[] end) =>
        ByteArrayComparer.Instance.Compare(key, start) >= 0 &&
        ByteArrayComparer.Instance.Compare(key, end) < 0;

    async ValueTask FlushAtConfiguredThresholdAsync(
        RuntimeState state,
        CommitPayload payload
    ) =>
        await FlushAtConfiguredThresholdAsync(state, GetOperationFamilies(payload))
            .ConfigureAwait(false);

    async ValueTask FlushAtConfiguredThresholdAsync(
        RuntimeState state,
        IReadOnlyList<ColumnFamilyIdentity> operationFamilies
    )
    {
        if (_diskStore is null)
        {
            return;
        }

        var combinedHybridMemtablePressure = _cloudPersistence is not null &&
                                             _hybridCache is not null &&
                                             state.ActiveMemtableBytes.Values.Sum() >=
                                             _hybridCache.CombinedMemtableFlushThresholdBytes;

        if (combinedHybridMemtablePressure ||
            operationFamilies.Any(family =>
                state.ActiveMemtableBytes.GetValueOrDefault(family) >=
                _options.MemtableFlushThresholdBytes))
        {
            if (UsesBackgroundImmutableFlushes)
            {
                foreach (var family in operationFamilies)
                {
                    if (state.ActiveMemtableBytes.GetValueOrDefault(family) >=
                        _options.MemtableFlushThresholdBytes)
                    {
                        await FreezeAndScheduleFlushAsync(
                                state,
                                family,
                                false)
                            .ConfigureAwait(false);
                    }
                }

                await FlushAtLocalWalByteGapAsync(state).ConfigureAwait(false);
                return;
            }

            var started = Stopwatch.GetTimestamp();
            await _flushRuntime.FlushAsync(state).ConfigureAwait(false);
            _telemetry.RecordFlush(Stopwatch.GetElapsedTime(started));
            await MirrorCloudStorageAsync().ConfigureAwait(false);
            state.UnflushedFamilies.Clear();
            ClearMemtableAccounting(state);
            _cloudMemtableSegments?.Reinitialize([], _diskStore.CurrentWalSegmentId);
            await RunBackgroundCompactionAsync(state).ConfigureAwait(false);
            return;
        }


        if (UsesBackgroundImmutableFlushes)
        {
            await FlushAtLocalWalByteGapAsync(state).ConfigureAwait(false);
        }
        else
        {
            await FlushCloudSegmentGapAsync(state).ConfigureAwait(false);
        }
    }

    async ValueTask FlushAtLocalWalByteGapAsync(RuntimeState state)
    {
        var diskStore = _diskStore;

        if (!UsesBackgroundImmutableFlushes || diskStore is null)
        {
            return;
        }


        var currentWalBytes = diskStore.WalBytesWrittenTotal;
        var gapLimit = _options.MemtableFlushThresholdBytes > long.MaxValue / 4
            ? long.MaxValue
            : _options.MemtableFlushThresholdBytes * 4;
        var eligible = state.ActiveMemtableBytes
            .Where(static pair => pair.Value > 0)
            .Select(pair => (
                Family: pair.Key,
                Gap: Math.Max(
                    0,
                    currentWalBytes - state.ActiveMemtableWalStartBytes.GetValueOrDefault(pair.Key))))
            .Where(pair => pair.Gap >= gapLimit)
            .OrderByDescending(static pair => pair.Gap)
            .ThenBy(static pair => pair.Family.Id)
            .ToArray();

        if (eligible.Length == 0)
        {
            return;
        }


        var blockingFamilyId = diskStore.GetOldestWalPrefixBlockingFamilyId();

        if (blockingFamilyId.HasValue)
        {
            var blockingFamily = state.ActiveMemtableBytes.Keys
                .Where(family => family.Id == blockingFamilyId.Value &&
                                 state.ActiveMemtableBytes.GetValueOrDefault(family) > 0)
                .Select(static family => (ColumnFamilyIdentity?)family)
                .FirstOrDefault();

            if (blockingFamily is { } identity)
            {
                _ = await FreezeAndScheduleFlushAsync(state, identity, false)
                    .ConfigureAwait(false);
            }


            return;
        }


        foreach (var candidate in eligible)
        {
            _ = await FreezeAndScheduleFlushAsync(state, candidate.Family, false)
                .ConfigureAwait(false);
        }
    }

    async ValueTask FlushAtWalRecordThresholdAsync(RuntimeState state)
    {
        if (!UsesBackgroundImmutableFlushes ||
            _options.FlushAfterWalRecords <= 0 ||
            _diskStore!.WalRecords < _options.FlushAfterWalRecords)
        {
            return;
        }

        _failpoints.Hit(Failpoint.BeforeWalRecordThresholdFlush);

        foreach (var family in state.ActiveMemtableBytes
                     .Where(static pair => pair.Value > 0)
                     .Select(static pair => pair.Key)
                     .ToArray())
        {
            _ = await FreezeAndScheduleFlushAsync(
                    state,
                    family,
                    false)
                .ConfigureAwait(false);
        }
    }

    async Task ScheduleRecoveredMemtableFlushesAsync()
    {
        try
        {
            _ = await SendAsync(
                async state =>
                {
                    if (state.IsShuttingDown)
                    {
                        _recoveredMemtableFlushPending = false;
                        return true;
                    }

                    if (_verificationBarrier is not null)
                    {
                        _recoveredMemtableFlushPending = true;
                        return true;
                    }

                    _recoveredMemtableFlushPending = false;
                    await FreezeRecoveredMemtablesAsync(state).ConfigureAwait(false);
                    return true;
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (PantsAbortedException)
        {
        }
        catch (Exception)
        {
            Volatile.Write(ref _persistenceAnomaly, 1);
        }
    }

    async ValueTask FreezeRecoveredMemtablesAsync(RuntimeState state)
    {
        foreach (var family in state.ActiveMemtableBytes
                     .Where(pair => pair.Value >= _options.MemtableFlushThresholdBytes)
                     .Select(static pair => pair.Key)
                     .ToArray())
        {
            _ = await FreezeAndScheduleFlushAsync(
                    state,
                    family,
                    false, MetadataOrigin.Recovery)
                .ConfigureAwait(false);
        }
    }

    async ValueTask FlushImmutableMemtableAsync(
        ColumnFamilyIdentity identity,
        CancellationToken cancellationToken
    )
    {
        var attempts = await SendAsync<IReadOnlyList<Task<Exception?>>>(
            async state =>
            {
                ThrowIfShuttingDown(state);
                ThrowIfVerificationInProgress();
                EnsureCloudWriteAuthorityValid();
                ValidateActiveFamily(state, identity);
                _ = await FreezeAndScheduleFlushAsync(state, identity).ConfigureAwait(false);
                await ScheduleNextImmutableFlushAttemptAsync(state, true)
                    .ConfigureAwait(false);
                return state.ImmutableMemtableFlushes.Values
                    .Where(flush => flush.Frozen.ColumnFamily == identity)
                    .Select(static flush => flush.AttemptTask)
                    .ToArray();
            },
            cancellationToken).ConfigureAwait(false);
        await ImmutableFlushPipeline.AwaitAttemptsAsync(attempts, cancellationToken)
            .ConfigureAwait(false);
    }

    async ValueTask WaitForColumnFamilyFlushAsync(
        ColumnFamilyIdentity identity,
        bool retryFailures,
        CancellationToken cancellationToken
    )
    {
        var attempts = await SendAsync<IReadOnlyList<Task<Exception?>>>(
            async state =>
            {
                ValidateActiveFamily(state, identity);
                var flushes = state.ImmutableMemtableFlushes.Values
                    .Where(flush => flush.Frozen.ColumnFamily == identity)
                    .ToArray();

                if (retryFailures)
                {
                    await ScheduleNextImmutableFlushAttemptAsync(state, true)
                        .ConfigureAwait(false);
                }


                return flushes.Select(static flush => flush.AttemptTask).ToArray();
            },
            cancellationToken).ConfigureAwait(false);
        await ImmutableFlushPipeline.AwaitAttemptsAsync(attempts, cancellationToken)
            .ConfigureAwait(false);
    }

    async ValueTask<ImmutableMemtableFlush?> FreezeAndScheduleFlushAsync(
        RuntimeState state,
        ColumnFamilyIdentity identity,
        bool rejectWhenQueueFull = true,
        MetadataOrigin? origin = null
    )
    {
        if (state.IsShuttingDown)
        {
            return null;
        }

        var diskStore = _diskStore ??
                        throw new PantsInternalException("An immutable flush requires local storage.");
        var sizeBytes = state.ActiveMemtableBytes.GetValueOrDefault(identity);

        if (sizeBytes == 0)
        {
            return null;
        }


        if (MemtableWritePressure.IsQueueFull(state, identity))
        {
            _telemetry.RecordWriteStallMemory();

            if (!rejectWhenQueueFull)
            {
                return null;
            }


            throw new PantsWriteStallException(
                $"The immutable memtable queue is full for column family '{identity.Name}'.");
        }

        var frozen = diskStore.FreezeMemtable(
            identity,
            sizeBytes,
            checked((ulong)state.Sequence), origin);

        if (frozen is null)
        {
            return null;
        }


        state.ActiveMemtableBytes[identity] = 0;
        state.ActiveMemtableWalStartBytes.Remove(identity);
        var flush = new ImmutableMemtableFlush(frozen);
        state.ImmutableMemtableFlushes.Add(frozen.Id, flush);
        _telemetry.RecordFlushEnqueued();
        state.SignalWritePressureChanged();
        _backgroundCompactionPending |= _backgroundCompactionEnabled;
        await ScheduleNextImmutableFlushAttemptAsync(state, false)
            .ConfigureAwait(false);
        PublishSnapshot(state);
        return flush;
    }

    async ValueTask ScheduleNextImmutableFlushAttemptAsync(
        RuntimeState state,
        bool retryFailure
    )
    {
        if (state.IsShuttingDown)
        {
            return;
        }

        await _immutableFlushPipeline
            .ScheduleNextAsync(state.ImmutableMemtableFlushes.Values, retryFailure)
            .ConfigureAwait(false);
    }

    async ValueTask<bool> CompleteImmutableFlushAttemptAsync(
        ImmutableMemtableFlush expected,
        FrozenFlushRuntimeResult? result,
        Exception? failure
    )
    {
        var shouldRetry = false;
        var shouldRunDeferredCompaction = await SendAsync(
            async state =>
            {
                if (!state.ImmutableMemtableFlushes.TryGetValue(
                        expected.Frozen.Id,
                        out var current) ||
                    !ReferenceEquals(current, expected))
                {
                    return false;
                }

                if (result is not null)
                {
                    current.PublicationPlan ??= result.PublicationPlan;
                    current.PersistenceAnomaly |= result.PersistenceAnomaly;

                    if (result.PublicationStartedTimestamp is { } started &&
                        result.PublicationCompletedTimestamp is { } completed &&
                        result.FlushId == current.Frozen.Id)
                    {
                        current.RecordPublicationAccepted(started);
                        state.MetadataAccounting.PublicationAttempt(current.Frozen.Origin, state.MetadataMedium,
                            _runtimeTimeProvider.GetElapsedTime(started), failure is not null);

                        if (completed < started)
                        {
                            state.MetadataAccounting.Invalidate();
                        }
                    }
                    else if (result.PublicationStartedTimestamp is not null)
                    {
                        state.MetadataAccounting.Invalidate();
                    }
                }

                if (failure is not null)
                {
                    if (failure is PantsNoSpaceException)
                    {
                        state.RecordNoSpaceEvent();
                        _telemetry.RecordWriteStallNoSpace();
                    }

                    _telemetry.RecordFlushFailure();
                    current.CompleteAttempt(failure);

                    if (failure is PantsCorruptionException)
                    {
                        MarkPersistenceAnomaly(state);
                    }


                    shouldRetry = failure is not PantsCorruptionException && !state.IsShuttingDown;
                    state.SignalWritePressureChanged();
                    PublishSnapshot(state);
                    return false;
                }

                if (current.PersistenceAnomaly)
                {
                    Volatile.Write(ref _persistenceAnomaly, 1);
                    MarkPersistenceAnomaly(state);
                }

                state.ImmutableMemtableFlushes.Remove(current.Frozen.Id);
                state.ReleaseFlushedGeneration(current.Frozen);

                if (current.GetPublicationElapsed(_runtimeTimeProvider) is { } publicationElapsed)
                {
                    _telemetry.RecordFlushPublication(publicationElapsed);

                    if (current.PublicationPlan is { Outputs.Count: 1 } plan &&
                        plan.Origin == current.Frozen.Origin &&
                        plan.Outputs[0].Metadata.Name == current.Frozen.SstName)
                    {
                        state.MetadataAccounting.FlushCommitted(current.Frozen.Origin, state.MetadataMedium,
                            checked((ulong)plan.Outputs[0].Metadata.SizeBytes), publicationElapsed);
                    }
                    else
                    {
                        state.MetadataAccounting.Invalidate();
                    }
                }
                else
                {
                    state.MetadataAccounting.Invalidate();
                }


                state.SignalWritePressureChanged();
                var identity = current.Frozen.ColumnFamily;

                if (!state.IsShuttingDown &&
                    state.ActiveMemtableBytes.GetValueOrDefault(identity) >=
                    _options.MemtableFlushThresholdBytes)
                {
                    _ = await FreezeAndScheduleFlushAsync(
                            state,
                            identity,
                            false)
                        .ConfigureAwait(false);
                }


                if (state.ActiveMemtableBytes.GetValueOrDefault(identity) == 0 &&
                    !state.ImmutableMemtableFlushes.Values.Any(flush =>
                        flush.Frozen.ColumnFamily == identity))
                {
                    state.UnflushedFamilies.Remove(identity);
                }

                PublishSnapshot(state);
                current.CompleteAttempt(null);

                if (!state.IsShuttingDown)
                {
                    await ScheduleNextImmutableFlushAttemptAsync(
                            state,
                            false)
                        .ConfigureAwait(false);
                }


                return !state.IsShuttingDown &&
                       state.ImmutableMemtableFlushes.Count == 0 &&
                       (_backgroundCompactionPending ||
                        _readAmplificationCompactionPending);
            },
            CancellationToken.None).ConfigureAwait(false);

        if (shouldRunDeferredCompaction)
        {
            ScheduleDeferredCompaction();
        }


        return shouldRetry;
    }

    async ValueTask RetryImmutableFlushAttemptAsync(
        ImmutableMemtableFlush expected,
        int failedAttempt
    )
    {
        _ = await SendAsync(
            async state =>
            {
                if (state.IsShuttingDown || _verificationBarrier is not null ||
                    !state.ImmutableMemtableFlushes.TryGetValue(
                        expected.Frozen.Id,
                        out var current) ||
                    !ReferenceEquals(current, expected) ||
                    current.Attempts != failedAttempt ||
                    !current.HasFailed ||
                    current.IsRunning)
                {
                    return true;
                }

                await _immutableFlushPipeline.ScheduleNextAsync(
                        [current],
                        true)
                    .ConfigureAwait(false);
                return true;
            },
            CancellationToken.None).ConfigureAwait(false);
    }

    async ValueTask DrainImmutableFlushesAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var attempts = await SendAsync<IReadOnlyList<Task<Exception?>>>(
                async state =>
                {
                    await ScheduleNextImmutableFlushAttemptAsync(state, true)
                        .ConfigureAwait(false);
                    var flushes = state.ImmutableMemtableFlushes.Values.ToArray();

                    return flushes.Select(static flush => flush.AttemptTask).ToArray();
                },
                cancellationToken).ConfigureAwait(false);

            if (attempts.Count == 0)
            {
                return;
            }


            await ImmutableFlushPipeline.AwaitAttemptsAsync(attempts, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    async ValueTask WaitForImmutableFlushWorkersAsync(CancellationToken cancellationToken)
    {
        var flushes = await SendAsync<IReadOnlyCollection<ImmutableMemtableFlush>>(
            state => ValueTask.FromResult<IReadOnlyCollection<ImmutableMemtableFlush>>(
                state.ImmutableMemtableFlushes.Values.ToArray()),
            cancellationToken).ConfigureAwait(false);
        await ImmutableFlushPipeline.AwaitWorkersAsync(flushes, cancellationToken)
            .ConfigureAwait(false);
    }

    async ValueTask FlushActiveAndImmutableMemtablesAsync(
        CancellationToken cancellationToken)
    {
        var attempts = await SendAsync<IReadOnlyList<Task<Exception?>>>(
            async state =>
            {
                ThrowIfShuttingDown(state);
                ThrowIfVerificationInProgress();
                EnsureCloudWriteAuthorityValid();

                foreach (var family in state.ActiveMemtableBytes
                             .Where(static pair => pair.Value > 0)
                             .Select(static pair => pair.Key)
                             .ToArray())
                {
                    _ = await FreezeAndScheduleFlushAsync(state, family).ConfigureAwait(false);
                }


                await ScheduleNextImmutableFlushAttemptAsync(state, true)
                    .ConfigureAwait(false);

                return state.ImmutableMemtableFlushes.Values
                    .Select(static flush => flush.AttemptTask)
                    .ToArray();
            },
            cancellationToken).ConfigureAwait(false);
        await ImmutableFlushPipeline.AwaitAttemptsAsync(attempts, cancellationToken)
            .ConfigureAwait(false);
    }

    async ValueTask FlushCloudSegmentGapAsync(RuntimeState state)
    {
        if (_diskStore is null || _cloudMemtableSegments is null)
        {
            return;
        }

        EnsureCloudWriteAuthorityValid();
        var flushed = false;

        while (true)
        {
            var candidate = _cloudMemtableSegments.SelectFlushCandidate(
                _diskStore.CurrentWalSegmentId,
                checked((ulong)_options.CloudWritePolicy.EventualFlushSegmentGap));

            if (!candidate.HasValue)
            {
                break;
            }


            var identity = candidate.Value;
            var started = Stopwatch.GetTimestamp();
            await _flushRuntime.FlushAsync(state, identity)
                .ConfigureAwait(false);
            _telemetry.RecordFlush(Stopwatch.GetElapsedTime(started));
            await MirrorCloudStorageAsync().ConfigureAwait(false);
            state.UnflushedFamilies.Remove(identity);
            ClearMemtableAccounting(state, identity);
            _cloudMemtableSegments.RecordFlush(identity);
            flushed = true;
        }


        if (flushed)
        {
            await RunBackgroundCompactionAsync(state).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Publishes the recovered layout once so a database reopened over the L0 ceiling starts
    ///     recovery compaction instead of staying write-stalled.
    /// </summary>
    async Task ScheduleStartupL0RecoveryAsync()
    {
        try
        {
            _ = await SendAsync(
                state =>
                {
                    PublishSnapshot(state);
                    return ValueTask.FromResult(true);
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (PantsAbortedException)
        {
        }
    }

    ValueTask<Task<CompactionResult>?> RunBackgroundCompactionAsync(RuntimeState state) =>
        ScheduleBackgroundCompactionAsync(state, false, false);

    ValueTask<Task<CompactionResult>?> RunReadAmplificationCompactionAsync(RuntimeState state) =>
        ScheduleBackgroundCompactionAsync(state, true, true);

    async ValueTask<Task<CompactionResult>?> ScheduleBackgroundCompactionAsync(
        RuntimeState state,
        bool force,
        bool readAmplification
    )
    {
        if (_diskStore is null ||
            (readAmplification && !_backgroundCompactionEnabled) ||
            (!readAmplification && !_backgroundCompactionEnabled &&
             !MemtableWritePressure.HasAnyCriticalL0Debt(_options, state)))
        {
            if (readAmplification)
            {
                _readAmplificationCompactionPending = false;
            }
            else
            {
                _backgroundCompactionPending = false;
            }

            return null;
        }

        if (state.IsShuttingDown)
        {
            return null;
        }

        if (_compactionRuntime.HasScheduledOperations)
        {
            if (readAmplification)
            {
                _readAmplificationCompactionPending = true;
            }
            else
            {
                _backgroundCompactionPending = true;
            }

            var completion = Volatile.Read(ref _backgroundCompactionCompletion);
            return completion is { IsCompleted: false } ? completion : null;
        }

        if (_verificationBarrier is not null)
        {
            if (readAmplification)
            {
                _readAmplificationCompactionPending = true;
            }
            else
            {
                _backgroundCompactionPending = true;
            }

            return null;
        }

        if (UsesBackgroundImmutableFlushes && state.ImmutableMemtableFlushes.Count != 0)
        {
            if (readAmplification)
            {
                _readAmplificationCompactionPending = true;
            }
            else
            {
                _backgroundCompactionPending = true;
            }

            return null;
        }

        if (readAmplification)
        {
            _readAmplificationCompactionPending = false;
            _backgroundCompactionPending = false;
            _telemetry.RecordReadAmplificationCompactionTrigger();
        }
        else
        {
            _backgroundCompactionPending = false;
        }

        EnsureCloudWriteAuthorityValid();

        if (!UsesBackgroundImmutableFlushes)
        {
            await _flushRuntime.FlushAsync(state).ConfigureAwait(false);
            await MirrorCloudStorageAsync().ConfigureAwait(false);
            state.UnflushedFamilies.Clear();
            ClearMemtableAccounting(state);
            _cloudMemtableSegments?.Reinitialize(
                [],
                _diskStore.CurrentWalSegmentId);
            PublishSnapshot(state);
        }


        var snapshot = _diskStore.CaptureCompactionWorkSnapshot(
            state,
            force,
            criticalL0Families: GetCriticalL0Families(state),
            lastScheduledColumnFamilyId: _lastScheduledCompactionColumnFamilyId);

        if (snapshot.Plans.Count == 0 && snapshot.ReclaimableFamilies.Count == 0)
        {
            return null;
        }


        var staging = await ReserveCompactionStagingAsync(_diskStore.GetCompactionRewriteInputNames(snapshot), CancellationToken.None)
            .ConfigureAwait(false);

        try
        {
            var preferredWorkBytes = GetPreferredCompactionWorkBytes(staging?.Staging);
            snapshot = _diskStore.CaptureCompactionWorkSnapshot(
                state,
                force,
                false,
                preferredWorkBytes,
                GetCriticalL0Families(state),
                _lastScheduledCompactionColumnFamilyId);
            RecordScheduledCompactionFamily(snapshot);
            var completion = await _compactionRuntime.ScheduleCompactAsync(
                    snapshot,
                    (excluded, token) => CaptureNextCompactionWorkSnapshotAsync(
                        force,
                        false,
                        preferredWorkBytes,
                        excluded,
                        token),
                    PublishCompactionOnActorAsync,
                    force,
                    _cloudCompactionOutputPublisher,
                    PrepareCompactionInputsAsync,
                    staging?.Staging)
                .ConfigureAwait(false);
            var observation = ObserveBackgroundCompactionAsync(completion, staging, !force);
            var observedCompletion = AwaitCompactionObservationAsync(completion, observation);
            Volatile.Write(ref _backgroundCompactionCompletion, observedCompletion);
            return observedCompletion;
        }
        catch
        {
            staging?.Dispose();
            throw;
        }
    }

    static async Task<CompactionResult> AwaitCompactionObservationAsync(
        Task<CompactionResult> completion,
        Task observation
    )
    {
        CompactionResult? result = null;
        Exception? failure = null;

        try
        {
            result = await completion.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }


        try
        {
            await observation.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            failure ??= exception;
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return result ?? throw new PantsInternalException(
            "Compaction observation completed without a compaction result.");
    }

    ValueTask<CompactionWorkSnapshot?> CaptureNextCompactionWorkSnapshotAsync(
        bool force,
        bool drainDebt,
        long? preferredWorkBytes,
        IReadOnlySet<uint> excludedFamilies,
        CancellationToken cancellationToken
    ) =>
        SendAsync(
            state =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (state.IsShuttingDown || _diskStore is null)
                {
                    return ValueTask.FromResult<CompactionWorkSnapshot?>(null);
                }


                var snapshot = _diskStore.CaptureCompactionWorkSnapshot(
                    state,
                    force,
                    drainDebt,
                    preferredWorkBytes,
                    GetCriticalL0Families(state),
                    _lastScheduledCompactionColumnFamilyId,
                    excludedFamilies);
                RecordScheduledCompactionFamily(snapshot);
                return ValueTask.FromResult<CompactionWorkSnapshot?>(snapshot);
            },
            cancellationToken,
            enforceRuntimeResponseTimeout: false,
            awaitAdmissionIndefinitely: true);

    HashSet<uint> GetCriticalL0Families(RuntimeState state) => state.ActiveMemtableBytes.Keys
        .Where(family => MemtableWritePressure.HasCriticalL0Debt(_options, state, family))
        .Select(static family => family.Id)
        .ToHashSet();

    void RecordScheduledCompactionFamily(CompactionWorkSnapshot snapshot)
    {
        if (snapshot.Plans.Count != 0)
        {
            _lastScheduledCompactionColumnFamilyId = snapshot.Plans[^1].ColumnFamilyId;
        }
    }

    ValueTask<CompactionPublicationResult> PublishCompactionOnActorAsync(
        Func<CompactionPublicationResult> publish,
        CancellationToken cancellationToken
    ) =>
        SendAsync(
            state =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (state.IsShuttingDown)
                {
                    throw new OperationCanceledException(cancellationToken);
                }


                var result = publish();

                if (result.Published)
                {
                    if (result.PersistenceAnomaly)
                    {
                        Volatile.Write(ref _persistenceAnomaly, 1);
                        MarkPersistenceAnomaly(state);
                    }

                    PublishSnapshot(state);
                }


                return ValueTask.FromResult(result);
            },
            CancellationToken.None,
            enforceRuntimeResponseTimeout: false,
            awaitAdmissionIndefinitely: true);

    async Task ObserveBackgroundCompactionAsync(
        Task<CompactionResult> completion,
        CompactionStagingLease? staging,
        bool retryStalePlan
    )
    {
        try
        {
            var result = await completion.ConfigureAwait(false);
            await _compactionRuntime.WaitForIdleAsync(CancellationToken.None).ConfigureAwait(false);
            var shouldRearm = await SendAsync(
                async state =>
                {
                    if (state.IsShuttingDown)
                    {
                        return false;
                    }

                    if (result.PersistenceAnomaly)
                    {
                        Volatile.Write(ref _persistenceAnomaly, 1);
                        MarkPersistenceAnomaly(state);
                    }

                    if (result.PublicationCount > 0 || _hybridCache is not null)
                    {
                        await MirrorCloudStorageAsync().ConfigureAwait(false);
                    }

                    if (result.PlanStale && retryStalePlan && _cloudCompactionOutputPublisher is null)
                    {
                        _backgroundCompactionPending = true;
                    }

                    if (GetCriticalL0Families(state).Count != 0)
                    {
                        _backgroundCompactionPending = true;
                    }

                    return _backgroundCompactionPending || _readAmplificationCompactionPending;
                },
                CancellationToken.None,
                enforceRuntimeResponseTimeout: false,
                awaitAdmissionIndefinitely: true).ConfigureAwait(false);

            if (shouldRearm)
            {
                await RearmDeferredCompactionAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (
            Volatile.Read(ref _shutdownRequested) || Volatile.Read(ref _disposed) != 0)
        {
        }
        catch (PantsAbortedException) when (
            Volatile.Read(ref _shutdownRequested) || Volatile.Read(ref _disposed) != 0)
        {
        }
        catch (PantsAbortedException)
        {
            Volatile.Write(ref _persistenceAnomaly, 1);
        }
        catch (Exception)
        {
            Volatile.Write(ref _persistenceAnomaly, 1);

            try
            {
                await SendAsync(
                    state =>
                    {
                        if (!state.IsShuttingDown)
                        {
                            MarkPersistenceAnomaly(state);
                        }

                        return ValueTask.FromResult(true);
                    },
                    CancellationToken.None,
                    enforceRuntimeResponseTimeout: false,
                    awaitAdmissionIndefinitely: true).ConfigureAwait(false);
            }
            catch (PantsAbortedException)
            {
            }
        }
        finally
        {
            staging?.Dispose();
        }
    }

    void ScheduleDeferredCompaction()
    {
        if (Interlocked.CompareExchange(ref _deferredCompactionScheduled, 1, 0) == 0)
        {
            var task = RunDeferredCompactionAsync();
            Volatile.Write(ref _deferredCompactionTask, task);
        }
    }

    async Task RunDeferredCompactionAsync()
    {
        try
        {
            _failpoints.Hit(Failpoint.BeforeCompactionAdmission);
            var completion = await SendAsync(
                async state =>
                {
                    if (state.IsShuttingDown ||
                        (!_backgroundCompactionPending &&
                         !_readAmplificationCompactionPending))
                    {
                        return null;
                    }

                    if (_verificationBarrier is not null)
                    {
                        return null;
                    }

                    Task<CompactionResult>? scheduled;

                    if (_readAmplificationCompactionPending)
                    {
                        scheduled = await RunReadAmplificationCompactionAsync(state)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        scheduled = await RunBackgroundCompactionAsync(state)
                            .ConfigureAwait(false);
                    }


                    PublishSnapshot(state);
                    return scheduled;
                },
                CancellationToken.None).ConfigureAwait(false);

            if (completion is not null)
            {
                await completion.ConfigureAwait(false);
            }


            await _compactionRuntime.WaitForIdleAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (PantsAbortedException)
        {
        }
        catch (OperationCanceledException) when (
            Volatile.Read(ref _shutdownRequested) || Volatile.Read(ref _disposed) != 0)
        {
        }
        catch (Exception)
        {
            Volatile.Write(ref _persistenceAnomaly, 1);
        }
        finally
        {
            try
            {
                _failpoints.Hit(Failpoint.BeforeDeferredCompactionSignalReset);
            }
            finally
            {
                Volatile.Write(ref _deferredCompactionScheduled, 0);
                await RearmDeferredCompactionAsync().ConfigureAwait(false);
            }
        }
    }

    async ValueTask RearmDeferredCompactionAsync()
    {
        try
        {
            var shouldSchedule = await SendAsync(
                state => ValueTask.FromResult(
                    !state.IsShuttingDown &&
                    _verificationBarrier is null &&
                    state.ImmutableMemtableFlushes.Count == 0 &&
                    (_backgroundCompactionPending ||
                     _readAmplificationCompactionPending)),
                CancellationToken.None).ConfigureAwait(false);

            if (shouldSchedule)
            {
                ScheduleDeferredCompaction();
            }
        }
        catch (PantsAbortedException)
        {
        }
    }

    void ScheduleCloudFlushRetry(ColumnFamilyIdentity identity) =>
        _cloudFlushRetries.Schedule(
            identity,
            cancellationToken => RetryCloudFlushAsync(identity, cancellationToken));

    async ValueTask RetryCloudFlushAsync(
        ColumnFamilyIdentity identity,
        CancellationToken cancellationToken
    )
    {
        _ = await SendAsync(
            async state =>
            {
                ThrowIfShuttingDown(state);

                if (_verificationBarrier is not null)
                {
                    throw new PantsTimeoutException(
                        "Cloud flush retry is deferred by online verification.");
                }


                if (!IsActiveFamily(state, identity) || _diskStore is null)
                {
                    return true;
                }

                EnsureCloudWriteAuthorityValid();
                await _flushRuntime.FlushAsync(state, identity, cancellationToken)
                    .ConfigureAwait(false);
                await MirrorCloudStorageAsync().ConfigureAwait(false);
                CompleteCloudFlush(state, identity);
                await RunBackgroundCompactionAsync(state).ConfigureAwait(false);
                PublishSnapshot(state);
                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    void CompleteCloudFlush(
        RuntimeState state,
        ColumnFamilyIdentity identity
    )
    {
        state.UnflushedFamilies.Remove(identity);
        ClearMemtableAccounting(state, identity);
        _cloudMemtableSegments?.RecordFlush(identity);
    }

    async ValueTask MirrorCloudStorageAsync(OperationDeadline deadline = default)
    {
        if (_cloudPersistence is null)
        {
            return;
        }

        ThrowIfVerificationInProgress();

        EnsureCloudWriteAuthorityValid();
        deadline = deadline.IsBounded ? deadline : OperationDeadline.Unbounded;

        try
        {
            await ExecuteCloudWithinDeadlineAsync(
                    deadline,
                    MirrorCloudStorageWithFailureTrackingAsync,
                    true)
                .ConfigureAwait(false);
        }
        catch (SstPublicationDeferredException)
        {
            _cloudMaintenanceScheduler.Signal();
            return;
        }


        ApplyPendingPersistenceAnomaly(_state);
    }

    ValueTask ExecuteCloudWithinDeadlineAsync(
        OperationDeadline deadline,
        Func<CancellationToken, ValueTask> operation,
        bool mutation
    ) => mutation
        ? deadline.RunMutationAsync(
            token => _cloudWorker.ExecuteAsync(operation, token),
            CancellationToken.None)
        : deadline.RunAsync(
            token => _cloudWorker.ExecuteAsync(operation, token),
            CancellationToken.None);

    async ValueTask MirrorCloudStorageCoreAsync(CancellationToken cancellationToken)
    {
        var persistence = _cloudPersistence;

        if (persistence is null)
        {
            return;
        }


        EnsureCloudWriteAuthorityValid();
        _telemetry.RecordCloudUploadPending();

        try
        {
            using var receipt = await persistence.MirrorMetadataAndSstsWithReceiptAsync(_state.MetadataAccounting.Identity, cancellationToken)
                .ConfigureAwait(false);
            receipt.InstallInto(_state.MetadataAccounting);
        }
        finally
        {
            _telemetry.RecordCloudUploadCompleted();
        }


        if (persistence.HasPersistenceAnomaly)
        {
            Volatile.Write(ref _persistenceAnomaly, 1);
        }

        // The published manifest may now cover more WAL; retire it in the background.
        _cloudWalRetirementScheduler?.Signal();
    }

    /// <summary>
    ///     One background WAL retirement turn. Yielding, a provider timeout or exhausted maintenance
    ///     memory only reschedule the turn; a real failure is a persistence anomaly, as for the
    ///     mirror, and retries after the backoff.
    /// </summary>
    async ValueTask<CloudWorkOutcome> RetireCoveredCloudWalAsync(CancellationToken cancellationToken)
    {
        var persistence = _cloudPersistence;

        if (persistence is null)
        {
            return CloudWorkOutcome.Completed;
        }


        WalRetirementResult result;

        try
        {
            result = await persistence.RetireCoveredWalAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            Volatile.Write(ref _persistenceAnomaly, 1);
            throw;
        }


        if (persistence.HasPersistenceAnomaly)
        {
            Volatile.Write(ref _persistenceAnomaly, 1);
        }

        return result.Outcome switch
        {
            WalRetirementOutcome.Yielded => CloudWorkOutcome.Continue,
            WalRetirementOutcome.Deferred => CloudWorkOutcome.RetryLater,
            _ => CloudWorkOutcome.Completed
        };
    }

    async ValueTask MirrorCloudStorageWithFailureTrackingAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            await MirrorCloudStorageCoreAsync(cancellationToken).ConfigureAwait(false);
            // Eviction depends only on each SST's own verified remote copy (checked per eviction),
            // never on unrelated residue such as a failed retired-WAL delete or an unparseable
            // garbage-collection key. Gating on the sticky anomaly flag turned that benign residue
            // into a permanent write outage once the cache filled.
            if (_hybridCache is not null && _diskStore is not null)
            {
                await _hybridCache.EvictIfNeededAsync(
                        _diskStore,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
        }
        catch (SstPublicationDeferredException)
        {
            throw;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            Volatile.Write(ref _persistenceAnomaly, 1);
            throw RuntimeExceptionMapper.ToPublicException(exception, cancellationToken);
        }
    }

    async ValueTask EnsureHybridSstsLocalAsync(
        IReadOnlyList<string> names,
        CancellationToken cancellationToken
    )
    {
        if (_hybridCache is null || _diskStore is null || _cloudPersistence is null)
        {
            return;
        }

        if (_verificationBarrier is not null &&
            names.Any(name => !_diskStore.IsSstLocal(name)))
        {
            throw new PantsBusyException(
                "Hybrid cache hydration is deferred by online verification.");
        }

        if (names.Any(name => !_diskStore.IsSstLocal(name)))
        {
            _failpoints.Hit(Failpoint.BeforeHybridSstHydration);
        }

        await _hybridCache.EnsureLocalSstsAsync(
                _diskStore,
                names,
                cancellationToken)
            .ConfigureAwait(false);
    }

    async ValueTask EnsureHybridSstsLocalForMaintenanceAsync(
        IReadOnlyList<string> names,
        CancellationToken cancellationToken
    )
    {
        if (_hybridCache is null || _diskStore is null || _cloudPersistence is null)
        {
            return;
        }

        if (_verificationBarrier is not null &&
            names.Any(name => !_diskStore.IsSstLocal(name)))
        {
            throw new PantsBusyException(
                "Hybrid cache hydration is deferred by online verification.");
        }

        if (names.Any(name => !_diskStore.IsSstLocal(name)))
        {
            _failpoints.Hit(Failpoint.BeforeHybridSstHydration);
        }

        // Cold inputs are merged through bounded ranged reads; hydrating them first would double
        // the local footprint of a compaction, so nothing is staged here.
        cancellationToken.ThrowIfCancellationRequested();
    }

    ValueTask<IDisposable?> ProtectCompactionInputsAsync(
        IReadOnlyList<string> names,
        CancellationToken cancellationToken
    ) =>
        _hybridCache is null
            ? ValueTask.FromResult<IDisposable?>(null)
            : ProtectAsync(_hybridCache, names, cancellationToken);

    async ValueTask<IDisposable?> PrepareCompactionInputsAsync(
        IReadOnlyList<string> names,
        CancellationToken cancellationToken
    )
    {
        var protection = await ProtectCompactionInputsAsync(names, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            await SendAsync(
                    async state =>
                    {
                        ThrowIfShuttingDown(state);
                        await EnsureHybridSstsLocalForMaintenanceAsync(names, cancellationToken)
                            .ConfigureAwait(false);
                        return true;
                    },
                    cancellationToken,
                    enforceRuntimeResponseTimeout: false,
                    awaitAdmissionIndefinitely: true)
                .ConfigureAwait(false);
            return protection;
        }
        catch
        {
            protection?.Dispose();
            throw;
        }
    }

    static async ValueTask<IDisposable?> ProtectAsync(
        HybridCacheManager hybridCache,
        IReadOnlyList<string> names,
        CancellationToken cancellationToken
    ) =>
        await hybridCache.ProtectSstsFromEvictionAsync(names, cancellationToken)
            .ConfigureAwait(false);

    void RecordLocalWalMemtableStarts(
        RuntimeState state,
        IEnumerable<ColumnFamilyIdentity> families,
        long walBytesAtStart
    )
    {
        if (!UsesBackgroundImmutableFlushes)
        {
            return;
        }

        foreach (var family in families.Distinct(ColumnFamilyIdentityComparer.Instance))
        {
            if (state.ActiveMemtableBytes.GetValueOrDefault(family) == 0 &&
                !state.ActiveMemtableWalStartBytes.ContainsKey(family))
            {
                state.ActiveMemtableWalStartBytes[family] = walBytesAtStart;
            }
        }
    }

    void TrackCloudMemtableWrites(IReadOnlyList<ColumnFamilyIdentity> families, ulong walSegmentId)
    {
        if (_cloudMemtableSegments is null)
        {
            return;
        }

        foreach (var family in families)
        {
            _cloudMemtableSegments.RecordWrite(family, walSegmentId);
        }
    }

    static long EstimateOperationBytes(TransactionIntentOperation operation) => checked(
        (long)operation.Key.Length +
        (operation.EndExclusive?.Length ?? 0) +
        (operation.Value?.Length ?? 0) +
        64);

    async ValueTask EnsureWriteAdmissionAsync(
        ColumnFamilyIdentity[] families,
        CancellationToken cancellationToken
    )
    {
        var stalled = await SendAsync(
            state =>
            {
                foreach (var family in families)
                {
                    ValidateActiveFamily(state, family);
                }

                return ValueTask.FromResult(GetWriteAdmissionStall(state, families));
            },
            cancellationToken).ConfigureAwait(false);

        if (stalled is null)
        {
            foreach (var family in families)
            {
                _writeStallHints.TryRemove(family, out _);
            }

            return;
        }


        ThrowWriteAdmissionStall(stalled.Value);
    }

    void ThrowIfCriticalL0WriteAdmissionStalled(
        RuntimeState state,
        IReadOnlyList<ColumnFamilyIdentity> families
    )
    {
        var stalled = GetWriteAdmissionStall(state, families);
        // Generic queue/memory pressure is admitted through the preflight path, which can
        // legitimately race an already-admitted commit. Recheck hard L0 and pending debt here:
        // both ceilings must be enforced before the commit reaches the WAL.
        if (stalled is { IsCompaction: true })
        {
            ThrowWriteAdmissionStall(stalled.Value);
        }
    }

    WriteAdmissionStall? GetWriteAdmissionStall(
        RuntimeState state,
        IReadOnlyList<ColumnFamilyIdentity> families
    )
    {
        if (families.Count != 0 && state.WriteAdmission?.HardPending == true)
        {
            return new WriteAdmissionStall(true,
                $"Pending compaction debt reached its configured hard limit ({state.WriteAdmission.PendingBytes} bytes).");
        }

        foreach (var family in families)
        {
            if (MemtableWritePressure.HasCriticalL0Debt(_options, state, family))
            {
                var usage = MemtableWritePressure.GetL0SlotUsage(state, family);
                var ceiling = MemtableWritePressure.GetL0HardCeiling(_options);
                return new WriteAdmissionStall(
                    true,
                    $"Writes are stalled for column family '{family.Name}' by critical L0 debt " +
                    $"({usage}/{ceiling} slots).");
            }
        }

        return MemtableWritePressure.IsStalled(_options, state, families)
            ? new WriteAdmissionStall(
                false,
                "Writes are stalled until the bounded immutable memtable pipeline makes progress.")
            : null;
    }

    void ThrowWriteAdmissionStall(WriteAdmissionStall stalled)
    {
        if (stalled.IsCompaction)
        {
            _telemetry.RecordWriteStallCompaction();
        }
        else
        {
            _telemetry.RecordWriteStallMemory();
        }

        throw new PantsWriteStallException(stalled.Message);
    }

    bool IsCommitWriteStalled(RuntimeState state, CommitPayload payload)
    {
        var families = GetCommitFamilies(payload);
        return IsCommitWriteStalled(state, families);
    }

    bool IsCommitWriteStalled(
        RuntimeState state,
        IReadOnlyList<ColumnFamilyIdentity> families
    ) =>
        families.Count != 0 &&
        (state.WriteAdmission?.HardPending == true || MemtableWritePressure.IsStalled(_options, state, families));

    readonly record struct WriteAdmissionStall(bool IsCompaction, string Message);

    static ColumnFamilyIdentity[] GetCommitFamilies(CommitPayload payload) => GetOperationFamilies(payload);

    static bool RequiresWriteAdmission(CommitPayload payload) => payload.Operations.Count != 0;

    static ColumnFamilyIdentity[] GetOperationFamilies(CommitPayload payload)
    {
        var families = new HashSet<ColumnFamilyIdentity>(ColumnFamilyIdentityComparer.Instance);
        payload.Operations.ForEach(operation => families.Add(operation.Family));
        return [.. families];
    }

    static Dictionary<ColumnFamilyIdentity, long> GetOperationBytesByFamily(
        CommitPayload payload)
    {
        var bytes = new Dictionary<ColumnFamilyIdentity, long>(
            ColumnFamilyIdentityComparer.Instance);
        payload.Operations.ForEach(operation =>
            bytes[operation.Family] = checked(
                bytes.GetValueOrDefault(operation.Family) + EstimateOperationBytes(operation)));
        return bytes;
    }

    void ClearMemtableAccounting(RuntimeState state)
    {
        foreach (var identity in state.ActiveMemtableBytes.Keys.ToArray())
        {
            if (_diskStore is not null)
            {
                state.ReleasePersistedFamily(identity);
            }

            state.ActiveMemtableBytes[identity] = 0;
            state.ActiveMemtableWalStartBytes.Remove(identity);
        }
    }

    void ClearMemtableAccounting(
        RuntimeState state,
        ColumnFamilyIdentity identity
    )
    {
        if (_diskStore is not null)
        {
            state.ReleasePersistedFamily(identity);
        }

        state.ActiveMemtableBytes[identity] = 0;
        state.ActiveMemtableWalStartBytes.Remove(identity);
    }

    static PantsStorageLayout EmptyStorageLayout(RuntimeState state) => new(
        state.Health,
        0,
        1,
        [],
        state.ActiveSnapshots
            .Select(snapshot => new PantsSnapshotPin(
                snapshot.SnapshotId,
                snapshot.BeginSequence,
                GetSnapshotAge(state.Clock.UtcNow, snapshot.StartedAtUtc),
                1))
            .ToArray(),
        0,
        [],
        []);

    static TimeSpan GetSnapshotAge(DateTimeOffset now, DateTimeOffset startedAtUtc) =>
        now <= startedAtUtc ? TimeSpan.Zero : now - startedAtUtc;

    bool HasLiveRuntimeMetrics() =>
        Volatile.Read(ref _persistenceAnomaly) == 0 &&
        (Volatile.Read(ref _activeCompactionRequests) != 0 ||
         _compactionRuntime.Outstanding != 0 ||
         _telemetry.PendingCloudUploads != 0 ||
         (_hybridCache?.PendingEvictions ?? 0) != 0);

    void PublishSnapshot(RuntimeState state)
    {
        var visibleFiles = VisibleFilesSnapshot();
        var wasStalled = MemtableWritePressure.IsStalled(_options, state) || state.WriteAdmission?.HardPending == true;
        state.SetPublishedL0FileCounts(visibleFiles);
        state.WriteAdmission?.Publish(_options, state, visibleFiles,
            state.WriteAdmission.TracksPending ? _diskStore?.GetSstReadView() : null);
        _l0AdmissionWatchlist = BuildL0AdmissionWatchlist(state);

        if (!_backgroundCompactionEnabled &&
            _diskStore is not null &&
            !state.IsShuttingDown &&
            MemtableWritePressure.HasAnyCriticalL0Debt(_options, state))
        {
            // With background compaction off nothing else drains L0, so a family that has used
            // every slot would stay write-stalled forever. Compact only while the debt is critical.
            _backgroundCompactionPending = true;
            ScheduleDeferredCompaction();
        }

        // Compaction publishing its outputs is what drains L0 debt, and nothing else touches write
        // pressure on that path. Without this signal a caller parked in WaitForWriteStallClearAsync
        // sleeps until its timeout even though the debt it was waiting on has already cleared.

        if (wasStalled && !MemtableWritePressure.IsStalled(_options, state) && state.WriteAdmission?.HardPending != true)
        {
            state.SignalWritePressureChanged();
        }

        lock (_directReadAdmissionGate)
        {
            Volatile.Write(
                ref _currentVersion,
                state.CreateVersion(visibleFiles, _diskStore?.GetSstReadView()));

            if (_diskStore?.SnapshotPinnedObsoleteFileCount > 0)
            {
                // A direct read can acquire only the newly-published version while this gate is
                // held. Existing readers are already registered in ActiveSnapshotCount, so the
                // store can now collect retired inputs only when no old version can reference them.
                if (state.ActiveSnapshotCount == 0)
                {
                    SchedulePublicationGarbageCollection();
                }
                else
                {
                    DeferObsoleteFileCollectionUntilSnapshotsRelease(state);
                }
            }
        }

        Volatile.Write(
            ref _publishedRuntimeMetrics,
            _runtimeMetricsSnapshotFactory.RefreshPublished(
                Volatile.Read(ref _publishedRuntimeMetrics),
                state,
                Volatile.Read(ref _walCloudDurableSequence)));
    }

    void SchedulePublicationGarbageCollection()
    {
        Interlocked.Increment(ref _publicationGarbageCollectionRequestVersion);
        QueuePublicationGarbageCollection();
    }

    void QueuePublicationGarbageCollection()
    {
        var claim = new object();

        if (Interlocked.CompareExchange(ref _publicationGarbageCollectionQueued, claim, null) is null)
        {
            _ = RunPublicationGarbageCollectionAsync(claim);
        }
    }

    async Task RunPublicationGarbageCollectionAsync(object claim)
    {
        try
        {
            await SendAsync(
                async state =>
                {
                    var requestVersion = Volatile.Read(ref _publicationGarbageCollectionRequestVersion);
                    var completed = false;

                    try
                    {
                        if (!state.IsShuttingDown)
                        {
                            await CollectObsoleteFilesAfterSnapshotReleaseAsync(state).ConfigureAwait(false);
                            _failpoints.Hit(Failpoint.AfterPublicationGarbageCollectionWork);

                            if (state.ActiveSnapshotCount == 0)
                            {
                                Volatile.Write(ref _snapshotReleaseCollectionRequired, 0);
                            }

                            completed = true;
                        }

                        return true;
                    }
                    finally
                    {
                        // Release before the owner accepts the next publication. A delayed
                        // response continuation may clear only this collection's claim.
                        Interlocked.CompareExchange(ref _publicationGarbageCollectionQueued, null, claim);

                        if (completed &&
                            Volatile.Read(ref _publicationGarbageCollectionRequestVersion) != requestVersion)
                        {
                            QueuePublicationGarbageCollection();
                        }
                    }
                },
                CancellationToken.None).ConfigureAwait(false);
            _failpoints.Hit(Failpoint.AfterPublicationGarbageCollectionResponse);
        }
        catch (PantsAbortedException)
        {
            // Shutdown owns the remaining retained files and worker lifetime.
        }
        catch (Exception)
        {
            // The owned maintenance command records its failure. It cannot replace the reply of
            // the transaction whose complete version has already been published.
            Volatile.Write(ref _persistenceAnomaly, 1);
        }
        finally
        {
            Interlocked.CompareExchange(ref _publicationGarbageCollectionQueued, null, claim);
        }
    }

    /// <summary>
    ///     Schedules a frozen memtable for publication. Live memtables transfer their pre-admitted
    ///     output claim to the flush; recovered memtables acquire a checked reservation here.
    /// </summary>
    async ValueTask<Task<FrozenFlushRuntimeResult>> ScheduleFrozenFlushWithReservationAsync(
        FrozenMemtableFlush frozen,
        FlushPublicationPlan? publicationPlan
    )
    {
        if (_hybridCache is null || _diskStore is null)
        {
            return await _flushRuntime
                .ScheduleFrozenFlushAsync(frozen, publicationPlan)
                .ConfigureAwait(false);
        }

        if (frozen.HasReservedFlushHeadroom || !_diskStore.RequiresFrozenFlushHeadroom(frozen.Id))
        {
            return await _flushRuntime
                .ScheduleFrozenFlushAsync(frozen, publicationPlan)
                .ConfigureAwait(false);
        }

        var reservation = await _hybridCache.ReserveFlushAsync(
                _diskStore,
                frozen.FlushOutputBoundBytes > 0
                    ? frozen.FlushOutputBoundBytes
                    : frozen.SizeBytes,
                CancellationToken.None)
            .ConfigureAwait(false);

        try
        {
            _diskStore.RetainFrozenFlushHeadroom(frozen, reservation);
        }
        catch
        {
            reservation.Dispose();
            throw;
        }


        return await _flushRuntime.ScheduleFrozenFlushAsync(frozen, publicationPlan)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Reserves the fixed local window a hybrid compaction stages its outputs through.
    /// </summary>
    /// <remarks>
    ///     Cold inputs are merged through ranged remote reads and each output is drained to cloud
    ///     storage before the next is staged, so neither the input size nor the output count adds to
    ///     local disk: the window is the compaction's whole footprint. It is taken before the inputs
    ///     are protected, so eviction can still drop cloud-durable local inputs to make room. Returns
    ///     <see langword="null" /> outside hybrid storage, where there is no local budget to honour,
    ///     and when there is nothing to compact.
    /// </remarks>
    async ValueTask<CompactionStagingLease?> ReserveCompactionStagingAsync(
        IReadOnlyCollection<string> inputs,
        CancellationToken cancellationToken
    )
    {
        if (_hybridCache is null ||
            _diskStore is null ||
            _cloudCompactionOutputPublisher is null ||
            inputs.Count == 0)
        {
            return null;
        }

        var windowBytes = _hybridCache.CompactionStagingWindowBytes;
        var reservation = await _hybridCache.ReserveCompactionStagingAsync(
                _diskStore,
                windowBytes,
                cancellationToken)
            .ConfigureAwait(false);
        var sstDirectory = Path.Combine(_diskStore.RootPath, "sst");
        return new CompactionStagingLease(
            reservation,
            new CompactionOutputStaging(windowBytes, _cloudCompactionOutputPublisher),
            () => CompactionRepairScratch.IsCleanupVerified(sstDirectory));
    }

    long GetPreferredCompactionWorkBytes(CompactionOutputStaging? staging)
    {
        var partitionTarget = Math.Min(
            _options.TargetSstSizeBytes,
            Math.Max(1, _compactionMemory.Budget.Limit / 2));

        if (_compactionMemory.OutputPartitionTargetBytes is { } publicationTarget)
        {
            partitionTarget = Math.Min(partitionTarget, publicationTarget);
        }


        if (staging is not null)
        {
            partitionTarget = Math.Min(partitionTarget, staging.PartitionTargetBytes);
        }

        return partitionTarget > long.MaxValue / 4
            ? long.MaxValue
            : partitionTarget * 4;
    }

    /// <summary>
    ///     Families whose published level-0 count alone could combine with a full immutable-flush
    ///     queue to reach the ceiling. Deliberately conservative — it may name a family that turns
    ///     out to be admissible, and the coordinator corrects that, but it never misses one.
    /// </summary>
    ImmutableHashSet<uint> BuildL0AdmissionWatchlist(RuntimeState state)
    {
        var threshold = MemtableWritePressure.GetL0HardCeiling(_options) -
            MemtableWritePressure.MaximumImmutableMemtablesPerColumnFamily;
        var watchlist = ImmutableHashSet.CreateBuilder<uint>();

        foreach (var (columnFamilyId, count) in state.PublishedL0FileCounts)
        {
            if (count >= threshold)
            {
                watchlist.Add(columnFamilyId);
            }
        }


        return watchlist.ToImmutable();
    }

    IReadOnlyDictionary<uint, ImmutableArray<FileMeta>> VisibleFilesSnapshot() =>
        _diskStore?.GetVisibleFilesSnapshot() ?? ImmutableDictionary<uint, ImmutableArray<FileMeta>>.Empty;

    void EnsureCloudLeaseValid() => _cloudLease?.EnsureValid();

    public void EnsureReadAuthority()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new PantsFencedException("The transaction outlived its runtime.");
        }

        // A local snapshot owns its retained files even after a writer fence. Cloud pins protect
        // only this lease holder: a successor may reclaim remote SSTs, so every read requires
        // current cloud authority, including cache hits and reads served from transaction intents.
        if (_cloudMode && _cloudLease is null && _diskStore is { IsLeaseHealthy: false })
        {
            throw new PantsFencedException("The simulated cloud read lease is no longer valid.");
        }

        _cloudPersistence?.EnsureReadAuthority();
    }

    void EnsureCloudWriteAuthorityValid() => EnsureCloudWriteAuthorityValid(true);

    void EnsureCloudWriteAuthorityValid(bool requireWalWriter)
    {
        EnsureCloudLeaseValid();

        if (requireWalWriter)
        {
            _diskStore?.EnsureWalEncodingHealthy();
        }

        ThrowIfCommitApplicationFailed();
        _diskStore?.EnsureLocalDdlAuthorityValid();
        _cloudDdlCoordinator?.EnsureAuthorityResolved();
    }

    public PantsRecoveryFailedException? WalEncodingFailure => _diskStore?.WalEncodingFailure;

    async ValueTask ValidateCloudWalAppendAuthorityAsync(CancellationToken cancellationToken)
    {
        EnsureCloudWriteAuthorityValid();

        if (_cloudLease is not null)
        {
            await _cloudLease.ValidateRemoteAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    void ThrowIfCommitApplicationFailed()
    {
        if (Volatile.Read(ref _commitApplyFailure) is { } failure)
        {
            throw new PantsFencedException(
                "The writer is fenced until the database is reopened to reconcile an accepted " +
                "commit that could not be applied.",
                failure);
        }
    }

    static void MarkPersistenceAnomaly(RuntimeState state)
    {
        if (state.Health == PantsEngineHealth.Healthy)
        {
            state.Health = PantsEngineHealth.Degraded;
        }
    }

    void ApplyPendingPersistenceAnomaly(RuntimeState state)
    {
        if (_cloudPersistence?.HasPersistenceAnomaly == true)
        {
            Volatile.Write(ref _persistenceAnomaly, 1);
        }

        if (Volatile.Read(ref _persistenceAnomaly) != 0)
        {
            MarkPersistenceAnomaly(state);
        }
    }

    static void ThrowIfShuttingDown(RuntimeState state)
    {
        if (state.IsShuttingDown)
        {
            throw new PantsBusyException("The runtime is shutting down.");
        }
    }

    void ThrowIfVerificationInProgress()
    {
        if (_verificationBarrier is not null)
        {
            throw new PantsBusyException(
                "The storage layout is pinned by online verification.");
        }
    }

    async ValueTask CollectObsoleteFilesAfterSnapshotReleaseAsync(RuntimeState state)
    {
        if (_diskStore is null || Volatile.Read(ref _commitApplyFailure) is not null)
        {
            // Reopen must reconcile the complete accepted WAL before reclaiming any source.
            return;
        }

        DeferObsoleteFileCollectionUntilSnapshotsRelease(state);

        if (_verificationBarrier is not null)
        {
            _garbageCollectionPending = true;
            return;
        }

        var storageChanged = false;

        try
        {
            await _garbageCollectionWorker
                .ExecuteAsync(() => storageChanged = _diskStore.CollectObsoleteFiles(state))
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RecordPostDurabilityFailure(state, exception);
            PublishSnapshot(state);
            throw;
        }

        if (_cloudPersistence is not null &&
            (storageChanged || _cloudPersistence.HasPersistenceAnomaly))
        {
            await MirrorCloudStorageAsync().ConfigureAwait(false);
        }
    }

    void DeferObsoleteFileCollectionUntilSnapshotsRelease(RuntimeState state)
    {
        if (state.ActiveSnapshotCount != 0)
        {
            Volatile.Write(ref _snapshotReleaseCollectionRequired, 1);
        }
    }

    async ValueTask ReleaseVerificationBarrierAsync(OnlineVerificationBarrier barrier)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            var maintenance = await SendAsync(
                _ =>
                {
                    if (_verificationBarrier?.Token != barrier.Token)
                    {
                        return ValueTask.FromResult<OnlineVerificationMaintenance?>(null);
                    }

                    _verificationBarrier = null;
                    var completion = new TaskCompletionSource(
                        TaskCreationOptions.RunContinuationsAsynchronously);
                    _verificationMaintenanceCompletion = completion;
                    var pending = new OnlineVerificationMaintenance(
                        _garbageCollectionPending,
                        _recoveredMemtableFlushPending,
                        _cloudWalSealPending,
                        completion);
                    _garbageCollectionPending = false;
                    _recoveredMemtableFlushPending = false;
                    _cloudWalSealPending = false;
                    return ValueTask.FromResult<OnlineVerificationMaintenance?>(pending);
                },
                CancellationToken.None).ConfigureAwait(false);

            if (maintenance is { } pending)
            {
                _ = RunDeferredVerificationMaintenanceAsync(pending);
                barrier.Release();
            }
        }
        catch (PantsAbortedException)
        {
            // Disposal owns the remaining lease and filesystem lifetime.
        }
    }

    async Task RunDeferredVerificationMaintenanceAsync(
        OnlineVerificationMaintenance maintenance)
    {
        try
        {
            var schedule = await SendAsync(
                async state =>
                {
                    try
                    {
                        if (state.IsShuttingDown)
                        {
                            return (Compaction: false, CloudWalSeal: false);
                        }

                        if (maintenance.CollectGarbage)
                        {
                            try
                            {
                                await CollectObsoleteFilesAfterSnapshotReleaseAsync(state)
                                    .ConfigureAwait(false);
                            }
                            catch (Exception)
                            {
                                Volatile.Write(ref _persistenceAnomaly, 1);
                                MarkPersistenceAnomaly(state);
                            }
                        }

                        if (maintenance.FlushRecoveredMemtables)
                        {
                            try
                            {
                                await FreezeRecoveredMemtablesAsync(state).ConfigureAwait(false);
                            }
                            catch (Exception)
                            {
                                Volatile.Write(ref _persistenceAnomaly, 1);
                                MarkPersistenceAnomaly(state);
                            }
                        }

                        try
                        {
                            await ScheduleNextImmutableFlushAttemptAsync(
                                    state,
                                    true)
                                .ConfigureAwait(false);
                        }
                        catch (Exception)
                        {
                            Volatile.Write(ref _persistenceAnomaly, 1);
                            MarkPersistenceAnomaly(state);
                        }

                        return (
                            Compaction: state.ImmutableMemtableFlushes.Count == 0 &&
                                        (_backgroundCompactionPending ||
                                         _readAmplificationCompactionPending),
                            CloudWalSeal: maintenance.ScheduleCloudWalSeal);
                    }
                    finally
                    {
                        CompleteVerificationMaintenance(maintenance.Completion);
                    }
                },
                CancellationToken.None).ConfigureAwait(false);

            if (schedule.CloudWalSeal)
            {
                ScheduleCloudWalSealDeadline();
            }


            if (schedule.Compaction)
            {
                ScheduleDeferredCompaction();
            }
        }
        catch (PantsAbortedException)
        {
        }
        catch (Exception)
        {
            Volatile.Write(ref _persistenceAnomaly, 1);
        }
    }

    void CompleteVerificationMaintenance(TaskCompletionSource completion)
    {
        if (ReferenceEquals(_verificationMaintenanceCompletion, completion))
        {
            _verificationMaintenanceCompletion = null;
        }

        completion.TrySetResult();
    }

    sealed record ScheduledCompaction(Task<CompactionResult> Completion);
}
