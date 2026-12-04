# Midge-to-Pants gap analysis

## Current refresh — 2026-12-04

- **Pants revision:** `8fcb4acae8d6d655fed351f0d221d80733b08e7b`
- **Latest Midge update:** `v0.8.0`, `e6c374e0ba4295a7b3a16058f7977d6518ebb30a`
- **Midge baseline:** 0.5.2 / FORMAT 9, `c684310d9d8ce8ecd1151c47151d4bea98b348cf`
- **LSM spec:** `2376ba9ddc7a9dc55d5988babc3847089ea8d3e1`
- **Current assessment:** Pants is behaviorally close to Midge for the
  correctness and local-compatibility contracts that have been reviewed, but
  full parity is not established. The largest remaining risks are unreviewed
  Midge cases, incomplete native-provider and platform qualification,
  unmeasured cross-engine performance, and a few caller-visible API differences.

This refresh supersedes stale test counts and old CLI claims in the sections
below. It is an audit conclusion, not a released compatibility certificate.

### Headline by domain

| Domain | Current conclusion | Primary residual gap |
| --- | --- | --- |
| Persisted format and local interop | Strongest area. FORMAT 9/SST V5, WAL, manifest, SST, codec, TTL, sequence and unsigned-cut paths have focused cross-engine and fixture evidence. | No exhaustive power-loss, publication-cut or overlapping-writer matrix. |
| Transactions and runtime | Sequence allocation, snapshot/own-write visibility, LWW/conflict policies, assertions, TTL and grouped commit ownership have substantial executable evidence. | Queue saturation and admitted no-write timeout classification still differ; lifecycle cleanup is an explicit `.NET` contract. |
| Storage and recovery | Recovery, manifest authority, WAL replay, SST admission, compaction repair, retained resources and local crash boundaries are extensively reviewed. | Multi-level cardinality, deep-trie, spill/corruption, symlink and all completion reorderings are not fully closed. |
| Cloud authority and leases | Lease epoch, metadata authority, catalog retirement, conditional mutation, cloud read fencing and DDL ambiguity have strong local/simulated coverage. | Native AWS/Azure/GCS/OCI schedules, live ambiguity, deletion and takeover campaigns remain open. |
| Cloud throughput | Orphan-SST collection is bounded and resumable; several provider controls and lease safeguards are integrated. | WAL upload is serial, not configurable for bounded concurrency/memory, and provider retry/checksum controls differ. |
| Public product/API | Rich typed diagnostics, async/cancellation, DI, verification, backup and cloud preflight are meaningful Pants advantages. | Pants does not currently ship the Midge verification CLI; it has intentionally different lifecycle and backpressure contracts. |
| Performance | A current-Midge point-read fixture and a Pants allocation before/after diagnostic exist. | No matched, repeated, idle-host cross-engine latency/throughput baseline establishes parity or superiority. |
| Evidence quality | Broad local suites and FORMAT 9 cross-engine handoffs exist. | The historical per-test inventory is stale, and current Midge discovery is separate from executed Pants behavior evidence. |

### Confirmed implementation and contract gaps

1. **Cloud WAL publication is serial and unconfigurable.**
   Pants awaits each provider upload and exact-byte readback before advancing.
   Midge exposes bounded WAL upload concurrency and a memory budget. This is a
   probable throughput/configuration gap, not yet a measured end-to-end loss.

2. **Queue saturation does not match Midge's immediate stall contract.**
   Pants waits for runtime queue capacity until timeout/cancellation, while
   Midge can return `WriteStall` immediately. Applications that retry or alert
   on `WriteStall` versus `Timeout` need an explicit contract decision.

3. **Admitted no-write commit timeout classification is conservative.**
   Pants may return `PantsCommitOutcomeUnknownException` for empty or
   assertion-only admitted commits that time out or are canceled. Midge can
   distinguish an unchanged persisted state from a write-bearing unknown outcome.

4. **Undisposed transactions and scans remain caller-managed.**
   `.NET` disposal preserves explicit resource ownership and is idiomatic for
   `await using`, but it differs from Midge's drop-time snapshot and runtime
   reaper semantics. Omitted disposal can pin storage and block shutdown.

5. **Inherited cloud SSTs are conservatively retained.**
   Pants does not reclaim predecessor SST identities until reader-liveness
   evidence is sufficient. This avoids unsafe reclamation but may increase cloud
   storage cost relative to Midge.

