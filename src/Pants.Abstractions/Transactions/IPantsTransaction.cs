namespace Cntryl.Pants.Transactions;

/// <summary>
///     A transaction over a fixed database snapshot. Dispose the transaction after commit or
///     rollback; disposing an active transaction rolls it back and releases its snapshot and spill
///     resources. An undisposed transaction continues to pin its snapshot, can retain obsolete
///     storage, and blocks database shutdown.
/// </summary>
public interface IPantsTransaction : IAsyncDisposable
{
    IPantsColumnFamily ColumnFamily { get; }

    PantsTransactionMode Mode { get; }

    PantsConflictPolicy ConflictPolicy { get; }

    /// <summary>
    ///     Selects write-set conflict handling. This does not turn ordinary reads or scans into assertions.
    /// </summary>
    void SetConflictPolicy(PantsConflictPolicy conflictPolicy);

    void Put(
        ReadOnlyMemory<byte> key,
        ReadOnlyMemory<byte> value,
        TimeSpan? timeToLive = null
    );

    void Insert(
        ReadOnlyMemory<byte> key,
        ReadOnlyMemory<byte> value,
        TimeSpan? timeToLive = null
    );

    void Delete(ReadOnlyMemory<byte> key);

    void DeleteRange(
        ReadOnlyMemory<byte> startInclusive,
        ReadOnlyMemory<byte> endExclusive
    );

    /// <summary>
    ///     Requires the key to match <paramref name="expectedValue" /> at the transaction snapshot and
    ///     remain unchanged through commit. A null value asserts that the key is absent.
    /// </summary>
    /// <remarks>
    ///     Assertion key and value bytes use the transaction memory pool and are not spilled to disk.
    ///     Pants may spill staged write intents to make room, but an assertion that still cannot fit
    ///     throws <see cref="PantsResourceLimitException" /> and is not added to the transaction.
    ///     Previously staged writes remain available to commit.
    /// </remarks>
    /// <exception cref="PantsResourceLimitException">
    ///     The assertion cannot be admitted after staged write intents are spilled.
    /// </exception>
    void AssertValue(
        ReadOnlyMemory<byte> key,
        ReadOnlyMemory<byte>? expectedValue
    );

    ValueTask<ReadOnlyMemory<byte>?> GetAsync(
        ReadOnlyMemory<byte> key,
        CancellationToken cancellationToken = default
    );

    ValueTask<PantsPointReadResult> GetWithDiagnosticsAsync(
        ReadOnlyMemory<byte> key,
        CancellationToken cancellationToken = default
    );

    ValueTask<IPantsScan> ScanAsync(
        PantsScanQuery query,
        CancellationToken cancellationToken = default
    );

    /// <summary>Commits the transaction with the requested durability.</summary>
    /// <remarks>
    ///     Write-bearing commits may report <see cref="PantsCommitOutcomeUnknownException"/> after
    ///     admission when cancellation or a response timeout prevents the caller from observing
    ///     the final outcome. Reconcile the database before retrying that mutation.
    ///     Empty and assertion-only commits use ordinary timeout or cancellation exceptions because
    ///     they cannot persist a value or deletion.
    /// </remarks>
    ValueTask CommitAsync(
        PantsWriteOptions options,
        CancellationToken cancellationToken = default
    );

    /// <summary>Commits and returns the sequence associated with this transaction's completion.</summary>
    /// <remarks>
    ///     Writes return their assigned commit sequence. Read-only and pure empty transactions
    ///     return their start sequence; assertion-only transactions return the validated server
    ///     cut without allocating a sequence. A cloud-async result can be passed to
    ///     <see cref="IPantsCloudDatabase.WaitForDurableAsync"/> for explicit remote confirmation.
    ///     An unknown outcome does not return a sequence and requires reconciliation before retry.
    /// </remarks>
    ValueTask<ulong> CommitWithSequenceAsync(
        PantsWriteOptions options,
        CancellationToken cancellationToken = default
    );

    ValueTask RollbackAsync(CancellationToken cancellationToken = default);
}
