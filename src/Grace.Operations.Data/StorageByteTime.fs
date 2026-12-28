namespace Grace.Operations.Data

open System

/// Calculates how many bytes a set of counters retained over one UTC day, in exact byte-nanoseconds (Issue #1362).
///
/// Nothing calls this yet. It defines the arithmetic that the SQL calculation must match, using the columns of
/// `ops.RepositoryStorageChange`. A counter's Revision gives the order of its changes. Each change takes effect at its stored
/// time or at the adjusted time of the change before it, whichever is later. Adjusted times are recalculated on every run and
/// must never replace stored times, because a change that is delivered late can alter the ones after it.
///
/// Scott approved this policy for reporting (1362R1A). Revisit it before invoicing.
///
/// Values are `bigint` because `int64` overflows. In SQL, `decimal(38, 0)` holds one day for about 125,000 counters that each
/// retain the largest `int64` size.
module internal StorageByteTime =

    /// One stored row for a counter. The nanoseconds count forward within the second, including before 1970.
    type StorageChange = { Revision: int64; LogicalBytesDelta: int64; RecordedAtSeconds: int64; RecordedAtNanoseconds: int }

    /// The bytes a counter retained after the change at `AtRevision`. A counter's state before its first change is revision 0
    /// with 0 bytes. The opening doesn't need a time, because the revision says which changes it already includes.
    type CounterOpening = { AtRevision: int64; RetainedBytes: int64 }

    /// One counter's opening, when it is verified, and its recorded and pending changes. Rows before the opening are needed
    /// too, because they can move later changes.
    type CounterHistory = { Opening: CounterOpening option; Changes: StorageChange list }

    /// A change with its stored and adjusted times, both in nanoseconds since the Unix epoch.
    type AdjustedChange = { Change: StorageChange; StoredAt: bigint; AdjustedAt: bigint }

    /// How often and how far the adjustment moved changes. `LargestNanoseconds` is the largest single move.
    type ClockCorrections = { ChangeCount: int; CorrectedCount: int; TotalNanoseconds: bigint; LargestNanoseconds: bigint }

    /// The counters' usage for one UTC day. `Unknown` carries no partial sum.
    type DayUsage =
        | Known of byteNanoseconds: bigint
        | Unknown

    /// The number of nanoseconds in one second.
    let private nanosecondsPerSecond = bigint 1_000_000_000

    /// Converts a row's stored time to nanoseconds since the Unix epoch without rounding.
    let private storedAt (change: StorageChange) =
        bigint change.RecordedAtSeconds
        * nanosecondsPerSecond
        + bigint change.RecordedAtNanoseconds

    /// Puts one counter's changes in Revision order and moves each change that was stored earlier than the adjusted time of
    /// the change before it. Raises if a Revision is repeated, which the table's primary key prevents.
    let adjust (changes: StorageChange list) =
        let ordered =
            changes
            |> List.sortBy (fun change -> change.Revision)

        for previous, next in List.pairwise ordered do
            if previous.Revision = next.Revision then
                invalidArg (nameof changes) $"Revision {next.Revision} appears more than once for one counter."

        match ordered with
        | [] -> []
        | first :: rest ->
            let firstStoredAt = storedAt first

            rest
            |> List.scan
                (fun (previous: AdjustedChange) change ->
                    let stored = storedAt change
                    { Change = change; StoredAt = stored; AdjustedAt = max stored previous.AdjustedAt })
                { Change = first; StoredAt = firstStoredAt; AdjustedAt = firstStoredAt }

    /// Summarizes the adjustments across all the rows supplied, whichever days they fall in. A clock that ran far ahead moves
    /// changes into a future day, where a summary of the current day would miss them.
    let clockCorrections (counters: CounterHistory list) =
        let moves =
            counters
            |> List.collect (fun counter -> adjust counter.Changes)
            |> List.map (fun change -> change.AdjustedAt - change.StoredAt)

        {
            ChangeCount = moves.Length
            CorrectedCount =
                moves
                |> List.filter (fun move -> move > 0I)
                |> List.length
            TotalNanoseconds = List.sum moves
            LargestNanoseconds = List.fold max 0I moves
        }

    /// Calculates one counter's byte-nanoseconds from `dayStart` up to, but not including, `dayEnd`.
    let private counterUsage (dayStart: bigint) (dayEnd: bigint) (opening: CounterOpening) changes =
        let openingUsage = bigint opening.RetainedBytes * (dayEnd - dayStart)

        adjust changes
        |> List.sumBy (fun change ->
            let effectiveAt = change.AdjustedAt |> max dayStart |> min dayEnd
            let delta = bigint change.Change.LogicalBytesDelta

            if change.Change.Revision > opening.AtRevision then
                delta * (dayEnd - effectiveAt)
            else
                // The opening already includes this change, so remove it from the part of the day before it took effect.
                -delta * (effectiveAt - dayStart))
        |> (+) openingUsage

    /// Calculates the counters' usage for `day` in UTC.
    ///
    /// `coverageVerified` means the caller has established that `counters` lists every counter, that the openings are valid for
    /// this day, and that the supplied history covers every change through the end of the day. When an opening was read after the day ended, the history must
    /// also have every change up to that opening's revision. Issue #1360 and Issue #1361 cover how to establish that. The day is
    /// unknown without it, or when any counter has no verified opening. A clock reversal alone never makes a day unknown.
    let calculateDay (day: DateOnly) coverageVerified (counters: CounterHistory list) =
        let daysSinceEpoch = day.DayNumber - DateOnly(1970, 1, 1).DayNumber
        let nanosecondsPerDay = bigint 86_400 * nanosecondsPerSecond
        let dayStart = bigint daysSinceEpoch * nanosecondsPerDay
        let dayEnd = dayStart + nanosecondsPerDay

        let verified =
            counters
            |> List.choose (fun counter ->
                counter.Opening
                |> Option.map (fun opening -> opening, counter.Changes))

        if coverageVerified
           && verified.Length = counters.Length then
            verified
            |> List.sumBy (fun (opening, changes) -> counterUsage dayStart dayEnd opening changes)
            |> Known
        else
            Unknown

    /// Identifies one counter by RepositoryId, StoragePoolId and ManifestAddress.
    type CounterIdentity = Guid * string * string

    /// Reconciles one manifest counter for provisional reporting. Before reading SQL, take one counter snapshot that
    /// includes its identity, logical size, revision, retained bytes and pending changes. Reading SQL first can miss
    /// a change that leaves the pending list between reads.
    ///
    /// Set coverageVerified only when the snapshot covers the end of the UTC day, the opening is verified for that
    /// day and the combined history includes every relevant change. Include rows at and before the opening, even
    /// when their stored times fall outside the day. A clock reversal can move a later change into or beyond the day.
    /// Local-only mode cannot verify coverage. Leave days before reliable recording began unknown.
    /// Matching balances alone cannot establish coverage because a missing add and release can cancel each other.
    let reconcileDay
        day
        coverageVerified
        (key: CounterIdentity)
        logicalSize
        (current: CounterOpening)
        (opening: (CounterIdentity * CounterOpening) option)
        (recorded: (CounterIdentity * StorageChange) list)
        (pending: StorageChange list)
        =
        match opening with
        | Some (openingKey, start) when
            coverageVerified
            && openingKey = key
            && List.forall (fun (rowKey, _) -> rowKey = key) recorded
            ->
            let changes =
                pending @ List.map snd recorded
                |> List.distinct
                |> List.sortBy (fun change -> change.Revision)

            // Only zero crossings change retained bytes. While retained, other references can advance the revision.
            let rec matches balance revision retained remaining =
                match remaining with
                | [] ->
                    retained = balance.RetainedBytes
                    && (retained > 0L || revision = balance.AtRevision)
                | change :: _ when change.Revision <= revision -> false
                | change :: rest ->
                    if retained = 0L then
                        change.Revision = revision + 1L
                        && change.LogicalBytesDelta = logicalSize
                        && matches balance change.Revision logicalSize rest
                    else
                        change.LogicalBytesDelta = -logicalSize
                        && matches balance change.Revision 0L rest

            let valid change =
                change.Revision > 0L
                && change.Revision <= current.AtRevision
                && logicalSize > 0L
                && (change.LogicalBytesDelta = logicalSize
                    || change.LogicalBytesDelta = -logicalSize)

            let included, later =
                changes
                |> List.partition (fun change -> change.Revision <= start.AtRevision)

            // Earlier rows can shift later timestamps. Check any supplied rows against the verified opening.
            let consistentOpening =
                match included with
                | [] -> true
                | first :: rest ->
                    let retained = if first.LogicalBytesDelta > 0L then logicalSize else 0L
                    matches start first.Revision retained rest

            if (logicalSize > 0L
                || (logicalSize = 0L && current.AtRevision = 0L))
               && start.AtRevision >= 0L
               && start.AtRevision <= current.AtRevision
               && (start.RetainedBytes = 0L
                   || (start.AtRevision > 0L
                       && start.RetainedBytes = logicalSize))
               && List.forall valid changes
               && consistentOpening
               && matches current start.AtRevision start.RetainedBytes later then
                calculateDay
                    day
                    true
                    [
                        { Opening = Some start; Changes = changes }
                    ]
            else
                Unknown
        | _ -> Unknown