6. **Provider tuning and receipt policy differ.**
   Midge exposes retry count/base delay and randomized exponential backoff.
   Pants uses fixed/deterministic retry behavior in the reviewed paths. Pants
   verifies uploaded bytes through readback rather than trusting provider
   checksum receipts. OCI session-token configuration is also less complete.

7. **The verification product surface has moved to the library.**
   The current worktree does not ship `Pants.Cli`; verification is exposed
   through typed public outcomes and `VerifyPathAsync`/storage APIs. A stable
   CLI or JSON serialization is needed if operator and process-level parity
   is an explicit goal. The older Pants CLI and binary-parity mappings in this
   repository are historical and must not be counted as current coverage.

### Evidence gaps, ordered by risk

| Priority | Gap | Required closure evidence |
| --- | --- | --- |
| P0 | Refresh the behavioral baseline | Re-resolve the 4,689-case Midge discovery set against current source and current Pants assertions; close or triage Rust-only, tooling-only and implementation-only cases. |
| P0 | Complete cloud correctness qualification | Alternating writers, ambiguous provider effects, overlapping takeover, deletion, cache-loss, multi-region and native provider schedules for S3, Azure, GCS and OCI. |
| P0 | Complete crash/power-loss qualification | Independent-process device-power and publication-cut campaigns across local and cloud modes; every completion/rejection ordering, not only named failpoints. |
| P0 | Preserve authority under every read/GC schedule | Native successor reclamation with concurrent cached, range, in-flight and retained reads; exhaustively qualify liveness before relaxing inherited-SST retention. |
| P1 | Establish comparative performance | Matched current Midge/Pants revisions, datasets, storage, durability, concurrency, cache state and measurement windows; repeated idle-host runs and direct ratios. |
| P1 | Implement or decide queue/no-write contracts | Settle `WriteStall` versus timeout and empty/assertion-only commit receipts, then add focused RED/green behavior tests. |
| P1 | Validate platform parity | macOS arm64 is not enough. Run the correctness suite and native interop matrix on supported Linux and Windows configurations. |
| P1 | Complete storage/read-work parity | Close multi-level cardinality, deep-trie/entry-admission, symlink, cache-identity, split-transaction and unreviewed compaction-stream cases. |
| P1 | Measure and tune cloud WAL publication | Use matched provider workloads, then decide bounded worker count, memory budget and backpressure behavior. |
| P2 | Decide verification operator surface | Add or retain a CLI/JSON process surface only if it is a product requirement; otherwise document the public library contract clearly. |
| P2 | Optimize provider configuration | Add configurable retry/backoff and supported checksum receipts only with typed provider guarantees and uncertainty handling. |
| P2 | Close OCI/credential edge gaps | Confirm a real OCI static-session use case before changing the credential API. |

### Pants advantages to preserve

- Typed and internally consistent cloud failure taxonomy and preflight reporting.
- Active lease watchdog, explicit lease-derived timing and cloud read fencing.
- Strong resource-owned runtime and accounting ledgers.
- Shared, bounded read resources and point-read allocation improvements.
- Snapshot, TTL, family, WAL, SST and cloud recovery design aligned to FORMAT 9.
- Public async/cancellation APIs, DI options, metrics, verification outcomes and
  backup/restore surfaces that go beyond Midge's Rust-facing API.
- Byte-level verification of uploaded local WAL/SST data through readback.

### Recommended execution sequence

1. **Reestablish the behavioral baseline at current source/heads.**
   Reconcile Midge discovery and the old per-test JSON before using test-name
   counts or aggregate suite totals as a parity measure.
2. **Close P0 cloud and crash authority work.**
   This is the highest data-loss and fencing risk. Keep implementation
   changes behind focused failpoint/process regressions.
3. **Settle caller-visible API contracts.**
   Decide queue saturation and no-write commit timeout semantics before
   implementing, because both change retry and reconciliation behavior.
4. **Build matched performance qualification.**
   Do not optimize against historical pins or mismatched benchmark names.
   Establish baseline, regressions and ratios for named storage/durability/
   concurrency workloads.
5. **Finish provider/platform and CLI/product gaps.**
   Add cloud concurrency/retry controls and a verification front end only
   after the correctness and performance gates identify a concrete need.

The 2026-11-04 local correctness and behavior checkpoints remain useful, but
their scope is explicitly bounded to named macOS arm64, local/simulated/cloud
and Sqrzl qualifications. They do not close the P0/P1 gaps above.

- **Reviewed:** 2026-11-11
- **Midge reference:** `main`, Midge 0.5.2, `c684310d9d8ce8ecd1151c47151d4bea98b348cf`
- **Pants reference:** `55e89edf11f9bb95a608363537f63631008dc241` plus current .NET 11 and cloud orphan-GC worktree changes
- **Format reference:** LSM spec FORMAT 9, `2376ba9ddc7a9dc55d5988babc3847089ea8d3e1`

The current Pants worktree contains the requested .NET 11 and
`runtime-async=on` changes plus the cloud orphan-GC follow-up described below.
The domain-source comparison is against the Pants HEAD shown above; the .NET
upgrade diff did not modify storage or transaction implementations.

This is a source-and-document comparison across storage/recovery,
transactions/runtime, cloud/providers/leases, public operations, and
qualification. The original comparison was read-only. A follow-up
implementation for the top-ranked cloud orphan-collection gap is now present in
the worktree and described below. This report is not a claim that every
interleaving has been proved or that the change passed hosted qualification.

## Result

Pants has strong current behavioral alignment with Midge for the core database
contracts. The targeted review found no confirmed FORMAT 9, WAL recovery,
manifest authority, SST encoding, transaction isolation, or TTL correctness
regression. The previously confirmed cloud orphan-collection progress gap is
addressed in the current worktree. Remaining differences include cloud upload
throughput, bounded-queue/backpressure behavior, timeout classification for
no-write commits, and transaction cleanup when callers omit disposal.

Complete behavioral and performance parity remains unestablished. Existing
qualification is deliberately bounded to named workloads, local platforms, and
provider schedules.

## Capability and behavior map

| Area | Current assessment |
| --- | --- |
| Persisted format and recovery | Current FORMAT 9 / SST V5 target and WAL/catalog authority rules align in the reviewed paths. Existing producer/consumer qualification is bounded; see open evidence below. |
| Transactions, snapshots, scans, TTL | Sequence allocation, snapshot plus own-write reads, last-write-wins defaults, write-set conflict checks, assertions, binary scan bounds, and TTL snapshot/commit-time handling align in reviewed source. |
| Cloud providers and lease | Built-in AWS S3, S3-compatible, OCI, Azure Blob, and GCS families, object namespaces, topologies, and lease-v4 shape align closely. Pants has additional typed preflight reporting and an active lease watchdog. |
| Public API shape | Deliberately different: Midge exposes synchronous Rust operations; Pants exposes .NET async APIs, `ValueTask`, cancellation, and `IAsyncDisposable`. Some caller-visible differences below need explicit acceptance. |
| Backup and verification | Both have verification and backup/restore paths. Pants supports local and simulated-cloud backup/restore; native cloud restore remains outside the documented scope. |
| CLI | Both have a `verify` CLI. Pants JSON includes the detailed report fields; its plain output and help are less informative than Midge's. An older inventory incorrectly says Pants has no product CLI. |
| Performance | No comparable end-to-end performance parity result is established. The current worktree bounds cloud orphan collection to 32-key pages and eight candidates per sweep; cloud upload controls still differ. |

## Confirmed gaps and intentional differences

### Cloud SST orphan collection: bounded work is implemented in the worktree

The reviewed Pants baseline listed and materialized the entire `sst/` prefix
before orphan collection, with limits of 1,000,000 keys, 256 MiB, and 10,000
pages. The current worktree replaces that path with one 32-key / 64 KiB page per
inventory step. Built-in AWS S3/S3-compatible (including OCI), GCS JSON/XML,
and Azure providers request that page size; the collector rejects an oversized
response before queueing or probing it. The public object-store contract
documents the same response bounds for custom providers. The simulated provider also returns
sorted 32-key pages. The request parameters follow the provider APIs: S3
[`max-keys`](https://docs.aws.amazon.com/AmazonS3/latest/API/API_ListObjectsV2.html),
GCS JSON [`maxResults`](https://docs.cloud.google.com/storage/docs/json_api/v1/objects/list),
GCS XML [`max-keys`](https://docs.cloud.google.com/storage/docs/xml-api/get-bucket-list),
and Azure [`maxresults`](https://learn.microsoft.com/rest/api/storageservices/list-blobs).

The collector retains unprocessed page keys and the page continuation between
calls, and processes at most eight candidates per call across listed and
retired SSTs. It requests the next page only after the current page drains.
Each call captures a fresh retention proof; manifest authority, local pins,
object identity, proof validation, and conditional deletion remain in the
existing path. Cursor advancement occurs only after a successful batch. The
cursors are in-memory, so a process restart starts inventory again from the
first page.

This closes the primary **bounded work and reclamation progress gap** found in
the baseline; it is not a data-loss fix. Custom `IPantsCloudObjectStore`
implementations must follow the documented 32-key / 64 KiB page contract and
4 KiB continuation-token bound or the collector reports incomplete work. HTTP
response bodies are parsed before collector-side validation, and a
nonconforming custom adapter can allocate an oversized result before returning
it. The simulated store still enumerates and sorts the full local inventory
before slicing a page, retired-name selection scans the proof keys to choose
its bounded batch, and a multi-token continuation cycle is not detected.
Cleanup advances when later collection calls occur; this
change does not establish end-to-end cleanup latency or hosted-provider
behavior.

Evidence: Pants `CloudSstGarbageCollector.CollectAsync` and
`CloudObjectStore.MaximumListPageKeys`, native provider LIST request builders,
and `SimulatedCloudObjectStore.ListPageAsync`; Midge
`runtime/hybrid_persistence/orphan_sweep.rs` and
`storage/cloud/list_page.rs`.

### Cloud WAL publication is serial and less configurable in Pants

Midge's `CloudWritePolicy` exposes WAL upload concurrency (default 4, bounded
from 1 to 64) and a WAL upload memory budget (default 256 MiB), and uses a
bounded worker pool. Pants has no equivalent public settings. Its provider path
awaits each WAL segment upload and exact-byte readback before advancing to the
next segment.

This is a **medium throughput/configuration gap**. It can increase cloud flush
and strict-commit latency on high-latency object stores. The size of the effect
depends on the commit/publication path and needs matched workload measurements;
the source difference alone does not establish a numeric performance loss.

Evidence: Midge `storage/cloud/config.rs` and `storage/hybrid/backend.rs`;
Pants `PantsCloudWritePolicy.cs` and `ProviderCloudPersistence.cs`.

### Saturated runtime queues produce different caller behavior

Midge uses nonblocking transaction queue admission and returns `WriteStall` when
the queue is full. Pants waits for channel capacity until the caller's
cancellation or runtime deadline; expiration before admission is reported as a
timeout.

This is a **caller-visible backpressure contract difference**: applications
that retry or alert based on `WriteStall` versus `Timeout` will behave
differently under saturation. It is not evidence of a commit ambiguity because
Pants reports timeout before the command is admitted.

Evidence: Midge `runtime/handle.rs`; Pants `Runtime/Internal/Actor.cs` and
`OperationDeadline.cs`.

### Admitted no-write commit timeouts use definite timeout/cancellation classes

Pants now limits `PantsCommitOutcomeUnknownException` to admitted commits that
can persist mutations. Empty and assertion-only commits use an ordinary
`PantsTimeoutException` for response timeout and `OperationCanceledException`
for caller cancellation. Midge tracks whether the submission contains writes
and avoids an unknown-write-outcome class when persisted state cannot change.

The assertion-only success state is still not reconciled if an assertion commit
is canceled or times out, but there is no write that can create or replace a
value. This **closes the high-confidence API classification gap**.

Evidence: Pants `Runtime/Internal/Actor.cs` commit response handling and
`PantsRuntimeResponseTimeoutTests`; Midge
`runtime/handle.rs` and `docs/user-guides/transaction-durability-contract.md`.

### Undisposed transactions have different cleanup semantics

Dropping a Midge transaction releases its snapshot registration; dropping its
engine hands runtime cleanup to a reaper. Pants requires callers to dispose
transactions asynchronously. Its public contract warns that an undisposed
transaction can keep storage pinned and cause shutdown to return Busy.

This is a **deliberate .NET lifecycle adaptation with an operational
consequence**, rather than an isolation mismatch. Applications should use
`await using` for every transaction and scan. The difference is most visible
when an exception or early return skips disposal.

Evidence: Pants `IPantsTransaction.cs`, `TransactionInstance.cs`, and
`Runtime/Internal/Actor.cs`; Midge `engine/api/transaction.rs` and
`engine/mod.rs`.

### Pants conservatively retains inherited cloud SST objects

Pants preserves predecessor SST identities after takeover until it can prove
that predecessor readers are gone. Midge restores retired SST names to its
reclamation queue and deletes only after checking manifest retirement,
authority, and pins.

Pants's policy is documented safety conservatism. The tradeoff is **additional
cloud storage cost and potentially incomplete reclamation**, not a correctness
regression. It should remain an explicit operational tradeoff until Pants has
reader-liveness evidence sufficient to safely reclaim those objects.

Evidence: `LsmSpecFormat9.md` and `Storage/Internal/LocalDiskStore.cs`; Midge
`runtime/actors/gc.rs`.

### Verification has no command-line front end

Midge ships a `midge verify` command. Pants does not ship a CLI: verification is
exposed through the public outcome API (`PantsDatabase.VerifyPathOutcomeAsync`
and `PantsStorageVerificationOutcomeKind`). Exposing a stable JSON serialization
of that outcome is tracked in #305.

Evidence: `src/Pants.Core/PantsDatabase.cs` and Midge `src/bin/midge.rs`.

### Smaller provider configuration and performance differences

- **Retry tuning:** Midge exposes retry count and base delay and uses randomized
  exponential backoff by default. Pants uses a fixed retry count and
  deterministic read backoff. Both avoid generic replay of uncertain
  mutations. This is a low-severity tuning difference.
- **Checksum receipts:** Midge can trust provider CRC32C receipts where
  configured and supported. Pants instead verifies uploaded SST/WAL bytes by
  readback. Pants keeps byte-level verification but gives up the provider-side
  checksum optimization.
- **OCI session credentials:** Midge's OCI credential path can carry a static
  session token; Pants's explicit OCI access-key type cannot. Pants does retain
  session tokens from environment credentials. The operational relevance of
  this edge was not established, so treat it as a possible auth-shape gap, not
  a demonstrated provider failure.

## Confirmed parity and Pants advantages

- Current Pants format markers and Midge target the same FORMAT 9 / SST V5
  profile. The reviewed WAL/catalog and lease-version-4 shapes align. The
  current compatibility baseline is FORMAT 9; older database formats require
  logical export/import into fresh storage rather than an in-place upgrade.
- The storage/recovery review found no additional current mismatch in manifest
  and journal admission, WAL/catalog mirrored recovery, SST encoding,
  compaction repair, or the reviewed crash-recovery paths.
- Transaction review found alignment in contiguous sequence allocation,
  family-scoped transactions, snapshot reads plus own intents, default
  last-write-wins, opt-in write-set conflict checks, explicit assertions,
  half-open binary scan bounds, and TTL timing.
- Both sides expose the same main cloud provider families and shared/split
  WAL/SST/control layouts. Current lease fields, conditional mutation checks,
  and object-key namespaces align. Pants's typed cloud failure reporting and
  active lease watchdog are additional capabilities.
- Pants has stricter byte-level readback verification for uploaded provider
  data where Midge can use validated checksum receipts.

## Qualification and inventory gaps

1. **The per-test parity inventory is stale.**
   `MidgeTestParityInventory.md` and its JSON are pinned to Midge
   `d582fd...`, Pants `fc3baa...`, and an older spec, not the current reviewed
   commits. Its 4,241-case count, thousands of unmapped cases, and mapping
   statuses are historical leads, not current parity evidence. The current
   Midge compiled discovery lists 4,689 cases, but discovery is not execution
   and does not establish equivalent Pants assertions.
2. **Current local correctness evidence is bounded.**
   `MidgeCorrectness.md` and `MidgeBehaviorAlignment.md` record a supported
   local checkpoint on macOS arm64, including a Release suite, crash campaign,
   and native FORMAT 9 handoffs. The evidence does not establish arbitrary
   worker completion orderings, independent-process power loss, every
   provider deletion/takeover schedule, every codec/TTL combination, Linux or
   Windows behavior, hosted CI, or live AWS operation.
3. **FORMAT 9 interop does not cover all schedules.**
   The producer/consumer matrix records 23 local engine opens across named
   handoffs. It does not qualify overlapping writers, power-loss at every
   publication cut, every provider, or all platforms.
4. **Performance parity is open.**
   Current Midge engine-read measurements were reported as noisy diagnostics,
   not a cross-engine ratio. The broader benchmark mapping includes historical
   and merely related rows with different operation boundaries. The
   comparative performance gate requires matched data, storage, durability,
   concurrency, cache state, and measurement windows, then repeated runs on
   an idle host.
5. **Native-provider qualification is incomplete.**
   Source similarities do not establish live S3/Azure/GCS/OCI behavior. Current
   cloud correctness docs leave provider ambiguity, takeover, deletion, and
   some cache/recovery schedules open.

Several entries in the older `MidgeBehaviorGapAnalysis.md` are also stale at
these heads. The current source now has symlink staging protection, indexed
SST reads, early entry admission, overlap repair, and manifest-identity cache
keys for areas that historical notes marked as open.

## Jev-assisted implementation order

I sent one request to Jev 1.14.0 with summarized candidate descriptions and
source-review evidence; no source code, credentials, or raw repository files
were sent. The request asked Jev to score implementation priority from 0
(preserve/defer) to 4 (urgent) and choose the candidate with the greatest
operational impact. Jev's ranking is advisory; the source-backed contract and
safety constraints below determine the actual sequence.

Jev chose resumable cloud SST orphan collection first, with probability 0.73
and confidence 0.70. Its score was 2.88/4 (0.89 probability on score 3). The
next operational candidate was runtime queue backpressure (choice probability
0.19), with a score of 1.88/4. Scores and confidence for the remaining
candidates are listed below.

After the implementation, Jev assessed the 32-key / 64 KiB collector guard as
present with probability 0.94. Its final residual choices were multi-token
continuation cycles (0.50 probability, 0.37 confidence) and full retired-map
selection scanning (0.45). These are advisory signals; source review and
focused regression tests remain the qualification evidence.

### Source implementation candidates

1. **Make cloud orphan collection bounded and resumable.** Implemented in the
   current worktree as the first source change. Jev rated it high; Release tests
   cover page continuation, eight-candidate sweeps, retired-proof
   acknowledgement, provider page sizing, and oversized-page rejection.
   Hosted-provider qualification and end-to-end cleanup latency remain open.
2. **Settle queue-saturation behavior, then implement only if Midge parity is
   the chosen contract.** Jev rated this moderate (1.88/4, confidence 0.84)
   and placed it second in the top-choice distribution. Pants currently waits
   for admission until timeout/cancellation; changing that to immediate
   `WriteStall` is a public behavior change. Decide the contract before code.
3. **Measure cloud WAL publication, then add bounded concurrency if the
   workload justifies it.** Jev rated this moderate (1.78/4, confidence 0.81).
   The source gap is clear, but its user impact is performance-dependent. Run
   matched provider workloads before choosing pool size and memory limits.
4. **Settle no-write timeout semantics.** Jev rated this low-to-moderate
   (1.53/4, confidence 0.62, split between scores 1 and 2). If the intended
   API contract matches Midge, classify admitted empty/no-write commit timeout
   separately from a write-bearing unknown outcome. Retain uncertainty where
   assertion success versus conflict is unknown.
5. **Add retry/checksum options only after provider measurements.** Jev rated
   this low (1.01/4, confidence 0.96). Current byte readback is stronger
   verification than a provider receipt; do not weaken it without a validated
   provider contract and a measured benefit.
6. **Improve plain `verify` output if operator feedback supports it.** Jev
   rated this low (0.96/4, confidence 0.97). It is a contained diagnostics
   change, after progress and API-contract items.
7. **Confirm the OCI session-token use case before changing the API.** Jev
   rated this low (0.92/4, confidence 0.93); the review did not establish that
   a supported OCI deployment requires this credential shape.

### Preserve current safety and API decisions

- **Do not add implicit transaction cleanup now.** Jev scored this 0.08/4
  (confidence 0.95). Keep the documented .NET `IAsyncDisposable` contract and
  `await using` guidance unless a concrete application requirement justifies
  a separate reaper design.
- **Do not relax predecessor SST retention now.** Jev scored this 0.16/4
  (confidence 0.87). Keep the conservative safety policy until reader-liveness
  proof supports reclamation.

### Qualification workstream

This work is separate from source implementation and remains required before
claiming full parity:

1. Refresh the current-source behavioral inventory and review assertions by
   contract, not by test name or aggregate test count.
2. Complete matched performance comparisons, including cloud WAL publication,
   with aligned workload boundaries and repeated runs.
3. Expand provider, platform, power-loss, and publication-cut qualification
   with exact source and dependency-lock provenance.

The request returned 3,154 input tokens and 300 output tokens. The raw response
is not stored in the repository; its selection and scores above are transcribed
from the live response. No Jev score is treated as proof of a defect or as a
substitute for source review or executable qualification.

No tests were run for this analysis. The validation evidence above is quoted
from the dated compatibility records and must be refreshed after future
storage/runtime changes.
